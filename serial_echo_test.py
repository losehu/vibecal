#!/usr/bin/env python3
import sys
import threading
import time

try:
    import serial
    from serial.tools import list_ports
except ImportError:
    print("Missing dependency: pyserial")
    print("Install it with: python3 -m pip install pyserial")
    sys.exit(1)


BAUDRATE = 9600


def list_serial_ports():
    ports = list(list_ports.comports())
    if not ports:
        print("No serial ports found.")
        sys.exit(1)

    print("Available serial ports:")
    for index, port in enumerate(ports, start=1):
        desc = port.description or "Unknown"
        hwid = port.hwid or ""
        print(f"{index}. {port.device}  {desc}  {hwid}")
    return ports


def choose_port(ports):
    while True:
        choice = input("Select port number: ").strip()
        if not choice.isdigit():
            print("Please enter a number.")
            continue

        index = int(choice)
        if 1 <= index <= len(ports):
            return ports[index - 1].device

        print(f"Please enter 1-{len(ports)}.")


def reader_thread(ser, stop_event):
    while not stop_event.is_set():
        try:
            data = ser.read(ser.in_waiting or 1)
        except serial.SerialException as exc:
            print(f"\nSerial read error: {exc}")
            stop_event.set()
            break

        if data:
            text = data.decode("utf-8", errors="replace")
            print(f"\nRX: {text}", end="")


def main():
    ports = list_serial_ports()
    port = choose_port(ports)

    try:
        ser = serial.Serial(
            port=port,
            baudrate=BAUDRATE,
            bytesize=serial.EIGHTBITS,
            parity=serial.PARITY_NONE,
            stopbits=serial.STOPBITS_ONE,
            timeout=0.1,
        )
    except serial.SerialException as exc:
        print(f"Failed to open {port}: {exc}")
        sys.exit(1)

    print(f"Opened {port} at {BAUDRATE} 8N1.")
    print("Type text and press Enter to send. Type /quit to exit.")

    stop_event = threading.Event()
    thread = threading.Thread(target=reader_thread, args=(ser, stop_event), daemon=True)
    thread.start()

    try:
        while not stop_event.is_set():
            line = input("> ")
            if line.strip().lower() in {"/quit", "/exit"}:
                break
            ser.write((line + "\r\n").encode("utf-8"))
            ser.flush()
            time.sleep(0.02)
    except KeyboardInterrupt:
        pass
    finally:
        stop_event.set()
        thread.join(timeout=1)
        ser.close()
        print("\nClosed.")


if __name__ == "__main__":
    main()
