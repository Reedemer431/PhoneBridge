use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::wire::{VERSION, check_json, uuid_text};

use super::TransferError;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum ControlPath {
    Lan,
    LanData,
    Rfcomm,
}

impl ControlPath {
    fn limit(self) -> usize {
        match self {
            Self::Lan | Self::LanData => 32 * 1024,
            Self::Rfcomm => 8 * 1024,
        }
    }
}

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq, Serialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ItemKind {
    File,
    Clipboard,
}

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq, Serialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum TransferStatus {
    Unknown,
    Pending,
    Canceled,
    Failed,
}

#[derive(Deserialize, Serialize)]
pub struct Rejection {
    pub code: String,
    pub retryable: bool,
}

#[derive(Deserialize, Serialize)]
#[serde(
    tag = "type",
    rename_all = "SCREAMING_SNAKE_CASE",
    rename_all_fields = "camelCase"
)]
pub enum Control {
    Offer {
        item_index: u32,
        item_count: u32,
        kind: ItemKind,
        #[serde(skip_serializing_if = "Option::is_none")]
        display_name: Option<String>,
        mime_type: String,
        total_bytes: Option<u64>,
        batch_total_bytes: Option<u64>,
        seekable: bool,
        #[serde(default, skip_serializing_if = "is_false")]
        restart: bool,
    },
    Accept {
        offset: u64,
        #[serde(skip_serializing_if = "Option::is_none")]
        prefix_sha256: Option<String>,
    },
    Reject {
        body: Rejection,
    },
    DataGrant {
        port: u16,
        token: String,
        ttl_seconds: u8,
    },
    DataOpen {
        token: String,
    },
    DataOpenOk,
    Progress {
        offset: u64,
    },
    Finish {
        size_bytes: u64,
        sha256: String,
    },
    Committed {
        size_bytes: u64,
        sha256: String,
    },
    Cancel {
        body: Rejection,
    },
    TransferQuery,
    TransferStatus {
        status: TransferStatus,
        #[serde(skip_serializing_if = "Option::is_none")]
        body: Option<Rejection>,
    },
}

fn is_false(value: &bool) -> bool {
    !*value
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ControlFrame {
    v: u32,
    pub binding_id: String,
    #[serde(deserialize_with = "uuid_text")]
    pub sender_epoch: Uuid,
    #[serde(deserialize_with = "uuid_text")]
    pub receiver_epoch: Uuid,
    #[serde(deserialize_with = "uuid_text")]
    pub batch_id: Uuid,
    #[serde(
        default,
        deserialize_with = "optional_uuid",
        skip_serializing_if = "Option::is_none"
    )]
    pub transfer_id: Option<Uuid>,
    #[serde(flatten)]
    pub control: Control,
}

impl ControlFrame {
    pub(crate) fn is_transfer_type(kind: &str) -> bool {
        matches!(
            kind,
            "OFFER"
                | "ACCEPT"
                | "REJECT"
                | "DATA_GRANT"
                | "DATA_OPEN"
                | "DATA_OPEN_OK"
                | "PROGRESS"
                | "FINISH"
                | "COMMITTED"
                | "CANCEL"
                | "TRANSFER_QUERY"
                | "TRANSFER_STATUS"
        )
    }
    pub fn new(
        binding_id: String,
        sender_epoch: Uuid,
        receiver_epoch: Uuid,
        batch_id: Uuid,
        transfer_id: Option<Uuid>,
        control: Control,
    ) -> Self {
        Self {
            v: VERSION,
            binding_id,
            sender_epoch,
            receiver_epoch,
            batch_id,
            transfer_id,
            control,
        }
    }

    pub fn decode(path: ControlPath, frame: &[u8]) -> Result<Self, TransferError> {
        let payload = frame.get(5..).ok_or(TransferError::InvalidFrame)?;
        if payload.is_empty()
            || payload.len() > path.limit()
            || frame[4] != 1
            || u32::from_be_bytes(frame[..4].try_into().unwrap()) as usize != payload.len() + 1
        {
            return Err(TransferError::InvalidFrame);
        }
        check_json(payload).map_err(|_| TransferError::InvalidFrame)?;
        let message: Self =
            serde_json::from_slice(payload).map_err(|_| TransferError::InvalidFrame)?;
        message.validate(path)?;
        Ok(message)
    }

    pub fn encode(&self, path: ControlPath) -> Result<Vec<u8>, TransferError> {
        self.validate(path)?;
        let bytes = serde_json::to_vec(self).map_err(|_| TransferError::InvalidFrame)?;
        if bytes.len() > path.limit() {
            return Err(TransferError::InvalidFrame);
        }
        let mut frame = Vec::with_capacity(bytes.len() + 5);
        frame.extend_from_slice(&((bytes.len() + 1) as u32).to_be_bytes());
        frame.push(1);
        frame.extend_from_slice(&bytes);
        Ok(frame)
    }

