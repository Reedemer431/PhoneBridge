use std::cell::Cell;
use std::io::{self, Cursor, Read};
use std::time::{Duration, Instant};

use phonebridge_core::transfer::{
    BLUETOOTH_BATCH_LIMIT as LIMIT, BatchItem, Block, BluetoothBatch, BluetoothSource, Checkpoint,
    CommitReceipt, Control, ControlFrame, ControlPath, DataGrants, DataLane, DataPath, Direction,
    GrantScope, ItemKind, Receive, ReceiveState, Send, SendState, Sha256, TransferError,
    TransferSink, can_fall_back_to_bluetooth, prepare_bluetooth_batch, safe_display_name,
};
use serde::Deserialize;
use uuid::Uuid;

use phonebridge_core::{Error, Link, Role, Session, TransferEvent, TransferSupport};

fn id(number: u128) -> Uuid {
    Uuid::from_u128(number)
}

struct Input<'a> {
    remaining: u64,
    bytes_read: &'a Cell<u64>,
}

impl Read for Input<'_> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        let count = self.remaining.min(buffer.len() as u64) as usize;
        buffer[..count].fill(0x78);
        self.remaining -= count as u64;
        self.bytes_read.set(self.bytes_read.get() + count as u64);
        Ok(count)
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Boundaries {
    data_frames: Vec<DataVector>,
    operations: Vec<OperationVector>,
    fallback: Vec<FallbackVector>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FallbackVector {
    original_bytes: Option<u64>,
    acknowledged_bytes: u64,
    negotiated: bool,
    allow_bluetooth: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DataVector {
    path: String,
    raw_bytes: usize,
    prefix_and_kind_hex: String,
    allowed: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OperationVector {
    name: String,
    source_lengths: Vec<Option<u64>>,
    observed_lengths: Option<Vec<u64>>,
    expected: String,
    expected_offers: usize,
}

fn boundaries() -> Boundaries {
    serde_json::from_str(include_str!(
        "../../../contracts/wire/v1/transfer-boundaries.json"
    ))
    .unwrap()
}

#[test]
fn frozen_transfer_frames_dispatch_to_the_correct_codec() {
    let vectors: serde_json::Value = serde_json::from_str(include_str!(
        "../../../contracts/wire/v1/transfer-vectors.json"
    ))
    .unwrap();
    for (name, vector) in vectors.as_object().unwrap() {
        let payload = serde_json::to_vec(&vector["payload"]).unwrap();
        let mut frame = ((payload.len() + 1) as u32).to_be_bytes().to_vec();
        frame.push(1);
        frame.extend_from_slice(&payload);
        let expected = vector["prefixAndKindHex"].as_str().unwrap();
        assert_eq!(
            frame[..5]
                .iter()
                .map(|b| format!("{b:02x}"))
                .collect::<String>(),
            expected
        );
        let data_auth = matches!(name.as_str(), "open" | "ok");
        let path = if data_auth {
            ControlPath::LanData
        } else {
            ControlPath::Lan
        };
        let other = if data_auth {
            ControlPath::Lan
        } else {
            ControlPath::LanData
        };
        assert!(ControlFrame::decode(path, &frame).is_ok(), "{name}");
        assert!(ControlFrame::decode(other, &frame).is_err(), "{name}");
    }
}

#[test]
fn controlled_rfcomm_transfers_both_directions_and_checks_all_boundary_vectors() {
    let support = TransferSupport {
        lan: true,
        rfcomm: true,
    };
    for direction in [Role::Windows, Role::Android] {
        let mut phone =
            Session::with_transfer_support(Role::Android, "rfcomm-controlled".into(), support)
                .unwrap();
        let mut pc =
            Session::with_transfer_support(Role::Windows, "rfcomm-controlled".into(), support)
                .unwrap();
        handshake(&mut phone, &mut pc, Link::Rfcomm);
        let (sender, receiver) = if direction == Role::Android {
            (&mut phone, &mut pc)
        } else {
            (&mut pc, &mut phone)
        };
        let data_path = DataPath::Rfcomm {
            small_transfer: true,
        };
        for (batch, vector) in boundaries().operations.into_iter().enumerate() {
            let batch_id = id(batch as u128 + 100);
            let mut inputs = Vec::new();
            let mime = if vector.name.starts_with("utf8") {
                Some("text/plain;charset=utf-8")
            } else if vector.name.starts_with("png") {
                Some("image/png")
            } else {
                None
            };
            for (index, expected) in vector.source_lengths.iter().enumerate() {
                let length = vector
                    .observed_lengths
                    .as_ref()
                    .map_or_else(|| expected.unwrap(), |actual| actual[index])
                    as usize;
                let bytes = match mime {
                    Some("image/png") => sized_png(length),
                    Some(_) => {
                        let mut data = "剪".repeat(length / 3).into_bytes();
                        data.resize(length, b' ');
                        assert!(std::str::from_utf8(&data).is_ok());
                        data
                    }
                    None => vec![index as u8; length],
                };
                inputs.push(BluetoothSource {
                    expected_length: *expected,
                    reader: Cursor::new(bytes),
                });
            }
            let mut sent_offers = Vec::new();
            let mut received_bytes = 0_u64;
            match prepare_bluetooth_batch(inputs) {
                Err(error) => assert_eq!(error.code(), vector.expected, "{}", vector.name),
                Ok(items) => {
                    let total = items.iter().map(|bytes| bytes.len() as u64).sum();
                    let mut declarations = Vec::new();
                    for (index, bytes) in items.iter().enumerate() {
                        let transfer_id = id((batch as u128 + 1) * 1000 + index as u128);
                        let count = items.len() as u32;
                        let offer = Control::Offer {
                            item_index: index as u32,
                            item_count: count,
                            kind: if mime.is_some() {
                                ItemKind::Clipboard
                            } else {
                                ItemKind::File
                            },
                            display_name: mime.is_none().then(|| "sample.bin".into()),
                            mime_type: mime.unwrap_or("application/octet-stream").into(),
                            total_bytes: Some(bytes.len() as u64),
                            batch_total_bytes: Some(total),
                            seekable: mime.is_none(),
                            restart: false,
                        };
                        let outgoing = sender
                            .send_transfer(Link::Rfcomm, batch_id, Some(transfer_id), offer)
                            .unwrap();
                        let inbound = receiver
                            .receive(Link::Rfcomm, &outgoing.bytes)
                            .unwrap()
                            .transfer
                            .unwrap();
                        assert!(matches!(inbound, TransferEvent::Control(_)));
                        sent_offers.push(transfer_id);
                        declarations.push(BatchItem {
                            batch_id,
                            transfer_id,
                            index: index as u32,
                            count,
                            total_bytes: bytes.len() as u64,
                            batch_total_bytes: total,
                        });
                    }
                    let mut ledger =
                        BluetoothBatch::admit(&declarations, receiver.transfer_ready(Link::Rfcomm))
                            .unwrap();
                    for (transfer_id, bytes) in sent_offers.iter().zip(items) {
                        let accepted = receiver
                            .send_transfer(
                                Link::Rfcomm,
                                batch_id,
                                Some(*transfer_id),
                                Control::Accept {
                                    offset: 0,
                                    prefix_sha256: None,
                                },
                            )
                            .unwrap();
                        assert!(
                            sender
                                .receive(Link::Rfcomm, &accepted.bytes)
                                .unwrap()
                                .transfer
                                .is_some()
                        );
                        let mut offset = 0;
                        let mut frame = Vec::new();
                        let mut sink = Vec::with_capacity(bytes.len());
                        for part in bytes.chunks(8192) {
                            frame.clear();
                            Block::write(data_path, &mut frame, *transfer_id, offset, part)
                                .unwrap();
                            let event = receiver
                                .receive_next(Link::Rfcomm, &mut frame.as_slice())
                                .unwrap()
                                .unwrap();
                            let Some(TransferEvent::Block(block)) = event.transfer else {
                                panic!("missing data frame")
                            };
                            offset = ledger
                                .accept_block(&block, |actual| {
                                    assert_eq!(actual, part);
                                    sink.extend_from_slice(actual);
                                    received_bytes += actual.len() as u64;
                                    Ok(())
                                })
                                .unwrap();
                            let progress = receiver
                                .send_transfer(
                                    Link::Rfcomm,
                                    batch_id,
                                    Some(*transfer_id),
                                    Control::Progress { offset },
                                )
                                .unwrap();
                            assert!(
                                ControlFrame::decode(ControlPath::Rfcomm, &progress.bytes).is_ok()
                            );
                            assert!(
                                sender
                                    .receive(Link::Rfcomm, &progress.bytes)
                                    .unwrap()
                                    .transfer
                                    .is_some()
                            );
                        }
                        assert_eq!(sink, bytes);
                        #[cfg(windows)]
                        {
                            let sha256 = windows_sha256(&bytes);
                            assert_eq!(windows_sha256(&sink), sha256);
                            let length = bytes.len() as u64;
                            let finish = sender
                                .send_transfer(
                                    Link::Rfcomm,
                                    batch_id,
                                    Some(*transfer_id),
                                    Control::Finish {
                                        size_bytes: length,
                                        sha256: sha256.clone(),
                                    },
                                )
                                .unwrap();
                            assert!(
                                receiver
                                    .receive(Link::Rfcomm, &finish.bytes)
                                    .unwrap()
                                    .transfer
                                    .is_some()
                            );
                            let committed = receiver
                                .send_transfer(
                                    Link::Rfcomm,
                                    batch_id,
                                    Some(*transfer_id),
                                    Control::Committed {
                                        size_bytes: length,
                                        sha256: sha256.clone(),
                                    },
                                )
                                .unwrap();
                            let event = sender.receive(Link::Rfcomm, &committed.bytes).unwrap();
                            assert!(matches!(event.transfer, Some(TransferEvent::Control(frame))
                                if matches!(frame.control, Control::Committed { size_bytes, sha256: ref remote }
                                    if size_bytes == length && *remote == sha256)));
                        }
                    }
                    assert_eq!(received_bytes, total);
                }
            }
            assert_eq!(sent_offers.len(), vector.expected_offers, "{}", vector.name);
            if sent_offers.is_empty() {
                assert_eq!(received_bytes, 0, "{}", vector.name);
            }
        }
    }
}

#[cfg(windows)]
fn windows_sha256(bytes: &[u8]) -> String {
    use std::ffi::c_void;
    use std::ptr;

    #[link(name = "bcrypt")]
    unsafe extern "system" {
        fn BCryptOpenAlgorithmProvider(
            handle: *mut *mut c_void,
            name: *const u16,
            implementation: *const u16,
            flags: u32,
        ) -> i32;
        fn BCryptHash(
            handle: *mut c_void,
            secret: *const u8,
            secret_length: u32,
            input: *const u8,
            input_length: u32,
            output: *mut u8,
            output_length: u32,
        ) -> i32;
        fn BCryptCloseAlgorithmProvider(handle: *mut c_void, flags: u32) -> i32;
    }
    let name = "SHA256\0".encode_utf16().collect::<Vec<_>>();
    let mut handle = ptr::null_mut();
    let mut digest = [0_u8; 32];
    unsafe {
        assert_eq!(
            BCryptOpenAlgorithmProvider(&mut handle, name.as_ptr(), ptr::null(), 0),
            0
        );
        let status = BCryptHash(
            handle,
            ptr::null(),
            0,
            bytes.as_ptr(),
            bytes.len() as u32,
            digest.as_mut_ptr(),
            digest.len() as u32,
        );
        assert_eq!(BCryptCloseAlgorithmProvider(handle, 0), 0);
        assert_eq!(status, 0);
    }
    digest.iter().map(|byte| format!("{byte:02x}")).collect()
}

#[test]
fn denied_original_batch_keeps_zero_bluetooth_bytes_and_resumes_with_same_identity() {
    for vector in boundaries().fallback {
        assert_eq!(
            can_fall_back_to_bluetooth(vector.original_bytes, vector.negotiated),
            vector.allow_bluetooth
        );
        if vector.allow_bluetooth || !vector.negotiated {
            continue;
        }
        let mut large = Send::new(id(555), vector.original_bytes, DataPath::LanData).unwrap();
        let prefix = Checkpoint {
            offset: vector.acknowledged_bytes,
            prefix: [7; 32],
        };
        large
            .accept(prefix.offset, Some((prefix, [7; 32])))
            .unwrap();
        large.pause();
        assert_eq!(large.state(), SendState::Paused);
        let mut bluetooth = Vec::new();
        assert!(large.write_next(&mut &b"x"[..], &mut bluetooth).is_err());
        assert!(bluetooth.is_empty());

        let small_id = id(556);
        let mut small = Send::new(
            small_id,
            Some(1),
            DataPath::Rfcomm {
                small_transfer: true,
            },
        )
        .unwrap();
        small.accept(0, None).unwrap();
        let mut input = &b"a"[..];
        assert!(small.write_next(&mut input, &mut bluetooth).unwrap());
        let decoded = Block::read(
            DataPath::Rfcomm {
                small_transfer: true,
            },
            &mut bluetooth.as_slice(),
        )
        .unwrap()
        .unwrap();
        assert_eq!(decoded.transfer_id, small_id);
        small.progress(1).unwrap();
        assert!(!small.write_next(&mut input, &mut bluetooth).unwrap());
        let receipt = small.finish([8; 32]).unwrap();
        small.committed(receipt).unwrap();
        assert_eq!(small.state(), SendState::Completed(receipt));

        large.retry_uncommitted(DataPath::LanData).unwrap();
        large
            .accept(prefix.offset, Some((prefix, [7; 32])))
            .unwrap();
        let mut emitted = Vec::new();
        assert!(large.write_next(&mut &b"x"[..], &mut emitted).unwrap());
        let block = Block::read(DataPath::LanData, &mut emitted.as_slice())
            .unwrap()
            .unwrap();
        assert_eq!(block.transfer_id, id(555));
        assert_eq!(block.offset, prefix.offset);
    }
}

fn sized_png(length: usize) -> Vec<u8> {
    // One 1x1 RGB image. An ancillary tEXt chunk makes the encoded byte size exact.
    const BASE: &str = "89504e470d0a1a0a0000000d4948445200000001000000010802000000907753de0000000c49444154789c63606060000000040001f61738550000000049454e44ae426082";
    let encoded: Vec<u8> = (0..BASE.len())
        .step_by(2)
        .map(|i| u8::from_str_radix(&BASE[i..i + 2], 16).unwrap())
        .collect();
    let footer_at = encoded.len() - 12;
    let text_size = length - encoded.len() - 12;
    let mut png = Vec::with_capacity(length);
    png.extend_from_slice(&encoded[..footer_at]);
    png.extend_from_slice(&(text_size as u32).to_be_bytes());
    let crc_at = png.len();
    png.extend_from_slice(b"tEXtSample\0");
    png.resize(png.len() + text_size - 7, b'x');
    let mut checksum = !0_u32;
    for &byte in &png[crc_at..] {
        checksum ^= u32::from(byte);
        for _ in 0..8 {
            let low = 0_u32.wrapping_sub(checksum & 1);
            checksum = (checksum >> 1) ^ (0xedb88320 & low);
        }
    }
    png.extend_from_slice(&(!checksum).to_be_bytes());
    png.extend_from_slice(&encoded[footer_at..]);
    assert_eq!(png.len(), length);
    png
}

#[test]
fn data_frame_vectors_and_large_offset() {
    for vector in boundaries().data_frames {
        let path = match vector.path.as_str() {
            "LAN_CONTROL" => DataPath::LanControl,
            "LAN_DATA" => DataPath::LanData,
            "RFCOMM_PIPELINE" => DataPath::RfcommPipeline,
            "RFCOMM" => DataPath::Rfcomm {
                small_transfer: true,
            },
            _ => panic!("unknown path"),
        };
        let mut frame = (0..10)
            .step_by(2)
            .map(|index| {
                u8::from_str_radix(&vector.prefix_and_kind_hex[index..index + 2], 16).unwrap()
            })
            .collect::<Vec<_>>();
        let offset = 4_u64 * 1024 * 1024 * 1024 + 9;
        frame.extend_from_slice(id(1).as_bytes());
        frame.extend_from_slice(&offset.to_be_bytes());
        frame.resize(frame.len() + vector.raw_bytes, b'a');
        if vector.allowed {
            let mut reader = Cursor::new(&frame);
            let block = Block::read(path, &mut reader).unwrap().unwrap();
            assert_eq!(block.transfer_id, id(1));
            assert_eq!(block.offset, offset);
            assert_eq!(block.bytes.len(), vector.raw_bytes);
            assert!(Block::read(path, &mut reader).unwrap().is_none());
            let mut encoded = Vec::new();
            Block::write(
                path,
                &mut encoded,
                block.transfer_id,
                block.offset,
                &block.bytes,
            )
            .unwrap();
            assert_eq!(encoded, frame);
            assert!(Block::read(path, &mut &frame[..frame.len() - 1]).is_err());
        } else {
            let mut reader = Cursor::new(&frame);
            assert!(Block::read(path, &mut reader).is_err());
            assert!(reader.position() <= 5);
        }
    }
    assert!(matches!(
        Block::read(
            DataPath::Rfcomm {
                small_transfer: false
            },
            &mut io::empty()
        ),
        Err(TransferError::UnsupportedFeature)
    ));
    assert_eq!(
        Block::write(DataPath::LanData, &mut io::sink(), id(1), u64::MAX, b"x"),
        Err(TransferError::InvalidFrame)
    );
}

#[test]
fn bluetooth_preflight_contract_vectors_and_mixed_budget() {
    for vector in boundaries().operations {
        let read = Cell::new(0);
        let sources = vector
            .source_lengths
            .iter()
            .enumerate()
            .map(|(index, expected)| {
                let remaining = vector
                    .observed_lengths
                    .as_ref()
                    .map_or_else(|| expected.unwrap(), |actual| actual[index]);
                BluetoothSource {
                    expected_length: *expected,
                    reader: Input {
                        remaining,
                        bytes_read: &read,
                    },
                }
            })
            .collect();
        let result = prepare_bluetooth_batch(sources);
        match result {
            Ok(items) => {
                assert_eq!(vector.expected, "ACCEPT", "{}", vector.name);
                assert_eq!(
                    items.iter().map(|item| item.len() as u64).sum::<u64>(),
                    read.get()
                );
            }
            Err(error) => assert_eq!(vector.expected, error.code(), "{}", vector.name),
        }
        assert!(read.get() <= LIMIT + 1);
    }

    for known_first in [false, true] {
        for actual_total in [LIMIT - 1, LIMIT, LIMIT + 1] {
            let read = Cell::new(0);
            let source = |remaining, expected_length| BluetoothSource {
                expected_length,
                reader: Input {
                    remaining,
                    bytes_read: &read,
                },
            };
            let mut sources = vec![source(actual_total - 17, None), source(17, Some(17))];
            if known_first {
                sources.reverse();
            }
            let prepared = prepare_bluetooth_batch(sources);
            if actual_total <= LIMIT {
                assert_eq!(
                    prepared
                        .unwrap()
                        .iter()
                        .map(|bytes| bytes.len() as u64)
                        .sum::<u64>(),
                    actual_total
                );
            } else {
                assert_eq!(
                    prepared.unwrap_err(),
                    TransferError::BluetoothSizeLimitExceeded
                );
            }
            assert!(read.get() <= actual_total);
        }
    }
    let read = Cell::new(0);
    let sources = vec![BluetoothSource {
        expected_length: Some(LIMIT + 1),
        reader: Input {
            remaining: LIMIT + 1,
            bytes_read: &read,
        },
    }];
    assert_eq!(
        prepare_bluetooth_batch(sources).unwrap_err(),
        TransferError::BluetoothSizeLimitExceeded
    );
    assert_eq!(read.get(), 0);
    assert!(!can_fall_back_to_bluetooth(Some(LIMIT + 1), true));
    assert!(!can_fall_back_to_bluetooth(None, true));
    assert!(!can_fall_back_to_bluetooth(Some(LIMIT), false));
    assert!(can_fall_back_to_bluetooth(Some(LIMIT), true));
}

#[test]
fn bluetooth_receiver_validates_complete_batch_offsets_and_written_bytes() {
    let mut items = [
        BatchItem {
            batch_id: id(4),
            transfer_id: id(5),
            index: 0,
            count: 2,
            total_bytes: LIMIT - 3,
            batch_total_bytes: LIMIT,
        },
        BatchItem {
            batch_id: id(4),
            transfer_id: id(6),
            index: 1,
            count: 2,
            total_bytes: 3,
            batch_total_bytes: LIMIT,
        },
    ];
    assert!(matches!(
        BluetoothBatch::admit(&items, false),
        Err(TransferError::UnsupportedFeature)
    ));
    assert!(matches!(
        BluetoothBatch::admit(&items[..1], true),
        Err(TransferError::InvalidFrame)
    ));
    let mut batch = BluetoothBatch::admit(&items, true).unwrap();
    batch.resume_at(id(5), LIMIT - 3).unwrap();
    let wrong = Block {
        transfer_id: id(6),
        offset: 1,
        bytes: vec![1],
    };
    assert_eq!(
        batch.accept_block(&wrong, |_| panic!("write with wrong offset")),
        Err(TransferError::InvalidFrame)
    );
    let over = Block {
        transfer_id: id(6),
        offset: 0,
        bytes: vec![1; 4],
    };
    assert_eq!(
        batch.accept_block(&over, |_| panic!("write beyond limit")),
        Err(TransferError::BluetoothSizeLimitExceeded)
    );
    let good = Block {
        transfer_id: id(6),
        offset: 0,
        bytes: vec![1; 3],
    };
    assert_eq!(
        batch.accept_block(&good, |_| Err(TransferError::NoSpace)),
        Err(TransferError::NoSpace)
    );
    assert_eq!(batch.accept_block(&good, |_| Ok(())).unwrap(), 3);
    assert_eq!(
        batch.accept_block(&good, |_| panic!("write duplicate")),
        Err(TransferError::InvalidFrame)
    );
    items[1].index = 0;
    assert!(matches!(
        BluetoothBatch::admit(&items, true),
        Err(TransferError::InvalidFrame)
    ));
    items[1].index = 1;
    items[1].total_bytes += 1;
    assert!(matches!(
        BluetoothBatch::admit(&items, true),
        Err(TransferError::BluetoothSizeLimitExceeded)
    ));
}

#[test]
fn priority_grants_are_bounded_and_isolated_per_direction() {
    let now = Instant::now();
    let mut grants = DataGrants::default();
    for direction in [Direction::AndroidToWindows, Direction::WindowsToAndroid] {
        let regular = GrantScope {
            binding_id: "pair".into(),
            path_id: 1,
            android_epoch: id(1),
            windows_epoch: id(2),
            direction,
            lane: DataLane::for_batch(true, false, None),
            batch_id: id(3),
            transfer_id: id(4),
        };
        let fast = GrantScope {
            lane: DataLane::for_batch(true, false, Some(5242880)),
            batch_id: id(5),
            transfer_id: id(6),
            ..regular.clone()
        };
        let first = grants.issue(regular.clone(), now).unwrap();
        for conflict in [
            GrantScope {
                lane: DataLane::Serial,
                ..fast.clone()
            },
            GrantScope {
                batch_id: regular.batch_id,
                ..fast.clone()
            },
            GrantScope {
                lane: DataLane::Regular,
                ..fast.clone()
            },
            GrantScope {
                transfer_id: regular.transfer_id,
                ..fast.clone()
            },
        ] {
            assert!(matches!(
                grants.issue(conflict, now),
                Err(TransferError::QueueFull)
            ));
        }
        let second = grants.issue(fast.clone(), now).unwrap();
        assert!(grants.consume(&fast, &first.token, now).is_err());
        grants.consume(&fast, &second.token, now).unwrap();
        grants.consume(&regular, &first.token, now).unwrap();
        grants.revoke_item(direction, fast.transfer_id);
        assert!(!grants.is_active(&fast) && grants.is_active(&regular));
        assert!(grants.issue(fast, now).is_ok());
    }
}

#[test]
fn grant_is_single_use_and_scoped_to_binding_direction_path_and_epochs() {
    let now = Instant::now();
    let phone_to_pc = GrantScope {
        binding_id: "synthetic".into(),
        path_id: 1,
        android_epoch: id(1),
        windows_epoch: id(2),
        direction: Direction::AndroidToWindows,
        lane: DataLane::Serial,
        batch_id: id(4),
        transfer_id: id(5),
    };
    let pc_to_phone = GrantScope {
        direction: Direction::WindowsToAndroid,
        ..phone_to_pc.clone()
    };
    let mut grants = DataGrants::default();
    let incoming = grants.issue(phone_to_pc.clone(), now).unwrap();
    let outgoing = grants.issue(pc_to_phone.clone(), now).unwrap();
    let changed_binding = GrantScope {
        binding_id: "other".into(),
        ..phone_to_pc.clone()
    };
    let changed_path = GrantScope {
        path_id: 2,
        ..phone_to_pc.clone()
    };
    let changed_epoch = GrantScope {
        android_epoch: id(3),
        ..phone_to_pc.clone()
    };
    for wrong in [
        &pc_to_phone,
        &changed_binding,
        &changed_path,
        &changed_epoch,
    ] {
        assert_eq!(
            grants.consume(wrong, &incoming.token, now),
            Err(TransferError::SessionMismatch)
        );
    }
    grants.consume(&phone_to_pc, &incoming.token, now).unwrap();
    assert!(grants.is_active(&phone_to_pc));
    assert_eq!(
        grants.consume(&phone_to_pc, &incoming.token, now),
        Err(TransferError::SessionMismatch)
    );
    assert!(matches!(
        grants.issue(phone_to_pc.clone(), now),
        Err(TransferError::QueueFull)
    ));
    assert_eq!(
        grants.consume(&pc_to_phone, &outgoing.token, now + Duration::from_secs(30)),
        Err(TransferError::SessionMismatch)
    );
    grants.revoke_path(1);
    assert!(!grants.is_active(&phone_to_pc));
    assert!(grants.issue(changed_path, now).is_ok());
}

/// The failure-injection sink models persistence and one published object. Its digest is
/// deterministic test data for the state machine, not a platform SHA-256 implementation.
#[derive(Default)]
struct Sink {
    length: u64,
    hash: Sha256,
    checkpoint: Option<Checkpoint>,
    intent: Option<CommitReceipt>,
    receipt: Option<CommitReceipt>,
    published: Option<CommitReceipt>,
    publish_count: usize,
    fail_publish: bool,
    fail_receipt: bool,
    no_space: bool,
    discard_reason: Option<TransferError>,
}

impl TransferSink for Sink {
    fn write_at(&mut self, offset: u64, bytes: &[u8]) -> Result<(), TransferError> {
        if self.no_space {
            return Err(TransferError::NoSpace);
        }
        assert_eq!(self.length, offset);
        self.length += bytes.len() as u64;
        Ok(())
    }
    fn truncate(&mut self, length: u64) -> Result<(), TransferError> {
        self.length = length;
        Ok(())
    }
    fn sync(&mut self) -> Result<(), TransferError> {
        Ok(())
    }
    fn current_length(&mut self) -> Result<u64, TransferError> {
        Ok(self.length)
    }
    fn sha256_prefix(&mut self, length: u64) -> Result<Sha256, TransferError> {
        assert!(length <= self.length);
        Ok(self.hash)
    }
    fn persist_checkpoint(&mut self, checkpoint: Checkpoint) -> Result<(), TransferError> {
        self.checkpoint = Some(checkpoint);
        Ok(())
    }
    fn persist_intent(&mut self, receipt: CommitReceipt) -> Result<(), TransferError> {
        self.intent = Some(receipt);
        Ok(())
    }
    fn publish(&mut self, receipt: CommitReceipt) -> Result<(), TransferError> {
        assert_eq!(self.intent, Some(receipt));
        if self.fail_publish {
            return Err(TransferError::Io(io::ErrorKind::Other));
        }
        if let Some(previous) = self.published {
            assert_eq!(previous, receipt);
        } else {
            self.published = Some(receipt);
            self.publish_count += 1;
        }
        Ok(())
    }
    fn persist_receipt(&mut self, receipt: CommitReceipt) -> Result<(), TransferError> {
        if self.fail_receipt {
            return Err(TransferError::Io(io::ErrorKind::Other));
        }
        self.receipt = Some(receipt);
        Ok(())
    }
    fn discard(&mut self, reason: TransferError) -> Result<(), TransferError> {
        assert!(self.published.is_none());
        self.length = 0;
        self.discard_reason = Some(reason);
        Ok(())
    }
}

#[test]
fn checkpoint_restores_offset_above_four_gib_and_keeps_commit_unique() {
    let offset = (1_u64 << 32) + 123;
    let total = offset + 3;
    for after_publish in [false, true] {
        let mut receive = Receive::new(id(10), Some(total), true).unwrap();
        let mut sink = Sink {
            length: offset + 1,
            hash: [8; 32],
            ..Sink::default()
        };
        let checkpoint = Checkpoint {
            offset,
            prefix: sink.hash,
        };
        assert_eq!(
            receive.restore(&mut sink, Some(checkpoint)).unwrap(),
            Some(checkpoint)
        );
        assert_eq!(sink.length, offset);
        assert_eq!(receive.checkpoint(&mut sink).unwrap(), checkpoint);
        assert_eq!(
            Receive::verify_source_prefix(checkpoint, [9; 32]),
            Err(TransferError::SourceChanged)
        );
        assert_eq!(
            Receive::verify_source_prefix(checkpoint, [8; 32]).unwrap(),
            offset
        );
        let block = Block {
            transfer_id: id(10),
            offset,
            bytes: b"xyz".to_vec(),
        };
        assert_eq!(receive.write(&mut sink, &block).unwrap(), total);
        sink.fail_publish = !after_publish;
        sink.fail_receipt = after_publish;
        assert!(receive.finish(&mut sink, total, [8; 32]).is_err());
        assert_eq!(sink.publish_count, usize::from(after_publish));
        let intent = sink.intent.unwrap();
        sink.fail_publish = false;
        sink.fail_receipt = false;
        let mut restarted = Receive::new(id(10), Some(total), true).unwrap();
        assert_eq!(restarted.recover_intent(&mut sink, intent).unwrap(), intent);
        assert_eq!(
            restarted.cancel(&mut sink).unwrap(),
            ReceiveState::Committed(intent)
        );
        assert_eq!(restarted.finish(&mut sink, total, [8; 32]).unwrap(), intent);
        assert_eq!(sink.publish_count, 1);
        let mut queried = Receive::new(id(10), Some(total), true).unwrap();
        queried.restore_receipt(sink.receipt.unwrap()).unwrap();
        assert_eq!(queried.state(), ReceiveState::Committed(intent));
    }
}

#[test]
fn failure_and_cancel_discard_unpublished_bytes() {
    let id = id(11);
    let checkpoint = Checkpoint {
        offset: 3,
        prefix: [2; 32],
    };
    let mut sink = Sink {
        length: 9,
        hash: [1; 32],
        ..Sink::default()
    };
    let mut receive = Receive::new(id, Some(3), true).unwrap();
    assert_eq!(receive.restore(&mut sink, Some(checkpoint)).unwrap(), None);
    assert_eq!(sink.length, 0);
    let block = Block {
        transfer_id: id,
        offset: 0,
        bytes: b"abc".to_vec(),
    };
    sink.no_space = true;
    assert_eq!(
        receive.write(&mut sink, &block),
        Err(TransferError::NoSpace)
    );
    assert_eq!(sink.discard_reason, Some(TransferError::NoSpace));
    let mut receive = Receive::new(id, Some(3), true).unwrap();
    sink.no_space = false;
    receive.write(&mut sink, &block).unwrap();
    assert_eq!(
        receive.finish(&mut sink, 3, [2; 32]),
        Err(TransferError::HashMismatch)
    );
    assert_eq!(sink.discard_reason, Some(TransferError::HashMismatch));
    let mut receive = Receive::new(id, Some(3), true).unwrap();
    receive.write(&mut sink, &block).unwrap();
    assert_eq!(receive.cancel(&mut sink).unwrap(), ReceiveState::Canceled);
    assert_eq!(
        receive.finish(&mut sink, 3, [1; 32]),
        Err(TransferError::Canceled)
    );
    assert_eq!(sink.length, 0);
    assert_eq!(sink.publish_count, 0);

    let mut clipboard = Receive::new(id, Some(3), false).unwrap();
    assert_eq!(
        clipboard.restore(&mut sink, Some(checkpoint)).unwrap(),
        None
    );
    assert_eq!(
        clipboard.checkpoint(&mut sink),
        Err(TransferError::SourceReselectRequired)
    );
}

#[test]
fn dangerous_display_names_are_kept_as_single_safe_components() {
    assert_eq!(safe_display_name("../../etc/passwd"), "_.._etc_passwd");
    assert_eq!(safe_display_name("CON .txt"), "_CON .txt");
    assert_eq!(safe_display_name("LPT³.txt"), "_LPT³.txt");
    assert_eq!(safe_display_name("a:stream. "), "a_stream");
    assert_eq!(safe_display_name("...  "), "received-file");
    assert_eq!(safe_display_name("示例.png"), "示例.png");
    assert!(safe_display_name(&"表".repeat(200)).len() <= 200);
}

fn sample_offer(size: u64) -> Control {
    Control::Offer {
        item_index: 0,
        item_count: 1,
        kind: ItemKind::File,
        display_name: Some("example.bin".into()),
        mime_type: "application/octet-stream".into(),
        total_bytes: Some(size),
        batch_total_bytes: Some(size),
        seekable: true,
        restart: false,
    }
}

fn handshake(phone: &mut Session, desktop: &mut Session, link: Link) {
    desktop.on_authenticated(link).unwrap();
    let hello = phone.on_authenticated(link).unwrap().unwrap();
    let ack = desktop
        .receive(link, &hello.bytes)
        .unwrap()
        .outgoing
        .unwrap();
    phone.receive(link, &ack.bytes).unwrap();
}

#[test]
fn transfer_only_after_opt_in_and_per_path_negotiation() {
    let binding = "synthetic-transfer";
    let support = TransferSupport {
        lan: true,
        rfcomm: true,
    };
    let mut phone = Session::with_transfer_support(Role::Android, binding.into(), support).unwrap();
    let mut legacy = Session::new(Role::Windows, binding.into()).unwrap();
    handshake(&mut phone, &mut legacy, Link::Lan);
    assert_eq!(phone.route(), Some(Link::Lan));
    assert!(!phone.transfer_ready(Link::Lan));
    assert_eq!(
        phone
            .send_transfer(Link::Lan, id(1), Some(id(2)), sample_offer(1))
            .err(),
        Some(Error::UnsupportedFeature)
    );

    let mut desktop =
        Session::with_transfer_support(Role::Windows, binding.into(), support).unwrap();
    handshake(&mut phone, &mut desktop, Link::Lan);
    handshake(&mut phone, &mut desktop, Link::Rfcomm);
    for link in [Link::Lan, Link::Rfcomm] {
        assert!(phone.transfer_ready(link) && desktop.transfer_ready(link));
        let frame = phone
            .send_transfer(link, id(1), Some(id(2)), sample_offer(42))
            .unwrap();
        let received = desktop.receive(link, &frame.bytes).unwrap();
        assert!(
            matches!(received.transfer, Some(TransferEvent::Control(control)) if control.transfer_id == Some(id(2)))
        );
        let frame = desktop
            .send_transfer(link, id(4), Some(id(5)), sample_offer(37))
            .unwrap();
        let received = phone.receive(link, &frame.bytes).unwrap();
        assert!(
            matches!(received.transfer, Some(TransferEvent::Control(control)) if control.transfer_id == Some(id(5)))
        );
    }

    let mut frames = Vec::new();
    Block::write(
        DataPath::Rfcomm {
            small_transfer: true,
        },
        &mut frames,
        id(2),
        0,
        b"file",
    )
    .unwrap();
    let grant = phone.send_transfer(
        Link::Lan,
        id(1),
        Some(id(2)),
        Control::DataGrant {
            port: 5,
            token: "aa".repeat(32),
            ttl_seconds: 30,
        },
    );
    assert_eq!(grant.err(), Some(Error::Direction));
    assert!(matches!(
        desktop
            .receive_next(Link::Rfcomm, &mut &frames[..])
            .unwrap()
            .unwrap()
            .transfer,
        Some(TransferEvent::Block(Block { offset: 0, .. }))
    ));
    assert_eq!(
        desktop.receive(Link::Lan, &frames).err(),
        Some(Error::InvalidFrame)
    );
    assert!(!desktop.transfer_ready(Link::Lan));
    assert!(desktop.transfer_ready(Link::Rfcomm));
    desktop.disconnect(Link::Rfcomm);
    assert!(!desktop.transfer_ready(Link::Rfcomm));
}

#[test]
fn controls_validate_context_fields_and_independent_connection_kind() {
    let binding = "synthetic-transfer";
    let bytes = ControlFrame::new(
        binding.into(),
        id(1),
        id(2),
        id(3),
        Some(id(4)),
        sample_offer((1_u64 << 53) + 1),
    )
    .encode(ControlPath::Lan)
    .unwrap();
    let offer = ControlFrame::decode(ControlPath::Lan, &bytes).unwrap();
    assert!(
        matches!(offer.control, Control::Offer { total_bytes: Some(exact), .. } if exact == (1_u64 << 53) + 1)
    );
    assert!(ControlFrame::decode(ControlPath::LanData, &bytes).is_err());
    let open = ControlFrame::new(
        binding.into(),
        id(1),
        id(2),
        id(3),
        Some(id(4)),
        Control::DataOpen {
            token: "ab".repeat(32),
        },
    );
    assert!(open.encode(ControlPath::Lan).is_err());
    assert!(open.encode(ControlPath::LanData).is_ok());
    let invalid = ControlFrame::new(
        binding.into(),
        id(1),
        id(2),
        id(3),
        Some(id(4)),
        Control::Accept {
            offset: 9,
            prefix_sha256: None,
        },
    );
    assert!(invalid.encode(ControlPath::Lan).is_err());
}

#[test]
fn sender_waits_for_progress_verifies_checkpoint_and_replays_commit_query_state() {
    let id = id(90);
    let path = DataPath::LanData;
    let offset = (1_u64 << 32) + 9;
    let mut send = Send::new(id, Some(offset + 3), path).unwrap();
    let prefix = Checkpoint {
        offset,
        prefix: [1; 32],
    };
    assert_eq!(
        send.accept(offset, Some((prefix, [2; 32]))),
        Err(TransferError::SourceChanged)
    );
    send.accept(offset, Some((prefix, [1; 32]))).unwrap();
    let mut source = &b"xyz"[..];
    let mut data = Vec::new();
    assert!(send.write_next(&mut source, &mut data).unwrap());
    assert!(!send.write_next(&mut source, &mut data).unwrap());
    assert_eq!(send.progress(offset + 4), Err(TransferError::InvalidFrame));
    assert!(send.progress(offset + 3).unwrap());
    assert!(!send.progress(offset + 3).unwrap());
    assert_eq!(
        Block::read(path, &mut &data[..]).unwrap().unwrap().offset,
        offset
    );
    assert!(!send.write_next(&mut source, &mut data).unwrap());
    let finish = send.finish([3; 32]).unwrap();
    assert_eq!(send.state(), SendState::AwaitingCommit(finish));
    send.pause();
    assert_eq!(send.state(), SendState::AwaitingCommit(finish));
    assert_eq!(
        send.committed(CommitReceipt {
            sha256: [4; 32],
            ..finish
        }),
        Err(TransferError::HashMismatch)
    );
    send.committed(finish).unwrap();
    send.canceled();
    assert_eq!(send.state(), SendState::Completed(finish));
}
