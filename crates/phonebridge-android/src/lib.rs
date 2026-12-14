#[cfg(feature = "test-probe")]
use std::ffi::c_void;

mod session;

#[cfg(feature = "test-probe")]
#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeProbe_runLocalV1(
    _env: *mut c_void,
    _object: *mut c_void,
) -> i64 {
    std::panic::catch_unwind(|| {
        phonebridge_core::run_probe().map_or(0, |probe| probe.packed() as i64)
    })
    .unwrap_or(0)
}
