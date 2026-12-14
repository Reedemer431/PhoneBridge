//! Shared C/JNI session ownership, serialization and callback dispatch.

use std::collections::{HashMap, VecDeque};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle, ThreadId};

use crate::{
    Error, Link, Notification, Role, Session, TransferEvent, TransferSupport, Transmission,
};

pub const ABI_VERSION: u32 = 0x0001_0000;
pub const MAX_FRAME: usize = 32 * 1024 + 5;
pub const MAX_BINDING: usize = 128;
const MAX_EVENTS: usize = 1024;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
#[repr(i32)]
pub enum Status {
    InvalidArgument = -1,
    PlatformError = -2,
    InvalidHandle = -4,
    Closing = -5,
    InvalidFrame = -6,
    UnsupportedVersion = -7,
    SessionMismatch = -8,
    Unauthenticated = -9,
    QueueFull = -10,
    Offline = -11,
    UnsupportedFeature = -12,
}

impl From<Error> for Status {
    fn from(error: Error) -> Self {
        match error {
            Error::InvalidFrame
            | Error::InvalidNotification
            | Error::Direction
            | Error::SequenceConflict => Self::InvalidFrame,
            Error::UnsupportedVersion => Self::UnsupportedVersion,
            Error::SessionMismatch => Self::SessionMismatch,
            Error::Unauthenticated => Self::Unauthenticated,
            Error::QueueFull => Self::QueueFull,
            Error::Offline | Error::Io => Self::Offline,
            Error::UnsupportedFeature => Self::UnsupportedFeature,
        }
    }
}

pub fn ffi_status(action: impl FnOnce() -> Result<(), Status>) -> i32 {
    match catch_unwind(AssertUnwindSafe(action)) {
        Ok(Ok(())) => 0,
        Ok(Err(status)) => status as i32,
        Err(_) => Status::PlatformError as i32,
    }
}

pub fn link_from_abi(link: u32) -> Result<Link, Status> {
    match link {
        1 => Ok(Link::Lan),
        2 => Ok(Link::Rfcomm),
        _ => Err(Status::InvalidArgument),
    }
}

pub fn transfers_from_abi(support: u32) -> Result<TransferSupport, Status> {
    if support == 0 || support & !3 != 0 {
        return Err(Status::InvalidArgument);
    }
    Ok(TransferSupport {
        lan: support & 1 != 0,
        rfcomm: support & 2 != 0,
    })
}

#[derive(Clone, Copy)]
#[repr(u32)]
pub enum EventKind {
    SendFrame = 1,
    FirstNotification = 2,
    Acked = 3,
    TransferControl = 4,
    TransferBlock = 5,
    DirectControl = 6,
}

pub struct HostEvent {
    pub kind: EventKind,
    pub link: Link,
    pub path_id: i64,
    pub bytes: Vec<u8>,
    direct: bool,
}

impl Drop for HostEvent {
    fn drop(&mut self) {
        if self.direct {
            crate::direct::wipe(&mut self.bytes);
        }
    }
}

impl HostEvent {
    pub fn is_direct(&self) -> bool {
        self.direct
    }

    pub fn link_code(&self) -> u32 {
        match self.link {
            Link::Lan => 1,
            Link::Rfcomm => 2,
        }
    }
}

pub struct Registry {
    role: Role,
    next: AtomicUsize,
    sessions: Mutex<HashMap<usize, Arc<HostSession>>>,
}

impl Registry {
    pub fn new(role: Role) -> Self {
        Self {
            role,
            next: AtomicUsize::new(1),
            sessions: Mutex::default(),
        }
    }

    pub fn create(&self, binding_id: &[u8]) -> Result<usize, Status> {
        self.create_for_host(binding_id, TransferSupport::default())
    }

    pub fn create_for_host(
        &self,
        binding_id: &[u8],
        support: TransferSupport,
    ) -> Result<usize, Status> {
        self.create_session(binding_id, |id| {
            Session::with_transfer_support(self.role, id, support)
        })
    }

    pub fn create_direct(&self, binding_id: &[u8], support: u32) -> Result<usize, Status> {
        if support != 3 {
            return Err(Status::InvalidArgument);
        }
        self.create_session(binding_id, |id| Session::with_direct_support(self.role, id))
    }

