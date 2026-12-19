# MC2CheckerGui-WinUI

[English](https://github.com/hide77777/MC2CheckerGui-WinUI) | [简体中文](https://github.com/hide77777/MC2CheckerGui-WinUI/tree/zh)

A portable Windows desktop tool built with **WinUI 3** for benchmarking Clash/Mihomo proxy subscriptions, monitoring real-time connections, and managing router proxy groups via **Mihomo External Controller API**.

## Features

- **Speed Test & Unlock Checks**: Manage multiple subscriptions and run batch latency, unlock (YouTube, Gemini, Antigravity), and throughput tests (Google, GitHub, Cloudflare, YouTube, Twitter/X, Telegram, Custom URL) with a built-in Mihomo core.
- **Connections Monitor**: View, filter, search, customize columns, and close active or closed connections in real time.
- **Auto Monitor & Failover**: Background health checks with automatic node switching to standby nodes when latency spikes or connections fail.
- **Router Management**: Switch proxy groups, manage rulesets, and jump to Zashboard.
- **Portable & Multi-language**: Stores settings and logs next to the executable. Supports English, Japanese, and Simplified Chinese.

## Requirements

- Windows 10/11 (x64)
- .NET SDK & Windows App SDK
- Microsoft Edge WebView2 Runtime *(optional, for YouTube cookie sign-in)*

## Build

```powershell
dotnet build MC2CheckerGui-WinUI.slnx -c Release
```

Or open `MC2CheckerGui-WinUI.slnx` in Visual Studio and build the project.

## Notes

- Do not commit runtime-generated files such as `settings.json`, `tabs_session.json`, or `logs/` to public repositories.
- Proxy handling is powered by [Mihomo](https://github.com/MetaCubeX/mihomo).
