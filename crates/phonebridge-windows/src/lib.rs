#[cfg(all(windows, target_pointer_width = "64"))]
mod card;
mod session;

#[cfg(feature = "test-probe")]
#[unsafe(no_mangle)]
pub extern "C" fn pb_platform_probe_v1() -> u64 {
    std::panic::catch_unwind(|| phonebridge_core::run_probe().map_or(0, |probe| probe.packed()))
        .unwrap_or(0)
}
