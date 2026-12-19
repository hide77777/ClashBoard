# MC2CheckerGui-WinUI

[English](https://github.com/hide77777/mc2checkergui-winui) | [简体中文](https://github.com/hide77777/mc2checkergui-winui/tree/zh)

A portable Windows desktop utility built with **WinUI 3** for benchmarking Clash/Mihomo proxy subscriptions, monitoring real-time router connections, managing router proxy groups & rulesets, and running automated node failover via **Mihomo (External Controller API)**.

---

## Key Features

### 1. Speed Test & Node Benchmarking
- **Multi-profile subscription management**: Load, cache, update, and switch between multiple Clash/Mihomo YAML subscriptions with traffic usage and expiration display.
- **Built-in local Mihomo core**: Automatically downloads and manages `mihomo.exe` from GitHub Releases (`MetaCubeX/mihomo`) and isolates testing on dedicated local ports (`17890` serial, `17891–17938` parallel workers, API `127.0.0.1:19090`).
- **11 test modes**:
  - **Parallel unlock / latency checks**: Gstatic Ping (`204`), YouTube Region, Gemini Unlock, Antigravity Unlock
  - **Serial throughput tests**: Google, GitHub, Cloudflare, YouTube (via `YoutubeExplode` + optional WebView2 cookie support), Twitter/X (site / image / video), Telegram (MTProto via `WTelegramClient` with DC inference), and Custom URL
- **Flexible filtering & split results view**: Region toggles (`HK`, `JP`, `TW`, `SG`, `KR`, `US`, `SEA`, `OTHER`, `×2`, `IPv6`), include/exclude text filters, speed/latency thresholds, side-by-side split result tabs, JSON result save/load, and direct node assignment to router proxy groups.

### 2. Real-Time Connections Monitor
- Monitor active and closed connections from the Mihomo `/connections` endpoint (`Active`, `Closed` up to 500 items, and `All`).
- Multi-IP source filtering (`Inner`, IPv4, IPv6), regex/substring search across all columns, customizable visible columns (20 available columns), adjustable polling intervals (`100` / `200` / `500` / `1000` ms), column auto-fit, multi-select copy (TSV), and single/batch/all connection closing.
- Built-in performance optimizations for hundreds to thousands of connections (virtualized list, differential updates, viewport-limited notifications, and update throttling during scroll/drag).

### 3. Auto Monitor & Failover
- Runs a dedicated, isolated Mihomo instance (`17950`, workers `17951–17998`, API `127.0.0.1:19091`) merging all cached subscription profiles.
- **3-layer hybrid monitoring**:
  1. **Passive monitoring**: Watches live `/connections` traffic for stalls or sudden throughput drops with zero external data cost.
  2. **Targeted health probes**: Parallel group-specific checks (Generic, YouTube, Google, AI, GitHub, Chat, Twitter/X) with configurable day/night peak schedules.
  3. **Two-stage failover**: Instant switch to a warm standby node on `DEAD` / `SERVICE_NG`, followed by background quality testing (ping + micro speed test) and optional upgrade when a significantly better candidate is available.
- Configurable fallback priority conditions, cooldown periods, event history, and daily traffic usage tracking.

### 4. Router Integration & Utilities
- Manage router proxy groups (switch active node, add/remove groups, drag-and-drop reordering, quick jump to Zashboard).
- Router SSH & ruleset management utilities (`RouterSshService`, `MrsConverterService`, `RulesetDialog`).
- System tray integration, dark-mode UI, SVG country/region flags, portable data storage, and multi-language support (**English / Japanese / Simplified Chinese**).

---

## Project Structure

```text
MC2CheckerGui-WinUI/
├── Assets/                 # App icons and region flag SVGs (Flags/)
├── Core/                   # Paths and region/multiplier matching logic
├── Helpers/                # Dark window chrome, drag cursor, tray icon, test modes
├── Models/                 # Data models (App, AutoMonitor, RouterRule)
├── Serialization/          # System.Text.Json source generation context
├── Services/               # Mihomo, probing, speed tests, Telegram/YouTube, SSH/MRS, localization
├── ViewModels/             # MainViewModel, ConnectionsViewModel
└── Views/                  # Main views, AutoMonitorControl, ConnectionsTabView, dialogs
```

---

## Portable Directory Layout

All runtime files, configurations, and logs are stored relative to the executable directory (no Windows Registry entries required):

| Path | Description |
| --- | --- |
| `settings.json` | Application settings and Auto Monitor configuration |
| `tabs_session.json` | Saved result tab session state |
| `yaml/sub_*.yaml` | Cached subscription YAML files |
| `logs/yyyy-MM-dd.log` | Daily rotating application logs |
| `tools/mihomo.exe` | Local Mihomo binary (auto-downloaded if missing) |
| `tools/runtime_cache/` | Working directory for speed test Mihomo instance |
| `tools/monitor_runtime_cache/` | Working directory for Auto Monitor Mihomo instance |
| `tools/tg_config.json`, `tg_session.dat` | Telegram API credentials and session |
| `tools/youtube_cookies.txt` | Optional Netscape-format cookies for YouTube tests |

---

## Requirements & Build

- **OS**: Windows 10/11 (x64)
- **SDK**: .NET SDK (check `MC2CheckerGui-WinUI.csproj` for the exact target framework) & Windows App SDK
- **Optional**: Microsoft Edge WebView2 Runtime (for YouTube cookie sign-in/refresh)

Build from the solution root:

```powershell
dotnet build MC2CheckerGui-WinUI.slnx -c Release
```

Or open `MC2CheckerGui-WinUI.slnx` in Visual Studio and build/publish the `MC2CheckerGui-WinUI` project.

---

## Notes

- Router secrets and local API credentials are stored locally in `settings.json`. Avoid committing generated configuration, session, or log files to public repositories.
- External proxy protocol parsing and traffic forwarding are handled entirely by **Mihomo**.

---

## 简体中文 (Simplified Chinese)

<details>
<summary><b>点击展开简体中文说明</b></summary>

<br>

基于 **WinUI 3** 构建的便携式 Windows 桌面工具，用于 Clash/Mihomo 代理订阅批量测速与解锁检测、路由器实时连接监控、代理组与规则集管理，以及基于 **Mihomo（External Controller API）** 的自动节点故障转移。

---

### 主要功能

#### 1. 节点测速与解锁检测
- **多订阅管理**：支持加载、缓存、更新和切换多个 Clash/Mihomo YAML 订阅，并展示流量使用情况与到期时间。
- **内置本地 Mihomo 核心**：支持从 GitHub Releases（`MetaCubeX/mihomo`）自动下载并管理 `mihomo.exe`，使用独立本地端口运行（串行 `17890`、并行工作端口 `17891–17938`、API `127.0.0.1:19090`）。
- **11 种测试模式**：
  - **并行检测（延迟/解锁）**：Gstatic Ping（`204`）、YouTube 地区、Gemini 解锁、Antigravity 解锁
  - **串行测速**：Google、GitHub、Cloudflare、YouTube（基于 `YoutubeExplode`，支持可选 WebView2 Cookie）、Twitter/X（站点 / 图片 / 视频）、Telegram（基于 `WTelegramClient` MTProto，支持 DC 推断）、自定义 URL
- **灵活筛选与分屏对比**：支持地区快捷筛选（`HK`、`JP`、`TW`、`SG`、`KR`、`US`、`SEA`、`OTHER`、`×2`、`IPv6`）、包含/排除关键词过滤、速度/延迟阈值筛选、左右分屏结果标签页、JSON 结果导入导出，以及一键将节点分配至路由器代理组。

#### 2. 实时连接监控
- 通过 Mihomo `/connections` 接口实时监控活跃与已关闭连接（支持 `活跃`、`已关闭` 最多 500 条、`全部` 三档切换）。
- 支持多选源 IP 筛选（`Inner`、IPv4、IPv6）、全列正则/文本搜索、自定义显示列（共 20 种可选列）、可调刷新间隔（`100` / `200` / `500` / `1000` ms）、列宽自适应、多选复制（TSV），以及单条/所选/全部连接断开。
- 针对数百至数千条连接做了性能优化（UI 虚拟化、增量差分更新、仅可视区域通知更新、滚动/拖拽操作期间抑制刷新）。

#### 3. 自动监控与故障转移
- 使用独立的 Mihomo 实例（`17950`、工作端口 `17951–17998`、API `127.0.0.1:19091`），自动合并本地所有已缓存的订阅配置。
- **三层混合监控机制**：
  1. **被动流量监控**：零外部流量轮询 `/connections`，自动识别断流停滞或下载速率骤降。
  2. **分组定向探测**：按分组并发探测（通用、YouTube、Google、AI、GitHub、Chat、Twitter/X），支持平时/晚高峰分时段调度。
  3. **两阶段故障转移**：检测到 `DEAD` / `SERVICE_NG` 时立即切换至热备节点；随后在后台执行候选节点质量评估（延迟 + 微量测速），仅在存在明显更优节点时再平滑升级切换。
- 支持自定义多级回退条件、切换冷却时间、事件历史记录与当日流量消耗统计。

#### 4. 路由器管理与实用工具
- 管理路由器代理组（切换当前节点、增删分组、拖拽排序、快捷打开 Zashboard）。
- 内置路由器 SSH 与规则集管理模块（`RouterSshService`、`MrsConverterService`、`RulesetDialog`）。
- 支持系统托盘常驻、深色主题界面、SVG 地区国旗图标、纯便携目录结构，以及多语言界面（**简体中文 / 日语 / 英语**）。

---

### 项目结构

```text
MC2CheckerGui-WinUI/
├── Assets/                 # 应用图标与地区国旗 SVG（Flags/）
├── Core/                   # 路径管理与地区/倍率匹配逻辑
├── Helpers/                # 深色窗口、拖拽光标、托盘图标、测试模式定义
├── Models/                 # 数据模型（App、AutoMonitor、RouterRule）
├── Serialization/          # System.Text.Json 源生成上下文
├── Services/               # Mihomo、探测、测速、Telegram/YouTube、SSH/MRS、本地化
├── ViewModels/             # MainViewModel、ConnectionsViewModel
└── Views/                  # 主界面、AutoMonitorControl、ConnectionsTabView 与弹窗
```

---

### 便携目录说明

所有配置、缓存与日志均保存在可执行文件所在目录下（不写入 Windows 注册表）：

| 路径 | 说明 |
| --- | --- |
| `settings.json` | 应用设置与自动监控配置 |
| `tabs_session.json` | 结果标签页会话状态 |
| `yaml/sub_*.yaml` | 缓存的订阅 YAML 文件 |
| `logs/yyyy-MM-dd.log` | 按日期切分的运行日志 |
| `tools/mihomo.exe` | 本地 Mihomo 核心（缺失时自动下载） |
| `tools/runtime_cache/` | 测速用 Mihomo 工作目录 |
| `tools/monitor_runtime_cache/` | 自动监控用 Mihomo 工作目录 |
| `tools/tg_config.json`, `tg_session.dat` | Telegram API 配置与登录会话 |
| `tools/youtube_cookies.txt` | YouTube 测速可选 Cookie（Netscape 格式） |

---

### 环境要求与构建

- **操作系统**：Windows 10/11（x64）
- **开发环境**：.NET SDK（具体目标框架请参见 `MC2CheckerGui-WinUI.csproj`）及 Windows App SDK
- **可选依赖**：Microsoft Edge WebView2 Runtime（用于 YouTube Cookie 登录与刷新）

在解决方案根目录执行：

```powershell
dotnet build MC2CheckerGui-WinUI.slnx -c Release
```

也可以直接使用 Visual Studio 打开 `MC2CheckerGui-WinUI.slnx` 进行构建或发布 `MC2CheckerGui-WinUI` 项目。

---

### 注意事项

- 路由器 API 密钥等敏感配置均以本地文件形式保存在 `settings.json` 中，请勿将运行时生成的配置文件、会话文件或日志提交至公开仓库。
- 代理协议解析与流量转发完全交由 **Mihomo** 处理。

</details>
