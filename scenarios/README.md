# REV B 场景生成

这里保存用于本机准备场景的 Python 源码。适用的场景文件为 E4438C 实时 MS-GPS REV B。

## 下载现成场景

[v7.0.0 Release](https://github.com/XiaoHang9527/e4438c-gps-control/releases/tag/v7.0.0) 提供原始参考场景 `HAWAII` 和生成的 `KONA2H`、`KONA12H`、`KONA24H`。四者场景头记录的坐标相同（纬度 19.818888、经度 −155.988055，高度 100 米），场景起始日期时间为 `2007-05-21 01:00:00`。文件头中的时长分别为 00:30:00、02:00:00、12:00:00 和 24:00:00。

文件没有扩展名，使用控制程序的「导入场景」即可上传。请保留原名，并对照同一 Release 的 `GPS-SHA256SUMS.txt` 核对 SHA-256。`HAWAII` 来自仪表原始参考场景，另外三个文件由本项目生成。它们用于同轴传导或屏蔽环境中的接收机测试。各场景的实机验证范围见[使用说明](../docs/使用说明.md#当前验证)。

## 重新生成

将 Release 下载的 `HAWAII` 及自行准备的有权使用的 RINEX 数据放在 `scenarios/inputs/`。

| 输入文件 | 用途 |
| --- | --- |
| `HAWAII` | 仪表中取得的原始半小时参考场景，提供记录样本、场景头和广播页面 |
| `auto1410.07n` | 12 和 24 小时生成所用的历史 RINEX 导航数据 |

四个二进制场景通过 Release 附件独立分发；其它仪表参考样本和历史导航数据副本留在本地。以下命令在仓库根目录执行，生成结果位于 `scenarios/generated/`。如果已有同名场景，脚本会做字节比较。 `--verify-only` 要求已有目标文件且只做核对。

```powershell
python -B .\scenarios\make_rev_b_2hr.py
python -B .\scenarios\make_kona12h.py --hours 12
python -B .\scenarios\make_kona12h.py --hours 24
python -B .\scenarios\make_kona12h.py --hours 24 --verify-only
```

| 源码 | 职责 |
| --- | --- |
| `make_rev_b_2hr.py` | 生成和校验 `KONA2H` |
| `make_kona12h.py` | 生成或复验 `KONA12H`、`KONA24H` |
| `gps_rinex2.py` | 解析导航数据与编码星历 |
| `rev_b_geometry.py` | REV B 读取、解码和几何计算 |
| `check_kona2h_geometry.py` | 检查生成的 `KONA2H` 场景几何 |

第三方格式参考见 [Keysight 用户指南](https://www.keysight.com/pa/en/assets/9018-01484/user-manuals/9018-01484.pdf)与 [gps-sdr-sim 上游项目](https://github.com/osqzss/gps-sdr-sim)。
