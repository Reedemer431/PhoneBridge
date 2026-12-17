use phonebridge_core::direct::DirectFrame;
use phonebridge_core::{Error, Link, Role, Session, TransferSupport};
use serde_json::{Value, json};

fn packet(value: &Value) -> Vec<u8> {
    let body = value.to_string();
    let mut frame = ((body.len() + 1) as u32).to_be_bytes().to_vec();
    frame.push(1);
    frame.extend(body.as_bytes());
    frame
}

fn payload(frame: &[u8]) -> Value {
    serde_json::from_slice(&frame[5..]).unwrap()
}

fn direct(role: Role) -> Session {
    Session::with_direct_support(role, "bound".into()).unwrap()
}

fn legacy(role: Role) -> Session {
    Session::with_transfer_support(
        role,
        "bound".into(),
        TransferSupport {
            lan: true,
            rfcomm: true,
        },
    )
    .unwrap()
}

fn handshake(phone: &mut Session, pc: &mut Session, link: Link) -> (Value, Value) {
    let hello = phone.on_authenticated(link).unwrap().unwrap();
    assert!(pc.on_authenticated(link).unwrap().is_none());
    let ack = pc.receive(link, &hello.bytes).unwrap().outgoing.unwrap();
    phone.receive(link, &ack.bytes).unwrap();
    (payload(&hello.bytes), payload(&ack.bytes))
}

#[test]
fn capability_is_scoped_to_opted_in_rfcomm_and_intersects_with_legacy() {
    for (link, pc_direct, minor, supported) in [
        (Link::Lan, true, 1, false),
        (Link::Rfcomm, false, 1, false),
        (Link::Rfcomm, true, 2, true),
    ] {
        let mut phone = direct(Role::Android);
        let mut pc = if pc_direct {
            direct(Role::Windows)
        } else {
            legacy(Role::Windows)
        };
        let (hello, ack) = handshake(&mut phone, &mut pc, link);
        assert_eq!(hello["minor"], if link == Link::Lan { 1 } else { 2 });
        assert_eq!(ack["minor"], minor);
        assert_eq!(phone.direct_ready(), supported);
        assert_eq!(pc.direct_ready(), supported);
        assert!(phone.transfer_ready(link));
    }
    let mut old = legacy(Role::Android);
    let mut pc = direct(Role::Windows);
    let (_, ack) = handshake(&mut old, &mut pc, Link::Rfcomm);
    assert_eq!(ack["minor"], 1);
    assert!(!pc.direct_ready());
}

const FIRST: &str = "ffc2222d-35e5-4d8b-9d84-de8cb0d62890";
const SECOND: &str = "fac1fc67-3533-4e8c-9fc8-6782c460106c";
const THIRD: &str = "8d69d03d-ffa3-42a4-b1d9-bbbea818296e";

fn message(kind: &str, id: &str, sender: &Value, receiver: &Value) -> Value {
    let mut message = json!({ "v": 1, "type": kind, "bindingId": "bound", "requestId": id,
        "senderEpoch": sender, "receiverEpoch": receiver });
    match kind {
        "DIRECT_REQUEST" => message["reason"] = json!("USER"),
        "DIRECT_END" => message["code"] = json!("CLOSED"),
        "DIRECT_OFFER" => {
            message["ssid"] = json!("DIRECT-PB-0123456789ab");
            message["passphrase"] = json!("abcdefghijklmnopqrstuvwxyz0123_-");
            message["candidates"] = json!([{"ip":"192.168.49.1","port":42735}]);
            message["ttlSeconds"] = json!(120);
        }
        _ => unreachable!(),
    }
    message
}

#[test]
fn picker_leases_do_not_consume_the_invitation_slot() {
    let link = Link::Rfcomm;
    let mut phone = direct(Role::Android);
    let mut pc = direct(Role::Windows);
    let (_, ack) = handshake(&mut phone, &mut pc, link);
    for (id, reason) in [
        (FIRST, "PREPARE"),
        (SECOND, "WARM_BATCH"),
        (FIRST, "RELEASE"),
        (SECOND, "KEEP"),
    ] {
        let mut frame = message(
            "DIRECT_REQUEST",
            id,
            &ack["senderEpoch"],
            &ack["receiverEpoch"],
        );
        frame["reason"] = json!(reason);
        let sent = phone.queue_direct_frame(&packet(&frame)).unwrap().unwrap();
        assert!(pc.receive(link, &sent.bytes).unwrap().direct);
    }
    let offer = message(
        "DIRECT_OFFER",
        SECOND,
        &ack["receiverEpoch"],
        &ack["senderEpoch"],
    );
    assert!(pc.queue_direct_frame(&packet(&offer)).unwrap().is_some());
}

