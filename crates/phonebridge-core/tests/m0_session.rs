use std::io::{self, Cursor, Read};

use phonebridge_core::{Error, Link, Notification, Role, Session, run_probe};

fn notification() -> Notification {
    Notification {
        app_id: String::from("example.messages"),
        app_name: String::from("Synthetic messages"),
        sender: None,
        preview: None,
        otp: Some(String::from("002718")),
        icon_ref: None,
        test_id: None,
        suppress_popup: false,
    }
}

fn peers() -> (Session, Session) {
    (
        Session::new(Role::Android, String::from("m0-test")).unwrap(),
        Session::new(Role::Windows, String::from("m0-test")).unwrap(),
    )
}

fn connect(phone: &mut Session, pc: &mut Session, link: Link) {
    pc.on_authenticated(link).unwrap();
    let hello = phone.on_authenticated(link).unwrap().unwrap();
    let reply = pc.receive(link, &hello.bytes).unwrap().outgoing.unwrap();
    phone.receive(link, &reply.bytes).unwrap();
}

#[test]
fn test_notification_keeps_its_id_and_accepts_a_followup_presentation_ack() {
    for link in [Link::Lan, Link::Rfcomm] {
        let (mut phone, mut pc) = peers();
        connect(&mut phone, &mut pc, link);
        let test_id = uuid::Uuid::new_v4();
        let mut body = notification();
        body.test_id = Some(test_id);
        phone.enqueue(body, 0).unwrap();
        let sent = phone.next_transmission(0).unwrap().unwrap();
        let event = pc.receive(link, &sent.bytes).unwrap();
        assert_eq!(event.first_notification.unwrap().test_id, Some(test_id));
        let ack = event.outgoing.unwrap().bytes;
        assert!(phone.receive(link, &ack).unwrap().acknowledged);
        let mut report: serde_json::Value = serde_json::from_slice(&ack[5..]).unwrap();
        report["testId"] = serde_json::json!(test_id);
        report["popupResult"] = serde_json::json!("DESKTOP_DND");
        let payload = serde_json::to_vec(&report).unwrap();
        let mut frame = ((payload.len() + 1) as u32).to_be_bytes().to_vec();
        frame.push(1);
        frame.extend(payload);
        assert!(!phone.receive(link, &frame).unwrap().acknowledged);
        assert_eq!(phone.pending_count(), 0);
    }
}

#[test]
fn native_probe_reports_replayed_notification_once() {
    let probe = run_probe().unwrap();
    assert_eq!(
        (
            probe.received,
            probe.displayed,
            probe.acknowledgments,
            probe.pending
        ),
        (2, 1, 2, 0)
    );
    assert!(probe.leading_zero_ok);
    assert!(probe.version_rejected);
}

#[test]
fn ack_loss_can_retry_over_lan_after_preferred_rfcomm_disconnects() {
    let (mut phone, mut pc) = peers();
    connect(&mut phone, &mut pc, Link::Rfcomm);
    connect(&mut phone, &mut pc, Link::Lan);
    phone.enqueue(notification(), 0).unwrap();
    let first = phone.next_transmission(0).unwrap().unwrap();
    assert_eq!(first.link, Link::Rfcomm);
    let first_event = pc.receive(first.link, &first.bytes).unwrap();
    assert!(first_event.first_notification.is_some());
    assert!(phone.next_transmission(1).unwrap().is_none());

    phone.disconnect(Link::Rfcomm);
    pc.disconnect(Link::Rfcomm);
    let second = phone.next_transmission(1).unwrap().unwrap();
    assert_eq!(second.link, Link::Lan);
    assert_eq!(first.bytes, second.bytes);
    let second_event = pc.receive(second.link, &second.bytes).unwrap();
    assert!(second_event.first_notification.is_none());
    let ack = second_event.outgoing.unwrap();
    assert_eq!(first_event.outgoing.unwrap().bytes, ack.bytes);
    assert!(phone.receive(ack.link, &ack.bytes).unwrap().acknowledged);
    assert_eq!(phone.pending_count(), 0);
}

