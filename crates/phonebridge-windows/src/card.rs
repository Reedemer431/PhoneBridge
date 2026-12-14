use std::{ffi::c_void, ptr, slice};

use windows::Win32::Foundation::{
    ERROR_SUCCESS, GetLastError, GlobalFree, HANDLE, HGLOBAL, HWND, SetLastError,
};
use windows::Win32::System::DataExchange::{
    CloseClipboard, EmptyClipboard, OpenClipboard, RegisterClipboardFormatW, SetClipboardData,
};
use windows::Win32::System::Memory::{GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalUnlock};
use windows::Win32::System::Threading::GetCurrentThreadId;
use windows::Win32::UI::WindowsAndMessaging::{
    GWL_EXSTYLE, GetForegroundWindow, GetWindowLongPtrW, GetWindowThreadProcessId, HWND_TOPMOST,
    SW_SHOWNOACTIVATE, SWP_FRAMECHANGED, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE, SetWindowLongPtrW,
    SetWindowPos, ShowWindow, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST,
};
use windows::core::w;

const INVALID_ARGUMENT: i32 = -1;
const PLATFORM_ERROR: i32 = -2;
const CLIPBOARD_BUSY: i32 = -3;
const UNICODE_TEXT: u32 = 13;

#[unsafe(no_mangle)]
pub extern "C" fn pb_card_prepare_v1(raw_window: *mut c_void) -> i32 {
    guard(|| {
        let hwnd = owned_window(raw_window)?;
        let style = unsafe {
            SetLastError(ERROR_SUCCESS);
            let bits = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            if bits == 0 && GetLastError() != ERROR_SUCCESS {
                return Err(PLATFORM_ERROR);
            }
            bits
        };
        let flags = (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST).0;
        unsafe {
            SetLastError(ERROR_SUCCESS);
            let previous = SetWindowLongPtrW(hwnd, GWL_EXSTYLE, style | flags as isize);
            if previous == 0 && GetLastError() != ERROR_SUCCESS {
                return Err(PLATFORM_ERROR);
            }
            SetWindowPos(
                hwnd,
                Some(HWND_TOPMOST),
                0,
                0,
                0,
                0,
                SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_FRAMECHANGED,
            )
            .map_err(|_| PLATFORM_ERROR)
        }
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_card_show_v1(raw_window: *mut c_void) -> i32 {
    guard(|| {
        let hwnd = owned_window(raw_window)?;
        // ShowWindow returns the previous visibility, including zero on the first show.
        let _previous_visibility = unsafe { ShowWindow(hwnd, SW_SHOWNOACTIVATE) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_card_move_v1(
    raw_window: *mut c_void,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
) -> i32 {
    guard(|| {
        let hwnd = owned_window(raw_window)?;
        if width <= 0 || height <= 0 {
            return Err(INVALID_ARGUMENT);
        }
        unsafe {
            SetWindowPos(
                hwnd,
                Some(HWND_TOPMOST),
                x,
                y,
                width,
                height,
                SWP_NOACTIVATE,
            )
        }
        .map_err(|_| PLATFORM_ERROR)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_card_foreground_v1() -> *mut c_void {
    unsafe { GetForegroundWindow() }.0
}

/// `units` must point to `length` readable UTF-16 units for this call.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_card_copy_otp_v1(
    raw_window: *mut c_void,
    units: *const u16,
    length: usize,
) -> i32 {
    guard(|| {
        let hwnd = owned_window(raw_window)?;
        if units.is_null() || !(4..=8).contains(&length) {
            return Err(INVALID_ARGUMENT);
        }
        let digits = unsafe { slice::from_raw_parts(units, length) };
        if !digits.iter().all(|digit| (0x30..=0x39).contains(digit)) {
            return Err(INVALID_ARGUMENT);
        }
        let mut content = [0_u16; 9];
        content[..length].copy_from_slice(digits);
        let bytes =
            unsafe { slice::from_raw_parts(content.as_ptr().cast::<u8>(), (length + 1) * 2) };
        copy_otp(hwnd, bytes)
    })
}

/// Private desktop bridge for the live clipboard receiver. The STA still owns the HWND.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_clipboard_write_text_v1(
    raw_window: *mut c_void,
    units: *const u16,
    length: usize,
) -> i32 {
    guard(|| {
        let hwnd = owned_window(raw_window)?;
        if units.is_null() || !(1..=32 * 1024 * 1024).contains(&length) {
            return Err(INVALID_ARGUMENT);
        }
        let text = unsafe { slice::from_raw_parts(units, length) };
        if text.contains(&0) {
            return Err(INVALID_ARGUMENT);
        }
        let mut content = Vec::with_capacity((length + 1) * 2);
        for unit in text {
            content.extend_from_slice(&unit.to_le_bytes());
        }
        content.extend_from_slice(&[0, 0]);
        copy_otp(hwnd, &content)
    })
}

fn guard(action: impl FnOnce() -> Result<(), i32> + std::panic::UnwindSafe) -> i32 {
    std::panic::catch_unwind(action).map_or(PLATFORM_ERROR, |result| result.err().unwrap_or(0))
}

fn owned_window(raw_window: *mut c_void) -> Result<HWND, i32> {
    let hwnd = HWND(raw_window);
    if unsafe { GetWindowThreadProcessId(hwnd, None) } != unsafe { GetCurrentThreadId() } {
        return Err(INVALID_ARGUMENT);
    }
    Ok(hwnd)
}

fn copy_otp(hwnd: HWND, text: &[u8]) -> Result<(), i32> {
    let history = unsafe { RegisterClipboardFormatW(w!("CanIncludeInClipboardHistory")) };
    let cloud = unsafe { RegisterClipboardFormatW(w!("CanUploadToCloudClipboard")) };
    let exclude =
        unsafe { RegisterClipboardFormatW(w!("ExcludeClipboardContentFromMonitorProcessing")) };
    if history == 0 || cloud == 0 || exclude == 0 {
        return Err(PLATFORM_ERROR);
    }
    let mut clipboard_data = [
        (history, ClipboardMemory::new(&0_u32.to_le_bytes())?),
        (cloud, ClipboardMemory::new(&0_u32.to_le_bytes())?),
        (exclude, ClipboardMemory::new(&0_u32.to_le_bytes())?),
        (UNICODE_TEXT, ClipboardMemory::new(text)?),
    ];
    unsafe { OpenClipboard(Some(hwnd)) }.map_err(|_| CLIPBOARD_BUSY)?;
    let _clipboard = OpenClipboardGuard;
    unsafe { EmptyClipboard() }.map_err(|_| PLATFORM_ERROR)?;
    for (format, memory) in &mut clipboard_data {
        // Publish privacy formats first so an OTP is never left with missing exclusions.
        unsafe { SetClipboardData(*format, Some(HANDLE(memory.0.0))) }
            .map_err(|_| PLATFORM_ERROR)?;
        memory.0 = HGLOBAL::default();
    }
    Ok(())
}

struct OpenClipboardGuard;

impl Drop for OpenClipboardGuard {
    fn drop(&mut self) {
        let _ = unsafe { CloseClipboard() };
    }
}

struct ClipboardMemory(HGLOBAL);

impl ClipboardMemory {
    fn new(data: &[u8]) -> Result<Self, i32> {
        let mem =
            Self(unsafe { GlobalAlloc(GMEM_MOVEABLE, data.len()) }.map_err(|_| PLATFORM_ERROR)?);
        let dest = unsafe { GlobalLock(mem.0) }.cast::<u8>();
        if dest.is_null() {
            return Err(PLATFORM_ERROR);
        }
        unsafe {
            ptr::copy_nonoverlapping(data.as_ptr(), dest, data.len());
            // A false BOOL with ERROR_SUCCESS means the lock count reached zero.
            let _ = GlobalUnlock(mem.0);
        }
        Ok(mem)
    }
}

impl Drop for ClipboardMemory {
    fn drop(&mut self) {
        if !self.0.is_invalid() {
            let _ = unsafe { GlobalFree(Some(self.0)) };
        }
    }
}
