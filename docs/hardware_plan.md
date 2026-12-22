# STMCAL 初步硬件方案

本文档整理当前固件已经依赖的硬件接口，用于第一版原理图、PCB 和 BOM 讨论。标注为“待确认”的项目需要结合实际 LCD、键盘 FPC、电源板或样机测量继续收敛。

## 1. 项目目标

STMCAL 是基于 STM32U575RI 的计算器主板方案，目标是在类 ClassWiz / fx-991CNX 形态上运行：

- fx991cnx 模拟器固件；
- MicroPython 固件；
- bootloader / 菜单升级固件；
- 通过 BLE UART 桥进行固件传输和脚本上传。

第一版硬件优先保证 LCD、键盘、电源保持、BLE 串口和调试下载链路稳定，外部 Flash 作为扩展存储预留和验证。

## 2. 系统组成

| 模块 | 初步方案 |
| --- | --- |
| 主控 | STM32U575RI，3.3 V，160 MHz |
| 显示 | D991CN / ClassWiz 类 192 x 64 LCD，8 位并口 |
| 键盘 | 7 x 7 矩阵键盘，独立 ON 键 |
| 无线 | MS50SFA1 / nRF52832 BLE UART 模块 |
| 存储 | W25Q128 外部 SPI / OSPI Flash，16 MiB |
| 电源 | 电池输入，3.3 V 系统电源，MCU 控制电源保持 |
| 调试 | STM32 SWD，BLE 模块 SWD 建议预留 |

## 3. 主控与启动

主控固件配置：

| 项目 | 初步方案 |
| --- | --- |
| MCU | STM32U575RI |
| HSE | 25 MHz，PLL 到 160 MHz |
| RTC | 使用 LSI，不使用 LSE |
| USB | 当前固件关闭 USB |
| MicroPython REPL | LCD + 计算器键盘 |
| 通信口 | USART3 用于 BLE / 数据通信 |

RTC 使用 LSI 的原因是 PC14、PC15 已分配给键盘列，不能再作为 LSE 晶振脚使用。

内部 Flash 分区：

| 区域 | Secure alias | 物理地址 | 大小 |
| --- | --- | --- | --- |
| Bootloader | 0x0C000000 | 0x08000000 | 128 KiB |
| FX991 app | 0x0C020000 | 0x08020000 | 960 KiB |
| MicroPython app | 0x0C110000 | 0x08110000 | 768 KiB |
| MicroPython FS | 0x0C1D0000 | 0x081D0000 | 192 KiB |

启动按键：

| 按键 | 行列 / 引脚 | 功能 |
| --- | --- | --- |
| 普通开机 | ON / PA15 | 进入 fx991 app |
| SHIFT 开机 | row5 col5 | 进入 MicroPython |
| MENU 开机 | row6 col2 | 进入 bootloader |

## 4. 电源方案

初步电源架构：

- 电池输入经过稳压得到 3.3 V 系统电源。
- `PWR_HOLD` 由 MCU 拉高维持系统上电，关机时 MCU 拉低释放保持电路。
- `LCD_EN` 控制 LCD 相关电源或使能。
- `BLE_POWER` 控制 BLE 模块供电，脚本上传或 BLE 传输结束后可以关闭 BLE。
- `PA1_BAT_ADC` 采样电池电压。

关键电源信号：

| 信号 | STM32 引脚 | 方向 | 初步用途 |
| --- | --- | --- | --- |
| PWR_HOLD | PB14 | 输出 | 拉高保持整机供电，拉低关机 |
| LCD_EN | PA8 | 输出 | LCD 电源 / 偏压使能 |
| BLE_POWER | PB15 | 输出 | BLE 模块电源控制 |
| PA1_BAT_ADC | PA1 / ADC1_IN6 | 输入 | 电池电压采样 |

电池 ADC 按当前固件折算：

- ADC 参考电压按 3.3 V 计算；
- 串联电阻暂按 330 kOhm；
- 下拉电阻暂按 1 MOhm；
- 输入电压换算为 `ADC电压 * (330k + 1M) / 1M`。

待确认：

- 电池类型和充电方案；
- 3.3 V 稳压器型号、静态电流和峰值电流；
- `PWR_HOLD` 的具体保持电路；
- LCD 偏压是否由原 LCD 模组自带；
- 关机后 BLE、LCD、电池分压是否造成额外漏电。

## 5. LCD 接口

当前固件按 8 位并口驱动 LCD：

| LCD 信号 | STM32 引脚 |
| --- | --- |
| LCD_D0 | PB2 |
| LCD_D1 | PB3 |
| LCD_D2 | PB4 |
| LCD_D3 | PB5 |
| LCD_D4 | PB6 |
| LCD_D5 | PB7 |
| LCD_D6 | PB8 |
| LCD_D7 | PB10 |
| LCD_EN | PA8 |
| LCD_CS | PA10 |
| LCD_RST | PA11 |
| LCD_RS | PA12 |
| LCD_RD | PC2 |
| LCD_WR | PC3 |
| LCD_DIR | PD2 |
| LCD_OE | PB13 |

LCD 侧需要确认协议、电平、复位时序、偏压需求、FPC 引脚顺序和连接器方向。

注意：`PB3`、`PB4` 当前同时出现在 LCD 数据线和键盘行定义中，画板前必须确认这是设计复用、固件历史遗留，还是 pins.csv 需要修正。

