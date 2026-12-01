//! Ultra-fast process enumeration for Kit Task Manager.
//!
//! Uses `NtQuerySystemInformation` (ntdll) for the process list and
//! `OpenProcess` + `QueryFullProcessImageNameW` (kernel32) for paths.
//! Returns a flat array of `ProcessInfo` structs — the C# side only needs
//! one P/Invoke call and zero managed allocations during the scan.

#[cfg(windows)]
mod win {
    use std::ffi::c_void;

    pub type HANDLE = *mut c_void;
    pub type BOOL = i32;
    pub type DWORD = u32;

    #[repr(C)]
    #[allow(non_snake_case)]
    pub struct UNICODE_STRING {
        pub Length: u16,
        pub MaximumLength: u16,
        pub Buffer: *const u16,
    }

    #[repr(C)]
    #[allow(non_snake_case)]
    pub struct SYSTEM_PROCESS_INFORMATION {
        pub NextEntryOffset: u32,
        pub NumberOfThreads: u32,
        pub WorkingSetPrivateSize: i64,
        pub HardFaultCount: u32,
        pub NumberOfThreadsHighWatermark: u32,
        pub CycleTime: u64,
        pub CreateTime: i64,
        pub UserTime: i64,
        pub KernelTime: i64,
        pub ImageName: UNICODE_STRING,
        pub BasePriority: i32,
        pub UniqueProcessId: HANDLE,
        pub InheritedFromUniqueProcessId: HANDLE,
        pub HandleCount: u32,
        pub SessionId: u32,
        pub UniqueProcessKey: usize,
        pub PeakVirtualSize: usize,
        pub VirtualSize: usize,
        pub PageFaultCount: u32,
        // We don't need the rest — we read at NextEntryOffset
    }

    unsafe extern "system" {
        pub fn NtQuerySystemInformation(
            system_information_class: u32,
            system_information: *mut c_void,
            system_information_length: u32,
            return_length: *mut u32,
        ) -> i32;

        pub fn OpenProcess(
            dwDesiredAccess: DWORD,
            bInheritHandle: BOOL,
            dwProcessId: DWORD,
        ) -> HANDLE;

        pub fn CloseHandle(hObject: isize) -> BOOL;

        pub fn QueryFullProcessImageNameW(
            hProcess: HANDLE,
            dwFlags: DWORD,
            lpExeName: *mut u16,
            lpdwSize: *mut DWORD,
        ) -> BOOL;
    }

    pub const PROCESS_QUERY_LIMITED_INFORMATION: DWORD = 0x1000;
}

/// C-compatible struct returned to C# via P/Invoke.
/// Packed to avoid padding waste in the array.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ProcessInfoRaw {
    pub pid: u32,
    pub parent_pid: u32,
    pub session_id: u32,
    pub handle_count: u32,
    pub base_priority: i32,
    pub is_system: u8, // 1 if pid < 100
    pub _pad: [u8; 3],
}

/// Upper bound for caller-provided process buffers (prevents hostile/invalid
/// FFI arguments from requesting an unbounded slice).
const MAX_PROCESSES: usize = 65_536;
const INITIAL_QUERY_BUFFER: usize = 256 * 1024;
const MAX_QUERY_BUFFER: usize = 64 * 1024 * 1024;

/// Parse the variable-length SYSTEM_PROCESS_INFORMATION chain returned by
/// NtQuerySystemInformation. Returns the total number of entries; writes only
/// the entries that fit in `out`, allowing the caller to retry with a larger
/// buffer without ever reading beyond the kernel response.
#[cfg(windows)]
fn parse_process_buffer(bytes: &[u8], out: &mut [ProcessInfoRaw]) -> Result<usize, ()> {
    let header_size = std::mem::size_of::<win::SYSTEM_PROCESS_INFORMATION>();
    if bytes.len() < header_size {
        return Err(());
    }

    let mut offset = 0usize;
    let mut total = 0usize;
    loop {
        let remaining = bytes.len().checked_sub(offset).ok_or(())?;
        if remaining < header_size {
            return Err(());
        }

        // The kernel aligns entries, but read_unaligned keeps the parser
        // correct on every supported architecture and for synthetic tests.
        let entry = unsafe {
            std::ptr::read_unaligned(
                bytes.as_ptr().add(offset) as *const win::SYSTEM_PROCESS_INFORMATION
            )
        };
        let pid = entry.UniqueProcessId as usize;
        if total < out.len() {
            out[total] = ProcessInfoRaw {
                pid: pid as u32,
                parent_pid: entry.InheritedFromUniqueProcessId as u32,
                session_id: entry.SessionId,
                handle_count: entry.HandleCount,
                base_priority: entry.BasePriority,
                is_system: if pid < 100 { 1 } else { 0 },
                _pad: [0; 3],
            };
        }
        total = total.checked_add(1).ok_or(())?;

        let next = entry.NextEntryOffset as usize;
        if next == 0 {
            break;
        }
        // Reject zero-progress, overlapping, overflowing and out-of-buffer
        // offsets instead of walking arbitrary memory after a corrupt record.
        if next < header_size || next > remaining {
            return Err(());
        }
        offset = offset.checked_add(next).ok_or(())?;
    }
    Ok(total)
}

