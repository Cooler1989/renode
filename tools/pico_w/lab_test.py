#!/usr/bin/env python3
"""Runs inside the container that lab.sh starts: a bridge with TAPs, dnsmasq as DHCP server, emulated probes on it, and the real `egs`
and other programs as their users. Not to be run anywhere else: it configures network interfaces."""
import glob
import os
import re
import shutil
import signal
import socket
import statistics
import subprocess
import sys
import threading
import time
import traceback

ROOT, EGS, LAB = os.environ["ROOT"], os.environ["EGS"], "/lab"  # /lab is a folder of this container's own
BUILD, TOOLS = f"{ROOT}/output/pico_w", f"{ROOT}/tools/pico_w"
PROBE_ELF = f"{BUILD}/egs-probe.elf"
ROUTER = "10.3.0.1"


def run(*command, check=True, timeout=60, **options):
    done = subprocess.run([str(c) for c in command], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=timeout, **options)
    if check and done.returncode:
        raise AssertionError(f"{' '.join(map(str, command))}: exit {done.returncode}\n{done.stdout}")
    return done.stdout


def until(what, condition, timeout):
    """Wait for a true result and return it"""
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        result = condition()
        if result:
            return result
        time.sleep(0.1)
    raise AssertionError(f"not within {timeout} s: {what}")


def speed(failed=True):
    """After a failure: were the probes wrong, or was this computer too slow for them?"""
    text = f"load of this computer: {os.getloadavg()[0]:.0f} on {os.cpu_count()} processors\n"
    for probe in Probe.running:
        try:
            virtual, real = map(float, probe.say("time").split())
            text += f"{probe.name}: {virtual:.1f} s emulated in {real:.1f} s{', TOO SLOW: repeat it' if failed and virtual < 0.9 * real else ''}\n"
        except (OSError, AssertionError, ValueError):
            pass
    return text


class Network:
    def __init__(self, taps):
        # The only interface of a container without a network is lo. Anything else, and this is the wrong place.
        assert os.listdir("/sys/class/net") == ["lo"] and os.path.exists("/.dockerenv"), "only in the container of lab.sh"
        run("ip", "link", "set", "lo", "up")
        run("ip", "link", "add", "br0", "type", "bridge", "forward_delay", "0")
        run("ip", "addr", "add", f"{ROUTER}/24", "dev", "br0")
        run("ip", "link", "set", "br0", "up")
        for i in range(1, taps + 1):
            run("ip", "tuntap", "add", "dev", f"tap{i}", "mode", "tap")
            run("ip", "link", "set", f"tap{i}", "master", "br0", "up")
        self.leases = "/tmp/leases"
        self.dns = subprocess.Popen(
            ["dnsmasq", "--keep-in-foreground", "--conf-file=/dev/null", "--user=root", "--interface=br0", "--bind-interfaces", "--port=0",
             "--no-ping", "--dhcp-range=10.3.0.100,10.3.0.150,2m", "--dhcp-authoritative", f"--dhcp-leasefile={self.leases}", "--log-dhcp"],
            stdout=open(f"{LAB}/dnsmasq.log", "w"), stderr=subprocess.STDOUT)

    def lease(self, name):
        """From the DHCP server's list: when it ends, and the address. By the probe's name, as it told the server"""
        try:
            for line in open(self.leases):
                end, _, address, host, _ = line.split()
                if host == name:
                    return end, address
        except (OSError, ValueError):
            pass
        return None


