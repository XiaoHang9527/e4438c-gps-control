# E4438C GPS 场景控制

Windows 桌面工具，用于通过局域网操作配有实时 MS-GPS Option 409 的 Agilent E4438C。支持设置仪表 IPv4、启停 GPS 场景、调整并回读输出功率、导入与导出 REV B 场景，以及查看已播放时长和总时长。

## 下载与使用

从 [GitHub Releases](https://github.com/XiaoHang9527/e4438c-gps-control/releases) 下载 `E4438C_GPS_v7.exe`。将电脑与仪表接入同一仪表网络，打开程序后在「仪表 IP」中填写设备地址，点击「连接」，然后从列表选择场景。详细步骤见[使用说明](docs/使用说明.md)。

v7 为 7.0.0.0，交付的 EXE 未签名，Windows 可能显示 SmartScreen 提示。发布附件中的 `update.json` 记录文件大小和 SHA-256，可用仓库里的 `scripts/Test-GpsExecutable.ps1` 核对文件。

## 从源码构建

在 64 位 Windows 上用 PowerShell 运行以下命令。脚本使用 Windows 自带的 .NET Framework C# 编译器。程序和测试工具不依赖 NuGet 包。

```powershell
.\scripts\Build-GpsControl.ps1
.\build\E4438C_GPS_v7.exe
```

本地模拟回归需要 Python 3.10 或更新版本。测试用临时目录和本机模拟仪表，覆盖启停、功率回读、场景传输、长场景计时及界面状态。

```powershell
.\scripts\Build-GpsControl.ps1 -WithTests
python -B .\tests\check_gps_control.py
```

## 文件说明

| 位置 | 内容 |
| --- | --- |
| [src/](src/) | WinForms 界面、仪表 SCPI 与 FTP 通信、在线更新 |
| [scripts/](scripts/) | 编译、生成更新清单和检查 EXE |
| [tests/](tests/) | 本机模拟仪表、回归和实机点检入口 |
| [scenarios/](scenarios/) | REV B 场景生成和离线校验脚本 |
| [docs/](docs/) | 使用说明与发布维护流程 |

场景生成工具需要自行提供参考场景与 RINEX 数据。所需文件及本地生成方式见[场景工具说明](scenarios/README.md)。
