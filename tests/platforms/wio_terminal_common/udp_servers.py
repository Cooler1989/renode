"""Robot library: a time server and a log collector on UDP ports of 127.0.0.1, for the MQTT/network firmware test."""
import socket
import struct
import threading

NTP_UNIX_OFFSET = 2208988800


class udp_servers:
    ROBOT_LIBRARY_SCOPE = "SUITE"

    def __init__(self):
        self.sockets = []
        self.datagrams = []

    def _serve(self, handler):
        server = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        server.bind(("127.0.0.1", 0))
        self.sockets.append(server)

        def loop():
            while True:
                try:
                    data, sender = server.recvfrom(2048)
                    if sender[0] == "0.0.0.0" or not data:
                        return
                except OSError:
                    return
                handler(server, data, sender)

        threading.Thread(target=loop, daemon=True).start()
        return server.getsockname()[1]

    def start_time_server(self, unix_time):
        """Always answers with the same time; returns the port."""
        seconds = int(unix_time) + NTP_UNIX_OFFSET

        def answer(server, data, sender):
            if len(data) >= 48:
                # server mode, stratum 2; the originate timestamp is the client's transmit timestamp
                reply = struct.pack(">BBBb", 0x24, 2, 0, -20) + bytes(20) + data[40:48]
                reply += struct.pack(">II", seconds, 0) * 2
                server.sendto(reply, sender)

        return self._serve(answer)

    def start_log_collector(self):
        """Keeps what it receives for `Get Collected Log`; returns the port."""
        return self._serve(lambda server, data, sender: self.datagrams.append(data))

    def get_collected_log(self):
        return b"\n".join(self.datagrams).decode("utf-8", "replace")

    def stop_udp_servers(self):
        for server in self.sockets:
            server.close()
        self.sockets = []
        self.datagrams = []
