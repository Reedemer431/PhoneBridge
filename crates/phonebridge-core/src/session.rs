use std::collections::{BTreeMap, HashMap, HashSet};
use std::io::Read;

use uuid::Uuid;

use crate::direct::{self, Arbitration, Decision, DirectFrame};
use crate::transfer::{Block, Control, ControlFrame, ControlPath, DataPath, RFCOMM_PIPELINE};
use crate::wire::{
    Context, Error, ErrorBody, Incoming, Link, Message, NOTIFICATION_ACK, Notification, VERSION,
    decode, encode, read_frame,
};

const BASE_MINOR: u32 = 0;
const TRANSFER_MINOR: u32 = 1;
const DIRECT_MINOR: u32 = 2;
const LAN_TRANSFER: &str = "LAN_TRANSFER";
const LAN_PAUSE: &str = "LAN_PAUSE_V1";
const ANDROID_GO: &str = "DIRECT_ANDROID_GO_5G_V1";
const DIRECT_PREPARE: &str = "DIRECT_PREPARE_V1";
const LAN_BATCH: &str = "LAN_BATCH_STREAM_V1";
const LAN_PRIORITY: &str = "LAN_PRIORITY_V1";
const RFCOMM_SMALL_TRANSFER: &str = "RFCOMM_SMALL_TRANSFER";
const RETRY_MS: u64 = 1_000;
const PENDING_TTL_MS: u64 = 60_000;
const PENDING_LIMIT: usize = 256;
const REPLAY_WINDOW: u64 = 1_024;

#[derive(Clone, Copy, Eq, PartialEq)]
pub enum Role {
    Android,
    Windows,
}

pub struct Transmission {
    pub link: Link,
    pub bytes: Vec<u8>,
}

#[derive(Default)]
pub struct Event {
    pub outgoing: Option<Transmission>,
    pub first_notification: Option<Notification>,
    pub acknowledged: bool,
    pub close: Option<Error>,
    pub transfer: Option<TransferEvent>,
    pub direct: bool,
}

pub enum TransferEvent {
    Control(ControlFrame),
    Block(Block),
}

#[derive(Default)]
struct Path {
    authenticated: bool,
    ready: bool,
    transfer_ready: bool,
    rfcomm_pipeline: bool,
    direct_ready: bool,
    prepare: bool,
    android_go: bool,
    direct: Arbitration,
    next_ping: Option<u64>,
    unanswered_pings: u8,
}

/// Hosts opt in when their transfer handler and platform resources are available.
#[derive(Clone, Copy, Default)]
pub struct TransferSupport {
    pub lan: bool,
    pub rfcomm: bool,
}

struct Pending {
    id: Uuid,
    body: Notification,
    created_ms: u64,
    last_send: Option<(Link, u64)>,
}

pub struct Session {
    role: Role,
    transfer: TransferSupport,
    direct: bool,
    binding_id: String,
    local_epoch: Uuid,
    peer_epoch: Option<Uuid>,
    retired_epochs: HashSet<Uuid>,
    paths: [Path; 2],
    next_seq: u64,
    pending: BTreeMap<u64, Pending>,
    seen: BTreeMap<u64, Uuid>,
    seen_ids: HashMap<Uuid, u64>,
    highest_seq: u64,
}

impl Session {
    /// Create a new session for the host's active binding slot.
    pub fn new(role: Role, binding_id: String) -> Result<Self, Error> {
        Self::with_transfer_support(role, binding_id, TransferSupport::default())
    }

    pub fn with_transfer_support(
        role: Role,
        binding_id: String,
        transfer: TransferSupport,
    ) -> Result<Self, Error> {
        Self::create(role, binding_id, transfer, false)
    }

    pub fn with_direct_support(role: Role, binding_id: String) -> Result<Self, Error> {
        Self::create(
            role,
            binding_id,
            TransferSupport {
                lan: true,
                rfcomm: true,
            },
            true,
        )
    }

    fn create(
        role: Role,
        binding_id: String,
        transfer: TransferSupport,
        direct: bool,
    ) -> Result<Self, Error> {
        if binding_id.is_empty() || binding_id.len() > 128 {
            return Err(Error::SessionMismatch);
        }
        Ok(Self {
            role,
            transfer,
            direct,
            binding_id,
            local_epoch: Uuid::new_v4(),
            peer_epoch: None,
            retired_epochs: HashSet::new(),
            paths: Default::default(),
            next_seq: 1,
            pending: BTreeMap::new(),
            seen: BTreeMap::new(),
            seen_ids: HashMap::new(),
            highest_seq: 0,
        })
    }

