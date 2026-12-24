"""Calls to the emulated Wi-Fi coprocessor (platforms/cpus/atsamd5x/RTL8720_ERPC.cs) as its firmware driver makes them, without a CPU:
requests go to the model, answers are read from the SERCOM it is connected to. And TCP and UDP peers on this machine.

The formats are those of Seeed's generated client, rpc_wifi_api_client.cpp."""

import re
import select
import socket
import struct

from robot.api.deco import keyword
from robot.libraries.BuiltIn import BuiltIn

SYSTEM, WIFI, TCPIP, LWIP = 1, 14, 15, 16
DATA, INTFLAG = 0x28, 0x18


def crc16(data):
    crc = 0xEF4A
    for b in data:
        crc ^= b << 8
        for _ in range(8):
            crc = (crc << 1 ^ 0x1021 if crc & 0x8000 else crc << 1) & 0xFFFF
    return crc


def binary(data):
    return struct.pack("<I", len(data)) + data


def sockaddr(ip, port):
    return struct.pack(">BBH4s8x", 16, 2, int(port), socket.inet_aton(ip))


class erpc:
    ROBOT_LIBRARY_SCOPE = "TEST"

    def __init__(self, radio="sysbus.sercom0.rtl8720", sercom=0x40003000):
        self.radio, self.sercom, self.sequence = radio, sercom, 0
        self.peers = {}

    def _do(self, command):
        return BuiltIn().run_keyword("Execute Command", command).strip()

    # ---- frames ----

    @keyword
    def send_request(self, service, request, arguments=b"", damaged=False):
        self.sequence += 1
        message = struct.pack("<BBBBI", 0, int(request), int(service), 1, self.sequence) + arguments
        frame = struct.pack("<HH", len(message), crc16(message) ^ bool(damaged)) + message
        for i in range(0, len(frame), 32):
            self._do("; ".join(f"{self.radio} WriteChar {b}" for b in frame[i:i + 32]))

    @keyword
    def read_reply(self):
        """Results of the next reply that has arrived: bytes, None if there is none, "damaged"."""
        def read(n):
            return bytes(int(x, 16) for x in self._do("; ".join([f"sysbus ReadByte {self.sercom + DATA:#x}"] * n)).split())

        if not int(self._do(f"sysbus ReadByte {self.sercom + INTFLAG:#x}"), 0) & 4:
            return None
        header = read(4)
        length, crc = struct.unpack("<HH", header)
        message = read(length)
        if crc16(message) != crc:
            return "damaged"
        assert message[0] == 2, message
        self.answered = struct.unpack_from("<I", message, 4)[0]
        return message[8:]

    @keyword
    def call(self, service, request, arguments=b""):
        self.send_request(service, request, arguments)
        for _ in range(50):
            self._do('emulation RunFor "0.002"')
            reply = self.read_reply()
            if reply is not None:
                assert reply == "damaged" or self.answered == self.sequence, "the reply to another request"
                return reply
        raise AssertionError(f"no reply to {service}/{request}")

    def _status(self, service, request, arguments=b""):
        return struct.unpack("<i", self.call(service, request, arguments)[-4:])[0]

    # ---- calls ----

    @keyword
    def version(self):
        return self.call(SYSTEM, 1)[4:].decode()

    @keyword
    def join(self, ssid="RENODE-AP", password="renode-password"):
        assert self._status(WIFI, 27, struct.pack("<I", 1)) >= 0
        status = self._status(WIFI, 1, binary(ssid.encode()) + b"\0" + binary(password.encode()) + bytes(12))
        return status or self._status(TCPIP, 13, bytes(4))

    @keyword
    def signal_strength(self):
        return struct.unpack("<ii", self.call(WIFI, 19))

    @keyword
    def last_error(self):
        return self._status(WIFI, 49)

    @keyword
    def set_host_name(self, name):
        return self._status(TCPIP, 15, bytes(4) + binary(name.encode()))

    @keyword
    def get_host_name(self):
        return self.call(TCPIP, 16, bytes(4))[4:-4].decode()

    @keyword
    def open_socket(self, kind="tcp"):
        return self._status(LWIP, 18, struct.pack("<iii", 2, 1 if kind == "tcp" else 2, 0))

    @keyword
    def bind(self, s, port):
        return self._status(LWIP, 2, struct.pack("<i", s) + binary(sockaddr("0.0.0.0", port)) + struct.pack("<I", 16))

    @keyword
    def listen_on(self, port, blocking=False):
        s = self.open_socket()
        assert self.bind(s, port) == 0 and self._status(LWIP, 10, struct.pack("<ii", s, 2)) == 0, self.errno()
        if not blocking:
            self.set_non_blocking(s)
        return s

    @keyword
    def set_non_blocking(self, s, value=1):
        assert self._status(LWIP, 23, struct.pack("<iii", s, 4, int(value))) == 0

    def _accept(self, s):
        return struct.pack("<i", s) + binary(bytes(16)) + struct.pack("<I", 16)

    @keyword
    def accept(self, s):
        return self._status(LWIP, 1, self._accept(s))

    @keyword
    def request_accept(self, s):
        self.send_request(LWIP, 1, self._accept(s))

    def _name(self, request, s):
        reply = self.call(LWIP, request, struct.pack("<iI", s, 16))
        length, _, family, port, ip = struct.unpack_from("<IBB2s4s", reply)
        assert length == 16 and len(reply) == 28 and family == 2, reply
        return f"{socket.inet_ntoa(ip)}:{int.from_bytes(port, 'big')}", struct.unpack("<i", reply[-4:])[0]

    @keyword
    def peer_name(self, s):
        return self._name(4, s)

    @keyword
    def socket_name(self, s):
        return self._name(5, s)

    @keyword
    def receive(self, s, length=256, flags=8, timeout=0):
        """Data, or the status if it is not positive."""
        return self._data(self.call(LWIP, 12, struct.pack("<iIiI", s, int(length), int(flags), int(timeout))))

    @keyword
    def request_receive(self, s, timeout=0):
        self.send_request(LWIP, 12, struct.pack("<iIiI", s, 256, 0, int(timeout)))

    @staticmethod
    def _data(reply):
        length, status = struct.unpack("<I", reply[:4])[0], struct.unpack("<i", reply[-4:])[0]
        assert length == max(status, 0), reply
        return reply[4:4 + length] if status > 0 else status

    @keyword
    def receive_from(self, s):
        reply = self.call(LWIP, 14, struct.pack("<iIiII", s, 256, 8, 16, 0))
        length = struct.unpack("<I", reply[:4])[0]
        port, ip = struct.unpack_from("2s4s", reply, 4 + length + 4 + 2)
        return reply[4:4 + length], socket.inet_ntoa(ip), int.from_bytes(port, "big")

    @keyword
    def send(self, s, data, flags=0):
        return self._status(LWIP, 15, struct.pack("<i", s) + binary(self._bytes(data)) + struct.pack("<i", flags))

    @keyword
    def send_to(self, s, data, ip, port):
        return self._status(LWIP, 17, struct.pack("<i", s) + binary(self._bytes(data)) + bytes(4) + binary(sockaddr(ip, port)) + struct.pack("<I", 16))

    @keyword
    def available(self, s):
        return self._status(LWIP, 11, struct.pack("<i", s))

    @keyword
    def shut_down(self, s, how=1):
        return self._status(LWIP, 3, struct.pack("<ii", s, int(how)))

    @keyword
    def set_option(self, s, level, option, value):
        return self._status(LWIP, 7, struct.pack("<iii", s, level, option) + binary(struct.pack("<i", value)) + struct.pack("<I", 4))

    @keyword
    def close_socket(self, s):
        return self._status(LWIP, 8, struct.pack("<i", s))

    @keyword
    def errno(self):
        return self._status(LWIP, 24)

    @staticmethod
    def _bytes(data):
        return data if isinstance(data, bytes) else data.encode()

    # ---- peers on this machine ----

    @keyword
    def host_port(self, port):
        return int(self._do(f"{self.radio} HostPort {port}"), 0)

    @keyword
    def connect_peer(self, port, source="127.0.0.1", address="127.0.0.1"):
        peer = socket.create_connection((address, int(port)), timeout=5, source_address=(source, 0))
        self.peers[peer.fileno()] = peer
        return peer

    @keyword
    def udp_peer(self, source="127.0.0.1"):
        peer = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        peer.bind((source, 0))
        peer.settimeout(5)
        self.peers[peer.fileno()] = peer
        return peer

    @keyword
    def peer_port(self, peer):
        return peer.getsockname()[1]

    @keyword
    def peer_sends(self, peer, data, port=None):
        data = self._bytes(data)
        peer.sendto(data, ("127.0.0.1", int(port))) if port else peer.sendall(data)

    @keyword
    def peer_receives(self, peer, length=256):
        """Data, "" at the end of the connection, "reset"."""
        try:
            return peer.recv(int(length)).decode()
        except ConnectionResetError:
            return "reset"

    @keyword
    def close_peer(self, peer):
        self.peers.pop(peer.fileno(), None)
        peer.close()

    @keyword
    def close_all_peers(self):
        for peer in self.peers.values():
            peer.close()
        self.peers.clear()

    @keyword
    def keep_alive_timer(self, port):
        """What this machine's kernel has for the connection that the model has on that port."""
        import subprocess
        out = subprocess.run(["ss", "-tnoH", "state", "established", f"( sport = :{port} )"], capture_output=True, text=True, check=True).stdout
        found = re.search(r"timer:\((\w+),([\w.]+),", out)
        return found.groups() if found else None

    # ---- the echo server of rust_ot_wio ----

    @keyword
    def echo(self, peer, data, seconds=3):
        """Send, and let the emulation run until as much has come back."""
        data, back = self._bytes(data), b""
        peer.sendall(data)
        for _ in range(int(float(seconds) / 0.02)):
            self._do('emulation RunFor "0.02"')
            while select.select([peer], [], [], 0)[0]:
                part = peer.recv(4096)
                assert part, "the connection has ended"
                back += part
            if len(back) >= len(data):
                break
        assert back == data, f"{len(back)} of {len(data)} bytes came back, or they are others"