    fn create_session(
        &self,
        binding_id: &[u8],
        create: impl FnOnce(String) -> Result<Session, Error>,
    ) -> Result<usize, Status> {
        let binding_id = std::str::from_utf8(binding_id).map_err(|_| Status::InvalidArgument)?;
        let core = create(binding_id.into()).map_err(|_| Status::InvalidArgument)?;
        let handle = self
            .next
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |handle| {
                (handle < isize::MAX as usize).then_some(handle + 1)
            })
            .map_err(|_| Status::PlatformError)?;
        self.sessions
            .lock()
            .map_err(|_| Status::PlatformError)?
            .insert(
                handle,
                Arc::new(HostSession {
                    state: Mutex::new(State {
                        core: Some(core),
                        ..State::default()
                    }),
                    changed: Condvar::new(),
                }),
            );
        Ok(handle)
    }

    pub fn get(&self, handle: usize) -> Result<Arc<HostSession>, Status> {
        self.sessions
            .lock()
            .map_err(|_| Status::PlatformError)?
            .get(&handle)
            .cloned()
            .ok_or(Status::InvalidHandle)
    }

    pub fn destroy(&self, handle: usize) -> Result<(), Status> {
        self.get(handle)?.unregister()?;
        self.sessions
            .lock()
            .map_err(|_| Status::PlatformError)?
            .remove(&handle)
            .ok_or(Status::InvalidHandle)?;
        Ok(())
    }
}

pub struct HostSession {
    state: Mutex<State>,
    changed: Condvar,
}

#[derive(Default)]
struct State {
    core: Option<Session>,
    paths: [i64; 2],
    last_path: i64,
    events: VecDeque<HostEvent>,
    worker: Option<JoinHandle<()>>,
    dispatch_thread: Option<ThreadId>,
    finished: bool,
    failed: bool,
}

impl HostSession {
    pub fn register(
        self: &Arc<Self>,
        callback: impl Fn(HostEvent) -> Result<(), ()> + Send + 'static,
    ) -> Result<(), Status> {
        let mut state = self.state.lock().map_err(|_| Status::PlatformError)?;
        if state.core.is_none() {
            return Err(Status::Closing);
        }
        if state.dispatch_thread.is_some() {
            return Err(Status::InvalidArgument);
        }
        let session = self.clone();
        let worker = thread::Builder::new()
            .name("phonebridge-events".into())
            .spawn(move || session.dispatch(callback))
            .map_err(|_| Status::PlatformError)?;
        state.dispatch_thread = Some(worker.thread().id());
        state.worker = Some(worker);
        Ok(())
    }

    pub fn authenticated(&self, link: Link, path_id: i64) -> Result<(), Status> {
        self.perform(|state| {
            if path_id <= 0 {
                return Err(Status::InvalidArgument);
            }
            if path_id <= state.last_path {
                return Err(Status::SessionMismatch);
            }
            state.reserve(1)?;
            let outgoing = state.core().on_authenticated(link)?;
            state.last_path = path_id;
            state.paths[link.index()] = path_id;
            state.prune_direct();
            if let Some(outgoing) = outgoing {
                state.send(outgoing, false);
            }
            Ok(())
        })
    }

    pub fn disconnect(&self, link: Link, path_id: i64) -> Result<(), Status> {
        self.perform(|state| {
            state.check_path(link, path_id)?;
            state.paths[link.index()] = 0;
            state.core().disconnect(link);
            state.prune_direct();
            Ok(())
        })
    }

    pub fn receive(&self, link: Link, path_id: i64, frame: &[u8]) -> Result<(), Status> {
        self.perform(|state| {
            state.check_path(link, path_id)?;
            state.reserve(2)?;
            let event = state.core().receive(link, frame);
            state.prune_direct();
            let event = event?;
            if let Some(outgoing) = event.outgoing {
                state.send(outgoing, false);
            }
            let kind = if event.first_notification.is_some() {
                Some(EventKind::FirstNotification)
            } else if event.acknowledged {
                Some(EventKind::Acked)
            } else if event.direct {
                Some(EventKind::DirectControl)
            } else {
                event.transfer.map(|received| match received {
                    TransferEvent::Control(_) => EventKind::TransferControl,
                    TransferEvent::Block(_) => EventKind::TransferBlock,
                })
            };
            if let Some(kind) = kind {
                state.events.push_back(HostEvent {
                    kind,
                    link,
                    path_id,
                    bytes: match kind {
                        EventKind::TransferControl
                        | EventKind::TransferBlock
                        | EventKind::DirectControl => frame.to_vec(),
                        _ => frame[5..].to_vec(),
                    },
                    direct: event.direct,
                });
            }
            event.close.map_or(Ok(()), |error| Err(error.into()))
        })
    }

    pub fn queue_transfer_frame(
        &self,
        link: Link,
        path_id: i64,
        frame: &[u8],
    ) -> Result<(), Status> {
        self.perform(|state| {
            state.check_path(link, path_id)?;
            state.reserve(1)?;
            let outgoing = state.core().queue_transfer_frame(link, frame)?;
            state.send(outgoing, false);
            Ok(())
        })
    }