    /// The host calls this after TLS and bound public-key validation succeed.
    pub fn on_authenticated(&mut self, link: Link) -> Result<Option<Transmission>, Error> {
        self.paths[link.index()] = Path {
            authenticated: true,
            ..Path::default()
        };
        if self.role == Role::Windows {
            return Ok(None);
        }
        let (minor, transfer_capability) = self.proposal(link);
        let hello = Message::Hello {
            binding_id: self.binding_id.clone(),
            sender_epoch: self.local_epoch,
            minor,
            capabilities: capabilities(
                transfer_capability,
                minor == DIRECT_MINOR,
                minor == DIRECT_MINOR,
                self.direct,
                self.direct,
                self.direct,
                minor == DIRECT_MINOR,
                minor == DIRECT_MINOR,
            ),
        };
        Self::send(link, hello).map(Some)
    }

    pub fn disconnect(&mut self, link: Link) {
        self.paths[link.index()] = Path::default();
    }

    pub fn route(&self) -> Option<Link> {
        [Link::Lan, Link::Rfcomm]
            .into_iter()
            .find(|&link| self.paths[link.index()].ready)
    }

    fn notification_route(&self) -> Option<Link> {
        [Link::Rfcomm, Link::Lan]
            .into_iter()
            .find(|&link| self.paths[link.index()].ready)
    }

    pub fn transfer_ready(&self, link: Link) -> bool {
        self.paths[link.index()].transfer_ready
    }

    pub fn direct_ready(&self) -> bool {
        self.paths[Link::Rfcomm.index()].direct_ready
    }

    pub fn rfcomm_pipeline(&self) -> bool {
        self.paths[Link::Rfcomm.index()].rfcomm_pipeline
    }

    pub fn rfcomm_data_path(&self) -> DataPath {
        if self.rfcomm_pipeline() {
            DataPath::RfcommPipeline
        } else {
            DataPath::Rfcomm {
                small_transfer: self.transfer_ready(Link::Rfcomm),
            }
        }
    }

    pub fn pending_count(&self) -> usize {
        self.pending.len()
    }

    /// Probe only the 1.2 peer. Legacy peers continue to use their existing control traffic.
    pub fn heartbeat(&mut self, now_ms: u64) -> Result<Option<Transmission>, Error> {
        let link = Link::Rfcomm;
        let hot = self.notification_route() == Some(link);
        let path = &mut self.paths[link.index()];
        if self.role != Role::Android || !path.direct_ready {
            return Ok(None);
        }
        let interval = if hot { 15_000 } else { 60_000 };
        let next = path
            .next_ping
            .get_or_insert(now_ms.saturating_add(interval));
        *next = (*next).min(now_ms.saturating_add(interval));
        if now_ms < *next {
            return Ok(None);
        }
        if path.unanswered_pings >= 3 {
            self.disconnect(link);
            return Err(Error::Offline);
        }
        *next = now_ms.saturating_add(interval);
        path.unanswered_pings += 1;
        Self::send(
            link,
            Message::Ping {
                context: Context {
                    binding_id: self.binding_id.clone(),
                    sender_epoch: self.local_epoch,
                    receiver_epoch: self.peer_epoch.ok_or(Error::SessionMismatch)?,
                },
            },
        )
        .map(Some)
    }

    pub fn enqueue(&mut self, body: Notification, now_ms: u64) -> Result<(), Error> {
        if self.role != Role::Android {
            return Err(Error::Direction);
        }
        if self.route().is_none() {
            return Err(Error::Offline);
        }
        body.validate()?;
        self.expire_pending(now_ms);
        if self.pending.len() >= PENDING_LIMIT {
            return Err(Error::QueueFull);
        }
        let seq = self.next_seq;
        self.next_seq = seq.checked_add(1).ok_or(Error::SequenceConflict)?;
        self.pending.insert(
            seq,
            Pending {
                id: Uuid::new_v4(),
                body,
                created_ms: now_ms,
                last_send: None,
            },
        );
        Ok(())
    }

