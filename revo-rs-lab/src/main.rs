#![cfg_attr(windows, windows_subsystem = "windows")]

#[cfg(windows)]
mod app {
    use revo_rs_lab::{MatchMode, ScanConfig, ScanProfile, scan_profile};
    use std::ptr::{null, null_mut};
    use std::sync::atomic::AtomicBool;
    use std::sync::{Mutex, OnceLock};
    use std::thread;
    use windows_sys::Win32::Foundation::{HINSTANCE, HWND, LPARAM, LRESULT, WPARAM};
    use windows_sys::Win32::System::DataExchange::{
        CloseClipboard, EmptyClipboard, OpenClipboard, SetClipboardData,
    };
    use windows_sys::Win32::System::Memory::{
        GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalUnlock,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::*;

    const ID_TERM: usize = 101;
    const ID_PROFILE: usize = 102;
    const ID_SCAN: usize = 103;
    const ID_COPY: usize = 104;
    const ID_OUTPUT: usize = 105;
    const WM_SCAN_DONE: u32 = WM_APP + 7;

    struct State {
        hwnd: usize,
        term: usize,
        profile: usize,
        scan: usize,
        output: usize,
        logs: String,
        running: bool,
    }
    static STATE: OnceLock<Mutex<State>> = OnceLock::new();

    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(Some(0)).collect()
    }
    fn state() -> &'static Mutex<State> {
        STATE.get().expect("window state not initialized")
    }

    #[allow(clippy::too_many_arguments)]
    unsafe fn child(
        parent: HWND,
        class: &str,
        title: &str,
        style: u32,
        x: i32,
        y: i32,
        w: i32,
        h: i32,
        id: usize,
        instance: HINSTANCE,
    ) -> HWND {
        let c = wide(class);
        let t = wide(title);
        unsafe {
            CreateWindowExW(
                0,
                c.as_ptr(),
                t.as_ptr(),
                WS_CHILD | WS_VISIBLE | style,
                x,
                y,
                w,
                h,
                parent,
                id as isize as _,
                instance,
                null(),
            )
        }
    }

    unsafe extern "system" fn window_proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
        match msg {
            WM_CREATE => 0,
            WM_COMMAND => {
                let id = wp & 0xffff;
                if id == ID_SCAN {
                    start_scan();
                    0
                } else if id == ID_COPY {
                    copy_logs(hwnd);
                    0
                } else {
                    unsafe { DefWindowProcW(hwnd, msg, wp, lp) }
                }
            }
            WM_SCAN_DONE => {
                let mut s = state().lock().unwrap();
                s.running = false;
                unsafe {
                    windows_sys::Win32::UI::Input::KeyboardAndMouse::EnableWindow(
                        s.scan as HWND,
                        1,
                    );
                }
                let result = s.logs.clone();
                let display = if result.len() > 55_000 {
                    format!(
                        "{}\r\n\r\n[Visualização limitada; use 'Copiar logs' para obter o log completo.]",
                        &result[..result.floor_char_boundary(55_000)]
                    )
                } else {
                    result.clone()
                };
                let text = wide(&display);
                unsafe {
                    SetWindowTextW(s.output as HWND, text.as_ptr());
                }
                0
            }
            WM_DESTROY => {
                unsafe {
                    PostQuitMessage(0);
                }
                0
            }
            _ => unsafe { DefWindowProcW(hwnd, msg, wp, lp) },
        }
    }

    fn start_scan() {
        let (term, profile, hwnd) = {
            let mut s = state().lock().unwrap();
            if s.running {
                return;
            }
            let mut buf = vec![0u16; 1024];
            let len = unsafe { GetWindowTextW(s.term as HWND, buf.as_mut_ptr(), buf.len() as i32) }
                .max(0) as usize;
            let term = String::from_utf16_lossy(&buf[..len]).trim().to_string();
            if term.is_empty() {
                return;
            }
            let selected = unsafe { SendMessageW(s.profile as HWND, CB_GETCURSEL, 0, 0) };
            let profile = match selected {
                1 => ScanProfile::Classes,
                2 => ScanProfile::Extended,
                _ => ScanProfile::General,
            };
            s.running = true;
            unsafe {
                windows_sys::Win32::UI::Input::KeyboardAndMouse::EnableWindow(s.scan as HWND, 0);
            }
            (term, profile, s.hwnd)
        };
        let status = wide("Analisando o Registro em modo somente leitura...");
        let status_hwnd = unsafe { GetDlgItem(hwnd as HWND, ID_OUTPUT as i32) };
        unsafe {
            SetWindowTextW(status_hwnd, status.as_ptr());
        }
        thread::spawn(move || {
            let cfg = ScanConfig {
                terms: vec![term.clone()],
                mode: MatchMode::Contains,
                depth_limit: 6,
                max_results: 1500,
                ..ScanConfig::default()
            };
            let start = std::time::Instant::now();
            let result = scan_profile(&cfg, profile, &AtomicBool::new(false));
            let log = match result {
                Ok(report) => {
                    let mut out = format!(
                        "Revo RS — relatório de análise\r\nTermo: {term}\r\nPerfil: {profile:?}\r\nDuração: {:.2}s\r\nChaves visitadas: {}\r\nValores visitados: {}\r\nCandidatos: {}\r\nAcesso negado: {}\r\nChaves ausentes: {}\r\nTruncado: {}\r\n\r\n",
                        start.elapsed().as_secs_f64(),
                        report.keys_visited,
                        report.values_visited,
                        report.candidates.len(),
                        report.access_denied,
                        report.missing_keys,
                        report.truncated
                    );
                    for (i, c) in report.candidates.iter().enumerate() {
                        out.push_str(&format!(
                            "{}. [{:?} / {:?}] {}",
                            i + 1,
                            c.hive,
                            c.view,
                            c.key_path
                        ));
                        if let Some(name) = &c.value_name {
                            out.push_str(&format!(" | valor: {name}"));
                        }
                        out.push_str(&format!(
                            " | origem: {:?} | termo: {} | encontrado: {}\r\n",
                            c.source, c.matched_term, c.matched_text
                        ));
                    }
                    out
                }
                Err(e) => format!("Falha na análise: {e}\r\n"),
            };
            if let Ok(mut s) = state().lock() {
                s.logs = log;
            }
            unsafe {
                let _ = PostMessageW(hwnd as HWND, WM_SCAN_DONE, 0, 0);
            }
        });
    }

    fn copy_logs(hwnd: HWND) {
        let logs = state().lock().map(|s| s.logs.clone()).unwrap_or_default();
        if logs.is_empty() {
            return;
        }
        let mut data = wide(&logs);
        unsafe {
            if OpenClipboard(hwnd) == 0 {
                return;
            }
            EmptyClipboard();
            let memory = GlobalAlloc(GMEM_MOVEABLE, data.len() * 2);
            if !memory.is_null() {
                let target = GlobalLock(memory) as *mut u16;
                if !target.is_null() {
                    std::ptr::copy_nonoverlapping(data.as_mut_ptr(), target, data.len());
                    GlobalUnlock(memory);
                    SetClipboardData(13, memory);
                }
            }
            CloseClipboard();
        }
    }

    pub fn run() {
        unsafe {
            let instance = windows_sys::Win32::System::LibraryLoader::GetModuleHandleW(null());
            let class = wide("RevoRsLabWindow");
            let wc = WNDCLASSW {
                style: CS_HREDRAW | CS_VREDRAW,
                lpfnWndProc: Some(window_proc),
                hInstance: instance,
                lpszClassName: class.as_ptr(),
                hCursor: LoadCursorW(null_mut(), IDC_ARROW),
                hbrBackground: (windows_sys::Win32::Graphics::Gdi::COLOR_WINDOW + 1) as _,
                ..std::mem::zeroed()
            };
            RegisterClassW(&wc);
            let title = wide("Revo RS — Analisador de resíduos (somente leitura)");
            let hwnd = CreateWindowExW(
                0,
                class.as_ptr(),
                title.as_ptr(),
                WS_OVERLAPPEDWINDOW | WS_VISIBLE,
                CW_USEDEFAULT,
                CW_USEDEFAULT,
                900,
                650,
                null_mut(),
                null_mut(),
                instance,
                null(),
            );
            if hwnd.is_null() {
                return;
            }
            let label = child(
                hwnd,
                "STATIC",
                "Nome do programa ou termo para procurar:",
                WS_TABSTOP,
                20,
                20,
                320,
                24,
                0,
                instance,
            );
            let term = child(
                hwnd,
                "EDIT",
                "7-Zip",
                WS_BORDER | ES_AUTOHSCROLL as u32 | WS_TABSTOP,
                20,
                48,
                360,
                28,
                ID_TERM,
                instance,
            );
            let profile_label = child(
                hwnd,
                "STATIC",
                "Família de análise:",
                WS_TABSTOP,
                405,
                20,
                180,
                24,
                0,
                instance,
            );
            let profile = child(
                hwnd,
                "COMBOBOX",
                "",
                CBS_DROPDOWNLIST as u32 | WS_VSCROLL | WS_TABSTOP,
                405,
                48,
                220,
                160,
                ID_PROFILE,
                instance,
            );
            for item in ["Geral", "Classes", "Estendido"] {
                let v = wide(item);
                SendMessageW(profile, CB_ADDSTRING, 0, v.as_ptr() as isize);
            }
            SendMessageW(profile, CB_SETCURSEL, 0, 0);
            let scan_button = child(
                hwnd,
                "BUTTON",
                "Iniciar análise",
                BS_DEFPUSHBUTTON as u32 | WS_TABSTOP,
                650,
                46,
                130,
                32,
                ID_SCAN,
                instance,
            );
            let copy_button = child(
                hwnd,
                "BUTTON",
                "Copiar logs",
                BS_PUSHBUTTON as u32 | WS_TABSTOP,
                785,
                46,
                95,
                32,
                ID_COPY,
                instance,
            );
            let output = child(
                hwnd,
                "EDIT",
                "Pronto. A análise apenas consulta o Registro; nenhuma chave será alterada ou removida.",
                ES_MULTILINE as u32
                    | ES_AUTOVSCROLL as u32
                    | ES_READONLY as u32
                    | WS_VSCROLL
                    | WS_HSCROLL
                    | WS_BORDER,
                20,
                100,
                860,
                490,
                ID_OUTPUT,
                instance,
            );
            let _ = (label, profile_label, copy_button);
            STATE
                .set(Mutex::new(State {
                    hwnd: hwnd as usize,
                    term: term as usize,
                    profile: profile as usize,
                    scan: scan_button as usize,
                    output: output as usize,
                    logs: String::new(),
                    running: false,
                }))
                .ok();
            let mut msg = std::mem::zeroed();
            while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }
}

#[cfg(windows)]
fn main() {
    app::run();
}

#[cfg(not(windows))]
fn main() {
    eprintln!("Este aplicativo requer Windows.");
}
