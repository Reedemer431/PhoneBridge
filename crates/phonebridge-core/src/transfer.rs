//! Shared transfer limits, frame decoding and state independent of platform I/O.

mod bluetooth;
mod control;
mod grants;
mod receive;
mod send;

pub use bluetooth::{BatchItem, BluetoothBatch, BluetoothSource, prepare_bluetooth_batch};
pub use control::{Control, ControlFrame, ControlPath, ItemKind, Rejection, TransferStatus};
pub use grants::{DataGrant, DataGrants, DataLane, DataToken, Direction, GrantScope};
pub use receive::{
    Checkpoint, CommitReceipt, Receive, ReceiveState, Sha256, TransferSink, safe_display_name,
};
pub use send::{Send, SendState};

use std::io::{self, Read, Write};

use uuid::Uuid;

pub const BLUETOOTH_BATCH_LIMIT: u64 = 5_242_880;
const LAN_BLOCK: usize = 256 * 1024;
pub const RFCOMM_BLOCK: usize = 8 * 1024;
pub const RFCOMM_PIPELINE_BLOCK: usize = 16 * 1024;
pub const RFCOMM_PIPELINE: &str = "RFCOMM_PIPELINE_V1";
const DATA_KIND: u8 = 0x02;
pub(crate) const DATA_HEADER: usize = 1 + 16 + 8;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum TransferError {
    InvalidFrame,
    SessionMismatch,
    UnsupportedFeature,
    BluetoothSizeLimitExceeded,
    SourceChanged,
    SourceReselectRequired,
    HashMismatch,
    NoSpace,
    Canceled,
    QueueFull,
    Io(io::ErrorKind),
}

impl TransferError {
    pub fn code(self) -> &'static str {
        match self {
            Self::InvalidFrame => "INVALID_FRAME",
            Self::SessionMismatch => "SESSION_MISMATCH",
            Self::UnsupportedFeature => "UNSUPPORTED_FEATURE",
            Self::BluetoothSizeLimitExceeded => "BLUETOOTH_SIZE_LIMIT_EXCEEDED",
            Self::SourceChanged => "SOURCE_CHANGED",
            Self::SourceReselectRequired => "SOURCE_RESELECT_REQUIRED",
            Self::HashMismatch => "HASH_MISMATCH",
            Self::NoSpace => "NO_SPACE",
            Self::Canceled => "CANCELED",
            Self::QueueFull => "QUEUE_FULL",
            Self::Io(_) => "PLATFORM_ERROR",
        }
    }
}

impl From<io::Error> for TransferError {
    fn from(error: io::Error) -> Self {
        match error.kind() {
            io::ErrorKind::StorageFull => Self::NoSpace,
            io::ErrorKind::UnexpectedEof => Self::InvalidFrame,
            kind => Self::Io(kind),
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum DataPath {
    LanControl,
    LanData,
    Rfcomm { small_transfer: bool },
    RfcommPipeline,
}

impl DataPath {
    pub fn block_limit(self) -> Result<usize, TransferError> {
        match self {
            Self::LanData => Ok(LAN_BLOCK),
            Self::RfcommPipeline => Ok(RFCOMM_PIPELINE_BLOCK),
            Self::Rfcomm {
                small_transfer: true,
            } => Ok(RFCOMM_BLOCK),
            Self::Rfcomm {
                small_transfer: false,
            } => Err(TransferError::UnsupportedFeature),
            Self::LanControl => Err(TransferError::InvalidFrame),
        }
    }
}

pub struct Block {
    pub transfer_id: Uuid,
    pub offset: u64,
    pub bytes: Vec<u8>,
}

impl Block {
    /// Reads a complete frame, checking its path and length before allocating the payload.
    pub fn read(path: DataPath, stream: &mut impl Read) -> Result<Option<Self>, TransferError> {
        let limit = path.block_limit()?;
        let mut prefix = [0; 5];
        if bluetooth::read_retry(stream, &mut prefix[..1])? == 0 {
            return Ok(None);
        }
        stream.read_exact(&mut prefix[1..])?;
        let length = u32::from_be_bytes(prefix[..4].try_into().unwrap()) as usize;
        if prefix[4] != DATA_KIND || !(DATA_HEADER + 1..=DATA_HEADER + limit).contains(&length) {
            return Err(TransferError::InvalidFrame);
        }
        let mut id = [0; 16];
        let mut offset = [0; 8];
        stream.read_exact(&mut id)?;
        stream.read_exact(&mut offset)?;
        let transfer_id = Uuid::from_bytes(id);
        let offset = u64::from_be_bytes(offset);
        let payload = length - DATA_HEADER;
        if transfer_id.is_nil() || offset.checked_add(payload as u64).is_none() {
            return Err(TransferError::InvalidFrame);
        }
        let mut bytes = vec![0; payload];
        stream.read_exact(&mut bytes)?;
        Ok(Some(Self {
            transfer_id,
            offset,
            bytes,
        }))
    }

    pub fn write(
        path: DataPath,
        stream: &mut impl Write,
        transfer_id: Uuid,
        offset: u64,
        bytes: &[u8],
    ) -> Result<(), TransferError> {
        let limit = path.block_limit()?;
        if transfer_id.is_nil()
            || bytes.is_empty()
            || bytes.len() > limit
            || offset.checked_add(bytes.len() as u64).is_none()
        {
            return Err(TransferError::InvalidFrame);
        }
        let mut header = [0; 4 + DATA_HEADER];
        header[..4].copy_from_slice(&((DATA_HEADER + bytes.len()) as u32).to_be_bytes());
        header[4] = DATA_KIND;
        header[5..21].copy_from_slice(transfer_id.as_bytes());
        header[21..].copy_from_slice(&offset.to_be_bytes());
        stream.write_all(&header)?;
        stream.write_all(bytes)?;
        Ok(())
    }
}

/// The original confirmed batch length controls fallback, including bytes already sent.
pub fn can_fall_back_to_bluetooth(original_size: Option<u64>, negotiated: bool) -> bool {
    negotiated && original_size.is_some_and(|size| size <= BLUETOOTH_BATCH_LIMIT)
}
