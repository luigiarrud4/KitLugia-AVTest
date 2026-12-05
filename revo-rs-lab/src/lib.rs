#![cfg(windows)]

//! Auditable, read-only Windows Registry scanner. The only Registry writes in
//! this crate are isolated test fixtures below HKCU\\Software\\RevoRsLab.

use serde::Serialize;
use std::ptr::{null, null_mut};
use std::sync::atomic::{AtomicBool, Ordering};
use windows_sys::Win32::Foundation::{ERROR_NO_MORE_ITEMS, ERROR_SUCCESS};
use windows_sys::Win32::Globalization::{
    CSTR_EQUAL, CompareStringOrdinal, FIND_FROMSTART, FindStringOrdinal,
};
use windows_sys::Win32::System::Environment::ExpandEnvironmentStringsW;
use windows_sys::Win32::System::Registry::{
    HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_32KEY, KEY_WOW64_64KEY,
    REG_EXPAND_SZ, REG_MULTI_SZ, REG_SZ, RegCloseKey, RegEnumKeyExW, RegEnumValueW, RegOpenKeyExW,
    RegQueryValueExW,
};

const ERROR_ACCESS_DENIED: u32 = 5;
const ERROR_FILE_NOT_FOUND: u32 = 2;
const ERROR_MORE_DATA: u32 = 234;
const MAX_NAME_UNITS: usize = 32_768;
const MAX_VALUE_BYTES: usize = 16 * 1024 * 1024;

#[derive(Debug, Clone, Copy, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Hive {
    CurrentUser,
    LocalMachine,
}
impl Hive {
    fn handle(self) -> HKEY {
        match self {
            Self::CurrentUser => HKEY_CURRENT_USER,
            Self::LocalMachine => HKEY_LOCAL_MACHINE,
        }
    }
}

#[derive(Debug, Clone, Copy, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum RegistryView {
    Native,
    View32,
    View64,
}
impl RegistryView {
    fn flag(self) -> u32 {
        match self {
            Self::Native => 0,
            Self::View32 => KEY_WOW64_32KEY,
            Self::View64 => KEY_WOW64_64KEY,
        }
    }
}

#[derive(Debug, Clone, Copy, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum MatchMode {
    Equals,
    Contains,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ScanProfile {
    General,
    Classes,
    Extended,
}

#[derive(Debug, Clone)]
pub struct ScanTarget {
    pub hive: Hive,
    pub path: &'static str,
    pub view: RegistryView,
    pub depth_limit: u32,
}

#[derive(Debug, Clone)]
pub struct ScanConfig {
    pub hive: Hive,
    pub root: String,
    pub view: RegistryView,
    pub terms: Vec<String>,
    pub path_segment_terms: Vec<String>,
    pub required_path_segments: usize,
    pub mode: MatchMode,
    pub match_subkey_names: bool,
    pub match_value_names: bool,
    pub match_value_data: bool,
    pub expand_environment: bool,
    pub depth_limit: u32,
    pub max_results: usize,
    pub exclusions: Vec<String>,
}
impl Default for ScanConfig {
    fn default() -> Self {
        Self {
            hive: Hive::CurrentUser,
            root: String::new(),
            view: RegistryView::Native,
            terms: Vec::new(),
            path_segment_terms: Vec::new(),
            required_path_segments: 0,
            mode: MatchMode::Contains,
            match_subkey_names: true,
            match_value_names: true,
            match_value_data: true,
            expand_environment: true,
            depth_limit: 8,
            max_results: 10_000,
            exclusions: Vec::new(),
        }
    }
}

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum MatchSource {
    SubkeyName,
    ValueName,
    ValueData,
    PathSegments,
}
#[derive(Debug, Clone, Serialize)]
pub struct Candidate {
    pub hive: Hive,
    pub view: RegistryView,
    pub key_path: String,
    pub value_name: Option<String>,
    pub value_type: Option<u32>,
    pub raw_data_hex: Option<String>,
    pub matched_text: String,
    pub matched_term: String,
    pub source: MatchSource,
    pub depth: u32,
}
#[derive(Debug, Default, Serialize)]
pub struct ScanReport {
    pub candidates: Vec<Candidate>,
    pub keys_visited: u64,
    pub values_visited: u64,
    pub access_denied: u64,
    pub missing_keys: u64,
    pub cancelled: bool,
    pub truncated: bool,
}
#[derive(Debug)]
pub struct ScanError {
    pub operation: &'static str,
    pub win32_code: u32,
}
impl std::fmt::Display for ScanError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            f,
            "{} failed with Win32 error {}",
            self.operation, self.win32_code
        )
    }
}
impl std::error::Error for ScanError {}