    pub fn next_transmission(&mut self, now_ms: u64) -> Result<Option<Transmission>, Error> {
        self.expire_pending(now_ms);
        let Some(link) = self.notification_route() else {
            return Ok(None);
        };
        let peer = self.peer_epoch.ok_or(Error::SessionMismatch)?;
        let Some((&seq, pending)) = self.pending.iter_mut().find(|(_, pending)| {
            pending.last_send.is_none_or(|(previous_link, last_ms)| {
                previous_link != link || now_ms.saturating_sub(last_ms) >= RETRY_MS
            })
        }) else {
            return Ok(None);
        };
        let transmission = Self::send(
            link,
            Message::Notification {
                context: Context {
                    binding_id: self.binding_id.clone(),
                    sender_epoch: self.local_epoch,
                    receiver_epoch: peer,
                },
                message_id: pending.id,
                seq,
                body: pending.body.clone(),
            },
        )?;
        pending.last_send = Some((link, now_ms));
        Ok(Some(transmission))
    }

    pub fn receive_next(
        &mut self,
        link: Link,
        reader: &mut impl Read,
    ) -> Result<Option<Event>, Error> {
        self.check_authenticated(link)?;
        let frame = read_frame(link, reader, self.rfcomm_data_path())
            .inspect_err(|_| self.disconnect(link))?;
        frame
            .map(|mut frame| {
                let result = self.receive(link, &frame);
                if link == Link::Rfcomm {
                    direct::wipe(&mut frame);
                }
                result
            })
            .transpose()
    }

    pub fn receive(&mut self, link: Link, frame: &[u8]) -> Result<Event, Error> {
        self.check_authenticated(link)?;
        if frame.get(4) == Some(&0x02) && link == Link::Rfcomm {
            if !self.transfer_ready(link) {
                return self.close_path(link, Error::UnsupportedFeature, true, None);
            }
            let mut input = frame;
            let block = Block::read(self.rfcomm_data_path(), &mut input)
                .map_err(|_| Error::InvalidFrame)
                .inspect_err(|_| self.disconnect(link))?
                .ok_or(Error::InvalidFrame)?;
            if !input.is_empty() {
                self.disconnect(link);
                return Err(Error::InvalidFrame);
            }
            return Ok(Event {
                transfer: Some(TransferEvent::Block(block)),
                ..Event::default()
            });
        }
        let message = match decode(link, frame).inspect_err(|_| self.disconnect(link))? {
            Incoming::Known(message) => message,
            Incoming::Transfer => return self.receive_transfer(link, frame),
            Incoming::Direct => return self.receive_direct(link, frame),
            Incoming::ForeignVersion { major, hello } => {
                return self.close_path(link, Error::UnsupportedVersion, hello, Some(major));
            }
            Incoming::Unsupported => {
                return self.close_path(link, Error::UnsupportedFeature, true, None);
            }
        };
        self.receive_message(link, message).inspect_err(|error| {
            if matches!(error, Error::InvalidFrame | Error::InvalidNotification) {
                self.disconnect(link);
            }
        })
    }

    pub fn send_transfer(
        &self,
        link: Link,
        batch_id: Uuid,
        transfer_id: Option<Uuid>,
        control: Control,
    ) -> Result<Transmission, Error> {
        self.check_authenticated(link)?;
        if !self.transfer_ready(link) {
            return Err(Error::UnsupportedFeature);
        }
        if matches!(control, Control::DataGrant { .. }) && self.role != Role::Windows {
            return Err(Error::Direction);
        }
        let peer = self.peer_epoch.ok_or(Error::SessionMismatch)?;
        let bytes = ControlFrame::new(
            self.binding_id.clone(),
            self.local_epoch,
            peer,
            batch_id,
            transfer_id,
            control,
        )
        .encode(control_path(link))
        .map_err(|_| Error::InvalidFrame)?;
        Ok(Transmission { link, bytes })
    }

