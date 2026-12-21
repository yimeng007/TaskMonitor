# TaskMonitor

> **个人修改版 · 非上游发布** —— 基于 [linesoft2/TaskMonitor](https://github.com/linesoft2/TaskMonitor) `v2026.11.7.1`
>
> **当前版本 `2026.12.21.2`**　｜　**[⬇ 下载安装包](https://github.com/yimeng007/TaskMonitor/releases)**
>
> **系统要求：Windows 10（1607+）/ Windows 11，64 位。** Windows 7 / 8 / 8.1 与 ARM64 不支持。
>
> 包内含 `版本说明-YYYY.MM.DD.N.md` 与两份 `【必读】` 文档（`使用说明` / `流量统计`，各含 `.md` 与 `.html`）。
> 其中 `流量统计` 在仓库里也有一份（[流量统计说明.md](流量统计说明.md)）；`使用说明` 与 `版本说明` 只在包里。

**通过常驻的任务栏视图或悬浮窗**，从进程维度实时监测系统负载情况。

<p align="center">
  <img src="assets/header.webp" alt="TaskMonitor">
</p>

<p align="center">
  <a href="https://github.com/yimeng007/TaskMonitor/releases"><img src="https://img.shields.io/github/v/release/yimeng007/TaskMonitor?color=F4A8B4&label=%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC&logo=github" alt="最新版本"></a>
  <a href="https://github.com/yimeng007/TaskMonitor/releases"><img src="https://img.shields.io/github/downloads/yimeng007/TaskMonitor/total?color=9F7AEA&label=%E4%B8%8B%E8%BD%BD%E9%87%8F" alt="下载量"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/yimeng007/TaskMonitor?color=blue&label=%E5%BC%80%E6%BA%90%E8%AE%B8%E5%8F%AF&logo=apache" alt="开源许可"></a>
  <a href="https://github.com/yimeng007/TaskMonitor/commits/main"><img src="https://img.shields.io/github/commit-activity/t/yimeng007/TaskMonitor?color=638e66&label=%E6%80%BB%E6%8F%90%E4%BA%A4&logo=github" alt="总提交"></a>
  <a href="https://github.com/yimeng007/TaskMonitor/graphs/contributors"><img src="https://img.shields.io/github/contributors/yimeng007/TaskMonitor?color=blue&label=%E8%B4%A1%E7%8C%AE%E8%80%85&logo=github" alt="贡献者"></a>
</p>

## 制作背景

当有程序跑高负载任务、或系统卡顿时，我们常需要看系统负载，还想定位到具体哪个程序在占用。
TaskMonitor 由此诞生：常驻任务栏展示五个维度的负载；点开任意一项能看详情与该维度的高占用进程。

## 下载认准这里

| 仓库 | 是什么 | 要不要下载 |
| --- | --- | --- |
| [**yimeng007/TaskMonitor**](https://github.com/yimeng007/TaskMonitor) ← 你在这里 | **正式发布仓**：日常用这个 | ✅ **装包只从这里下** |
| [linesoft2/TaskMonitor](https://github.com/linesoft2/TaskMonitor) | **上游原版**（作者双霖） | 可以，但本版修过的坑它没有 |

一句话：**下载认准这里**；上游那份是原版，不含本分支的修复。

**本版有没有更新**：打开程序 → **设置 → 通用 → 检查更新** → 看到结果后按提示操作。

> 更新检查**默认关闭**，也不会弹窗或强制提醒；你在设置里打开后，程序才会在启动时静默查一次。
> 查的是**本分支**（yimeng007/TaskMonitor），只看这个修改版有没有新版；
> 上游官方有没有更新，需要你自己去 linesoft2/TaskMonitor 看（程序的「关于」页底部有跳转）。

---

> 用得顺手的话，点一下右上角的 **Star ⭐** —— 个人维护的项目，这是最直接的鼓励。

## 文档导航

| 想了解 | 去看 |
| --- | --- |
| 这一版改了什么（完整 26 条 + 历史各版） | [改动清单.md](改动清单.md) |
| 哪个版本发过什么（时间线） | [CHANGELOG.md](CHANGELOG.md) |
| 为什么某些值显示 `--`、显卡对照、安装被拦 | [已知限制.md](已知限制.md) |
| 流量怎么算、代理那两层怎么区分 | [流量统计说明.md](流量统计说明.md) |
| 日志在哪、怎么读、诊断包怎么导 | [日志与配置说明.md](日志与配置说明.md) |
| 许可、免责、数据外发、自己编译与再分发 | [许可与免责说明.md](许可与免责说明.md) |

## 特色

- 单文件，接近 native 级渲染，极低资源占用
- 仅依赖 Windows 内置的 .NET Framework 4.8，无需装第三方 runtime
- Fluent2（WinUI）风格，贴近系统原生 UI
- 采样方式与计算口径对齐 Windows 任务管理器
- 提权方式、单文件打包、数据目录规则**沿用上游做法**；与上游行为不一致时，以上游为准
- 支持 Clash / Mihomo 集成，可采集经代理后的进程网速
- 纯 Win32 接口，无驱动、无 Ring0 采集
- 完全免费、非盈利、开源（Apache-2.0）

## 安装 & 使用

**免安装**：解压后双击 `task_monitor.exe`。首次运行会请求管理员权限 ——
按进程统计流量依赖 Windows 的 SRUM 接口，普通权限读不到。

首次运行有一个简短引导：选位置（或悬浮窗）、是否开机自启。
**点「跳过」不改任何设置**，之后可在设置里随时调整。

**数据放在哪**：`settings.yaml` / `net_history.json` / `logs` 默认跟 exe 同目录（便携）。
若 exe 单独放在桌面 / 下载 / 临时目录 / 盘符根，会自动改存到下面这个目录，
并把旧配置复制过去（不删原件）：

```
%LOCALAPPDATA%\TaskMonitor
```

**怎么打开它**（三种都行，挑一个）：

| 想怎么开 | 粘什么 | 粘到哪儿 |
| --- | --- | --- |
| 最快 | `%LOCALAPPDATA%\TaskMonitor` | 按 **Win+R** 弹出的「运行」框，回车 |
| 不想记快捷键 | `%LOCALAPPDATA%\TaskMonitor` | 任意文件夹窗口顶部的**地址栏**，回车 |
| 已经在命令行 | `explorer %LOCALAPPDATA%\TaskMonitor` | **cmd** 或 **PowerShell** 窗口，回车 |

```
explorer %LOCALAPPDATA%\TaskMonitor
```

> 别粘到浏览器地址栏（会被当成网址去搜）。三条都不用装任何东西。

怎么找到它、为什么这么设计、哪些文件删了不影响 → **[日志与配置说明.md](日志与配置说明.md)**

**第一次运行被系统拦了？** 常见几类：SmartScreen 蓝窗口、UAC「管理员已阻止」、
Win11「智能应用控制」、杀软弹窗。逐条处理办法见
[已知限制.md 第七章](已知限制.md#七安装时被系统拦截怎么办)。

## 怎么打开它（没有主窗口）

| 想做什么 | 怎么做 |
| --- | --- |
| 看某一项详情 | **点一下**任务栏条上对应的那一项（CPU / 内存 / 磁盘 / GPU / 网络）|
| 让详情窗留在原地 | 详情页右上角的**图钉**，点一下固定 |
| 换成悬浮窗 | 右键任务栏条 → **悬浮模式**；拖到任意位置，靠边会吸附 |
| 把界面叫回来 | **单击托盘图标**（被「显示桌面」盖住、任务栏异常重建后都能召回）|
| 打开菜单 / 设置 | 右键任务栏条 或 右键托盘图标 |
| 退出 | 托盘右键 → 退出 |

> 目前**没有全局快捷键**：加它要占一个系统热键、还要处理冲突，一直没排进计划。

## 功能

- **CPU**：利用率、速度（由基准 × 负载推算，含睿频，精度约 ±100 MHz）、
  进程/线程/句柄数、运行时间，每核利用率
- **内存**：占用率、占用详情、已提交、已缓存、分页池、非分页池、硬件规格
- **存储**：按物理盘分别采集（占用率、类型、读写、响应时间、IOPS），
  NVMe/SATA 的温度·通电时长·剩余寿命，以及每进程读写速率
- **GPU**：多卡分别采集（利用率、温度、显存、功耗、风扇、显存活动——NVML 显存读写时间占比）；
  核显与无独显机器走 DXCore / PDH 通用路径，无硬件 GPU 时显示占位（详见 [已知限制.md](已知限制.md)）
- **网络**：按网卡采集（速率、类型、SSID、Wi-Fi 标准与频段），月/日流量、
  多月历史、丢包与错误计数，以及每进程网络速率（Clash 系可拆代理部分）
- **其他**：深浅色主题、触控与手势滚动、采样间隔可调、开机自启（走任务计划，不弹 UAC）

## 这一版改了什么（2026.12.21.2）

> **完整 26 条（含上一版 30 条、更早各版）见 [改动清单.md](改动清单.md)**；
> 版本时间线见 [CHANGELOG.md](CHANGELOG.md)。

**一句话**：把 CPU / 内存 / 磁盘 / GPU / 网络五条采样线按微软官方文档重新核对了一遍，修正了几处口径与显示问题；网络页补上断网占位与即时判定，设置页和任务栏右键菜单的开关完全打通。

**最值得知道的 6 条**

| 改了什么 | 之前是什么样 |
| --- | --- |
| 断网后立即显示「网络已断开」占位 | 代理或虚拟网卡常驻时，断网要等约 30 秒才承认 |
| GPU 温度不再张冠李戴 | 选中卡没传感器时显示别卡温度；多 N 卡全读第一块 |
| 设置页与右键菜单同一套开关 | 两边各记各的，改了一边另一边不跟 |
| 主板内置 eMMC / UFS 盘型识别 | 之前会被归进 SSD / 硬盘 |
| 超过 64 个逻辑处理器：CPU 占用不再只算第一组 | 多处理器组机器只算了第一组 |
| 设置页滚到顶 / 底继续滚不再抖 | 滚到边界反复启停、反向还带着残余行程 |

**其余按类别**：新增 5 条（断网占位 / 断网即时判定 / eMMC·UFS 盘型 / 设置页与菜单联动 / 无 GPU 时隐藏进程块）、
修复 17 条、体验与稳定性 4 条。逐条见 [改动清单.md](改动清单.md)。

## 常见已知限制

> **完整清单（13 章：为什么是 `--`、显卡对照、8 种安装拦截场景）见 [已知限制.md](已知限制.md)**。

装之前最该知道的四条：

- **必须管理员权限** —— 按进程统计流量依赖 SRUM 实时接口
- **不支持 Win7/8/8.1 与 ARM64** —— 依赖 DirectComposition 与 Win10 DWM
- **CPU 温度不显示** —— Windows 无可靠接口，读 MSR 需内核驱动（有蓝屏风险）
- **AMD / Intel 显卡的功耗与风扇** —— 需 ADLX / IGCL，本版未接入

还有几条会影响使用手感、但不影响功能：U 盘晚约 30 秒出现、采样间隔越大界面刷新越慢、
移动硬盘不做实时读写、Wi-Fi 名称需开「位置服务」。详见
[已知限制.md](已知限制.md)（按「为什么显示 `--` / 显卡对照 / 系统与权限 / 显示与场景 / 数据与隐私」五组分类）。

## 补充说明（怕混淆的细节）

有几处细节容易被误解，**完整说明都在这两份里，不在这里重复**：

| 容易混淆的点 | 去哪看 |
| --- | --- |
| 代理有两层（「经代理提示」vs「按进程拆分流量」），可只用其中一层 | [日志与配置说明.md](日志与配置说明.md#〇代理相关的两层容易混淆先看这个) |
| 配置和日志放在哪、能不能搬走 | [日志与配置说明.md](日志与配置说明.md#一配置和日志放在哪可以随便搬) |
| 任务栏数字和详情页曲线的关系（「显示方式」只管任务栏） | [改动清单.md](改动清单.md#累积改动按主题归并) 的「三、外观与交互」 |

一句话：**只看「是不是在走代理」→ 开客户端系统代理即可；
还要看「哪个进程走了多少」→ 再开第 ② 层**（要客户端开 `external-controller`）。

## 遇到问题 / 有想法：议题 · 讨论 · 拉取请求

三个入口都在 GitHub 上，按你想做的事选：

| 入口 | 适合 | 去哪 |
| --- | --- | --- |
| **议题（Issues）** | 报 bug、使用问题 | 到 [Issues](https://github.com/yimeng007/TaskMonitor/issues) 提一条 |
| **讨论（Discussions）** | 想法、建议、用法交流 | 到 [Discussions](https://github.com/yimeng007/TaskMonitor/discussions) 开一帖 |
| **拉取请求（Pull requests）** | 你已改好代码：提修复 / 新功能 | 从你的 fork 向 `main` 提 [PR](https://github.com/yimeng007/TaskMonitor/pulls)；保留 `LICENSE`、`NOTICE` 和文件头的「个人修改版」声明，写清改了什么 |

```
议题怎么提        现象 + 操作步骤 + 诊断包（设置 → 采样项目 → 导出诊断包，已脱敏）
本分支作者会怎样  都会看，但不承诺回复时间；会判断做不做，不做的会说明原因
别放什么          灌水、催更、求破解、跟上游比「为什么不一样」（那属于上游的事）
```

> **AI 只读评审**：议题、拉取请求、讨论进来后，都会先交给 AI 做**只读评审**——评估功能、风险与 Apache-2.0 许可合规，报告交给**本分支作者**决策；本分支作者确认之后才会回复、合并或关闭。AI 不会自己发评论、打标签或合并。
>
> 议题是**登记簿**，不是客服窗口：报过的问题会存档、别人能搜到，避免同一个问题问十遍。
> 描述里带上日志关键字（`磁盘查询慢`、`Clash 集成`、`[WiFi]`），定位会快很多。

---

## TODO

- [x] Windows 10 兼容
- [x] 悬浮模式（适用于隐藏任务栏的情况）
- [ ] i18n
- [ ] 无障碍
- [x] 副屏支持
- [ ] ARM64 支持

## 参考 / 致谢 / 开源许可

**上游项目所引**（本分支沿用）：

- [TrafficMonitor](https://github.com/zhongyang219/TrafficMonitor)（MIT）—— 任务栏显示与悬浮窗的思路
- Windows 任务管理器 —— 采样方式与计算口径
- [iNKORE.UI.WPF.Modern](https://github.com/iNKORE-NET/UI.WPF.Modern)（MIT）—— Fluent 控件与主题
- [iNKORE.UI.WPF](https://github.com/iNKORE-NET/UI.WPF)（MIT）—— 底层控件库（iNKORE.UI.WPF.Modern 的依赖）
- [DirectN](https://github.com/smourier/DirectN)（MIT）—— DirectX / DWM 互操作
- [FluentWpfCore](https://github.com/TwilightLemon/FluentWpfCore)（MIT）—— 亚克力背景；平滑滚动（SmoothScrollViewer，1.0.6）
- [YamlDotNet](https://github.com/aaubry/YamlDotNet)（MIT）—— 配置读写

**参考文档**（仅参考调用方式与字段含义，未复制源码）：

- [CrystalDiskInfo](https://github.com/hiyohiyo/CrystalDiskInfo)（MIT）—— NVMe SMART 字段定义
- [smartmontools](https://github.com/smartmontools/smartmontools)（GPL-2.0）—— SATA SMART 属性含义
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)（MPL-2.0）—— 显卡风扇 / 功耗读取方式
- [terrafx.interop.windows](https://github.com/terrafx/terrafx.interop.windows)（MIT）—— 核对 STORAGE_PROPERTY_ID 等枚举值
- [Microsoft Learn：Win32 / DXCore / PDH / 存储 / 网络文档](https://learn.microsoft.com/windows/win32/) —— 采样接口语义与字段定义
- [NVIDIA NVML API Reference](https://docs.nvidia.com/deploy/nvml-api/index.html) —— 显卡功耗 / 风扇 / 温度 / 显存活动
- [Windows 驱动开发文档（WDK）](https://learn.microsoft.com/windows-hardware/drivers/) · [DMTF SMBIOS](https://www.dmtf.org/standards/smbios) —— 磁盘 / 内存字段定义

## 本分支来源与许可

- **上游原版**：[linesoft2/TaskMonitor](https://github.com/linesoft2/TaskMonitor)，作者 **双霖 (LineSoft)**
- **基线**：上游 `v2026.11.7.1`（2026-11-07 发布）
- **版本号**：`2026.MM.DD.N`，**末位 `.2` = 个人修改版**（官方末位是 `.1`）
- **许可**：[Apache License 2.0](https://github.com/yimeng007/TaskMonitor/blob/main/LICENSE)，
  与原版一致；本分支的修改同样以 Apache-2.0 授权
- **优先级**：个人修改版，非官方发布；与原版冲突时**以原版为准**

**条款依据**（§4(b) 修改声明 · §4(c) 保留声明 · §6 商标与名称）、
**免责与数据说明**（按「现状」提供 · 需要管理员权限 · **数据外发清单** · 合规使用）、
**版权归属**与**再分发要求** → 完整见 **[许可与免责说明.md](许可与免责说明.md)**

## 版权信息

- **上游部分**：Copyright © 2026 双霖 (LineSoft)
- **本分支的修改与新增**：Copyright © 2026 yimeng007

两者均按 [Apache License 2.0](LICENSE) 提供；修改范围见 [NOTICE](NOTICE)。

## 自己编译

源码在本仓库根目录（`task_monitor.csproj` 与 `src/`）。装好 .NET SDK 后：

```
dotnet build task_monitor.csproj -c Release
```

编译结果在 `bin/Release/net48/`（不随仓库提供）。依赖已打进单文件（Costura），
拷走 exe 即可运行。自己编译的 exe 没有数字签名，Windows 可能提示「未知发布者」。

### 关于源码注释里的 `gotchas §NN`

源码注释里会出现 `gotcha §7`、`gotchas §43` 这类引用，共 30 处、涉及 13 个编号。
它们指向开发时用的 `docs/gotchas.md`（一份 48 节、约 100 KB 的踩坑记录），**该文件不随本仓库提供**。

不影响编译，也不影响运行。只是想深究「这行为什么这么写」时，原文不在仓库里。

**自己改完再分发时，请**：保留 `LICENSE` 与 `NOTICE`（不改许可证正文）、
注明来源（作者 + 仓库地址）、写清你改了什么、不要用原作者或本分支的名义背书。
详见 [许可与免责说明.md](许可与免责说明.md)。

---

## 更多细节

| 文档 | 内容 |
| --- | --- |
| [改动清单.md](改动清单.md) | 本分支每一处改动的现象、原因、结果 |
| [已知限制.md](已知限制.md) | 十章：`--` 的含义、显卡对照、8 种安装被拦场景、自启与提权 |
| [流量统计说明.md](流量统计说明.md) | 本月 / 今日流量怎么算、代理那两层怎么区分、为什么和运营商账单对不上 |
| [日志与配置说明.md](日志与配置说明.md) | 四份日志怎么读、配置在哪、诊断包怎么导 |
| [许可与免责说明.md](许可与免责说明.md) | 条款依据、免责、数据外发清单、自己编译与再分发 |

包内另有一份 `【必读】` 文档 —— `TaskMonitor 使用说明`（安装、功能、常见问题，含 `.md` 与 `.html`），
**只在发布的 zip 里、仓库不单独提供**，下载解压后即可看到。
`版本说明-YYYY.MM.DD.N.md` 同样只在包里。

---

**使用前请先阅读 [许可与免责说明.md](许可与免责说明.md) 与 [LICENSE](LICENSE)。**

本项目为个人维护的免费开源项目，按「现状」提供、不收取任何费用，也不作任何形式的担保；
因使用或无法使用本软件造成的损失，由使用者自行承担。
**开始使用（运行、编译或分发）即表示你已知悉并同意上述许可与免责条款；如不同意，请停止使用并删除本项目。**