struct Key(HKEY);
impl Drop for Key {
    fn drop(&mut self) {
        unsafe {
            RegCloseKey(self.0);
        }
    }
}
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}
fn from_wide(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}
fn matches(haystack: &str, terms: &[String], mode: MatchMode) -> Option<String> {
    let source: Vec<u16> = haystack.encode_utf16().collect();
    terms
        .iter()
        .find(|term| {
            let needle: Vec<u16> = term.encode_utf16().collect();
            if needle.is_empty() {
                return false;
            }
            unsafe {
                match mode {
                    MatchMode::Equals => {
                        CompareStringOrdinal(
                            source.as_ptr(),
                            source.len() as i32,
                            needle.as_ptr(),
                            needle.len() as i32,
                            1,
                        ) == CSTR_EQUAL
                    }
                    MatchMode::Contains => {
                        FindStringOrdinal(
                            FIND_FROMSTART,
                            source.as_ptr(),
                            source.len() as i32,
                            needle.as_ptr(),
                            needle.len() as i32,
                            1,
                        ) >= 0
                    }
                }
            }
        })
        .cloned()
}
fn excluded(path: &str, exclusions: &[String], mode: MatchMode) -> bool {
    exclusions
        .iter()
        .any(|x| matches(path, std::slice::from_ref(x), mode).is_some())
}

pub fn scan(config: &ScanConfig, cancel: &AtomicBool) -> Result<ScanReport, ScanError> {
    if config.root.is_empty()
        || (config.terms.iter().all(|t| t.is_empty())
            && (config.required_path_segments == 0 || config.path_segment_terms.is_empty()))
    {
        return Err(ScanError {
            operation: "validate scan configuration",
            win32_code: 87,
        });
    }
    let root = wide(&config.root);
    let mut handle: HKEY = null_mut();
    let status = unsafe {
        RegOpenKeyExW(
            config.hive.handle(),
            root.as_ptr(),
            0,
            KEY_READ | config.view.flag(),
            &mut handle,
        )
    };
    if status != ERROR_SUCCESS {
        return Err(ScanError {
            operation: "RegOpenKeyExW",
            win32_code: status,
        });
    }
    let mut report = ScanReport::default();
    let mut path = config.root.trim_matches('\\').to_string();
    walk(Key(handle), &mut path, 0, config, cancel, &mut report);
    Ok(report)
}

