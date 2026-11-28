import socket
import socketserver
import subprocess
import sys
import threading
import time
from pathlib import Path
from tempfile import TemporaryDirectory


class Instrument:
    scenario = "HAWAII"
    rf = False
    gps = False
    modulation = False
    frequency = 1575420000
    power = -80
    started = 0
    rf_starts = 0
    queued_race_off = False
    panel_updates = False
    options = "409"
    lengths = {"KONA12H": "12:00:00", "KONA24H": "24:00:00", "KONA2H": "02:00:00",
               "HAWAII": "00:30:00", "NOPANEL": "00:30:00",
               "SLOW": "00:30:00", "POLL": "00:30:00", "RACE": "00:30:00"}

    def respond(self, command):
        if command == ":POW?" and self.scenario == "POLL" and self.rf and time.monotonic() - self.started > 2.5:
            time.sleep(5)
        queries = {
            "*IDN?": "Agilent Technologies,E4438C,MOCK,C.05.85",
            "*OPT?": self.options,
            ":OUTP?": int(self.rf),
            ":OUTP:MOD?": int(self.modulation),
            ":FREQ?": self.frequency,
            ":POW?": self.power,
            ":POW:OFFS?": 0,
            ":DISP:ANN:AMPL:UNIT?": "DBM",
            ":DISP:REM?": int(self.panel_updates),
            ":SOUR:RAD:MSGP?": int(self.gps),
            ":SOUR:RAD:MSGP:SCEN?": f'"{self.scenario}"',
            ":SOUR:RAD:MSGP:PMOD?": "RUN",
        }
        if command in queries:
            return str(queries[command])
        if command == ":SOUR:RAD:MSGP:SCEN:STAT?":
            if self.scenario == "BROKEN":
                return ""
            minutes, seconds = divmod(int(time.monotonic() - self.started), 60)
            return f"21-May-2007,01:00:00,00:{minutes:02}:{seconds:02},{self.lengths[self.scenario]},27,8"
        if command == ":DISP:REM ON":
            self.panel_updates = self.scenario != "BROKEN"
            return None
        if command.startswith(":POW "):
            assert command.endswith("DBM")
            level = float(command[5:-3])
            assert -136 <= level <= 10
            self.power = -92.325 if level == -92.34 else level
            return None
        if command == ":OUTP ON":
            assert self.gps and self.modulation and self.scenario != "BROKEN"
            assert time.monotonic() - self.started >= 1
            self.rf = True
            self.rf_starts += 1
        elif command == ":OUTP OFF":
            self.rf = False
        else:
            assert not self.rf
            if command == ":OUTP:MOD ON":
                self.modulation = True
            elif command.startswith(":FREQ "):
                self.frequency = int(command.split()[-1])
            elif command == ":SOUR:RAD:MSGP ON":
                self.gps = True
                self.started = time.monotonic()
            elif command == ":SOUR:RAD:MSGP OFF":
                self.gps = False
            elif command.startswith(":SOUR:RAD:MSGP:SCEN "):
                assert not self.gps
                self.scenario = command.split()[-1].strip('"')
                if self.scenario == "KONA12H":
                    time.sleep(9)
                elif self.scenario == "SLOW":
                    time.sleep(5)
            elif command == ":SOUR:RAD:MSGP:REST":
                self.started = time.monotonic()
            else:
                assert command == ":SOUR:RAD:MSGP:PMOD RUN"
        return None


class Scpi(socketserver.StreamRequestHandler):
    def delayed_reply(self, reply):
        try:
            self.wfile.write(reply.encode() + b"\n")
        except (ConnectionError, ValueError):
            pass

    def handle(self):
        wait_for_rf_readback = False
        pending_race_reply = False
        try:
            for line in self.rfile:
                command = line.decode().strip()
                instrument = self.server.instrument
                reply = instrument.respond(command)
                if command == ":OUTP ON" and instrument.scenario == "RACE":
                    wait_for_rf_readback = True
                if command == ":OUTP?" and wait_for_rf_readback:
                    wait_for_rf_readback = False
                    pending_race_reply = True
                    threading.Timer(1, self.delayed_reply, (reply,)).start()
                    continue
                if command == ":OUTP OFF" and pending_race_reply:
                    instrument.queued_race_off = True
                if reply is not None:
                    self.wfile.write(reply.encode() + b"\n")
        except ConnectionError:
            return  # Stop can close the waiting startup or status socket.


