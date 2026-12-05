//! Batched Win32 directory enumeration for the cleanup engine.
//!
//! Rust returns metadata from FindFirstFileExW/FindNextFileW in one FFI call
//! per directory. C# remains responsible for path policy, age checks,
//! reparse-point decisions, deletion, diagnostics and cancellation.

use std::ffi::c_void;
use std::ptr;

const MAX_PATH_CHARS: usize = 260;
const MAX_INPUT_CHARS: usize = 32_768;
const FIND_EX_INFO_BASIC: i32 = 1;
const FIND_EX_SEARCH_NAME_MATCH: i32 = 0;
const FIND_FIRST_EX_LARGE_FETCH: u32 = 0x0000_0002;
const ERROR_NO_MORE_FILES: u32 = 18;
const INVALID_HANDLE_VALUE: isize = -1;

#[repr(C)]
struct FileTime {
    low: u32,
    high: u32,
}

#[repr(C)]
struct Win32FindDataW {
    attributes: u32,
    creation_time: FileTime,
    last_access_time: FileTime,
    last_write_time: FileTime,
    size_high: u32,
    size_low: u32,
    reserved0: u32,
    reserved1: u32,
    file_name: [u16; MAX_PATH_CHARS],
    alternate_file_name: [u16; 14],
}

/// Stable C ABI record. `name` contains `name_len` UTF-16 code units.
#[repr(C)]
#[derive(Clone, Copy)]
pub struct CleanupEntryRaw {
    pub attributes: u32,
    pub size: u64,
    pub last_write_file_time: u64,
    pub name_len: u16,
    pub _reserved: u16,
    pub name: [u16; MAX_PATH_CHARS],
}

impl Default for CleanupEntryRaw {
    fn default() -> Self {
        Self {
            attributes: 0,
            size: 0,
            last_write_file_time: 0,
            name_len: 0,
            _reserved: 0,
            name: [0; MAX_PATH_CHARS],
        }
    }
}

#[link(name = "Kernel32")]
unsafe extern "system" {
    fn FindFirstFileExW(
        file_name: *const u16,
        info_level: i32,
        find_data: *mut Win32FindDataW,
        search_op: i32,
        search_filter: *mut c_void,
        additional_flags: u32,
    ) -> isize;
    fn FindNextFileW(find: isize, find_data: *mut Win32FindDataW) -> i32;
    fn FindClose(find: isize) -> i32;
    fn GetLastError() -> u32;
}

unsafe fn read_path(path: *const u16) -> Option<Vec<u16>> {
    if path.is_null() {
        return None;
    }
    let mut value = Vec::new();
    for i in 0..MAX_INPUT_CHARS {
        let unit = unsafe { *path.add(i) };
        if unit == 0 {
            return if value.is_empty() { None } else { Some(value) };
        }
        value.push(unit);
    }
    None
}

fn file_time(value: &FileTime) -> u64 {
    (u64::from(value.high) << 32) | u64::from(value.low)
}

/// Enumerates only direct children. Returns count, -2 when the caller's
/// buffer is too small, or a negative Win32 error code. No file is modified.
///
/// # Safety
/// `path` must point to a NUL-terminated UTF-16 string and `out` must contain
/// at least `capacity` writable `CleanupEntryRaw` records.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn cleanup_enumerate_dir_ffi(
    path: *const u16,
    out: *mut CleanupEntryRaw,
    capacity: i32,
) -> i32 {
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
        if out.is_null() || capacity <= 0 {
            return -1;
        }
        let mut pattern = match read_path(path) {
            Some(value) => value,
            None => return -1,
        };
        if pattern.last() != Some(&(b'\\' as u16)) && pattern.last() != Some(&(b'/' as u16)) {
            pattern.push(b'\\' as u16);
        }
        pattern.push(b'*' as u16);
        pattern.push(0);

        let mut data: Win32FindDataW = std::mem::zeroed();
        let handle = FindFirstFileExW(
            pattern.as_ptr(),
            FIND_EX_INFO_BASIC,
            &mut data,
            FIND_EX_SEARCH_NAME_MATCH,
            ptr::null_mut(),
            FIND_FIRST_EX_LARGE_FETCH,
        );
        if handle == INVALID_HANDLE_VALUE {
            let error = GetLastError();
            return if error == 2 || error == 3 {
                0
            } else {
                -(error as i32).max(1)
            };
        }

        let mut count = 0usize;
        let cap = capacity as usize;
        let mut result = 0i32;
        loop {
            let name_len = data
                .file_name
                .iter()
                .position(|c| *c == 0)
                .unwrap_or(MAX_PATH_CHARS);
            if name_len > 0
                && !(name_len == 1 && data.file_name[0] == b'.' as u16)
                && !(name_len == 2
                    && data.file_name[0] == b'.' as u16
                    && data.file_name[1] == b'.' as u16)
            {
                if count >= cap {
                    result = -2;
                    break;
                }
                let size = (u64::from(data.size_high) << 32) | u64::from(data.size_low);
                let mut entry = CleanupEntryRaw::default();
                entry.attributes = data.attributes;
                entry.size = size;
                entry.last_write_file_time = file_time(&data.last_write_time);
                entry.name_len = name_len as u16;
                entry.name[..name_len].copy_from_slice(&data.file_name[..name_len]);
                ptr::write(out.add(count), entry);
                count += 1;
            }

            if FindNextFileW(handle, &mut data) == 0 {
                let error = GetLastError();
                if error != ERROR_NO_MORE_FILES {
                    result = -(error as i32).max(1);
                }
                break;
            }
        }
        FindClose(handle);
        if result < 0 { result } else { count as i32 }
    })) {
        Ok(value) => value,
        Err(_) => -1,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::os::windows::ffi::OsStrExt;

    #[test]
    fn enumerates_fixture_metadata_and_reports_directory_attributes() {
        let root = std::env::temp_dir().join(format!("kit-clean-enum-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(root.join("child")).unwrap();
        fs::write(root.join("sample.bin"), b"cleanup-fixture").unwrap();
        let path: Vec<u16> = root
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let mut output = vec![CleanupEntryRaw::default(); 16];
        let count = unsafe {
            cleanup_enumerate_dir_ffi(path.as_ptr(), output.as_mut_ptr(), output.len() as i32)
        };
        assert_eq!(count, 2);
        let entries = &output[..count as usize];
        let file = entries
            .iter()
            .find(|e| String::from_utf16_lossy(&e.name[..e.name_len as usize]) == "sample.bin")
            .unwrap();
        assert_eq!(file.size, 15);
        assert_ne!(file.last_write_file_time, 0);
        let dir = entries
            .iter()
            .find(|e| String::from_utf16_lossy(&e.name[..e.name_len as usize]) == "child")
            .unwrap();
        assert_ne!(dir.attributes & 0x10, 0);
        assert_eq!(
            unsafe { cleanup_enumerate_dir_ffi(path.as_ptr(), output.as_mut_ptr(), 1) },
            -2
        );
        let _ = fs::remove_dir_all(&root);
    }
}
