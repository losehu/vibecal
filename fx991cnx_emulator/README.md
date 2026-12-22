# fx-991CN X 模型文件

固件里的模拟器核心在 `Secure/Core/Src/fx991cnx/`，移植自 CasioEmuX（GPLv3，见 [LICENSE.txt](LICENSE.txt)）。
这里只放机型描述文件：`model.lua` 和 `mem-spans.txt`。

以下文件有版权，**不随仓库分发**，请自行准备后放到 `models/fx991cnx/`：

| 文件 | 用途 |
| --- | --- |
| `rom.bin` | fx-991CN X ROM，256 KiB（262144 字节），编译 fx991 app 必需 |
| `interface.png` | 计算器面板图，仅桌面模拟器皮肤需要 |

两个文件都已在 `.gitignore` 中，不会被误提交。
