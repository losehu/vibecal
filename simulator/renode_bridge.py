"""Renode monitor bridge for the STMCAL skin UI."""

from __future__ import annotations

import re
import socket
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path


UI_PERIPHERAL_ADDR = 0x2FFF0000
UI_KEY_MATRIX_ADDR = UI_PERIPHERAL_ADDR + 0x0000
UI_ON_KEY_ADDR = UI_PERIPHERAL_ADDR + 0x0031
UI_LCD_DIRTY_ADDR = UI_PERIPHERAL_ADDR + 0x0040
UI_POWERED_OFF_ADDR = UI_PERIPHERAL_ADDR + 0x0042
UI_LCD_FRAMES_ADDR = UI_PERIPHERAL_ADDR + 0x0058
UI_LCD_FRAMEBUFFER_ADDR = UI_PERIPHERAL_ADDR + 0x0100
LCD_FRAMEBUFFER_SIZE = 192 * 8
STARTUP_KEY_HOLD_SECONDS = 1.2

RENODE_READY_PROMPT = "(stmcal-u575)"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


class RenodeMonitorError(RuntimeError):
    pass


def _find_free_port() -> int:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
        probe.bind(("127.0.0.1", 0))
        return int(probe.getsockname()[1])


def _strip_telnet_and_ansi(data: bytes) -> str:
    clean = bytearray()
    index = 0
    while index < len(data):
        byte = data[index]
        if byte == 0xFF:
            index += 3
            continue
        clean.append(byte)
        index += 1
    return ANSI_RE.sub("", clean.decode("utf-8", "ignore"))


FX_KEY_TO_MATRIX: dict[int, tuple[int, int]] = {}
_PHYSICAL_TO_FX_KEY = (
    (0x05, 0x04, 0x03, 0x02, 0x01, 0x00, 0x64),
    (0x15, 0x14, 0x13, 0x12, 0x11, 0x10, 0x63),
    (0x25, 0x24, 0x23, 0x22, 0x21, 0x20, 0x62),
    (0x35, 0x34, 0x33, 0x32, 0x31, 0x30, 0x61),
    (0x45, 0x44, 0x43, 0x42, 0x41, 0x40, 0x60),
    (0x46, 0x36, 0x26, 0x16, 0x06, 0x07, 0x17),
    (0x27, 0x37, 0x47, 0x56, 0x55, 0x54, 0x53),
)
for _row, _codes in enumerate(_PHYSICAL_TO_FX_KEY):
    for _col, _code in enumerate(_codes):
        FX_KEY_TO_MATRIX[_code] = (_row, _col)


