# VibeCal

用得力（Deli）D991CN 计算器的外壳、屏幕和键盘，换上自制的 STM32U575 主板，跑两套固件：

- **fx-991CN X 模拟器**：在 STM32 上直接模拟卡西欧 fx-991CN X 的 nX-U8 CPU（默认开机进入）；
- **MicroPython**：REPL 直接显示在计算器屏幕上，用计算器键盘输入。

另有一个 bootloader 负责选择和升级固件，一个 BLE 模块（MS50SFA1 / nRF52832）负责无线传固件和 Python 脚本。没有实机时可用 Renode 模拟器调试。

| 开机方式 | 进入 |
| --- | --- |
| 直接按 `ON` | fx-991CN X 模拟器 |
| 按住 `SHIFT` 再按 `ON` | MicroPython |
| 按住 `MENU` 再按 `ON` | bootloader 升级模式 |

> **ROM 需自备**：卡西欧 ROM 有版权，仓库不包含。编译模拟器固件前，请把 `rom.bin`（256 KiB）放到
> `fx991cnx_emulator/models/fx991cnx/`，详见 [说明](fx991cnx_emulator/README.md)。只编译 bootloader 和 MicroPython 则不需要。

## 目录结构

| 路径 | 用途 |
| --- | --- |
| `Secure/` | STM32 bootloader 和 fx991 app 共用源码 |
| `STM32CubeIDE/Secure/` | 启动文件、链接脚本和少量 CubeIDE 生成支持文件 |
| `Drivers/` | STM32U5 HAL / CMSIS（只保留用到的文件） |
| `fx991cnx_emulator/` | fx991cnx 机型描述，自备 ROM 放这里 |
| `micropython/` | MicroPython 子模块（固定在 v1.29.0-preview-393） |
| `micropython_custom/` | STMCAL 的 MicroPython 板级模板和子模块补丁 |
| `blue/` | MS50SFA1 / nRF52832 BLE UART 桥固件 |
| `tools/` | 构建、烧录、同步和模拟器启动脚本 |
| `simulator/` | Renode 后端和桌面计算器皮肤 |
| `docs/` | 项目文档，如硬件方案 |

硬件初稿见 [docs/hardware_plan.md](docs/hardware_plan.md)。

## Flash 布局

STM32U575 内部 Flash 共 2 MiB：

| 区域 | Secure alias | 物理地址 | 大小 | 用途 |
| --- | --- | --- | --- | --- |
| Bootloader | `0x0C000000` | `0x08000000` | `128 KiB` | 上电选择固件和串口/BLE升级 |
| FX991 app | `0x0C020000` | `0x08020000` | `960 KiB` | 默认计算器/模拟器固件 |
| MicroPython app | `0x0C110000` | `0x08110000` | `768 KiB` | 按住 `SHIFT` 开机进入 |
| MicroPython FS | `0x0C1D0000` | `0x081D0000` | `192 KiB` | MicroPython 内部文件系统 |

bootloader 只允许升级白名单 app 地址：

```text
0x08020000  fx991 app
0x08110000  MicroPython app
```

## 环境准备

### 1. 克隆和子模块

```sh
git clone https://github.com/losehu/vibecal.git
cd vibecal
git submodule update --init micropython
tools/sync_micropython_board.sh
make -C micropython/ports/stm32 BOARD=STMCAL_U575 submodules
```

不要用 `--recursive`：那会拉下 MicroPython 所有平台的依赖（约 1.7 GB），最后一条命令只拉 STM32 需要的几个。

`sync_micropython_board.sh` 会同步 STMCAL 板级文件并打上 `micropython_custom/patches/` 里的补丁。每次重置或更新 `micropython/` 后都要重新运行。

仓库所在路径不能包含空格，否则 `make` 会失败。

### 2. Python 依赖

建议使用虚拟环境：

```sh
python3 -m venv .venv
source .venv/bin/activate
python3 -m pip install -U pip
python3 -m pip install -r requirements.txt
```

根目录依赖包含：

- `pyserial`：串口升级；
- `bleak`：BLE 升级和 BLE 文件上传。

模拟器 UI 还需要 `Pillow` 和带 Tk 的 Python：

```sh
python3 -m pip install Pillow
```

### 3. STM32 工具链

macOS 上推荐安装 STM32CubeIDE 或 STM32CubeProgrammer。`tools/firmware.sh` 会自动查找：

- `arm-none-eabi-gcc`
- `STM32_Programmer_CLI`
- `openocd`

脚本优先使用 STM32CubeIDE 自带的 GNU Arm 工具链；找不到时再使用 `PATH` 里的 `arm-none-eabi-gcc`。

Homebrew 备用安装方式：

```sh
brew install --cask gcc-arm-embedded
brew install open-ocd
```

