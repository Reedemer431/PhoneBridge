use std::sync::{Arc, mpsc};
use std::time::{Duration, Instant};

use phonebridge_core::host::{EventKind, HostEvent, Registry, Status};
use phonebridge_core::transfer::{
    BatchItem, Block, BluetoothBatch, DataPath, RFCOMM_PIPELINE, TransferError,
};
use phonebridge_core::{Error, Link, Role, Session, TransferEvent, TransferSupport};
use serde_json::{Value, json};

fn vectors() -> Value {
    serde_json::from_str(include_str!("../../../contracts/wire/v1/vectors.json")).unwrap()
}

fn packet(body: &Value) -> Vec<u8> {
    let text = serde_json::to_vec(body).unwrap();
    json_packet(&text)
}

fn json_packet(text: &[u8]) -> Vec<u8> {
    let mut frame = (text.len() as u32 + 1).to_be_bytes().to_vec();
    frame.push(1);
    frame.extend_from_slice(text);
    frame
}

fn payload(frame: &[u8]) -> Value {
    serde_json::from_slice(&frame[5..]).unwrap()
}

#[test]
fn lan_priority_requires_explicit_lan_transfer_echo_and_is_independent_of_pause() {
    let link = Link::Lan;
    let priority = json!("LAN_PRIORITY_V1");
    let batch = json!("LAN_BATCH_STREAM_V1");
    for stream in [false, true] {
        for (supports, pause) in [(false, false), (false, true), (true, false), (true, true)] {
            let mut phone = Session::with_direct_support(Role::Android, "pair".into()).unwrap();
            let mut pc = Session::with_direct_support(Role::Windows, "pair".into()).unwrap();
            let mut hello = payload(&phone.on_authenticated(link).unwrap().unwrap().bytes);
            let caps = hello["capabilities"].as_array_mut().unwrap();
            assert!(caps.contains(&priority) && caps.contains(&batch));
            caps.retain(|c| stream || c != &batch);
            caps.retain(|c| (supports || c != &priority) && (pause || c != "LAN_PAUSE_V1"));
            pc.on_authenticated(link).unwrap();
            let ack = pc
                .receive(link, &packet(&hello))
                .unwrap()
                .outgoing
                .unwrap()
                .bytes;
            let body = payload(&ack);
            let echoed = body["capabilities"].as_array().unwrap();
            assert_eq!(echoed.contains(&priority), supports);
            assert_eq!(echoed.contains(&batch), stream);
            assert_eq!(echoed.contains(&json!("LAN_PAUSE_V1")), pause);
            assert!(phone.receive(link, &ack).unwrap().close.is_none());
            assert!(phone.transfer_ready(link));
        }
    }
    for path in [Link::Lan, Link::Rfcomm] {
        let mut phone = Session::with_direct_support(Role::Android, "pair".into()).unwrap();
        let mut pc = Session::with_direct_support(Role::Windows, "pair".into()).unwrap();
        let hello = phone.on_authenticated(path).unwrap().unwrap().bytes;
        pc.on_authenticated(path).unwrap();
        let mut ack = payload(&pc.receive(path, &hello).unwrap().outgoing.unwrap().bytes);
        ack["capabilities"] = json!(["NOTIFICATION_ACK", priority]);
        assert_eq!(
            phone.receive(path, &packet(&ack)).unwrap().close,
            Some(Error::UnsupportedFeature)
        );
    }
}