    fn validate(&self, path: ControlPath) -> Result<(), TransferError> {
        if self.v != VERSION
            || self.binding_id.is_empty()
            || self.binding_id.len() > 128
            || [self.sender_epoch, self.receiver_epoch, self.batch_id]
                .iter()
                .any(Uuid::is_nil)
            || self.transfer_id.is_some_and(|id| id.is_nil())
            || self.transfer_id.is_none()
                && !matches!(
                    self.control,
                    Control::Reject { .. } | Control::Cancel { .. }
                )
        {
            return Err(TransferError::InvalidFrame);
        }
        let on_data_stream = matches!(self.control, Control::DataOpen { .. } | Control::DataOpenOk);
        if on_data_stream != (path == ControlPath::LanData) {
            return Err(TransferError::InvalidFrame);
        }
        let valid = match &self.control {
            Control::Offer {
                item_index,
                item_count,
                kind,
                display_name,
                mime_type,
                total_bytes,
                batch_total_bytes,
                seekable,
                restart,
            } => {
                if path == ControlPath::Rfcomm
                    && (total_bytes.is_none() || batch_total_bytes.is_none())
                {
                    return Err(TransferError::InvalidFrame);
                }
                let consistent_size = match (total_bytes, batch_total_bytes) {
                    (Some(total), Some(batch)) if *item_count == 1 => total == batch,
                    (Some(total), Some(batch)) => total <= batch,
                    (None, Some(_)) => false,
                    (_, None) => true,
                };
                *item_index < *item_count
                    && consistent_size
                    && match kind {
                        ItemKind::File => {
                            display_name
                                .as_ref()
                                .is_some_and(|name| !name.is_empty() && name.len() <= 255)
                                && valid_mime(mime_type)
                        }
                        ItemKind::Clipboard => {
                            *item_count == 1
                                && !seekable
                                && !restart
                                && display_name.is_none()
                                && total_bytes.is_some_and(|length| length > 0)
                                && matches!(
                                    mime_type.as_str(),
                                    "text/plain;charset=utf-8" | "image/png"
                                )
                        }
                    }
            }
            Control::Accept {
                offset,
                prefix_sha256,
            } => match (*offset, prefix_sha256) {
                (0, None) => true,
                (1.., Some(hash)) => hex_32(hash),
                _ => false,
            },
            Control::DataGrant {
                port,
                token,
                ttl_seconds,
            } => {
                path == ControlPath::Lan
                    && *port > 0
                    && (1..=30).contains(ttl_seconds)
                    && hex_32(token)
            }
            Control::DataOpen { token } => hex_32(token),
            Control::Finish { sha256, .. } | Control::Committed { sha256, .. } => hex_32(sha256),
            Control::Reject { body } | Control::Cancel { body } => valid_code(&body.code),
            Control::TransferStatus { status, body } => match (status, body) {
                (TransferStatus::Failed, Some(body)) => valid_code(&body.code),
                (TransferStatus::Failed, None) | (_, Some(_)) => false,
                _ => true,
            },
            _ => true,
        };
        valid.then_some(()).ok_or(TransferError::InvalidFrame)
    }
}

fn optional_uuid<'de, D: serde::Deserializer<'de>>(
    deserializer: D,
) -> Result<Option<Uuid>, D::Error> {
    #[derive(Deserialize)]
    struct StrictUuid(#[serde(deserialize_with = "uuid_text")] Uuid);
    Ok(Option::<StrictUuid>::deserialize(deserializer)?.map(|id| id.0))
}

fn hex_32(text: &str) -> bool {
    text.len() == 64
        && text
            .bytes()
            .all(|byte| matches!(byte, b'0'..=b'9' | b'a'..=b'f'))
}

fn valid_code(code: &str) -> bool {
    !code.is_empty()
        && code.len() <= 64
        && code
            .bytes()
            .all(|byte| matches!(byte, b'A'..=b'Z' | b'0'..=b'9' | b'_'))
}

fn valid_mime(mime: &str) -> bool {
    mime.len() <= 127
        && mime.split_once('/').is_some_and(|(category, subtype)| {
            [category, subtype].into_iter().all(|part| {
                !part.is_empty()
                    && part.bytes().all(|byte| {
                        byte.is_ascii_lowercase()
                            || byte.is_ascii_digit()
                            || b"!#$%&'+-.^_`|~".contains(&byte)
                    })
            })
        })
}