    pub fn queue_transfer_frame(&self, link: Link, frame: &[u8]) -> Result<Transmission, Error> {
        self.check_authenticated(link)?;
        if !self.transfer_ready(link) {
            return Err(Error::UnsupportedFeature);
        }
        let message =
            ControlFrame::decode(control_path(link), frame).map_err(|_| Error::InvalidFrame)?;
        self.check_binding(&message.binding_id)?;
        if message.sender_epoch != self.local_epoch
            || Some(message.receiver_epoch) != self.peer_epoch
        {
            return Err(Error::SessionMismatch);
        }
        if matches!(message.control, Control::DataGrant { .. }) && self.role != Role::Windows {
            return Err(Error::Direction);
        }
        Ok(Transmission {
            link,
            bytes: frame.to_vec(),
        })
    }

    pub fn queue_direct_frame(&mut self, frame: &[u8]) -> Result<Option<Transmission>, Error> {
        let link = Link::Rfcomm;
        self.check_authenticated(link)?;
        if !self.direct_ready() {
            return Err(Error::UnsupportedFeature);
        }
        let message = DirectFrame::decode(frame)?;
        self.check_direct(&message, self.role, self.local_epoch, self.peer_epoch)?;
        match self.paths[link.index()]
            .direct
            .apply(&message, self.role, true)?
        {
            Decision::Deliver => Ok(Some(Transmission {
                link,
                bytes: frame.to_vec(),
            })),
            Decision::Ignore => Ok(None),
            Decision::Busy => unreachable!("outbound requests never generate BUSY"),
        }
    }

    fn receive_direct(&mut self, link: Link, frame: &[u8]) -> Result<Event, Error> {
        if link != Link::Rfcomm || !self.direct_ready() {
            return self.close_path(link, Error::UnsupportedFeature, true, None);
        }
        let message = DirectFrame::decode(frame).inspect_err(|_| self.disconnect(link))?;
        let peer_role = if self.role == Role::Android {
            Role::Windows
        } else {
            Role::Android
        };
        self.check_direct(
            &message,
            peer_role,
            self.peer_epoch.ok_or(Error::SessionMismatch)?,
            Some(self.local_epoch),
        )?;
        let mut event = Event::default();
        match self.paths[link.index()]
            .direct
            .apply(&message, self.role, false)?
        {
            Decision::Deliver => event.direct = true,
            Decision::Ignore => (),
            Decision::Busy => {
                event.outgoing = Some(Transmission {
                    link,
                    bytes: message.busy().encode()?,
                })
            }
        }
        Ok(event)
    }

    fn check_direct(
        &self,
        frame: &DirectFrame,
        sender: Role,
        sender_epoch: Uuid,
        receiver_epoch: Option<Uuid>,
    ) -> Result<(), Error> {
        self.check_binding(&frame.binding_id)?;
        if frame.sender_epoch != sender_epoch || Some(frame.receiver_epoch) != receiver_epoch {
            return Err(Error::SessionMismatch);
        }
        if (frame.preparation() || matches!(frame.reason, Some(direct::Reason::WarmBatch)))
            && !self.paths[Link::Rfcomm.index()].prepare
        {
            return Err(Error::UnsupportedFeature);
        }
        if (frame.turbo.is_some() || frame.kind == direct::Kind::DirectGo
            || matches!(
                frame.reason,
                Some(direct::Reason::GoReady | direct::Reason::GoSkip)
            ))
            && !self.paths[Link::Rfcomm.index()].android_go
        {
            return Err(Error::UnsupportedFeature);
        }
        if !frame.kind.can_send(sender) {
            return Err(Error::Direction);
        }
        Ok(())
    }

    fn receive_transfer(&mut self, link: Link, frame: &[u8]) -> Result<Event, Error> {
        if !self.transfer_ready(link) {
            return self.close_path(link, Error::UnsupportedFeature, true, None);
        }
        let message = ControlFrame::decode(control_path(link), frame)
            .map_err(|_| Error::InvalidFrame)
            .inspect_err(|_| self.disconnect(link))?;
        self.check_binding(&message.binding_id)?;
        if message.receiver_epoch != self.local_epoch
            || Some(message.sender_epoch) != self.peer_epoch
        {
            return Err(Error::SessionMismatch);
        }
        if matches!(message.control, Control::DataGrant { .. }) && self.role != Role::Android {
            return Err(Error::Direction);
        }
        Ok(Event {
            transfer: Some(TransferEvent::Control(message)),
            ..Event::default()
        })
    }

