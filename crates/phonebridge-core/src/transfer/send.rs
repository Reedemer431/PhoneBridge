use std::io::{Read, Write};

use uuid::Uuid;

use super::{Block, Checkpoint, CommitReceipt, DataPath, Sha256, TransferError};

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SendState {
    AwaitingAccept,
    Sending,
    Paused,
    AwaitingCommit(CommitReceipt),
    Completed(CommitReceipt),
    Canceled,
}

/// One outbound item. The host serializes this with routing and source state. It parks
/// the item while awaiting a block receipt and remains free to dispatch control frames.
pub struct Send {
    id: Uuid,
    declared_size: Option<u64>,
    path: DataPath,
    acknowledged: u64,
    block_end: Option<u64>,
    eof: bool,
    state: SendState,
    buffer: Vec<u8>,
}

impl Send {
    pub fn new(
        id: Uuid,
        declared_size: Option<u64>,
        path: DataPath,
    ) -> Result<Self, TransferError> {
        if id.is_nil() {
            return Err(TransferError::InvalidFrame);
        }
        path.block_limit()?;
        Ok(Self {
            id,
            declared_size,
            path,
            acknowledged: 0,
            block_end: None,
            eof: false,
            state: SendState::AwaitingAccept,
            buffer: Vec::new(),
        })
    }

    pub fn state(&self) -> SendState {
        self.state
    }

    pub fn acknowledged(&self) -> u64 {
        self.acknowledged
    }

    /// For a resumed item, the host verifies its platform source identity and hashes
    /// the accepted prefix, then seeks or reopens the source at the returned position.
    pub fn accept(
        &mut self,
        offset: u64,
        checkpoint: Option<(Checkpoint, Sha256)>,
    ) -> Result<(), TransferError> {
        if !matches!(self.state, SendState::AwaitingAccept | SendState::Paused)
            || self.declared_size.is_some_and(|size| offset > size)
        {
            return Err(TransferError::SessionMismatch);
        }
        match (offset, checkpoint) {
            (0, None) => {}
            (_, Some((point, source_hash))) if offset > 0 && point.offset == offset => {
                super::Receive::verify_source_prefix(point, source_hash)?;
            }
            _ => return Err(TransferError::InvalidFrame),
        }
        self.acknowledged = offset;
        self.block_end = None;
        self.eof = false;
        self.state = SendState::Sending;
        Ok(())
    }

    /// Writes at most one frame and keeps only its end offset until PROGRESS arrives.
    /// EOF, pacing and I/O are driven on a worker rather than the control reader.
    pub fn write_next(
        &mut self,
        source: &mut impl Read,
        stream: &mut impl Write,
    ) -> Result<bool, TransferError> {
        if self.state != SendState::Sending {
            return Err(TransferError::SessionMismatch);
        }
        if self.eof || self.block_end.is_some() {
            return Ok(false);
        }
        let block_limit = self.path.block_limit()?;
        let remaining = self.declared_size.map(|size| size - self.acknowledged);
        let read_limit =
            remaining.map_or(block_limit, |size| size.min(block_limit as u64) as usize);
        self.buffer.resize(read_limit.max(1), 0);
        let read = match super::bluetooth::read_retry(source, &mut self.buffer) {
            Ok(count) => count,
            Err(error) => {
                self.pause();
                return Err(error.into());
            }
        };
        if read_limit == 0 && read != 0 || read == 0 && remaining.is_some_and(|size| size != 0) {
            self.state = SendState::Canceled;
            return Err(TransferError::SourceChanged);
        }
        if read == 0 {
            self.eof = true;
            return Ok(false);
        }
        let end = self
            .acknowledged
            .checked_add(read as u64)
            .ok_or(TransferError::InvalidFrame)?;
        // Mark the attempt before writing. If writing fails, the host must re-open from
        // an independently verified checkpoint, even if the peer received the last bytes.
        self.block_end = Some(end);
        if let Err(error) = Block::write(
            self.path,
            stream,
            self.id,
            self.acknowledged,
            &self.buffer[..read],
        ) {
            self.pause();
            return Err(error);
        }
        Ok(true)
    }

    pub fn progress(&mut self, offset: u64) -> Result<bool, TransferError> {
        if self.state != SendState::Sending {
            return Err(TransferError::SessionMismatch);
        }
        if offset <= self.acknowledged {
            return Ok(false);
        }
        if self.block_end != Some(offset) {
            return Err(TransferError::InvalidFrame);
        }
        self.acknowledged = offset;
        self.block_end = None;
        Ok(true)
    }

    pub fn finish(&mut self, sha256: Sha256) -> Result<CommitReceipt, TransferError> {
        if self.state != SendState::Sending || self.block_end.is_some() || !self.eof {
            return Err(TransferError::SessionMismatch);
        }
        let receipt = CommitReceipt {
            transfer_id: self.id,
            length: self.acknowledged,
            sha256,
        };
        self.state = SendState::AwaitingCommit(receipt);
        Ok(receipt)
    }

    pub fn committed(&mut self, receipt: CommitReceipt) -> Result<(), TransferError> {
        match self.state {
            SendState::AwaitingCommit(expected) | SendState::Completed(expected)
                if receipt == expected =>
            {
                self.state = SendState::Completed(receipt);
                Ok(())
            }
            SendState::AwaitingCommit(_) => Err(TransferError::HashMismatch),
            _ => Err(TransferError::SessionMismatch),
        }
    }

    /// Retains a sent FINISH for a query by the original ID. The next ACCEPT can only
    /// restart a data attempt after the receiver establishes that it never committed.
    pub fn pause(&mut self) {
        if matches!(self.state, SendState::AwaitingAccept | SendState::Sending) {
            self.state = SendState::Paused;
        }
    }

    pub fn retry_uncommitted(&mut self, path: DataPath) -> Result<(), TransferError> {
        if !matches!(self.state, SendState::Paused | SendState::AwaitingCommit(_)) {
            return Err(TransferError::SessionMismatch);
        }
        path.block_limit()?;
        self.path = path;
        self.state = SendState::AwaitingAccept;
        Ok(())
    }

    pub fn canceled(&mut self) {
        if !matches!(self.state, SendState::Completed(_)) {
            self.state = SendState::Canceled;
        }
    }
}
