use std::collections::HashSet;
use std::net::Ipv4Addr;

use serde::{Deserialize, Deserializer, Serialize};
use uuid::Uuid;

use crate::Role;
use crate::wire::{Error, Link, check_json, frame_size, uuid_text};

pub const CAPABILITY: &str = "WIFI_DIRECT_BOOTSTRAP";
pub const MAX_FRAME: usize = 8197;

#[derive(Clone, Copy, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum Kind {
    DirectRequest,
    DirectOffer,
    DirectGo,
    DirectEnd,
}

impl Kind {
    pub(crate) fn recognizes(kind: &str) -> bool {
        matches!(
            kind,
            "DIRECT_REQUEST" | "DIRECT_OFFER" | "DIRECT_GO" | "DIRECT_END"
        )
    }

    pub(crate) fn can_send(self, role: Role) -> bool {
        matches!(self, Self::DirectEnd)
            || matches!(
                (self, role),
                (Self::DirectRequest, Role::Android)
                    | (Self::DirectOffer | Self::DirectGo, Role::Windows)
            )
    }
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum Reason {
    GoReady,
    GoSkip,
    Keep,
    WarmBatch,
    Prepare,
    Release,
    LargeBatch,
    PausedBatch,
    User,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum EndCode {
    Closed,
    Idle,
    Expired,
    Busy,
    NoAdapter,
    WifiOff,
    LegacyUnsupported,
    JoinDeclined,
    JoinUnavailable,
    PermissionRequired,
    AuthFailed,
    LinkLost,
}

#[derive(Deserialize, Eq, Hash, PartialEq, Serialize)]
#[serde(deny_unknown_fields)]
pub struct Candidate {
    pub ip: Ipv4Addr,
    pub port: u16,
}

#[derive(Deserialize, Serialize)]
#[serde(transparent)]
struct Secret(String);

impl Drop for Secret {
    fn drop(&mut self) {
        // Replacing UTF-8 with zero bytes leaves the String valid.
        wipe(unsafe { self.0.as_bytes_mut() });
    }
}

pub fn wipe(bytes: &mut [u8]) {
    for byte in bytes {
        // The buffer may be released immediately after this operation.
        unsafe { std::ptr::write_volatile(byte, 0) };
    }
    std::sync::atomic::compiler_fence(std::sync::atomic::Ordering::SeqCst);
}

// An optional field must be absent or contain its actual value. JSON null is invalid.
fn present<'de, D: Deserializer<'de>, T: Deserialize<'de>>(d: D) -> Result<Option<T>, D::Error> {
    T::deserialize(d).map(Some)
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct DirectFrame {
    v: u32,
    #[serde(rename = "type")]
    pub kind: Kind,
    pub binding_id: String,
    #[serde(deserialize_with = "uuid_text")]
    pub sender_epoch: Uuid,
    #[serde(deserialize_with = "uuid_text")]
    pub receiver_epoch: Uuid,
    #[serde(deserialize_with = "uuid_text")]
    pub request_id: Uuid,
    #[serde(
        default,
        deserialize_with = "present",
        skip_serializing_if = "Option::is_none"
    )]
    pub reason: Option<Reason>,
    #[serde(
        default,
        deserialize_with = "present",
        skip_serializing_if = "Option::is_none"
    )]
    pub turbo: Option<bool>,
    #[serde(
        default,
        deserialize_with = "present",
        skip_serializing_if = "Option::is_none"
    )]
    ssid: Option<Secret>,
    #[serde(
        default,
        deserialize_with = "present",
        skip_serializing_if = "Option::is_none"
    )]
    passphrase: Option<Secret>,
    #[serde(
        default,
        deserialize_with = "present",
        skip_serializing_if = "Option::is_none"
    )]
    pub candidates: Option<Vec<Candidate>>,
    #[serde(
        default,
        deserialize_with = "present",
        skip_serializing_if = "Option::is_none"
    )]
    ttl_seconds: Option<u32>,
    #[serde(
        default,
        deserialize_with = "present",
        skip_serializing_if = "Option::is_none"
    )]
    pub code: Option<EndCode>,
}

impl DirectFrame {
    pub(crate) fn preparation(&self) -> bool {
        matches!(
            self.reason,
            Some(Reason::Prepare | Reason::Release | Reason::Keep)
        )
    }

    pub fn decode(frame: &[u8]) -> Result<Self, Error> {
        let header = frame.get(..5).ok_or(Error::InvalidFrame)?;
        if frame_size(Link::Rfcomm, header.try_into().unwrap())? != frame.len() {
            return Err(Error::InvalidFrame);
        }
        check_json(&frame[5..])?;
        let message: Self = serde_json::from_slice(&frame[5..]).map_err(|_| Error::InvalidFrame)?;
        message.validate()?;
        Ok(message)
    }