#[test]
fn control_applies_direction_binding_and_path_scoped_arbitration() {
    let link = Link::Rfcomm;
    let mut phone = direct(Role::Android);
    let mut pc = direct(Role::Windows);
    let (_, ack) = handshake(&mut phone, &mut pc, link);
    let (android, windows) = (&ack["senderEpoch"], &ack["receiverEpoch"]);
    let request = packet(&message("DIRECT_REQUEST", FIRST, android, windows));
    let offer = packet(&message("DIRECT_OFFER", FIRST, windows, android));
    assert_eq!(
        pc.queue_direct_frame(&request).err(),
        Some(Error::SessionMismatch)
    );
    assert_eq!(
        phone.queue_direct_frame(&offer).err(),
        Some(Error::SessionMismatch)
    );
    let wrong_direction = packet(&message("DIRECT_REQUEST", FIRST, windows, android));
    assert_eq!(
        pc.queue_direct_frame(&wrong_direction).err(),
        Some(Error::Direction)
    );

    assert_eq!(
        phone.queue_direct_frame(&request).unwrap().unwrap().bytes,
        request
    );
    assert!(phone.queue_direct_frame(&request).unwrap().is_none());
    assert!(pc.receive(link, &request).unwrap().direct);
    assert!(!pc.receive(link, &request).unwrap().direct);
    let concurrent = packet(&message("DIRECT_REQUEST", SECOND, android, windows));
    let busy = pc.receive(link, &concurrent).unwrap();
    assert!(!busy.direct);
    let busy = payload(&busy.outgoing.unwrap().bytes);
    assert_eq!(busy["code"], "BUSY");
    assert_eq!(busy["requestId"], SECOND);
    assert_eq!(&busy["senderEpoch"], windows);

    assert!(pc.queue_direct_frame(&offer).unwrap().is_some());
    assert!(phone.receive(link, &offer).unwrap().direct);
    assert!(pc.queue_direct_frame(&offer).unwrap().is_none());
    assert!(!phone.receive(link, &offer).unwrap().direct);
    let late = packet(&message("DIRECT_END", THIRD, windows, android));
    assert!(!phone.receive(link, &late).unwrap().direct);
    let close = packet(&message("DIRECT_END", FIRST, windows, android));
    assert!(pc.queue_direct_frame(&close).unwrap().is_some());
    assert!(phone.receive(link, &close).unwrap().direct);
    assert_eq!(
        pc.queue_direct_frame(&offer).err(),
        Some(Error::SessionMismatch)
    );
    assert_eq!(
        phone.queue_direct_frame(&request).err(),
        Some(Error::SessionMismatch)
    );
    assert!(!pc.receive(link, &concurrent).unwrap().direct);

    pc.disconnect(link);
    assert_eq!(
        pc.queue_direct_frame(&offer).err(),
        Some(Error::Unauthenticated)
    );
    handshake(&mut phone, &mut pc, link);
    assert!(phone.queue_direct_frame(&request).unwrap().is_some());
}

#[test]
fn decoder_rejects_wrong_shape_invalid_candidates_duplicates_and_size() {
    let offer = message("DIRECT_OFFER", FIRST, &json!(SECOND), &json!(THIRD));
    let frame = packet(&offer);
    assert_eq!(
        payload(&DirectFrame::decode(&frame).unwrap().encode().unwrap()),
        offer
    );
    for (field, value) in [
        ("extra", Value::Null),
        ("ttlSeconds", json!(119)),
        ("reason", Value::Null),
        ("ssid", json!("DIRECT-PB-0123456789aB")),
        ("passphrase", json!("too-short")),
        ("requestId", json!("00000000-0000-0000-0000-000000000000")),
        ("candidates", json!([{"ip":"127.0.0.1", "port":1}])),
        ("candidates", json!([{"ip":"224.0.0.1", "port":1}])),
        ("candidates", json!([{"ip":"192.168.49.1", "port":0}])),
        (
            "candidates",
            json!([{"ip":"192.168.49.1", "port":1}, {"ip":"192.168.49.1", "port":1}]),
        ),
    ] {
        let mut invalid = offer.clone();
        invalid[field] = value;
        assert!(
            matches!(
                DirectFrame::decode(&packet(&invalid)),
                Err(Error::InvalidFrame)
            ),
            "{field}"
        );
    }
    let mut duplicate = frame.clone();
    duplicate.pop();
    duplicate.extend(b",\"ttlSeconds\":120}");
    let length = duplicate.len() as u32 - 4;
    duplicate[..4].copy_from_slice(&length.to_be_bytes());
    assert!(DirectFrame::decode(&duplicate).is_err());
    let mut oversized = frame;
    oversized.resize(8198, b' ');
    oversized[..4].copy_from_slice(&8194u32.to_be_bytes());
    assert!(DirectFrame::decode(&oversized).is_err());
}