#[test]
fn rfcomm_pipeline_requires_12_and_explicit_small_transfer_echo() {
    let link = Link::Rfcomm;
    let legacy = TransferSupport {
        lan: true,
        rfcomm: true,
    };
    for (phone_new, pc_new) in [(false, false), (true, false), (false, true), (true, true)] {
        let make = |role, new| {
            if new {
                Session::with_direct_support(role, "pair".into()).unwrap()
            } else {
                Session::with_transfer_support(role, "pair".into(), legacy).unwrap()
            }
        };
        let mut phone = make(Role::Android, phone_new);
        let mut pc = make(Role::Windows, pc_new);
        let hello = phone.on_authenticated(link).unwrap().unwrap().bytes;
        let offered = payload(&hello);
        if !phone_new {
            assert_eq!(offered["minor"], 1);
            assert_eq!(
                offered["capabilities"],
                vectors()["bluetoothHello"]["payload"]["capabilities"]
            );
        }
        pc.on_authenticated(link).unwrap();
        let ack = pc.receive(link, &hello).unwrap().outgoing.unwrap().bytes;
        let enabled = phone_new && pc_new;
        if !enabled {
            assert_eq!(
                payload(&ack)["capabilities"],
                vectors()["bluetoothHelloAck"]["payload"]["capabilities"]
            );
        }
        phone.receive(link, &ack).unwrap();
        for session in [&mut pc, &mut phone] {
            assert_eq!(session.rfcomm_pipeline(), enabled);
            assert_eq!(
                session.rfcomm_data_path().block_limit().unwrap(),
                if enabled { 16384 } else { 8192 }
            );
            session.disconnect(link);
            assert!(!session.rfcomm_pipeline());
            assert!(session.rfcomm_data_path().block_limit().is_err());
        }
        let lan = phone.on_authenticated(Link::Lan).unwrap().unwrap();
        assert!(
            !payload(&lan.bytes)["capabilities"]
                .as_array()
                .unwrap()
                .contains(&json!(RFCOMM_PIPELINE))
        );
    }
}

#[test]
fn rfcomm_pipeline_legacy_12_and_inconsistent_ack() {
    for caps in [
        json!([
            "NOTIFICATION_ACK",
            "RFCOMM_SMALL_TRANSFER",
            "WIFI_DIRECT_BOOTSTRAP"
        ]),
        json!(["NOTIFICATION_ACK", RFCOMM_PIPELINE]),
    ] {
        let link = Link::Rfcomm;
        let mut phone = Session::with_direct_support(Role::Android, "pair".into()).unwrap();
        let mut pc = Session::with_direct_support(Role::Windows, "pair".into()).unwrap();
        let mut hello = payload(&phone.on_authenticated(link).unwrap().unwrap().bytes);
        hello["capabilities"] = caps.clone();
        pc.on_authenticated(link).unwrap();
        let mut ack = payload(
            &pc.receive(link, &packet(&hello))
                .unwrap()
                .outgoing
                .unwrap()
                .bytes,
        );
        assert_eq!(ack["minor"], 2);
        assert!(!pc.rfcomm_pipeline());
        assert!(
            !ack["capabilities"]
                .as_array()
                .unwrap()
                .contains(&json!(RFCOMM_PIPELINE))
        );
        ack["capabilities"] = caps;
        let event = phone.receive(link, &packet(&ack)).unwrap();
        if pc.transfer_ready(link) {
            assert!(event.close.is_none());
            assert_eq!(phone.rfcomm_data_path().block_limit().unwrap(), 8192);
        } else {
            assert_eq!(event.close, Some(Error::UnsupportedFeature));
        }
        assert!(!phone.rfcomm_pipeline());
    }
}

#[test]
fn rfcomm_cannot_upgrade_a_live_path_by_repeating_the_handshake() {
    let link = Link::Rfcomm;
    let mut phone = Session::with_direct_support(Role::Android, "pair".into()).unwrap();
    let mut pc = Session::with_direct_support(Role::Windows, "pair".into()).unwrap();
    let proposal = phone.on_authenticated(link).unwrap().unwrap().bytes;
    let mut hello = payload(&proposal);
    hello["capabilities"] = json!(["NOTIFICATION_ACK", "RFCOMM_SMALL_TRANSFER"]);
    pc.on_authenticated(link).unwrap();
    let mut ack = payload(
        &pc.receive(link, &packet(&hello))
            .unwrap()
            .outgoing
            .unwrap()
            .bytes,
    );
    phone.receive(link, &packet(&ack)).unwrap();
    ack["capabilities"] = payload(&proposal)["capabilities"].clone();
    assert!(matches!(
        pc.receive(link, &proposal),
        Err(Error::SessionMismatch)
    ));
    assert!(matches!(
        phone.receive(link, &packet(&ack)),
        Err(Error::SessionMismatch)
    ));
    assert!(!phone.rfcomm_pipeline() && !pc.rfcomm_pipeline());
}

