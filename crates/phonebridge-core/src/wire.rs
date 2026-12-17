use std::collections::HashSet;
use std::io::{self, Read};

use serde::de::{self, MapAccess, SeqAccess, Visitor};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

pub(crate) const VERSION: u32 = 1;
pub(crate) const NOTIFICATION_ACK: &str = "NOTIFICATION_ACK";
const CONTROL: u8 = 1;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum Link {
    Lan,
    Rfcomm,
}

impl Link {
    pub(crate) fn control_limit(self) -> usize {
        match self {
            Self::Lan => 32 * 1024,
            Self::Rfcomm => 8 * 1024,
        }
    }

    pub(crate) fn index(self) -> usize {
        usize::from(self == Self::Rfcomm)
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum Error {
    InvalidFrame,
    InvalidNotification,
    UnsupportedVersion,
    Unauthenticated,
    SessionMismatch,
    Direction,
    SequenceConflict,
    QueueFull,
    Offline,
    Io,
    UnsupportedFeature,
}

#[derive(Clone, Deserialize, Eq, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Notification {
    pub app_id: String,
    pub app_name: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sender: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub preview: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub otp: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub icon_ref: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub test_id: Option<Uuid>,
    pub suppress_popup: bool,
}

impl Notification {
    pub(crate) fn from_json(input: &[u8]) -> Result<Self, Error> {
        check_json(input)?;
        let body: Self = serde_json::from_slice(input).map_err(|_| Error::InvalidNotification)?;
        body.validate()?;
        Ok(body)
    }

    pub(crate) fn validate(&self) -> Result<(), Error> {
        if self.app_id.is_empty()
            || self.app_id.len() > 255
            || self.app_name.is_empty()
            || self.app_name.len() > 256
            || self.sender.as_ref().is_some_and(|text| text.len() > 512)
            || self
                .preview
                .as_ref()
                .is_some_and(|text| text.len() > 12_288)
            || self.otp.as_ref().is_some_and(|otp| {
                !(4..=8).contains(&otp.len()) || !otp.bytes().all(|byte| byte.is_ascii_digit())
            })
            || self
                .icon_ref
                .as_ref()
                .is_some_and(|id| id.is_empty() || id.len() > 128)
        {
            return Err(Error::InvalidNotification);
        }
        Ok(())
    }
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Context {
    pub binding_id: String,
    #[serde(deserialize_with = "uuid_text")]
    pub sender_epoch: Uuid,
    #[serde(deserialize_with = "uuid_text")]
    pub receiver_epoch: Uuid,
}

pub(crate) fn uuid_text<'de, D: serde::Deserializer<'de>>(
    deserializer: D,
) -> Result<Uuid, D::Error> {
    let text = String::deserialize(deserializer)?;
    let id = Uuid::try_parse(&text).map_err(de::Error::custom)?;
    if id.is_nil() || &*id.hyphenated().encode_lower(&mut Uuid::encode_buffer()) != text.as_str() {
        return Err(de::Error::custom(
            "UUID must be nonzero, lowercase and hyphenated",
        ));
    }
    Ok(id)
}

#[derive(Deserialize, Serialize)]
#[serde(
    tag = "type",
    rename_all = "SCREAMING_SNAKE_CASE",
    rename_all_fields = "camelCase"
)]
pub(crate) enum Message {
    Hello {
        binding_id: String,
        #[serde(deserialize_with = "uuid_text")]
        sender_epoch: Uuid,
        minor: u32,
        capabilities: Vec<String>,
    },
    HelloAck {
        #[serde(flatten)]
        context: Context,
        minor: u32,
        capabilities: Vec<String>,
    },
    Notification {
        #[serde(flatten)]
        context: Context,
        #[serde(deserialize_with = "uuid_text")]
        message_id: Uuid,
        seq: u64,
        body: Notification,
    },
    Ack {
        #[serde(flatten)]
        context: Context,
        #[serde(deserialize_with = "uuid_text")]
        message_id: Uuid,
        seq: u64,
    },
    Ping {
        #[serde(flatten)]
        context: Context,
    },
    Pong {
        #[serde(flatten)]
        context: Context,
    },
    Error {
        body: ErrorBody,
    },
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ErrorBody {
    pub code: String,
    pub retryable: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub supported_major: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub received_major: Option<u32>,
}

pub(crate) enum Incoming {
    Known(Message),
    Transfer,
    Direct,
    ForeignVersion { major: u32, hello: bool },
    Unsupported,
}

#[derive(Deserialize, Serialize)]
struct Envelope {
    v: u32,
    #[serde(flatten)]
    message: Message,
}

pub(crate) fn encode(link: Link, message: Message) -> Result<Vec<u8>, Error> {
    let mut envelope = Envelope {
        v: VERSION,
        message,
    };
    let mut payload = serde_json::to_vec(&envelope).map_err(|_| Error::InvalidFrame)?;
    while payload.len() > link.control_limit() {
        let Message::Notification { body, .. } = &mut envelope.message else {
            return Err(Error::InvalidFrame);
        };
        if let Some(preview) = body.preview.as_mut().filter(|preview| !preview.is_empty()) {
            preview.truncate(preview.floor_char_boundary(preview.len() / 2));
        } else if body.sender.take().is_none() {
            return Err(Error::InvalidFrame);
        }
        payload = serde_json::to_vec(&envelope).map_err(|_| Error::InvalidFrame)?;
    }
    let mut frame = Vec::with_capacity(payload.len() + 5);
    frame.extend_from_slice(&((payload.len() as u32) + 1).to_be_bytes());
    frame.push(CONTROL);
    frame.extend(payload);
    Ok(frame)
}

pub(crate) fn frame_size(link: Link, header: [u8; 5]) -> Result<usize, Error> {
    let len = u32::from_be_bytes(header[..4].try_into().expect("four prefix bytes")) as usize;
    if header[4] != CONTROL || !(2..=link.control_limit() + 1).contains(&len) {
        return Err(Error::InvalidFrame);
    }
    Ok(4 + len)
}

pub(crate) fn decode(link: Link, input: &[u8]) -> Result<Incoming, Error> {
    let header: [u8; 5] = input
        .get(..5)
        .ok_or(Error::InvalidFrame)?
        .try_into()
        .expect("five header bytes");
    if input.len() != frame_size(link, header)? {
        return Err(Error::InvalidFrame);
    }
    #[derive(Deserialize)]
    struct Header {
        v: u32,
        #[serde(rename = "type")]
        kind: String,
    }
    let payload = &input[5..];
    check_json(payload)?;
    let header: Header = serde_json::from_slice(payload).map_err(|_| Error::InvalidFrame)?;
    if header.v != VERSION {
        return Ok(Incoming::ForeignVersion {
            major: header.v,
            hello: header.kind == "HELLO",
        });
    }
    if crate::transfer::ControlFrame::is_transfer_type(&header.kind) {
        return Ok(Incoming::Transfer);
    }
    if crate::direct::Kind::recognizes(&header.kind) {
        return Ok(Incoming::Direct);
    }
    if !matches!(
        header.kind.as_str(),
        "HELLO" | "HELLO_ACK" | "NOTIFICATION" | "ACK" | "ERROR" | "PING" | "PONG"
    ) {
        return Ok(Incoming::Unsupported);
    }
    let envelope: Envelope = serde_json::from_slice(payload).map_err(|_| Error::InvalidFrame)?;
    if let Message::Hello { capabilities, .. } | Message::HelloAck { capabilities, .. } =
        &envelope.message
    {
        let mut unique = HashSet::new();
        if !capabilities.iter().all(|item| unique.insert(item)) {
            return Err(Error::InvalidFrame);
        }
    }
    Ok(Incoming::Known(envelope.message))
}

pub(crate) fn read_frame(
    link: Link,
    reader: &mut impl Read,
    rfcomm_path: crate::transfer::DataPath,
) -> Result<Option<Vec<u8>>, Error> {
    let mut header = [0; 5];
    loop {
        match reader.read(&mut header[..1]) {
            Ok(0) => return Ok(None),
            Ok(_) => break,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
            Err(_) => return Err(Error::Io),
        }
    }
    reader.read_exact(&mut header[1..]).map_err(read_error)?;
    let size = if link == Link::Rfcomm && header[4] == 0x02 {
        let limit = rfcomm_path.block_limit().map_err(|_| Error::InvalidFrame)?;
        let length = u32::from_be_bytes(header[..4].try_into().unwrap()) as usize;
        if !(26..=crate::transfer::DATA_HEADER + limit).contains(&length) {
            return Err(Error::InvalidFrame);
        }
        4 + length
    } else {
        frame_size(link, header)?
    };
    let mut frame = vec![0; size];
    frame[..5].copy_from_slice(&header);
    if let Err(error) = reader.read_exact(&mut frame[5..]) {
        if link == Link::Rfcomm {
            crate::direct::wipe(&mut frame);
        }
        return Err(read_error(error));
    }
    Ok(Some(frame))
}

pub(crate) fn check_json(input: &[u8]) -> Result<(), Error> {
    serde_json::from_slice::<CheckedJson>(input)
        .map(|_| ())
        .map_err(|_| Error::InvalidFrame)
}

struct CheckedJson;

impl<'de> Deserialize<'de> for CheckedJson {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        deserializer.deserialize_any(JsonVisitor)
    }
}

