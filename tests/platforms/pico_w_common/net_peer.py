"""Robot library: the other side of the probe's network, frame by frame, without any real network. It reads what the probe has sent
from the capture of the Wi-Fi model, and builds the answers of a DHCP server and of one neighbour."""
import struct

SERVER_MAC = bytes.fromhex("0250450000fe")


def _ip(text):
    return bytes(int(x) for x in text.split("."))


def _checksum(data):
    data += b"\0" * (len(data) % 2)
    total = sum(struct.unpack(f">{len(data) // 2}H", data))
    while total >> 16:
        total = (total & 0xFFFF) + (total >> 16)
    return ~total & 0xFFFF


def read_capture(path):
    """[(seconds, frame)]"""
    with open(path, "rb") as f:
        data = f.read()
    frames, at = [], 24
    while at + 16 <= len(data):
        seconds, micros, length, _ = struct.unpack_from("<4I", data, at)
        frames.append((seconds + micros / 1e6, data[at + 16:at + 16 + length]))
        at += 16 + length
    return frames


def _udp(frame):
    """(source port, destination port, payload) of an IPv4 UDP frame, or None"""
    if frame[12:14] != b"\x08\x00" or frame[23] != 17:
        return None
    start = 14 + 4 * (frame[14] & 0xF)
    source, destination, length = struct.unpack_from(">3H", frame, start)
    return source, destination, frame[start + 8:start + length]


def _udp_frame(to_mac, source, destination, payload):
    (from_ip, from_port), (to_ip, to_port) = source, destination
    udp = struct.pack(">4H", from_port, to_port, 8 + len(payload), 0) + payload
    pseudo = _ip(from_ip) + _ip(to_ip) + struct.pack(">2H", 17, len(udp))
    udp = udp[:6] + struct.pack(">H", _checksum(pseudo + udp) or 0xFFFF) + udp[8:]
    header = struct.pack(">BBHHHBBH", 0x45, 0, 20 + len(udp), 1, 0, 64, 17, 0) + _ip(from_ip) + _ip(to_ip)
    header = header[:10] + struct.pack(">H", _checksum(header)) + header[12:]
    return to_mac + SERVER_MAC + b"\x08\x00" + header + udp


def last_dhcp_message(path):
    """The probe's last DHCP message: {"type": 1, "name": "...", "mac": "...", "xid": ..., "options": {...}}"""
    found = None
    for time, frame in read_capture(path):
        udp = _udp(frame)
        if not udp or udp[1] != 67:
            continue
        body = udp[2]
        options, at = {}, 240
        while body[at] != 255:
            if body[at]:
                options[body[at]] = body[at + 2:at + 2 + body[at + 1]]
                at += 1 + body[at + 1]
            at += 1
        found = {"time": time, "type": options[53][0], "name": options.get(12, b"").decode(), "xid": body[4:8].hex(),
                 "mac": body[28:34].hex(":"), "destination": frame[:6].hex(":"), "source": frame[6:12].hex(":")}
    assert found, "the probe has not sent any DHCP message"
    return found


def dhcp_answer(message, address, router="10.3.0.1"):
    """An OFFER to a DISCOVER, an ACK to a REQUEST, as hex for `Send Frame`"""
    mac = bytes.fromhex(message["mac"].replace(":", ""))
    body = struct.pack(">4BIHH", 2, 1, 6, 0, int(message["xid"], 16), 0, 0) + bytes(4) + _ip(address) + _ip(router) + bytes(4)
    body += mac + bytes(10 + 64 + 128) + bytes.fromhex("63825363")
    body += bytes([53, 1, 2 if message["type"] == 1 else 5, 54, 4]) + _ip(router) + bytes([51, 4]) + struct.pack(">I", 3600)
    body += bytes([1, 4, 255, 255, 255, 0, 3, 4]) + _ip(router) + b"\xff"
    return _udp_frame(b"\xff" * 6, (router, 67), ("255.255.255.255", 68), body).hex()


def arp_answer(path, address="10.3.0.1"):
    """The answer to the probe's last question for this address, or an empty string"""
    for _, frame in reversed(read_capture(path)):
        if frame[12:14] == b"\x08\x06" and frame[20:22] == b"\0\1" and frame[38:42] == _ip(address):
            sender = frame[22:32]
            return (sender[:6] + SERVER_MAC + bytes.fromhex("08060001080006040002") + SERVER_MAC + _ip(address) + sender + bytes(18)).hex()
    return ""


def udp_request(mac, probe, port, text, router="10.3.0.1"):
    to_mac = bytes.fromhex(mac.replace(":", ""))
    return _udp_frame(to_mac, (router, 50000), (probe, int(port)), text.encode()).hex()


def udp_answers(path, port):
    """What the probe has sent from this port to the neighbour's port 50000"""
    answers = []
    for _, frame in read_capture(path):
        udp = _udp(frame)
        if udp and udp[0] == int(port) and udp[1] == 50000:
            answers.append(udp[2].decode("utf-8", "replace"))
    return answers


def frames_sent_by(path, mac):
    return sum(1 for _, frame in read_capture(path) if frame[6:12].hex(":") == mac.lower())
