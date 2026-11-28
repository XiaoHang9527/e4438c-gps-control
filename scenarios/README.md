# REV B 场景生成

这里保存用于本机准备场景的 Python 源码。适用的场景文件为 E4438C 实时 MS-GPS REV B。自备有权使用的输入，放在 `scenarios/inputs/`。

| 输入文件 | 用途 |
| --- | --- |
| `HAWAII` | 仪表中取得的原始半小时参考场景，提供记录样本、场景头和广播页面 |
| `auto1410.07n` | 12 和 24 小时生成所用的历史 RINEX 导航数据 |

仪表文件、历史导航数据副本和生成的二进制场景留在本地。以下命令在仓库根目录执行，生成结果位于 `scenarios/generated/`。如果已有同名场景，脚本会做字节比较。 `--verify-only` 要求已有目标文件且只做核对。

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
