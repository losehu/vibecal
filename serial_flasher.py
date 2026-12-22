#!/usr/bin/env python3
import argparse
import asyncio
import queue
import struct
import sys
import threading
import time
import zlib
from pathlib import Path

try:
    import serial
    from serial.tools import list_ports
except ImportError:
    serial = None
    list_ports = None

try:
    from bleak import BleakClient, BleakScanner
except ImportError:
    BleakClient = None
    BleakScanner = None


MAGIC = b"STMBOOT2"
MPY_UPLOAD_MAGIC = b"STMPYUP1"
ACK = b"\x79"
NAK = b"\x1f"
DEFAULT_TARGET_ADDRESS = 0x08020000
# 16 KiB and larger BLE bursts can overflow the bridge/CoreBluetooth pipeline.
CHUNK_SIZE = 12288
PACE_SLICE_SIZE = CHUNK_SIZE
MAX_RETRIES = 10
DEVICE_NAME = "MS50SFA1"
NUS_SERVICE_UUID = "6e400001-b5a3-f393-e0a9-e50e24dcca9e"
NUS_RX_UUID = "6e400002-b5a3-f393-e0a9-e50e24dcca9e"
NUS_TX_UUID = "6e400003-b5a3-f393-e0a9-e50e24dcca9e"
BLE_MPY_RECONNECT_TIMEOUT = 15.0
BLE_MPY_SCAN_TIMEOUT = 8.0


class SerialTransport:
    def __init__(self, port_name, baudrate):
        self.port_name = port_name
        self.baudrate = baudrate
        self.port = None

    def __enter__(self):
        self.port = serial.Serial(self.port_name, self.baudrate, timeout=10.0, write_timeout=2)
        self.port.reset_input_buffer()
        self.port.reset_output_buffer()
        return self

    def __exit__(self, exc_type, exc, tb):
        self.port.close()

    def write(self, data):
        return self.port.write(data)

    def read(self, size):
        return self.port.read(size)

    def flush(self):
        self.port.flush()