class RenodeBackend:
    def __init__(self, root_dir: Path) -> None:
        self.root_dir = root_dir
        self.port = _find_free_port()
        self.process: subprocess.Popen[bytes] | None = None
        self.socket: socket.socket | None = None
        self.lock = threading.RLock()
        self.temp_dir = tempfile.TemporaryDirectory(prefix="stmcal-renode-")
        self.lcd_dump_path = Path(self.temp_dir.name) / "lcd.bin"
        self.renode_log_path = Path(self.temp_dir.name) / "renode.log"
        self._renode_log = None
        self.current_matrix = bytes(49)
        self.current_on_pressed = False
        self.startup_hold_codes: set[int] = set()
        self.startup_hold_until = 0.0

    @property
    def running(self) -> bool:
        return self.process is not None and self.process.poll() is None and self.socket is not None

    def start(self, initial_pressed_codes: set[int] | None = None) -> None:
        if self.running:
            return
        self._ensure_generated_platform()
        script = self.root_dir / "simulator/renode/stmcal_setup.resc"
        self._renode_log = self.renode_log_path.open("wb")
        self.process = subprocess.Popen(
            [
                "renode",
                "--plain",
                "--disable-xwt",
                "--port",
                str(self.port),
                str(script),
            ],
            cwd=self.root_dir,
            stdout=self._renode_log,
            stderr=subprocess.STDOUT,
        )
        try:
            self.socket = self._connect()
            self._recv_until(RENODE_READY_PROMPT, timeout=20.0)
            # Renode returns to a prompt even when a .repl/.resc load failed.
            # Probe two mandatory objects so a broken platform fails at startup
            # instead of looking like firmware that merely never reached LCD.
            self._command("cpu PC", timeout=3.0)
            self._command("stmcalUi Size", timeout=3.0)
        except Exception as exc:
            self.stop()
            detail = self._read_renode_log_tail()
            raise RenodeMonitorError(
                f"could not initialize STM32U575 Renode platform: {exc}\n{detail}"
            ) from exc
        self.current_matrix = bytes(49)
        self.current_on_pressed = False
        pressed = set(initial_pressed_codes or set())
        self.startup_hold_codes = set(pressed)
        self.startup_hold_until = (
            time.monotonic() + STARTUP_KEY_HOLD_SECONDS if self.startup_hold_codes else 0.0
        )
        self.set_pressed_codes(pressed)
        self._command("start", timeout=5.0)

    def _ensure_generated_platform(self) -> None:
        generated_dir = self.root_dir / "simulator/renode/generated"
        required = (
            generated_dir / "stm32u575_svd_windows.repl",
            generated_dir / "stm32u575_svd_windows.cs",
            generated_dir / "stm32u575_svd_resets.resc",
            generated_dir / "stm32u575_peripherals.json",
        )
        if all(path.is_file() for path in required):
            return

        generator = self.root_dir / "simulator/renode/generate_stm32u575_from_svd.py"
        result = subprocess.run(
            [sys.executable, str(generator)],
            cwd=self.root_dir,
            capture_output=True,
            text=True,
            check=False,
        )
        if result.returncode != 0 or not all(path.is_file() for path in required):
            detail = (result.stderr or result.stdout).strip()
            raise RenodeMonitorError(f"could not generate STM32U575 SVD platform: {detail}")

    def stop(self) -> None:
        with self.lock:
            if self.socket is not None:
                try:
                    self.socket.sendall(b"quit\n")
                except OSError:
                    pass
                try:
                    self.socket.close()
                except OSError:
                    pass
                self.socket = None

            if self.process is not None and self.process.poll() is None:
                self.process.terminate()
                try:
                    self.process.wait(timeout=2.0)
                except subprocess.TimeoutExpired:
                    self.process.kill()
                    self.process.wait(timeout=2.0)
            self.process = None
            if self._renode_log is not None:
                self._renode_log.close()
                self._renode_log = None

    def close(self) -> None:
        self.stop()
        self.temp_dir.cleanup()

    def set_pressed_codes(self, pressed_codes: set[int]) -> None:
        if self.startup_hold_codes:
            if time.monotonic() < self.startup_hold_until:
                pressed_codes = set(pressed_codes) | self.startup_hold_codes
            else:
                self.startup_hold_codes.clear()
                self.startup_hold_until = 0.0

        matrix = bytearray(49)
        on_pressed = False
        for code in pressed_codes:
            if code == 0xFF:
                on_pressed = True
                continue
            position = FX_KEY_TO_MATRIX.get(code)
            if position is None:
                continue
            row, col = position
            matrix[(row * 7) + col] = 1

        commands: list[str] = []
        new_matrix = bytes(matrix)
        for index, (old, new) in enumerate(zip(self.current_matrix, new_matrix, strict=True)):
            if old != new:
                commands.append(f"sysbus WriteByte 0x{UI_KEY_MATRIX_ADDR + index:08X} 0x{new:02X}")

        if on_pressed != self.current_on_pressed:
            on_value = 1 if on_pressed else 0
            commands.append(f"sysbus WriteByte 0x{UI_ON_KEY_ADDR:08X} 0x{on_value:02X}")

        if not commands:
            return

        self._batch(commands, timeout=5.0)
        self.current_matrix = new_matrix
        self.current_on_pressed = on_pressed

    def is_powered_off(self) -> bool:
        output = self._command(f"sysbus ReadByte 0x{UI_POWERED_OFF_ADDR:08X}", timeout=2.0)
        return _last_hex_value(output) != 0

    def read_lcd_framebuffer(self) -> bytes | None:
        if not self.running:
            return None
        path = "@" + str(self.lcd_dump_path)
        self._command(
            f"dump_file 0x{UI_LCD_FRAMEBUFFER_ADDR:08X} {LCD_FRAMEBUFFER_SIZE} {path}",
            timeout=3.0,
        )
        try:
            data = self.lcd_dump_path.read_bytes()
        except OSError:
            return None
        if len(data) != LCD_FRAMEBUFFER_SIZE:
            return None
        return data

    def read_lcd_frame_count(self) -> int | None:
        if not self.running:
            return None
        output = self._command(f"sysbus ReadDoubleWord 0x{UI_LCD_FRAMES_ADDR:08X}", timeout=2.0)
        return _last_hex_value(output)

    def read_pc(self) -> int | None:
        output = self._command("cpu PC", timeout=2.0)
        match = re.search(r"0x[0-9A-Fa-f]+", output)
        return int(match.group(0), 16) if match else None

    def _connect(self) -> socket.socket:
        deadline = time.monotonic() + 10.0
        last_error: OSError | None = None
        while time.monotonic() < deadline:
            try:
                sock = socket.create_connection(("127.0.0.1", self.port), timeout=0.4)
                sock.settimeout(0.4)
                return sock
            except OSError as exc:
                last_error = exc
                time.sleep(0.1)
        raise RenodeMonitorError(f"could not connect to Renode monitor: {last_error}")

    def _command(self, command: str, timeout: float = 2.0) -> str:
        return self._batch([command], timeout=timeout)

    def _batch(self, commands: list[str], timeout: float = 2.0) -> str:
        if self.socket is None:
            raise RenodeMonitorError("Renode monitor is not connected")
        with self.lock:
            payload = ("\n".join(commands) + "\n").encode("utf-8")
            try:
                self.socket.sendall(payload)
                output = self._recv_prompt_count(len(commands), timeout=timeout)
            except OSError as exc:
                exit_code = self.process.poll() if self.process is not None else None
                detail = self._read_renode_log_tail()
                raise RenodeMonitorError(
                    "Renode monitor connection failed "
                    f"(process exit code: {exit_code}): {exc}\n{detail}"
                ) from exc
        failure_markers = (
            "There was an error executing command",
            "No such command or device",
            "Errors during compilation or loading",
        )
        if any(marker in output for marker in failure_markers) or "failed" in output.lower():
            raise RenodeMonitorError(output.strip())
        return output

    def _read_renode_log_tail(self, length: int = 6000) -> str:
        if self._renode_log is not None:
            self._renode_log.flush()
        try:
            return self.renode_log_path.read_text(
                encoding="utf-8", errors="replace"
            )[-length:]
        except OSError:
            return ""

    def _recv_until(self, pattern: str, timeout: float) -> str:
        if self.socket is None:
            raise RenodeMonitorError("Renode monitor is not connected")
        deadline = time.monotonic() + timeout
        output = ""
        while time.monotonic() < deadline:
            try:
                chunk = self.socket.recv(65536)
            except socket.timeout:
                continue
            if not chunk:
                break
            output += _strip_telnet_and_ansi(chunk)
            if pattern in output:
                return output
        raise RenodeMonitorError(f"timed out waiting for {pattern!r}; got {output[-400:]!r}")

    def _recv_prompt_count(self, expected_prompts: int, timeout: float) -> str:
        if self.socket is None:
            raise RenodeMonitorError("Renode monitor is not connected")
        deadline = time.monotonic() + timeout
        output = ""
        while time.monotonic() < deadline:
            try:
                chunk = self.socket.recv(65536)
            except socket.timeout:
                continue
            if not chunk:
                break
            output += _strip_telnet_and_ansi(chunk)
            if output.count(RENODE_READY_PROMPT) >= expected_prompts:
                return output
        raise RenodeMonitorError(f"timed out waiting for monitor prompt; got {output[-400:]!r}")


def _last_hex_value(output: str) -> int:
    matches = re.findall(r"0x[0-9A-Fa-f]+", output)
    return int(matches[-1], 16) if matches else 0