    pub fn queue_direct_frame(&self, path_id: i64, frame: &[u8]) -> Result<(), Status> {
        self.perform(|state| {
            state.check_path(Link::Rfcomm, path_id)?;
            state.reserve(1)?;
            if let Some(outgoing) = state.core().queue_direct_frame(frame)? {
                state.send(outgoing, true);
            }
            Ok(())
        })
    }

    pub fn enqueue_notification(&self, json: &[u8], now_ms: u64) -> Result<(), Status> {
        self.perform(|state| {
            let body = Notification::from_json(json)?;
            state.core().enqueue(body, now_ms)?;
            Ok(())
        })
    }

    pub fn tick(&self, now_ms: u64) -> Result<(), Status> {
        self.perform(|state| {
            while state.events.len() < MAX_EVENTS {
                let Some(outgoing) = state.core().next_transmission(now_ms)? else {
                    break;
                };
                state.send(outgoing, false);
            }
            if state.events.len() < MAX_EVENTS {
                let heartbeat = state.core().heartbeat(now_ms);
                state.prune_direct();
                if let Some(probe) = heartbeat? {
                    state.send(probe, false);
                }
            }
            Ok(())
        })
    }

    pub fn unregister(&self) -> Result<(), Status> {
        let mut state = self.state.lock().map_err(|_| Status::PlatformError)?;
        if state.dispatch_thread == Some(thread::current().id()) {
            return Err(Status::InvalidArgument);
        }
        state.core = None;
        state.events.clear();
        self.changed.notify_all();
        let worker = state.worker.take();
        while state.dispatch_thread.is_some() && !state.finished {
            state = self
                .changed
                .wait(state)
                .map_err(|_| Status::PlatformError)?;
        }
        drop(state);
        if let Some(worker) = worker {
            worker.join().map_err(|_| Status::PlatformError)?;
        }
        Ok(())
    }

    fn perform(&self, action: impl FnOnce(&mut State) -> Result<(), Status>) -> Result<(), Status> {
        let mut state = self.state.lock().map_err(|_| Status::PlatformError)?;
        if state.core.is_none() {
            return Err(Status::Closing);
        }
        if state.failed {
            return Err(Status::PlatformError);
        }
        if state.dispatch_thread.is_none() {
            return Err(Status::InvalidArgument);
        }
        let result = action(&mut state);
        self.changed.notify_all();
        result
    }

    fn dispatch(&self, callback: impl Fn(HostEvent) -> Result<(), ()>) {
        let result = catch_unwind(AssertUnwindSafe(|| {
            loop {
                let event = {
                    let mut state = self.state.lock().unwrap_or_else(|error| error.into_inner());
                    loop {
                        if state.core.is_none() {
                            return Ok::<(), ()>(());
                        }
                        if let Some(event) = state.events.pop_front() {
                            break event;
                        }
                        state = self
                            .changed
                            .wait(state)
                            .unwrap_or_else(|error| error.into_inner());
                    }
                };
                callback(event)?;
            }
        }));
        let dropped = catch_unwind(AssertUnwindSafe(|| drop(callback)));
        let mut state = self.state.lock().unwrap_or_else(|error| error.into_inner());
        state.failed = !matches!(result, Ok(Ok(()))) || dropped.is_err();
        state.finished = true;
        state.events.clear();
        self.changed.notify_all();
    }
}

impl State {
    fn core(&mut self) -> &mut Session {
        self.core.as_mut().expect("work requires an active session")
    }

    fn check_path(&self, link: Link, path_id: i64) -> Result<(), Status> {
        if path_id <= 0 {
            return Err(Status::InvalidArgument);
        }
        if self.paths[link.index()] != path_id {
            return Err(Status::SessionMismatch);
        }
        Ok(())
    }

    fn reserve(&self, count: usize) -> Result<(), Status> {
        if self.events.len() + count > MAX_EVENTS {
            return Err(Status::QueueFull);
        }
        Ok(())
    }

    fn prune_direct(&mut self) {
        let path = self.paths[Link::Rfcomm.index()];
        let ready = self.core().direct_ready();
        self.events
            .retain(|event| !event.direct || (ready && event.path_id == path));
    }

    fn send(&mut self, outgoing: Transmission, direct: bool) {
        self.events.push_back(HostEvent {
            kind: EventKind::SendFrame,
            link: outgoing.link,
            path_id: self.paths[outgoing.link.index()],
            bytes: outgoing.bytes,
            direct,
        });
    }
}
