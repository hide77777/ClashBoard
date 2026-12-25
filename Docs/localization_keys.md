# ClashBoard 多言語ローカライズキー定義書

対象: `ClashBoard`（現行コード全 697 キー完全同期、`ja` = 日本語 / `en` = English / `zh` = 简体中文）
仕様:
- 文字列内の `{0}`, `{1}` 等は `string.Format` 用のプレースホルダーを表す。
- 文字列内の `\n` は改行文字を表す。
- 未登録キーが指定された場合、`LocalizationService.Get(key)` は `$"[{key}]"` を返す。
- `LocalizationService` は `INotifyPropertyChanged`（インデクサ `this[key]`）および `LanguageChanged` イベント、`LanguageTag`（`ja-JP` / `en-US` / `zh-CN`）を提供する。
- **ログ動的翻訳**: `Log_` / `Status_Router` / `Conn_Log` / `Source_` で始まるキーおよび `Ssh_ConfigMissing` は、既存ログ行のリアルタイム言語切替用逆引きテーブル（`ExactMap` / `PatternRules` / `DownloadPrefixRules`）の生成対象となる（`TranslateLogLine` / `TranslateLogText`）。
- ※ `*(旧キー残存)*` は `LocalizationService.cs` 内に定義が残っているが、現行 UI コードからは直接参照されていないキーを表す。

---

## 0. カスタムダイアログ標準ボタン（`GetDialogButtons` / `GetNoToAllButton`）

| Key | ja | en | zh |
|---|---|---|---|
| `DlgBtn_Yes` | はい(Y) | Yes(Y) | 是(Y) |
| `DlgBtn_No` | いいえ(N) | No(N) | 否(N) |
| `DlgBtn_Cancel` | キャンセル(C) | Cancel(C) | 取消(C) |
| `DlgBtn_NoToAll` | すべていいえ(L) | No to All(L) | 全部否(L) |

---

## 1. ウィンドウ・グループ枠

| Key | ja | en | zh |
|---|---|---|---|
| `App_Title` | MC2 Checker - a General Node checker by HideToshi | MC2 Checker - a General Node checker by HideToshi | MC2 Checker - a General Node checker by HideToshi |
| `Group_Subscribe` | プロファイル | Profile | 配置文件 |
| `Group_Start` | スピードテスト | Speed Test | 速度测试 |
| `Group_Tools` | ツール | Tools | 组件工具 |
| `Group_NodeList` | ノード一覧 | Nodes | 节点列表 |
| `Group_RouterGroups` | MC2 ノードグループ | MC2 Node Groups | MC2 策略组 |

---

## 2. ラベル・入力・フィルタ

| Key | ja | en | zh |
|---|---|---|---|
| `Label_Profile` | プロファイル: | Profile: | 订阅地址: |
| `Label_TestMode` | 測定モード: | Mode: | 测试模式: |
| `Label_TestUrl` | Test URL: | Test URL: | 测试 URL: |
| `Label_MihomoPath` | Mihomo: | Mihomo: | Mihomo: |
| `Label_Filter` | 絞込: | Filter: | 筛选: |
| `Label_Exclude` | 除外: | Exclude: | 排除: |
| `Label_SelectedCountInit` | 選択: 0 / 0 | Selected: 0 / 0 | 已选: 0 / 0 |
| `Label_SelectedCountFmt` | 選択: {0} / {1} | Selected: {0} / {1} | 已选: {0} / {1} |
| `Label_RouterStatusInit` | 未取得 | Not fetched | 未获取 |
| `Label_RouterApi` | ルーター API: | Router API: | 路由器 API: |
| `Label_Secret` | Secret: | Secret: | Secret: |
| `Label_UpdateInterval` | 更新間隔: | Refresh: | 刷新: |
| `Label_Timeout` | タイムアウト: | Timeout: | 超时: |
| `Label_YellowThreshold` | 警告: | Yellow: | 黄色阈值: |
| `Label_RedThreshold` | 遅延: | Red: | 红色阈值: |
| `Label_Concurrency` | 並列: | Parallel: | 并发: |
| `Label_FilterShowingFmt` | 表示: {0} / {1} | Showing: {0} / {1} | 显示: {0} / {1} |
| `Chk_ShowSelectedOnly` | 選択中のみ | Selected only | 仅看已选 |
| `Chk_UseRouterTestEngine` | ルーター実行 | Run on Router | 路由器执行 |
| `Tip_UseRouterTestEngine` | ルーター（MC2/MC3）上の RAM (/tmp) でテスト・自動監視専用の Mihomo を独立起動します。Manual / Final を DIRECT に切り替えず、通常ネット通信を止めずに測定できます（SSH 設定が必要）。 | Run a dedicated Mihomo instance in router RAM (/tmp) via SSH for speed tests and auto-monitoring without switching Manual/Final to DIRECT. | 通过 SSH 在路由器内存 (/tmp) 中独立运行测速与自动监控专用 Mihomo，无需将 Manual / Final 切换为 DIRECT，不影响本机正常上网。 |
| `Radio_MeasureIpv4` | IPv4 | IPv4 | IPv4 |
| `Radio_MeasureIpv6` | IPv6 | IPv6 | IPv6 |
| `Radio_MeasureDual` | IPv4+IPv6 | IPv4+IPv6 | IPv4+IPv6 |
| `Tool_NotFetched` | 未取得 | Not installed | 未获取 |
| `Time_JustNow` | たった今 | Just now | 刚刚 |
| `Time_MinutesAgoFmt` | {0}分前 | {0}m ago | {0}分钟前 |
| `Time_HoursAgoFmt` | {0}時間前 | {0}h ago | {0}小时前 |
| `Time_DaysAgoFmt` | {0}日前 | {0}d ago | {0}天前 |

---

## 3. ボタン・共通タイトル

| Key | ja | en | zh |
|---|---|---|---|
| `Btn_Import` | 読込 | Import | 导入 |
| `Btn_Update` | 更新 | Update | 更新 |
| `Btn_Add` | 追加 | Add | 添加 |
| `Btn_Delete` | 削除 | Delete | 删除 |
| `Btn_Browse` | 参照... | Browse... | 浏览... |
| `Btn_Start` | 開始 | Start | 开始 |
| `Btn_Stop` | 中止 | Cancel | 取消 |
| `Btn_All` | 全選択 | All | 全选 |
| `Btn_None` | 全解除 | None | 清空 |
| `Btn_Split` | 分割 | Split | 分屏 |
| `Btn_Clear` | クリア | Clear | 清除 |
| `Btn_LoadResults` | 結果読込 | Load | 导入结果 |
| `Btn_SaveJson` | JSON保存 | Save JSON | 保存 JSON |
| `Title_Info` | 情報 | Info | 提示 |
| `Title_Warning` | 警告 | Warning | 警告 |
| `Title_Error` | エラー | Error | 错误 |
| `Title_Confirm` | 確認 | Confirm | 确认 |

---

## 4. テストモード（全言語で英語表記に統一）

| Key | ja | en | zh |
|---|---|---|---|
| `Mode_Ping204` | Gstatic Ping (204) | Gstatic Ping (204) | Gstatic Ping (204) |
| `Mode_GoogleSpeed` | Google Speed Test | Google Speed Test | Google Speed Test |
| `Mode_YtRegion` | YouTube Region | YouTube Region | YouTube Region |
| `Mode_YtBoth` | YouTube Speed Test | YouTube Speed Test | YouTube Speed Test |
| `Mode_Gemini` | Gemini Unlock | Gemini Unlock | Gemini Unlock |
| `Mode_Antigravity` | Antigravity Unlock | Antigravity Unlock | Antigravity Unlock |
| `Mode_GitHub` | GitHub Speed Test | GitHub Speed Test | GitHub Speed Test |
| `Mode_Twitter` | Twitter(X) Speed Test | Twitter(X) Speed Test | Twitter(X) Speed Test |
| `Mode_Telegram` | Telegram Speed Test | Telegram Speed Test | Telegram Speed Test |
| `Mode_Cloudflare` | Cloudflare Speed Test | Cloudflare Speed Test | Cloudflare Speed Test |
| `Mode_CustomUrl` | Custom Speed Test | Custom Speed Test | Custom Speed Test |

---

## 5. ツールチップ

| Key | ja | en | zh |
|---|---|---|---|
| `Tip_SplitView` | 結果一覧を左右に分割して比較表示します | Split results side-by-side for comparison | 左右分屏对比测试结果 |
| `Tip_CloseTab` | タブを閉じる（中クリックでも可） | Close tab (or middle-click) | 关闭标签页（支持中键点击） |
| `Tip_LoadResults` | 保存済みの結果 JSON を新しいタブで開く | Open saved result JSON in a new tab | 在新标签页中打开已保存的 JSON 结果 |
| `Tip_SplitterHorizontal` | ドラッグして左右の幅を調整 | Drag to resize width | 拖动调整左右宽度 |
| `Tip_SplitterVertical` | ドラッグして上下の高さを調整 | Drag to resize height | 拖动调整上下高度 |
| `Tip_ResultFilter` | 全列から絞り込み（スペース区切りで AND） | Filter across columns (space for AND) | 全列筛选（空格分隔为 AND） |
| `Tip_ClearFilter` | 絞込をクリア | Clear filter | 清除筛选 |
| `Tip_ResultExclude` | キーワードを含む行を除外（スペース区切りで OR） | Exclude matching rows (space for OR) | 排除包含关键词的行（空格分隔为 OR） |
| `Tip_ClearExclude` | 除外条件をクリア | Clear exclude filter | 清除排除条件 |
| `Tip_RouterApiUrl` | ルーター Mihomo 外部コントローラー URL | Router Mihomo External Controller URL | 路由器 Mihomo 外部控制器 URL |
| `Tip_RouterSecret` | API Secret（未設定なら空欄） | API Secret (optional) | API Secret（未设置留空） |
| `Tip_AddRouterGroup` | MC2 のノードグループ / ポリシーグループを追加 | Add MC2 node/policy group | 添加 MC2 节点组 / 策略组 |
| `Tip_RemoveRouterGroup` | このグループを表示から削除 | Remove this group from list | 从列表中移除此策略组 |
| `Tip_UpdateMihomo` | GitHub から最新の mihomo.exe を取得 | Update mihomo.exe from GitHub | 从 GitHub 更新最新版 mihomo.exe |

---

## 6. コンテキストメニュー・タブ操作

| Key | ja | en | zh |
|---|---|---|---|
| `Menu_Update` | 更新 | Update | 更新 |
| `Menu_Delete` | 削除 | Delete | 删除 |
| `Menu_AssignToGroupFmt` | {0} に割り当て | Assign to {0} | 指定到 {0} |
| `Menu_SetManual` *(旧キー残存)* | 手动切换 に割り当て | Assign to 手动切换 | 指定到 手动切换 |
| `Menu_SetYouTube` *(旧キー残存)* | YouTube に割り当て | Assign to YouTube | 指定到 YouTube |
| `Menu_SetGoogle` *(旧キー残存)* | Google に割り当て | Assign to Google | 指定到 Google |
| `Menu_SetAI` *(旧キー残存)* | AI に割り当て | Assign to AI | 指定到 AI |
| `Menu_SetGitHub` *(旧キー残存)* | GitHub に割り当て | Assign to GitHub | 指定到 GitHub |
| `Menu_SetChat` *(旧キー残存)* | Chat に割り当て | Assign to Chat | 指定到 Chat |
| `Menu_SetTwitter` *(旧キー残存)* | Twitter(X) に割り当て | Assign to Twitter(X) | 指定到 Twitter(X) |
| `Menu_Copy` | コピー | Copy | 复制 |
| `Menu_CopyAll` | 全てコピー | Copy All | 复制全部 |
| `Tab_DefaultTitle` | 測定結果 | Results | 测试结果 |
| `Menu_TabClose` | 閉じる | Close | 关闭 |
| `Menu_TabCloseOthers` | 他のタブを閉じる | Close Others | 关闭其他标签页 |
| `Menu_TabCloseToRight` | 右側のタブを閉じる | Close to the Right | 关闭右侧标签页 |
| `Menu_TabCloseAll` | 全てのタブを閉じる | Close All Tabs | 关闭所有标签页 |

*(注: 旧仕様の `Menu_SetManual` / `Menu_SetYouTube` / `Menu_SetGoogle` / `Menu_SetAI` / `Menu_SetGitHub` / `Menu_SetChat` / `Menu_SetTwitter` は 3 言語辞書内に残存している。現行 UI は `Menu_AssignToGroupFmt` で動的生成する。)*

---

## 7. DataGrid / ListView 列見出し・サブ行（スピードテスト結果）

| Key | ja | en | zh |
|---|---|---|---|
| `Col_NodeName` | ノード名 | Node | 节点名称 |
| `Col_Status` | 判定 | Status | 状态 |
| `Col_Region` | 地域 | Region | 地区 |
| `Col_Average` | 平均速度 | Average | 平均速度 |
| `Col_Peak` | 最高速度 | Peak | 峰值速度 |
| `Col_Received` | 通信量 | Data | 流量 |
| `Col_IPv4` | IPv4 | IPv4 | IPv4 |
| `Col_IPv6` | IPv6 | IPv6 | IPv6 |
| `Col_Response` | 応答 | Latency | 延迟 |
| `Col_Startup` | 初回受信 | Startup | 首包耗时 |
| `Col_Details` | 詳細 | Details | 详情 |
| `Row_TwitterImg` | └ 画像 (pbs.twimg.com) | └ Image (pbs.twimg.com) | └ 图片 (pbs.twimg.com) |
| `Row_TwitterVid` | └ 動画 (video.twimg.com) | └ Video (video.twimg.com) | └ 视频 (video.twimg.com) |

