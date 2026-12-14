use std::sync::LazyLock;
use std::time::Instant;

use jni::JNIEnv;
use jni::objects::{JByteArray, JLongArray, JObject, JValue};
use jni::sys::{jint, jlong};
use phonebridge_core::Role;
use phonebridge_core::TransferSupport;
use phonebridge_core::direct::wipe;
use phonebridge_core::host::{
    ABI_VERSION, MAX_BINDING, MAX_FRAME, Registry, Status, ffi_status, link_from_abi,
    transfers_from_abi,
};

static SESSIONS: LazyLock<Registry> = LazyLock::new(|| Registry::new(Role::Android));
static CLOCK: LazyLock<Instant> = LazyLock::new(Instant::now);

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_abiVersionV1(
    _: JNIEnv,
    _: JObject,
) -> jint {
    ABI_VERSION as jint
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_createV1(
    env: JNIEnv,
    _: JObject,
    binding: JByteArray,
    out: JLongArray,
) -> jint {
    ffi_status(|| create(&env, &binding, &out, None, false))
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_createTransferV1(
    env: JNIEnv,
    _: JObject,
    binding: JByteArray,
    support: jint,
    out: JLongArray,
) -> jint {
    ffi_status(|| create(&env, &binding, &out, Some(support as u32), false))
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_createDirectV1(
    env: JNIEnv,
    _: JObject,
    binding: JByteArray,
    support: jint,
    out: JLongArray,
) -> jint {
    ffi_status(|| create(&env, &binding, &out, Some(support as u32), true))
}

fn create(
    env: &JNIEnv,
    binding: &JByteArray,
    out: &JLongArray,
    requested: Option<u32>,
    direct: bool,
) -> Result<(), Status> {
    if env
        .get_array_length(out)
        .map_err(|_| Status::InvalidArgument)?
        != 1
    {
        return Err(Status::InvalidArgument);
    }
    env.set_long_array_region(out, 0, &[0])
        .map_err(|_| Status::InvalidArgument)?;
    let binding = bytes(env, binding, MAX_BINDING)?;
    let handle = if direct {
        SESSIONS.create_direct(&binding, requested.unwrap_or_default())?
    } else {
        let support = requested
            .map(transfers_from_abi)
            .transpose()?
            .unwrap_or_else(TransferSupport::default);
        SESSIONS.create_for_host(&binding, support)?
    };
    if env
        .set_long_array_region(out, 0, &[handle as jlong])
        .is_err()
    {
        let _ = SESSIONS.destroy(handle);
        return Err(Status::PlatformError);
    }
    Ok(())
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_queueDirectFrameV1(
    env: JNIEnv,
    _: JObject,
    handle: jlong,
    path: jlong,
    frame: JByteArray,
) -> jint {
    ffi_status(|| {
        let session = SESSIONS.get(token(handle)?)?;
        let mut input = bytes(&env, &frame, MAX_FRAME)?;
        let status = session.queue_direct_frame(path, &input);
        wipe(&mut input);
        status
    })
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_queueTransferFrameV1(
    env: JNIEnv,
    _: JObject,
    handle: jlong,
    link: jint,
    path: jlong,
    frame: JByteArray,
) -> jint {
    ffi_status(|| {
        SESSIONS.get(token(handle)?)?.queue_transfer_frame(
            link_from_abi(link as u32)?,
            path,
            &bytes(&env, &frame, MAX_FRAME)?,
        )
    })
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_registerV1(
    env: JNIEnv,
    _: JObject,
    handle: jlong,
    listener: JObject,
) -> jint {
    ffi_status(|| {
        let session = SESSIONS.get(token(handle)?)?;
        if listener.is_null() {
            return Err(Status::InvalidArgument);
        }
        let vm = env.get_java_vm().map_err(|_| Status::PlatformError)?;
        let listener = env
            .new_global_ref(listener)
            .map_err(|_| Status::PlatformError)?;
        session.register(move |event| {
            let mut env = vm.attach_current_thread().map_err(|_| ())?;
            let outcome = env.with_local_frame(4, |env| -> jni::errors::Result<()> {
                let data = env.byte_array_from_slice(&event.bytes)?;
                let args = [
                    JValue::Int(event.kind as jint),
                    JValue::Int(event.link_code() as jint),
                    JValue::Long(event.path_id),
                    JValue::Object(&data),
                ];
                let result = env.call_method(listener.as_obj(), "onEventV1", "(IIJ[B)V", &args);
                if result.is_err() && event.is_direct() {
                    if env.exception_check()? {
                        env.exception_clear()?;
                    }
                    env.set_byte_array_region(&data, 0, &vec![0; event.bytes.len()])?;
                }
                result?;
                Ok(())
            });
            if env.exception_check().unwrap_or(true) {
                let _ = env.exception_clear();
                return Err(());
            }
            outcome.map_err(|_| ())
        })
    })
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_authenticatedV1(
    _: JNIEnv,
    _: JObject,
    handle: jlong,
    link: jint,
    path: jlong,
) -> jint {
    ffi_status(|| {
        SESSIONS
            .get(token(handle)?)?
            .authenticated(link_from_abi(link as u32)?, path)
    })
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_disconnectV1(
    _: JNIEnv,
    _: JObject,
    handle: jlong,
    link: jint,
    path: jlong,
) -> jint {
    ffi_status(|| {
        SESSIONS
            .get(token(handle)?)?
            .disconnect(link_from_abi(link as u32)?, path)
    })
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_receiveV1(
    env: JNIEnv,
    _: JObject,
    handle: jlong,
    link: jint,
    path: jlong,
    frame: JByteArray,
) -> jint {
    ffi_status(|| {
        let session = SESSIONS.get(token(handle)?)?;
        let link = link_from_abi(link as u32)?;
        let mut input = bytes(&env, &frame, MAX_FRAME)?;
        let status = session.receive(link, path, &input);
        if link == phonebridge_core::Link::Rfcomm {
            wipe(&mut input);
        }
        status
    })
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_enqueueNotificationV1(
    env: JNIEnv,
    _: JObject,
    handle: jlong,
    json: JByteArray,
) -> jint {
    ffi_status(|| {
        SESSIONS
            .get(token(handle)?)?
            .enqueue_notification(&bytes(&env, &json, MAX_FRAME)?, now_ms())
    })
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_tickV1(
    _: JNIEnv,
    _: JObject,
    handle: jlong,
) -> jint {
    ffi_status(|| SESSIONS.get(token(handle)?)?.tick(now_ms()))
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_unregisterV1(
    _: JNIEnv,
    _: JObject,
    handle: jlong,
) -> jint {
    ffi_status(|| SESSIONS.get(token(handle)?)?.unregister())
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_phonebridge_platform_NativeSession_destroyV1(
    _: JNIEnv,
    _: JObject,
    handle: jlong,
) -> jint {
    ffi_status(|| SESSIONS.destroy(token(handle)?))
}

fn bytes(env: &JNIEnv, source: &JByteArray, limit: usize) -> Result<Vec<u8>, Status> {
    let length = env
        .get_array_length(source)
        .map_err(|_| Status::InvalidArgument)? as usize;
    if length > limit {
        return Err(Status::InvalidArgument);
    }
    env.convert_byte_array(source)
        .map_err(|_| Status::PlatformError)
}

fn token(value: jlong) -> Result<usize, Status> {
    usize::try_from(value)
        .ok()
        .filter(|handle| *handle > 0)
        .ok_or(Status::InvalidHandle)
}

fn now_ms() -> u64 {
    CLOCK.elapsed().as_millis().try_into().unwrap_or(u64::MAX)
}
