#!/usr/bin/env python3
"""Read-only discovery for a Colorlight 5A receiving card.

Sends the same discover frames Falcon Player uses for the 5A-75 family and
prints one JSON object. Nothing is written to the card.
"""

import argparse
import json
import socket
import struct
import sys
import time

DST = bytes([0x11, 0x22, 0x33, 0x44, 0x55, 0x66])
SRC = bytes([0x22, 0x22, 0x33, 0x44, 0x55, 0x66])
DISC_SIZE = 284
RESP_MIN = 1000


def discover_frame(index: int) -> bytes:
    frame = bytearray(DISC_SIZE)
    frame[0:6] = DST
    frame[6:12] = SRC
    frame[12] = 0x07
    frame[13] = 0x00
    frame[16] = index & 0xFF
    return bytes(frame)


def parse_reply(frame: bytes):
    if len(frame) < RESP_MIN:
        return None
    if frame[6:12] != DST:
        return None
    if frame[12] != 0x08:
        return None
    data = frame[13:]
    if len(data) < 86:
        return None
    family = data[0]
    major = data[2]
    minor = data[3]
    width = (data[21] << 8) | data[22]
    height = (data[23] << 8) | data[24]
    packets = struct.unpack(">I", data[38:42])[0]
    uptime_ms = struct.unpack(">I", data[46:50])[0]
    card_id = data[85]
    family_name = "5A" if family in (0x05, 0x5A) else f"0x{family:02X}"
    return {
        "index": card_id,
        "family": family_name,
        "familyByte": family,
        "firmware": f"{major}.{minor}",
        "width": width,
        "height": height,
        "packets": packets,
        "uptimeMs": uptime_ms,
        "replyBytes": len(frame),
        "looksLike5A75E": family in (0x05, 0x5A),
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--iface", required=True)
    parser.add_argument("--seconds", type=float, default=1.2)
    args = parser.parse_args()

    if not args.iface.replace("_", "").replace("-", "").replace(".", "").isalnum():
        print(json.dumps({"ok": False, "error": "Interface name is not valid."}))
        return 2

    try:
        sock = socket.socket(socket.AF_PACKET, socket.SOCK_RAW, socket.ntohs(0x0003))
    except PermissionError:
        print(json.dumps({
            "ok": False,
            "error": "Raw Ethernet needs administrator rights. Start discovery again with sudo.",
        }))
        return 1
    except OSError as exc:
        print(json.dumps({"ok": False, "error": str(exc)}))
        return 1

    sock.bind((args.iface, 0))
    sock.settimeout(0.2)

    found = {}
    deadline_setup = time.time()
    # Probe the first cards in the chain. A missing reply ends the scan.
    for index in range(8):
        frame = discover_frame(index)
        for _ in range(2):
            sock.send(frame)
        heard = False
        end = time.time() + (args.seconds if index == 0 else 0.4)
        while time.time() < end:
            try:
                packet = sock.recv(2048)
            except socket.timeout:
                continue
            parsed = parse_reply(packet)
            if not parsed:
                continue
            heard = True
            found[parsed["index"]] = parsed
        if not heard and index == 0:
            break
        if not heard:
            break

    sock.close()
    cards = [found[k] for k in sorted(found)]
    print(json.dumps({
        "ok": True,
        "iface": args.iface,
        "elapsedMs": int((time.time() - deadline_setup) * 1000),
        "cards": cards,
    }))
    return 0


if __name__ == "__main__":
    sys.exit(main())
