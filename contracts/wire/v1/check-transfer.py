"""Offline consistency check for the shared M2 fixtures. Run with Python 3."""
import hashlib
import json
import re
import struct
import zlib
from pathlib import Path
from uuid import UUID

ROOT = Path(__file__).resolve().parent
LIMIT = 5 * 1024 * 1024


def load(name):
    return json.loads((ROOT / name).read_text(encoding="utf-8"))


def framed(samples):
    result = {}
    for name, sample in samples.items():
        message = sample["payload"]
        raw = json.dumps(message, ensure_ascii=False, separators=(",", ":")).encode()
        assert sample["prefixAndKindHex"] == struct.pack(">IB", len(raw) + 1, 1).hex(), name
        result[name] = message
    return result


def check_handshakes():
    frames = framed(load("vectors.json"))
    for prefix, capability in [("lanTransfer", "LAN_TRANSFER"), ("bluetooth", "RFCOMM_SMALL_TRANSFER")]:
        hello, ack = (frames[prefix + kind] for kind in ("Hello", "HelloAck"))
        assert hello["minor"] == ack["minor"] == 1
        assert hello["capabilities"] == ack["capabilities"] == ["NOTIFICATION_ACK", capability]
        assert hello["senderEpoch"] == ack["senderEpoch"] and hello["bindingId"] == ack["bindingId"]
    assert frames["helloAck"]["minor"] == 0
    assert frames["helloAck"]["capabilities"] == ["NOTIFICATION_ACK"]


def check_controls():
    frames = framed(load("transfer-vectors.json"))
    offer = frames["offer"]
    fields = {
        "OFFER": "itemCount itemIndex kind mimeType totalBytes batchTotalBytes seekable",
        "ACCEPT": "offset", "REJECT": "body", "DATA_GRANT": "port token ttlSeconds",
        "DATA_OPEN": "token", "DATA_OPEN_OK": "", "PROGRESS": "offset",
        "FINISH": "sizeBytes sha256", "COMMITTED": "sizeBytes sha256",
        "CANCEL": "body", "TRANSFER_QUERY": "", "TRANSFER_STATUS": "status",
    }
    assert {m["type"] for m in frames.values()} == set(fields)
    for name, message in frames.items():
        typ = message["type"]
        assert set(fields[typ].split()) <= message.keys(), name
        assert message["v"] == 1 and message["bindingId"] == offer["bindingId"]
        for key in ("senderEpoch", "receiverEpoch", "transferId", "batchId"):
            value = UUID(message[key])
            assert value.int and str(value) == message[key], name
        phone_sends = name in {"offer", "open", "finish", "query", "cancel"}
        for key, other in [("senderEpoch", "receiverEpoch"), ("receiverEpoch", "senderEpoch")]:
            assert message[key] == offer[key if phone_sends else other], name
        if message.get("kind") == "CLIPBOARD":
            assert message["mimeType"] in {"text/plain;charset=utf-8", "image/png"}
            assert message["totalBytes"] == message["batchTotalBytes"] > 0
            assert message["itemCount"] == 1 and message["itemIndex"] == 0
            assert not message["seekable"] and "displayName" not in message
        else:
            assert all(message[k] == offer[k] for k in ("batchId", "transferId")), name
        if typ in {"REJECT", "CANCEL"}:
            assert re.fullmatch("[A-Z0-9_]{1,64}", message["body"]["code"])
            assert type(message["body"]["retryable"]) is bool
    grant = frames["grant"]
    assert 0 < grant["port"] <= 65535 and 0 < grant["ttlSeconds"] <= 30
    assert re.fullmatch("[0-9a-f]{64}", grant["token"]) and grant["token"] == frames["open"]["token"]
    assert frames["accept"]["offset"] == 0 and "prefixSha256" not in frames["accept"]
    data = b"abc"
    point = frames["resume"]
    assert 0 < point["offset"] <= len(data)
    assert point["prefixSha256"] == hashlib.sha256(data[:point["offset"]]).hexdigest()
    assert offer["totalBytes"] == frames["progress"]["offset"] == len(data)
    for name in ("finish", "committed"):
        assert frames[name]["sizeBytes"] == len(data)
        assert frames[name]["sha256"] == hashlib.sha256(data).hexdigest()


def png_bytes(size):
    # Valid 1x1 greyscale PNG. An ancillary chunk pads the encoded object exactly.
    def chunk(kind, payload):
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))

    header = bytes.fromhex("89504e470d0a1a0a") + chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 0, 0, 0, 0))
    tail = chunk(b"IDAT", zlib.compress(bytes(2))) + chunk(b"IEND", b"")
    return header + chunk(b"pbAd", bytes(size - len(header) - len(tail) - 12)) + tail