/// Evidence-backed subsets of Revo's scan families. These names describe
/// families, not the product's Safe/Moderate/Advanced UI labels.
pub fn profile_targets(profile: ScanProfile) -> Vec<ScanTarget> {
    let mut targets = Vec::new();
    let mut add = |hive, path, view, depth_limit| {
        targets.push(ScanTarget {
            hive,
            path,
            view,
            depth_limit,
        });
    };
    let views = [RegistryView::View64, RegistryView::View32];
    match profile {
        ScanProfile::General => {
            for hive in [Hive::CurrentUser, Hive::LocalMachine] {
                for view in views {
                    for path in [
                        "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall",
                        "Software\\Microsoft\\Windows\\CurrentVersion\\App Paths",
                        "Software\\RegisteredApplications",
                        "Software\\Clients",
                    ] {
                        add(hive, path, view, 5);
                    }
                }
            }
            for view in views {
                for path in [
                    "Software\\Microsoft\\Windows\\CurrentVersion\\Installer\\UserData",
                    "Software\\Classes\\Installer\\Products",
                    "Software\\Classes\\Installer\\Patches",
                    "Software\\Classes\\Installer\\UpgradeCodes",
                ] {
                    add(Hive::LocalMachine, path, view, 5);
                }
            }
        }
        ScanProfile::Classes => {
            for hive in [Hive::CurrentUser, Hive::LocalMachine] {
                for view in views {
                    for path in [
                        "Software\\Classes\\Applications",
                        "Software\\Classes\\CLSID",
                        "Software\\Classes\\AppID",
                        "Software\\Classes\\Interface",
                        "Software\\Classes\\TypeLib",
                        "Software\\Classes\\Record",
                        "Software\\Classes\\MIME\\Database\\Content Type",
                        "Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions",
                        "Software\\Microsoft\\Windows\\CurrentVersion\\Ext",
                    ] {
                        add(hive, path, view, 6);
                    }
                }
            }
        }
        ScanProfile::Extended => {
            for hive in [Hive::CurrentUser, Hive::LocalMachine] {
                for view in views {
                    for path in [
                        "Software\\Microsoft\\Windows NT\\CurrentVersion\\Schedule\\TaskCache\\Tree",
                        "Software\\Microsoft\\Windows NT\\CurrentVersion\\Schedule\\TaskCache\\Tasks",
                        "Software\\Microsoft\\Windows NT\\CurrentVersion\\Schedule\\TaskCache\\Plain",
                        "Software\\Microsoft\\Windows NT\\CurrentVersion\\Schedule\\TaskCache\\Logon",
                        "Software\\Microsoft\\Windows NT\\CurrentVersion\\Schedule\\TaskCache\\Boot",
                    ] {
                        add(hive, path, view, 5);
                    }
                }
            }
            add(
                Hive::LocalMachine,
                "System\\CurrentControlSet\\Services",
                RegistryView::Native,
                5,
            );
            add(
                Hive::LocalMachine,
                "System\\CurrentControlSet\\Services\\Eventlog\\Application",
                RegistryView::Native,
                4,
            );
            add(
                Hive::LocalMachine,
                "System\\CurrentControlSet\\Services\\Eventlog\\System",
                RegistryView::Native,
                4,
            );
            add(
                Hive::LocalMachine,
                "Software\\Microsoft\\Windows\\CurrentVersion\\Control Panel\\Cpls",
                RegistryView::Native,
                3,
            );
            add(
                Hive::LocalMachine,
                "Software\\Microsoft\\Windows\\CurrentVersion\\SharedDLLs",
                RegistryView::View64,
                3,
            );
            add(
                Hive::LocalMachine,
                "Software\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\SharedDLLs",
                RegistryView::Native,
                3,
            );
        }
    }
    targets
}

pub fn scan_profile(
    config: &ScanConfig,
    profile: ScanProfile,
    cancel: &AtomicBool,
) -> Result<ScanReport, ScanError> {
    if config.terms.iter().all(|t| t.is_empty())
        && (config.required_path_segments == 0 || config.path_segment_terms.is_empty())
    {
        return Err(ScanError {
            operation: "validate scan profile",
            win32_code: 87,
        });
    }
    let mut combined = ScanReport::default();
    for target in profile_targets(profile) {
        if cancel.load(Ordering::Relaxed) {
            combined.cancelled = true;
            break;
        }
        let mut pass = config.clone();
        pass.hive = target.hive;
        pass.root = target.path.to_string();
        pass.view = target.view;
        pass.depth_limit = target.depth_limit.min(config.depth_limit);
        match scan(&pass, cancel) {
            Ok(report) => {
                combined.keys_visited += report.keys_visited;
                combined.values_visited += report.values_visited;
                combined.access_denied += report.access_denied;
                combined.missing_keys += report.missing_keys;
                combined.cancelled |= report.cancelled;
                combined.truncated |= report.truncated;
                combined.candidates.extend(report.candidates);
                if combined.candidates.len() >= config.max_results {
                    combined.candidates.truncate(config.max_results);
                    combined.truncated = true;
                    break;
                }
            }
            Err(error) if error.win32_code == ERROR_FILE_NOT_FOUND => combined.missing_keys += 1,
            Err(error) if error.win32_code == ERROR_ACCESS_DENIED => combined.access_denied += 1,
            Err(error) => return Err(error),
        }
    }
    Ok(combined)
}

