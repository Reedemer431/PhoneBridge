//! Read-only snapshot of the default rendering endpoint for AC-5.

#[cfg(windows)]
fn main() -> std::process::ExitCode {
    match probe::run() {
        Ok(()) => std::process::ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("Core Audio probe unavailable (0x{:08x})", error.code().0);
            std::process::ExitCode::FAILURE
        }
    }
}

#[cfg(not(windows))]
fn main() {
    eprintln!("Core Audio requires Windows");
    std::process::exit(1);
}

#[cfg(windows)]
mod probe {
    use std::hash::{DefaultHasher, Hash, Hasher};
    use windows::Win32::Media::Audio::{
        IAudioSessionControl2, IAudioSessionManager2, IMMDeviceEnumerator, MMDeviceEnumerator,
        eMultimedia, eRender,
    };
    use windows::Win32::System::Com::{
        CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx,
        CoTaskMemFree, CoUninitialize,
    };
    use windows::core::{Interface, PWSTR, Result};

    pub fn run() -> Result<()> {
        unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.ok()?;
        let _apartment = Apartment;
        let devices: IMMDeviceEnumerator =
            unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_INPROC_SERVER) }?;
        let endpoint = unsafe { devices.GetDefaultAudioEndpoint(eRender, eMultimedia) }?;
        let endpoint_id = fingerprint(unsafe { endpoint.GetId() }?);
        let manager: IAudioSessionManager2 =
            unsafe { endpoint.Activate(CLSCTX_INPROC_SERVER, None) }?;
        let sessions = unsafe { manager.GetSessionEnumerator() }?;
        let count = unsafe { sessions.GetCount() }?;
        println!("endpoint={endpoint_id:016x} sessions={count}");
        for idx in 0..count {
            let session = unsafe { sessions.GetSession(idx) }?;
            let control: IAudioSessionControl2 = session.cast()?;
            let pid = unsafe { control.GetProcessId() }?;
            let state = unsafe { session.GetState() }?.0;
            let instance = fingerprint(unsafe { control.GetSessionInstanceIdentifier() }?);
            println!("session={instance:016x} pid={pid} state={state}");
        }
        Ok(())
    }

    fn fingerprint(value: PWSTR) -> u64 {
        let mut hash = DefaultHasher::new();
        unsafe {
            value.as_wide().hash(&mut hash);
            CoTaskMemFree(Some(value.0.cast()));
        }
        hash.finish()
    }

    struct Apartment;

    impl Drop for Apartment {
        fn drop(&mut self) {
            unsafe { CoUninitialize() };
        }
    }
}
