use crate::wire::{Incoming, Message, decode};
use crate::{Error, Link, Notification, Role, Session};

pub struct Probe {
    pub received: u8,
    pub displayed: u8,
    pub acknowledgments: u8,
    pub pending: u8,
    pub leading_zero_ok: bool,
    pub version_rejected: bool,
}

impl Probe {
    pub fn packed(&self) -> u64 {
        let flags = u8::from(self.leading_zero_ok) | (u8::from(self.version_rejected) << 1);
        u64::from_le_bytes([
            self.received,
            self.displayed,
            self.acknowledgments,
            self.pending,
            flags,
            0,
            0,
            0,
        ])
    }
}

/// An in-process smoke probe shared by both native libraries.
pub fn run_probe() -> Result<Probe, Error> {
    let binding_id = String::from("m0-local-synthetic");
    let mut phone = Session::new(Role::Android, binding_id.clone())?;
    let mut pc = Session::new(Role::Windows, binding_id)?;
    let link = Link::Lan;
    pc.on_authenticated(link)?;
    let hello = phone
        .on_authenticated(link)?
        .ok_or(Error::SessionMismatch)?;
    let hello_ack = pc
        .receive(link, &hello.bytes)?
        .outgoing
        .ok_or(Error::SessionMismatch)?;
    phone.receive(link, &hello_ack.bytes)?;

    let synthetic_otp = "002718";
    phone.enqueue(
        Notification {
            app_id: String::from("example.messages"),
            app_name: String::from("Synthetic messages"),
            sender: None,
            preview: None,
            otp: Some(String::from(synthetic_otp)),
            icon_ref: None,
            test_id: None,
            suppress_popup: false,
        },
        0,
    )?;
    let first = phone.next_transmission(0)?.ok_or(Error::Offline)?;
    let received = pc.receive(link, &first.bytes)?;
    let leading_zero_ok = received
        .first_notification
        .as_ref()
        .and_then(|body| body.otp.as_deref())
        == Some(synthetic_otp);
    let dropped = received.outgoing.ok_or(Error::SessionMismatch)?;
    let resend = phone.next_transmission(1_000)?.ok_or(Error::Offline)?;
    if first.bytes != resend.bytes {
        return Err(Error::SequenceConflict);
    }
    let duplicate = pc.receive(link, &resend.bytes)?;
    let ack = duplicate.outgoing.ok_or(Error::SessionMismatch)?;
    if ack.bytes != dropped.bytes || !phone.receive(link, &ack.bytes)?.acknowledged {
        return Err(Error::SequenceConflict);
    }

    let payload = br#"{"v":2,"type":"HELLO"}"#;
    let mut future_frame = ((payload.len() as u32) + 1).to_be_bytes().to_vec();
    future_frame.push(1);
    future_frame.extend_from_slice(payload);
    pc.on_authenticated(link)?;
    let error = pc.receive(link, &future_frame)?;
    let reply = error.outgoing.ok_or(Error::SessionMismatch)?;
    let version_rejected = error.close == Some(Error::UnsupportedVersion)
        && matches!(decode(link, &reply.bytes)?, Incoming::Known(Message::Error { body })
            if body.supported_major == Some(1) && body.received_major == Some(2));
    if !matches!(
        decode(link, &first.bytes)?,
        Incoming::Known(Message::Notification { seq: 1, .. })
    ) {
        return Err(Error::SequenceConflict);
    }

    Ok(Probe {
        received: 2,
        displayed: u8::from(
            received
                .first_notification
                .is_some_and(|body| !body.suppress_popup),
        ) + u8::from(
            duplicate
                .first_notification
                .is_some_and(|body| !body.suppress_popup),
        ),
        acknowledgments: 2,
        pending: phone.pending_count() as u8,
        leading_zero_ok,
        version_rejected,
    })
}
