#!/usr/bin/env python3

import asyncio
import binascii
import threading
import tkinter as tk
from tkinter import messagebox, ttk

try:
    from bleak import BleakClient, BleakScanner
except ImportError:
    BleakClient = None
    BleakScanner = None


DEVICE_NAME = "MS50SFA1"
NUS_SERVICE_UUID = "6e400001-b5a3-f393-e0a9-e50e24dcca9e"
NUS_RX_UUID = "6e400002-b5a3-f393-e0a9-e50e24dcca9e"
NUS_TX_UUID = "6e400003-b5a3-f393-e0a9-e50e24dcca9e"


class BleApp(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("MS50SFA1 BLE Serial")
        self.geometry("820x560")
        self.minsize(680, 440)

        self.loop = asyncio.new_event_loop()
        self.loop_thread = threading.Thread(target=self._run_loop, daemon=True)
        self.loop_thread.start()

        self.devices = {}
        self.client = None
        self.connected_device = None

        self._build_ui()
        self.protocol("WM_DELETE_WINDOW", self._on_close)

        if BleakClient is None or BleakScanner is None:
            self._set_busy(False)
            self._log("Missing dependency: run `python3 -m pip install -r requirements.txt`")
            messagebox.showerror(
                "Missing bleak",
                "Install dependencies first:\n\npython3 -m pip install -r requirements.txt",
            )

    def _run_loop(self):
        asyncio.set_event_loop(self.loop)
        self.loop.run_forever()

    def _build_ui(self):
        self.columnconfigure(0, weight=1)
        self.rowconfigure(2, weight=1)

        top = ttk.Frame(self, padding=12)
        top.grid(row=0, column=0, sticky="ew")
        top.columnconfigure(1, weight=1)

        ttk.Label(top, text="Device").grid(row=0, column=0, sticky="w")
        self.device_var = tk.StringVar()
        self.device_box = ttk.Combobox(top, textvariable=self.device_var, state="readonly")
        self.device_box.grid(row=0, column=1, sticky="ew", padx=(8, 8))

        self.scan_button = ttk.Button(top, text="Scan", command=self.scan)
        self.scan_button.grid(row=0, column=2, padx=(0, 8))

        self.connect_button = ttk.Button(top, text="Connect", command=self.connect)
        self.connect_button.grid(row=0, column=3, padx=(0, 8))

        self.disconnect_button = ttk.Button(top, text="Disconnect", command=self.disconnect)
        self.disconnect_button.grid(row=0, column=4)

        send = ttk.Frame(self, padding=(12, 0, 12, 12))
        send.grid(row=1, column=0, sticky="ew")
        send.columnconfigure(1, weight=1)

        ttk.Label(send, text="Send").grid(row=0, column=0, sticky="w")
        self.send_var = tk.StringVar()
        self.send_entry = ttk.Entry(send, textvariable=self.send_var)
        self.send_entry.grid(row=0, column=1, sticky="ew", padx=(8, 8))
        self.send_entry.bind("<Return>", lambda _event: self.send_text())

        self.append_newline = tk.BooleanVar(value=False)
        ttk.Checkbutton(send, text="CRLF", variable=self.append_newline).grid(
            row=0, column=2, padx=(0, 8)
        )

        ttk.Button(send, text="Send Text", command=self.send_text).grid(row=0, column=3, padx=(0, 8))
        ttk.Button(send, text="Send HEX", command=self.send_hex).grid(row=0, column=4)

        quick = ttk.Frame(self, padding=(12, 0, 12, 12))
        quick.grid(row=2, column=0, sticky="nsew")
        quick.columnconfigure(0, weight=1)
        quick.rowconfigure(1, weight=1)

        buttons = ttk.Frame(quick)
        buttons.grid(row=0, column=0, sticky="ew", pady=(0, 8))
        ttk.Button(buttons, text="Clear", command=self.clear_log).pack(side="left")

        self.status_var = tk.StringVar(value="Disconnected")
        ttk.Label(buttons, textvariable=self.status_var).pack(side="right")

        self.log = tk.Text(quick, wrap="word", height=20)
        self.log.grid(row=1, column=0, sticky="nsew")
        scrollbar = ttk.Scrollbar(quick, orient="vertical", command=self.log.yview)
        scrollbar.grid(row=1, column=1, sticky="ns")
        self.log.configure(yscrollcommand=scrollbar.set)

        self._set_connected(False)
        self._log("Ready. Scan for MS50SFA1, connect, then send text or HEX.")

    def _set_busy(self, busy):
        state = "disabled" if busy else "normal"
        self.scan_button.configure(state=state)
        self.connect_button.configure(state=state if not self.client else "disabled")

    def _set_connected(self, connected):
        self.connect_button.configure(state="disabled" if connected else "normal")
        self.disconnect_button.configure(state="normal" if connected else "disabled")
        self.status_var.set(
            f"Connected: {self.connected_device}" if connected else "Disconnected"
        )

    def _log(self, text):
        self.log.insert("end", text + "\n")
        self.log.see("end")

    def log_from_thread(self, text):
        self.after(0, lambda: self._log(text))

    def clear_log(self):
        self.log.delete("1.0", "end")

    def run_async(self, coro, done=None):
        future = asyncio.run_coroutine_threadsafe(coro, self.loop)
        if done is not None:
            future.add_done_callback(lambda fut: self.after(0, lambda: done(fut)))
        return future

    def scan(self):
        if BleakScanner is None:
            return

        self._set_busy(True)
        self._log("Scanning...")
        self.run_async(self._scan(), self._scan_done)

    async def _scan(self):
        try:
            found = await BleakScanner.discover(
                timeout=6.0,
                return_adv=True,
                service_uuids=[NUS_SERVICE_UUID],
            )
            devices = []
            for device, adv in found.values():
                service_uuids = [uuid.lower() for uuid in getattr(adv, "service_uuids", [])]
                name = device.name or getattr(adv, "local_name", None) or ""
                if name == DEVICE_NAME or NUS_SERVICE_UUID in service_uuids:
                    devices.append((device, adv.rssi if hasattr(adv, "rssi") else None))
            return devices
        except TypeError:
            found = await BleakScanner.discover(timeout=6.0)
            return [(device, getattr(device, "rssi", None)) for device in found if device.name == DEVICE_NAME]

    def _scan_done(self, future):
        self._set_busy(False)
        try:
            devices = future.result()
        except Exception as exc:
            self._log(f"Scan failed: {exc}")
            return

        self.devices.clear()
        values = []
        for device, rssi in devices:
            name = device.name or "Unknown"
            rssi_text = f"{rssi} dBm" if rssi is not None else "RSSI ?"
            label = f"{name} | {device.address} | {rssi_text}"
            self.devices[label] = device
            values.append(label)

        self.device_box.configure(values=values)
        if values:
            self.device_box.current(0)
            self._log(f"Found {len(values)} matching device(s).")
        else:
            self._log("No MS50SFA1 device found.")

    def connect(self):
        label = self.device_var.get()
        device = self.devices.get(label)
        if device is None:
            messagebox.showinfo("No device", "Scan and select MS50SFA1 first.")
            return

        self._set_busy(True)
        self._log(f"Connecting to {label}...")
        self.run_async(self._connect(device, label), self._connect_done)

    async def _connect(self, device, label):
        client = BleakClient(device, disconnected_callback=self._disconnected_callback)
        await client.connect()

        services = getattr(client, "services", None)
        if services is None:
            services = await client.get_services()

        if services.get_characteristic(NUS_RX_UUID) is None:
            await client.disconnect()
            raise RuntimeError("NUS RX characteristic not found")

        if services.get_characteristic(NUS_TX_UUID) is not None:
            await client.start_notify(NUS_TX_UUID, self._notify_callback)

        self.client = client
        self.connected_device = label

    def _connect_done(self, future):
        self._set_busy(False)
        try:
            future.result()
        except Exception as exc:
            self.client = None
            self.connected_device = None
            self._set_connected(False)
            self._log(f"Connect failed: {exc}")
            return

        self._set_connected(True)
        self._log("Connected. If the module is still in COMMAND mode, send `MODE ON` on UART.")

    def disconnect(self):
        if self.client is None:
            return
        self.run_async(self._disconnect(), self._disconnect_done)

    async def _disconnect(self):
        if self.client is not None:
            await self.client.disconnect()

    def _disconnect_done(self, future):
        try:
            future.result()
        except Exception as exc:
            self._log(f"Disconnect failed: {exc}")
        self.client = None
        self.connected_device = None
        self._set_connected(False)
        self._log("Disconnected.")

    def _disconnected_callback(self, _client):
        self.client = None
        self.connected_device = None
        self.after(0, lambda: self._set_connected(False))
        self.log_from_thread("Disconnected by device.")

    def _notify_callback(self, _sender, data):
        text = self._format_rx(data)
        self.log_from_thread(f"RX {len(data)} byte(s): {text}")

    def send_text(self):
        text = self.send_var.get()
        data = text.encode("utf-8")
        if self.append_newline.get():
            data += b"\r\n"
        self._send(data, f"TX text: {text!r}")

    def send_hex(self):
        raw = self.send_var.get().replace(" ", "").replace(":", "").replace(",", "")
        if len(raw) % 2 != 0:
            messagebox.showerror("Bad HEX", "HEX input must contain an even number of digits.")
            return
        try:
            data = binascii.unhexlify(raw)
        except binascii.Error as exc:
            messagebox.showerror("Bad HEX", str(exc))
            return
        self._send(data, f"TX hex: {data.hex(' ')}")

    def _send(self, data, label):
        if self.client is None or not self.client.is_connected:
            messagebox.showinfo("Not connected", "Connect to MS50SFA1 first.")
            return
        if not data:
            return

        self.run_async(self._write(data), lambda fut: self._write_done(fut, label, len(data)))

    async def _write(self, data):
        try:
            await self.client.write_gatt_char(NUS_RX_UUID, data, response=False)
        except Exception:
            await self.client.write_gatt_char(NUS_RX_UUID, data, response=True)

    def _write_done(self, future, label, size):
        try:
            future.result()
        except Exception as exc:
            self._log(f"Write failed: {exc}")
            return
        self._log(f"{label} ({size} byte(s))")

    @staticmethod
    def _format_rx(data):
        try:
            text = data.decode("utf-8")
        except UnicodeDecodeError:
            return data.hex(" ")

        if text.isprintable() or "\n" in text or "\r" in text:
            return repr(text)
        return data.hex(" ")

    def _on_close(self):
        if self.client is not None:
            try:
                asyncio.run_coroutine_threadsafe(self._disconnect(), self.loop).result(timeout=2)
            except Exception:
                pass
        self.loop.call_soon_threadsafe(self.loop.stop)
        self.destroy()


def main():
    app = BleApp()
    app.mainloop()


if __name__ == "__main__":
    main()
