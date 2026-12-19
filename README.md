# MC2CheckerGui-WinUI

[English](https://github.com/hide77777/MC2CheckerGui-WinUI) | [简体中文](https://github.com/hide77777/MC2CheckerGui-WinUI/tree/zh)

基于 **WinUI 3** 构建的便携式 Windows 桌面工具，用于 Clash/Mihomo 代理订阅测速、实时连接监控，以及通过 **Mihomo External Controller API** 管理路由器代理组。

## 主要功能

- **测速与解锁检测**：内置 Mihomo 核心，支持多订阅管理及延迟、解锁（YouTube、Gemini、Antigravity）和下载测速（Google、GitHub、Cloudflare、YouTube、Twitter/X、Telegram、自定义 URL）。
- **实时连接监控**：支持查看、筛选、搜索、自定义列以及断开活跃或已关闭连接。
- **自动监控与故障转移**：后台定期探测节点健康状态，在断流或异常时自动切换至备用节点。
- **路由器管理**：支持切换代理组、管理规则集以及快捷打开 Zashboard。
- **便携与多语言**：配置与日志均保存在程序目录中，支持简体中文、日语和英语。

## 环境要求

- Windows 10/11 (x64)
- .NET SDK 与 Windows App SDK
- Microsoft Edge WebView2 Runtime *（可选，用于 YouTube Cookie 登录）*

## 构建方式

```powershell
dotnet build MC2CheckerGui-WinUI.slnx -c Release
```

也可以直接用 Visual Studio 打开 `MC2CheckerGui-WinUI.slnx` 进行构建。

## 注意事项

- 请勿将运行时生成的 `settings.json`、`tabs_session.json`、`logs/` 等文件提交至公开仓库。
- 代理协议处理基于 [Mihomo](https://github.com/MetaCubeX/mihomo)。