---

## 8. ステータスバー・集計サマリー

| Key | ja | en | zh |
|---|---|---|---|
| `Status_Init` | プロファイルを読み込んでください | Load a profile to begin | 请先导入配置文件 |
| `Status_Ready` | 完了 | Ready | 完成 |
| `Status_Cancelling` | 中止処理中... | Cancelling... | 正在取消... |
| `Status_Cancelled` | 中止しました | Cancelled | 已取消 |
| `Status_RowCancelled` | 中止 | Cancelled | 已取消 |
| `Status_Measuring` | 計測中... | Testing... | 测速中... |
| `Status_Waiting` | 待機中 | Waiting | 等待中 |
| `Status_ErrorExit` | エラー終了 | Finished with error | 异常结束 |
| `Status_LoadError` | 読込エラー | Load error | 加载失败 |
| `Status_ToolError` | ツール取得エラー | Tool download error | 组件下载失败 |
| `Status_TgSetupCancelled` | Telegram 設定をキャンセルしました | Telegram setup cancelled | 已取消 Telegram 配置 |
| `Status_LoadingLocalYaml` | ローカル YAML を読込中... | Loading cached YAML... | 正在读取本地 YAML... |
| `Status_UpdatingSub` | サブスクを更新中... | Updating subscription... | 正在更新订阅... |
| `Status_StartingMihomo` | Mihomo を起動中... | Starting Mihomo... | 正在启动 Mihomo... |
| `Status_LoadedFmt` | 読込完了 [{0}] ({1} 件) | Loaded [{0}] ({1} nodes) | 加载完成 [{0}] ({1} 节点) |
| `Status_ParallelPing` | 並列疎通チェック ({0}/{1}) | Parallel ping ({0}/{1}) | 并发连通检测 ({0}/{1}) |
| `Status_ParallelCheck` | 並列判定中 ({0}/{1}) | Parallel check ({0}/{1}) | 并发检测中 ({0}/{1}) |
| `Status_CalibratingLatency` | 応答時間を高精度計測中 ({0}/{1}) | Calibrating latency ({0}/{1}) | 高精度校准延迟 ({0}/{1}) |
| `Status_TestingNode` | 測定中 ({0}/{1}): {2} | Testing ({0}/{1}): {2} | 测试中 ({0}/{1}): {2} |
| `Status_YtSpeedNode` | [速度] ({0}/{1}): {2} | [Speed] ({0}/{1}): {2} | [测速] ({0}/{1}): {2} |
| `Status_GoogleNode` | Google 計測 ({0}/{1}): {2} | Google ({0}/{1}): {2} | Google 测速 ({0}/{1}): {2} |
| `Status_TwitterNode` | Twitter 計測 ({0}/{1}): {2} | Twitter ({0}/{1}): {2} | Twitter 测速 ({0}/{1}): {2} |
| `Status_MihomoUpdated` | mihomo.exe を更新しました | mihomo.exe updated | mihomo.exe 已更新 |
| `Status_ResultSavedFmt` | 保存完了: {0} | Saved: {0} | 已保存: {0} |
| `Status_ResultLoadedFmt` | 読込完了: {0} ({1} 件) | Loaded: {0} ({1} rows) | 已导入: {0} ({1} 条) |
| `Status_RouterNoUrl` | API URL 未入力 | API URL empty | 未填写 API URL |
| `Status_RouterFetching` | 取得中... | Fetching... | 获取中... |
| `Status_RouterFetched` | 取得完了 ({0} グループ) | Fetched ({0} groups) | 已获取 ({0} 组) |
| `Status_RouterFetchFailFmt` | 取得失敗: {0} | Fetch failed: {0} | 获取失败: {0} |
| `Status_RouterSwitchedFmt` | 切替済: [{0}] -> {1} | Switched: [{0}] -> {1} | 已切换: [{0}] -> {1} |
| `Status_RouterSwitchFailFmt` | 切替失敗: {0} | Switch failed: {0} | 切换失败: {0} |
| `Status_RouterAssignDoneFmt` | ルーター切替 [{0}]: {1} -> {2} | Router [{0}]: {1} -> {2} | 路由器切换 [{0}]: {1} -> {2} |
| `Status_ClosedConnSuffixFmt` |  (接続切断: {0}件) |  (Closed: {0}) |  (断开连接: {0}条) |
| `Source_LocalYaml` | ローカル | Cached | 本地缓存 |
| `Source_Updated` | 更新 | Updated | 已更新 |
| `Source_Downloaded` | 新規 | New | 新下载 |
| `Summary_PingFmt` | OK: {0} / DEAD: {1} | OK: {0} / DEAD: {1} | 可用: {0} / 失效: {1} |
| `Summary_RegionFmt` | OK: {0} / CN: {1} / DEAD: {2} | OK: {0} / CN: {1} / DEAD: {2} | OK: {0} / 送中: {1} / 失效: {2} |
| `Summary_GeminiFmt` | OK: {0} / NG: {1} / DEAD: {2} | OK: {0} / NG: {1} / DEAD: {2} | OK: {0} / NG: {1} / 失效: {2} |
| `Summary_SpeedFmt` | 成功: {0} / 失敗: {1} | OK: {0} / Failed: {1} | 成功: {0} / 失败: {1} |

---

## 9. 測定ステージ・詳細結果