class BleTransport:
    def __init__(self, name=DEVICE_NAME, address=None, scan_timeout=8.0, timeout=10.0,
                 write_size=0, write_delay=0.0, write_response=True):
        self.name = name
        self.address = address
        self.scan_timeout = scan_timeout
        self.timeout = timeout
        self.write_size = write_size
        self.write_delay = write_delay
        self.write_response = write_response
        self.loop = asyncio.new_event_loop()
        self.thread = threading.Thread(target=self._run_loop, daemon=True)
        self.rx_queue = queue.Queue()
        self.rx_buffer = bytearray()
        self.client = None
        self.rx_char = None

    async def _get_write_limit(self):
        max_write = getattr(self.rx_char, "max_write_without_response_size", None)
        if self.write_response:
            return max_write if isinstance(max_write, int) and max_write > 0 else None

        deadline = time.monotonic() + 8.0
        while time.monotonic() < deadline:
            max_write = getattr(self.rx_char, "max_write_without_response_size", None)
            if isinstance(max_write, int) and max_write > 20:
                return max_write
            await asyncio.sleep(0.25)

        return max_write if isinstance(max_write, int) and max_write > 0 else None

    def __enter__(self):
        self.thread.start()
        try:
            asyncio.run_coroutine_threadsafe(self._connect(), self.loop).result(timeout=30)
        except Exception:
            self.loop.call_soon_threadsafe(self.loop.stop)
            self.thread.join(timeout=2)
            raise
        return self

    def __exit__(self, exc_type, exc, tb):
        try:
            if self.client is not None:
                asyncio.run_coroutine_threadsafe(self.client.disconnect(), self.loop).result(timeout=5)
        finally:
            self.loop.call_soon_threadsafe(self.loop.stop)
            self.thread.join(timeout=2)

    def _run_loop(self):
        asyncio.set_event_loop(self.loop)
        self.loop.run_forever()

    async def _connect(self):
        device = None

        if self.address:
            device = self.address
        else:
            print(f"scanning BLE device {self.name}...")
            try:
                found = await BleakScanner.discover(
                    timeout=self.scan_timeout,
                    return_adv=True,
                    service_uuids=[NUS_SERVICE_UUID],
                )
                for candidate, adv in found.values():
                    service_uuids = [uuid.lower() for uuid in getattr(adv, "service_uuids", [])]
                    local_name = candidate.name or getattr(adv, "local_name", None) or ""
                    if local_name == self.name or NUS_SERVICE_UUID in service_uuids:
                        device = candidate
                        break
            except TypeError:
                found = await BleakScanner.discover(timeout=self.scan_timeout)
                for candidate in found:
                    if candidate.name == self.name:
                        device = candidate
                        break

        if device is None:
            raise RuntimeError(f"BLE device {self.name!r} not found")

        self.client = BleakClient(device)
        await self.client.connect()

        services = getattr(self.client, "services", None)
        if services is None:
            services = await self.client.get_services()

        self.rx_char = services.get_characteristic(NUS_RX_UUID)
        if self.rx_char is None or services.get_characteristic(NUS_TX_UUID) is None:
            await self.client.disconnect()
            raise RuntimeError("Nordic UART Service not found")

        write_limit = await self._get_write_limit()
        if write_limit is None:
            write_limit = 20

        requested_write_size = self.write_size
        if requested_write_size <= 0:
            self.write_size = write_limit
        else:
            self.write_size = min(requested_write_size, write_limit)

        await self.client.start_notify(NUS_TX_UUID, self._on_notify)
        if requested_write_size > self.write_size:
            print(f"BLE write size clamped from {requested_write_size} to {self.write_size} bytes")
        print(f"connected BLE device; write_size={self.write_size} bytes (BLE write limit={write_limit})")

    def _on_notify(self, _sender, data):
        self.rx_queue.put(bytes(data))

    def write(self, data):
        future = asyncio.run_coroutine_threadsafe(self._write(data), self.loop)
        future.result(timeout=max(10, len(data) // 100 + 10))
        return len(data)

    async def _write(self, data):
        if self.client is None or not self.client.is_connected:
            raise RuntimeError("BLE device disconnected")

        for offset in range(0, len(data), self.write_size):
            chunk = data[offset:offset + self.write_size]
            await self.client.write_gatt_char(self.rx_char, chunk, response=self.write_response)
            if self.write_delay > 0:
                await asyncio.sleep(self.write_delay)

    def read(self, size):
        deadline = time.monotonic() + self.timeout

        while len(self.rx_buffer) < size:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break

            try:
                self.rx_buffer.extend(self.rx_queue.get(timeout=remaining))
            except queue.Empty:
                break

        out = bytes(self.rx_buffer[:size])
        del self.rx_buffer[:size]
        return out

    def flush(self):
        pass


def list_serial_ports():
    ports = []
    for port in list_ports.comports():
        description = port.description or ""
        hwid = port.hwid or ""
        ports.append((port.device, description, hwid))
    return ports


def choose_serial_port():
    ports = list_serial_ports()
    if not ports:
        raise RuntimeError("no serial ports found; pass the port explicitly")

    if len(ports) == 1:
        device, description, _ = ports[0]
        print(f"using serial port: {device} ({description})")
        return device

    print("available serial ports:")
    for index, (device, description, hwid) in enumerate(ports, start=1):
        detail = description
        if hwid and hwid != "n/a":
            detail = f"{detail} [{hwid}]" if detail else hwid
        print(f"  {index}. {device} {detail}".rstrip())

    while True:
        choice = input("select port number: ").strip()
        try:
            index = int(choice)
        except ValueError:
            print("please enter a number")
            continue

        if 1 <= index <= len(ports):
            return ports[index - 1][0]

        print("selection out of range")


def find_ack(port, timeout, *, send_magic=False, context="device ACK"):
    deadline = time.monotonic() + timeout
    next_magic = 0.0
    next_status = time.monotonic() + 5.0
    text_buffer = bytearray()
    received_any = False
    status_probe_sent = False

    while time.monotonic() < deadline:
        now = time.monotonic()
        if send_magic and now >= next_magic:
            port.write(MAGIC)
            port.flush()
            next_magic = now + 0.5

        byte = port.read(1)
        if byte == ACK:
            return
        if byte == NAK:
            detail = port.read(80).decode("ascii", errors="replace").strip()
            raise RuntimeError(f"device rejected command: {detail or 'NAK'}")
        if byte:
            received_any = True
            if 32 <= byte[0] <= 126 or byte in (b"\r", b"\n"):
                text_buffer.extend(byte)
                if byte in (b"\r", b"\n") or len(text_buffer) >= 80:
                    line = text_buffer.decode("ascii", errors="replace").strip()
                    text_buffer.clear()
                    if line:
                        print(f"\n[bootloader] {line}", file=sys.stderr)
                        if line == "STMBOOT1":
                            print("[hint] device is running the old STMBOOT1 bootloader; flash the STM32 bootloader first",
                                  file=sys.stderr)
                        if line.startswith("STATUS BLE="):
                            print("[hint] BLE module answered STATUS, so it is still in command mode; STM32 has not put it in bridge mode",
                                  file=sys.stderr)
            else:
                print(f"\n[debug] got 0x{byte.hex()} in '{context}'", file=sys.stderr)

        if now >= next_status:
            state = "received data, still waiting for ACK" if received_any else "no bootloader bytes received yet"
            print(f"\n[wait] {context}: {state}", file=sys.stderr)
            if send_magic and not received_any and not status_probe_sent:
                port.write(b"STATUS\r\n")
                port.flush()
                status_probe_sent = True
                print("[probe] sent BLE module STATUS command", file=sys.stderr)
            next_status = now + 5.0

    raise TimeoutError(f"timed out waiting for {context}")


def send_paced_chunk(port, chunk, stats=None):
    for offset in range(0, len(chunk), PACE_SLICE_SIZE):
        slice_data = chunk[offset:offset + PACE_SLICE_SIZE]
        t0 = time.monotonic()
        port.write(slice_data)
        port.flush()
        if stats is not None:
            stats["data_write_s"] += time.monotonic() - t0

        t0 = time.monotonic()
        find_ack(port, 15.0, context=f"slice ACK at chunk byte {offset}")
        if stats is not None:
            stats["slice_ack_s"] += time.monotonic() - t0


def flash_transport(port, firmware_path, target_address):
    if target_address < 0 or target_address > 0xFFFFFFFF:
        raise ValueError("target address must fit in 32 bits")

    data = Path(firmware_path).read_bytes()
    if not data:
        raise ValueError("firmware file is empty")

    crc = zlib.crc32(data) & 0xFFFFFFFF
    total = len(data)

    print("waiting for bootloader...")
    find_ack(port, 150.0, send_magic=True)

    print(f"Header: target=0x{target_address:08X}, {total} bytes, crc32=0x{crc:08X}")
    print(f"Chunk size: {CHUNK_SIZE} bytes")
    print(f"Pace slice: {PACE_SLICE_SIZE} bytes")
    port.write(struct.pack("<III", target_address, total, crc))
    port.flush()
    find_ack(port, 60.0, context="header ACK")

    sent = 0
    last_percent = -1
    total_retries = 0
    stats = {
        "data_write_s": 0.0,
        "slice_ack_s": 0.0,
        "crc_read_s": 0.0,
        "retry_ready_ack_s": 0.0,
        "verify_ack_s": 0.0,
        "chunks": 0,
    }
    t0 = time.monotonic()
    while sent < total:
        chunk = data[sent:sent + CHUNK_SIZE]
        attempt = 0
        ok = False
        while attempt <= MAX_RETRIES:
            if attempt > 0:
                print(f"\nretry chunk at offset {sent} (attempt {attempt}/{MAX_RETRIES})")

            send_paced_chunk(port, chunk, stats)

            # The device sends one CRC after it has received the whole chunk.
            read_t0 = time.monotonic()
            crc_bytes = port.read(4)
            stats["crc_read_s"] += time.monotonic() - read_t0

            if len(crc_bytes) < 4:
                got = crc_bytes.hex(" ") if crc_bytes else "none"
                print(f"\ntimeout waiting for CRC at offset {sent}, got {len(crc_bytes)} byte(s): {got}; retransmitting...")
                port.write(NAK)
                port.flush()
                ack_t0 = time.monotonic()
                find_ack(port, 15.0, context=f"retry-ready ACK at offset {sent}")
                stats["retry_ready_ack_s"] += time.monotonic() - ack_t0
                attempt += 1
                continue

            device_crc = struct.unpack("<I", crc_bytes)[0]
            expected_crc = zlib.crc32(chunk) & 0xFFFFFFFF

            if device_crc == expected_crc:
                port.write(ACK)
                port.flush()
                ok = True
                break
            else:
                print(f"\nCRC mismatch at offset {sent} (device=0x{device_crc:08X} expected=0x{expected_crc:08X}), retransmitting...")
                port.write(NAK)
                port.flush()
                ack_t0 = time.monotonic()
                find_ack(port, 15.0, context=f"retry-ready ACK at offset {sent}")
                stats["retry_ready_ack_s"] += time.monotonic() - ack_t0
                attempt += 1

        if not ok:
            raise RuntimeError(f"chunk at offset {sent} failed after {MAX_RETRIES} retries")

        sent += len(chunk)
        total_retries += attempt
        stats["chunks"] += 1

        percent = (sent * 100) // total
        if percent != last_percent:
            elapsed = time.monotonic() - t0
            speed = sent / elapsed / 1024 if elapsed > 0 else 0
            eta = (total - sent) / (sent / elapsed) if sent > 0 else 0
            print(f"\r{percent:3d}%  {speed:.0f} KB/s  ETA {eta:.0f}s", end="", flush=True)
            last_percent = percent

    print(f"verifying...")
    ack_t0 = time.monotonic()
    find_ack(port, 60.0, context="verify ACK")
    stats["verify_ack_s"] += time.monotonic() - ack_t0
    elapsed = time.monotonic() - t0
    print(
        f"timing: total {elapsed:.1f}s, data write {stats['data_write_s']:.1f}s, "
        f"slice ACK {stats['slice_ack_s']:.1f}s, CRC wait {stats['crc_read_s']:.1f}s, "
        f"verify ACK {stats['verify_ack_s']:.1f}s, chunks {stats['chunks']}"
    )
    print("done; device is resetting")


def read_text_line(port, timeout):
    deadline = time.monotonic() + timeout
    line = bytearray()
    old_timeout = getattr(port, "timeout", None)
    if old_timeout is not None:
        port.timeout = min(old_timeout, 0.2)
    try:
        while time.monotonic() < deadline:
            byte = port.read(1)
            if not byte:
                continue
            if byte in (b"\r", b"\n"):
                if line:
                    return line.decode("ascii", errors="replace")
                continue
            if 32 <= byte[0] <= 126:
                line.extend(byte)
                if len(line) > 160:
                    return line.decode("ascii", errors="replace")
    finally:
        if old_timeout is not None:
            port.timeout = old_timeout
    raise TimeoutError("timed out waiting for text line")


def prepare_ble_bridge_for_mpy(port):
    print("putting BLE module into UART bridge mode...")
    port.write(b"STATUS\r\n")
    port.flush()
    try:
        line = read_text_line(port, 1.5)
        print(f"[ble] {line}")
    except TimeoutError:
        pass

    for attempt in range(1, 4):
        port.write(b"MODE ON\r\n")
        port.flush()
        try:
            line = read_text_line(port, 3.0)
        except TimeoutError:
            print(f"[ble] no command reply on attempt {attempt}/3; assuming bridge is already active")
            return

        print(f"[ble] {line}")
        if line == "OK MODE=BRIDGE":
            return
        if line.startswith("STATUS ") and "MODE=BRIDGE" in line:
            return
        if line.startswith("ERROR "):
            raise RuntimeError(f"BLE module refused bridge mode: {line}")

    raise TimeoutError("timed out switching BLE module to UART bridge mode")


def wait_mpy_upload_ready(port, timeout=8.0):
    print("waiting for MicroPython upload mode; the calculator should show MPY file upload...")
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            line = read_text_line(port, min(2.0, deadline - time.monotonic()))
        except TimeoutError:
            continue

        print(f"[device] {line}")
        if line == "STMPYUP1 READY":
            return
        if line.startswith("ERROR "):
            raise RuntimeError(
                f"{line}; BLE module is still in command mode, not UART bridge mode"
            )

    print("[device] no STMPYUP1 READY seen; sending upload packet anyway")
    return False


def upload_mpy_file_transport(port, script_path, *, wait_ready=False):
    data = Path(script_path).read_bytes()
    if not data:
        raise ValueError("script file is empty")
    if len(data) > 128 * 1024:
        raise ValueError("script file is larger than the firmware upload limit of 128 KiB")

    crc = zlib.crc32(data) & 0xFFFFFFFF
    packet = MPY_UPLOAD_MAGIC + struct.pack("<II", len(data), crc) + data

    if wait_ready:
        wait_mpy_upload_ready(port)
    else:
        print("enter MicroPython, press MENU, then keep this command running...")

    print(f"uploading {script_path} -> /flash/main.py ({len(data)} bytes, crc32=0x{crc:08X})")

    for attempt in range(1, 6):
        print(f"send attempt {attempt}/5")
        for offset in range(0, len(packet), 1024):
            port.write(packet[offset:offset + 1024])
            port.flush()
        port.flush()

        try:
            while True:
                line = read_text_line(port, 8.0)
                print(f"[device] {line}")
                if line.startswith("OK "):
                    print("done; /flash/main.py updated")
                    return
                if line.startswith("ERR "):
                    raise RuntimeError(line)
                if line.startswith("ERROR "):
                    raise RuntimeError(
                        f"{line}; BLE module is still in command mode, not UART bridge mode"
                    )
                if line == "STMPYUP1 READY":
                    continue
        except TimeoutError:
            pass

    raise TimeoutError("timed out waiting for MicroPython upload acknowledgement")

def ble_mpy_upload(script_path, *, ble_name=DEVICE_NAME, ble_address=None):
    """Upload a .py file to MicroPython over BLE with reconnection handling.

    Handles the full workflow including BLE module power-cycle by the calculator:
    1. Connect to BLE, switch to bridge mode (pre-MENU)
    2. Wait for disconnection when calculator power-cycles the BLE module
    3. Reconnect to the rebooted BLE module
    4. Switch to bridge mode again
    5. Wait for STMPYUP1 READY beacon and send the file
    """
    data = Path(script_path).read_bytes()
    if not data:
        raise ValueError("script file is empty")
    if len(data) > 128 * 1024:
        raise ValueError("script file is larger than the firmware upload limit of 128 KiB")

    crc = zlib.crc32(data) & 0xFFFFFFFF
    packet = MPY_UPLOAD_MAGIC + struct.pack("<II", len(data), crc) + data

    print(f"uploading {script_path} -> /flash/main.py ({len(data)} bytes, crc32=0x{crc:08X})")

    loop = asyncio.new_event_loop()
    asyncio.set_event_loop(loop)

    try:
        loop.run_until_complete(_ble_mpy_upload_async(
            loop, packet, ble_name, ble_address,
        ))
    finally:
        loop.close()


_notify_buffer = bytearray()
_notify_event = threading.Event()
_notify_started = False


def _on_notify(_sender, data):
    _notify_buffer.extend(data)
    _notify_event.set()


async def _ble_mpy_upload_async(loop, packet, ble_name, ble_address):
    # Phase 1: Initial connection and bridge setup (before MENU press)
    print("scanning BLE device...")
    client, rx_char, tx_char = await _ble_connect_async(ble_name, ble_address)

    try:
        print("putting BLE module into UART bridge mode (pre-MENU)...")
        await client.write_gatt_char(rx_char, b"MODE OFF\r\n", response=True)
        await client.write_gatt_char(rx_char, b"MODE ON\r\n", response=True)
        print("[ble] OK MODE=BRIDGE")
        print()
        print("enter MicroPython, press MENU, then keep this command running...")
        sys.stdout.flush()

        # Phase 2: Wait for disconnection (calculator power-cycles BLE module)
        print("waiting for BLE disconnection due to calculator power-cycle...")
        # Poll for disconnection (bleak 3.x may not support set_disconnected_callback)
        disc_deadline = time.monotonic() + BLE_MPY_RECONNECT_TIMEOUT
        disconnected = False
        while time.monotonic() < disc_deadline:
            if not client.is_connected:
                disconnected = True
                break
            await asyncio.sleep(0.2)
        if disconnected:
            print("[ble] disconnected (BLE module rebooted)")
        else:
            print("[ble] note: BLE still connected after timeout; power-cycle may have been missed")

        # Phase 3: Reconnect to the BLE module after it reboots
        if not client.is_connected:
            print("reconnecting to BLE device...")
            await client.disconnect()
            client, rx_char, tx_char = await _ble_reconnect_async(ble_name, ble_address)
            print("[ble] reconnected")

        # Phase 4: Switch to bridge mode and wait for calculator beacon
        print("putting BLE module into UART bridge mode (post-reconnect)...")
        await client.write_gatt_char(rx_char, b"MODE ON\r\n", response=True)

        # Start notifications once
        global _notify_started
        if not _notify_started:
            _notify_buffer.clear()
            _notify_event.clear()
            await client.start_notify(tx_char, _on_notify)
            _notify_started = True

        print("waiting for MicroPython upload mode; the calculator should show MPY file upload...")
        ready_seen = False
        deadline = time.monotonic() + 120.0
        while time.monotonic() < deadline:
            line = await _ble_read_line_async(client, tx_char, loop, timeout=2.0)
            if line is None:
                continue
            print(f"[device] {line}")
            if line == "STMPYUP1 READY":
                ready_seen = True
                break
            if line.startswith("ERROR "):
                raise RuntimeError(f"{line}; BLE module is still in command mode, not UART bridge mode")

        if ready_seen:
            print("[device] STMPYUP1 READY seen")
        else:
            print("[device] no STMPYUP1 READY seen; sending upload packet anyway")

        # Phase 5: Send the upload packet
        print(f"sending upload packet ({len(packet)} bytes)...")
        for offset in range(0, len(packet), 244):
            chunk = packet[offset:offset + 244]
            await client.write_gatt_char(rx_char, chunk, response=False)

        # Phase 6: Wait for device acknowledgment
        deadline = time.monotonic() + 60.0
        while time.monotonic() < deadline:
            line = await _ble_read_line_async(client, tx_char, loop, timeout=8.0)
            if line is None:
                continue
            print(f"[device] {line}")
            if line.startswith("OK "):
                print("done; /flash/main.py updated")
                return
            if line.startswith("ERR "):
                raise RuntimeError(line)
            if line.startswith("ERROR "):
                raise RuntimeError(f"{line}; BLE module is still in command mode, not UART bridge mode")
            if line == "STMPYUP1 READY":
                print("re-sending upload packet...")
                for offset in range(0, len(packet), 244):
                    chunk = packet[offset:offset + 244]
                    await client.write_gatt_char(rx_char, chunk, response=False)

        raise TimeoutError("timed out waiting for MicroPython upload acknowledgement")
    finally:
        try:
            await client.disconnect()
        except Exception:
            pass


async def _ble_read_line_async(client, tx_char, loop, timeout=2.0):
    """Read one text line from BLE notifications, or None on timeout."""
    _notify_buffer.clear()
    _notify_event.clear()

    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            break
        _notify_event.wait(timeout=min(remaining, 0.1))
        _notify_event.clear()

        while True:
            idx = _notify_buffer.find(b"\n")
            if idx < 0:
                break
            line = bytes(_notify_buffer[:idx]).decode("ascii", errors="replace").strip()
            del _notify_buffer[:idx + 1]
            if line:
                return line

    return None



async def _get_services_fallback(client):
    """Fallback: try get_services (bleak < 0.21) or stale services."""
    import asyncio
    try:
        return await client.get_services()
    except (AttributeError, asyncio.TimeoutError):
        pass
    # Last resort: ensure services are populated
    for _ in range(20):
        if client.services:
            return client.services
        await asyncio.sleep(0.1)
    return client.services



async def _ble_connect_async(name, address=None):
    if address:
        device = address
    else:
        found = await BleakScanner.discover(
            timeout=BLE_MPY_SCAN_TIMEOUT,
            return_adv=True,
            service_uuids=[NUS_SERVICE_UUID],
        )
        device = None
        for candidate, adv in found.values():
            service_uuids = [uuid.lower() for uuid in getattr(adv, "service_uuids", [])]
            local_name = candidate.name or getattr(adv, "local_name", None) or ""
            if local_name == name or NUS_SERVICE_UUID in service_uuids:
                device = candidate
                break
        if device is None:
            raise RuntimeError(f"BLE device {name!r} not found")

    client = BleakClient(device)
    await client.connect()
    services = client.services
    if not services:
        services = await _get_services_fallback(client)
    rx_char = services.get_characteristic(NUS_RX_UUID)
    tx_char = services.get_characteristic(NUS_TX_UUID)
    if rx_char is None or tx_char is None:
        await client.disconnect()
        raise RuntimeError("Nordic UART Service not found")
    return client, rx_char, tx_char



async def _ble_reconnect_async(name, address):
    endpoint = None
    for attempt in range(1, 6):
        print(f"  scan attempt {attempt}/5 for {name}...")
        found = await BleakScanner.discover(
            timeout=4.0, return_adv=True, service_uuids=[NUS_SERVICE_UUID],
        )
        for candidate, adv in found.values():
            service_uuids = [uuid.lower() for uuid in getattr(adv, "service_uuids", [])]
            local_name = candidate.name or getattr(adv, "local_name", None) or ""
            if local_name == name or NUS_SERVICE_UUID in service_uuids:
                endpoint = candidate
                break
        if endpoint is not None:
            break

    if endpoint is None:
        raise RuntimeError(f"BLE device {name!r} not found after power-cycle")

    client = BleakClient(endpoint)
    await client.connect()
    services = client.services
    if not services:
        services = await _get_services_fallback(client)
    rx_char = services.get_characteristic(NUS_RX_UUID)
    tx_char = services.get_characteristic(NUS_TX_UUID)
    if rx_char is None or tx_char is None:
        await client.disconnect()
        raise RuntimeError("Nordic UART Service not found")
    return client, rx_char, tx_char





def main():
    parser = argparse.ArgumentParser(description="Address-mode serial/BLE flasher for the stmcal bootloader and MicroPython script upload.")
    parser.add_argument("firmware", help="firmware .bin image, or Python script when --mpy-file is used")
    parser.add_argument("port", nargs="?", help="serial port, for example /dev/tty.usbserial-XXXX or COM3")
    parser.add_argument("--address", type=lambda value: int(value, 0), default=DEFAULT_TARGET_ADDRESS,
                        help=f"target physical flash address, default: 0x{DEFAULT_TARGET_ADDRESS:08X}")
    parser.add_argument("--baud", type=int, default=460800, help="baud rate, default: 460800")
    parser.add_argument("--mpy-file", action="store_true", help="upload this file to MicroPython as /flash/main.py")
    parser.add_argument("--ble", action="store_true", help="flash over MS50SFA1 BLE instead of a serial port")
    parser.add_argument("--ble-name", default=DEVICE_NAME, help=f"BLE device name, default: {DEVICE_NAME}")
    parser.add_argument("--ble-address", help="BLE address/identifier to connect directly")
    parser.add_argument("--ble-write-size", type=int, default=0,
                        help="BLE write chunk size; 0 uses the detected maximum, default: 0")
    parser.add_argument("--ble-write-delay", type=float, default=0.0, help="delay between BLE writes, default: 0")
    parser.set_defaults(ble_write_response=False)
    parser.add_argument("--ble-write-with-response", dest="ble_write_response", action="store_true",
                        help=argparse.SUPPRESS)
    parser.add_argument("--ble-write-without-response", dest="ble_write_response", action="store_false",
                        help="use faster BLE writes without GATT response")
    args = parser.parse_args()

    if args.ble:
        if BleakClient is None or BleakScanner is None:
            print("bleak is required: python3 -m pip install bleak", file=sys.stderr)
            return 2
    elif serial is None:
        print("pyserial is required: python3 -m pip install pyserial", file=sys.stderr)
        return 2

    try:
        if args.ble:
            if args.mpy_file:
                ble_mpy_upload(
                    args.firmware,
                    ble_name=args.ble_name,
                    ble_address=args.ble_address,
                )
                return 0
            with BleTransport(
                name=args.ble_name,
                address=args.ble_address,
                write_size=20 if args.mpy_file and args.ble_write_size <= 0 else args.ble_write_size,
                write_delay=0.02 if args.mpy_file and args.ble_write_delay <= 0 else args.ble_write_delay,
                write_response=args.ble_write_response,
            ) as transport:
                if args.mpy_file:
                    prepare_ble_bridge_for_mpy(transport)
                    upload_mpy_file_transport(transport, args.firmware, wait_ready=True)
                else:
                    flash_transport(transport, args.firmware, args.address)
        else:
            port = args.port if args.port else choose_serial_port()
            print(f"using serial port: {port}")
            with SerialTransport(port, args.baud) as transport:
                if args.mpy_file:
                    upload_mpy_file_transport(transport, args.firmware)
                else:
                    flash_transport(transport, args.firmware, args.address)
    except Exception as exc:
        print(f"\nerror: {exc}", file=sys.stderr)
        return 1

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