fn walk(
    key: Key,
    path: &mut String,
    depth: u32,
    cfg: &ScanConfig,
    cancel: &AtomicBool,
    out: &mut ScanReport,
) {
    if cancel.load(Ordering::Relaxed) {
        out.cancelled = true;
        return;
    }
    if out.candidates.len() >= cfg.max_results {
        out.truncated = true;
        return;
    }
    out.keys_visited += 1;
    let mut index = 0u32;
    loop {
        if cancel.load(Ordering::Relaxed) {
            out.cancelled = true;
            return;
        }
        let mut name = vec![0u16; MAX_NAME_UNITS];
        let mut name_len = (name.len() - 1) as u32;
        let status = unsafe {
            RegEnumValueW(
                key.0,
                index,
                name.as_mut_ptr(),
                &mut name_len,
                null(),
                null_mut(),
                null_mut(),
                null_mut(),
            )
        };
        if status == ERROR_NO_MORE_ITEMS {
            break;
        }
        if status != ERROR_SUCCESS && status != ERROR_MORE_DATA {
            break;
        }
        name.truncate(name_len as usize);
        let value_name = String::from_utf16_lossy(&name);
        out.values_visited += 1;
        if cfg.match_value_names
            && let Some(term) = matches(&value_name, &cfg.terms, cfg.mode)
        {
            push_candidate(
                out,
                cfg,
                path,
                Some(value_name.clone()),
                None,
                None,
                value_name.clone(),
                term,
                MatchSource::ValueName,
                depth,
            );
        }
        if cfg.match_value_data && out.candidates.len() < cfg.max_results {
            let mut value_type = 0u32;
            let mut bytes = vec![0u8; 1_048_576];
            let mut byte_len = bytes.len() as u32;
            let value_w = wide(&value_name);
            let q = unsafe {
                RegQueryValueExW(
                    key.0,
                    value_w.as_ptr(),
                    null(),
                    &mut value_type,
                    bytes.as_mut_ptr(),
                    &mut byte_len,
                )
            };
            if q == ERROR_SUCCESS {
                bytes.truncate(byte_len as usize);
                inspect_data(out, cfg, path, &value_name, value_type, &bytes, depth);
            } else if q == ERROR_MORE_DATA && (byte_len as usize) <= MAX_VALUE_BYTES {
                bytes.resize(byte_len as usize, 0);
                let q2 = unsafe {
                    RegQueryValueExW(
                        key.0,
                        value_w.as_ptr(),
                        null(),
                        &mut value_type,
                        bytes.as_mut_ptr(),
                        &mut byte_len,
                    )
                };
                if q2 == ERROR_SUCCESS {
                    bytes.truncate(byte_len as usize);
                    inspect_data(out, cfg, path, &value_name, value_type, &bytes, depth);
                }
            }
        }
        index += 1;
        if out.candidates.len() >= cfg.max_results {
            out.truncated = true;
            return;
        }
    }
    if depth >= cfg.depth_limit {
        return;
    }
    index = 0;
    loop {
        if cancel.load(Ordering::Relaxed) {
            out.cancelled = true;
            return;
        }
        let mut name = vec![0u16; 256];
        let mut name_len = (name.len() - 1) as u32;
        let mut status = unsafe {
            RegEnumKeyExW(
                key.0,
                index,
                name.as_mut_ptr(),
                &mut name_len,
                null(),
                null_mut(),
                null_mut(),
                null_mut(),
            )
        };
        if status == ERROR_NO_MORE_ITEMS {
            break;
        }
        if status == ERROR_MORE_DATA {
            name.resize(MAX_NAME_UNITS, 0);
            name_len = (name.len() - 1) as u32;
            status = unsafe {
                RegEnumKeyExW(
                    key.0,
                    index,
                    name.as_mut_ptr(),
                    &mut name_len,
                    null(),
                    null_mut(),
                    null_mut(),
                    null_mut(),
                )
            };
        }
        if status != ERROR_SUCCESS {
            break;
        }
        name.truncate(name_len as usize);
        let child_name = String::from_utf16_lossy(&name);
        let child_path = format!("{}\\{}", path, child_name);
        if excluded(&child_path, &cfg.exclusions, cfg.mode) {
            index += 1;
            continue;
        }
        if cfg.match_subkey_names
            && let Some(term) = matches(&child_name, &cfg.terms, cfg.mode)
        {
            push_candidate(
                out,
                cfg,
                &child_path,
                None,
                None,
                None,
                child_name.clone(),
                term,
                MatchSource::SubkeyName,
                depth + 1,
            );
        }
        if cfg.required_path_segments > 0
            && let Some(matched) = match_path_segments(
                &child_path,
                &cfg.path_segment_terms,
                cfg.required_path_segments,
            )
        {
            push_candidate(
                out,
                cfg,
                &child_path,
                None,
                None,
                None,
                child_path.clone(),
                matched.join("; "),
                MatchSource::PathSegments,
                depth + 1,
            );
        }
        let child_w = wide(&child_name);
        let mut child: HKEY = null_mut();
        let open = unsafe {
            RegOpenKeyExW(
                key.0,
                child_w.as_ptr(),
                0,
                KEY_READ | cfg.view.flag(),
                &mut child,
            )
        };
        if open == ERROR_SUCCESS {
            let old_len = path.len();
            path.push('\\');
            path.push_str(&child_name);
            walk(Key(child), path, depth + 1, cfg, cancel, out);
            path.truncate(old_len);
        } else if open == ERROR_ACCESS_DENIED {
            out.access_denied += 1;
        } else if open == ERROR_FILE_NOT_FOUND {
            out.missing_keys += 1;
        }
        index += 1;
        if out.candidates.len() >= cfg.max_results {
            out.truncated = true;
            return;
        }
    }
}

