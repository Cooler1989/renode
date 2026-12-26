"""Robot library: the thermostat end of an OpenTherm link, `boiler-host --link thermostat` of rust_ot_wio on this machine."""
import os
import pathlib
import socket
import subprocess
import threading
import time

# as in tools/wio_terminal/build_rust_firmware.sh
KEY = bytes(range(1, 33)).hex()


class ot_link_peer:
    ROBOT_LIBRARY_SCOPE = "SUITE"

    def __init__(self):
        self.process = None
        self.lines = []

    def start_thermostat_end(self, program, wish, key=KEY, port=0):
        """A simulated thermostat that wants `wish` C and waits for the boiler end to call; returns its port."""
        port = int(port)
        if not port:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as free:
                free.bind(("127.0.0.1", 0))
                port = free.getsockname()[1]
        self.lines = []
        self.process = subprocess.Popen([program, "--link", "thermostat", "--listen", str(port), "thermostat=generic"],
                                        env={**os.environ, "OT_LINK_KEY": key}, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.STDOUT, text=True, bufsize=1)
        threading.Thread(target=self._read, args=(self.process, self.lines), daemon=True).start()
        self.type_at_thermostat_end(f"thermostat {wish}")
        return port

    @staticmethod
    def _read(process, lines):
        for line in process.stdout:
            lines.append(line.rstrip())

    def type_at_thermostat_end(self, line):
        self.process.stdin.write(line + "\n")
        self.process.stdin.flush()

    def thermostat_end_said(self, *parts, since=0):
        return any(all(part in line for part in parts) for line in self.lines[int(since):])

    def lines_of_thermostat_end(self):
        return len(self.lines)

    def get_thermostat_end_output(self):
        return "\n".join(self.lines)

    def stop_thermostat_end(self):
        if self.process:
            self.process.kill()
            self.process.wait()
            self.process = None