| Key | ja | en | zh |
|---|---|---|---|
| `Stage_YtStarting` | YouTube 解析中... | Starting YouTube... | 启动 YouTube 解析... |
| `Stage_YtConnecting` | YouTube 接続中... | Connecting YouTube... | 连接 YouTube... |
| `Stage_YtFetchingPage` | 動画ページ取得中... | Fetching video page... | 获取视频页面... |
| `Stage_YtFetchingApi` | API 情報取得中... | Fetching player API... | 获取播放器 API... |
| `Stage_YtFetchingM3u8` | ストリーム取得中... | Fetching stream info... | 获取流媒体信息... |
| `Stage_YtFormatFmt` | 形式確定 ({0}) / 接続中... | Format ({0}) / Connecting... | 选定格式 ({0}) / 连接中... |
| `Stage_YtConnectingCdn` | 動画 CDN 接続中... | Connecting video CDN... | 连接视频 CDN... |
| `Stage_YtReceivingFmt` | 受信中 {0:F1}MB | Receiving {0:F1}MB | 接收中 {0:F1}MB |
| `Stage_DirectDownloading` | ダウンロード計測中... | Downloading... | 下载测速中... |
| `Stage_TwConnecting` | x.com 接続中... | Connecting x.com... | 连接 x.com... |
| `Stage_TwSiteDone` | x.com 完了 | x.com done | x.com 完成 |
| `Stage_TwMeasuringImg` | 画像 CDN 計測中... | Testing image CDN... | 测量图片 CDN... |
| `Stage_TwImgDone` | 画像 CDN 完了 | Image CDN done | 图片 CDN 完成 |
| `Stage_TwMeasuringVid` | 動画 CDN 計測中... | Testing video CDN... | 测量视频 CDN... |
| `Stage_TgConnecting` | Telegram 接続中... | Connecting Telegram... | 连接 Telegram... |
| `Stage_GoogleMeasuring` | Google CDN 計測中... | Testing Google CDN... | 测量 Google CDN... |
| `Status_TgSocksConnectingFmt` | SOCKS5 接続中 ({0}:{1})... | Connecting SOCKS5 ({0}:{1})... | 连接 SOCKS5 ({0}:{1})... |
| `Status_TgHandshakeFmt` | 接続済 ({0}) / ハンドシェイク中... | Connected ({0}) / Handshaking... | 已连接 ({0}) / MTProto 握手中... |
| `Status_TgCheckingLogin` | ログイン確認中... | Checking login... | 检查登录状态... |
| `Status_TgFetchingMsgFmt` | メッセージ取得中 ({0}/{1})... | Fetching message ({0}/{1})... | 获取消息 ({0}/{1})... |
| `Detail_DualOkFmt` | v4: {0:F0} ms / v6: {1:F0} ms | v4: {0:F0} ms / v6: {1:F0} ms | v4: {0:F0} ms / v6: {1:F0} ms |
| `Detail_DualV4OnlyFmt` | v4: {0:F0} ms (v6不可) | v4: {0:F0} ms (no v6) | v4: {0:F0} ms (无v6) |
| `Detail_DualV6OnlyFmt` | v6: {0:F0} ms (v4不可) | v6: {0:F0} ms (no v4) | v6: {0:F0} ms (无v4) |
| `Detail_DualDead` | IPv4 / IPv6 応答なし | No IPv4 / IPv6 response | IPv4 / IPv6 均无响应 |
| `Detail_GoogleSpeedFmt` | TTFB {0:F0}ms \| DL {1:F2}s ({2}) | TTFB {0:F0}ms \| DL {1:F2}s ({2}) | 首包 {0:F0}ms \| 下载 {1:F2}s ({2}) |
| `Detail_TrafficWithActualFmt` | {0}、実際は{1} | {0}, actual {1} | {0}，实际 {1} |
| `Detail_ConnTimeout` | 接続不可 / タイムアウト | Unreachable / Timeout | 无法连接 / 超时 |
| `Detail_Unknown` | 不明 | Unknown | 未知 |
| `Detail_YtCnFmt` | 送中 (GL={0}) | Blocked / CN (GL={0}) | 送中 (GL={0}) |
| `Detail_YtOkFmt` | 地域 = {0} | Region = {0} | 地区 = {0} |
| `Detail_YtRestrictedFmt` | 制限 / HTTP {0} / GL={1} | Restricted / HTTP {0} / GL={1} | 受限 / HTTP {0} / GL={1} |
| `Detail_GemConsentFmt` | 同意画面 (地域: {0} / HTTP {1}) | Consent page (Region: {0} / HTTP {1}) | 同意页 (地区: {0} / HTTP {1}) |
| `Detail_GemUnsupportedFmt` | 非対応地域 (地域: {0} / HTTP {1}) | Unsupported (Region: {0} / HTTP {1}) | 不支持地区 (地区: {0} / HTTP {1}) |
| `Detail_GemUnlockedFmt` | 利用可能 (地域: {0}) | Unlocked (Region: {0}) | 已解锁 (地区: {0}) |
| `Detail_GemUndeterminedFmt` | 判定不可 (地域: {0} / HTTP {1}) | Undetermined (Region: {0} / HTTP {1}) | 无法判定 (地区: {0} / HTTP {1}) |
| `Detail_AgOkFmt` | 到達OK (地域: {0}) | Reachable (Region: {0}) | 可访问 (地区: {0}) |
| `Detail_AgConsentFmt` | 到達OK / 同意画面 (地域: {0}) | Reachable / Consent (Region: {0}) | 可访问 / 同意页 (地区: {0}) |
| `Detail_AgUnsupportedFmt` | 非対応地域 (地域: {0} / HTTP {1}) | Unsupported (Region: {0} / HTTP {1}) | 不支持地区 (地区: {0} / HTTP {1}) |
| `Detail_AgApiFailFmt` | API到達不可 (地域: {0} / API HTTP {1}) | API unreachable (Region: {0} / API HTTP {1}) | API 不可达 (地区: {0} / API HTTP {1}) |
| `Detail_AgUndeterminedFmt` | 判定不可 (地域: {0} / HTTP {1}) | Undetermined (Region: {0} / HTTP {1}) | 无法判定 (地区: {0} / HTTP {1}) |
| `Detail_DirectTimeout` | タイムアウト / 応答不良 | Timeout / Poor response | 超时 / 响应异常 |
| `Detail_TwSiteOkFmt` | [サイト] x.com (HTTP {0}) / TTFB {1:F0}ms | [Site] x.com (HTTP {0}) / TTFB {1:F0}ms | [网页] x.com (HTTP {0}) / 首包 {1:F0}ms |
| `Detail_TwSiteNgFmt` | [サイト] HTTP {0} / 制限 | [Site] HTTP {0} / Restricted | [网页] HTTP {0} / 受限 |
| `Detail_TwImgOkFmt` | [画像] 3並列 / TTFB {0:F0}ms / DL {1:F2}s | [Image] 3-conn / TTFB {0:F0}ms / DL {1:F2}s | [图片] 3并发 / 首包 {0:F0}ms / 下载 {1:F2}s |
| `Detail_TwVidOkFmt` | [動画] 3並列 / TTFB {0:F0}ms / DL {1:F2}s | [Video] 3-conn / TTFB {0:F0}ms / DL {1:F2}s | [视频] 3并发 / 首包 {0:F0}ms / 下载 {1:F2}s |
| `Detail_TgUrlInvalid` | URL形式不正 (例: https://t.me/channel/123) | Invalid URL (e.g. https://t.me/channel/123) | URL格式错误 (例: https://t.me/channel/123) |
| `Detail_TgNoMedia` | メッセージに動画・ファイルがありません | No media found in message | 消息中无视频或文件 |
| `Detail_TgRecvTimeout` | 受信タイムアウト | Receive timeout | 接收数据超时 |
| `Detail_TgConnTimeout` | 接続タイムアウト | Connection timeout | 连接超时 |
| `Detail_TgMtprotoErrFmt` | MTProtoエラー: {0} | MTProto error: {0} | MTProto错误: {0} |

---

## 10. ログメッセージ

| Key | ja | en | zh |
|---|---|---|---|
| `Log_ToolErrorFmt` | ツール取得エラー: {0} | Tool download error: {0} | 组件下载失败: {0} |
| `Log_AutoDownloadMihomo` | mihomo.exe を GitHub から自動取得します... | Downloading mihomo.exe from GitHub... | 正在从 GitHub 自动下载 mihomo.exe... |
| `Log_DownloadingToolFmt` | {0} をダウンロード中:  | Downloading {0}:  | 正在下载 {0}:  |
| `Log_DownloadToolDoneFmt` | 完了 ({0:F1} MB) | Done ({0:F1} MB) | 完成 ({0:F1} MB) |
| `Log_MihomoUpdated` | mihomo.exe を最新へ更新しました | Updated mihomo.exe to latest | 已更新 mihomo.exe 至最新版 |
| `Log_LocalYamlLoaded` | キャッシュ YAML 読込: {0} ({1:F1} KB / {2}) | Loaded cached YAML: {0} ({1:F1} KB / {2}) | 已加载缓存 YAML: {0} ({1:F1} KB / {2}) |
| `Log_DownloadSubscription` | サブスク取得中: {0} | Downloading subscription: {0} | 正在下载订阅: {0} |
| `Log_SubscriptionDownloaded` | サブスク保存完了: {0} ({1:F1} KB) | Saved subscription: {0} ({1:F1} KB) | 已保存订阅: {0} ({1:F1} KB) |
| `Log_NodesLoaded` | ノード読込 [{0}]: 有効 {1} 件 (除外 {2} 件) | Loaded [{0}]: {1} valid ({2} excluded) | 节点加载完成 [{0}]: 有效 {1} 个 (排除 {2} 个) |
| `Log_SubLoadErrorFmt` | サブスク読込エラー: {0} | Subscription error: {0} | 订阅加载错误: {0} |
| `Log_TestStartedFmt` | 測定開始 [{0}]: {1} 件 | Started [{0}]: {1} nodes | 开始测试 [{0}]: {1} 个节点 |
| `Log_ParallelRunningFmt` | 並列判定中 ({0}スレッド): {1} ... | Running parallel check ({0} threads): {1} ... | 并发检测中 ({0}并发): {1} ... |
| `Log_SwitchFailedFmt` | ノード切替失敗: {0} | Switch failed: {0} | 节点切换失败: {0} |
| `Log_ParallelDoneFmt` | 並列判定完了: {0} 件 | Parallel check done: {0} nodes | 并发检测完成: {0} 个节点 |
| `Log_LatencyCalibratingFmt` | 応答時間の高精度再計測中 ({0}並列 / {1} 件)... | Calibrating latency ({0} threads / {1} nodes)... | 正在高精度校准延迟 ({0}并发 / {1} 个节点)... |
| `Log_LatencyCalibratedFmt` | 応答時間の高精度再計測完了: {0} 件 | Latency calibration done: {0} nodes | 延迟高精度校准完成: {0} 个节点 |
| `Log_AllTestsDone` | すべての測定が完了しました | All tests completed | 所有测试已完成 |
| `Log_CancelledByUser` | 測定を中止しました | Cancelled by user | 已取消测试 |
| `Log_TgSetupCancelled` | Telegram 設定をキャンセルしました | Telegram setup cancelled | 已取消 Telegram 配置 |
| `Log_ExecErrorFmt` | 実行エラー: {0} | Execution error: {0} | 执行错误: {0} |
| `Log_TotalTrafficMbFmt` | {0} (通信量: {1:F1} MB) | {0} (Data: {1:F1} MB) | {0} (流量: {1:F1} MB) |
| `Log_TotalTrafficGbFmt` | {0} (通信量: {1:F1} MB / {2:F2} GB) | {0} (Data: {1:F1} MB / {2:F2} GB) | {0} (流量: {1:F1} MB / {2:F2} GB) |
| `Log_SpeedDoneFmt` | 完了 (平均 {0:F2} MB/s / {1:F1} MB) | Done (Avg {0:F2} MB/s / {1:F1} MB) | 完成 (平均 {0:F2} MB/s / {1:F1} MB) |
| `Log_GoogleProbing` | Google 応答 & IP 判定中... | Probing Google & IP... | 检测 Google 响应与 IP... |
| `Log_TwitterProbing` | X サイト・画像・動画 CDN 計測中... | Probing X site, image & video CDN... | 检测 X 网页、图片与视频 CDN... |
| `Log_ResultSavedFmt` | 結果を保存しました: {0} ({1} 件) | Saved results: {0} ({1} rows) | 已保存结果: {0} ({1} 条) |
| `Log_ResultSaveErrFmt` | 保存エラー: {0} | Save error: {0} | 保存失败: {0} |
| `Log_ResultLoadedFmt` | 結果を読み込みました: {0} ({1} 件) | Loaded results: {0} ({1} rows) | 已导入结果: {0} ({1} 条) |
| `Log_ResultLoadErrFmt` | 読込エラー (形式不正): {0} | Load error (invalid format): {0} | 导入失败 (格式错误): {0} |
| `Log_RouterAssignFmt` | ルーター変更 [{0}]: {1} -> {2} | Router [{0}]: {1} -> {2} | 路由器切换 [{0}]: {1} -> {2} |
| `Log_RouterAssignErrFmt` | ルーター切替エラー [{0}]: {1} | Router error [{0}]: {1} | 路由器切换错误 [{0}]: {1} |
| `Log_RouterGroupSwitchFmt` | グループ切替: [{0}] -> {1} | Group switched: [{0}] -> {1} | 策略组切换: [{0}] -> {1} |
| `Log_TgConfigSavedFmt` | Telegram 設定保存: {0} | Telegram config saved: {0} | 已保存 Telegram 配置: {0} |
| `Log_TgConfigSaveErrFmt` | Telegram 設定保存エラー: {0} | Telegram config error: {0} | Telegram 配置保存失败: {0} |

---

## 11. ダイアログ

| Key | ja | en | zh |
|---|---|---|---|
| `Dlg_AbortConfirm` | 測定を中止しますか？ | Stop the running test? | 确定要中止当前测试吗？ |
| `Dlg_MissingSubUrl` | プロファイル URL を入力してください。 | Enter a profile URL. | 请输入配置文件 URL。 |
| `Dlg_NoSubLoaded` | 先にプロファイルを読み込んでください。 | Load a profile first. | 请先导入配置文件。 |
| `Dlg_NoNodeSelected` | ノードを 1 件以上選択してください。 | Select at least 1 node. | 请至少选择 1 个节点。 |
| `Dlg_MissingTargetUrl` | テスト URL を入力してください。 | Enter a target URL. | 请输入测试 URL。 |
| `Dlg_SelectMihomo` | mihomo.exe を選択 | Select mihomo.exe | 选择 mihomo.exe |
| `Dlg_ExeFilter` | 実行ファイル (*.exe)\|*.exe\|すべて (*.*)\|*.* | Executable (*.exe)\|*.exe\|All files (*.*)\|*.* | 可执行文件 (*.exe)\|*.exe\|所有文件 (*.*)\|*.* |
| `Dlg_ClearLogTitle` | ログのクリア | Clear Logs | 清除日志 |
| `Dlg_ClearLogConfirm` | すべてのログを削除しますか？ | Clear all logs? | 确定要清除所有日志吗？ |
| `Dlg_TabMeasuringCannotClose` | 測定中のタブは閉じられません。先に中止してください。 | Cannot close or clear a running tab. Stop the test first. | 测试中的标签页无法关闭或清除，请先停止测试。 |
| `Dlg_CloseTabSaveTitle` | 結果の保存 | Save Results | 保存结果 |
| `Dlg_CloseTabSavePromptFmt` | タブ「{0}」を閉じる前に結果を保存しますか？ | Save results in "{0}" before closing? | 关闭标签页“{0}”前是否保存结果？ |
| `Dlg_SaveResultTitle` | 測定結果を保存 (JSON) | Save Results (JSON) | 保存测试结果 (JSON) |
| `Dlg_LoadResultTitle` | 測定結果を読込 (JSON) | Load Results (JSON) | 导入测试结果 (JSON) |
| `Dlg_JsonFilter` | JSON ファイル (*.json)\|*.json | JSON file (*.json)\|*.json | JSON 文件 (*.json)\|*.json |
| `Dlg_InvalidResultFormat` | MC2 Checker 形式の正しい JSON ファイルを選択してください。 | Invalid file format. Select a valid MC2 Checker JSON file. | 格式错误，请选择由 MC2 Checker 保存的 JSON 文件。 |
| `Dlg_SelectRowRightClick` | ノード行を右クリックして選択してください。 | Right-click a node row first. | 请先右键点击节点行。 |
| `Dlg_MissingRouterUrl` | ルーター API URL を入力してください。 | Enter the Router API URL. | 请输入路由器 API URL。 |
| `Dlg_RouterAuth401` | 認証エラー (401) です。Secret を確認してください。 | Authentication failed (401). Check the router Secret. | 认证失败 (401)，请检查路由器 Secret。 |
| `Dlg_RouterGroupNotFoundFmt` | ルーターにグループ [{0}] が見つかりません。 | Group [{0}] not found on router. | 路由器中不存在策略组 [{0}]。 |
| `Dlg_RouterNodeNotFoundFmt` | ルーターのグループ [{0}] にノードが見つかりません。\n\n選択: {1}\n詳細: {2}{3} | Node not found in router group [{0}].\n\nSelected: {1}\nDetail: {2}{3} | 路由器策略组 [{0}] 中未找到该节点。\n\n已选: {1}\n详情: {2}{3} |
| `Dlg_RouterNodeSampleHeaderFmt` | \n\n【[{0}] 内のノード例（全{1}件）】\n•  | \n\n[Sample nodes in [{0}] ({1} total)]\n•  | \n\n【[{0}] 内节点示例（共 {1} 个）】\n•  |
| `Dlg_RouterConnErrFmt` | ルーター接続エラー:\n{0} | Router connection failed:\n{0} | 路由器连接失败:\n{0} |
| `Dlg_AddRouterGroupTitle` | MC2 グループの追加 | Add MC2 Group | 添加 MC2 策略组 |
| `Dlg_AddRouterGroupPrompt` | 追加するノードグループ / ポリシーグループを選択してください: | Select node/policy groups to add: | 请选择要添加的节点组 / 策略组: |
| `Dlg_NoMoreRouterGroups` | 追加できる未表示のグループはありません。 | No additional groups available to add. | 没有可添加的其他策略组。 |

---

## 12. Telegram 初期設定・認証

| Key | ja | en | zh |
|---|---|---|---|
| `Tg_SetupTitle` | Telegram 初期設定 | Telegram Setup | Telegram 初始配置 |
| `Tg_ApiIdLabel` | API ID (数字): | API ID (numbers): | API ID (数字): |
| `Tg_ApiIdHint` | my.telegram.org で取得した api_id | api_id from my.telegram.org | 从 my.telegram.org 获取的 api_id |
| `Tg_ApiHashLabel` | API Hash (32桁): | API Hash (32 chars): | API Hash (32位): |
| `Tg_ApiHashHint` | my.telegram.org で取得した api_hash | api_hash from my.telegram.org | 从 my.telegram.org 获取的 api_hash |
| `Tg_PhoneLabel` | 電話番号 (国番号付き): | Phone (with country code): | 手机号 (带国际区号): |
| `Tg_PhoneHint` | 例: +819012345678 / +8613800138000 | e.g. +819012345678 / +8613800138000 | 例: +8613800138000 / +819012345678 |
| `Tg_BtnCancel` | キャンセル | Cancel | 取消 |
| `Tg_BtnSaveStart` | 保存して開始 | Save & Start | 保存并开始 |
| `Tg_FillAllFields` | 3 項目すべて入力してください。 | Please fill in all 3 fields. | 请填写全部 3 项信息。 |
| `Tg_CodeTitle` | Telegram 認証コード | Telegram Verification Code | Telegram 验证码 |
| `Tg_CodePrompt` | Telegram に届いた認証コードを入力: | Enter the verification code sent to Telegram: | 请输入 Telegram 收到的验证码: |
| `Tg_2faTitle` | Telegram 2段階認証 | Telegram 2FA | Telegram 两步验证 |
| `Tg_2faPrompt` | 2段階認証パスワードを入力: | Enter your 2FA password: | 请输入两步验证密码: |

---

## 12.5 SSH 接続認証設定（新規）

| Key | ja | en | zh |
|---|---|---|---|
| `Ssh_SetupTitle` | SSH 接続設定 | SSH Credentials | SSH 连接配置 |
| `Ssh_SetupPrompt` | ルーターの SSH アカウントとパスワードを入力してください。ローカルの tools\ssh_config.json に保存され、次回以降は自動的に読み込まれます。 | Enter your router SSH username and password. They will be saved locally to tools\ssh_config.json and loaded automatically next time. | 请输入路由器的 SSH 用户名和密码。凭据将保存在本地 tools\ssh_config.json，下次自动读取。 |
| `Ssh_UserLabel` | アカウント (ユーザー名): | Username: | 用户名: |
| `Ssh_UserHint` | 例: admin | e.g. admin | 例: admin |
| `Ssh_PasswordLabel` | パスワード: | Password: | 密码: |
| `Ssh_PasswordHint` | SSH パスワードを入力 | Enter SSH password | 请输入 SSH 密码 |
| `Ssh_BtnSave` | 保存して続行 | Save & Continue | 保存并继续 |
| `Ssh_FillAllFields` | アカウントとパスワードの両方を入力してください。 | Please enter both username and password. | 请同时输入用户名和密码。 |
| `Ssh_ConfigMissing` | SSH 認証情報が未設定です。「編集」ボタンからアカウントとパスワードを設定してください。 | SSH credentials are not configured. Please click Edit to set username and password. | 尚未配置 SSH 凭据，请先点击“编辑”设置用户名和密码。 |

---

## 12.6 ログメッセージ多言語化（AutoMonitor / Router / Telegram / YouTube、新規）

| Key | ja | en | zh |
|---|---|---|---|
| `Log_Mon_Starting` | 自動監視エンジンを起動中... | Starting auto-monitor engine... | 正在启动自动监控引擎... |
| `Log_Mon_MihomoFailed` | 監視専用 mihomo の起動に失敗しました（プロファイル未読込または mihomo.exe 不在） | Failed to start monitor mihomo (no profile loaded or mihomo.exe missing) | 监控专用 mihomo 启动失败（未加载配置或缺少 mihomo.exe） |
| `Log_Mon_MihomoStartedFmt` | 監視専用 mihomo 起動完了（ローカルノード {0} 件） | Monitor mihomo started ({0} local nodes) | 监控专用 mihomo 已启动（本地节点 {0} 个） |
| `Log_Mon_RouterStartedFmt` | 監視専用 mihomo をルーター上で起動しました ({0} / ノード {1} 件 / mark={2}) | Monitor mihomo started on router ({0} / {1} nodes / mark={2}) | 监控专用 mihomo 已在路由器上启动 ({0} / 节点 {1} 个 / mark={2}) |
| `Log_Mon_RouterFallbackFmt` | 監視専用 mihomo のルーター起動に失敗したためローカル実行へフォールバックします: {0} | Failed to start monitor mihomo on router, falling back to local: {0} | 监控专用 mihomo 路由器启动失败，回退至本地运行: {0} |
| `Log_Mon_Stopped` | 自動監視エンジンを停止しました | Auto-monitor engine stopped | 自动监控引擎已停止 |
| `Log_Mon_ReloadedFmt` | 監視専用 mihomo を再読み込みしました（ノード {0} 件） | Monitor mihomo reloaded ({0} nodes) | 已重新加载监控专用 mihomo（节点 {0} 个） |
| `Log_Mon_Layer1ErrFmt` | [Layer1] パッシブ監視エラー: {0} | [Layer1] Passive monitor error: {0} | [Layer1] 被动监控错误: {0} |
| `Log_Mon_Layer2ErrFmt` | [Layer2] 死活監視エラー: {0} | [Layer2] Active probe error: {0} | [Layer2] 存活检测错误: {0} |
| `Log_Mon_Layer3ErrFmt` | [Layer3] スタンバイ補充エラー: {0} | [Layer3] Standby refresh error: {0} | [Layer3] 备用节点补充错误: {0} |
| `Log_Mon_StallDetected` | ストール検知 (DL停滞) | Stall detected (DL stuck) | 检测到卡顿 (下载停滞) |
| `Log_Mon_DropDetected` | 転送速度急落検知 | Sudden speed drop detected | 检测到传输速度骤降 |
| `Log_Mon_Layer1TriggerFmt` | [Layer1] {0}: {1} → Layer2 即時チェック発火 | [Layer1] {0}: {1} -> Triggering immediate Layer2 check | [Layer1] {0}: {1} → 立即触发 Layer2 检测 |
| `Log_Mon_NoAliveNodeFmt` | [Layer3] {0}: 退避可能な生存ノードが見つかりません | [Layer3] {0}: No alive fallback node found | [Layer3] {0}: 未找到可用的存活备用节点 |
| `Log_Mon_FailoverFailedFmt` | [Layer3] {0}: 緊急退避切替失敗 ({1}) | [Layer3] {0}: Emergency failover failed ({1}) | [Layer3] {0}: 紧急切换失败 ({1}) |
| `Log_Mon_FailoverDoneFmt` | [Layer3 緊急退避] {0}: {1} → {2} ({3}) | [Layer3 Failover] {0}: {1} -> {2} ({3}) | [Layer3 紧急切换] {0}: {1} → {2} ({3}) |
| `Log_Mon_UpgradeDoneFmt` | [Layer3 本切替] {0}: {1} → {2} ({3:F2} MB/s, {4:F0} ms) | [Layer3 Upgrade] {0}: {1} -> {2} ({3:F2} MB/s, {4:F0} ms) | [Layer3 正式切换] {0}: {1} → {2} ({3:F2} MB/s, {4:F0} ms) |
| `Log_Mon_UpgradeReasonFmt` | 品質最適化 ({0:F2} MB/s) | Quality optimization ({0:F2} MB/s) | 质量优化 ({0:F2} MB/s) |
| `Log_Router_DirectSwitchFailGrpFmt` | [{0}] DIRECT 切替に失敗しました | [{0}] Failed to switch to DIRECT | [{0}] 切换至 DIRECT 失败 |
| `Log_Router_DirectSwitchFailFmt` | DIRECT 一時切替に失敗しました: {0} | Failed to temporarily switch to DIRECT: {0} | 临时切换至 DIRECT 失败: {0} |
| `Log_RouterEngineStartedFmt` | ルーター上でテスト専用 mihomo を起動しました ({0} / {1} / mark={2}) | Started dedicated test mihomo on router ({0} / {1} / mark={2}) | 已在路由器上启动测速专用 mihomo ({0} / {1} / mark={2}) |
| `Log_RouterEngineFallbackFmt` | ルーター上でのテスト専用 mihomo 起動に失敗したためローカル実行へフォールバックします: {0} | Failed to start router test mihomo, falling back to local execution: {0} | 路由器测速专用 mihomo 启动失败，回退至本地运行: {0} |
| `Log_RouterDirectSwitchSkipped` | ルーター独立実行モードのため Manual / Final の DIRECT 一時切替をスキップしました（通常通信は維持されます） | Skipped temporary DIRECT switch for Manual / Final in router-isolated mode (normal traffic unaffected) | 路由器独立运行模式：已跳过 Manual / Final 的临时 DIRECT 切换（不影响正常上网） |
| `Log_Tg_ThreadFmt` | スレッド{0}: {1:F2} MB/s | Thread {0}: {1:F2} MB/s | 线程{0}: {1:F2} MB/s |
| `Log_Tg_TotalFmt` | 合計: {0:F2} MB/s | Total: {0:F2} MB/s | 合计: {0:F2} MB/s |
| `Log_Yt_CookieRestored` | [Cookie] tools\youtube_cookies.txt が見つからないため tools\bak\youtube_cookies.txt から復元しました | [Cookie] tools\youtube_cookies.txt not found; restored from tools\bak\youtube_cookies.txt | [Cookie] 未找到 tools\youtube_cookies.txt，已从 tools\bak\youtube_cookies.txt 恢复 |
| `Log_Yt_CookieRetryFmt` | [Cookie] Bot判定検出 -> youtube_cookies.txt ({0}件) で再試行します... | [Cookie] Bot check detected -> Retrying with youtube_cookies.txt ({0} entries)... | [Cookie] 检测到人机验证 -> 使用 youtube_cookies.txt ({0}条) 重试... |
| `Log_Yt_CookieRetryBak` | [Cookie] 制限が継続 -> バックアップ Cookie で置き換えて再試行します... | [Cookie] Still restricted -> Retrying with backup cookies... | [Cookie] 仍然受限 -> 使用备份 Cookie 替换并重试... |
| `Log_Yt_CookieAutoRefreshFmt` | [Cookie] WebView2 で最新 YouTube Cookie の自動更新を試行します... (前回: {0}) | [Cookie] Trying auto-refresh of YouTube cookies via WebView2... (prev: {0}) | [Cookie] 正在尝试通过 WebView2 自动更新 YouTube Cookie... (上次: {0}) |
| `Log_Yt_CookieRetryFreshFmt` | [Cookie] 更新した youtube_cookies.txt ({0}件) で再試行します... | [Cookie] Retrying with updated youtube_cookies.txt ({0} entries)... | [Cookie] 使用更新后的 youtube_cookies.txt ({0}条) 重试... |
| `Log_Yt_NoStream` | 再生可能なストリームが見つかりませんでした | No playable stream found | 未找到可播放的视频流 |
| `Log_Yt_HlsFallback` | HLS(m3u8) 形式のため個別計測へ切替 | HLS (m3u8) format detected; falling back to per-node test | 检测到 HLS(m3u8) 格式，切换为逐节点测量 |
| `Log_Yt_ResolveTimeout` | ストリーム URL 解決タイムアウト | Stream URL resolution timed out | 解析视频流 URL 超时 |
| `Log_Yt_PreResolveOkFmt` | [事前解析] 直リンク取得成功 ({0} / {1}) | [Pre-resolve] Direct URL acquired ({0} / {1}) | [预解析] 成功获取直链 ({0} / {1}) |
| `Log_Yt_PreResolveAbortFmt` | [事前解析] フォーマット取得不可のため中断: {0} | [Pre-resolve] Aborted due to unavailable format: {0} | [预解析] 格式不可用，已中止: {0} |
| `Log_Yt_PreResolveWvTryFmt` | [事前解析] WebView2 経由でストリーム取得を試行します ({0})... | [Pre-resolve] Trying stream capture via WebView2 ({0})... | [预解析] 正在通过 WebView2 获取视频流 ({0})... |
| `Log_Yt_PreResolveWvOkFmt` | [事前解析] WebView2 ストリーム取得成功 ({0} / {1}) | [Pre-resolve] WebView2 stream captured ({0} / {1}) | [预解析] WebView2 视频流获取成功 ({0} / {1}) |
| `Log_Yt_PreResolveFailFmt` | [事前解析] {0}: ストリーム取得失敗 | [Pre-resolve] {0}: Stream capture failed | [预解析] {0}: 视频流获取失败 |

---

## 13. YouTube Cookie 自動更新・アプリ内ログイン

| Key | ja | en | zh |
|---|---|---|---|
| `YtCookie_PromptTitle` | YouTube Cookie の更新 | Refresh YouTube Cookies | 更新 YouTube Cookie |
| `YtCookie_PromptMsg` | YouTube の Bot 判定を回避するため、アプリ内ブラウザで YouTube にログインして最新の Cookie を取得しますか？\n\n※セキュリティ上、普段使いではないサブアカウントでのログインを推奨します。 | YouTube bot verification was triggered. Open the built-in browser to sign in to YouTube and refresh cookies?\n\n* Using a secondary/throwaway Google account is recommended. | 检测到 YouTube 人机验证。是否打开内置浏览器登录 YouTube 以获取最新 Cookie？\n\n※ 出于安全考虑，建议使用非主力测试账号登录。 |
| `YtCookie_WinTitle` | YouTube ログイン (Cookie 取得) | YouTube Sign-In (Acquire Cookies) | YouTube 登录 (获取 Cookie) |
| `YtCookie_Guide` | 下の画面で YouTube にログイン後「Cookie を保存して続行」をクリックしてください。Google パスワードマネージャーを使う場合は「既定ブラウザ (Chrome) で開く」→ 拡張機能で書き出したファイルを「cookies.txt をインポート」できます。 | Sign in to YouTube below, then click "Save Cookies & Continue". To use Google Password Manager, click "Open in Default Browser (Chrome)" and then "Import cookies.txt". | 请在下方登录 YouTube 后点击“保存 Cookie 并继续”。如需使用 Google 密码管理器，可点击“在默认浏览器 (Chrome) 中打开”，再用扩展导出后点击“导入 cookies.txt”。 |
| `YtCookie_StatusLoading` | ブラウザを初期化中... | Initializing browser... | 正在初始化浏览器... |
| `YtCookie_StatusWaitingLogin` | ログイン待機中... 右上の「ログイン」または下のボタンからサインインしてください | Waiting for sign-in... Click Sign in on YouTube or use the button below. | 等待登录... 请在页面右上角或点击下方按钮登录 |
| `YtCookie_StatusLoggedIn` | ✓ ログインを検出しました。「Cookie を保存して続行」をクリックしてください | ✓ Sign-in detected. Click "Save Cookies & Continue". | ✓ 已检测到登录状态，请点击“保存 Cookie 并继续” |
| `YtCookie_StatusBrowserOpened` | 既定ブラウザで YouTube を開きました。Cookie を書き出した後「cookies.txt をインポート」を押してください | Opened YouTube in your default browser. After exporting cookies, click "Import cookies.txt". | 已在默认浏览器打开 YouTube，导出后请点击“导入 cookies.txt” |
| `YtCookie_BtnSignIn` | ログインページを開く | Open Sign-In Page | 打开登录页面 |
| `YtCookie_BtnOpenBrowser` | 既定ブラウザ (Chrome) で開く | Open in Browser (Chrome) | 在默认浏览器 (Chrome) 中打开 |
| `YtCookie_TipOpenBrowser` | 普段お使いのブラウザ（Google パスワードマネージャー利用可）で YouTube を開きます | Open YouTube in your default browser where Google Password Manager is available | 在默认浏览器中打开 YouTube（可使用 Google 密码管理器） |
| `YtCookie_BtnImportFile` | cookies.txt をインポート | Import cookies.txt | 导入 cookies.txt |
| `YtCookie_TipImportFile` | Chrome 拡張（Get cookies.txt LOCALLY 等）で書き出した Netscape 形式の cookies.txt を取り込みます | Import a Netscape-format cookies.txt exported from a Chrome extension (e.g., Get cookies.txt LOCALLY) | 导入 Chrome 扩展（如 Get cookies.txt LOCALLY）导出的 Netscape 格式 cookies.txt |
| `YtCookie_ImportDlgTitle` | YouTube cookies.txt を選択 | Select YouTube cookies.txt | 选择 YouTube cookies.txt |
| `YtCookie_ImportFilter` | Cookie ファイル (*.txt)\|*.txt\|すべて (*.*)\|*.* | Cookie files (*.txt)\|*.txt\|All files (*.*)\|*.* | Cookie 文件 (*.txt)\|*.txt\|所有文件 (*.*)\|*.* |
| `YtCookie_ImportInvalid` | 有効な Netscape 形式の YouTube Cookie が見つかりませんでした。 | No valid Netscape-format YouTube cookies were found in the selected file. | 所选文件中未找到有效的 Netscape 格式 YouTube Cookie。 |
| `YtCookie_BtnSave` | Cookie を保存して続行 | Save Cookies & Continue | 保存 Cookie 并继续 |
| `YtCookie_NotLoggedInConfirm` | YouTube へのログイン Cookie がまだ検出されていません。このまま保存しますか？ | YouTube login cookies have not been detected yet. Save anyway? | 尚未检测到 YouTube 登录 Cookie，仍要继续保存吗？ |
| `YtCookie_SaveFailed` | Cookie の取得に失敗しました。ページ読み込み完了後にもう一度お試しください。 | Failed to export cookies. Wait for the page to finish loading and try again. | 导出 Cookie 失败，请等待页面加载完成后重试。 |
| `YtCookie_InitFailed` | ブラウザの初期化に失敗しました | Failed to initialize browser | 浏览器初始化失败 |
| `YtCookie_NoRuntime` | Microsoft Edge WebView2 Runtime が見つかりません。Microsoft 公式サイトから WebView2 Runtime をインストールしてください。 | Microsoft Edge WebView2 Runtime was not found. Please install WebView2 Runtime from Microsoft. | 未找到 Microsoft Edge WebView2 Runtime，请先安装 WebView2 运行时。 |

---

## 14. 数値フィルタ

| Key | ja | en | zh |
|---|---|---|---|
| `Label_MetricMin` | 下限: | Min: | 下限: |
| `Label_MetricMax` | 上限: | Max: | 上限: |
| `FilterMetric_AvgSpeed` | 平均速度 | Avg Speed | 平均速度 |
| `FilterMetric_PeakSpeed` | 最大速度 | Peak Speed | 峰值速度 |
| `FilterMetric_Ipv4Latency` | 応答速度（v4） | Latency (v4) | 响应速度 (v4) |
| `FilterMetric_Ipv6Latency` | 応答速度（v6） | Latency (v6) | 响应速度 (v6) |
| `Tip_MetricFilter` | 数値フィルタの対象項目を選択 | Select the metric to filter by | 选择数值筛选项目 |
| `Tip_MetricThreshold` | 入力した数値以上の結果のみ表示（空欄で解除） | Show only results >= this value (leave empty to disable) | 仅显示大于等于此数值的结果（留空不限制） |
| `Tip_MetricThresholdMax` | 入力した数値以下の結果のみ表示（空欄で解除） | Show only results <= this value (leave empty to disable) | 仅显示小于等于此数值的结果（留空不限制） |
| `Tip_ClearMetricFilter` | 数値フィルタをクリア | Clear numeric filter | 清除数值筛选 |
| `Tip_Concurrency` *(※コード上「48」表記のまま／実上限は100)* | 並列判定モード（Ping / 送中 / 解鎖）の同時実行スレッド数（最大48・再起動不要） | Concurrent threads for parallel checks (Ping / Region / Unlock, up to 48, no restart needed) | 并发检测模式（Ping / 区域 / 解锁）的同时线程数（最高48，即时生效） |

---

## 15. コネクションタブ・列カスタマイズ・IPフィルタ

| Key | ja | en | zh |
|---|---|---|---|
| `Tab_SpeedTest` | スピードテスト | Speed Test | 速度测试 |
| `Tab_Connections` | コネクション | Connections | 连接 |
| `Conn_FilterActiveFmt` | アクティブ {0} | Active {0} | 活跃 {0} |
| `Conn_FilterClosedFmt` | クローズ {0} | Closed {0} | 已关闭 {0} |
| `Conn_FilterAllFmt` | 全て {0} | All {0} | 全部 {0} |
| `Conn_IpAll` | 全て | All | 全部 |
| `Conn_SearchTip` | 検索 \| Regex (ホスト / ルール / 代理チェーン / 送信元) | Search \| Regex (Host / Rule / Chains / Source) | 搜索 \| Regex (主机 / 规则 / 代理链 / 源地址) |
| `Conn_OpenMc2` | MC2を開く | Open MC2 | 打开 MC2 |
| `Conn_OpenMc2Tip` | ブラウザで MC2 (Zashboard) を開く | Open MC2 (Zashboard) in browser | 在浏览器中打开 MC2 (Zashboard) |
| `Conn_SettingsBtn` | 設定 | Setting | 设置 |
| `Conn_SettingsTip` | コネクション列の表示設定 | Connection column settings | 连接列显示设置 |
| `Conn_CollectOn` | 収集: ON | Collect: ON | 采集: 开 |
| `Conn_CollectOff` | 収集: OFF | Collect: OFF | 采集: 关 |
| `Conn_CollectTip` | ON の間は他の画面や最小化中でも常に接続情報を収集します（OFF で一時停止） | Continuously collect connection data even on other tabs or when minimized (OFF to pause) | 开启后即使切换到其他页面或最小化也会持续采集连接信息（关闭则暂停） |
| `Conn_Pause` *(旧キー残存)* | 一時停止 | Pause | 暂停 |
| `Conn_Resume` *(旧キー残存)* | 再開 | Resume | 继续 |
| `Conn_CloseSelected` | 選択切断 | Close Selected | 断开所选 |
| `Conn_CloseAll` | 全切断 | Close All | 断开全部 |
| `Conn_CloseSingleTip` | この接続を切断 | Close this connection | 断开此连接 |
| `Conn_Col_Host` | ホスト | Host | 主机 |
| `Conn_Col_Close` | 切断 | Close | 关闭 |
| `Conn_Col_RuleDest` | ルール / 宛先 | Rule / Dest | 规则 / 目标 |
| `Conn_Col_Chains` | 代理チェーン | Chains | 代理链 |
| `Conn_Col_DlSpeed` | DL速度 | DL speed | 下载速度 |
| `Conn_Col_UlSpeed` | UL速度 | UL speed | 上传速度 |
| `Conn_Col_DlTotal` | DL量 | DL | 下载 |
| `Conn_Col_UlTotal` | UL量 | UL | 上传 |
| `Conn_Col_Duration` | 接続時間 | Connect time | 连接时间 |
| `Conn_Col_Protocol` | プロトコル | Protocol | 协议 |
| `Conn_Col_Type` | タイプ | Type | 类型 |
| `Conn_Col_Process` | プロセス | Process | 进程 |
| `Conn_Col_RuleOnly` | ルール | Rule | 规则 |
| `Conn_Col_Outbound` | 出站ノード | Outbound | 出站节点 |
| `Conn_Col_SourceIp` | 送信元IP | Source IP | 源IP |
| `Conn_Col_SourcePort` | 送信元ポート | Source port | 源端口 |
| `Conn_Col_SourceFull` | 送信元 | Source | 源地址 |
| `Conn_Col_SniffHost` | スニッフホスト | Sniff host | 嗅探主机 |
| `Conn_Col_DestIp` | 遠端アドレス | Remote address | 远端地址 |
| `Conn_Col_DestPort` | 遠端ポート | Remote port | 远端端口 |
| `Conn_Menu_CopyRows` | 選択行をコピー (Ctrl+C) | Copy Selected Rows (Ctrl+C) | 复制所选行 (Ctrl+C) |
| `Conn_Menu_CopyHosts` | 選択したホストのみコピー | Copy Selected Hosts Only | 仅复制所选主机 |
| `Conn_Menu_SelectAll` | すべて選択 (Ctrl+A) | Select All (Ctrl+A) | 全选 (Ctrl+A) |
| `Conn_Menu_CloseSelected` | 選択した接続を切断 | Close Selected Connections | 断开所选连接 |
| `Conn_Menu_AutoFitColumn` | 列サイズを自動調整 | Auto-fit Column Width | 自动调整列宽 |
| `Conn_Menu_AutoFitAllColumns` | 全列サイズを自動調整 | Auto-fit All Column Widths | 自动调整所有列宽 |
| `Conn_SummaryInit` | 接続: 0 | Connections: 0 | 连接: 0 |
| `Conn_SummaryNoUrl` | ルーター API URL が未設定です | Router API URL is not set | 未设置路由器 API URL |
| `Conn_SummaryErrFmt` | 取得エラー: {0} | Fetch error: {0} | 获取错误: {0} |
| `Conn_SummaryCountFmt` | 接続: {0} | Connections: {0} | 连接: {0} |
| `Conn_SummaryTotalsFmt` | 累計 ↓ {0}  ↑ {1}  \|  メモリ: {2} | Total ↓ {0}  ↑ {1}  \|  Memory: {2} | 累计 ↓ {0}  ↑ {1}  \|  内存: {2} |
| `Conn_SummaryFmt` *(旧キー残存)* | 接続: {0}  \|  ↓ {1}  ↑ {2}  \|  累計 ↓ {3}  ↑ {4}  \|  メモリ: {5} | Connections: {0}  \|  ↓ {1}  ↑ {2}  \|  Total ↓ {3}  ↑ {4}  \|  Memory: {5} | 连接: {0}  \|  ↓ {1}  ↑ {2}  \|  累计 ↓ {3}  ↑ {4}  \|  内存: {5} |
| `Conn_StatusCopiedFmt` | クリップボードに {0} 件コピーしました | Copied {0} rows to clipboard | 已复制 {0} 条到剪贴板 |
| `Conn_LogCloseErrFmt` | 接続切断エラー ({0}): {1} | Close connection error ({0}): {1} | 断开连接错误 ({0}): {1} |
| `Conn_LogCloseAllErrFmt` | 全接続切断エラー: {0} | Close all connections error: {0} | 断开全部连接错误: {0} |
| `Conn_Dlg_Title` | コネクション設定 | Connection Settings | 连接设置 |
| `Conn_Dlg_CustomCols` | テーブル列のカスタマイズ | Customize Table Columns | 自定义表格列 |
| `Conn_Dlg_Hint` | ドラッグ＆ドロップで並び替え・追加・削除（または + / × ボタン） | Drag & drop to reorder, add, or remove (or click + / ×) | 拖放以排序、添加或移除（也可点击 + / × 按钮） |
| `Conn_Dlg_Enabled` | アクティブ | Active | 已启用 |
| `Conn_Dlg_Available` | 利用可能 | Available | 可用 |
| `Conn_Dlg_Reset` | 既定に戻す | Reset | 恢复默认 |
| `Conn_Dlg_Apply` | 適応 | Apply | 应用 |
| `Conn_Dlg_Save` | 保存 | Save | 保存 |
| `Conn_IpFilterBtn` | IPフィルタ | IP Filter | IP 筛选 |
| `Conn_IpFilterBtnFmt` | IPフィルタ ({0}) | IP Filter ({0}) | IP 筛选 ({0}) |
| `Conn_IpFilterTip` | 接続中の IP アドレス（IPv4 / IPv6）で絞り込み | Filter connections by IP address (IPv4 / IPv6) | 按已连接的 IP 地址 (IPv4 / IPv6) 筛选 |
| `Conn_MaxCountLabel` | 上限: | Max: | 上限: |
| `Conn_MaxCountTip` | 接続数の全体上限（0 で無制限） | Total connection limit (0 = unlimited) | 连接总数上限（0 为无限制） |
| `Conn_IpDlg_Title` | IPフィルタ | IP Filter | IP 筛选 |
| `Conn_IpDlg_Prompt` | 表示する IP アドレスを選択してください（IPv4 / IPv6 複数選択可）: | Select IP addresses to display (multiple IPv4 / IPv6 allowed): | 请选择要显示的 IP 地址（支持多选 IPv4 / IPv6）: |
| `Conn_IpDlg_Confirm` | 確定 | Confirm | 确定 |

---

## 16. 自動監視タブ（`AutoMonitorControl` / `AutoMonitorService`）

| Key | ja | en | zh |
|---|---|---|---|
| `Tab_AutoMonitor` | 自動監視 | Auto Monitor | 自动监控 |
| `Mon_ToggleOn` | 自動監視: ON | Auto Monitor: ON | 自动监控: 开 |
| `Mon_ToggleOff` | 自動監視: OFF | Auto Monitor: OFF | 自动监控: 关 |
| `Mon_ModeNormal` | 通常時間帯 | Normal Hours | 常规时段 |
| `Mon_ModePeak` | 夜間ピーク | Peak Hours | 晚高峰 |
| `Mon_BtnCheckNow` | 今すぐチェック | Check Now | 立即检测 |
| `Mon_BtnRefreshStandby` | スタンバイ補充 | Refresh Standby | 补充备用 |
| `Mon_TodayTrafficFmt` | 本日通信量: {0:F2} MB | Today Data: {0:F2} MB | 今日流量: {0:F2} MB |
| `Mon_StatusStopped` | 停止中 | Stopped | 已停止 |
| `Mon_StatusRunning` | 監視中 | Monitoring | 监控中 |
| `Mon_StatusPausedForTest` | テスト実行中のため一時停止 | Paused during speed test | 测速中暂停 |
| `Mon_Col_Enabled` | 監視 | Watch | 监控 |
| `Mon_Col_Group` | グループ | Group | 策略组 |
| `Mon_Col_CurrentNode` | 現在ノード | Current Node | 当前节点 |
| `Mon_Col_State` | 状態 | Status | 状态 |
| `Mon_Col_LiveDl` | 実DL速度 | Live DL | 实时下载 |
| `Mon_Col_LastPing` | 最終Ping | Last Ping | 最近延迟 |
| `Mon_Col_LastSpeed` | 最終速度 | Last Speed | 最近速度 |
| `Mon_Col_Standby` | スタンバイ候補 | Standby Pool | 备用候选 |
| `Mon_Col_LastChecked` | 最終確認 | Checked | 最后检测 |
| `Mon_State_Unknown` | 未確認 | Unknown | 未检测 |
| `Mon_State_Ok` | 正常 | OK | 正常 |
| `Mon_State_HighLatency` | 高遅延 | High Latency | 高延迟 |
| `Mon_State_ServiceNg` | サービス不可 | Service NG | 服务不可用 |
| `Mon_State_Dead` | DEAD | DEAD | DEAD |
| `Mon_State_Skipped` | スキップ | Skipped | 跳过 |
| `Mon_Group_Settings` | 監視スケジュール・しきい値設定 | Schedule & Thresholds | 监控计划与阈值设置 |
| `Mon_Group_Conditions` | フォールバック優先条件（地域・タグ） | Failover Priority Conditions | 故障转移优先条件（地区与标签） |
| `Mon_Group_Events` | 監視・自動切替履歴 | Monitor & Failover History | 监控与切换日志 |
| `Mon_Group_Logs` | リアルタイム処理ログ | Live Activity Log | 实时处理日志 |
| `Mon_Label_PeakHours` | 夜間ピーク帯: | Peak Hours: | 晚高峰时段: |
| `Mon_Label_NormalPingSec` | 通常Ping間隔(秒): | Normal Ping (s): | 常规Ping间隔(秒): |
| `Mon_Label_PeakPingSec` | 夜間Ping間隔(秒): | Peak Ping (s): | 高峰Ping间隔(秒): |
| `Mon_Label_NormalRefreshMin` | 通常補充間隔(分): | Normal Refresh (m): | 常规补充间隔(分): |
| `Mon_Label_PeakRefreshMin` | 夜間補充間隔(分): | Peak Refresh (m): | 高峰补充间隔(分): |
| `Mon_Label_MaxLatencyMs` | 遅延異常(ms): | Max Latency (ms): | 延迟异常阈值(ms): |
| `Mon_Label_ComfortLatencyMs` | 快適遅延(ms): | Comfort Latency (ms): | 舒适延迟上限(ms): |
| `Mon_Label_ComfortSpeedMbs` | 快適速度(MB/s): | Comfort Speed (MB/s): | 舒适速度下限(MB/s): |
| `Mon_Label_MicroSpeedMaxMb` | 計測上限(MB): | Micro Test Max (MB): | 微测速上限(MB): |
| `Mon_Label_StandbyCount` | スタンバイ枠: | Standby Slots: | 备用节点数: |
| `Mon_Label_CooldownMin` | クールダウン(分): | Cooldown (min): | 冷却时间(分): |
| `Mon_Label_YtRegionDays` | YouTube Region 頻度(日): | YT Region (days): | YouTube 区域频率(天): |
| `Mon_Label_GeminiDays` | Gemini Unlock 頻度(日): | Gemini Unlock (days): | Gemini 解锁频率(天): |
| `Mon_Label_AntigravityDays` | Antigravity Unlock 頻度(日): | Antigravity (days): | Antigravity 解锁频率(天): |
| `Mon_Chk_CloseConnOnSwitch` | 切替時に旧ノードの接続を切断 | Close old connections on switch | 切换时断开旧节点连接 |
| `Mon_Chk_FallbackAlive` | 速度未達でも生存最良ノードへフォールバック | Fallback to best alive node if all slow | 全速未达标时仍回退至最佳存活节点 |
| `Mon_Cond_ScopeDefault` | 共通デフォルト条件 | Global Default Conditions | 全局默认条件 |
| `Mon_Cond_UseCustom` | このグループ専用条件を使用 | Use custom conditions for this group | 为此策略组使用自定义条件 |
| `Mon_Cond_Add` | 条件追加 | Add Condition | 添加条件 |
| `Mon_Cond_Remove` | 削除 | Remove | 删除 |
| `Mon_Cond_Regions` | 地域: | Regions: | 地区: |
| `Mon_Cond_Multiplier` | 高倍率(×2等): | Multiplier (×2): | 高倍率(×2等): |
| `Mon_Cond_Ipv6` | IPv6: | IPv6: | IPv6: |
| `Mon_Cond_Include` | 含む: | Include: | 包含: |
| `Mon_Cond_Exclude` | 除外: | Exclude: | 排除: |
| `Mon_Tag_Any` | 問わない | Any | 不限 |
| `Mon_Tag_Exclude` | 除外 | Exclude | 排除 |
| `Mon_Tag_Only` | 必須 | Only | 仅限 |
| `Mon_EvCol_Time` | 時刻 | Time | 时间 |
| `Mon_EvCol_Type` | 種別 | Type | 类型 |
| `Mon_EvCol_Group` | グループ | Group | 策略组 |
| `Mon_EvCol_Change` | ノード変更 | Node Change | 节点变更 |
| `Mon_EvCol_Reason` | 理由 | Reason | 原因 |
| `Mon_EvCol_Traffic` | 通信量 | Data | 流量 |
| `Mon_EvType_Failover` | 緊急退避 | Failover | 紧急切换 |
| `Mon_EvType_Upgrade` | 本切替 | Upgrade | 优化切换 |
| `Mon_EvType_Alert` | 異常検知 | Alert | 异常告警 |
| `Mon_EvType_Refresh` | 予備補充 | Refresh | 备用补充 |
| `Mon_EvType_Info` | 情報 | Info | 信息 |
| `Mon_Warn_NoYtCn` | ⚠ 現在判定CNがありません | ⚠ No CN nodes available | ⚠ 当前无判定为 CN 的节点 |

---

## 17. ルールセット管理・SSH・タスクトレイ・定期更新・プロキシグループ追加

### 17.1 共通ボタン・SSH・タスクトレイ・MC2 再起動

| Key | ja | en | zh |
|---|---|---|---|
| `Btn_Edit` | 編集 | Edit | 编辑 |
| `Btn_Open` | 開く | Open | 打开 |
| `Btn_Ruleset` | ルールセット | Ruleset | 规则集 |
| `Btn_ResetMc2` | 再起動 | Reset | 重启 |
| `Btn_Exit` | 終了 | Exit | 退出 |
| `Tip_ExitApp` | アプリケーションを完全に終了します | Exit the application completely | 直接退出程序 |
| `Status_RouterSshFetching` *(※文言に旧ファイル名表記)* | SSH で MMU_Airports.yaml を取得中... | Fetching MMU_Airports.yaml via SSH... | 正在通过 SSH 获取 MMU_Airports.yaml... |
| `Status_RouterSshOpened` *(※文言に旧ファイル名表記)* | MMU_Airports.yaml を開きました（保存すると自動反映） | Opened MMU_Airports.yaml (auto-uploads on save) | 已打开 MMU_Airports.yaml（保存后自动同步） |
| `Status_RouterSshSynced` *(※文言に旧ファイル名表記)* | MMU_Airports.yaml をルーターへ保存しました | Synced MMU_Airports.yaml to router | 已将 MMU_Airports.yaml 同步至路由器 |
| `Status_RouterSshErrFmt` | SSH 編集エラー: {0} | SSH edit error: {0} | SSH 编辑失败: {0} |
| `Status_RouterMc2Restarting` | Magic Catling 2 を再起動中... | Restarting Magic Catling 2... | 正在重启 Magic Catling 2... |
| `Status_RouterMc2Restarted` | Magic Catling 2 の再起動が完了しました | Magic Catling 2 restarted | Magic Catling 2 重启完成 |
| `Status_RouterMc2RestartErrFmt` | MC2 再起動エラー: {0} | MC2 restart error: {0} | MC2 重启失败: {0} |
| `Dlg_ConfirmRestartMc2` | Magic Catling 2を再起動します。よろしいですか？ | Restart Magic Catling 2. Are you sure? | 即将重启 Magic Catling 2，是否继续？ |
| `Tray_Show` | ウィンドウを表示 | Show Window | 显示主窗口 |
| `Tray_Exit` | 終了 | Exit | 退出 |
| `Tray_MinimizedTip` | タスクトレイに格納しました（右クリックで終了） | Minimized to system tray (right-click to exit) | 已最小化到系统托盘（右键点击退出） |

### 17.2 Ruleset 基本・URL 編集・双方向 `.mrs` 変換（`Ruleset_*`）

| Key | ja | en | zh |
|---|---|---|---|
| `Ruleset_DialogTitle` | MC2 ルールセット管理 | MC2 Rulesets | MC2 规则集管理 |
| `Ruleset_BtnSaveApply` | 保存して適応 | Save & Apply | 保存并即时生效 |
| `Ruleset_BtnEnableSelected` | 選択を ON | Enable Selected | 启用所选 |
| `Ruleset_BtnDisableSelected` | 選択を OFF | Disable Selected | 禁用所选 |
| `Ruleset_DisabledBadge` | OFF | OFF | 已禁用 |
| `Ruleset_MrsReadOnlyBadge` | 閲覧専用（.mrs 変換表示） | Read-only (.mrs decoded) | 只读（.mrs 转换显示） |
| `Ruleset_MrsReadOnlyCountFmt` | 閲覧専用（.mrs 変換表示） · {0:N0} 件 | Read-only (.mrs decoded) · {0:N0} rules | 只读（.mrs 转换显示） · {0:N0} 条 |
| `Ruleset_MrsEditingBadge` | 編集中（保存時に .mrs 変換） | Editing (compiles to .mrs on save) | 编辑中（保存时转换为 .mrs） |
| `Ruleset_SubUrlPlaceholder` | サブスク URL を入力 | Subscription URL | 输入订阅 URL |
| `Ruleset_StatusSavingUrlFmt` | [{0}] URL を YAML へ保存・Hot Reload 中... | [{0}] Saving URL to YAML & Hot Reloading... | [{0}] 正在将 URL 写入 YAML 并热重载... |
| `Ruleset_StatusUrlSavedFmt` | [{0}] URL を保存し Hot Reload で反映しました | [{0}] URL saved & applied via Hot Reload | [{0}] URL 已保存并热重载生效 |
| `Ruleset_StatusUrlSaveErrFmt` | [{0}] URL 保存エラー: {1} | [{0}] Failed to save URL: {1} | [{0}] URL 保存失败: {1} |
| `Ruleset_StatusSavingMrsFmt` | [{0}] .list を .mrs へ変換・上書き保存中... | [{0}] Converting .list to .mrs & overwriting... | [{0}] 正在将 .list 转换为 .mrs 并覆盖保存... |
| `Ruleset_StatusMrsSavedFmt` | [{0}] .mrs を変換して上書き保存しました（{1:N0} 件） | [{0}] Compiled & saved .mrs ({1:N0} rules) | [{0}] .mrs 已转换并覆盖保存（{1:N0} 条） |
| `Ruleset_StatusMrsSaveErrFmt` | [{0}] .mrs 保存エラー: {1} | [{0}] Failed to save .mrs: {1} | [{0}] .mrs 保存失败: {1} |
| `Ruleset_BtnConvertMrs` | mrs変換 | Convert .mrs | 转换mrs |
| `Ruleset_TipConvertMrs` | このルールセット（domain / ipcidr / classical）を .mrs に変換し、YAML の behavior・format・path (*.mrs) を自動更新します | Convert this ruleset (domain / ipcidr / classical) to .mrs and update YAML behavior, format & path (*.mrs) automatically | 将此规则集（domain / ipcidr / classical）转换为 .mrs，并自动更新 YAML 中的 behavior、格式与路径 (*.mrs) |
| `Ruleset_StatusConvertingToMrsFmt` | [{0}] .mrs へ変換し YAML を更新中... | [{0}] Converting to .mrs & updating YAML... | [{0}] 正在转换为 .mrs 并更新 YAML... |
| `Ruleset_StatusConvertedToMrsFmt` | [{0}] .mrs 変換と YAML 更新・Hot Reload が完了しました | [{0}] Converted to .mrs, updated YAML & Hot Reloaded | [{0}] 已转换为 .mrs 并完成 YAML 更新与热重载 |
| `Ruleset_StatusConvertToMrsErrFmt` | [{0}] .mrs 変換エラー: {1} | [{0}] .mrs conversion error: {1} | [{0}] .mrs 转换失败: {1} |
| `Ruleset_BtnConvertList` | list変換 | Convert .list | 转换list |
| `Ruleset_BtnConvertYaml` | yaml変換 | Convert .yaml | 转换yaml |
| `Ruleset_DlgFromMrsTitleFmt` | {0} へ変換 | Convert to {0} | 转换为 {0} |
| `Ruleset_DlgFromMrsPromptFmt` | ルールセット「{0}」を {1} 形式へ変換します。\n変換後のタイプ（behavior）を選択してください。 | Convert ruleset "{0}" to {1} format.\nSelect the target rule type (behavior): | 将规则集“{0}”转换为 {1} 格式。\n请选择转换后的规则类型（behavior）： |
| `Ruleset_StatusConvertingFromMrsFmt` | [{0}] {1} ({2}) へ変換・YAML 更新中... | [{0}] Converting to {1} ({2}) & updating YAML... | [{0}] 正在转换为 {1} ({2}) 并更新 YAML... |
| `Ruleset_StatusConvertedFromMrsFmt` | [{0}] {1} ({2}) へ変換し YAML 更新・Hot Reload が完了しました | [{0}] Converted to {1} ({2}), updated YAML & Hot Reloaded | [{0}] 已转换为 {1} ({2}) 并完成 YAML 更新与热重载 |
| `Ruleset_StatusConvertFromMrsErrFmt` | [{0}] {1} 変換エラー: {2} | [{0}] {1} conversion error: {2} | [{0}] {1} 转换失败: {2} |
| `Ruleset_LoadingDefault` | ルーターからルールセットを取得中... | Fetching ruleset from router... | 正在从路由器获取规则集... |
| `Ruleset_LoadingMrs` | .mrs を取得・変換中... | Fetching & converting .mrs... | 正在获取并转换 .mrs... |
| `Ruleset_StatusConvertingMrsFmt` | [{0}] .mrs を取得・変換中... | [{0}] Fetching & converting .mrs... | [{0}] 正在获取并转换 .mrs... |
| `Ruleset_StatusConvertedMrsFmt` | [{0}] .mrs の変換完了（閲覧専用・{1:N0} 件） | [{0}] .mrs converted (Read-only · {1:N0} rules) | [{0}] .mrs 转换完成（只读 · {1:N0} 条） |
| `Ruleset_StatusMrsFromCacheFmt` | [{0}] キャッシュから表示（閲覧専用・{1:N0} 件） | [{0}] Loaded from cache (Read-only · {1:N0} rules) | [{0}] 从缓存加载（只读 · {1:N0} 条） |
| `Ruleset_TipOpenMrsTxt` | 変換済みルールを既定のテキストエディタで開く（閲覧用） | Open decoded ruleset in default text editor (read-only) | 使用系统默认文本编辑器打开转换后的规则（仅查看） |
| `Ruleset_StatusOpenedMrsTxtFmt` | [{0}] 変換済みテキストを既定エディタで開きました | [{0}] Opened decoded ruleset in default text editor | [{0}] 已在默认文本编辑器中打开转换后的规则 |
| `Ruleset_EntryFilterTip` | このルールセット内をキーワードで絞り込み | Filter rules in this ruleset by keyword | 按关键词筛选此规则集内的规则 |
| `Ruleset_EntriesCountFmt` | {0:N0} 件 | {0:N0} rules | {0:N0} 条 |
| `Ruleset_EntriesFilteredFmt` | 一致: {0:N0} / {1:N0} 件 | Matched: {0:N0} / {1:N0} | 匹配: {0:N0} / {1:N0} 条 |
| `Ruleset_ErrPathNotFound` | ファイルパスを特定できませんでした | Could not resolve remote file path | 无法定位远程文件路径 |
| `Ruleset_ErrMihomoNotFound` | mihomo.exe が見つかりません。メイン画面の「ツール」から mihomo.exe を取得または指定してください。 | mihomo.exe was not found. Please download or select mihomo.exe in the Tools section on the main window. | 未找到 mihomo.exe，请在主界面的“组件工具”中下载或指定 mihomo.exe。 |
| `Ruleset_ErrMrsTimeoutFmt` | .mrs の変換がタイムアウトしました（{0}秒）。 | .mrs conversion timed out ({0}s). | .mrs 转换超时（{0}秒）。 |

### 17.3 ルール編集・ソート・削除・更新（`Rs_*`、新規）

| Key | ja | en | zh |
|---|---|---|---|
| `Rs_TabRules` | ルール | Rules | 规则 |
| `Rs_TabProxyGroups` | プロキシグループ | Proxy Groups | 代理组 |
| `Rs_BtnExpandAll` | すべて展開 | Expand All | 全部展开 |
| `Rs_BtnCollapseAll` | すべて折りたたむ | Collapse All | 全部折叠 |
| `Rs_BtnAddProxyGroup` | + グループ追加 | + Add Group | + 添加代理组 |
| `Rs_FilterAllFmt` | 全て {0} | All {0} | 全部 {0} |
| `Rs_FilterRuleFmt` | 個別ルール {0} | Rules {0} | 规则 {0} |
| `Rs_SelectionSummaryFmt` | 選択: {0} 件（Shift+クリックで範囲選択） | Selected: {0} (Shift+Click for range) | 已选: {0} 项（Shift+点击范围选择） |
| `Rs_RuleCountFmt` |  · {0:N0} ルール |  · {0:N0} rules |  · {0:N0} 条规则 |
| `Rs_EntryCountFmt` | {0:N0} 件 | {0:N0} items | {0:N0} 项 |
| `Rs_EntryMatchFmt` | 一致: {0:N0} / {1:N0} 件 | Match: {0:N0} / {1:N0} | 匹配: {0:N0} / {1:N0} |
| `Rs_RefreshTip` | このルールセットを更新 | Update this ruleset | 更新此规则集 |
| `Rs_RefreshAllTip` | すべてのルールセットを更新 | Update all rulesets | 更新所有规则集 |
| `Rs_LoadedFmt` | 取得完了: 全 {0} 件（RuleSet {1} 件） | Loaded: {0} total ({1} RuleSets) | 已获取: 共 {0} 项（RuleSet {1} 项） |
| `Rs_BatchOnFmt` | 選択した {0} 件を ON にしました | Enabled {0} selected items | 已启用所选的 {0} 项 |
| `Rs_BatchOffFmt` | 選択した {0} 件を OFF にしました | Disabled {0} selected items | 已禁用所选的 {0} 项 |
| `Rs_BtnAddRule` | ＋ ルール追加 | + Add Rule | ＋ 添加规则 |
| `Rs_BtnSort` | ソート | Sort | 排序 |
| `Rs_BtnSave` | 保存 | Save | 保存 |
| `Rs_BtnCancel` | キャンセル | Cancel | 取消 |
| `Rs_BtnAdd` | 追加 | Add | 添加 |
| `Rs_BtnDelete` | 削除 | Delete | 删除 |
| `Rs_BtnYes` | はい | Yes | 确定 |
| `Rs_AddPayloadPlaceholder` | 例: example.com | e.g. example.com | 匹配内容，如 example.com |
| `Rs_AddSectionPlaceholder` | 分類を選択 | Select section | 选择分类 |
| `Rs_EditSectionTip` | 分類コメントを編集 | Edit section comment | 编辑分类注释 |
| `Rs_EditSectionTitle` | 分類コメントの編集 | Edit Section Comment | 编辑分类注释 |
| `Rs_EditSectionDesc` | yaml_use / yaml_bak の rule-providers: と rules: を「# コメント」形式で更新します。 | Updates rule-providers: and rules: in both yaml_use and yaml_bak using "# comment" format. | 将同时以「# 注释」格式更新 yaml_use 与 yaml_bak 中的 rule-providers: 和 rules:。 |
| `Rs_StatusSectionUpdatingFmt` | コメントを更新中: {0} ... | Updating comment: {0} ... | 正在更新注释: {0} ... |
| `Rs_StatusSectionUpdatedFmt` | コメントを更新しました（{0} ファイル）: # {1} | Updated comment ({0} files): # {1} | 已更新注释（{0} 个文件）: # {1} |
| `Rs_StatusEnterPayload` | マッチ内容を入力してください。 | Please enter a match value. | 请输入匹配内容。 |
| `Rs_StatusAddingRuleFmt` | ルールを追加中: {0} ... | Adding rule: {0} ... | 正在添加规则: {0} ... |
| `Rs_StatusAddRuleErrFmt` | 追加/反映エラー: {0} | Add/reload error: {0} | 添加/生效失败: {0} |
| `Rs_StatusAddedRuleFmt` | ルールを追加・反映しました: {0} | Rule added & reloaded: {0} | 已添加规则并热重载生效: {0} |
| `Rs_StatusSortNoRaw` | YAML の元ルール行が取得できていないためソートできません。更新後に再試行してください。 | Cannot sort because raw YAML rule lines were not loaded. Please refresh and try again. | 未获取到 YAML 原始规则行，无法排序。请刷新后重试。 |
| `Rs_StatusSortHint` | ドラッグでルールを並び替え、「保存」で反映または「キャンセル」で元に戻せます。 | Drag rules to reorder, click Save to apply, or Cancel to revert. | 拖拽调整规则顺序，点击“保存”生效或点击“取消”还原。 |
| `Rs_StatusSortCancelled` | ソートをキャンセルしました。 | Sorting cancelled. | 已取消排序。 |
| `Rs_StatusSortSaving` | 並び替えを保存・反映中... | Saving & reloading new order... | 正在保存排序并热重载... |
| `Rs_StatusSortSaveErrFmt` | 保存/反映エラー: {0} | Save/reload error: {0} | 保存/生效失败: {0} |
| `Rs_StatusSortSaved` | 並び替えを保存し、Hot Reload で反映しました。 | Order saved and applied via Hot Reload. | 排序已保存并通过热重载生效。 |
| `Rs_StatusRefreshingSingleFmt` | [{0}] を更新中... | Updating [{0}]... | 正在更新 [{0}]... |
| `Rs_StatusRefreshedSingleFmt` | [{0}] を更新しました | Updated [{0}] | 已更新 [{0}] |
| `Rs_StatusRefreshSingleFailFmt` | [{0}] の更新に失敗しました | Failed to update [{0}] | 更新 [{0}] 失败 |
| `Rs_StatusRefreshingAllFmt` | 全ルールセットを更新中 ({0}/{1})... | Updating all rulesets ({0}/{1})... | 正在更新所有规则集 ({0}/{1})... |
| `Rs_StatusRefreshedAllFmt` | 全ルールセットの更新完了（成功 {0} / 失敗 {1}） | All rulesets updated (OK {0} / Failed {1}) | 所有规则集更新完成（成功 {0} / 失败 {1}） |
| `Rs_CopiedCountFmt` | {0:N0} 件をコピーしました | Copied {0:N0} items | 已复制 {0:N0} 项 |
| `Rs_LinesCountFmt` | {0:N0} 行 | {0:N0} lines | {0:N0} 行 |
| `Rs_LinesMatchFmt` | 一致: {0:N0} / {1:N0} 行 | Matched: {0:N0} / {1:N0} lines | 匹配: {0:N0} / {1:N0} 行 |
| `Rs_EditRuleTip` | このルールを編集 | Edit this rule | 编辑此规则 |
| `Rs_ChangeTargetTip` | クリックしてターゲットを変更 | Click to change target | 点击更改目标 |
| `Rs_StatusUpdatingRuleFmt` | ルールを更新中: {0} ... | Updating rule: {0} ... | 正在更新规则: {0} ... |
| `Rs_StatusUpdatedRuleFmt` | ルールを更新・反映しました: {0} | Rule updated & reloaded: {0} | 已更新规则并热重载生效: {0} |
| `Rs_StatusUpdateRuleErrFmt` | 更新/反映エラー: {0} | Update/reload error: {0} | 更新/生效失败: {0} |
| `Rs_DeleteConfirmTitle` | ルールの削除確認 | Confirm Rule Deletion | 确认删除规则 |
| `Rs_DeleteConfirmDescFmt` | 以下の {0} 件のルールを削除します。よろしいですか？ | Delete the following {0} rule(s)? | 确定要删除以下 {0} 条规则吗？ |
| `Rs_StatusDeletingRulesFmt` | {0} 件のルールを削除中... | Deleting {0} rule(s)... | 正在删除 {0} 条规则... |
| `Rs_StatusDeletedRulesFmt` | {0} 件のルールを削除・反映しました | Deleted & reloaded {0} rule(s) | 已删除 {0} 条规则并热重载生效 |
| `Rs_StatusDeleteRulesErrFmt` | 削除/反映エラー: {0} | Delete/reload error: {0} | 删除/生效失败: {0} |

### 17.4 定期更新スケジューラ（`Rs_Sched*` / `Rs_Day_*`、新規）

| Key | ja | en | zh |
|---|---|---|---|
| `Rs_BtnSchedule` | タイマー | Schedule | 定时 |
| `Rs_BtnScheduleTip` | ルールセットの定期更新と自動 .mrs 変換を設定 | Configure scheduled ruleset updates and automatic .mrs conversion | 设置规则集定时更新与自动 .mrs 转换 |
| `Rs_SchedTitle` | ルールセット定期更新設定 | Scheduled Ruleset Updates | 规则集定时更新设置 |
| `Rs_SchedEnable` | 定期更新を有効にする | Enable scheduled updates | 启用定时更新 |
| `Rs_SchedMode` | 更新スケジュール | Schedule mode | 更新方式 |
| `Rs_SchedModeDaily` | 毎日 固定時刻 | Daily at fixed time | 每天固定时间 |
| `Rs_SchedModeWeekly` | 毎週 固定曜日・時刻 | Weekly on day & time | 每周固定时间 |
| `Rs_SchedModeMonthly` | 毎月 固定日・時刻 | Monthly on day & time | 每月固定日期与时间 |
| `Rs_SchedModeInterval` | 指定時間ごと | Every N hours | 每隔指定小时 |
| `Rs_SchedWeekday` | 曜日 | Day of week | 星期 |
| `Rs_SchedDayOfMonth` | 日付 | Day of month | 日期 |
| `Rs_SchedDaySuffix` | 日 |  | 日 |
| `Rs_SchedTime` | 実行時刻 | Time | 执行时间 |
| `Rs_SchedInterval` | 更新間隔 | Interval | 更新间隔 |
| `Rs_SchedHoursSuffix` | 時間ごと | hour(s) | 小时 |
| `Rs_SchedAutoMrs` | 更新後に自動で .mrs 変換 | Auto-convert to .mrs after update | 更新后自动转换 .mrs |
| `Rs_SchedAutoMrsDesc` | 有効にすると、定期更新のたびに変換可能なルールセット（domain / ipcidr）を自動で .mrs 変換・YAML 更新します。 | Automatically converts all eligible rulesets (domain / ipcidr) to .mrs and updates YAML after each scheduled update. | 开启后，每次定时更新都会自动将所有支持转换的规则集（domain / ipcidr）转换为 .mrs 并更新 YAML。 |
| `Rs_SchedNextRunFmt` | 次回実行予定: {0} | Next run: {0} | 下次执行时间: {0} |
| `Rs_SchedNextRunDisabled` | 次回実行予定: 無効 | Next run: Disabled | 下次执行时间: 未启用 |
| `Rs_SchedLastRunFmt` | 前回実行: {0} | Last run: {0} | 上次执行: {0} |
| `Rs_SchedLastRunNone` | 前回実行: なし | Last run: Never | 上次执行: 无 |
| `Rs_SchedBtnRunNow` | 今すぐ実行 | Run Now | 立即执行 |
| `Rs_SchedStatusRunning` | 定期更新を実行中... | Running scheduled update... | 正在执行定时更新... |
| `Rs_SchedStatusAlreadyRunning` | 定期更新は既に実行中です。 | A scheduled update is already running. | 定时更新已在运行中。 |
| `Rs_SchedLogManualStart` | [タイマー] ルールセットの手動一括更新を開始します... | [Schedule] Starting manual ruleset update... | [定时] 开始手动批量更新规则集... |
| `Rs_SchedLogAutoStart` | [タイマー] ルールセットの定期更新を開始します... | [Schedule] Starting scheduled ruleset update... | [定时] 开始定时更新规则集... |
| `Rs_SchedLogNoProviders` | [タイマー] 更新対象のルールセットが見つかりませんでした。 | [Schedule] No rule providers found. | [定时] 未找到可更新的规则集。 |
| `Rs_SchedLogDoneFmt` | [タイマー] ルールセット更新完了: 成功 {0} / 失敗 {1} | [Schedule] Ruleset update completed: {0} ok / {1} failed | [定时] 规则集更新完成: 成功 {0} / 失败 {1} |
| `Rs_SchedLogDoneWithMrsFmt` | [タイマー] 更新完了: 成功 {0} / 失敗 {1} \| 自動mrs変換: {2} 件 (失敗 {3}) | [Schedule] Update done: {0} ok / {1} failed \| Auto .mrs: {2} converted ({3} failed) | [定时] 更新完成: 成功 {0} / 失败 {1} \| 自动转mrs: {2} 个 (失败 {3}) |
| `Rs_SchedLogErrFmt` | [タイマー] ルールセット更新エラー: {0} | [Schedule] Ruleset update error: {0} | [定时] 规则集更新失败: {0} |
| `Rs_Day_0` | 日曜日 | Sunday | 星期日 |
| `Rs_Day_1` | 月曜日 | Monday | 星期一 |
| `Rs_Day_2` | 火曜日 | Tuesday | 星期二 |
| `Rs_Day_3` | 水曜日 | Wednesday | 星期三 |
| `Rs_Day_4` | 木曜日 | Thursday | 星期四 |
| `Rs_Day_5` | 金曜日 | Friday | 星期五 |
| `Rs_Day_6` | 土曜日 | Saturday | 星期六 |

### 17.5 プロキシグループ追加ダイアログ（`Rs_Pg*`、新規）

| Key | ja | en | zh |
|---|---|---|---|
| `Rs_PgDlgTitle` | プロキシグループを追加 | Add Proxy Group | 添加代理组 |
| `Rs_PgDlgAddTop` | 一番上に追加 | Add to Top | 添加到顶部 |
| `Rs_PgDlgAddBottom` | 一番下に追加 | Add to Bottom | 添加到底部 |
| `Rs_PgSecBasic` | 基本設定 | Basic Settings | 基础设置 |
| `Rs_PgSecMembers` | ノード・プロバイダ指定 | Proxies & Providers | 节点与提供者 |
| `Rs_PgSecHealth` | 疎通・遅延テスト設定 | Health Check Settings | 测速与健康检查 |
| `Rs_PgSecBalance` | 負荷分散・Smart 設定 | Load-Balance / Smart Settings | 负载均衡 / Smart 设置 |
| `Rs_PgSecAdvanced` | 表示・ネットワーク設定 | Display & Network Settings | 显示与网络选项 |
| `Rs_PgLblName` | グループ名 | Group Name | 代理组名称 |
| `Rs_PgPhName` | 例: 🎬 Netflix | e.g. 🎬 Netflix | 例如: 🎬 Netflix |
| `Rs_PgLblType` | タイプ | Type | 类型 |
| `Rs_PgLblProxies` | proxies（ノード / 他グループ・改行またはカンマ区切り） | proxies (one per line or comma-separated) | proxies（节点 / 其他代理组，换行或逗号分隔） |
| `Rs_PgPhProxies` | 例:\nDIRECT\n🎯 Proxy | e.g.\nDIRECT\n🎯 Proxy | 例如:\nDIRECT\n🎯 Proxy |
| `Rs_PgQuickAddHint` | 既存グループから挿入: | Insert existing group: | 快速插入已有代理组: |
| `Rs_PgLblUse` | use（proxy-providers 名・改行またはカンマ区切り） | use (proxy-providers, line or comma-separated) | use（proxy-providers 名称，换行或逗号分隔） |
| `Rs_PgPhUse` | 例: airport_provider | e.g. airport_provider | 例如: airport_provider |
| `Rs_PgLblIncludeAll` | 全ノード・プロバイダを含める (include-all) | Include all proxies & providers (include-all) | 包含全部节点和提供者 (include-all) |
| `Rs_PgLblIncludeAllProxies` | 全プロキシを含める (include-all-proxies) | Include all proxies (include-all-proxies) | 包含全部节点 (include-all-proxies) |
| `Rs_PgLblIncludeAllProviders` | 全プロバイダを含める (include-all-providers) | Include all providers (include-all-providers) | 包含全部提供者 (include-all-providers) |
| `Rs_PgLblFilter` | 抽出正規表現 (filter) | Filter regex (filter) | 筛选正则 (filter) |
| `Rs_PgPhFilter` | 例: (?i)日本\|JP | e.g. (?i)JP\|Japan | 例如: (?i)日本\|JP |
| `Rs_PgLblExcludeFilter` | 除外正規表現 (exclude-filter) | Exclude regex (exclude-filter) | 排除正则 (exclude-filter) |
| `Rs_PgPhExcludeFilter` | 例: (?i)倍\|倍率\|expire | e.g. (?i)expire\|traffic | 例如: (?i)倍率\|到期 |
| `Rs_PgLblExcludeType` | 除外プロトコル (exclude-type) | Exclude protocol (exclude-type) | 排除协议类型 (exclude-type) |
| `Rs_PgPhExcludeType` | 例: ss\|vmess\|direct | e.g. ss\|vmess\|direct | 例如: ss\|vmess\|direct |
| `Rs_PgLblUrl` | テスト URL (url) | Test URL (url) | 测速地址 (url) |
| `Rs_PgPhUrl` | https://www.gstatic.com/generate_204 | https://www.gstatic.com/generate_204 | https://www.gstatic.com/generate_204 |
| `Rs_PgLblInterval` | テスト間隔・秒 (interval) | Interval in sec (interval) | 测速间隔·秒 (interval) |
| `Rs_PgLblTimeout` | タイムアウト・ms (timeout) | Timeout in ms (timeout) | 超时时间·ms (timeout) |
| `Rs_PgLblTolerance` | 切替許容差・ms (tolerance) | Tolerance in ms (tolerance) | 容差·ms (tolerance) |
| `Rs_PgLblMaxFailed` | 最大失敗回数 (max-failed-times) | Max failed times (max-failed-times) | 最大失败次数 (max-failed-times) |
| `Rs_PgLblExpectedStatus` | 期待ステータス (expected-status) | Expected status (expected-status) | 期望状态码 (expected-status) |
| `Rs_PgPhExpectedStatus` | 例: 204 または 200-399 | e.g. 204 or 200-399 | 例如: 204 或 200-399 |
| `Rs_PgLblLazy` | 遅延テスト (lazy) | Lazy check (lazy) | 懒加载测速 (lazy) |
| `Rs_PgOptDefault` | 未指定 (デフォルト) | Unset (Default) | 未指定（默认） |
| `Rs_PgLblStrategy` | 負荷分散方式 (strategy) | Strategy (strategy) | 负载均衡策略 (strategy) |
| `Rs_PgLblUseLightGbm` | LightGBM を使用 (uselightgbm) | Use LightGBM (uselightgbm) | 启用 LightGBM (uselightgbm) |
| `Rs_PgLblCollectData` | データ収集 (collectdata) | Collect data (collectdata) | 收集数据 (collectdata) |
| `Rs_PgLblPolicyPriority` | 優先重み (policy-priority) | Policy priority (policy-priority) | 策略权重 (policy-priority) |
| `Rs_PgPhPolicyPriority` | 例: '1:HK;0.8:JP' | e.g. '1:HK;0.8:JP' | 例如: '1:HK;0.8:JP' |
| `Rs_PgLblIcon` | アイコン URL (icon) | Icon URL (icon) | 图标链接 (icon) |
| `Rs_PgPhIcon` | https://... | https://... | https://... |
| `Rs_PgLblHidden` | UI 上で非表示 (hidden) | Hide from panel (hidden) | 在面板中隐藏 (hidden) |
| `Rs_PgLblDisableUdp` | UDP を無効化 (disable-udp) | Disable UDP (disable-udp) | 禁用 UDP (disable-udp) |
| `Rs_PgLblInterfaceName` | ネットワークIF名 (interface-name) | Interface name (interface-name) | 指定出口网卡 (interface-name) |
| `Rs_PgLblRoutingMark` | ルーティングマーク (routing-mark) | Routing mark (routing-mark) | 路由标记 (routing-mark) |
| `Rs_PgErrNameRequired` | グループ名は必須です。 | Group name is required. | 代理组名称为必填项。 |
| `Rs_PgErrMemberRequired` | proxies / use / include-all のいずれか 1 つ以上を指定してください。 | Specify at least one of proxies, use, or include-all options. | proxies、use 或 include-all 选项至少需要指定一项。 |
| `Rs_PgErrInvalidNumberFmt` | {0} には正の整数を入力してください。 | {0} must be a positive integer. | {0} 必须为正整数。 |
| `Rs_PgStatusAddingFmt` | プロキシグループ「{0}」を追加・Hot Reload 中... | Adding proxy group "{0}" & Hot Reloading... | 正在添加代理组“{0}”并热重载... |
| `Rs_PgStatusAddedFmt` | プロキシグループ「{0}」を追加し、Hot Reload で反映しました。 | Proxy group "{0}" added and applied via Hot Reload. | 已添加代理组“{0}”并热重载生效。 |
| `Rs_PgStatusAddErrFmt` | プロキシグループ追加エラー: {0} | Failed to add proxy group: {0} | 添加代理组失败: {0} |