    fn receive_message(&mut self, link: Link, message: Message) -> Result<Event, Error> {
        match (self.role, message) {
            (
                Role::Windows,
                Message::Hello {
                    binding_id,
                    sender_epoch,
                    minor,
                    capabilities,
                },
            ) => {
                self.check_binding(&binding_id)?;
                if link == Link::Rfcomm && self.paths[link.index()].ready {
                    return Err(Error::SessionMismatch);
                }
                if !capabilities.iter().any(|item| item == NOTIFICATION_ACK) {
                    return self.close_path(link, Error::UnsupportedFeature, true, None);
                }
                let (local_minor, local_capability) = self.proposal(link);
                let minor = minor.min(local_minor);
                let transfer = local_capability.filter(|&capability| {
                    minor >= TRANSFER_MINOR && capabilities.iter().any(|item| item == capability)
                });
                let direct = minor == DIRECT_MINOR
                    && capabilities.iter().any(|item| item == direct::CAPABILITY);
                let prepare = direct && capabilities.iter().any(|item| item == DIRECT_PREPARE);
                let android_go = direct && capabilities.iter().any(|item| item == ANDROID_GO);
                let pipeline = minor == DIRECT_MINOR
                    && transfer == Some(RFCOMM_SMALL_TRANSFER)
                    && capabilities.iter().any(|item| item == RFCOMM_PIPELINE);
                let outgoing = Self::send(
                    link,
                    Message::HelloAck {
                        context: Context {
                            binding_id,
                            sender_epoch,
                            receiver_epoch: self.local_epoch,
                        },
                        minor,
                        capabilities: self::capabilities(
                            transfer,
                            direct,
                            prepare,
                            self.direct && capabilities.iter().any(|item| item == LAN_PAUSE),
                            self.direct && capabilities.iter().any(|item| item == LAN_PRIORITY),
                            self.direct && capabilities.iter().any(|item| item == LAN_BATCH),
                            pipeline,
                            android_go,
                        ),
                    },
                )?;
                self.activate(link, sender_epoch, transfer.is_some(), direct, pipeline)?;
                self.paths[link.index()].prepare = prepare;
                self.paths[link.index()].android_go = android_go;
                Ok(Event {
                    outgoing: Some(outgoing),
                    ..Event::default()
                })
            }
            (
                Role::Android,
                Message::HelloAck {
                    context,
                    minor,
                    capabilities,
                },
            ) => {
                self.check_binding(&context.binding_id)?;
                if link == Link::Rfcomm && self.paths[link.index()].ready {
                    return Err(Error::SessionMismatch);
                }
                let (local_minor, local_capability) = self.proposal(link);
                if context.sender_epoch != self.local_epoch || minor > local_minor {
                    return Err(Error::SessionMismatch);
                }
                let transfer = local_capability.filter(|_| minor >= TRANSFER_MINOR);
                if !capabilities.iter().any(|item| item == NOTIFICATION_ACK)
                    || !capabilities.iter().all(|item| {
                        item == NOTIFICATION_ACK
                            || Some(item.as_str()) == transfer
                            || (self.direct
                                && transfer == Some(LAN_TRANSFER)
                                && matches!(item.as_str(), LAN_PAUSE | LAN_PRIORITY | LAN_BATCH)
                                && capabilities.iter().any(|c| c == LAN_TRANSFER))
                            || (minor == DIRECT_MINOR && item == direct::CAPABILITY)
                            || (minor == DIRECT_MINOR
                                && matches!(item.as_str(), DIRECT_PREPARE | ANDROID_GO)
                                && capabilities.iter().any(|c| c == direct::CAPABILITY))
                            || (minor == DIRECT_MINOR
                                && item == RFCOMM_PIPELINE
                                && transfer == Some(RFCOMM_SMALL_TRANSFER)
                                && capabilities.iter().any(|c| c == RFCOMM_SMALL_TRANSFER))
                    })
                {
                    return self.close_path(link, Error::UnsupportedFeature, true, None);
                }
                self.activate(
                    link,
                    context.receiver_epoch,
                    transfer.is_some_and(|capability| {
                        capabilities.iter().any(|item| item == capability)
                    }),
                    capabilities.iter().any(|item| item == direct::CAPABILITY),
                    capabilities.iter().any(|item| item == RFCOMM_PIPELINE),
                )?;
                self.paths[link.index()].prepare = capabilities.iter().any(|c| c == DIRECT_PREPARE);
                self.paths[link.index()].android_go = capabilities.iter().any(|c| c == ANDROID_GO);
                Ok(Event::default())
            }
            (
                Role::Windows,
                Message::Notification {
                    context,
                    message_id,
                    seq,
                    body,
                },
            ) => {
                self.check_context(link, &context, context.receiver_epoch, context.sender_epoch)?;
                body.validate()?;
                self.accept_notification(link, context, message_id, seq, body)
            }
            (
                Role::Android,
                Message::Ack {
                    context,
                    message_id,
                    seq,
                },
            ) => {
                self.check_context(link, &context, context.sender_epoch, context.receiver_epoch)?;
                if seq == 0 {
                    return Err(Error::InvalidFrame);
                }
                let mut event = Event::default();
                if let Some(pending) = self.pending.get(&seq) {
                    if pending.id != message_id || pending.last_send.is_none() {
                        return Err(Error::SequenceConflict);
                    }
                    self.pending.remove(&seq);
                    event.acknowledged = true;
                }
                Ok(event)
            }
            (Role::Windows, Message::Ping { context })
                if link == Link::Rfcomm && self.direct_ready() =>
            {
                self.check_context(link, &context, context.receiver_epoch, context.sender_epoch)?;
                Ok(Event {
                    outgoing: Some(Self::send(link, Message::Pong { context })?),
                    ..Event::default()
                })
            }
            (Role::Android, Message::Pong { context })
                if link == Link::Rfcomm && self.direct_ready() =>
            {
                self.check_context(link, &context, context.sender_epoch, context.receiver_epoch)?;
                self.paths[link.index()].unanswered_pings = 0;
                Ok(Event::default())
            }
            (_, Message::Ping { .. } | Message::Pong { .. }) => {
                self.close_path(link, Error::UnsupportedFeature, true, None)
            }
            (_, Message::Error { body }) => {
                let error = match body.code.as_str() {
                    "PROTOCOL_VERSION_INCOMPATIBLE"
                        if !body.retryable
                            && body.supported_major.is_some()
                            && body.received_major.is_some() =>
                    {
                        Error::UnsupportedVersion
                    }
                    "UNSUPPORTED_FEATURE" if !body.retryable => Error::UnsupportedFeature,
                    _ => Error::InvalidFrame,
                };
                self.close_path(link, error, false, None)
            }
            _ => Err(Error::Direction),
        }
    }