def check_limits():
    vectors = load("transfer-boundaries.json")
    stream = vectors["stream"]
    assert stream["capability"] == "LAN_BATCH_STREAM_V1" and stream["openPerItem"] is True
    assert stream["allowed"] == ["LAN_DATA"] and stream["fileCounts"] == [1, 10, 50, 64]
    assert stream["endPrefixHex"] == struct.pack(">IB", 25, 4).hex()
    priority = vectors["priority"]
    assert priority["capability"] == "LAN_PRIORITY_V1"
    assert priority["perDirection"] == dict(regular=1, fast=1, legacy=1, rfcomm=1)
    assert {262143, 262144, LIMIT, LIMIT + 1, None} <= {
        case["bytes"] for case in priority["batches"] if not case["clipboard"]
    }
    for case in priority["batches"]:
        total = case["bytes"]
        rank = 3 if total is None or total > LIMIT else 2 if total >= 262144 else 1
        assert case["rank"] == (1 if case["clipboard"] else rank)
    pipeline = vectors["pipeline"]
    assert pipeline["capability"] == "RFCOMM_PIPELINE_V1"
    assert pipeline["creditFrames"] == ["ACCEPT", "PROGRESS"]
    assert pipeline["blockBytes"] == 16384 and pipeline["windowBlocks"] == [8, 2]
    assert pipeline["progressBytes"] == 32768
    assert min(pipeline["windowBlocks"]) * pipeline["blockBytes"] >= pipeline["progressBytes"]
    assert max(pipeline["windowBlocks"]) * pipeline["blockBytes"] == 128 * 1024
    for frame in vectors["dataFrames"]:
        raw = frame["rawBytes"]
        assert frame["prefixAndKindHex"] == struct.pack(">IB", 25 + raw, 2).hex()
        limit = {"LAN_DATA": 262144, "RFCOMM": 8192, "RFCOMM_PIPELINE": 16384, "LAN_CONTROL": 0}[frame["path"]]
        assert frame["allowed"] == (0 < raw <= limit)
    for path, limit in [("RFCOMM", 8192), ("RFCOMM_PIPELINE", 16384)]:
        sizes = {v["rawBytes"] for v in vectors["dataFrames"] if v["path"] == path}
        assert {limit, limit + 1} <= sizes
    # Both radios negotiated small transfer. The high-speed path, if present, stays ready.
    scenarios = {(v["total"], v.get("eventAt3500ms")) for v in vectors["routes"]
                 if not v["highSpeed"] and v["autoDirect"]}
    assert {(size, None) for size in (262143, 262144, LIMIT, LIMIT + 1, None)} <= scenarios
    assert {(262144, "FAILED"), (LIMIT, "READY"), (LIMIT + 1, "FAILED"), (None, "FAILED")} <= scenarios
    assert any(v["highSpeed"] and v["total"] == 1 for v in vectors["routes"])
    for case in vectors["routes"]:
        total = case["total"]
        event = case.get("eventAt3500ms")
        assert event in (None, "READY", "FAILED")
        for elapsed in (0, 3500, 6499, 6500):
            observed = event if elapsed >= 3500 else None
            if case["highSpeed"] or observed == "READY":
                expected = "HIGH_SPEED"
            elif total is None or total > LIMIT:
                expected = "PAUSED_BLUETOOTH_ONLY"
            elif total < 256 * 1024 or not case["autoDirect"] or observed == "FAILED" or elapsed >= 6500:
                expected = "RFCOMM"
            else:
                expected = "LARGE_BATCH" if elapsed == 0 else "WAIT"
            field = "initial" if elapsed == 0 else f"after{elapsed}ms"
            assert case[field] == expected, (case, elapsed, expected)
    names = set()
    for op in vectors["operations"]:
        declared = op["sourceLengths"]
        observed = op.get("observedLengths", declared)
        assert len(declared) == len(observed)
        assert all(n is None or n == m for n, m in zip(declared, observed))
        size = sum(observed)
        assert op["expected"] == ("ACCEPT" if size <= LIMIT else "BLUETOOTH_SIZE_LIMIT_EXCEEDED")
        assert op["expectedOffers"] == (len(declared) if size <= LIMIT else 0)
        names.add(op["name"])
        if op["name"].startswith("png-") and op["name"][4:].isdigit():
            assert len(png_bytes(size)) == size
        if op["name"].startswith("utf8-") and op["name"][5:].isdigit():
            assert len(("文" * (size // 3) + "a" * (size % 3)).encode()) == size
    for case in vectors["fallback"]:
        original = case["originalBytes"]
        eligible = case["negotiated"] and original is not None and original <= LIMIT
        assert case["allowBluetooth"] == eligible
    for kind in ("file", "multi", "unknown", "mixed", "utf8", "png"):
        for n in (LIMIT - 1, LIMIT, LIMIT + 1):
            name = f"{kind}-{n}"
            assert name in names
            op = next(o for o in vectors["operations"] if o["name"] == name)
            assert sum(op.get("observedLengths", op["sourceLengths"])) == n


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Run without -O to enable fixture assertions")
    check_handshakes()
    check_controls()
    check_limits()
    print("PASS: negotiation, control frames, recovery hashes, RFCOMM / RFCOMM_PIPELINE limits and route selection")