#[test]
fn rfcomm_heartbeat_stays_on_its_active_schedule_with_lan_ready() {
    let mut phone = direct(Role::Android);
    let mut pc = direct(Role::Windows);
    handshake(&mut phone, &mut pc, Link::Rfcomm);
    handshake(&mut phone, &mut pc, Link::Lan);
    assert_eq!(phone.route(), Some(Link::Lan));
    assert!(phone.heartbeat(0).unwrap().is_none());
    assert!(phone.heartbeat(14_999).unwrap().is_none());
    let ping = phone.heartbeat(15_000).unwrap().unwrap();
    assert_eq!(ping.link, Link::Rfcomm);
    assert_eq!(payload(&ping.bytes)["type"], "PING");
    let pong = pc
        .receive(Link::Rfcomm, &ping.bytes)
        .unwrap()
        .outgoing
        .unwrap();
    assert_eq!(payload(&pong.bytes)["type"], "PONG");
    phone.receive(Link::Rfcomm, &pong.bytes).unwrap();
    for time in [30_000, 45_000, 60_000] {
        assert!(phone.heartbeat(time).unwrap().is_some());
    }
    assert_eq!(phone.heartbeat(75_000).err(), Some(Error::Offline));
    assert_eq!(phone.route(), Some(Link::Lan));
}

#[test]
fn android_go_requires_intersection_and_a_matching_ready_before_handoff() {
    let link = Link::Rfcomm;
    for enabled in [false, true] {
        let mut phone = direct(Role::Android);
        let mut pc = direct(Role::Windows);
        let mut hello = payload(&phone.on_authenticated(link).unwrap().unwrap().bytes);
        pc.on_authenticated(link).unwrap();
        let cap = json!("DIRECT_ANDROID_GO_5G_V1");
        if !enabled {
            hello["capabilities"]
                .as_array_mut()
                .unwrap()
                .retain(|c| c != &cap);
        }
        let ack = pc.receive(link, &packet(&hello)).unwrap().outgoing.unwrap();
        phone.receive(link, &ack.bytes).unwrap();
        let ack = payload(&ack.bytes);
        assert_eq!(
            ack["capabilities"].as_array().unwrap().contains(&cap),
            enabled
        );
        let (android, windows) = (&ack["senderEpoch"], &ack["receiverEpoch"]);
        let offer = message("DIRECT_OFFER", FIRST, windows, android);
        let mut go = offer.clone();
        go["type"] = json!("DIRECT_GO");
        assert!(DirectFrame::decode(&packet(&go)).is_err());
        go.as_object_mut().unwrap().remove("candidates");
        let mut response = message("DIRECT_REQUEST", FIRST, android, windows);
        response["reason"] = json!("GO_READY");
        assert!(phone.queue_direct_frame(&packet(&response)).is_err());
        if !enabled {
            assert_eq!(
                pc.queue_direct_frame(&packet(&go)).err(),
                Some(Error::UnsupportedFeature)
            );
            continue;
        }
        go["turbo"] = json!(false);
        assert!(DirectFrame::decode(&packet(&go)).is_err());
        go["turbo"] = json!(true);
        let sent = pc.queue_direct_frame(&packet(&go)).unwrap().unwrap();
        assert!(phone.receive(link, &sent.bytes).unwrap().direct);
        assert!(!phone.receive(link, &sent.bytes).unwrap().direct);
        let reply = phone
            .queue_direct_frame(&packet(&response))
            .unwrap()
            .unwrap();
        assert!(pc.receive(link, &reply.bytes).unwrap().direct);
        let sent = pc.queue_direct_frame(&packet(&offer)).unwrap().unwrap();
        assert!(phone.receive(link, &sent.bytes).unwrap().direct);
        assert!(!pc.receive(link, &reply.bytes).unwrap().direct);
        response["reason"] = json!("GO_SKIP");
        assert!(phone.queue_direct_frame(&packet(&response)).is_err());
    }
}