## 6. 键盘接口

矩阵键盘按 7 行 7 列扫描，外加独立 ON 键。

| 键盘行 | STM32 引脚 |
| --- | --- |
| KEY_ROW0 | PA9 |
| KEY_ROW1 | PB3 |
| KEY_ROW2 | PA5 |
| KEY_ROW3 | PB4 |
| KEY_ROW4 | PC6 |
| KEY_ROW5 | PC7 |
| KEY_ROW6 | PC8 |

| 键盘列 | STM32 引脚 |
| --- | --- |
| KEY_COL0 | PC9 |
| KEY_COL1 | PC0 |
| KEY_COL2 | PC1 |
| KEY_COL3 | PC12 |
| KEY_COL4 | PC13 |
| KEY_COL5 | PC14 |
| KEY_COL6 | PC15 |

独立按键：

| 信号 | STM32 引脚 | 用途 |
| --- | --- | --- |
| KEY_ON | PA15 | 开机 / 唤醒 |

当前固件用到的关键键位：

| 功能 | 行列 |
| --- | --- |
| AC | row4 col3 |
| SHIFT | row5 col5 |
| MENU | row6 col2 |

## 7. BLE UART

BLE 模块初步采用 MS50SFA1 / nRF52832，运行 BLE UART 桥固件。

| BLE 模块 | STM32 | 说明 |
| --- | --- | --- |
| P0.03 / BTX | PC11 / USART3_RX | BLE 发，STM32 收 |
| P0.04 / BRX | PC10 / USART3_TX | STM32 发，BLE 收 |
| VCC | BLE_POWER 控制后的 3.3 V | MCU 可断电 |
| GND | GND | 共地 |

硬件建议：

- BLE 模块附近预留天线净空；
- UART 线上预留串阻位置；
- 预留 BLE 模块 SWDIO、SWCLK、GND、VTref；
- `BLE_POWER` 断电后避免 UART 引脚反向供电。

## 8. 外部 Flash

外部 Flash 初步为 W25Q128，容量 16 MiB。当前固件通过 OCTOSPI1 以单线 SPI 命令访问，并包含 JEDEC ID、擦写和速度测试。

| Flash 信号 | STM32 引脚 | 说明 |
| --- | --- | --- |
| CLK | PA3 | OCTOSPI1_CLK |
| CS# | PA4 | OCTOSPI1_NCS |
| HOLD# / IO3 | PA6 | 上拉 |
| WP# / IO2 | PA7 | 上拉 |
| DO / MISO / IO1 | PB0 | 数据输入 |
| DI / MOSI / IO0 | PB1 | 数据输出 |

待确认第一版是否贴装 W25Q128，还是仅预留焊盘；若后续需要 Quad SPI，需要确认 IO2/IO3 的驱动策略。

## 9. 调试接口

| 信号 | STM32 引脚 |
| --- | --- |
| SWDIO | PA13 |
| SWCLK | PA14 |
| NRST | 建议引出 |
| VTref | 3.3 V |
| GND | GND |

建议额外预留 PC10、PC11、PWR_HOLD、LCD_EN、BLE_POWER、PA1_BAT_ADC 测试点。

## 10. 初步 BOM

| 模块 | 初步器件 / 规格 | 备注 |
| --- | --- | --- |
| MCU | STM32U575RI | 与当前固件板级配置一致 |
| BLE | MS50SFA1 / nRF52832 | 运行 BLE UART 桥固件 |
| 外部 Flash | W25Q128 | 16 MiB，SPI / OSPI |
| LCD | D991CN / ClassWiz 类 192 x 64 LCD | 需确认 FPC 和偏压 |
| 键盘 | 7 x 7 矩阵 + ON 键 | 需确认原机键盘膜或自制键盘 |
| 稳压 | 3.3 V LDO 或 DCDC | 低静态电流优先 |
| 电源保持 | PMOS / load switch / EN 锁存电路 | 由 PB14 控制 |
| 电池采样 | 330 kOhm + 1 MOhm 分压 | 当前固件换算值 |
| 调试 | SWD 焊盘 / 排针 | STM32 必留，BLE 建议预留 |

## 11. 第一版风险清单

- LCD 的真实协议、偏压和 FPC 引脚需要尽快确认。
- `PB3`、`PB4` 同时被标为 LCD 数据线和键盘行，必须在画板前确认。
- 电源保持电路决定关机可靠性和待机漏电，需要先画最小验证电路。
- BLE 断电时 UART 引脚可能反向供电，需要在原理图上处理。
- 电池 ADC 分压会有静态耗电，可考虑改为高阻、受控分压或加 MOS 控制。
- PC14、PC15 已用于键盘列，硬件不能再放 LSE 晶振。
- 当前 USB 关闭，后续若需要 USB 下载或充电通信，需要重新分配引脚和固件配置。

## 12. 下一步

1. 根据 LCD/FPC 实物确认 LCD 引脚表和电气需求。
2. 确认键盘矩阵真实行列，解决 PB3/PB4 与 LCD 复用疑点。
3. 画电源保持、电池采样、BLE 供电三块最小原理图。
4. 确认是否贴装 W25Q128，以及是否仅使用单线 SPI。
5. 形成第一版原理图检查表，再进入 PCB 布局。
