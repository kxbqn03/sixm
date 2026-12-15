//! Win32 cursor capture/release, non-blocking focus restoration, and async in-game IME suppression.

#[cfg(windows)]
mod imp {
    use std::ptr::null;
    use std::sync::{Mutex, OnceLock};
    use std::time::{Duration, Instant};

    use windows_sys::Win32::Foundation::{HWND, LPARAM, WPARAM};
    use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryW};
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        ClipCursor, EnumWindows, GA_ROOT, GetAncestor, GetClassNameW, GetForegroundWindow,
        GetWindowThreadProcessId, IDC_ARROW, IsWindow, LoadCursorW, PostMessageW, SetCursor,
        SetForegroundWindow, ShowCursor,
    };

    pub(crate) const WM_IME_CONTROL: u32 = 0x0283;
    pub(crate) const IMC_SETOPENSTATUS: usize = 0x0006;
    const IME_CHECK_EVERY: Duration = Duration::from_secs(2);
    const MAX_SHOW_STEPS: i32 = 8;

    type FnImmGetDefaultImeWnd = unsafe extern "system" fn(HWND) -> HWND;

    struct Imm32 {
        get_default_ime_wnd: FnImmGetDefaultImeWnd,
    }

    // SAFETY: Function pointer inside `imm32.dll` stays valid for the process lifetime.
    unsafe impl Send for Imm32 {}
    unsafe impl Sync for Imm32 {}

    fn imm32() -> Option<&'static Imm32> {
        static IMM: OnceLock<Option<Imm32>> = OnceLock::new();
        IMM.get_or_init(|| unsafe {
            let name: Vec<u16> = "imm32.dll\0".encode_utf16().collect();
            let hmod = LoadLibraryW(name.as_ptr());
            if hmod.is_null() {
                return None;
            }
            let get_default_ime_wnd = GetProcAddress(hmod, c"ImmGetDefaultIMEWnd".as_ptr().cast())?;
            Some(Imm32 {
                get_default_ime_wnd: std::mem::transmute::<_, FnImmGetDefaultImeWnd>(
                    get_default_ime_wnd,
                ),
            })
        })
        .as_ref()
    }

    unsafe extern "system" fn enum_game_hwnd(h: HWND, arg: LPARAM) -> i32 {
        let mut pid = 0;
        let mut class = [0u16; 32];
        unsafe {
            GetWindowThreadProcessId(h, &mut pid);
            if pid != std::process::id() || GetAncestor(h, GA_ROOT) != h {
                return 1;
            }
            let n = GetClassNameW(h, class.as_mut_ptr(), class.len() as i32).max(0) as usize;
            if ["sgaWindowClass", "larp"]
                .iter()
                .any(|name| name.encode_utf16().eq(class[..n].iter().copied()))
            {
                *(arg as *mut HWND) = h;
                return 0;
            }
        }
        1
    }

    #[derive(Default)]
    struct State {
        game_hwnd: Option<usize>,
        cursor_released: bool,
        show_delta: i32,
        last_ime_check: Option<Instant>,
    }

    static STATE: Mutex<State> = Mutex::new(State {
        game_hwnd: None,
        cursor_released: false,
        show_delta: 0,
        last_ime_check: None,
    });

    fn game_hwnd(state: &mut State) -> Option<HWND> {
        if let Some(raw) = state.game_hwnd {
            let hwnd = raw as HWND;
            if unsafe { IsWindow(hwnd) } != 0 {
                return Some(hwnd);
            }
            state.game_hwnd = None;
        }
        let mut found: HWND = std::ptr::null_mut();
        unsafe {
            EnumWindows(Some(enum_game_hwnd), (&mut found as *mut HWND) as LPARAM);
        }
        if found.is_null() {
            None
        } else {
            state.game_hwnd = Some(found as usize);
            Some(found)
        }
    }

    fn enforce_ime_disabled(hwnd: HWND) {
        let Some(imm) = imm32() else {
            return;
        };
        unsafe {
            let ime_wnd = (imm.get_default_ime_wnd)(hwnd);
            if !ime_wnd.is_null() {
                let _ = PostMessageW(ime_wnd, WM_IME_CONTROL, IMC_SETOPENSTATUS as WPARAM, 0);
            }
        }
    }

    fn restore_focus_to_game(hwnd: HWND) {
        unsafe {
            let _ = SetForegroundWindow(hwnd);
        }
    }

    fn release_cursor_for_ui(state: &mut State) {
        unsafe {
            let _ = ClipCursor(null());
            let mut steps = 0;
            while steps < MAX_SHOW_STEPS {
                let count = ShowCursor(1);
                steps += 1;
                if count >= 0 {
                    break;
                }
            }
            state.show_delta = clamp_show_delta(state.show_delta + steps);
            let arrow = LoadCursorW(std::ptr::null_mut(), IDC_ARROW);
            if !arrow.is_null() {
                let _ = SetCursor(arrow);
            }
        }
        state.cursor_released = true;
    }

    fn restore_cursor_count(state: &mut State) {
        let count = state.show_delta;
        state.show_delta = 0;
        for _ in 0..count {
            unsafe {
                ShowCursor(0);
            }
        }
    }

    pub fn tick(need_cursor: bool) {
        let mut s = STATE.lock().unwrap_or_else(|e| e.into_inner());
        let hwnd = game_hwnd(&mut s);

        if need_cursor {
            if !s.cursor_released {
                release_cursor_for_ui(&mut s);
            } else {
                unsafe {
                    let _ = ClipCursor(null());
                }
            }
            return;
        }

        let closing_ui = s.cursor_released;
        if closing_ui {
            restore_cursor_count(&mut s);
            s.cursor_released = false;
            if let Some(hwnd) = hwnd {
                restore_focus_to_game(hwnd);
                enforce_ime_disabled(hwnd);
                s.last_ime_check = Some(Instant::now());
            }
            return;
        }

        if let Some(hwnd) = hwnd
            && unsafe { GetForegroundWindow() == hwnd }
            && s.last_ime_check
                .is_none_or(|t| t.elapsed() >= IME_CHECK_EVERY)
        {
            enforce_ime_disabled(hwnd);
            s.last_ime_check = Some(Instant::now());
        }
    }

    pub fn restore_on_unload() {
        let mut s = STATE.lock().unwrap_or_else(|e| e.into_inner());
        restore_cursor_count(&mut s);
        s.cursor_released = false;
    }

    pub(crate) fn clamp_show_delta(delta: i32) -> i32 {
        delta.clamp(0, MAX_SHOW_STEPS * 2)
    }
}

#[cfg(not(windows))]
mod imp {
    pub(crate) const WM_IME_CONTROL: u32 = 0x0283;
    pub(crate) const IMC_SETOPENSTATUS: usize = 0x0006;

    pub fn tick(_need_cursor: bool) {}
    pub fn restore_on_unload() {}
    pub(crate) fn clamp_show_delta(delta: i32) -> i32 {
        delta.clamp(0, 16)
    }
}

pub use imp::{restore_on_unload, tick};

#[cfg(test)]
mod tests {
    use super::imp::{IMC_SETOPENSTATUS, WM_IME_CONTROL, clamp_show_delta};

    #[test]
    fn show_delta_is_clamped_safely() {
        assert_eq!(clamp_show_delta(-3), 0);
        assert_eq!(clamp_show_delta(2), 2);
        assert_eq!(clamp_show_delta(99), 16);
    }

    #[test]
    fn ime_control_constants_match_win32_spec() {
        assert_eq!(WM_IME_CONTROL, 0x0283);
        assert_eq!(IMC_SETOPENSTATUS, 0x0006);
    }
}