class Probe:
    running = []

    def __init__(self, network, number=1, settings=(), extra=(), firmware=PROBE_ELF):
        self.network, self.number, self.name = network, number, f"sim-{number}"
        self.serial = f"E66000000000000{number}"
        self.out = f"{LAB}/{self.name}"
        shutil.rmtree(self.out, ignore_errors=True)
        os.makedirs(self.out)
        self.flash = f"/tmp/{self.name}.bin"
        run(f"{BUILD}/egs-make-settings", "-o", "/tmp/settings.bin", "--name", self.name, "--ssid", "lab", "--password", "secret123", *settings)
        run("python3", f"{TOOLS}/make_flash.py", "-o", self.flash, f"{BUILD}/egs-boot.elf", firmware, "/tmp/settings.bin@0x1FF000")
        self.control = f"/tmp/{self.name}.sock"
        self.extra = extra
        # Of the last probe with this name. Whoever asks that address before this probe has joined fills the queue of its
        # Wi-Fi driver with packets that all arrive at once, and the DHCP server's answer is lost.
        self.old_lease = network.lease(self.name)
        self.start()

    def start(self):
        self.process = subprocess.Popen(
            [f"{TOOLS}/launcher", "--name", self.name, "--tap", f"tap{self.number}", "--mac", f"02:e6:05:00:00:0{self.number}",
             "--serial", self.serial, "--flash", self.flash, "--control", self.control, "--out", self.out, "--ssid", "lab",
             "--password", "secret123", "--capture", f"{self.out}/net.pcap", *self.extra],
            stdout=subprocess.PIPE, stderr=open(f"{self.out}/launcher.log", "w"), text=True)
        line = self.process.stdout.readline().strip()
        assert line == "READY", f"the launcher said {line!r}: {open(f'{self.out}/launcher.log').read()}"
        self.began = time.monotonic()
        Probe.running.append(self)

    def join(self, timeout=20):
        def new():
            lease = self.network.lease(self.name)
            return lease if lease != self.old_lease else None

        self.old_lease = until(f"lease for {self.name}", new, timeout)
        self.address = self.old_lease[1]
        until(f"answer of {self.name}", self.discover, 5)
        return self.address

    def say(self, command):
        with socket.socket(socket.AF_UNIX) as s:
            s.settimeout(30)
            s.connect(self.control)
            s.sendall(command.encode() + b"\n")
            answer = s.makefile().readline().strip()
        assert answer.startswith("ok"), f"{command}: {answer}"
        return answer[2:].strip()

    def discover(self, timeout=0.5):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.settimeout(timeout)
            s.sendto(b"EGS?", (self.address, 4440))
            try:
                return s.recv(500).decode()
            except OSError:
                return None

    def egs(self, *arguments, **options):
        return run(EGS, *arguments, "--probe", self.address, **options)

    def log(self):
        with open(f"{self.out}/log.rtt", "rb") as f:
            return run("/tools/defmt-print", "-e", PROBE_ELF, stdin=f)

    def end(self):
        Probe.running.remove(self)
        self.process.terminate()
        started = time.monotonic()
        self.process.wait(10)
        return time.monotonic() - started


# ---- Tests: each gets the network, and starts its own probes

