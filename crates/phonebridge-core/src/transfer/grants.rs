use std::time::{Duration, Instant};

use uuid::Uuid;

use super::TransferError;

const TTL: Duration = Duration::from_secs(30);
const MAX_OUTSTANDING: usize = 2;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum Direction {
    AndroidToWindows,
    WindowsToAndroid,
}

/// A grant belongs to one authenticated control-path generation and one accepted item.
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct GrantScope {
    pub binding_id: String,
    pub path_id: u64,
    pub android_epoch: Uuid,
    pub windows_epoch: Uuid,
    pub direction: Direction,
    pub batch_id: Uuid,
    pub transfer_id: Uuid,
}

#[derive(Clone, Copy)]
pub struct DataToken(pub [u8; 32]);

pub struct DataGrant {
    pub token: DataToken,
    pub expires_at: Instant,
}

#[derive(Default)]
pub struct DataGrants {
    pending: Vec<(GrantScope, DataGrant)>,
    active: Vec<GrantScope>,
}

impl DataGrants {
    pub fn issue(&mut self, scope: GrantScope, now: Instant) -> Result<DataGrant, TransferError> {
        self.pending.retain(|(_, grant)| now < grant.expires_at);
        if scope.path_id == 0
            || scope.binding_id.is_empty()
            || scope.binding_id.len() > 128
            || scope.transfer_id.is_nil()
            || scope.batch_id.is_nil()
            || scope.android_epoch.is_nil()
            || scope.windows_epoch.is_nil()
        {
            return Err(TransferError::SessionMismatch);
        }
        if self
            .pending
            .iter()
            .any(|(current, _)| current.direction == scope.direction)
            || self
                .active
                .iter()
                .any(|current| current.direction == scope.direction)
            || self.pending.len() >= MAX_OUTSTANDING
        {
            return Err(TransferError::QueueFull);
        }
        let mut token = [0; 32];
        getrandom::fill(&mut token).map_err(|_| TransferError::Io(std::io::ErrorKind::Other))?;
        let expires_at = now.checked_add(TTL).ok_or(TransferError::InvalidFrame)?;
        let token = DataToken(token);
        self.pending.push((scope, DataGrant { token, expires_at }));
        Ok(DataGrant { token, expires_at })
    }

    /// Called serially after the independent TLS connection authenticates under the same binding.
    pub fn consume(
        &mut self,
        scope: &GrantScope,
        token: &DataToken,
        now: Instant,
    ) -> Result<(), TransferError> {
        self.pending.retain(|(_, grant)| now < grant.expires_at);
        let position = self
            .pending
            .iter()
            .position(|(current, grant)| current == scope && same_token(&grant.token, token))
            .ok_or(TransferError::SessionMismatch)?;
        let (scope, _) = self.pending.swap_remove(position);
        self.active.push(scope);
        Ok(())
    }

    pub fn is_active(&self, scope: &GrantScope) -> bool {
        self.active.contains(scope)
    }

    pub fn revoke_path(&mut self, path_id: u64) {
        self.pending.retain(|(scope, _)| scope.path_id != path_id);
        self.active.retain(|scope| scope.path_id != path_id);
    }

    pub fn revoke_item(&mut self, direction: Direction, transfer_id: Uuid) {
        self.pending
            .retain(|(scope, _)| scope.direction != direction || scope.transfer_id != transfer_id);
        self.active
            .retain(|scope| scope.direction != direction || scope.transfer_id != transfer_id);
    }
}

fn same_token(left: &DataToken, right: &DataToken) -> bool {
    let difference = left
        .0
        .iter()
        .zip(right.0)
        .fold(0_u8, |different, (&a, b)| different | (a ^ b));
    difference == 0
}
