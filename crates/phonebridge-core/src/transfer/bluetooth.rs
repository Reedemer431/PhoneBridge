use std::collections::{HashMap, HashSet};
use std::io::{self, Read};

use uuid::Uuid;

use super::{BLUETOOTH_BATCH_LIMIT, Block, DataPath, RFCOMM_BLOCK, TransferError};

pub struct BluetoothSource<R> {
    pub expected_length: Option<u64>,
    pub reader: R,
}

/// Prepares the entire batch before the caller emits any OFFER. Reserving known lengths
/// up front prevents an unknown source from consuming another item's available budget.
pub fn prepare_bluetooth_batch<R: Read>(
    sources: Vec<BluetoothSource<R>>,
) -> Result<Vec<Vec<u8>>, TransferError> {
    if sources.is_empty() {
        return Err(TransferError::InvalidFrame);
    }
    let known = sources
        .iter()
        .filter_map(|source| source.expected_length)
        .try_fold(0_u64, |total, size| {
            total
                .checked_add(size)
                .filter(|&value| value <= BLUETOOTH_BATCH_LIMIT)
                .ok_or(TransferError::BluetoothSizeLimitExceeded)
        })?;
    let mut unreserved = BLUETOOTH_BATCH_LIMIT - known;
    let mut prepared = Vec::with_capacity(sources.len());
    for mut source in sources {
        let limit = source.expected_length.unwrap_or(unreserved);
        let mut content = Vec::with_capacity(limit as usize);
        let mut buffer = [0; RFCOMM_BLOCK];
        while (content.len() as u64) < limit {
            let count = buffer.len().min(limit as usize - content.len());
            let count = read_retry(&mut source.reader, &mut buffer[..count])?;
            if count == 0 {
                break;
            }
            content.extend_from_slice(&buffer[..count]);
        }
        if content.len() as u64 == limit && read_retry(&mut source.reader, &mut buffer[..1])? != 0 {
            return Err(if source.expected_length.is_none() || unreserved == 0 {
                TransferError::BluetoothSizeLimitExceeded
            } else {
                TransferError::SourceChanged
            });
        }
        if let Some(expected) = source.expected_length {
            if content.len() as u64 != expected {
                return Err(TransferError::SourceChanged);
            }
        } else {
            unreserved -= content.len() as u64;
        }
        content.shrink_to_fit();
        prepared.push(content);
    }
    Ok(prepared)
}

pub(super) fn read_retry(reader: &mut impl Read, output: &mut [u8]) -> io::Result<usize> {
    loop {
        match reader.read(output) {
            Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
            result => return result,
        }
    }
}

#[derive(Clone, Copy)]
pub struct BatchItem {
    pub batch_id: Uuid,
    pub transfer_id: Uuid,
    pub index: u32,
    pub count: u32,
    pub total_bytes: u64,
    pub batch_total_bytes: u64,
}

/// The receiver creates an admission ledger only after all OFFERs are available.
pub struct BluetoothBatch {
    block_limit: usize,
    batch_total: u64,
    written: u64,
    items: HashMap<Uuid, (u64, u64)>,
}

impl BluetoothBatch {
    pub fn admit(items: &[BatchItem], negotiated: bool) -> Result<Self, TransferError> {
        Self::admit_on(
            items,
            DataPath::Rfcomm {
                small_transfer: negotiated,
            },
        )
    }

    pub fn admit_on(items: &[BatchItem], path: DataPath) -> Result<Self, TransferError> {
        if !matches!(path, DataPath::Rfcomm { .. } | DataPath::RfcommPipeline) {
            return Err(TransferError::InvalidFrame);
        }
        let block_limit = path.block_limit()?;
        let first = items.first().ok_or(TransferError::InvalidFrame)?;
        if first.batch_id.is_nil() || first.count as usize != items.len() {
            return Err(TransferError::InvalidFrame);
        }
        let mut indexes = HashSet::with_capacity(items.len());
        let mut offsets = HashMap::with_capacity(items.len());
        let mut total = 0_u64;
        for item in items {
            if item.batch_id != first.batch_id
                || item.count != first.count
                || item.batch_total_bytes != first.batch_total_bytes
                || item.index >= item.count
                || item.transfer_id.is_nil()
                || !indexes.insert(item.index)
                || offsets
                    .insert(item.transfer_id, (0, item.total_bytes))
                    .is_some()
            {
                return Err(TransferError::InvalidFrame);
            }
            total = total
                .checked_add(item.total_bytes)
                .ok_or(TransferError::BluetoothSizeLimitExceeded)?;
            if total > BLUETOOTH_BATCH_LIMIT || item.batch_total_bytes > BLUETOOTH_BATCH_LIMIT {
                return Err(TransferError::BluetoothSizeLimitExceeded);
            }
        }
        if total != first.batch_total_bytes {
            return Err(TransferError::InvalidFrame);
        }
        Ok(Self {
            block_limit,
            batch_total: total,
            written: 0,
            items: offsets,
        })
    }

    /// Accounts for a verified receiver checkpoint before accepting blocks for this item.
    pub fn resume_at(&mut self, id: Uuid, offset: u64) -> Result<(), TransferError> {
        let (current, limit) = self.items.get_mut(&id).ok_or(TransferError::InvalidFrame)?;
        if *current != 0 || offset > *limit || offset > self.batch_total - self.written {
            return Err(TransferError::InvalidFrame);
        }
        *current = offset;
        self.written += offset;
        Ok(())
    }

    /// Validates direction-local quota before invoking the platform writer. The returned
    /// offset may become a PROGRESS receipt only after that writer has succeeded.
    pub fn accept_block(
        &mut self,
        block: &Block,
        write: impl FnOnce(&[u8]) -> Result<(), TransferError>,
    ) -> Result<u64, TransferError> {
        let (offset, length) = self
            .items
            .get_mut(&block.transfer_id)
            .ok_or(TransferError::InvalidFrame)?;
        let size = block.bytes.len() as u64;
        if block.offset != *offset || size == 0 || size > self.block_limit as u64 {
            return Err(TransferError::InvalidFrame);
        }
        if size > *length - *offset || size > self.batch_total - self.written {
            return Err(TransferError::BluetoothSizeLimitExceeded);
        }
        write(&block.bytes)?;
        *offset += size;
        self.written += size;
        Ok(*offset)
    }
}