    pub fn encode(&self) -> Result<Vec<u8>, Error> {
        self.validate()?;
        let mut frame = vec![0, 0, 0, 0, 1];
        if serde_json::to_writer(&mut frame, self).is_err() || frame.len() > MAX_FRAME {
            wipe(&mut frame);
            return Err(Error::InvalidFrame);
        }
        let length = (frame.len() - 4) as u32;
        frame[..4].copy_from_slice(&length.to_be_bytes());
        Ok(frame)
    }

    pub(crate) fn busy(&self) -> Self {
        Self {
            v: 1,
            kind: Kind::DirectEnd,
            binding_id: self.binding_id.clone(),
            sender_epoch: self.receiver_epoch,
            receiver_epoch: self.sender_epoch,
            request_id: self.request_id,
            reason: None,
            turbo: None,
            ssid: None,
            passphrase: None,
            candidates: None,
            ttl_seconds: None,
            code: Some(EndCode::Busy),
        }
    }

    fn validate(&self) -> Result<(), Error> {
        if self.v != 1 || self.binding_id.is_empty() || self.binding_id.len() > 128 {
            return Err(Error::InvalidFrame);
        }
        let fields = (
            self.reason,
            self.ssid.as_ref(),
            self.passphrase.as_ref(),
            self.candidates.as_deref(),
            self.ttl_seconds,
            self.code,
        );
        if self.turbo.is_some()
            && (self.turbo != Some(true)
                || !matches!(self.kind, Kind::DirectGo | Kind::DirectOffer))
        {
            return Err(Error::InvalidFrame);
        }
        match (self.kind, fields) {
            (Kind::DirectGo, (None, Some(ssid), Some(password), None, Some(120), None))
                if valid_credentials(&ssid.0, &password.0) =>
            {
                Ok(())
            }
            (Kind::DirectRequest, (Some(_), None, None, None, None, None))
            | (Kind::DirectEnd, (None, None, None, None, None, Some(_))) => Ok(()),
            (
                Kind::DirectOffer,
                (None, Some(ssid), Some(password), Some(candidates), Some(120), None),
            ) if valid_offer(&ssid.0, &password.0, candidates) => Ok(()),
            _ => Err(Error::InvalidFrame),
        }
    }
}

fn valid_credentials(ssid: &str, password: &str) -> bool {
    let Some(suffix) = ssid.strip_prefix("DIRECT-PB-") else {
        return false;
    };
    suffix.len() == 12
        && suffix
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
        && password.len() == 32
        && password
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_'))
}

fn valid_offer(ssid: &str, password: &str, candidates: &[Candidate]) -> bool {
    let mut seen = HashSet::new();
    valid_credentials(ssid, password)
        && (1..=4).contains(&candidates.len())
        && candidates.iter().all(|candidate| {
            let first = candidate.ip.octets()[0];
            candidate.port != 0
                && first != 0
                && first != 127
                && first < 224
                && seen.insert(candidate)
        })
}

#[derive(Default)]
pub(crate) struct Arbitration {
    active: Option<(Uuid, Kind)>,
    ended: HashSet<Uuid>,
}

pub(crate) enum Decision {
    Deliver,
    Ignore,
    Busy,
}

impl Arbitration {
    pub(crate) fn apply(
        &mut self,
        frame: &DirectFrame,
        local: Role,
        outbound: bool,
    ) -> Result<Decision, Error> {
        use Decision::*;
        use Kind::*;
        // A preparation lease never owns an invitation or retires its id.
        if frame.preparation() {
            return Ok(Deliver);
        }
        let id = frame.request_id;
        if self.ended.contains(&id) {
            return if outbound {
                Err(Error::SessionMismatch)
            } else {
                Ok(Ignore)
            };
        }
        // Bound history without ever permitting reuse on this path. The host may reconnect.
        if self.ended.len() >= 4096 {
            return Err(Error::QueueFull);
        }
        if matches!(frame.reason, Some(Reason::GoReady | Reason::GoSkip)) {
            return if self.active == Some((id, DirectGo)) {
                Ok(Deliver)
            } else if outbound {
                Err(Error::SessionMismatch)
            } else {
                Ok(Ignore)
            };
        }
        if frame.kind == DirectEnd {
            self.ended.insert(id);
            if self.active.is_some_and(|(active, _)| active == id) {
                self.active = None;
                return Ok(Deliver);
            }
            return Ok(if outbound { Deliver } else { Ignore });
        }
        if let Some((active, phase)) = self.active {
            if active == id {
                if frame.kind == DirectRequest || phase == DirectOffer || phase == frame.kind {
                    return Ok(Ignore);
                }
            } else if local == Role::Windows && !outbound {
                self.ended.insert(id);
                return Ok(Busy);
            } else if local == Role::Android && !outbound && phase == DirectRequest {
                self.ended.insert(active);
            } else {
                return if outbound {
                    Err(Error::SessionMismatch)
                } else {
                    Ok(Ignore)
                };
            }
        }
        self.active = Some((id, frame.kind));
        Ok(Deliver)
    }
}
