use uuid::Uuid;

use super::{Block, TransferError};

pub type Sha256 = [u8; 32];

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct Checkpoint {
    pub offset: u64,
    pub prefix: Sha256,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct CommitReceipt {
    pub transfer_id: Uuid,
    pub length: u64,
    pub sha256: Sha256,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum ReceiveState {
    Writing,
    Committing(CommitReceipt),
    Committed(CommitReceipt),
    Canceled,
    Failed(TransferError),
}

/// Ordered platform operations for one (binding, direction, transfer ID). A sink owns
/// the file or clipboard resource. File sinks persist checkpoint and commit records.
pub trait TransferSink {
    fn write_at(&mut self, offset: u64, bytes: &[u8]) -> Result<(), TransferError>;
    fn truncate(&mut self, length: u64) -> Result<(), TransferError>;
    fn sync(&mut self) -> Result<(), TransferError>;
    fn current_length(&mut self) -> Result<u64, TransferError>;
    fn sha256_prefix(&mut self, length: u64) -> Result<Sha256, TransferError>;
    fn persist_checkpoint(&mut self, checkpoint: Checkpoint) -> Result<(), TransferError>;
    /// Durably records the reserved target before publication and accepts an identical retry.
    fn persist_intent(&mut self, receipt: CommitReceipt) -> Result<(), TransferError>;
    /// Atomically publishes the reserved object or confirms that the same object was
    /// already published. The sink must never create a second object on retry.
    fn publish(&mut self, receipt: CommitReceipt) -> Result<(), TransferError>;
    fn persist_receipt(&mut self, receipt: CommitReceipt) -> Result<(), TransferError>;
    /// Discards any unpublished content and records a terminal outcome if persistent.
    fn discard(&mut self, reason: TransferError) -> Result<(), TransferError>;
}

pub struct Receive {
    id: Uuid,
    declared_size: Option<u64>,
    durable: bool,
    offset: u64,
    state: ReceiveState,
}

impl Receive {
    pub fn new(id: Uuid, declared_size: Option<u64>, durable: bool) -> Result<Self, TransferError> {
        if id.is_nil() {
            return Err(TransferError::InvalidFrame);
        }
        Ok(Self {
            id,
            declared_size,
            durable,
            offset: 0,
            state: ReceiveState::Writing,
        })
    }

    pub fn state(&self) -> ReceiveState {
        self.state
    }

    pub fn offset(&self) -> u64 {
        self.offset
    }

    pub fn restore(
        &mut self,
        sink: &mut impl TransferSink,
        checkpoint: Option<Checkpoint>,
    ) -> Result<Option<Checkpoint>, TransferError> {
        self.require_writing()?;
        let valid = match checkpoint.filter(|checkpoint| {
            self.durable
                && checkpoint.offset > 0
                && self
                    .declared_size
                    .is_none_or(|size| checkpoint.offset <= size)
        }) {
            Some(checkpoint)
                if sink.current_length()? >= checkpoint.offset
                    && sink.sha256_prefix(checkpoint.offset)? == checkpoint.prefix =>
            {
                Some(checkpoint)
            }
            _ => None,
        };
        let offset = valid.map_or(0, |checkpoint| checkpoint.offset);
        sink.truncate(offset)?;
        sink.sync()?;
        self.offset = offset;
        Ok(valid)
    }

    pub fn write(
        &mut self,
        sink: &mut impl TransferSink,
        block: &Block,
    ) -> Result<u64, TransferError> {
        self.require_writing()?;
        if block.transfer_id != self.id || block.offset != self.offset || block.bytes.is_empty() {
            return self.fail(sink, TransferError::InvalidFrame);
        }
        let Some(next) = self
            .offset
            .checked_add(block.bytes.len() as u64)
            .filter(|&offset| self.declared_size.is_none_or(|size| offset <= size))
        else {
            return self.fail(sink, TransferError::InvalidFrame);
        };
        if let Err(error) = sink.write_at(self.offset, &block.bytes) {
            return self.fail(sink, error);
        }
        self.offset = next;
        Ok(next)
    }

    pub fn checkpoint(
        &mut self,
        sink: &mut impl TransferSink,
    ) -> Result<Checkpoint, TransferError> {
        self.require_writing()?;
        if !self.durable {
            return Err(TransferError::SourceReselectRequired);
        }
        sink.sync()?;
        let checkpoint = Checkpoint {
            offset: self.offset,
            prefix: sink.sha256_prefix(self.offset)?,
        };
        sink.persist_checkpoint(checkpoint)?;
        Ok(checkpoint)
    }

    /// The sender must also compare the local source identity for every reconnect.
    pub fn verify_source_prefix(
        checkpoint: Checkpoint,
        prefix_on_source: Sha256,
    ) -> Result<u64, TransferError> {
        (checkpoint.prefix == prefix_on_source)
            .then_some(checkpoint.offset)
            .ok_or(TransferError::SourceChanged)
    }

    pub fn finish(
        &mut self,
        sink: &mut impl TransferSink,
        length: u64,
        sha256: Sha256,
    ) -> Result<CommitReceipt, TransferError> {
        let receipt = CommitReceipt {
            transfer_id: self.id,
            length,
            sha256,
        };
        match self.state {
            ReceiveState::Committing(previous) | ReceiveState::Committed(previous)
                if receipt == previous =>
            {
                return self.complete_intent(sink, receipt);
            }
            _ => self.require_writing()?,
        }
        if length != self.offset || self.declared_size.is_some_and(|size| size != length) {
            return self.fail(sink, TransferError::InvalidFrame);
        }
        let actual = match sink.sync().and_then(|()| {
            if sink.current_length()? != length {
                return Err(TransferError::InvalidFrame);
            }
            sink.sha256_prefix(length)
        }) {
            Ok(hash) => hash,
            Err(error) => return self.fail(sink, error),
        };
        if actual != sha256 {
            return self.fail(sink, TransferError::HashMismatch);
        }
        self.state = ReceiveState::Committing(receipt);
        self.complete_intent(sink, receipt)
    }

    /// Recover a durable intent after process restart. Sink publication checks ownership
    /// and digest of the reserved target before returning success.
    pub fn recover_intent(
        &mut self,
        sink: &mut impl TransferSink,
        receipt: CommitReceipt,
    ) -> Result<CommitReceipt, TransferError> {
        self.require_writing()?;
        self.validate_durable_receipt(receipt)?;
        self.offset = receipt.length;
        self.state = ReceiveState::Committing(receipt);
        self.complete_intent(sink, receipt)
    }

    pub fn restore_receipt(&mut self, receipt: CommitReceipt) -> Result<(), TransferError> {
        self.require_writing()?;
        self.validate_durable_receipt(receipt)?;
        self.offset = receipt.length;
        self.state = ReceiveState::Committed(receipt);
        Ok(())
    }

    fn validate_durable_receipt(&self, receipt: CommitReceipt) -> Result<(), TransferError> {
        if !self.durable
            || receipt.transfer_id != self.id
            || self
                .declared_size
                .is_some_and(|size| size != receipt.length)
        {
            return Err(TransferError::InvalidFrame);
        }
        Ok(())
    }

    pub fn cancel(&mut self, sink: &mut impl TransferSink) -> Result<ReceiveState, TransferError> {
        match self.state {
            ReceiveState::Writing => {
                self.state = ReceiveState::Canceled;
                sink.discard(TransferError::Canceled)?;
            }
            ReceiveState::Committing(receipt) => {
                self.complete_intent(sink, receipt)?;
            }
            ReceiveState::Canceled => {
                sink.discard(TransferError::Canceled)?;
            }
            ReceiveState::Failed(reason) => {
                sink.discard(reason)?;
            }
            ReceiveState::Committed(_) => {}
        }
        Ok(self.state)
    }

    fn complete_intent(
        &mut self,
        sink: &mut impl TransferSink,
        receipt: CommitReceipt,
    ) -> Result<CommitReceipt, TransferError> {
        if self.state != ReceiveState::Committed(receipt) {
            sink.persist_intent(receipt)?;
            sink.publish(receipt)?;
            sink.persist_receipt(receipt)?;
            self.state = ReceiveState::Committed(receipt);
        }
        Ok(receipt)
    }

    fn require_writing(&self) -> Result<(), TransferError> {
        match self.state {
            ReceiveState::Writing => Ok(()),
            ReceiveState::Canceled => Err(TransferError::Canceled),
            ReceiveState::Failed(reason) => Err(reason),
            _ => Err(TransferError::SessionMismatch),
        }
    }

    fn fail<T>(
        &mut self,
        sink: &mut impl TransferSink,
        reason: TransferError,
    ) -> Result<T, TransferError> {
        self.state = ReceiveState::Failed(reason);
        sink.discard(reason)?;
        Err(reason)
    }
}

/// A remote name is a display label used as a single local filename component.
pub fn safe_display_name(name: &str) -> String {
    let mut safe = String::new();
    for character in name.chars() {
        let character = if character.is_control()
            || matches!(character, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*'
                | '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')
        {
            '_'
        } else {
            character
        };
        if safe.len() + character.len_utf8() > 200 {
            break;
        }
        safe.push(character);
    }
    let safe = safe.trim_matches([' ', '.']);
    if safe.is_empty() {
        return "received-file".into();
    }
    let stem = safe
        .split('.')
        .next()
        .unwrap()
        .trim_end()
        .to_ascii_uppercase();
    let port = stem
        .strip_prefix("COM")
        .or_else(|| stem.strip_prefix("LPT"));
    if matches!(
        stem.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CLOCK$" | "CONIN$" | "CONOUT$"
    ) || port.is_some_and(|number| {
        matches!(number.as_bytes(), [b'0'..=b'9']) || matches!(number, "¹" | "²" | "³")
    }) {
        return format!("_{safe}");
    }
    safe.into()
}