#[test]
fn rfcomm_pipeline_checks_header_frame_and_batch_before_write() {
    let link = Link::Rfcomm;
    for (pipeline, limit) in [(false, 8192usize), (true, 16384)] {
        for streamed in [false, true] {
            let mut phone = Session::with_direct_support(Role::Android, "pair".into()).unwrap();
            let mut pc = Session::with_direct_support(Role::Windows, "pair".into()).unwrap();
            let mut hello = payload(&phone.on_authenticated(link).unwrap().unwrap().bytes);
            if !pipeline {
                hello["capabilities"]
                    .as_array_mut()
                    .unwrap()
                    .retain(|cap| cap != RFCOMM_PIPELINE);
            }
            pc.on_authenticated(link).unwrap();
            let ack = pc.receive(link, &packet(&hello)).unwrap().outgoing.unwrap();
            phone.receive(link, &ack.bytes).unwrap();
            let item = BatchItem {
                batch_id: uuid::Uuid::new_v4(),
                transfer_id: uuid::Uuid::new_v4(),
                index: 0,
                count: 1,
                total_bytes: 65536,
                batch_total_bytes: 65536,
            };
            let mut batch = BluetoothBatch::admit_on(&[item], phone.rfcomm_data_path()).unwrap();
            for size in [limit, limit + 1] {
                let offset = if size == limit { 0 } else { limit as u64 };
                let mut frame = Vec::new();
                Block::write(
                    DataPath::LanData,
                    &mut frame,
                    item.transfer_id,
                    offset,
                    &vec![7; size],
                )
                .unwrap();
                let mut input = &frame[..];
                let event = if streamed {
                    phone.receive_next(link, &mut input).map(Option::unwrap)
                } else {
                    phone.receive(link, &frame)
                };
                if size == limit {
                    let Some(TransferEvent::Block(block)) = event.unwrap().transfer else {
                        panic!()
                    };
                    assert_eq!(batch.accept_block(&block, |_| Ok(())), Ok(limit as u64));
                } else {
                    assert!(matches!(event, Err(Error::InvalidFrame)));
                    assert!(!phone.transfer_ready(link) && !phone.rfcomm_pipeline());
                    if streamed {
                        assert_eq!(input.len(), frame.len() - 5);
                    }
                    let block = Block::read(DataPath::LanData, &mut &frame[..])
                        .unwrap()
                        .unwrap();
                    assert_eq!(
                        batch.accept_block(&block, |_| panic!()),
                        Err(TransferError::InvalidFrame)
                    );
                }
            }
        }
    }
}

#[test]
fn shared_wire_vectors_validate_both_roles_and_version_reply() {
    let data = vectors();
    for vector in data.as_object().unwrap().values() {
        let frame = packet(&vector["payload"]);
        let hex = frame[..5]
            .iter()
            .map(|byte| format!("{byte:02x}"))
            .collect::<String>();
        assert_eq!(vector["prefixAndKindHex"], hex);
    }

    let binding = data["hello"]["payload"]["bindingId"].as_str().unwrap();
    let mut receiver = Session::new(Role::Windows, binding.into()).unwrap();
    receiver.on_authenticated(Link::Rfcomm).unwrap();
    let hello_ack = receiver
        .receive(Link::Rfcomm, &packet(&data["bluetoothHello"]["payload"]))
        .unwrap()
        .outgoing
        .unwrap();
    let hello_ack = payload(&hello_ack.bytes);
    assert_eq!(
        hello_ack["capabilities"],
        data["helloAck"]["payload"]["capabilities"]
    );
    assert_eq!(hello_ack["minor"], 0);
    let mut message = data["notification"]["payload"].clone();
    message["receiverEpoch"] = hello_ack["receiverEpoch"].clone();
    message["body"]["suppressPopup"] = true.into();
    let first = receiver.receive(Link::Rfcomm, &packet(&message)).unwrap();
    let notification = first.first_notification.unwrap();
    assert!(notification.suppress_popup);
    assert_eq!(notification.otp.as_deref(), Some("002718"));
    let second = receiver.receive(Link::Rfcomm, &packet(&message)).unwrap();
    assert!(second.first_notification.is_none());
    let mut expected_ack = data["ack"]["payload"].clone();
    expected_ack["receiverEpoch"] = hello_ack["receiverEpoch"].clone();
    assert_eq!(payload(&second.outgoing.unwrap().bytes), expected_ack);

    receiver.on_authenticated(Link::Lan).unwrap();
    let wrong = receiver
        .receive(Link::Lan, &packet(&data["incompatibleHello"]["payload"]))
        .unwrap();
    assert_eq!(wrong.close, Some(Error::UnsupportedVersion));
    assert_eq!(
        payload(&wrong.outgoing.unwrap().bytes),
        data["versionError"]["payload"]
    );
    assert_eq!(receiver.route(), Some(Link::Rfcomm));

    let mut phone = Session::new(Role::Android, binding.into()).unwrap();
    let hello = phone.on_authenticated(Link::Lan).unwrap().unwrap();
    let mut reply = data["helloAck"]["payload"].clone();
    reply["senderEpoch"] = payload(&hello.bytes)["senderEpoch"].clone();
    phone.receive(Link::Lan, &packet(&reply)).unwrap();
    assert_eq!(phone.route(), Some(Link::Lan));
    let error = phone
        .receive(Link::Lan, &packet(&data["versionError"]["payload"]))
        .unwrap();
    assert_eq!(error.close, Some(Error::UnsupportedVersion));
    assert!(error.outgoing.is_none());
    assert!(phone.route().is_none());
}