/// Single-call process enumeration.
/// Writes up to `max_count` `ProcessInfoRaw` structs into `buffer`.
/// Returns the number of processes, -2 if the caller's output buffer is too
/// small, or -1 on query/parse error.
///
/// # Safety
/// `buffer` must point to at least `max_count * size_of::<ProcessInfoRaw>()` bytes.
#[cfg(windows)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn enumerate_processes_fast(buffer: *mut ProcessInfoRaw, max_count: i32) -> i32 {
    // Guard de panic: o codigo abaixo le o SYSTEM_PROCESS_INFORMATION direto
    // do kernel. Com panic=abort um panic derrubaria o processo .NET inteiro.
    ffi_guard!(-1i32, {
        if buffer.is_null() || max_count <= 0 {
            return -1;
        }

        let cap = (max_count as usize).min(MAX_PROCESSES);
        let mut sys_buf: Vec<u8> = vec![0u8; INITIAL_QUERY_BUFFER];
        let mut valid_len = 0usize;
        let mut query_succeeded = false;

        // Retry with a bounded buffer. Never parse the buffer unless NTSTATUS
        // explicitly reports success and ReturnLength is within the allocation.
        for attempt in 0..4 {
            let mut return_len: u32 = 0;
            let status = unsafe {
                win::NtQuerySystemInformation(
                    5, // SystemProcessInformation
                    sys_buf.as_mut_ptr() as *mut _,
                    sys_buf.len() as u32,
                    &mut return_len,
                )
            };

            if status == 0 {
                valid_len = return_len as usize;
                if valid_len == 0 || valid_len > sys_buf.len() {
                    return -1;
                }
                query_succeeded = true;
                break;
            }
            if status == 0xC0000004u32 as i32 || status == 0x80000005u32 as i32 {
                // STATUS_INFO_LENGTH_MISMATCH or STATUS_BUFFER_TOO_SMALL
                if attempt == 3 {
                    return -1;
                }
                let needed = (return_len as usize).max(sys_buf.len().saturating_mul(2));
                if needed <= sys_buf.len() || needed > MAX_QUERY_BUFFER {
                    return -1;
                }
                sys_buf.resize(needed, 0);
                continue;
            }
            return -1; // unexpected error
        }

        if !query_succeeded {
            return -1;
        }

        sys_buf.truncate(valid_len);
        let out = unsafe { std::slice::from_raw_parts_mut(buffer, cap) };
        match parse_process_buffer(&sys_buf, out) {
            Ok(total) if total <= cap => total as i32,
            Ok(_) => -2,
            Err(()) => -1,
        }
    })
}

#[cfg(all(test, windows))]
mod tests {
    use super::*;
    use std::mem::{size_of, zeroed};

    fn fixture(pids: &[usize]) -> Vec<u8> {
        let size = size_of::<win::SYSTEM_PROCESS_INFORMATION>();
        let mut bytes = vec![0u8; size * pids.len()];
        for (i, pid) in pids.iter().enumerate() {
            let mut entry: win::SYSTEM_PROCESS_INFORMATION = unsafe { zeroed() };
            entry.NextEntryOffset = if i + 1 == pids.len() { 0 } else { size as u32 };
            entry.UniqueProcessId = *pid as win::HANDLE;
            entry.InheritedFromUniqueProcessId = 4usize as win::HANDLE;
            entry.SessionId = 1;
            entry.HandleCount = 12;
            entry.BasePriority = 8;
            unsafe {
                std::ptr::write_unaligned(
                    bytes.as_mut_ptr().add(i * size) as *mut win::SYSTEM_PROCESS_INFORMATION,
                    entry,
                );
            }
        }
        bytes
    }

    #[test]
    fn parses_process_chain_and_reports_total() {
        let bytes = fixture(&[4, 1234, 5678]);
        let mut out = [ProcessInfoRaw::default(); 2];
        let total = parse_process_buffer(&bytes, &mut out).unwrap();
        assert_eq!(total, 3);
        assert_eq!(out[0].pid, 4);
        assert_eq!(out[0].is_system, 1);
        assert_eq!(out[1].pid, 1234);
        assert_eq!(out[1].parent_pid, 4);
        assert_eq!(out[1].session_id, 1);
    }

    #[test]
    fn rejects_truncated_process_header() {
        let mut out = [ProcessInfoRaw::default(); 1];
        assert!(parse_process_buffer(&[0; 8], &mut out).is_err());
    }

    #[test]
    fn rejects_invalid_next_entry_offset() {
        let mut bytes = fixture(&[4, 1234]);
        bytes[..4].copy_from_slice(&4u32.to_ne_bytes());
        let mut out = [ProcessInfoRaw::default(); 2];
        assert!(parse_process_buffer(&bytes, &mut out).is_err());
    }
}

/// Get a process executable path safely using OpenProcess + QueryFullProcessImageNameW.
/// Writes the path as a null-terminated UTF-16 string into `out_buf`.
/// Returns the number of characters written (excluding null), or negative on error.
///
/// # Safety
/// `out_buf` must point to at least `out_capacity` u16 elements.
#[cfg(windows)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn get_process_path_safe(pid: u32, out_buf: *mut u16, out_capacity: i32) -> i32 {
    ffi_guard!(-1i32, {
        if out_buf.is_null() || out_capacity <= 0 {
            return -1;
        }
        if pid == 0 || pid == 4 {
            return 0; // System/Idle — no path
        }

        let h = unsafe { win::OpenProcess(win::PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
        if h.is_null() {
            return -2; // access denied
        }

        let result = unsafe {
            let mut size: u32 = out_capacity as u32;
            let ok = win::QueryFullProcessImageNameW(h, 0, out_buf, &mut size);
            if ok != 0 {
                size as i32
            } else {
                -3 // query failed
            }
        };

        unsafe {
            win::CloseHandle(h as isize);
        }
        result
    })
}

/// Non-windows stub
#[cfg(not(windows))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn enumerate_processes_fast(_buffer: *mut ProcessInfoRaw, _max_count: i32) -> i32 {
    0
}

#[cfg(not(windows))]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn get_process_path_safe(_pid: u32, _out_buf: *mut u16, _out_capacity: i32) -> i32 {
    -1
}
