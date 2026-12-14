use std::ffi::c_void;
use std::ptr;
use std::slice;
use std::sync::LazyLock;

use phonebridge_core::Role;
use phonebridge_core::host::{
    ABI_VERSION, MAX_BINDING, MAX_FRAME, Registry, Status, ffi_status, link_from_abi,
    transfers_from_abi,
};

static SESSIONS: LazyLock<Registry> = LazyLock::new(|| Registry::new(Role::Windows));
type Callback = unsafe extern "C" fn(*mut c_void, u32, u32, i64, *const u8, usize);

#[unsafe(no_mangle)]
pub extern "C" fn pb_abi_version_v1() -> u32 {
    ABI_VERSION
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_session_create_v1(
    binding: *const u8,
    length: usize,
    out: *mut usize,
) -> i32 {
    ffi_status(|| {
        if out.is_null() {
            return Err(Status::InvalidArgument);
        }
        unsafe { out.write(0) };
        let binding = unsafe { input(binding, length, 1, MAX_BINDING) }?;
        let handle = SESSIONS.create(binding)?;
        unsafe { out.write(handle) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_session_create_transfer_v1(
    binding: *const u8,
    length: usize,
    support: u32,
    out: *mut usize,
) -> i32 {
    ffi_status(|| {
        if out.is_null() {
            return Err(Status::InvalidArgument);
        }
        unsafe { out.write(0) };
        let binding = unsafe { input(binding, length, 1, MAX_BINDING) }?;
        let handle = SESSIONS.create_for_host(binding, transfers_from_abi(support)?)?;
        unsafe { out.write(handle) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_session_queue_transfer_frame_v1(
    handle: usize,
    link: u32,
    path: i64,
    frame: *const u8,
    length: usize,
) -> i32 {
    ffi_status(|| {
        let frame = unsafe { input(frame, length, 5, MAX_FRAME) }?;
        SESSIONS
            .get(handle)?
            .queue_transfer_frame(link_from_abi(link)?, path, frame)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_session_create_direct_v1(
    binding: *const u8,
    length: usize,
    support: u32,
    out: *mut usize,
) -> i32 {
    ffi_status(|| {
        if out.is_null() {
            return Err(Status::InvalidArgument);
        }
        unsafe { out.write(0) };
        let binding = unsafe { input(binding, length, 1, MAX_BINDING) }?;
        let handle = SESSIONS.create_direct(binding, support)?;
        unsafe { out.write(handle) };
        Ok(())
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_session_queue_direct_frame_v1(
    handle: usize,
    path: i64,
    frame: *const u8,
    length: usize,
) -> i32 {
    ffi_status(|| {
        let frame = unsafe { input(frame, length, 5, MAX_FRAME) }?;
        SESSIONS.get(handle)?.queue_direct_frame(path, frame)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_session_register_v1(
    handle: usize,
    callback: Option<Callback>,
    user: *mut c_void,
) -> i32 {
    ffi_status(|| {
        let callback = callback.ok_or(Status::InvalidArgument)?;
        let context = user.expose_provenance();
        SESSIONS.get(handle)?.register(move |event| {
            let link = event.link_code();
            unsafe {
                callback(
                    ptr::with_exposed_provenance_mut(context),
                    event.kind as u32,
                    link,
                    event.path_id,
                    event.bytes.as_ptr(),
                    event.bytes.len(),
                );
            }
            Ok(())
        })
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_session_authenticated_v1(handle: usize, link: u32, path: i64) -> i32 {
    ffi_status(|| {
        SESSIONS
            .get(handle)?
            .authenticated(link_from_abi(link)?, path)
    })
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn pb_session_receive_v1(
    handle: usize,
    link: u32,
    path: i64,
    frame: *const u8,
    length: usize,
) -> i32 {
    ffi_status(|| {
        let owner = SESSIONS.get(handle)?;
        let frame = unsafe { input(frame, length, 0, MAX_FRAME) }?;
        owner.receive(link_from_abi(link)?, path, frame)
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_session_disconnect_v1(handle: usize, link: u32, path: i64) -> i32 {
    ffi_status(|| SESSIONS.get(handle)?.disconnect(link_from_abi(link)?, path))
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_session_unregister_v1(handle: usize) -> i32 {
    ffi_status(|| SESSIONS.get(handle)?.unregister())
}

#[unsafe(no_mangle)]
pub extern "C" fn pb_session_destroy_v1(handle: usize) -> i32 {
    ffi_status(|| SESSIONS.destroy(handle))
}

unsafe fn input<'a>(
    data: *const u8,
    length: usize,
    min: usize,
    max: usize,
) -> Result<&'a [u8], Status> {
    if !(min..=max).contains(&length) || (data.is_null() && length != 0) {
        return Err(Status::InvalidArgument);
    }
    if length == 0 {
        return Ok(&[]);
    }
    // Non-null memory is caller-owned and borrowed only for the duration of the export.
    Ok(unsafe { slice::from_raw_parts(data, length) })
}
