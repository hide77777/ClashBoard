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