    fn close_path(
        &mut self,
        link: Link,
        error: Error,
        reply: bool,
        received_major: Option<u32>,
    ) -> Result<Event, Error> {
        self.disconnect(link);
        let outgoing = if reply {
            let code = if error == Error::UnsupportedVersion {
                "PROTOCOL_VERSION_INCOMPATIBLE"
            } else {
                "UNSUPPORTED_FEATURE"
            };
            Some(Self::send(
                link,
                Message::Error {
                    body: ErrorBody {
                        code: code.into(),
                        retryable: false,
                        supported_major: received_major.map(|_| VERSION),
                        received_major,
                    },
                },
            )?)
        } else {
            None
        };
        Ok(Event {
            outgoing,
            close: Some(error),
            ..Event::default()
        })
    }

    fn check_authenticated(&self, link: Link) -> Result<(), Error> {
        if !self.paths[link.index()].authenticated {
            return Err(Error::Unauthenticated);
        }
        Ok(())
    }

    fn check_binding(&self, binding_id: &str) -> Result<(), Error> {
        if self.binding_id != binding_id {
            return Err(Error::SessionMismatch);
        }
        Ok(())
    }

    fn check_context(
        &self,
        link: Link,
        context: &Context,
        local: Uuid,
        peer: Uuid,
    ) -> Result<(), Error> {
        self.check_binding(&context.binding_id)?;
        if !self.paths[link.index()].ready
            || local != self.local_epoch
            || Some(peer) != self.peer_epoch
        {
            return Err(Error::SessionMismatch);
        }
        Ok(())
    }

    fn proposal(&self, link: Link) -> (u32, Option<&'static str>) {
        let capability = match link {
            Link::Lan if self.transfer.lan => Some(LAN_TRANSFER),
            Link::Rfcomm if self.transfer.rfcomm => Some(RFCOMM_SMALL_TRANSFER),
            _ => None,
        };
        (
            if self.direct && link == Link::Rfcomm {
                DIRECT_MINOR
            } else if capability.is_some() {
                TRANSFER_MINOR
            } else {
                BASE_MINOR
            },
            capability,
        )
    }