烧录推荐安装 STM32CubeProgrammer 或 STM32CubeIDE，因为 `STM32_Programmer_CLI` 对 STM32U5 的 STLink 支持最稳。

### 4. BLE 模块工具链

BLE 模块固件在 `blue/`，目标是 Minew MS50SFA1 / nRF52832。构建它需要 Nordic nRF Connect SDK 和 `west`。

安装好 nRF Connect SDK 后：

```sh
cd blue
west build -p always -b nrf52dk/nrf52832 -d build .
cd ..
```

输出文件：

```text
blue/build/zephyr/zephyr.hex
```

## 编译

首次编译 MicroPython 前先编译一次 `mpy-cross`：

```sh
make -C micropython/mpy-cross
```

编译全部 STM32 固件（需要 ROM）：

```sh
tools/firmware.sh build-all
```

分别编译：

```sh
tools/firmware.sh build-bootloader
tools/firmware.sh build-app
tools/firmware.sh build-micropython
```

输出文件：

```text
build/bootloader/stmcal_bootloader.elf
build/bootloader/stmcal_bootloader.bin

build/app/stmcal_app.elf
build/app/stmcal_app.bin

build/micropython/firmware.elf
build/micropython/firmware.bin
```

指定并行数：

```sh
MAKE_JOBS=8 tools/firmware.sh build-all
```

清理构建产物：

```sh
tools/firmware.sh clean
```

## 首次烧录

第一次烧录建议用 STLink，把三个 STM32 固件槽都写进去：

```sh
tools/firmware.sh stlink-bootloader
tools/firmware.sh stlink-app
tools/firmware.sh stlink-micropython
```

写入地址：

```text
bootloader    -> 0x08000000
fx991 app     -> 0x08020000
micropython   -> 0x08110000
```

`stlink-*` 命令会先编译对应固件，再调用 `STM32_Programmer_CLI` 烧录；如果失败，会尝试 OpenOCD。

STLink 参数：

```sh
STLINK_FREQ=24000 tools/firmware.sh stlink-app
STLINK_VERIFY=0 tools/firmware.sh stlink-app
```

默认 `STLINK_FREQ=48000`，默认开启 verify。烧录不稳定时先降到 `24000` 或 `8000`。

首次烧录后检查：

- 正常开机进入 fx991 模拟器；
- 按住 `SHIFT` 开机进入 MicroPython；
- 按住 `MENU` 开机进入 bootloader 升级模式。

## 串口升级

按住 `MENU` 开机进入 bootloader。

更新 fx991 app：

```sh
tools/firmware.sh serial-app
tools/firmware.sh serial-app /dev/tty.usbserial-XXXX
```

更新 MicroPython：

```sh
tools/firmware.sh serial-micropython
tools/firmware.sh serial-micropython /dev/tty.usbserial-XXXX
```

如果只检测到一个串口，脚本会自动选择；如果检测到多个串口，会列出来让你选。

## BLE 升级

BLE 升级使用同一套 bootloader 协议，只是通过 MS50SFA1 做 UART 桥。

MS50SFA1 和 STM32 USART3 连接：

```text
MS50SFA1 P0.03 / BTX  -> STM32 PC11 / USART3_RX
MS50SFA1 P0.04 / BRX  <- STM32 PC10 / USART3_TX
GND                   <-> GND
```

更新 fx991 app：

```sh
tools/firmware.sh ble-app
```

更新 MicroPython：

```sh
tools/firmware.sh ble-micropython
```

流程：

1. 按住 `MENU` 开机进入 STM32 bootloader。
2. 确认 MS50SFA1 已上电并广播 `MS50SFA1`。
3. 在电脑上运行 `ble-app` 或 `ble-micropython`。

## MicroPython 文件上传

进入 MicroPython：

```text
按住 SHIFT 不放，再按 ON 开机；看到 MicroPython 画面后松开 SHIFT。
```

上传电脑上的 Python 文件为 `/flash/main.py`：

```sh
tools/firmware.sh mpy-file path/to/main.py
```

串口上传顺序：

1. 先运行 `tools/firmware.sh mpy-file path/to/main.py`。
2. 终端提示 `waiting for MicroPython upload mode` 后，在计算器 REPL 里按 `MENU`。
3. 屏幕显示 `MPY file upload` 和 `UART3/BLE wait...` 后等待完成。

BLE 上传顺序：

1. 在 MicroPython REPL 里先按 `MENU`。
2. 固件会通过 PB15 重启 MS50SFA1，屏幕显示 `MPY file upload`、`BLE reset...`、`UART3/BLE wait...`。
3. 再运行：

```sh
tools/firmware.sh ble-mpy-file path/to/main.py
```

