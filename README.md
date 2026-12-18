# CPU 温度监视 · CpuTempMonitor

一个 37 KB 的 Windows 小工具：实时显示 CPU 温度、负载、频率，四色分级、2 分钟曲线，并把数据**逐行落盘**——机器突然断电重启后，你能知道它死之前最后是几度。

![界面截图](assets/screenshot.png)

> 仓库：<https://github.com/chengxixian/cpu-temp-monitor>  
> 下载：[Releases · v1.0.0](https://github.com/chengxixian/cpu-temp-monitor/releases)

---

## 为什么写这个

我自己的笔记本出现了「瞬间黑屏 → 风扇还在转 → 自动重启 → 没有蓝屏、没有 dump、事件日志里只有一条 `Kernel-Power 41`，且所有字段都是 0」的故障。

这种故障发生在操作系统**之下**，Windows 什么都不会记录。唯一能留下的线索，是「死之前那一刻的温度」——所以这个工具的核心不是"看温度"，而是**每一秒都把温度写进磁盘并立即 flush**，让下一次复位也有据可查。

如果你也遇到「莫名重启、查不到原因」，它可以帮你判断是不是散热把 CPU 顶到了保护温度。

---

## 功能

- **实时温度**：大字显示，四色分级（正常 / 空载偏高 / 高温 / 临界）
- **2 分钟曲线**：自绘，带 60℃、88℃ 两条阈值参考线
- **负载 / 频率**：`GetSystemTimes` 差分算负载，`% Processor Performance` × 基频算频率
- **峰值记录**：本次运行最高温度 + 发生时刻
- **CSV 取证日志**：每秒一行，`AutoFlush` 落盘；超过 5 MB 自动轮转为 `.csv.1`
- **托盘 / 置顶**：最小化到托盘，可设窗口置顶
- **零依赖**：单文件 exe，不需要 .NET SDK、不需要运行库安装

---

## 直接使用

从 [Releases](https://github.com/chengxixian/cpu-temp-monitor/releases) 下载 `CpuTempMonitor.exe`，或直接双击仓库里的 `dist/CpuTempMonitor.exe` 即可。

| 操作 | 说明 |
|---|---|
| `开始记录 / 记录中` | 开关 CSV 取证日志，默认关闭 |
| `置顶` | 窗口保持最前 |
| `重置峰值` | 清空峰值与曲线 |
| 最小化 | 收到系统托盘，双击图标恢复 |
| 右键托盘图标 | 显示窗口 / 开停记录 / 退出 |

### 命令行参数

```bat
CpuTempMonitor.exe --log
```

带 `--log` 启动会**立刻开始写日志**——适合丢进「启动」文件夹或计划任务，让机器每次开机都自动取证。

> 开机自动记录：`Win+R` → `shell:startup` → 把 exe 的快捷方式放进去 → 快捷方式属性里目标改成
> `"C:\path\CpuTempMonitor.exe" --log`

---

## 从源码编译

**不需要安装任何东西**，用 Windows 自带的 .NET Framework 编译器：

```bat
git clone https://github.com/chengxixian/cpu-temp-monitor.git
cd cpu-temp-monitor
build.bat
```

输出：`dist\CpuTempMonitor.exe`

要求：Windows 7 SP1 及以上，带 .NET Framework 4.x（Win10/11 系统自带）。
`build.bat` 会自动在 `Framework64` / `Framework` 两个目录里找 `csc.exe`。

---

## 数据从哪来

| 指标 | 来源 | 说明 |
|---|---|---|
| 温度 | 性能计数器 `Thermal Zone Information\Temperature` | 固件上报的开尔文值，减 273.15 |
| 温度（回退） | WMI `MSAcpi_ThermalZoneTemperature` | 部分机型只暴露这一路 |
| 负载 | `GetSystemTimes()` 差分 | 不依赖 WMI，开销极低 |
| 频率 | `Processor Information\% Processor Performance` × 基频 | 基频读注册表 `HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0` 的 `~MHz` |

### 关于温度的准确性

- 这是 **ACPI 热区**温度，不是 AMD 的 `Tdie`/`Tctl`。通常比真实核心温度**低几度**，但趋势一致，用来判断"过热了没有"足够。
- 如果显示 `N/A`，说明你的固件没把热区暴露给系统。这种情况请用 HWiNFO64 的 Sensors 页。
- 想拿最准的数值做对比，建议同时跑 HWiNFO64，看 `CPU (Tctl/Tdie)` 与 `CPU Package Power`。

---

## 温度阈值怎么定的

| 区间 | 状态 | 含义 |
|---|---|---|
| < 60℃ | 正常 | 空闲温度健康 |
| 60 ~ 74℃ | 空载偏高 | 空闲就这个温度，说明散热已经开始劣化 |
| 75 ~ 87℃ | 高温 | 负载下会触发降频，性能受损 |
| ≥ 88℃ | 临界 | 再往上就可能触发保护性复位（瞬间黑屏重启） |

> 参考：一台散热正常的轻薄游戏本，**空载应落在 45~55℃**；从空载到 95℃ 至少需要 30~60 秒的持续负载才合理。
> 如果你的机器"空载 60℃ 以上 + 几秒就能冲到 90℃"，基本可以判定为硅脂干涸或灰尘堵塞。

---

## CSV 格式

`dist/logs/cpu-temp-YYYYMMDD.csv`（exe 所在目录不可写时自动退到 `%LOCALAPPDATA%\CpuTempMonitor\logs`）

```csv
time,kelvin,celsius,load_percent,clock_ghz
2026-12-05 01:38:06,332.00,58.9,13,4.80
2026-12-05 01:38:07,331.00,57.9,8,4.84
```

直接拖进 Excel 或：

```python
import pandas as pd
df = pd.read_csv("cpu-temp-20261205.csv", parse_dates=["time"])
print(df.tail(20))          # 复位前最后的读数
df.plot(x="time", y="celsius")
```

**判断方法**：机器复位后重启，打开前一天的 CSV 看最后 10~30 行——
- 如果最后几行温度冲到 88~100℃ 然后戛然而止 → 过热保护
- 如果最后几行还是 60℃ 左右平静地断掉 → 不是过热，去查供电/主板

---

## 已知限制

- 只读取 **ACPI 热区**，不是内核传感器；部分平台不暴露，会显示 `N/A`
- 按系统 DPI 缩放；多显示器不同缩放比例时不会跟随切换
- exe 未做代码签名，首次运行可能弹 SmartScreen，选「更多信息 → 仍要运行」
- 只支持 Windows（依赖 `csc.exe` + WinForms）

---

## 许可

MIT，见 [LICENSE](LICENSE)。随便改、随便发，保留版权声明即可。

---

## 相关

如果你也在排查"莫名重启"，这套排查顺序可能有用：

1. 看事件日志 `Kernel-Power 41` 的 `BugcheckCode`：非 0 → 蓝屏，去查 dump；恒为 0 → 硬复位，往下走
2. 看 `C:\Windows\Minidump` 有没有文件；空 → 系统没来得及写，属于 CPU 直接被复位
3. 看 `WHEA-Logger` 有没有 18/17；有 → 硬件错误上报，查内存/PCIe
4. **用本工具记录温度**，复现后看最后几行
5. 空载温度和 10 秒内的升温速度，是判断散热是否失效最快的指标