struct JsonVisitor;

impl<'de> Visitor<'de> for JsonVisitor {
    type Value = CheckedJson;

    fn expecting(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str("JSON without duplicate object keys")
    }

    fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
        let mut seen = HashSet::new();
        while let Some(key) = map.next_key::<String>()? {
            if !seen.insert(key) {
                return Err(de::Error::custom("duplicate JSON key"));
            }
            map.next_value::<CheckedJson>()?;
        }
        Ok(CheckedJson)
    }

    fn visit_seq<S: SeqAccess<'de>>(self, mut seq: S) -> Result<Self::Value, S::Error> {
        while seq.next_element::<CheckedJson>()?.is_some() {}
        Ok(CheckedJson)
    }

    fn visit_bool<E>(self, _: bool) -> Result<Self::Value, E> {
        Ok(CheckedJson)
    }
    fn visit_i64<E>(self, _: i64) -> Result<Self::Value, E> {
        Ok(CheckedJson)
    }
    fn visit_u64<E>(self, _: u64) -> Result<Self::Value, E> {
        Ok(CheckedJson)
    }
    fn visit_f64<E>(self, _: f64) -> Result<Self::Value, E> {
        Ok(CheckedJson)
    }
    fn visit_str<E>(self, _: &str) -> Result<Self::Value, E> {
        Ok(CheckedJson)
    }
    fn visit_unit<E>(self) -> Result<Self::Value, E> {
        Ok(CheckedJson)
    }
}

fn read_error(error: io::Error) -> Error {
    if error.kind() == io::ErrorKind::UnexpectedEof {
        Error::InvalidFrame
    } else {
        Error::Io
    }
}