fn inspect_data(
    out: &mut ScanReport,
    cfg: &ScanConfig,
    path: &str,
    name: &str,
    kind: u32,
    bytes: &[u8],
    depth: u32,
) {
    for text in decode_text(kind, bytes, cfg.expand_environment) {
        if let Some(term) = matches(&text, &cfg.terms, cfg.mode) {
            push_candidate(
                out,
                cfg,
                path,
                Some(name.to_string()),
                Some(kind),
                Some(hex(bytes)),
                text,
                term,
                MatchSource::ValueData,
                depth,
            );
            break;
        }
    }
}
#[allow(clippy::too_many_arguments)]
fn push_candidate(
    out: &mut ScanReport,
    cfg: &ScanConfig,
    path: &str,
    value_name: Option<String>,
    value_type: Option<u32>,
    raw_data_hex: Option<String>,
    matched_text: String,
    matched_term: String,
    source: MatchSource,
    depth: u32,
) {
    if out.candidates.len() >= cfg.max_results {
        out.truncated = true;
        return;
    }
    out.candidates.push(Candidate {
        hive: cfg.hive,
        view: cfg.view,
        key_path: path.to_string(),
        value_name,
        value_type,
        raw_data_hex,
        matched_text,
        matched_term,
        source,
        depth,
    });
}
fn decode_text(kind: u32, bytes: &[u8], expand: bool) -> Vec<String> {
    if bytes.len() < 2 || !bytes.len().is_multiple_of(2) {
        return Vec::new();
    }
    let words: Vec<u16> = bytes
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    match kind {
        REG_SZ => vec![from_wide(&words)],
        REG_EXPAND_SZ => {
            let raw = from_wide(&words);
            if expand {
                vec![expand_env(&raw)]
            } else {
                vec![raw]
            }
        }
        REG_MULTI_SZ => words
            .split(|&w| w == 0)
            .filter(|s| !s.is_empty())
            .map(String::from_utf16_lossy)
            .collect(),
        _ => Vec::new(),
    }
}
fn expand_env(value: &str) -> String {
    let input = wide(value);
    let needed = unsafe { ExpandEnvironmentStringsW(input.as_ptr(), null_mut(), 0) } as usize;
    if needed == 0 || needed > MAX_NAME_UNITS {
        return value.to_string();
    }
    let mut output = vec![0u16; needed];
    let written =
        unsafe { ExpandEnvironmentStringsW(input.as_ptr(), output.as_mut_ptr(), needed as u32) }
            as usize;
    if written == 0 || written > output.len() {
        value.to_string()
    } else {
        from_wide(&output)
    }
}
fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

