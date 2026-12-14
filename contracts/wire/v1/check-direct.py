"""Validate synthetic Wi-Fi Direct frames and their authenticated path context."""
import ipaddress
import json
import re
import uuid
from pathlib import Path


def require(condition):
    if not condition:
        raise ValueError("invalid direct frame or context")


def unique_keys(pairs):
    fields = {}
    for key, value in pairs:
        require(key not in fields)
        fields[key] = value
    return fields


def validate(frame, context):
    require(context["authenticated"] is True and context["link"] == "RFCOMM")
    require(context["minor"] >= 2 and "WIFI_DIRECT_BOOTSTRAP" in context["capabilities"])
    require(type(frame["v"]) is int and frame["v"] == 1)
    require(frame["bindingId"] == context["bindingId"])
    request_id = uuid.UUID(frame["requestId"])
    require(request_id.int and str(request_id) == frame["requestId"])
    phone, pc = context["androidEpoch"], context["windowsEpoch"]
    direction = frame["senderEpoch"], frame["receiverEpoch"]
    common = {"v", "type", "bindingId", "senderEpoch", "receiverEpoch", "requestId"}
    kind = frame["type"]
    if kind == "DIRECT_REQUEST":
        require(frame.keys() == common | {"reason"} and direction == (phone, pc))
        require(frame["reason"] in {"LARGE_BATCH", "PAUSED_BATCH", "USER"})
    elif kind == "DIRECT_END":
        require(frame.keys() == common | {"code"} and direction in {(pc, phone), (phone, pc)})
        require(frame["code"] in {"CLOSED", "IDLE", "EXPIRED", "BUSY", "NO_ADAPTER",
                "WIFI_OFF", "LEGACY_UNSUPPORTED", "JOIN_DECLINED", "JOIN_UNAVAILABLE",
                "PERMISSION_REQUIRED", "AUTH_FAILED", "LINK_LOST"})
    else:
        require(kind == "DIRECT_OFFER" and direction == (pc, phone))
        require(frame.keys() == common | {"ssid", "passphrase", "ttlSeconds", "candidates"})
        require(re.fullmatch(r"DIRECT-PB-[0-9a-f]{12}", frame["ssid"]))
        require(re.fullmatch(r"[A-Za-z0-9_-]{32}", frame["passphrase"]))
        require(type(frame["ttlSeconds"]) is int and frame["ttlSeconds"] == 120)
        candidates = frame["candidates"]
        require(isinstance(candidates, list) and 1 <= len(candidates) <= 4)
        subnet = ipaddress.IPv4Network(context["goPrefix"])
        seen = set()
        for endpoint in candidates:
            require(endpoint.keys() == {"ip", "port"})
            address = ipaddress.IPv4Address(endpoint["ip"])
            port = endpoint["port"]
            require(type(port) is int and 1 <= port <= 65535)
            require(subnet.prefixlen and address in subnet and str(address) in context["goAddresses"])
            require(address not in {subnet.network_address, subnet.broadcast_address})
            require(not (address.is_multicast or address.is_loopback or address.is_unspecified))
            require((address, port) not in seen)
            seen.add((address, port))


def main():
    vectors = json.loads(Path(__file__).with_name("direct-vectors.json").read_text("utf-8"),
                         object_pairs_hook=unique_keys)
    frames, context = vectors["frames"], vectors["context"]
    for frame in frames.values():
        body = json.dumps(frame, separators=(",", ":")).encode("utf-8")
        require(len(body) <= 8192)
        packet = (len(body) + 1).to_bytes(4, "big") + b"\x01" + body
        require(int.from_bytes(packet[:4], "big") == len(packet) - 4 and packet[4] == 1)
        validate(json.loads(packet[5:], object_pairs_hook=unique_keys), context)
    for case in vectors["reject"]:
        try:
            validate(frames[case["frame"]] | case.get("replace", {}), context | case.get("context", {}))
        except ValueError:
            continue
        raise AssertionError("negative direct vector accepted")
    print(f"PASS: {len(frames)} direct frames and {len(vectors['reject'])} negative cases")


if __name__ == "__main__":
    main()
