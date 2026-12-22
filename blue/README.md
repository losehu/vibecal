# MS50SFA1 BLE UART Bridge Firmware

Firmware target: Minew MS50SFA1 / nRF52832.

## UART

- Baud rate: 921600 8N1
- P0.03: UART TX from the module
- P0.04: UART RX into the module

## BLE

- Device name: `MS50SFA1`
- Advertises automatically on boot and after disconnect
- Provides Nordic UART Service compatible UUIDs:
  - Service: `6E400001-B5A3-F393-E0A9-E50E24DCCA9E`
  - RX/write: `6E400002-B5A3-F393-E0A9-E50E24DCCA9E`
  - TX/notify: `6E400003-B5A3-F393-E0A9-E50E24DCCA9E`

Bridge mode is bidirectional. BLE data written to the RX characteristic is
forwarded to UART, and UART data is sent to BLE notifications.

For the stmcal bootloader flow, the STM32 controls this bridge over UART. The
Mac flasher only connects to BLE and runs the firmware protocol; it does not
need to send module control commands.

## Serial Commands

Commands are newline terminated with `\r`, `\n`, or `\r\n`.

- `STATUS`: return BLE connection, mode, advertising, and baud status
- `MODE ON`, `BRIDGE ON`, or `ENTER`: enter bridge mode; only works after BLE is connected
- `MODE OFF`, `BRIDGE OFF`, or `EXIT`: leave bridge mode
- `DISCONNECT`, `DISC`, or `BLE DISCONNECT`: disconnect the current BLE link and advertise again
- `HELP`: print command list

In bridge mode, UART bytes are treated as binary data and forwarded to BLE
without command parsing. This is required for firmware flashing because the
STM32 bootloader sends binary CRC and ACK bytes. Disconnecting BLE clears bridge
mode and starts advertising again.

Boot/status examples:

```text
READY NAME=MS50SFA1 BAUD=921600
BLE ADVERTISING
BLE CONNECTED
OK MODE=BRIDGE
```

## Build

In nRF Connect for VS Code, create a build configuration with board:

```text
nrf52dk/nrf52832
```

Older NCS versions may show the same target as:

```text
nrf52dk_nrf52832
```

Command-line build example for NCS 3.x:

```sh
west build -p always -b nrf52dk/nrf52832 -d build .
```

The firmware output is:

```text
build/zephyr/zephyr.hex
```

## Flash With ST-Link

ST-Link needs SWDIO, SWCLK, GND, and target voltage reference connected. NRST is
optional but useful. Make sure the module is powered at a valid nRF52832 voltage.

Install OpenOCD if needed:

```sh
brew install open-ocd
```

Flash:

```sh
openocd -f interface/stlink.cfg -f target/nrf52.cfg \
  -c "init; reset halt; nrf5 mass_erase; program build/zephyr/zephyr.hex verify reset exit"
```

## macOS BLE App

Install the Python dependency:

```sh
python3 -m pip install -r requirements.txt
```

Run the app:

```sh
python3 tools/ms50sfa1_ble_app.py
```

The app uses the Mac's built-in Bluetooth through CoreBluetooth. It scans for
`MS50SFA1`, connects to the Nordic UART Service, writes data to the NUS RX
characteristic, and displays TX notifications if the firmware sends them.