/// Mirrors `sub_140183590`: split a registry path into backslash-delimited
/// segments, compare each segment exactly (Windows ordinal, ignore-case),
/// consume each matched pattern at most once, and stop at the required count.
pub fn match_path_segments(
    path: &str,
    patterns: &[String],
    required: usize,
) -> Option<Vec<String>> {
    if required == 0 || patterns.is_empty() {
        return None;
    }
    let mut remaining = patterns.to_vec();
    let mut matched = Vec::new();
    for segment in path.split('\\').filter(|s| !s.is_empty()) {
        if let Some(index) = remaining.iter().position(|term| {
            matches(segment, std::slice::from_ref(term), MatchMode::Equals).is_some()
        }) {
            matched.push(remaining.remove(index));
            if matched.len() >= required {
                return Some(matched);
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};
    use windows_sys::Win32::System::Registry::{
        REG_OPTION_NON_VOLATILE, RegCreateKeyExW, RegDeleteTreeW, RegSetValueExW,
    };
    struct Fixture {
        path: String,
    }
    impl Fixture {
        fn new() -> Self {
            let nonce = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos();
            let path = format!("Software\\RevoRsLabTests_{nonce}");
            let p = wide(&path);
            let mut h: HKEY = null_mut();
            let mut disposition = 0u32;
            let status = unsafe {
                RegCreateKeyExW(
                    HKEY_CURRENT_USER,
                    p.as_ptr(),
                    0,
                    null(),
                    REG_OPTION_NON_VOLATILE,
                    KEY_READ | 0x0002,
                    null(),
                    &mut h,
                    &mut disposition,
                )
            };
            assert_eq!(status, ERROR_SUCCESS);
            unsafe {
                RegCloseKey(h);
            }
            let sub = format!("{path}\\Child Product");
            let s = wide(&sub);
            let mut h2: HKEY = null_mut();
            let status = unsafe {
                RegCreateKeyExW(
                    HKEY_CURRENT_USER,
                    s.as_ptr(),
                    0,
                    null(),
                    REG_OPTION_NON_VOLATILE,
                    KEY_READ | 0x0002,
                    null(),
                    &mut h2,
                    &mut disposition,
                )
            };
            assert_eq!(status, ERROR_SUCCESS);
            let val = wide("InstallPath");
            let data = wide("C:\\Apps\\Example Product");
            let status = unsafe {
                RegSetValueExW(
                    h2,
                    val.as_ptr(),
                    0,
                    REG_SZ,
                    data.as_ptr().cast::<u8>(),
                    (data.len() * 2) as u32,
                )
            };
            assert_eq!(status, ERROR_SUCCESS);
            unsafe {
                RegCloseKey(h2);
            }
            Self { path }
        }
    }
    impl Drop for Fixture {
        fn drop(&mut self) {
            let p = wide(&self.path);
            unsafe {
                RegDeleteTreeW(HKEY_CURRENT_USER, p.as_ptr());
            }
        }
    }
    #[test]
    fn finds_value_data_case_insensitive_and_recurses() {
        let fx = Fixture::new();
        let cfg = ScanConfig {
            root: fx.path.clone(),
            terms: vec!["example product".into()],
            depth_limit: 4,
            ..Default::default()
        };
        let report = scan(&cfg, &AtomicBool::new(false)).unwrap();
        assert!(report.keys_visited >= 2);
        assert!(
            report
                .candidates
                .iter()
                .any(|c| c.source == MatchSource::ValueData)
        );
    }

    #[test]
    fn matches_value_names_and_subkey_names_independently() {
        let fx = Fixture::new();
        let value_cfg = ScanConfig {
            root: fx.path.clone(),
            terms: vec!["installpath".into()],
            match_subkey_names: false,
            match_value_data: false,
            ..Default::default()
        };
        let value_report = scan(&value_cfg, &AtomicBool::new(false)).unwrap();
        assert!(
            value_report
                .candidates
                .iter()
                .any(|c| c.source == MatchSource::ValueName)
        );

        let key_cfg = ScanConfig {
            root: fx.path.clone(),
            terms: vec!["child product".into()],
            match_value_names: false,
            match_value_data: false,
            ..Default::default()
        };
        let key_report = scan(&key_cfg, &AtomicBool::new(false)).unwrap();
        assert!(
            key_report
                .candidates
                .iter()
                .any(|c| c.source == MatchSource::SubkeyName)
        );
    }

    #[test]
    fn depth_limit_prevents_descendant_matches() {
        let fx = Fixture::new();
        let cfg = ScanConfig {
            root: fx.path.clone(),
            terms: vec!["example product".into()],
            depth_limit: 0,
            ..Default::default()
        };
        let report = scan(&cfg, &AtomicBool::new(false)).unwrap();
        assert_eq!(report.keys_visited, 1);
        assert!(report.candidates.is_empty());
    }
    #[test]
    fn equality_does_not_behave_like_contains() {
        assert!(
            matches(
                "Example Product Suite",
                &["example product".into()],
                MatchMode::Equals
            )
            .is_none()
        );
        assert!(
            matches(
                "Example Product Suite",
                &["example product".into()],
                MatchMode::Contains
            )
            .is_some()
        );
    }

    #[test]
    fn windows_ordinal_matching_handles_unicode_case() {
        assert!(matches("ÄPFEL Produkt", &["äpfel".into()], MatchMode::Contains).is_some());
        assert!(matches("ÄPFEL", &["äpfel".into()], MatchMode::Equals).is_some());
    }

    #[test]
    fn path_segment_match_consumes_each_pattern_once_and_ignores_order() {
        let patterns = vec!["7-Zip".into(), "Uninstall".into(), "7-Zip".into()];
        let matched = match_path_segments(
            "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\7-Zip",
            &["Uninstall".into(), "7-Zip".into()],
            2,
        )
        .unwrap();
        assert_eq!(matched.len(), 2);
        assert!(match_path_segments("Software\\7-Zip\\Other", &patterns, 2).is_none());
        assert!(match_path_segments("Software\\7-Zip\\Other", &patterns[..1], 2).is_none());
    }
    #[test]
    fn decodes_multi_sz_and_expanded_string() {
        let multi = ["one", "two"]
            .iter()
            .flat_map(|s| s.encode_utf16().chain([0]))
            .chain([0])
            .flat_map(u16::to_le_bytes)
            .collect::<Vec<_>>();
        assert_eq!(decode_text(REG_MULTI_SZ, &multi, false), vec!["one", "two"]);
        let exp = wide("%SystemRoot%");
        let bytes = exp.iter().flat_map(|w| w.to_le_bytes()).collect::<Vec<_>>();
        let values = decode_text(REG_EXPAND_SZ, &bytes, true);
        assert_eq!(values.len(), 1);
        assert!(!values[0].contains("%SystemRoot%"));
    }
    #[test]
    fn cancellation_is_observed_before_enumeration() {
        let fx = Fixture::new();
        let cancel = AtomicBool::new(true);
        let cfg = ScanConfig {
            root: fx.path.clone(),
            terms: vec!["x".into()],
            ..Default::default()
        };
        let report = scan(&cfg, &cancel).unwrap();
        assert!(report.cancelled);
        assert_eq!(report.keys_visited, 0);
    }
    #[test]
    fn invalid_config_is_rejected() {
        assert!(scan(&ScanConfig::default(), &AtomicBool::new(false)).is_err());
    }
    #[test]
    fn exclusions_are_case_insensitive() {
        assert!(excluded(
            "Software\\Vendor\\Cache",
            &["vendor".into()],
            MatchMode::Contains
        ));
        assert!(!excluded(
            "Software\\Vendor\\Cache",
            &["other".into()],
            MatchMode::Contains
        ));
    }

    #[test]
    fn evidence_profiles_have_distinct_root_families_and_both_views() {
        let general = profile_targets(ScanProfile::General);
        let classes = profile_targets(ScanProfile::Classes);
        let extended = profile_targets(ScanProfile::Extended);
        assert!(general.iter().any(|t| t.path.ends_with("Uninstall")));
        assert!(classes.iter().any(|t| t.path.ends_with("CLSID")));
        assert!(extended.iter().any(|t| t.path.ends_with("Services")));
        assert!(general.iter().any(|t| t.view == RegistryView::View32));
        assert!(general.iter().any(|t| t.view == RegistryView::View64));
        assert_ne!(general.len(), classes.len());
    }
}