#[test]
fn retired_sender_epoch_and_unready_paths_cannot_deliver() {
    let (mut phone, mut pc) = peers();
    connect(&mut phone, &mut pc, Link::Lan);
    phone.enqueue(notification(), 0).unwrap();
    let old = phone.next_transmission(0).unwrap().unwrap();
    assert!(matches!(
        pc.receive(Link::Rfcomm, &old.bytes),
        Err(Error::Unauthenticated)
    ));
    pc.on_authenticated(Link::Rfcomm).unwrap();
    assert!(matches!(
        pc.receive(Link::Rfcomm, &old.bytes),
        Err(Error::SessionMismatch)
    ));

    let (mut replacement, _) = peers();
    connect(&mut replacement, &mut pc, Link::Rfcomm);
    assert!(matches!(
        pc.receive(Link::Rfcomm, &old.bytes),
        Err(Error::SessionMismatch)
    ));
    let stale_hello = phone.on_authenticated(Link::Rfcomm).unwrap().unwrap();
    assert!(matches!(
        pc.receive(Link::Rfcomm, &stale_hello.bytes),
        Err(Error::SessionMismatch)
    ));
}

#[test]
fn new_receiver_epoch_drops_previous_pending_messages() {
    let (mut phone, mut pc) = peers();
    connect(&mut phone, &mut pc, Link::Lan);
    phone.enqueue(notification(), 0).unwrap();
    assert!(phone.next_transmission(0).unwrap().is_some());
    let (_, mut replacement) = peers();
    connect(&mut phone, &mut replacement, Link::Lan);
    assert_eq!(phone.pending_count(), 0);
    assert!(phone.next_transmission(1_000).unwrap().is_none());
}

#[test]
fn decoder_reads_fragmented_frames_and_rejects_oversize_prefix() {
    struct OneByte<R>(R);

    impl<R: Read> Read for OneByte<R> {
        fn read(&mut self, out: &mut [u8]) -> io::Result<usize> {
            let bound = out.len().min(1);
            self.0.read(&mut out[..bound])
        }
    }

    let (mut phone, mut pc) = peers();
    connect(&mut phone, &mut pc, Link::Rfcomm);
    phone.enqueue(notification(), 0).unwrap();
    let first = phone.next_transmission(0).unwrap().unwrap().bytes;
    let mut stream = OneByte(Cursor::new([first.clone(), first].concat()));
    assert!(
        pc.receive_next(Link::Rfcomm, &mut stream)
            .unwrap()
            .unwrap()
            .first_notification
            .is_some()
    );
    assert!(
        pc.receive_next(Link::Rfcomm, &mut stream)
            .unwrap()
            .unwrap()
            .first_notification
            .is_none()
    );
    assert!(
        pc.receive_next(Link::Rfcomm, &mut stream)
            .unwrap()
            .is_none()
    );

    let mut oversize = Cursor::new(u32::MAX.to_be_bytes());
    assert!(matches!(
        pc.receive_next(Link::Rfcomm, &mut oversize),
        Err(Error::InvalidFrame)
    ));
    assert_eq!(oversize.position(), 4);
}

#[test]
fn rfcomm_truncates_utf8_preview_and_keeps_otp() {
    let (mut phone, mut pc) = peers();
    connect(&mut phone, &mut pc, Link::Rfcomm);
    let mut body = notification();
    let preview = "提示🙂\u{001c}".repeat(1_000);
    body.preview = Some(preview.clone());
    phone.enqueue(body, 0).unwrap();
    let send = phone.next_transmission(0).unwrap().unwrap();
    assert!(send.bytes.len() <= 8 * 1024 + 5);
    let displayed = pc
        .receive(send.link, &send.bytes)
        .unwrap()
        .first_notification
        .unwrap();
    assert_eq!(displayed.otp.as_deref(), Some("002718"));
    let actual = displayed.preview.unwrap();
    assert!(!actual.is_empty() && actual.len() < preview.len() && preview.starts_with(&actual));
}