#[test]
fn malformed_and_unsupported_inputs_close_their_own_path() {
    let data = vectors();
    let mut receiver = Session::new(Role::Windows, "b-47".into()).unwrap();
    receiver.on_authenticated(Link::Lan).unwrap();
    let mut hello = data["hello"]["payload"].clone();
    hello["capabilities"] = json!(["RFCOMM_SMALL_TRANSFER"]);
    let event = receiver.receive(Link::Lan, &packet(&hello)).unwrap();
    assert_eq!(event.close, Some(Error::UnsupportedFeature));
    assert_eq!(
        payload(&event.outgoing.unwrap().bytes)["body"]["code"],
        "UNSUPPORTED_FEATURE"
    );

    receiver.on_authenticated(Link::Lan).unwrap();
    let with_duplicate = br#"{"v":1,"type":"HELLO","unknown":{"id":1,"id":2}}"#;
    assert!(matches!(
        receiver.receive(Link::Lan, &json_packet(with_duplicate)),
        Err(Error::InvalidFrame)
    ));
    assert!(matches!(
        receiver.receive(Link::Lan, &packet(&data["hello"]["payload"])),
        Err(Error::Unauthenticated)
    ));

    receiver.on_authenticated(Link::Lan).unwrap();
    let hello_ack = receiver
        .receive(Link::Lan, &packet(&data["hello"]["payload"]))
        .unwrap()
        .outgoing
        .unwrap();
    let mut message = data["notification"]["payload"].clone();
    message["receiverEpoch"] = payload(&hello_ack.bytes)["receiverEpoch"].clone();
    message["seq"] = u64::MAX.into();
    let event = receiver.receive(Link::Lan, &packet(&message)).unwrap();
    assert_eq!(
        payload(&event.outgoing.unwrap().bytes)["seq"].as_u64(),
        Some(u64::MAX)
    );
}

fn next(queue: &mpsc::Receiver<HostEvent>) -> HostEvent {
    queue
        .recv_timeout(Duration::from_secs(3))
        .expect("native event")
}