    fn activate(
        &mut self,
        link: Link,
        epoch: Uuid,
        transfer_ready: bool,
        direct_ready: bool,
        rfcomm_pipeline: bool,
    ) -> Result<(), Error> {
        if epoch.is_nil() || self.retired_epochs.contains(&epoch) {
            return Err(Error::SessionMismatch);
        }
        if let Some(previous) = self.peer_epoch.filter(|&previous| previous != epoch) {
            if self.retired_epochs.len() >= 1_024 {
                return Err(Error::SessionMismatch);
            }
            self.retired_epochs.insert(previous);
            self.paths = Default::default();
            self.pending.clear();
            self.seen.clear();
            self.seen_ids.clear();
            self.highest_seq = 0;
        }
        self.peer_epoch = Some(epoch);
        self.paths[link.index()] = Path {
            authenticated: true,
            ready: true,
            transfer_ready,
            direct_ready,
            rfcomm_pipeline,
            ..Path::default()
        };
        Ok(())
    }

    fn accept_notification(
        &mut self,
        link: Link,
        context: Context,
        id: Uuid,
        seq: u64,
        body: Notification,
    ) -> Result<Event, Error> {
        if seq == 0 || id.is_nil() {
            return Err(Error::SequenceConflict);
        }
        if seq <= self.highest_seq.saturating_sub(REPLAY_WINDOW) {
            return Ok(Event::default());
        }
        let duplicate = self.seen.get(&seq).is_some_and(|&known| known == id);
        if !duplicate && (self.seen.contains_key(&seq) || self.seen_ids.contains_key(&id)) {
            return Err(Error::SequenceConflict);
        }
        let outgoing = Self::send(
            link,
            Message::Ack {
                context,
                message_id: id,
                seq,
            },
        )?;
        if !duplicate {
            self.seen.insert(seq, id);
            self.seen_ids.insert(id, seq);
            self.highest_seq = self.highest_seq.max(seq);
            let cutoff = self.highest_seq.saturating_sub(REPLAY_WINDOW);
            while self
                .seen
                .first_key_value()
                .is_some_and(|(&seq, _)| seq <= cutoff)
            {
                if let Some((_, expired)) = self.seen.pop_first() {
                    self.seen_ids.remove(&expired);
                }
            }
        }
        Ok(Event {
            outgoing: Some(outgoing),
            first_notification: (!duplicate).then_some(body),
            ..Event::default()
        })
    }

    fn expire_pending(&mut self, now_ms: u64) {
        self.pending
            .retain(|_, pending| now_ms.saturating_sub(pending.created_ms) < PENDING_TTL_MS);
    }

    fn send(link: Link, message: Message) -> Result<Transmission, Error> {
        Ok(Transmission {
            link,
            bytes: encode(link, message)?,
        })
    }
}

#[allow(clippy::too_many_arguments)]
fn capabilities(
    transfer: Option<&str>,
    direct: bool,
    prepare: bool,
    pause: bool,
    priority: bool,
    batch: bool,
    pipeline: bool,
    android_go: bool,
) -> Vec<String> {
    std::iter::once(NOTIFICATION_ACK)
        .chain(transfer)
        .chain((pause && transfer == Some(LAN_TRANSFER)).then_some(LAN_PAUSE))
        .chain((priority && transfer == Some(LAN_TRANSFER)).then_some(LAN_PRIORITY))
        .chain((batch && transfer == Some(LAN_TRANSFER)).then_some(LAN_BATCH))
        .chain(direct.then_some(direct::CAPABILITY))
        .chain((direct && prepare).then_some(DIRECT_PREPARE))
        .chain((direct && android_go).then_some(ANDROID_GO))
        .chain((pipeline && transfer == Some(RFCOMM_SMALL_TRANSFER)).then_some(RFCOMM_PIPELINE))
        .map(str::to_owned)
        .collect()
}

fn control_path(link: Link) -> ControlPath {
    match link {
        Link::Lan => ControlPath::Lan,
        Link::Rfcomm => ControlPath::Rfcomm,
    }
}