def test_network(network):
    """A lease under the probe's name, discovery, egs info, UART and log over TCP"""
    probe = Probe(network)
    probe.join()
    print(f"  lease after {time.monotonic() - probe.began:.1f} s")
    assert probe.discover().startswith("EGS1 name=sim-1 "), probe.discover()
    # Not with ping: this firmware does not answer it (its network stack is built without that)
    times = []
    for _ in range(50):
        asked = time.monotonic()
        assert probe.discover(), "no answer"
        times.append(1000 * (time.monotonic() - asked))
    print(f"  answer after {statistics.median(times):.1f} ms, longest {max(times):.1f} ms")
    assert statistics.median(times) < 20

    info = probe.egs("info", check=False)
    assert probe.serial in info, info
    uart = socket.create_connection((probe.address, 4442), timeout=5)
    uart.sendall(b"to the target\r\n")
    until("text at the target", lambda: "to the target" in open(f"{probe.out}/uart1.txt").read(), 5)
    probe.say("uart hello from the target")
    assert uart.recv(200).startswith(b"hello"), "no text from the target"
    uart.close()

    # The probe's own log, over TCP: decoded by egs with the ELF
    log = subprocess.Popen([EGS, "log", "--elf", PROBE_ELF, "--probe", probe.address], stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    time.sleep(3)
    log.terminate()
    text = log.stdout.read().decode()
    assert "DAP engine ready" in text, text
    assert probe.end() < 5


def test_autobaud(network):
    """The probe finds the target's baud rate by timing its pin"""
    probe = Probe(network)
    probe.join()
    stop = threading.Event()

    def talk():
        while not stop.is_set():
            probe.say("uart The quick brown fox jumps over the lazy dog 0123456789")
            time.sleep(0.05)

    for baud in (57600, 230400):
        probe.say(f"uart-rate {baud}")
        stop.clear()
        talker = threading.Thread(target=talk)
        talker.start()
        try:
            answer = probe.egs("cmd", "uart-baud", "auto", timeout=40)
        finally:
            stop.set()
            talker.join()
        print(f"  {baud}: {answer.strip().splitlines()[-1]}")
        found = [int(n) for n in re.findall(r"\b(\d{4,7})\b", answer)]
        assert any(abs(n - baud) < baud * 0.01 for n in found), answer
    probe.end()


def test_power(network):
    """Power off is silence at once; after it a new lease, the settings changed over the network, and no old log"""
    probe = Probe(network)
    probe.join()
    # `egs cmd name` may lose the connection although it worked: known, see S1 in the firmware's plan
    probe.egs("cmd", "name", "renamed-1", check=False)
    until("new name in the answer", lambda: "name=renamed-1 " in (probe.discover() or ""), 15)
    probe.say("power off")
    assert probe.discover() is None and "0 received" in run("ping", "-c", "2", "-W", "1", probe.address, check=False)
    os.truncate(network.leases, 0)
    probe.say("power on")
    began = time.monotonic()
    until("answer after power on", lambda: "name=renamed-1 " in (probe.discover() or ""), 20)
    print(f"  back after {time.monotonic() - began:.1f} s")
    log = probe.log()
    assert log.count("starting after: power-on") == 2 and log.count("log: begins here") == 2, log
    # And with a new process, from the file
    probe.end()
    probe.start()
    until("answer after a new start", lambda: "name=renamed-1 " in (probe.discover() or ""), 25)
    probe.end()


def test_radio(network):
    """Link lost and back; a hung Wi-Fi chip is power-cycled, without a restart of the probe"""
    probe = Probe(network)
    probe.join()
    probe.say("link down")
    until("silence", lambda: probe.discover() is None, 5)
    probe.say("link up")
    until("answer after link up", probe.discover, 20)
    probe.say("radio hang")
    until("silence", lambda: probe.discover() is None, 5)
    began = time.monotonic()
    until("answer after the hang", probe.discover, 30)
    print(f"  back {time.monotonic() - began:.1f} s after the hang")
    log = probe.log()
    assert "the chip stopped answering: power-cycling it" in log and log.count("egs-probe starting after") == 1, log
    probe.say("rssi -81")
    until("signal strength", lambda: "-81" in probe.egs("cmd", "net-status", check=False), 10)
    probe.end()


def test_hung_core(network):
    """Core 1 hangs: the watchdog restarts the probe, and it is back on the network"""
    probe = Probe(network)
    probe.join()
    hook = next(line.split()[0] for line in run("nm", PROBE_ELF).splitlines() if line.endswith(" EGS_HANG_CORE1"))
    probe.say(f"poke 0x{hook} 1")
    until("silence", lambda: probe.discover() is None, 25)
    until("answer after the restart", probe.discover, 20)
    assert "starting after: the watchdog: it had hung" in probe.log()
    probe.end()


def test_update(network):
    """A signed firmware update over the network: confirmed, it stays"""
    os.makedirs("/tmp/config/egs", exist_ok=True)
    # A key of our own, made here and gone with the container
    run("openssl", "genpkey", "-algorithm", "ed25519", "-outform", "DER", "-out", "/tmp/key.der")
    seed = open("/tmp/key.der", "rb").read()[-32:]
    run("openssl", "pkey", "-inform", "DER", "-in", "/tmp/key.der", "-pubout", "-outform", "DER", "-out", "/tmp/public.der")
    public = open("/tmp/public.der", "rb").read()[-32:]
    write_key("/tmp/config/egs/update.key", seed)
    probe = Probe(network, settings=("--update-key", public.hex()))
    probe.join()
    environment = dict(os.environ, XDG_CONFIG_HOME="/tmp/config")
    began = time.monotonic()
    answer = probe.egs("firmware", "update", PROBE_ELF, env=environment, timeout=170)
    print(f"  {time.monotonic() - began:.0f} s: {answer.strip().splitlines()[-1]}")
    status = probe.egs("firmware", "status", env=environment)
    assert "confirmed" in status.lower(), status
    log = probe.log()
    assert "new firmware, on trial" in log and "firmware confirmed" in log, log
    probe.end()


CHIP = ("--chip", "ATSAMD51P19A")
TARGET_ELF = f"{BUILD}/target.elf"


def test_target(network):
    """egs with an emulated Wio Terminal behind the probe: identify, flash and verify, run with RTT output"""
    probe = Probe(network, extra=("--target", "wio"))
    probe.join()
    info = probe.egs("info")
    print("  " + "\n  ".join(info.strip().splitlines()))
    assert "0x2ba01477" in info and "0x410fc241" in info, info
    began = time.monotonic()
    answer = probe.egs("flash", *CHIP, "--verify", TARGET_ELF, timeout=100)
    print(f"  flashed in {time.monotonic() - began:.1f} s: {answer.strip().splitlines()[-1]}")
    # The vectors, as they are in the program
    with open("/tmp/target.bin", "wb"):
        run("objcopy", "-I", "elf32-little", "-O", "binary", TARGET_ELF, "/tmp/target.bin")
    dump = probe.egs("read", *CHIP, "0x0", "16")
    words = re.findall(r"\b[0-9a-f]{8}\b", dump.split(":", 1)[-1])[:4]
    assert b"".join(int(w, 16).to_bytes(4, "little") for w in words) == open("/tmp/target.bin", "rb").read(16), dump

    began = time.monotonic()
    running = subprocess.Popen([EGS, "run", *CHIP, "--probe", probe.address, TARGET_ELF], stdout=open("/tmp/run.txt", "w"),
                               stderr=subprocess.STDOUT, start_new_session=True)
    try:
        until("RTT output", lambda: "target: tick 20\n" in open("/tmp/run.txt").read(), 60)
    except AssertionError as e:
        raise AssertionError(f"{e}\n{open('/tmp/run.txt').read()[-1500:]}")
    finally:
        running.send_signal(signal.SIGINT)
        running.wait(10)
    print(f"  run: RTT output after {time.monotonic() - began:.1f} s")
    ticks = [int(n) for n in re.findall(r"target: tick (\d+)", open("/tmp/run.txt").read())]
    assert ticks == list(range(ticks[0], ticks[0] + len(ticks))), ticks
    assert probe.log().count("egs-probe starting after") == 1
    print("  " + speed(failed=False).strip().replace("\n", "\n  "))
    probe.end()


def test_target_gdb(network):
    """GDB through the probe: breakpoint, backtrace, registers, step, continue, floating point, reset"""
    probe = Probe(network, extra=("--target", "wio"))
    probe.join()
    probe.egs("flash", *CHIP, TARGET_ELF, timeout=100)
    server = subprocess.Popen([EGS, "gdb", *CHIP, "--probe", probe.address], stdout=open("/tmp/server.txt", "w"), stderr=subprocess.STDOUT,
                              start_new_session=True)
    until("GDB server", lambda: "3333" in open("/tmp/server.txt").read(), 20)
    commands = ["target extended-remote :3333", "monitor reset halt", "print/x $pc", "break tick", "continue", "print n", "continue",
                "print n", "backtrace", "finish", "print counter", "stepi", "stepi", "info registers pc", "print third",
                "delete", "tbreak tick if n == 9", "continue", "print n", "detach"]
    try:
        out = run("gdb-multiarch", "-q", "-batch", *sum((["-ex", c] for c in ["set pagination off", *commands]), []), TARGET_ELF, timeout=90,
                  check=False)
    finally:
        server.send_signal(signal.SIGINT)
        server.wait(10)
    open(f"{probe.out}/gdb.txt", "w").write(out + "\n---- server\n" + open("/tmp/server.txt").read())
    out = out.replace("n@entry=", "")
    # Without the lowest bit, which only says that it is Thumb code
    vector = next(int(line.split()[0], 16) for line in run("nm", TARGET_ELF).splitlines() if line.endswith(" reset")) & ~1
    for expected in (f"$1 = {vector:#x}", "Breakpoint 1, tick (n=1)", "$2 = 1", "Breakpoint 1, tick (n=2)", "$3 = 2", "in main ()",
                     "Value returned is $4 = 7", "$5 = 2", "$6 = 0.333333343", "tick (n=9)", "$7 = 9"):
        assert expected in out, f"no {expected!r} in\n{out}"
    print("  " + speed(failed=False).strip().replace("\n", "\n  "))
    probe.end()


def write_key(path, seed):
    with open(os.open(path, os.O_CREAT | os.O_WRONLY, 0o600), "w") as f:
        f.write(seed.hex() + "\n")


def test_refusal(network):
    """No TAP, no probe"""
    out = subprocess.run([f"{TOOLS}/launcher", "--name", "x", "--tap", "tap9", "--mac", "02:e6:05:00:00:09", "--serial", "E660000000000009",
                          "--flash", "/dev/null", "--control", "/tmp/x.sock", "--out", "/tmp/x"], capture_output=True, text=True)
    assert out.returncode == 1 and "tap9" not in os.listdir("/sys/class/net")


def soak(network, minutes):
    """Two probes at the same time: both answer, and virtual time keeps to real time"""
    probes = [Probe(network, n) for n in (1, 2)]
    for probe in probes:
        probe.join()
    # After the start: loading the Wi-Fi chip's firmware holds virtual time up for a moment
    time.sleep(5)
    last = [tuple(map(float, p.say("time").split())) for p in probes]
    lost, asked, worst = 0, 0, [1.0, 1.0]
    for _ in range(int(minutes * 6)):
        end = time.monotonic() + 10
        while time.monotonic() < end:
            for probe in probes:
                asked += 1
                lost += probe.discover() is None
            time.sleep(0.2)
        for i, probe in enumerate(probes):
            now = tuple(map(float, probe.say("time").split()))
            rate = (now[0] - last[i][0]) / (now[1] - last[i][1])
            last[i] = now
            if abs(rate - 1) > abs(worst[i] - 1):
                worst[i] = rate
    print(f"  {asked} questions, {lost} without an answer; speed at worst {worst[0]:.3f} and {worst[1]:.3f} of real time, over 10 s each")
    for probe in probes:
        assert probe.log().count("egs-probe starting after") == 1, probe.log()
        probe.end()
    assert lost <= asked / 100 and all(0.95 <= r <= 1.05 for r in worst)


def shell(network):
    probe = Probe(network, extra=("--target", "dummy"))
    probe.join()
    print(f"sim-1 is at {probe.address}. Try: egs info --probe {probe.address}\n"
          f"Control: echo 'link down' | nc -NU {probe.control}     Logs: {probe.out}")
    os.makedirs("/tmp/bin", exist_ok=True)
    os.symlink(EGS, "/tmp/bin/egs")
    subprocess.run(["bash"], env=dict(os.environ, PATH=f"/tmp/bin:{os.environ['PATH']}"))
    probe.end()


def main():
    # Ends the probes, too, and gives the files to their owner
    signal.signal(signal.SIGTERM, lambda *_: sys.exit("stopped"))
    mode, names = sys.argv[1], sys.argv[2:]
    tests = {name[5:]: f for name, f in globals().items() if name.startswith("test_")}
    network = Network(2)
    failed = []
    try:
        if mode == "shell":
            shell(network)
        elif mode == "soak":
            try:
                soak(network, float(names[0]) if names else 10)
            except Exception:
                print(speed(), flush=True)
                raise
        else:
            unknown = set(names) - set(tests)
            assert mode == "test" and not unknown, f"unknown: {unknown or mode}; there are {', '.join(tests)}"
            for name in names or tests:
                print(f"{name}: {tests[name].__doc__}", flush=True)
                began = time.monotonic()
                open(network.leases, "a").close()
                try:
                    tests[name](network)
                    print(f"  passed, {time.monotonic() - began:.0f} s", flush=True)
                except Exception:
                    failed.append(name)
                    print(f"  FAILED\n{traceback.format_exc()}{speed()}", flush=True)
                    Probe.running.clear()
                    subprocess.run(["pkill", "-TERM", "-f", "pico_w/launcher"])
                    time.sleep(5)
    finally:
        subprocess.run(["chown", "-R", os.environ["OWNER"], *glob.glob(f"{LAB}/*")])
    if failed:
        sys.exit(f"failed: {', '.join(failed)}")
    print("all passed")


if __name__ == "__main__":
    main()