class Ftp(socketserver.StreamRequestHandler):
    def reply(self, line):
        self.wfile.write(line.encode() + b"\r\n")

    def handle(self):
        self.reply("220 Mock FTP server")
        responses = {
            "USER ": "331 Password required", "PASS ": "230 Signed in",
            "CWD GPS": "250 Directory changed",
        }
        binary = False
        files = self.server.files
        with socket.create_server(("127.0.0.1", 0)) as listener:
            listener.settimeout(5)
            for line in self.rfile:
                command = line.decode().rstrip("\r\n")
                verb, _, name = command.partition(" ")
                if verb == "TYPE":
                    assert name in ("A", "I")
                    binary = name == "I"
                    self.reply("200 OK")
                elif command == "PASV":
                    high, low = divmod(listener.getsockname()[1], 256)
                    self.reply(f"227 Passive mode (127,0,0,1,{high},{low})")
                elif verb in ("LIST", "STOR", "RETR"):
                    assert binary == (verb != "LIST")
                    if verb == "RETR" and name not in files:
                        self.reply("550 File not found")
                        continue
                    self.reply("150 Starting")
                    data, _ = listener.accept()
                    with data, data.makefile("rb") as stream:
                        if verb == "LIST":
                            data.sendall(b"total 1\r\n11-19-26  08:12AM       <DIR>          directory\r\n")
                            for filename, contents in files.items():
                                if filename in ("HAWAII", "KONA24H"):
                                    line = f"11-19-26  08:12AM {len(contents):>12} {filename}\r\n"
                                else:
                                    line = f"-rw-rw-rw- 1 0 0 {len(contents)} Nov 19 08:12 {filename}\r\n"
                                data.sendall(line.encode())
                        elif verb == "STOR":
                            assert name not in files
                            files[name] = stream.read()
                        else:
                            contents = files[name]
                            data.sendall(contents[:32] if name in ("CORRUPT", "TRUNCATED") else contents)
                    self.reply("426 Interrupted" if verb == "RETR" and name == "TRUNCATED" else "226 Complete")
                elif verb == "DELE":
                    assert name == "CORRUPT"
                    del files[name]
                    self.reply("250 Removed")
                else:
                    self.reply(responses[command])


with socketserver.ThreadingTCPServer(("127.0.0.1", 0), Scpi) as scpi, \
        socketserver.ThreadingTCPServer(("127.0.0.1", 0), Ftp) as ftp, \
        TemporaryDirectory(prefix="e4438c-transfer-") as temporary:
    scpi.instrument = Instrument()
    ftp.files = {name: name.encode("ascii") for name in
                 ("HAWAII", "KONA12H", "KONA2H", "BROKEN", "NOPANEL", "TRUNCATED", "SLOW", "POLL", "RACE")}
    # Synthetic bytes exercise file-size validation and transfer without an instrument sample.
    fixture = b"<REV=B|NAME=KONA24H|DURATION=24:00:00>" + bytes(144000 * 144 + 140)
    directory = Path(temporary)
    (directory / "KONA24H").write_bytes(fixture)
    short_header = b"<REV=B|NAME=TEST|DURATION=00:00:06>"
    (directory / "CORRUPT").write_bytes(short_header + bytes(10 * 144 + 140))
    (directory / "SHORT").write_bytes(short_header + bytes(10 * 144 + 139))
    (directory / "FULLTAIL").write_bytes(short_header + bytes(10 * 144 + 144))
    (directory / "INVALID").write_bytes(b"not a scenario")
    for server in (scpi, ftp):
        threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        harness = Path(__file__).resolve().parents[1] / "build" / "GpsControlCheck.exe"
        run = [harness, "mock", str(scpi.server_address[1]), str(ftp.server_address[1]), str(directory)]
        subprocess.run([*run, *sys.argv[1:]], check=True, timeout=85)
        assert scpi.instrument.rf_starts == 6
        assert scpi.instrument.queued_race_off
        assert not scpi.instrument.rf
        assert not scpi.instrument.gps
        scpi.instrument.options = "503"
        unsupported = subprocess.run(run, capture_output=True, timeout=10)
        assert unsupported.returncode == 1 and b"Option 409" in unsupported.stderr
    finally:
        for server in (scpi, ftp):
            server.shutdown()