上传协议包含长度和 CRC32，校验通过后才写入 `/flash/main.py`。上传中按 `AC` 会取消上传并关闭 BLE 电源。

## BLE 模块烧录

构建：

```sh
cd blue
west build -p always -b nrf52dk/nrf52832 -d build .
cd ..
```

用 STLink 烧录 nRF52832：

```sh
openocd -f interface/stlink.cfg -f target/nrf52.cfg \
  -c "init; reset halt; nrf5 mass_erase; program blue/build/zephyr/zephyr.hex verify reset exit"
```

BLE 模块固件默认：

- 设备名：`MS50SFA1`
- UART：`921600 8N1`
- BLE 服务：Nordic UART Service
- 命令模式支持 `STATUS`、`MODE ON`、`MODE OFF`、`DISCONNECT`

更多信息见 [blue/README.md](blue/README.md)。

## MicroPython 开发提示

键盘常用映射：

- `=`：Enter
- `DEL`：Backspace
- `AC`：Ctrl-C / 取消当前长运算
- `ON`：Ctrl-D
- `ALPHA` / `SHIFT`：修饰下一次按键

板级模块：

```python
import stmcal

stmcal.scan()         # 7 x 7 键盘矩阵
stmcal.pressed(5, 5)  # SHIFT
stmcal.on()           # ON 键
```

USART3 可在 Python 程序里做数据通信：

```python
from machine import UART

uart = UART(3, 921600)
uart.write("hello\r\n")
```

## 模拟器

Renode 后端需要 Renode 1.16.1 或更新版本。

只启动 Renode：

```sh
tools/run_renode_simulator.sh
```

启动桌面计算器皮肤：

```sh
tools/run_simulator.sh
```

模拟器 UI 依赖 `tkinter` 和 `Pillow`。如果 `tools/run_simulator.sh` 找不到可用 Python，会给出缺失项提示。

更多信息见 [simulator/README.md](simulator/README.md)。

## 常用流程

新机器准备：

```sh
git submodule update --init micropython
tools/sync_micropython_board.sh
make -C micropython/ports/stm32 BOARD=STMCAL_U575 submodules
python3 -m pip install -r requirements.txt
```

完整编译检查：

```sh
tools/firmware.sh build-all
```

第一次刷整机：

```sh
tools/firmware.sh stlink-bootloader
tools/firmware.sh stlink-app
tools/firmware.sh stlink-micropython
```

之后常用更新：

```sh
tools/firmware.sh serial-app
tools/firmware.sh serial-micropython
tools/firmware.sh ble-mpy-file path/to/main.py
```

## 故障排查

### 按住 SHIFT 还是进 fx991

先确认 bootloader、fx991 app 和 MicroPython 都是当前版本：

```sh
tools/firmware.sh stlink-bootloader
tools/firmware.sh stlink-app
tools/firmware.sh stlink-micropython
```

按键方式要先按住 `SHIFT`，再按 `ON`。看到 MicroPython 画面后再松开。

### MicroPython 提示 can't mount flash

MicroPython 文件系统分区是 `0x081D0000..0x08200000`。先重刷当前 MicroPython：

```sh
tools/firmware.sh stlink-micropython
```

### BLE 文件上传一直等待

按这个顺序排查：

- 确认计算器已经在 MicroPython REPL；
- 先在计算器上按 `MENU` 进入上传界面；
- 等屏幕显示 `BLE reset...` 和 `UART3/BLE wait...` 后再运行 `ble-mpy-file`；
- 确认 MS50SFA1 广播名是 `MS50SFA1`；
- 仍失败时按 `AC` 取消，重新进入上传模式。

### STLink 烧录不稳定

降低频率：

```sh
STLINK_FREQ=8000 tools/firmware.sh stlink-app
```

必要时临时关闭 verify：

```sh
STLINK_VERIFY=0 tools/firmware.sh stlink-app
```

## 清理规则

仓库只保留源码、脚本、文档和必要模板。不入库的内容包括：

- `build/`、`blue/build/` 等构建输出；
- `.cache/`、`.metadata/`、`.vscode/` 等本地工具状态；
- `__pycache__/`、`*.pyc`；
- `*.o`、`*.elf`、`*.bin`、`*.map` 等编译产物；
- 临时备份文件 `*.bak`；
- 卡西欧 ROM（`rom.bin`）和面板图（`interface.png`）。

## 第三方代码与许可

- `Secure/Core/Src/fx991cnx/`：移植自 CasioEmuX，GPLv3，见 [LICENSE.txt](fx991cnx_emulator/LICENSE.txt)；
- `Drivers/`：STMicroelectronics HAL / CMSIS，许可见各目录下的 LICENSE；
- `micropython/`：MicroPython，MIT。

本项目与卡西欧、得力无关，相关名称和商标归各自权利人所有。