#[test]
fn host_replays_acks_on_current_path_and_enforces_callback_shutdown() {
    let windows = Registry::new(Role::Windows);
    let android = Registry::new(Role::Android);
    let windows_handle = windows.create(b"b-47").unwrap();
    let android_handle = android.create(b"b-47").unwrap();
    let pc = windows.get(windows_handle).unwrap();
    let phone = android.get(android_handle).unwrap();
    let (pc_send, pc_events) = mpsc::channel();
    let (phone_send, phone_events) = mpsc::channel();
    let probe = Arc::downgrade(&pc);
    pc.register(move |event| {
        assert_eq!(
            probe.upgrade().unwrap().unregister(),
            Err(Status::InvalidArgument)
        );
        pc_send.send(event).map_err(|_| ())
    })
    .unwrap();
    phone
        .register(move |event| phone_send.send(event).map_err(|_| ()))
        .unwrap();
    pc.authenticated(Link::Lan, 1).unwrap();
    pc.authenticated(Link::Lan, 2).unwrap();
    assert_eq!(pc.disconnect(Link::Lan, 1), Err(Status::SessionMismatch));
    phone.authenticated(Link::Lan, 5).unwrap();
    let hello = next(&phone_events);
    assert_eq!(hello.path_id, 5);
    assert_eq!(
        pc.receive(Link::Lan, 1, &hello.bytes),
        Err(Status::SessionMismatch)
    );
    pc.receive(Link::Lan, 2, &hello.bytes).unwrap();
    let hello_ack = next(&pc_events);
    assert_eq!(hello_ack.path_id, 2);
    phone.receive(Link::Lan, 5, &hello_ack.bytes).unwrap();

    let mut body = vectors()["notification"]["payload"]["body"].clone();
    body["suppressPopup"] = true.into();
    phone
        .enqueue_notification(&serde_json::to_vec(&body).unwrap(), 0)
        .unwrap();
    phone.tick(0).unwrap();
    let first = next(&phone_events);
    pc.receive(Link::Lan, 2, &first.bytes).unwrap();
    let dropped_ack = next(&pc_events);
    assert!(matches!(dropped_ack.kind, EventKind::SendFrame));
    let summary = next(&pc_events);
    assert!(matches!(summary.kind, EventKind::FirstNotification));
    let summary: Value = serde_json::from_slice(&summary.bytes).unwrap();
    assert_eq!(summary["body"], body);
    phone.tick(1_000).unwrap();
    let second = next(&phone_events);
    assert_eq!(first.bytes, second.bytes);
    pc.receive(Link::Lan, 2, &second.bytes).unwrap();
    let second_ack = next(&pc_events);
    assert_eq!(second_ack.bytes, dropped_ack.bytes);
    phone.receive(Link::Lan, 5, &second_ack.bytes).unwrap();
    assert!(matches!(next(&phone_events).kind, EventKind::Acked));
    phone.tick(2_000).unwrap();
    assert!(phone_events.try_recv().is_err());
    assert!(pc_events.try_recv().is_err());

    pc.unregister().unwrap();
    pc.unregister().unwrap();
    assert_eq!(
        pc.receive(Link::Lan, 2, &second.bytes),
        Err(Status::Closing)
    );
    windows.destroy(windows_handle).unwrap();
    assert_eq!(windows.destroy(windows_handle), Err(Status::InvalidHandle));
    android.destroy(android_handle).unwrap();
}

#[test]
fn unregister_waits_for_the_running_callback_and_cancels_the_queue() {
    let registry = Registry::new(Role::Android);
    let handle = registry.create(b"b-47").unwrap();
    let session = registry.get(handle).unwrap();
    let (started, observed) = mpsc::channel();
    let (resume, paused) = mpsc::channel();
    session
        .register(move |event| {
            started.send(event.path_id).map_err(|_| ())?;
            if event.path_id == 1 {
                paused
                    .recv_timeout(Duration::from_secs(3))
                    .map_err(|_| ())?;
            }
            Ok(())
        })
        .unwrap();
    session.authenticated(Link::Lan, 1).unwrap();
    assert_eq!(observed.recv_timeout(Duration::from_secs(3)).unwrap(), 1);
    session.authenticated(Link::Rfcomm, 2).unwrap();

    let closer = session.clone();
    let (finished, returned) = mpsc::channel();
    let shutdown = std::thread::spawn(move || finished.send(closer.unregister()).unwrap());
    let deadline = Instant::now() + Duration::from_secs(2);
    while session.tick(0) != Err(Status::Closing) {
        assert!(
            Instant::now() < deadline,
            "unregister did not close work admission"
        );
        std::thread::yield_now();
    }
    assert!(matches!(
        returned.try_recv(),
        Err(mpsc::TryRecvError::Empty)
    ));
    resume.send(()).unwrap();
    assert_eq!(
        returned.recv_timeout(Duration::from_secs(3)).unwrap(),
        Ok(())
    );
    shutdown.join().unwrap();
    assert_eq!(observed.try_recv(), Err(mpsc::TryRecvError::Disconnected));
    registry.destroy(handle).unwrap();
}
