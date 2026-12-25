# ClashBoard 設計仕様書

対象: WinUI 3 版 `ClashBoard`（`net11.0-windows10.0.26100.0` / Windows App SDK / Unpackaged ポータブル構成）
方針:
- 現行コードベースで確認できた**全仕様・全機能・全計算式・全正規表現・全定数・全エンドポイント**を省略・圧縮せず網羅的に記載する。
- 多言語リソース（全 697 キー、日・英・中 3 言語）の完全な一覧は別ファイル **`localization_keys.md`** に分離・同期している。
- コード上で確認できない項目・未接続/未実装機能は「**【未実装】**」「**【未接続】**」と事実ベースで明記する。

---

## 目次
- **§1. プロジェクト基盤・データモデル・永続化・ローカライズ**
- **§2. 外部プロセス制御（mihomo）・購読取得・ルーターAPI/SSH連携・ルールセット管理**
- **§3. 計測エンジン・ネットワーク通信ロジック・静穏キャリブレーション**
- **§4. メインウィンドウ・スピードテスト画面・結果ペイン**
- **§5. 「コネクション」タブ・設定/IPフィルタダイアログ・共通ダイアログ**
- **§6. 「自動監視」タブ・自動死活監視・フェイルオーバー機能**
- **§7. 現時点での未実装・既知の制約リスト**
- **§8. WinUI 3 アーキテクチャ・実装ファイル構成**
- **付録A. 計測モード一覧**
- **付録B. 定数・正規表現一覧**

---

## §1. プロジェクト基盤・データモデル・永続化・ローカライズ

### 1.1 目的とアプリ概要
Clash/Mihomo 形式のプロキシ購読（サブスクリプション）のノードを、ローカルまたはルーター（MC2/MC3）上の RAM（`/tmp`）で独立起動した **mihomo コア** 経由で一括計測する WinUI 3 デスクトップアプリ。
- **スピードテスト機能**: Ping(204)、YouTube/Gemini/Antigravity の地域・解禁判定、Google/GitHub/Cloudflare/YouTube/Twitter(X)/Telegram/任意 URL のダウンロード速度、静穏キャリブレーション（応答時間の高精度再計測）、結果タブの左右分割・JSON 保存/読込。
- **ルーター連携・ルールセット管理機能**: Mihomo External Controller API によるノードグループ操作・リアルタイム接続監視/フィルタ/列カスタマイズ/切断、SSH 連携によるルーター上 YAML 編集・MC2/MC3 再起動・ルールセット管理（ルール CRUD・ドラッグソート・分類コメント編集・双方向 `.mrs` 変換・定期更新スケジューラ・プロキシグループ追加）。
- **自動監視機能**: 複数プロファイルを横断する 3 層ハイブリッド監視（パッシブ異常検知＋グループ別死活チェック＋緊急退避＆マイクロ速度再選定）。
- **多言語・常駐**: 日/英/中（`ja`/`en`/`zh`）即時切替（既存ログの逆引き翻訳含む）、タスクトレイ常駐。

### 1.2 プロジェクト設定・NuGet パッケージ・ランタイム要件
**`ClashBoard.csproj`**:
- **Target / Platform**: `OutputType=WinExe`、`TargetFramework=net11.0-windows10.0.26100.0`、`TargetPlatformMinVersion=10.0.17763.0`、`Platforms=x86;x64;ARM64`、`RuntimeIdentifier` 未指定時は実行アーキテクチャの `win-{arch}`。
- **WinUI / Unpackaged 設定**: `UseWinUI=true`、`WinUISDKReferences=false`、`EnableMsixTooling=false`、`WindowsPackageType=None`、`WindowsAppSDKSelfContained=false`（配布先 PC には Windows App Runtime が必要）、`ImplicitUsings=enable`、`Nullable=enable`、`AllowUnsafeBlocks=true`、`SatelliteResourceLanguages=ja;en;zh-Hans`。
- **Publish 設定**: `Properties\PublishProfiles\win-{x64|x86|arm64}.pubxml`（`PublishProtocol=FileSystem`、`SelfContained=true`、`PublishSingleFile=False`、`PublishDir=bin\$(Configuration)\$(TargetFramework)\$(RuntimeIdentifier)\publish\`）。`PublishReadyToRun` は非 Debug 時 `True`、`PublishTrimmed=False`。
- **同梱 Content（出力先コピー）**: `MC2CheckerGui.ico`、`Assets\flags_atlas.png`（`PreserveNewest`）および各スケールロゴ資産。
- **NuGet パッケージ**:
  | パッケージ | バージョン | 用途 |
  |---|---|---|
  | `CommunityToolkit.Mvvm` | `8.4.2` | `ObservableObject`, `[ObservableProperty]`, `[RelayCommand]` |
  | `Microsoft.WindowsAppSDK` | `*` | WinUI 3 UI・`AppWindow`・`DispatcherQueue`・同梱 `WebView2` |
  | `Microsoft.Windows.SDK.BuildTools` | `*` | Windows SDK ビルドツール |
  | `Microsoft.Windows.SDK.BuildTools.WinApp` | `*` | WinApp ビルド・実行サポート |
  | `WTelegramClient` | `4.4.13` | Telegram MTProto クライアント |
  | `YoutubeExplode` | `6.6.4` | YouTube ストリーム URL 解決・ダウンロード |
- **外部依存**:
  - `tools\mihomo.exe`: MetaCubeX/mihomo (windows-amd64)。ローカル実行および `.mrs` 変換に使用（不在時は GitHub Releases から自動取得）。
  - `ssh.exe`: Windows 標準 OpenSSH クライアント（ルーター独立実行・YAML 編集・ルールセット管理・MC2/MC3 再起動に使用）。
  - Microsoft Edge WebView2 Runtime: YouTube Cookie 取得および YouTube 動画ストリーム事前解析フォールバックに使用。
- **スレッドプール・未処理例外 (`App.xaml.cs`)**:
  - コンストラクタで `ThreadPool.SetMinThreads` の worker / IO 双方の下限を `Math.Max(64, Environment.ProcessorCount * 4)` へ引き上げ、高並列プローブ時のスレッド枯渇を防止。
  - `Application.UnhandledException`: `e.Handled = true` として `WriteFatalLogSync` で同期書込し、`XamlRoot` があれば `AppDialogs.ShowInfoDialogAsync` で通知。
  - `AppDomain.CurrentDomain.UnhandledException`: `WriteFatalLogSync` で `[HH:mm:ss] [FATAL] {ex}` を同期追記。

### 1.3 ファイル配置（`Core/AppPath.cs` — すべて `AppContext.BaseDirectory` 基準のポータブル構成）
| パス | 形式 | 内容 |
|---|---|---|
| `settings.json` | JSON（Indented, UTF-8 BOM なし） | `AppSettings` |
| `tabs_session.json` | JSON（Compact, UTF-8 BOM なし） | `TabsSessionData` |
| `auto_monitor_state.json` | JSON（Indented, UTF-8 BOM なし） | `AutoMonitorSnapshot`（自動監視キャッシュ・当日統計、§6.5） |
| `yaml\sub_{16hex}.yaml` | YAML 生データ | 購読キャッシュ。`16hex = SHA256(UTF8(url.Trim()))` の先頭 8 バイト小文字 hex |
| `logs\yyyy-MM-dd.log` | テキスト（UTF-8 BOM なし） | 日別ログ（30 日保持） |
| `tools\mihomo.exe` | バイナリ | mihomo 本体 |
| `tools\tools_meta.json` | JSON | `ToolMetadata`（`Version`, `ReleaseDate`） |
| `tools\ssh_config.json` | JSON（Indented） | `SshConfig`（`Username`, `Password`） |
| `tools\tg_config.json` | JSON | `TelegramConfig`（`ApiId`, `ApiHash`, `Phone`） |
| `tools\tg_session.dat` | WTelegram セッション | Telegram ログイン状態 |
| `tools\youtube_cookies.txt` | Netscape cookies | YouTube Cookie |
| `tools\bak\youtube_cookies.txt` | Netscape cookies | YouTube Cookie バックアップ（保存の度に上書き） |
| `tools\yt_webview_profile\` | WebView2 ユーザーデータ | ログイン保持（プロキシホスト切替時は `yt_webview_profile_{host}` へ分離） |
| `tools\runtime_cache\` | 実行時 | スピードテスト用ローカル mihomo 作業ディレクトリ（`mihomo_checker.exe`, `config.yaml`, `sub_nodes.yaml`） |
| `tools\monitor_runtime_cache\` | 実行時 | 自動監視用ローカル mihomo 作業ディレクトリ（`mihomo_monitor.exe`, `config.yaml`, `sub_{rev8}_{i}.yaml`） |
| `tools\remote_edit\` | 実行時 | ルーター SSH 編集用の一時作業ディレクトリ（既定エディタ連携・自動同期対象） |
| `Assets\flags_atlas.png` | PNG スプライト | 16×17 グリッド・全 257 タイル（各 48×36px）の国旗スプライトシート |
| 結果 JSON | ユーザー指定 | `SavedResultFile`（既定名 `mc2checker_yyyy-MM-dd.json`） |

**JSON シリアライズ (`Serialization/AppJsonContext.cs`)**:
- Source Generator（`PropertyNameCaseInsensitive = true`, `DefaultIgnoreCondition = Never`, `Encoder = UnsafeRelaxedJsonEscaping`）で `Indented` / `Compact` の 2 インスタンスを提供。
- **登録 10 型**: `AppSettings`, `TabsSessionData`, `SavedResultFile`, `ConnectionsResponse`, `TelegramConfig`, `SshConfig`, `ToolMetadata`, `ProxySwitchPayload`, `AutoMonitorConfig`, `AutoMonitorSnapshot`。
- 読込/保存例外は握りつぶし（読込失敗は `null` 返却、保存失敗のエラー通知なし）。

### 1.4 `AppSettings`（`settings.json`）と `RulesetScheduleConfig`
| キー | 型 | 既定値 | 説明 / `Normalize()` 補正 |
|---|---|---|---|
| `Profiles` | `List<SubscriptionProfile>?` | `null` | プロファイル一覧 |
| `ActiveProfileId` | `string?` | `null` | アクティブプロファイル ID |
| `SubUrlHistory` | `List<string>?` | `null` | 旧版移行用（`Profiles` 空時 `Profile 1..N` として自動取込） |
| `MihomoPath` | `string?` | `null` | UI 編集不可。自動 DL 時に保存 |
| `UseRouterTestEngine` | `bool` | `false` | ルーター独立実行モード ON/OFF |
| `RouterApiUrl` | `string?` | `null`（VM 既定 `http://192.168.50.1:9990`） | ルーター Mihomo 外部コントローラー URL |
| `RouterSecret` | `string?` | `null` | API Secret（平文保存） |
| `RouterGroupNames` | `List<string>?` | `null` | 表示グループ順序 |
| `Language` | `string` | `"ja"` | `ja` / `en` / `zh`（空白時 `"ja"`） |
| `WindowWidth` / `WindowHeight` | `double` | `0` | 復元最小 960×600、既定 1180×830 |
| `WindowLeft` / `WindowTop` | `double?` | `null` | 仮想スクリーン内の場合のみ復元 |
| `IsMaximized` | `bool` | `false` | 最大化状態 |
| `LeftPaneWidth` / `RightPaneWidth` | `double` | `0` | 上段左右ペイン比率 |
| `TopSubWidth` / `TopStartWidth` | `double` | `0` | 左上ペイン（プロファイル / 測定実行）比率 |
| `MiddlePaneHeight` / `BottomPaneHeight` / `LogPaneHeight` | `double` | `0` | 縦 3 段の高さ比率 |
| `SelectedTestModeTag` | `string` | `"PING_204"` | 空白時 `"PING_204"` |
| `CustomTargetUrl` | `string` | `""` | カスタムテスト URL |
| `NodeFilterText` / `NodeExcludeText` | `string` | `""` / `"×2 ipv6"` | ノード一覧の絞込 / 除外 |
| `ResultFilterText` / `ResultExcludeText` | `string` | `""` | 結果フィルタ（左ペイン） |
| `ResultColumnWidths` | `Dictionary<int, double>` | `{}` | 左結果ペイン列幅（列 1..12） |
| `ConnectionColumnWidths` | `Dictionary<string, double>` | `{}` | コネクションタブ列幅（32..1600px 許容） |
| `RulesetWindowWidth` / `RulesetWindowHeight` | `double` | `0` | ルールセットダイアログサイズ（既定 980×760、復元範囲 480..4096 / 360..4096） |
| `UiUpdateIntervalMs` | `int` | `500` | UI 更新間隔（`100`/`200`/`500`/`1000`） |
| `MeasureTimeoutMs` | `int` | `5000` | `<500` 時 `5000` |
| `YellowThresholdMs` | `int` | `400` | `<=0` 時 `400` |
| `RedThresholdMs` | `int` | `800` | `<=Yellow` 時 `Max(800, Yellow + 100)` |
| `ParallelConcurrency` | `int` | `10` | `Clamp(1, 100)`。UI 読込時は `[5, 10, 20, 30, 50, 100]` の最寄り値へ丸め |
| `MeasureIpMode` | `string` | `"IPV4"` | `IPV4` / `IPV6` / `DUAL`（空白時 `"IPV4"`） |
| `ShowSelectedNodesOnly` / `ShowIpv4BadgeOnly` / `ShowIpv6BadgeOnly` | `bool` | `false` | ノード一覧フィルタフラグ |
| `ConnectionVisibleColumns` | `List<string>?` | `null`（既定 9 列） | コネクション表示列キー順（§5.2） |
| `ConnectionUpdateIntervalMs` | `int` | `1000` | `100`/`200`/`500`/`1000` 以外は `1000` |
| `ConnectionCollectEnabled` | `bool` | `true` | コネクション自動収集 ON/OFF |
| `ConnectionMaxCount` | `int` | `0` | コネクション保持上限（`0` = 無制限、`<0` 時 `0`） |
| `NodeRegions` | `Dictionary<string, string>` | `{}` | 測定確定済みノード国コードキャッシュ（`NodeRegionStore`） |
| `AutoMonitor` | `AutoMonitorConfig?` | `null`（自動生成・正規化） | 自動監視設定（§6.5） |
| `RulesetSchedule` | `RulesetScheduleConfig?` | `null`（自動生成・正規化） | ルールセット定期更新設定（§2.7） |

### 1.5 主要データモデル（`Models/AppModels.cs`, `Models/RouterRuleModels.cs`, `Models/AutoMonitorModels.cs`）
- **`SubscriptionProfile`**: `Id`（GUID 12桁）, `Url`, `SelectedNodes`（null=全選択）, `Name`, `UploadBytes`, `DownloadBytes`, `TotalBytes`, `ExpireUnix`, `LastUpdated` + UI 専用プロパティ（`IsSelected`, `IsUpdating`, `TrafficText`, `UsagePercent`, `ExpireText`, `LastUpdatedText`）。
- **`MeasureResult`**（`ObservableObject`・JSON 永続対象）: `Index`, `SubOrder`（0=親行, 1/2=Twitter サブ行）, `Node`, `Status`, `RegionCode`, `Ipv4`, `Ipv6`, `Ipv4Host`, `Ipv6Host`, `Ipv4LatencyMs`, `Ipv6LatencyMs`, `AvgSpeed`, `PeakSpeed`, `TotalMb`, `StartupSec`, `Detail`, `TrafficMultiplierOverride`。計算/UI 専用: `IsSelected`, `IsPrimaryRow`, `IndexText`, `TrafficMultiplier`, `BilledTotalMb`, `StatusKind`, `IsCancelledRow`, `TotalMbDisplay`。
- **`ConnectionsResponse` / `ConnectionItem` / `ConnectionMetadata`**: Mihomo `/connections` 用。`ConnectionItem` は `HostDisplay`, `RuleDisplay`, `ChainsDisplay`（逆順 `" ◎ "` 連結）, `OutboundNodeDisplay`, `SourceIpOnly`（空時は `"Inner"`）, `SourceDisplay`, `NetworkTypeDisplay`, `TypeOnlyDisplay`, `ProcessDisplay`, `RuleNameOnly`, `SourcePortOnly`, `SniffHostOnly`, `DestinationIpOnly`, `DestinationPortOnly`, `SourcePortNum`, `DestPortNum`, `DownloadSpeedText`/`UploadSpeedText`, `DownloadTotalText`/`UploadTotalText`, `DurationText`, 遅延構築キャッシュ `SearchTarget` を保持。`ApplyLiveUpdate(..., notifyUi)` で実変化時のみ更新し、`FlushUiNotifications()` で可視行のみ `PropertyChanged` を発火可能。
- **`NodeItem`**: `Index`, `Name`, `IsSelected`, `HasIpv4`, `HasIpv6`。
- **`RouterProxyGroupItem`**: `GroupName`, `DisplayIcon`, `DisplayTitle`, `GroupType`, `AllNodes`, `CurrentNode`, `IsSelectable`。
- **`RouterRuleProviderInfo` / `RouterRuleEntryViewModel` / `ProxyGroupDraft`**（`Models/RouterRuleModels.cs`）: ルールセット・プロキシグループ管理用（§2.8）。
- **`ResultTabItem` / `TabsSessionData` / `SavedResultFile`**: 結果タブ・セッション（`tabs_session.json`）・結果ファイル（`Format == "MC2CheckerResult"`, `Version >= 1`, `Results` 配列検証付き）。
- **`TelegramConfig` / `SshConfig` / `ToolMetadata` / `ProxySwitchPayload` / `TwitterTierMetric` / `LogLineItem`**。

### 1.6 ログファイル管理（`Services/LogFileService.cs`）
- `logs\yyyy-MM-dd.log`（UTF-8 BOM なし）、起動時に 30 日より古い `*.log` を自動削除。
- 起動時、新しい日付から逆順に空行除外で最大 **3000 行** を読み込み時系列順へ復元。
- `Channel.CreateUnbounded<LogCommand>(SingleReader = true)` で単一バックグラウンドワーカーへ非同期書込。`EnqueueReplaceLastLine` は末尾から 8192 B チャンク逆走査で最終行頭を探し切り詰め置換（進捗行更新用）。`WriteFatalSync` は同期追記。
- クリア時は `logs\*.log` を全削除。終了時 `DisposeAsync` は最大 **800 ms** 待機してフラッシュ。

### 1.7 多言語管理（`Services/LocalizationService.cs`）
- 全 **697 キー**（`JaDict` / `EnDict` / `ZhDict` すべて 100% 一致・`FrozenDictionary`）の完全定義は **`localization_keys.md`** を参照。
- `INotifyPropertyChanged`（`this[key]`）、`LanguageChanged` イベント、`LanguageTag`（`ja-JP` / `en-US` / `zh-CN`）、`Get(key)`（未登録時は `$"[{key}]"`）、`Format(key, args)`、`GetDialogButtons()` / `GetNoToAllButton()` を提供。
- **リアルタイムログ動的翻訳 (`TranslateLogLine` / `TranslateLogText`)**:
  - `Log_` / `Status_Router` / `Conn_Log` / `Source_` プレフィックスキーおよび `Ssh_ConfigMissing` から `Lazy` で逆引きテーブル（`ExactMap`, `PatternRules`［固定リテラル長降順・プレースホルダー数昇順］, `DownloadPrefixRules`）を構築。
  - `[HH:mm:ss]` タイムスタンプ、`[SSH]` プレフィックス、`[1/30] Node ... suffix` シリアル計測行、Telegram 括弧内スレッド一覧、ツール DL 複合行を保持したままプレースホルダー番号で語順差を吸収し、言語切替時に既存ログ行をリアルタイム翻訳する（再帰上限 `depth <= 3`）。

### 1.8 ノード確定地域ストア（`Services/NodeRegionStore.cs`）
- 測定で確定したノードごとの ISO 3166-1 alpha-2 小文字国コードをメモリ（`ExactRegions` / `NormalizedRegions`）および `AppSettings.NodeRegions` で永続管理（**推測は行わず、確定時のみ国旗を表示**）。
- `TryExtractValidCountryCode`: `"DC5 (SG)"` のような括弧内コードを優先抽出し、`NetworkProbeService.NormalizeCountryCode`（alpha-3 → alpha-2、`UK` → `GB`、`XX`/`T1`/`ZZ` 除外）で正規化。
- `NormalizeNodeKey`: 末尾 `" [...]"` サフィックスと先頭国旗絵文字（Regional Indicator / サブディビジョン旗 / `FE0F` / `200D`）を除去。
- `FindNodeRegionMatchesInText`: 長さ降順・トークン境界判定付きでログ文等に含まれる確定ノード名を検出し、`FlagIconHelper` のインライン国旗描画に利用。更新毎に `Version` をインクリメントし `RegionChanged` イベントを発火。

---

## §2. 外部プロセス制御（mihomo）・購読取得・ルーターAPI/SSH連携・ルールセット管理

### 2.1 mihomo 自動取得・更新（`Services/ToolDownloadService.cs`）
- **パス解決**: `settings.MihomoPath`（環境変数展開・相対パスは `BaseDir` 基準）→ `tools\mihomo.exe` → `null`。
- **最新リリース取得**: `GET https://api.github.com/repos/MetaCubeX/mihomo/releases/latest`（`UseProxy=false`, ConnectTimeout 8s, Timeout 12s, UA `ClashBoard/1.0`, `Accept: application/vnd.github+json`）。
- **アセット選定**: 名前に `windows` と `amd64` を含み、`compatible` を含まず、`.zip` で終わる最初の 1 件。
- **DL & 展開**: `UseProxy=false`, ConnectTimeout 10s, Timeout 3 分、64 KiB バッファ、`tools\{AssetName}` → `tools\_mihomo_extract` 展開 → 最初の `*.exe` を `tools\mihomo.exe` へ上書きコピー → `LastWriteTimeUtc` を `PublishedAt` へ設定 → `tools\tools_meta.json` 保存 → 一時展開先と ZIP を削除（ハッシュ/署名検証なし）。進捗通知間隔は `Max(0.1s, uiIntervalMs / 1000)`。
- **新版判定**: `tools_meta.json` の `Version`（先頭 `v/V` 除去）と `TagName` が不一致なら新版。メタ不在時は `PublishedAt.UtcDateTime > exe.LastWriteTimeUtc + 5分`。

### 2.2 スピードテスト用 Mihomo 制御（`Services/LocalMihomoService.cs` & `Services/MihomoHttpHelper.cs`）
**ローカル実行** と **ルーター独立実行（`UseRouterTestEngine`）** の 2 モードをサポートする。

#### (a) ポート構成・動的ポート割当
- **既定ポート**: `DefaultSerialMixedPort = 17890`、`DefaultWorkerBasePort = 17891`、**`MaxWorkers = 100`**（ワーカーポート `17891`〜`17990` の計 101 ポート）、`DefaultApiPort = 19090`。
- **動的ポートブロック割当 (`MihomoHttpHelper.AllocateLocalPortBlock`)**:
  - ローカル起動時、`IPGlobalProperties` の全 TCP/UDP リスナと `AutoMonitorMihomoService` のポート帯（既定 `18100`〜`18148` / API `19091`）を避けて空きブロックを割当。
  - 既定帯が競合時は `step = 1..80` で `serialPort + step * 100`、`apiPort + step * 10` を探索（範囲 `1024..65000`）。

#### (b) ルーター独立実行モード (`IsRemoteRouterMode`)
- **有効条件**: `UseRouterTestEngine == true` かつ `!string.IsNullOrWhiteSpace(routerApiUrl)` かつ `RouterSshService.HasSavedConfig()`。
- **ホットリロード (`TryHotReloadRemoteAndFetchNodesAsync`)**: 同一ルーターで既にリモート稼働中（`RemoteRoutingMark > 0`）の場合、プロセスを再起動せず毎回固有名の `sub_{Guid:N}.yaml` と `config.yaml` を `UpdateRemoteMihomoFilesAsync` で更新し、`PUT /configs?force=true`（`{"path":"/tmp/mc2checker_test/config.yaml"}`）を送信。最大 **6 秒**（40 ms 間隔、`"COMPATIBLE"` のみ時は 2500 ms 猶予）で `GET /proxies/TEST_GROUP` からノード一覧を再取得。失敗時は新規起動へフォールバック。
- **新規起動 (`TryStartRemoteAndFetchNodesAsync`)**: ポート `17890 / 17891..17990 / 19090`・`bind-address: {routerHost}`・`allow-lan: true`・`routing-mark: __MC2_ROUTING_MARK__` で `RouterSshService.StartRemoteMihomoAsync` を実行。起動待機は `Math.Max(startupTimeoutSec, 15)` 秒（40 ms 間隔）。失敗時はリモートログ末尾 15 行を取得してプロセス停止後、**自動的にローカル実行モードへフォールバック**する。
- **通常通信への影響なし**: 独立インスタンス＋`routing-mark` バイパスのため、測定開始時の `Manual` / `Final` の一時 `DIRECT` 切替をスキップする。

#### (c) ローカル実行モード
- 他アプリ（Clash Verge 等）との競合防止のため、`tools\mihomo.exe` を `tools\runtime_cache\mihomo_checker.exe` へ同期コピー（サイズ・`LastWriteTimeUtc` 一致時は省略）して起動。起動前に同一フルパスの残存プロセスのみ終了し 50 ms 待機。
- **`DetectPhysicalNetworkInterfaceName()`**: 仮想アダプタ（`wintun`, `utun`, `tun`, `tap`, `clash`, `mihomo`, `sing-box`, `wireguard`, `tailscale`, `vethernet`, `wsl`, `docker`, `warp` 等の正規表現）や Fake-IP 帯（`198.18.0.0/15`）、ゲートウェイなし NIC を除外し、有線 > 無線 > その他（同順位はリンク速度降順）で物理 NIC 名を自動検出し、`interface-name` に指定してシステム TUN とのループを回避。
- 子プロセス起動前にプロキシ環境変数 8 種（`HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY`, `NO_PROXY` の大小文字）を除去。起動待機は既定 **10 秒**（40 ms 間隔、直近 20 行の stdout/stderr 保持）。

#### (d) 生成 `config.yaml`
```yaml
mixed-port: {SerialMixedPort}
allow-lan: {true(リモート)|false(ローカル)}
bind-address: {routerHost|127.0.0.1}
mode: rule
log-level: silent
ipv6: {true|false}          # IPV6 / DUAL 時 true
# リモート時: routing-mark: __MC2_ROUTING_MARK__
# ローカル時（物理NIC検出時）: interface-name: "{NIC名}"
dns:
  enable: true
  enhanced-mode: redir-host
  ipv6: {true|false}
  default-nameserver: [223.5.5.5, 119.29.29.29, 8.8.8.8]
  proxy-server-nameserver: [223.5.5.5, 119.29.29.29, 8.8.8.8, 1.1.1.1]
  nameserver: [https://1.1.1.1/dns-query, https://dns.google/dns-query]
external-controller: {bindAddress}:{ApiPort}
secret: "{セッションシークレット}"
listeners:                  # w = 0..99 (100本)
  - name: in_{w}
    type: mixed
    port: {WorkerBasePort + w}
    listen: {bindAddress}
    proxy: TEST_GROUP_{w}
proxy-providers:
  sub:
    type: file
    path: ./{subFileName}
    override:
      ip-version: {dual|ipv4}
proxy-groups:
  - name: "TEST_GROUP"      # type: select, use: [sub]
  - name: "TEST_GROUP_{w}"  # w = 0..99, type: select, use: [sub]
rules:
  - IN-NAME,in_{w},TEST_GROUP_{w}
  - MATCH,TEST_GROUP
```
- **計測用 HttpClient (`CreateProxyHttpClient`)**: プロキシ `http://{ActiveProxyHost}:{port}`、ConnectTimeout `Clamp(timeout, 3..10)` 秒、リダイレクト最大 8、`PooledConnectionLifetime=0`、`Connection: close`、自動解凍（GZip/Deflate/Brotli）、UA Chrome/131、`Accept-Language: en-US,en;q=0.9`。
- **ノード切替 (`SwitchNodeAsync`)**: `PUT /proxies/{group}` (`{"name":"..."}`)、成功後既定 `35 ms` 待機。

### 2.3 サブスクリプション取得・YAML 処理（`Services/SubscriptionService.cs`）
- アプリ本体は YAML プロキシ定義を独自パースせず、購読バイト列をそのまま mihomo の `proxy-provider` に渡して `GET /proxies/TEST_GROUP` の `all[]` を取得する。
- **購読 DL**: `UseProxy=false`, ConnectTimeout 10s, Timeout 25s, `User-Agent: clash-verge/v1.7.7`, 自動解凍・リダイレクト追従。
- **ヘッダ解析**:
  - `subscription-userinfo`: `(upload|download|total|expire)\s*=\s*(\d+)`。
  - プロファイル名抽出優先順: ① `profile-title`（`base64:` 接頭辞は UTF-8 復号）→ ② `Content-Disposition`（`filename*=UTF-8''...` → `filename=...`、URL デコード＋拡張子除去）→ ③ 本文先頭 4096 B の `proxy-groups:` 以降の最初の `- name:`。
- **情報ノード除外**: `RegionMatcher.RxInfoNode`（付録 B.4）。

### 2.4 ルーター API 連携（`Services/RouterApiService.cs`）
- 共通 `HttpClient`: `UseProxy=false`, ConnectTimeout `3s`, Timeout `5s`。`secret` 指定時は `Authorization: Bearer {secret}`。
- **定数**: `MasterProxyGroupName = "🎯 Proxy"`、`DefaultDisplayGroupTargets = ["♻️ Manual", "YouTube", "Google", "AI", "GitHub", "Chat", "Twitter(X)"]`、`ProtectedTestGroups = ["Final", "Manual"]`。
- **エンドポイント一覧**:
  | Method | Path | 用途 |
  |---|---|---|
  | `GET` | `/proxies` | 選択可能グループ一覧（`Selector`/`URLTest`/`Fallback`/`LoadBalance`、`DIRECT`/`REJECT`/`GLOBAL`・情報ノード除外、`GLOBAL.all` 順ソート） |
  | `GET` | `/proxies/{group}` | 現在ノード取得・割当候補確認（401/404 即返却） |
  | `PUT` | `/proxies/{group}` | ノード切替・割当・復元（`{"name":"..."}`） |
  | `GET` | `/rules` & `/providers/rules` | ルール一覧＋ルールプロバイダ情報を並列取得 |
  | `PATCH` | `/rules/disable` | ルール有効/無効一括切替（`{"<apiIndex>":true|false}`、404/405 は非対応返却） |
  | `PUT` | `/providers/rules/{name}` | ルールプロバイダ即時再読込 |
  | `PUT` | `/configs?force=true` | 指定リモート YAML のホットリロード |
  | `GET` | `/connections` | アクティブ接続一覧・累計転送量・メモリ取得 |
  | `DELETE` | `/connections/{id}` / `/connections` | 単体切断 / 全切断（グループ切断は `SemaphoreSlim(8)` 並列） |
- **5 段階ノード名解決 (`ResolveBestMatchingNode`)**: ①完全一致 → ②先頭国旗絵文字・末尾 ` [...]` 除去後一致 → ③国旗除去名の前方/後方一致の最短 → ④部分一致の最短 → ⑤生文字列。`Manual` 割当時は `ensureMasterUsesManual` により `🎯 Proxy` も連動切替。
- **保護グループ退避・復元 (`TrySwitchProtectedGroupsToDirectAsync` / `RestoreGroupNodeAsync`)**:
  - ローカル測定開始時に `Final` と `Manual` を一時 `DIRECT` へ切替・接続切断・300 ms 待機し UI 同期。テスト中に保護グループへ手動切替された場合は退避マップを差し替え、終了時 `finally` で復元または差し替え先を適用（`CancellationToken.None`）。
  - **タイムアウト時の扱い**: `catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }` のみ再スローする。ルーター未接続環境等での `HttpClient.Timeout` (5s) や `ConnectTimeout` (3s) 由来の `TaskCanceledException` は警告ログにとどめ、測定を中断せず続行する。

### 2.5 ルーター SSH 連携（`Services/RouterSshService.cs`）
- **認証情報管理**: ハードコードは廃止され、`tools\ssh_config.json`（`SshConfig { Username, Password }`）に保存。未設定時は SSH 認証設定ダイアログ（§5.5）で入力を促す。
- **SSH 実行方式**: Windows 標準 `ssh.exe` ＋一時 AskPass バッチ（`%TEMP%\mc2_askpass_{Guid}.cmd`、特殊文字エスケープ、`SSH_ASKPASS_REQUIRE=force`、`ConnectTimeout=8s`、`finally` で即削除）により非対話実行。スクリプトは LF 正規化して `sh -s` へ stdin 供給。`CheckConnectionAsync(url, 3s)` で接続確認。
- **ルーター上でのテスト/監視専用 Mihomo 独立起動 (`StartRemoteMihomoAsync`)**:
  - **既存バイナリ検出方式**（PC からのバイナリ転送やアーキテクチャ検出は行わない）: `ps w` の本番 `clash`/`mihomo` プロセスから実行パスを抽出し、不在時は 6 候補（`/koolshare/mc3/bin/{clash,mihomo}`, `/koolshare/merlinclash/bin/clash`, `/koolshare/merlinclash2/bin/clash`, `/koolshare/bin/{clash,mihomo}`）を探索。結果はホスト別メモリキャッシュ `RouterEnvCache` で再利用。
  - **`routing-mark` 自動検出**: 本番 YAML の `routing-mark:` → `iptables -t mangle -S`（`_OUTPUT` & `--mark` & `-j RETURN`）→ フォールバック `256`。
  - 作業ディレクトリ（`/tmp/mc2checker_test` または `/tmp/mc2checker_monitor`）の同用途プロセスのみ停止後、Base64 ヒアドキュメントで購読 YAML と `config.yaml`（`__MC2_ROUTING_MARK__` 置換済み）を配置し、`ulimit -n 65535 || 16384` で `nohup` バックグラウンド起動・PID 保存。
  - `UpdateRemoteMihomoFilesAsync` でホットリロード用ファイル原子的置換、`StopRemoteMihomoAsync` / `StopRemoteMihomoBatchSync`（複数作業ディレクトリを 1 回の SSH で一括停止、タイムアウト 2500 ms）で終了処理、`ReadRemoteMihomoLogTailAsync` でログ末尾取得。
- **YAML 編集・Hot Reload・自動ロールバック**:
  - `DefaultRemoteYamlPath = "/koolshare/mc3/yaml_bak/Airports.yaml"`。稼働プロセス `-f` 引数から `yaml_bak` を最優先解決（`ResolveActiveBakYamlPathAsync`）。
  - 外部エディタ連携 (`OpenRemoteFileInDefaultEditorAsync`): `tools\remote_edit\` へ保存してシステム既定エディタで開き、`FileSystemWatcher`（600 ms デバウンス + 250 ms 待機 + SHA-256 比較）で保存を検知し原子的アップロード＋`HotReloadMc3ConfigAsync` を自動実行。
  - **MC3 Hot Reload (`HotReloadMc3ConfigAsync`)**: `/koolshare/scripts/mc3_clash_config.sh _ reload_hot`（`MC3_HOT_PROFILE` 指定）を実行し、失敗時は `/tmp/upload/mc3_log.txt` 末尾 6 行を取得。`WriteAndHotReloadWithRollbackAsync` は失敗時に元内容へ自動ロールバックする。
- **ルール / プロバイダ / プロキシグループ / コメント編集 / 再起動**:
  - `ResolveRuleProviderRemotePathAsync`: ①API `path` → ②稼働 YAML の `rule-providers:` 解析＆URL MD5 ハッシュ探索 → ③`Ruleset`/`ruleset`/`rules` 配下探索 → ④`find -maxdepth 4` の 4 段階探索。
  - `ReadActiveRulesAndGroupsMetaAsync`: 1 回の SSH で `proxy-groups:` 定義順と `rules:` の分類コメント・生ルール行を一括取得。
  - `AddRuleToBakYamlAsync`, `AddRuleSetWithProviderToBakYamlAsync`（不正行・ネスト残骸掃除、重複回避採番、`classical <-> domain` フォールバック）, `SaveReorderedRulesToBakYamlAsync`, `UpdateRuleLineInBakYamlAsync`, `DeleteRuleLinesInBakYamlAsync`。
  - `ReadRuleProviderUrlFromBakYamlAsync` / `ReadAllRuleProviderUrlsFromBakYamlAsync` / `UpdateRuleProviderUrlInBakYamlAsync`。
  - `ConvertRuleProvidersToMrsInBakYamlAsync` / `ConvertRuleProviderFromMrsInBakYamlAsync`: フロー・ブロック両 YAML 構文対応で `format`/`behavior`/`path` を書換（上書き破壊防止のため URL 拡張子と変換先が異なる場合は `type: file` へ切替し `url` は保持）。
  - `UpdateSectionCommentAsync`: 稼働中 YAML・`yaml_use`・`yaml_bak` の `rule-providers:` と `rules:` 双方の見出しコメントを `# {newTitle}` へ同期更新（Hot Reload 不要）。
  - `AddProxyGroupToBakYamlAsync`: `proxy-groups:` 先頭/末尾へ `ProxyGroupDraft` 全フィールドを出力・重複チェック・ロールバック付き追加。
  - `RestartMagicCatling2Async`: `mc3_clash_config.sh restart`（`/tmp/upload/mc3_log.txt` を `tail -F` でリアルタイム配信）→ `mc2_config.sh restart` → `merlinclash_config.sh restart`。

### 2.6 双方向 `.mrs` 変換（`Services/MrsConverterService.cs`）
- コマンド: `{mihomoExePath} convert-ruleset {behavior} {inputFormat} "{inFile}" "{outFile}"`（タイムアウト **`30 秒`**、一時ディレクトリ `%TEMP%\mc2_mrs_*` は `finally` 削除）。
- **`.mrs` → テキスト (`ConvertMrsToEntriesAsync`)**: `behaviorHint`（`domain`/`ipcidr`）指定時はそれのみ、未指定時は `domain` → `ipcidr` 順で試行。空行・`#` 行を除外。
- **`.list` / `.yaml` → `.mrs` (`ConvertEntriesToMrsAsync` / `ConvertRuleSetToMrsAsync`)**:
  - `payload:` 有無と拡張子から `yaml`/`text` 判定。
  - **`classical` ルールセット対応**: 先頭 15 行の `,` 有無で判定し、`DOMAIN,<v>`, `DOMAIN-SUFFIX,<v>`（`+.` 正規化）, `IP-CIDR`/`IP-CIDR6`（`/32`・`/128` 補完）, カンマ無しドメイン/IP を抽出。非対応（`DOMAIN-KEYWORD`, `PROCESS-NAME` 等）を計上し、`requireLosslessForClassical == true` かつ `skipped > 0` の場合は変換を拒否して安全にスキップ。
  - `IsMrsConvertibleBehavior`: `domain` / `ipcidr` / `classical` のみ `true`。
  - `FormatEntriesToRuleSetText`: `.mrs` 展開エントリを `domain`/`ipcidr`/`classical` の `.list` または `.yaml`（`payload:` 形式）へ整形。

### 2.7 ルールセット定期更新スケジューラ（`Services/RulesetSchedulerService.cs`）
- **設定 (`RulesetScheduleConfig`)**: `Enabled(false)`, `Mode("Daily"|"Weekly"|"Monthly"|"Interval")`, `Hour(4, 0..23)`, `Minute(0, 0..59)`, `DayOfWeek(1, 0..6)`, `DayOfMonth(1, 1..31)`, `IntervalHours(6, 1..168)`, `AutoConvertMrs(false)`, `LastRunAt`, `LastRunSummary`。`ComputeNextRun` で月末丸め等を含め次回実行時刻を算出。
- **実行エンジン**: `PeriodicTimer(20 秒)` でバックグラウンド監視、`SemaphoreSlim(1, 1)` で排他制御（重複時は `Rs_SchedStatusAlreadyRunning`）。手動実行 `RunNowAsync` 対応。
- **更新フロー (`ExecuteAsync`)**:
  1. `FetchRulesWithProvidersAsync` で重複除去済みプロバイダ一覧取得。
  2. `VehicleType == "HTTP"` プロバイダを **`SemaphoreSlim(4)` で 4 並列** `ReloadRuleProviderAsync`。
  3. SSH & `mihomo.exe` 利用可時、既 `.mrs` 化済み（`type: file`）かつ `yaml_bak` に非 `.mrs` URL が残るプロバイダを HTTP 取得（Timeout 25s）→ `.mrs` 再コンパイル＆アップロード。
  4. `AutoConvertMrs == true` かつ SSH & `mihomo.exe` 利用可時、非 `.mrs` 変換可能プロバイダを `requireLosslessForClassical: true` で無損失変換＆アップロードし、`ConvertRuleProvidersToMrsInBakYamlAsync(..., triggerHotReload: false)` で一括 YAML 更新。
  5. ファイル/YAML 変更があった場合のみ最後に 1 回 `HotReloadMc3ConfigAsync` を実行し、`LastRunAt`/`LastRunSummary` 保存・ログ出力・`ScheduleRunCompleted` イベント発火。

### 2.8 ルールセット管理ダイアログ（`Views/RulesetDialog.cs`）
- 独立 `Window`（既定 `980×760`・サイズ永続化、`IsAlwaysOnTop = true`、ダークテーマ・言語追従）。
- **2 タブ構成**:
  1. **`ルール (総数)` タブ**: セグメントフィルタ（`全て` / `RuleSet` / `個別ルール`）、正規表現検索（部分一致フォールバック、形式/Behavior/パス等含む）、分類セクション見出しグルーピング、スクロール位置維持差分パッチ更新。
     - **選択・一括操作**: 全選択（表示中のみ）/ 全解除、`Shift+クリック` 範囲選択、個別/一括 ON・OFF（`PATCH /rules/disable`）、複数選択削除（確認ダイアログ付き）。
     - **ルール追加**: 23 種ルールタイプ（`DOMAIN` 〜 `NOT`、既定 `DOMAIN-SUFFIX`）、ターゲット・分類選択。`RULE-SET` に HTTP(S) URL 入力時は `DetectBehaviorFromUrlAsync`（4 秒タイムアウト、先頭 20 行解析）で `behavior` を自動判定しプロバイダ登録＋ルール追加を一括実行。
     - **編集・ターゲット変更**: 非 RuleSet インライン編集（ペンボタン）、ターゲットバッジクリックで国旗付き Flyout から即時変更（`no-resolve` 等の追加引数維持）。
     - **ドラッグソートモード**: `ElementCompositionPreview` による GPU 120fps 移動・拡大 (`1.016x`)・他カードシフト (180ms)・着地 (150ms)・上下端 48px 自動スクロール。セクション見出しを跨ぐと所属分類も自動更新し保存で `yaml_bak` へ反映。
     - **分類コメント編集**: 見出し横のペンボタンから `yaml_use` / `yaml_bak` 双方のコメントを更新。
     - **RuleSet 展開パネル**: URL インライン編集＆Hot Reload、`.mrs` 閲覧（メモリキャッシュ、フィルタ表示上限 500 件、`Extended` 複数選択、`Ctrl+C`/右クリックコピー）、`.mrs` 編集（保存時コンパイル＆上書き）、テキスト編集（20 行以上で検索フィルタバー表示）、双方向変換ボタン（`mrs変換` / `list変換` / `yaml変換`［`classical` / `domain|ipcidr` 選択］）、単体/一括更新（4 並列）、タイマー設定ダイアログ（`ShowScheduleDialogAsync`、有効時はツールバーボタン青強調）。
  2. **`プロキシグループ (グループ数)` タブ**:
     - `yaml_bak` の `proxy-groups:` 定義順（ルール 0 件含む）＋その他ターゲットをアコーディオン表示（国旗アイコン・ルール件数バッジ・すべて展開/折りたたみ・検索）。展開内のルール操作可。
     - **グループ追加ダイアログ (`ShowAddProxyGroupDialogAsync`)**: 5 セクション（基本設定［6 種別: `select`, `url-test`, `fallback`, `load-balance`, `relay`, `smart`］/ メンバー指定［`proxies` クイック挿入, `use`, `include-all*`, `filter`, `exclude-filter`, `exclude-type`］/ 疎通・遅延［`url`, `interval`, `timeout`, `tolerance`, `max-failed-times`, `expected-status`, `lazy`］/ 負荷分散・Smart［`strategy`, `policy-priority`, `uselightgbm`, `collectdata`］/ 表示・ネットワーク［`icon`, `hidden`, `disable-udp`, `interface-name`, `routing-mark`］）。先頭追加 / 末尾追加を選択可。
     - ※プロキシグループ自体の編集・削除・並び替えは **【未実装】**。

---

## §3. 計測エンジン・ネットワーク通信ロジック・静穏キャリブレーション

### 3.1 共通制御・一時停止ゲート
- **`AsyncPauseGate`**: Esc 確認ダイアログ表示中に測定ループを一時停止し、応答後に必ず `Resume()`。
- **経過時間表示**: 速度系測定中は `PeriodicTimer(1s)` で `Detail` を `"{基本文言} ({経過秒}s)"` に更新。

### 3.2 Exit 国コード・DoH・実接続 IP 検出（`Services/NetworkProbeService.cs`）
- **Hedged Request (`RaceFirstValidAsync`)**: 1 本目を先行起動し、`staggerMs` 内に有効結果が得られない場合のみ次候補を順次並列起動、最初の有効結果で残りをキャンセル。
- **(a) Exit 国コード (`LookupNodeExitCountryAsync`)**: タイムアウト `Clamp(MeasureTimeoutMs, 2000, 10000)` ms。3 ステージ構成:
  - Stage 1 (`staggerMs=350`): Cloudflare Trace（IP モード別に `1.1.1.1` / `[2606:4700:4700::1111]` / `cp.cloudflare.com` の `/cdn-cgi/trace` から `loc=` 抽出）。
  - Stage 2 (`staggerMs=350`): `api.country.is`, `ipwho.is`, `ip-api.com`, `www.cloudflare.com/cdn-cgi/trace`。
  - Stage 3: `https://music.youtube.com/`（最大 64 KiB 読込）から `INNERTUBE_CONTEXT_GL` / `gl` 抽出。
- **(b) DoH 解決 (`ResolveHostIpsViaProxyAsync`)**: キャッシュ `"{nodeName}|{mode}|{host}"`（TTL **5 分**、最大 2048 件、`bypassCache` 対応）。Primary（`1200..3000ms`）→ Fallback（`1000..2000ms`）、`staggerMs=250`、`Accept: application/dns-json`。`IPV6` 時は `[2606:4700:4700::1111]`/`dns.google` 優先、非 `IPV6` 時は `1.1.1.1`/`8.8.8.8` 優先。A (type 1) / AAAA (type 28) を並列解決。
- **(c) 実接続 IP 検出 (`DetectTestedIpInfoAsync`)**: `GET /connections` を末尾から逆走査し、`chains` に `nodeName` を含み、13 個の `AuxiliaryHosts`（`ipify`, `country.is`, `ip-api`, `ipwho.is`, `1.1.1.1`, `8.8.8.8`, `2606:4700:...`, `cloudflare`, `dns.google`）を除外。`expectedHost` 完全一致またはサブドメイン一致を最優先し、未検出時は DoH へフォールバック。

### 3.3 判定系モード（並列実行: Ping / YouTube Region / Gemini / Antigravity）
共通タイムアウト `Max(500, MeasureTimeoutMs)` ms。未対応国集合 `BlockedCountryCodes` = `{CN, CHN, RU, RUS, BY, BLR, KP, PRK, IR, IRN, SY, SYR, CU, CUB}`（14 件）。
1. **`PING_204` (`CheckGstaticPingEndpointAsync`)**: 既定 `http://www.gstatic.com/generate_204`。DoH と出口国取得（上限 `Min(timeout, 2500)` ms）を並列実行。`http` スキーム＋IP 解決済みの場合は URL ホストを IP リテラル置換＋`Host` ヘッダ指定で `GET (ResponseHeadersRead)`（HTTP `200..399` 成功）。`DUAL` でも v4 → v6 を順次計測。DoH 全失敗時は直接フォールバック 1 回。成功時 `TotalMb = 0.001`。
2. **`YT_REGION` (`CheckYouTubeRegionAsync`)**: 既定 `https://music.youtube.com/`。TTFB 単独計測後に本文＋DoH 並列。`INNERTUBE_CONTEXT_GL` → `gl` 抽出。`gl=="CN"` / 制限文言 / URL に `unsupported` / HTTP 403 → `CN`、`gl` 判明かつ HTTP 200 → `OK`、他 → `CN`。
3. **`GEMINI` (`CheckGeminiUnlockAsync`)**: 既定 `https://gemini.google.com/`。`,2,1,200,"([A-Z]{2,3})"` → `"countryCode"` 抽出。`consent.google.com` → `OK`、未対応国/制限文言/`unsupported`/`gemini/faq`/HTTP 403 → `NG`、HTTP 200 かつ国判明 → `OK`、他 → `NG`。
4. **`ANTIGRAVITY` (`CheckAntigravityUnlockAsync`)**: 既定 `https://antigravity.google/`。メイン URL TTFB 単独計測（失敗は即 `DEAD`）後、DoH＋メイン本文＋`POST daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist`＋`POST cloudcode-pa.googleapis.com/v1internal:loadCodeAssist`＋`GET gemini.google.com`＋`GET youtube.com/premium`（Google GeoIP/送中判定）＋Exit 国取得を並列実行。API の GeoBlock（400/403＋位置非対応文言）・ハード失敗（到達不可/429/5xx/未認証以外の 403）・地域ブロックを総合評価（HK/MO は一律除外しない）。

### 3.4 速度系モード（直列実行）
速度単位は **MB/s = bytes / 1,048,576 / 秒**。直列用ポート（既定 `17890`）の `TEST_GROUP` をノード毎に切替えて逐次実行。
- **HTTP バースト計測 (`SpeedTestService.MeasureHttpBurstAsync`)**: `urls[]` 並列 GET、64 KiB `ArrayPool`、ウォームアップ除外平均 `(finalBytes - warmupBytes) / (dlSec - warmupSec)`、`PeriodicTimer`（呼び出し元 `SynchronizationContext` へ `Post`）で 0.05 s 以上区間のピーク更新。
- **直接 DL (`MeasureDirectDownloadAsync`)**: `DirectMaxTimeSeconds = 12.0s`、成功閾値 `> 100 KiB`。`googlevideo.com` 宛は `range=` クエリ付与・`Origin`/`Referer` 付与・`text/plain` ALR リダイレクト 1 回追従に対応。
- **YouTube SABR POST バースト (`MeasureYouTubeSabrPostBurstAsync`)**: 捕捉済み Protobuf ボディを `rn` 連番で **3 並列 POST**（各最大 12 回、4 KiB 未満が 2 回連続で終了、ALR 1 回追従）、成功閾値 `> 100 KiB`。
- **モード別パラメータ**:
  - `GOOGLE_SPEED`: 空/`google.com` 時は Chrome インストーラ URL を **3 並列**バースト（10 MiB / 3.0s / warmup 0.45s / hard 8.0s / Range 各 4 MiB）。
  - `TWITTER`: `IPV4` 固定 3 段（①`x.com/robots.txt` ②画像 3 URL 並列 4 MiB/1.3s/hard 3.5s ③動画 3 URL［`video.twimg.com` 指定時はその URL×3］並列 6 MiB/1.5s/hard 3.5s）。画像/動画が OK なら親行も `OK` 補正。
  - `GITHUB`（5 MiB、`github.com/` は事前に `HEAD` でリダイレクト解決）/ `CLOUDFLARE`（3 MiB）/ `CUSTOM_URL`（3 MiB）: 直接 DL。
- **YouTube 速度 (`Services/YouTubeSpeedService.cs` & `Views/YouTubeWebViewSession.cs`)**:
  - `YtMaxDurationSeconds = 5.0s`、`YtTargetMaxBytes = 35 MiB`。ストリーム選択優先順: ① VideoOnly (`<=1080p`) 最大ビットレート ② Muxed 最大 ③全ストリーム最大（`.m3u8` 除外）。
  - **事前解析（先頭最大 3 ノード）**: `YoutubeExplode`（3 段階 Cookie フォールバック付き）を試行し、失敗時は不可視 `YouTubeWebViewSession`（`fetch`/`XHR` フック＋`WebResourceRequested` 二重捕捉、画質ブースト再生、最大 14 秒、SABR POST >=32 KiB 候補・>=400 KiB 確定・候補出現後 2.5 秒打切）へフォールバック。
  - **ノード計測優先順**: ①事前解析リクエストの HttpClient 計測（失敗 2 回未満）→ ②`YoutubeExplode` バースト（`>=10 KiB` 成功）→ ③`YouTubeWebViewSession` 再捕捉→HttpClient リプレイ→失敗時ページ内 `fetch` 計測（3 並列 `MeasureViaPageFetchAsync`）。
  - **Cookie 管理**: 現行 `tools\youtube_cookies.txt` と `tools\bak\youtube_cookies.txt` 同時保存。Bot ブロック時のみ①現行→②バックアップ→③セッション中最大 1 回の WebView2 更新（プロファイル存在時は画面外 1×1 サイレント更新 15s+1.2s、失敗時は 1020×720 ログインウィンドウ）の 3 段階フォールバック。WebView2 環境は `--proxy-server`, `--autoplay-policy=no-user-gesture-required`, `--disable-quic` 指定。
- **Telegram 速度 (`Services/TelegramSpeedService.cs`)**:
  - `WTelegramClient`（MTProto、`MaxAutoReconnects=2`, `FilePartSize=512 KiB`）。生 TCP で `ActiveProxyHost:SerialMixedPort` へ **SOCKS5** 接続し、失敗時は **HTTP CONNECT** へフォールバック。`IPV6` モード時は宛先 IPv4 を DC 固定 IPv6 へ置換試行。
  - `TargetMaxBytes = 10 MiB`, `MaxDownloadSeconds = 12.0s`, `PeakWindowSeconds = 1.0s`（移動窓）。`Document >= 1 MiB` は `GetClientForDC` による **4 並列チャンク (`Upload_GetFile`)**、その他/初期エラー時は標準 `DownloadFileAsync`（`BurstMeasureStream`）。`/connections` サンプラ（300 ms 毎）と DC プレフィックス表（付録 B.2）で DC1〜DC5 を推定表示。
  - UI 更新ループ (`RunUiUpdateLoopAsync`) は `Task.Run` を使わずローカル非同期関数として呼び出し元の `SynchronizationContext`（UI スレッド）上で実行し、WinUI バインディングの `RPC_E_WRONG_THREAD` (`0x8001010E`) を防止。

### 3.5 並列実行制御と静穏キャリブレーション（フェーズ 2 高精度応答時間再計測）
- **並列判定実行 (`RunParallelCheckModeAsync`)**: 並列数 `Min(Clamp(ParallelConcurrency, 1, LocalMihomoService.MaxWorkers[100]), nodes.Count)`。スロット `0..concurrency-1` へ専用 `HttpClient`（ポート `WorkerBasePort + slot`）を割り当て、`SemaphoreSlim` + `ConcurrentQueue<int>` で並列制御。
- **静穏キャリブレーション (`RunLatencyCalibrationPhaseAsync` / `NetworkProbeService.RecalibrateLatencyAsync`)**:
  - 並列チェック系・直列速度測定系の双方の完了後に自動実行し、高並列時の負荷スパイクや瞬間遅延による応答時間の誤差を静穏環境で再計測・補正する。
  - **抽出 6 基準**: ①同一ノード内 v4/v6 乖離（`>=1.35x` かつ差 `>=80ms`）、②同一国グループ基準値（`Min(中央値, 下位75%平均)`, n>=2）比（`>=1.35x` かつ差 `>=80ms`）、③類似路線グループ基準値比（`>=1.30x` かつ差 `>=70ms`）、④絶対値スパイク安全網（速度系 `>=Max(450, Yellow)` / 並列系 `>=Max(650, Yellow*1.5)`）、⑤`PING_204`+`DUAL` 片側欠損、⑥並列系の `DEAD` ノード 1 回救済（`IsDeadRetry`）。
  - **実行**: 同一ノード複数行を 1 切替でまとめ、LPT 順（DEAD → 片側欠損 → 高遅延降順）で最大 **`12 並列`**（`QuietCalibrationMaxConcurrency`）実行。各モード固有の軽量 HEAD/GET エンドポイントで 1 回計測し、改善時または救済成功時のみ更新。
  - **追加ピンポイント再テスト**: フェーズ 2 後も `Max(500, RedThresholdMs)` ms 以上が残る非 DEAD 行の上位最大 **5 件** を、最大 **4 並列** でもう 1 回再計測。

---

## §4. メインウィンドウ・スピードテスト画面・結果ペイン

### 4.1 テーマ・白フラッシュ防止・国旗描画・カスタムカーソル
- **ダークテーマ (`App.xaml`)**: `RequestedTheme="Dark"`。主要ブラシ: 背景 `#1E1E1E` / パネル `#252526` / 入力 `#2D2D30` / 枠線 `#3F3F46` / 文字 `#E6E6E6` / アクセント `#0E639C` / 開始 `#0E70C0` / 危険 `#B92B27` / ステータスバー `#007ACC` / 選択カード `#1C3347`。
- **白フラッシュ防止・言語フォント (`Helpers/DarkWindowHelper.cs`)**: `DWMWA_USE_IMMERSIVE_DARK_MODE(20)=1`、`DWMWA_CAPTION_COLOR(35)=0x001E1E1E`、`DWMWA_CLOAK(13)=1` で初回描画までクロークし、`Loaded`（＋低優先度保険）で `DwmFlush()` 後に解除。言語に応じてフォント（`en`: `Segoe UI` / `zh`: `Microsoft YaHei UI` / `ja`: `Yu Gothic UI`）を適用。
- **国旗スプライト描画 (`Helpers/FlagIconHelper.cs`)**: `Assets\flags_atlas.png`（16×17・257 タイル・48×36px）を WIC で遅延デコードし、`WriteableBitmap` キャッシュ＋`ConditionalWeakTable`（`NodeRegionStore.Version` 連動）で高速描画。確定済みノードのみ国旗表示。`RichTextBlock` 向けにはタイムスタンプ色付け・キーワード強調・確定ノード国旗インライン挿入を一括実行。
- **カスタム手カーソル (`Helpers/DragCursorHelper.cs`)**: 32×32 ドット絵 DIB から `HCURSOR`（開いた手 / 握った手）を生成し `IInputCursorStaticsInterop` 経由で `UIElement.ProtectedCursor` へ適用（失敗時は標準カーソルへフォールバック）。

### 4.2 メインウィンドウ・トップタブ・タスクトレイ
- **トップタブ帯**: 左に 3 タブ（`スピードテスト` / `コネクション` / `自動監視`）、右端に赤い「終了」ボタン（`BtnExitApp`）。スピードテストタブ復帰およびウィンドウ `Activated` 時に 3 秒クールダウン付きでルーターグループを自動更新。
- **ステータスバー (`#007ACC`)**: ステータスメッセージ | 選択タブ集計 Summary | `mihomo` バージョン＋更新ボタン（新版あり時は赤 `NEW` バッジ）| 言語選択 ComboBox（`ja`/`en`/`zh`）。
- **タスクトレイ常駐 (`Helpers/TrayIconHelper.cs`)**: Win32 `Shell_NotifyIconW`（v4）＋`SetWindowSubclass` で実装。最小化（`SC_MINIMIZE`）および閉じる（×）ボタンでトレイ格納（初回のみバルーン通知）、`TaskbarCreated` で Explorer 再起動時に自動再登録、`WM_QUERYENDSESSION` で OS シャットダウン時の明示終了に対応。

### 4.3 スピードテスト上段（左右 2 カラム＋水平/垂直スプリッタ）
- **左ペイン上部（左右横並び）**:
  - **(a) プロファイル**: URL 入力＋「読込」「更新（全プロファイル並列 DL）」、横スクロールカード一覧（幅 205px、残容量・期限・進捗バー・相対時刻・900ms 回転アニメーション・右クリック更新/削除）。
  - **(b) スピードテスト**: 測定モード ComboBox、Test URL 欄（Enter 開始）、`TELEGRAM` 選択時のみ `DC1/DC2/DC4/DC5` プリセットボタン（`https://t.me/DC_Speed_Test/65..68`）表示、「開始」「中止」ボタン。
- **左ペイン下部 — (c) ノード一覧**:
  - 絞込（AND）/ 除外（OR、既定 `"×2 ipv6"`、80ms デバウンス）＋ `×2` / `IPv6` 除外トグルボタン。
  - 操作列: 全選択 / 全解除 / 地域トグル（`HK, JP, TW, SG, KR, US` 国旗付き、`SEA, OTHER, ×2, IPv6`）/ 選択件数（フィルタ後母数基準）/ `選択中のみ`・`IPv4`・`IPv6` チェック。
  - 仮想化横折返しカード一覧（232×28px、CheckBox + 確定国旗 + ノード名 + `IPv6` バッジ）。結果ペインと双方向選択同期。
- **右ペイン — MC2 ノードグループ**:
  - ツールバー: `更新` / `追加` / `編集`（SSH 外部エディタ同期）/ `ルールセット`（`RulesetDialog`）/ `再起動`（確認後 SSH 再起動→2.5秒後再取得）＋右端 URL/Secret 入力（幅不足時は 2 行目折り返し）。
  - グループカード一覧: 国旗/絵文字＋タイトル＋ノード切替 ComboBox（ドロップダウンにも確定国旗表示）＋削除ボタン。カードドラッグで GPU Composition 並び替え＆保存。

### 4.4 共通設定バー（中段上部・2 段構成）
- **上段（デフォルト常時表示）**:
  - 左側（横スクロール可）: `絞込:` (120px) / `除外:` (120px) / IP モード RadioButton（`IPv4` / `IPv6` / `IPv4+IPv6`） / **`ルーター実行` CheckBox（`UseRouterTestEngine`, `CanToggleRouterEngine`）** / フィルタ件数（`表示: n / m`） / 詳細展開 ToggleButton（`>>` ↔ `<<`）。
  - 右端固定ボタン群: `分割` ToggleButton / `クリア` / `結果読込` / `JSON保存`。
- **下段（`AdvancedSettingsBar`、既定 `Collapsed`、`>>` で展開）**:
  - `更新間隔:` (`100`/`200`/`500`/`1000` ms) / `タイムアウト:` (ms) / `警告:` (ms, 黄) / `遅延:` (ms, 赤) / **`並列:` (`[5, 10, 20, 30, 50, 100]`, 幅 74px)** / 区切り線 / `下限:`（平均速度/最大速度 MB/s）/ `上限:`（応答速度 v4/v6 ms）。

### 4.5 結果ペイン・列定義・ソート・フィルタ・ログ・起動/終了シーケンス
- **左右分割 & タブ**: `IsSplitView` で左右分割切替。タブバーはホイール横スクロール＋溢れ時 `◁`/`▷`（180px 移動）、中クリック/× 閉じ、右クリック（閉じる / 他を閉じる / 右側を閉じる / 全て閉じる / 反対ペインへ移動）、タブ D&D（同一ペイン並び替え・ペイン間移動）、未保存タブ閉じ確認（3 択 / 複数時 4 択）。
- **左結果ペイン列定義（13 列）**: `☑(32)` / `#(36)` / `ノード名(2.2*)` / `判定(64)` / `地域(64)` / `平均速度(85)` / `最高速度(85)` / `通信量(95)` / `IPv4(115)` / `応答(v4)(68)` / `IPv6(150)` / `応答(v6)(68)` / `詳細(2.2*)`。列 1..12 は右端サムでリサイズ可能（`ResultColumnWidths` 永続化）、ヘッダ右クリックで列幅自動調整。
- **右結果ペイン列定義（簡易 5 列）**: `ノード名(2*)` / `判定(64)` / `地域(60)` / `平均速度(85)` / `詳細(2*)` ＋独立絞込/除外欄。
- **ソート・フィルタ・選択**: ヘッダクリック 3 状態（`▼` → `▲` → 解除、TWITTER 親子グループ単位、Status は `OK(1)<CN(2)<NG(3)<他(4)` 順、ノード名は自然順）。左ペインのみフィルタ非表示ノードを 400ms デバウンスで自動選択解除。左結果リストはドラッグ範囲選択・複数 CheckBox 一括切替・`ListEdgeScrollPin`（800ms ユーザー操作窓）・右クリックメニュー（ルーターグループ動的割当・セルコピー・TSV コピー）に対応。
- **下段ログ**: `Consolas` 12px `RichTextBlock`、3300 行超で 3000 行へトリム、多言語キーワード色強調＋確定ノード国旗インライン表示。
- **起動シーケンス**: 設定・セッション復元 → ウィンドウ表示 → 過去ログ読込・Mihomo 新版確認・ルーターグループ取得を並列実行 → SSH 設定済みなら 3 秒接続確認して `UseRouterTestEngine` 自動 ON/OFF → アクティブプロファイル読込＆Mihomo 起動 → 自動監視（有効時）起動 → `RulesetSchedulerService.Start()`。
- **明示終了シーケンス**: ウィンドウ即時非表示 → ダイアログ/スケジューラ/SSH/コネクション破棄 → テスト用・監視用リモート Mihomo 停止対象を回収し **1 回の SSH 一括停止 (`StopRemoteMihomoBatchSync`, 2500ms)** をバックグラウンド実行しつつ、並行して自動監視状態保存・タブ/設定保存・ローカル Mihomo 破棄・ログ 800ms フラッシュを完了（リモート停止最大 2800ms 待機）。

---

## §5. 「コネクション」タブ・設定/IPフィルタダイアログ・共通ダイアログ

### 5.1 コネクションタブのツールバー（`Views/ConnectionsTabView.xaml` / `ViewModels/ConnectionsViewModel.cs`）
左から順に配置:
1. **収集 ON/OFF トグル**（`ConnectionCollectEnabled` 永続化、ON 時緑ハイライト・即時取得）。
2. **状態フィルタ（カプセル型 3 セグメント）**: `アクティブ {n}` / `クローズ {n}`（最大 500 件保持）/ `全て {n}`（IP フィルタ適用後件数）。
3. **接続数上限 (`TxtConnMaxCount`, 幅 96px)**: `AppSettings.ConnectionMaxCount`（既定 `0` = 無制限）。超過時は古いクローズ済み→古いアクティブの順でトリム。
4. **IP フィルタボタン**: 選択件数バッジ付き、`ShowIpFilterDialogAsync` を開く。
5. **検索ボックス（幅 280px）**: 60ms デバウンス、コンパイル済み大文字小文字無視正規表現（不正時は部分一致フォールバック）で `ConnectionItem.SearchTarget` を検索。
6. **右端操作群**: 更新間隔 ComboBox（`100`/`200`/`500`/`1000` ms）/ `MC2を開く`（`http://192.168.50.1:9990/ui/zashboard/#/`）/ `設定`（列カスタマイズ）/ `更新`（スクロール抑止解除して強制取得）/ `クリア` / `選択切断` / `全切断`（`#B92B27`）。
- **下部サマリーバー**: 接続数 | ↓DL速度 ↑UL速度 | ↓DL合計 ↑UL合計 | メモリ使用量（エラー・未設定時はフォールバック文言表示）。

### 5.2 コネクション一覧（20 列定義・高速化・ソート・メニュー）
- **20 列定義**（★＝既定表示 9 列）:
  - ★ `Host(250)`, `Close(50)`, `RuleDest(200)`, `Chains(270, 国旗/絵文字)`, `DlSpeed(95)`, `UlSpeed(95)`, `DlTotal(85)`, `UlTotal(85)`, `Duration(80)`
  - 非既定: `Protocol(115)`, `Type(85)`, `Process(140)`, `RuleOnly(130)`, `Outbound(210, 国旗/絵文字)`, `SourceIp(130)`, `SourcePort(90)`, `SourceFull(150)`, `SniffHost(200)`, `DestIp(135)`, `DestPort(85)`
- **列幅管理**: `Close` 以外のヘッダ右端 8px サムでドラッグリサイズ（`46..1200px`、終了時に `ConnectionColumnWidths` へ永続化、`32..1600px` 許容）。ヘッダ右クリックで単列/全列自動調整（`46..900px`）。
- **高速化仕様**:
  - `ListView` + `ItemsStackPanel`（`KeepScrollOffset`, `CacheLength=0.5`, 固定行高 26px）＋ `x:Bind`（静的列 `OneTime`、変動列 `OneWay`）、`_layoutVersion` による行レイアウト再構築回避。
  - マスター更新・上限トリム・フィルタ・ソートを `Task.Run` でバックグラウンド実行し、可視行（`FirstVisibleIndex..LastVisibleIndex`）のみ `FlushUiNotifications()` を発火。
  - O(N) 差分更新: `|diff| > 25` または `Move > 20` 回時は `BulkObservableCollection.ReplaceAll`（選択 ID・スクロール位置 `PreserveScrollView` 維持）へフォールバック。
  - 動的列ソート間引き `400 ms`（`ListRebuildThrottleMs`）、スクロール/ポインタ押下/メニュー表示中は `600 ms` 更新抑止（`ScrollSuppressMs`）、非表示タブ時は UI 同期を遅延し復帰時に一括反映。
- **ソート・操作**: 3 状態（`▼` → `▲` → 解除）、行左ドラッグ範囲選択、`Ctrl+C`（TSV コピー）/`Ctrl+A`（全選択）、ヘッダ/データ行で分離した右クリックメニュー（セルコピー / 行コピー / 全選択 / 選択切断）。

### 5.3 IP フィルタダイアログ & 5.4 列カスタマイズダイアログ & 5.5 共通ダイアログ（`Views/AppDialogs.cs`）
全 `ContentDialog` は `SemaphoreSlim(1, 1)`（`DialogLock`）で同時表示を直列化し、`DarkWindowHelper.ApplyLanguageFont` を適用。
- **`ShowIpFilterDialogAsync`**: 1 秒タイマーでアクティブ送信元 IP（`Inner` → IPv4 → IPv6 順）をリアルタイム同期、検索・排他「すべて」＋複数選択・ハイライト。
- **`ShowConnectionColumnsDialogAsync`**: 2 ペイン（有効列／利用可能列、最低 1 列維持）、`+`/`×` ボタン、有効列内 GPU Composition 並び替え、ペイン間フローティングゴースト＋隙間アニメーション挿入、**「適用」（閉じずに即時反映）**・「保存」・「既定に戻す」・「キャンセル」。
- **その他ダイアログ**: `ShowInfoDialogAsync`, `ShowConfirmDialogAsync`（`Y`/`N`）, `ShowTextInputDialogAsync`（`Alt+C`）, `ShowRouterGroupPickerDialogAsync`, `ShowSaveTabPromptAsync`（3 択 / 複数時 `L` 付き 4 択）, `ShowTelegramSetupDialogAsync`, `ShowSshSetupDialogAsync`, `ShowYouTubeCookieLoginWindowAsync`（1020×720 独立 Window）, `TrySilentRefreshYouTubeCookiesAsync`。

---

## §6. 「自動監視」タブ・自動死活監視・フェイルオーバー機能

### 6.1 概要と設計思想
MC2 ルーターの各ノードグループに対して、省通信量で常時ホットスタンバイ＋パッシブ異常検知＋高頻度死活チェック＋リトライなし即時退避＆マイクロ速度再選定を行う 3 層ハイブリッド監視エンジン。

### 6.2 専用マージ Mihomo インスタンス（`Services/AutoMonitorMihomoService.cs`）
- **ポート構成**: `DefaultSerialMixedPort = 18100`、`DefaultWorkerBasePort = 18101`、`MaxWorkers = 48`（`18101`〜`18148`、`MON_IN_0..47` → `MON_GROUP_0..47`）、`DefaultApiPort = 19091`。
- **ローカル実行 vs ルーター独立実行**:
  - ルーターモード条件はスピードテスト用と同一。作業ディレクトリ **`/tmp/mc2checker_monitor`**、ポート `18100 / 18101..18148 / 19091` 固定、起動待機 15 秒。失敗時は自動ローカルフォールバック。同一ルーター稼働中は `TryHotReloadRemoteAsync`（`PUT /configs?force=true`, 6 秒待機）で無停止更新。
  - ローカル実行時は `tools\monitor_runtime_cache\mihomo_monitor.exe` へ別名同期コピーし、`AllocateLocalPortBlock`（`LocalMihomoService` 帯を除外）でポート確保・物理 NIC 指定・起動待機 12 秒（更新時は再起動）。
- **複数プロファイル統合**: キャッシュ済み全プロファイルを `sub_0`, `sub_1`, ...（ファイル名 `sub_{rev8}_{i}.yaml`）として統合。2 プロファイル以上時のみ `override.additional-suffix: " [{Profile.Name}]"` を付与し、`ResolveLocalNodeName` / `ResolveRouterNodeName`（完全一致 → サフィックス除去一致 → 部分一致）で相互解決。
- **手動テストとの排他**: `MainWindow` から `IsPausedForSpeedTest = ViewModel.IsBusy || ViewModel.IsRunning` を同期し、手動テスト中は Layer 2 / Layer 3 / 手動チェック・補充 / Layer 1 の即時発火を自動一時停止（Layer 1 の接続ポーリングと `LiveDlSpeedText` 更新は継続）。

### 6.3 3 層ハイブリッド監視エンジン（`Services/AutoMonitorService.cs` & `AutoMonitorProbeService.cs`）
- **監視対象解決**: `DefaultDisplayGroupTargets` 一致または `GroupRules` 登録グループのうち、現在ノードが実ノード直接割当のもののみ監視対象（他グループ・`DIRECT`/`REJECT`/`GLOBAL` 参照は `SKIPPED`）。
- **Layer 1（パッシブ監視・0 KB）**: ピーク `2秒` / 通常 `3秒` 間隔で `GET /connections` を取得し、直近 30 秒の移動平均を追跡。`PassiveStallSeconds`（既定 5 秒）連続の **ストール**（`ul >= 1KB/s || cnt > 0` かつ `dl < 2KB/s` かつ `movingAvgDl < 10KB/s`）または **急落**（30 秒内 `>=1.0MB/s` あり、かつ `dl <= 15%` かつ `<200KB/s`）で Layer 2 を割り込み発火（グループ別クールダウン 30 秒）。
- **Layer 2（グループ別死活監視）**: ピーク `60秒` / 通常 `300秒` 間隔。`SemaphoreSlim(1,1)` で非待機排他。
  - グループ別エンドポイント（`youtube`: gstatic+youtube/generate_204、`google`: gstatic+google/generate_204、`ai`: gstatic+gemini/robots.txt、`github`: gstatic+github/robots.txt、`chat`: gstatic+api.telegram.org、`twitter/(x)`: gstatic+x.com/robots.txt、汎用: gstatic+cp.cloudflare+captive.apple）。
  - 単体プローブは遅延膨張回避のためエンドポイントを**順次**計測（HTTP `200..499` 成功、概算 `2.5 KB/拠点`）。バッチ並列計測は内部で **`Math.Min(maxConcurrency, 8)`** に上限キャップ。
  - 判定: 全失敗 → `DEAD`、gstatic 成功＋サービス系全失敗 → `SERVICE_NG`、最小成功遅延 `> MaxLatencyMs(1200)` → `HIGH_LATENCY`、以下 → `OK`。スタンバイプール先頭 3 件も検証し NG を即時除外。
- **Layer 3（緊急退避・スタンバイ補充・マイクロ速度テスト）**:
  - 定期補充: ピーク `60分` / 通常 `180分` 間隔。
  - **緊急退避 (`DEAD` / `SERVICE_NG` 時)**: 旧ノードを 10 分間ブラックリスト登録 → スタンバイ先頭へ 0 秒切替（空時は優先条件順先頭 24 件から並列探索）→ 必要に応じ旧接続切断 → UI 同期 → 続けて裏側品質再選定（`allowUpgrade: true`）。
  - **マイクロ速度テスト**: 生存候補上位 `MicroSpeedTopN(5)` 件をシリアル `MON_GROUP` で `MicroSpeedUrl`（既定 Cloudflare 1MB）へ最大 `0.5 MB` / `3 秒` 計測（`>=4 KiB` で成功）。スコア `Score = (SpeedMbs * 100.0) - (LatencyMs * 0.15)` 降順で上位 `StandbyPoolSize(2)` 件をスタンバイ格納。
  - **快適ライン判定 & 本切替**: 現在ノードが `Latency <= 800ms` かつ `Speed >= 2.0MB/s` なら維持。未満時、最良候補が「速度 `+30%` かつ `+2.0 MB/s` 以上（未評価時は `>=2.0 MB/s`）」または「遅延 `-150ms` 以上かつ速度 `>=80%` 維持」なら本切替。
  - **事前判定キャッシュ / クールダウンの現行状態**: `AutoMonitorProbeService` に `CheckYouTubeRegionAsync` / `CheckAiUnlockAsync`、モデルに `NodeCapabilityRecord` / `IsYouTubeCnDepleted` / `CooldownUntilUtc` が定義・保存されているが、`AutoMonitorService` 本体からの呼び出し・クールダウン抑止分岐は **【未接続】**。

### 6.4 永続化・UI 構成（`Models/AutoMonitorModels.cs` & `Views/AutoMonitorControl.xaml(.cs)`）
- **`AutoMonitorConfig` / `AutoMonitorSnapshot` (`auto_monitor_state.json`)**: 日次統計は日付変更でリセット、状態スナップショットは `RetentionHours = 6.0` 時間以内なら復元（イベント最大 300 件、ログ最大 500 件）。
- **UI（4 行 Grid）**: ①上部バー（ON/OFF トグル、昼夜モードバッジ、状態、YouTube CN 警告バッジ、本日通信量、今すぐチェック、スタンバイ補充） ②ライブ監視ボード（9 列、7 列で 3 状態ソート、国旗描画） ③設定 15 入力＋2 チェック（左）＆フォールバック優先条件エディタ（右、共通／グループ専用切替、8 地域トグル、×2/IPv6 3 状態、キーワード） ④イベント履歴 6 列（左）＆リアルタイムログ（右、国旗描画・Ctrl+C・クリア）。

---

## §7. 現時点での未実装・既知の制約リスト

| # | 項目 | 現行コード上の事実 |
|---|---|---|
| 1 | 独自 YAML プロキシパーサー・URI スキーム / Base64 購読復号 | **【未実装】**（すべて mihomo の `proxy-provider` に委譲） |
| 2 | ルーターへの mihomo バイナリ自動転送・アーキテクチャ検出 | **【未実装】**（ルーター上の既存 MC2/MC3 本番バイナリを検出して実行） |
| 3 | ルールセット管理・プロキシグループタブでのグループ編集 / 削除 / 並び替え | **【未実装】**（グループの追加・展開/折りたたみ・検索・配下ルール操作のみ実装） |
| 4 | 自動監視の事前判定キャッシュ呼び出し（YouTube CN / Gemini / Antigravity） | **【未接続】**（`AutoMonitorProbeService` の判定メソッド・設定 UI・モデル定義はあるが `AutoMonitorService` から未呼出） |
| 5 | 自動監視 `CooldownUntilUtc` による再切替抑止判定 | **【未接続】**（記録・保存はあるが切替判定時の参照分岐が未実装） |
| 6 | YouTube Premium 判定 / Telegram DC1〜DC5 自動巡回 | **【未実装】**（YouTube は地域判定のみ、Telegram はプリセット DC1/2/4/5 URL ボタンで 1 URL 測定） |
| 7 | 結果ペインの差分比較（diff）機能 | **【未実装】**（左右 2 ペイン並列表示のみ） |
| 8 | 未保存タブ閉じ時の「はい（保存）」デリゲート接続 | **【未接続】**（`MainViewModel.SaveTabToFileWithDialog` が `MainWindow.xaml.cs` で未設定） |
| 9 | 汎用リトライ機構 / Mihomo バイナリ署名検証 / Secret・SSH パスワード暗号化 | **【未実装】**（平文 JSON 保存） |
| 10 | `Tip_Concurrency` ツールチップ文言の旧表記 | コード上は並列上限 **100** に拡張済みだが、`LocalizationService.cs` 内の `Tip_Concurrency` 文言に旧上限 `48` 表記が残存 |
| 11 | `WindowsAppSDKSelfContained=false` | 配布先 PC には Windows App Runtime の導入が必要（自己完結化は publish オプションで切替可能） |

---

## §8. WinUI 3 アーキテクチャ・実装ファイル構成

- **アーキテクチャ**: CommunityToolkit.Mvvm ベースの MVVM（`MainViewModel`, `ConnectionsViewModel`）＋サービス層（`Services/*`）＋ WinUI 3 ネイティブビュー（`MainWindow`, `Views/*`）＋ Win32/DWM/WIC/Composition ヘルパー（`Helpers/*`）。
- **主要ファイル構成 (`ClashBoard/`)**:
  - `App.xaml(.cs)`, `MainWindow.xaml(.cs)`: アプリ起動・スレッドプール調整・メイン 3 タブ統合・終了時一括クリーンアップ。
  - `Core/`: `AppPath.cs`（ポータブルパス・自然順比較）, `RegionMatcher.cs`（地域/倍率/情報ノード正規表現）。
  - `Models/`: `AppModels.cs`, `AutoMonitorModels.cs`, `RouterRuleModels.cs`。
  - `Serialization/`: `AppJsonContext.cs`（AOT / Source Generator JSON コンテキスト 10 型）。
  - `Services/`: `LocalizationService.cs`, `SettingsService.cs` (`StorageService`), `LogFileService.cs`, `NodeRegionStore.cs`, `ToolDownloadService.cs`, `SubscriptionService.cs`, `MihomoHttpHelper.cs`, `LocalMihomoService.cs`, `NetworkProbeService.cs`, `SpeedTestService.cs`, `YouTubeSpeedService.cs`, `TelegramSpeedService.cs`, `RouterApiService.cs`, `RouterSshService.cs`, `MrsConverterService.cs`, `RulesetSchedulerService.cs`, `AutoMonitorMihomoService.cs`, `AutoMonitorProbeService.cs`, `AutoMonitorService.cs`。
  - `ViewModels/`: `MainViewModel.cs`, `ConnectionsViewModel.cs`。
  - `Views/`: `ConnectionsTabView.xaml(.cs)`, `AutoMonitorControl.xaml(.cs)`, `RulesetDialog.cs`, `AppDialogs.cs`, `YouTubeWebViewSession.cs`。
  - `Helpers/`: `DarkWindowHelper.cs`, `DragCursorHelper.cs`, `FlagIconHelper.cs`, `TestModeOption.cs`, `TrayIconHelper.cs`。

---

## 付録A. 計測モード一覧（`Helpers/TestModeOption.cs`）

| Tag | 表示名 (ja) | 既定 URL | URL 欄 | IPv4 | IPv6 | DUAL | 実行形態 |
|---|---|---|---|---|---|---|---|
| `PING_204` (既定) | Gstatic Ping (204) | `http://www.gstatic.com/generate_204` | 編集可 | ○ | ○ | ○ | 並列 |
| `GOOGLE_SPEED` | Google Speed Test | `https://www.google.com/` | 編集可 | ○ | ○ | ○ | 直列 |
| `YT_REGION` | YouTube Region | `https://music.youtube.com/` | 読取専用 | ○ | ○ | ○ | 並列 |
| `YT_SPEED` | YouTube Speed Test | `https://www.youtube.com/watch?v=gd6l71tK6PY` | 編集可 | ○ | ○ | ○ | 直列 |
| `GEMINI` | Gemini Unlock | `https://gemini.google.com/` | 読取専用 | ○ | ○ | ○ | 並列 |
| `ANTIGRAVITY` | Antigravity Unlock | `https://antigravity.google/` | 読取専用 | ○ | ○ | ○ | 並列 |
| `GITHUB` | GitHub Speed Test | `https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe` | 編集可 | ○ | × | × | 直列 |
| `TWITTER` | Twitter(X) Speed Test | `https://x.com/` | 編集可 | ○ | × | × | 直列 |
| `TELEGRAM` | Telegram Speed Test | `https://t.me/DC_Speed_Test/68` | 編集可 | ○ | ○ | ○ | 直列 |
| `CLOUDFLARE` | Cloudflare Speed Test | `https://speed.cloudflare.com/__down?bytes=5000000` | 編集可 | ○ | ○ | ○ | 直列 |
| `CUSTOM_URL` | Custom Speed Test | なし | 編集可 | × | × | ○ | 直列 |

---

## 付録B. 定数・正規表現一覧

### B.1 主要定数
| 定数 | 値 |
|---|---|
| スピードテスト用 mihomo ポート（直列 / ワーカー / API） | `17890` / `17891`〜`17990`（`MaxWorkers = 100`） / `19090` |
| スピードテスト用 並列数選択肢 / 既定 / 上限 | `[5, 10, 20, 30, 50, 100]` / 既定 `10` / 上限 `100` |
| スピードテスト用 リモート作業ディレクトリ | `/tmp/mc2checker_test` |
| 自動監視用 mihomo ポート（直列 / ワーカー / API） | `18100` / `18101`〜`18148`（`MaxWorkers = 48`） / `19091` |
| 自動監視用 リモート作業ディレクトリ | `/tmp/mc2checker_monitor` |
| 自動監視 バッチプローブ実効同時数上限 | `8`（`Math.Min(maxConcurrency, 8)`） |
| 静穏キャリブレーション並列上限 / 追加再テスト | 最大 `12` 並列 / 高遅延上位最大 `5` 件を最大 `4` 並列 |
| MC2 Zashboard URL | `http://192.168.50.1:9990/ui/zashboard/#/` |
| ルーター API 既定 URL / マスターグループ | `http://192.168.50.1:9990` / `"🎯 Proxy"` |
| ルーター SSH 既定 YAML パス / `routing-mark` フォールバック | `/koolshare/mc3/yaml_bak/Airports.yaml` / `256` |
| ルーター API タイムアウト（接続 / 全体） | `3s` / `5s` |
| 購読 DL タイムアウト（接続 / 全体） / UA | `10s` / `25s` / `clash-verge/v1.7.7` |
| ブラウザ UA | `Chrome/131.0.0.0` (Windows NT 10.0; Win64; x64) |
| `DirectMaxTimeSeconds` / `GitHubMaxBytes` / `CloudflareMaxBytes` | `12.0s` / `5 MiB` / `3 MiB` |
| YouTube: `YtMaxDurationSeconds` / `YtTargetMaxBytes` / WebView キャプチャ上限 | `5.0s` / `35 MiB` / `14s`（候補後 `2.5s`、SABR 確定 `400 KiB`） |
| Telegram: 目標量 / 最大時間 / チャンク / 並列 / 移動窓 / プリセット URL | `10 MiB` / `12s` / `512 KiB` / `4` / `1.0s` / `DC_Speed_Test/65..68` |
| コネクション: クローズ上限 / 更新間隔 / 操作抑止 / 動的ソート間引き / Diff 閾値 | `500` 件 / `100,200,500,1000ms` / `600ms` / `400ms` / 差分 `>25` または Move `>20` |
| 自動監視: ピーク帯 / 異常遅延 / 快適ライン / マイクロ速度 / スタンバイ / BL / 保持 | `19..1` / `>1200ms` / `<=800ms & >=2.0MB/s` / `0.5MB・3s・上位5` / `2枠` / `10分` / `6.0時間` |
| ルールセット: `.mrs` 変換タイムアウト / スケジューラ監視周期 / 並列更新数 | `30s` / `20s` / `4` 並列 |
| UI ログ保持 / トリム閾値 / ファイル保持 / 終了時フラッシュ待機 | `3000` 行 / `3300` 行超 / `30` 日 / `800ms` |
| DoH キャッシュ / 国旗アトラス | `5` 分・最大 `2048` 件 / 16×17（`257` タイル、48×36px） |
| Gemini / Antigravity 未対応国（14 件） | `CN, CHN, RU, RUS, BY, BLR, KP, PRK, IR, IRN, SY, SYR, CU, CUB` |

### B.2 Telegram DC 推定 IP プレフィックス（評価順厳守）
| DC | IPv4 プレフィックス | IPv6 プレフィックス | 固定 IPv6 置換先 |
|---|---|---|---|
| 5 | `91.108.56.` `91.108.57.` `91.108.58.` `91.108.59.` | `2001:b28:f23f:f005:` | `2001:b28:f23f:f005::a` |
| 1 | `149.154.175.5` | `2001:b28:f23d:f001:` | `2001:b28:f23d:f001::a` |
| 3 | `149.154.175.1` | `2001:b28:f23d:f003:` | `2001:b28:f23d:f003::a` |
| 4 | `149.154.167.9` `91.108.4.`（※DC2 より先に判定） | `2001:67c:4e8:f004:` | `2001:67c:4e8:f004::a` |
| 2 | `149.154.167.` `149.154.164.` `149.154.165.` `149.154.166.` | `2001:67c:4e8:f002:` | `2001:67c:4e8:f002::a` |

### B.3 通信量倍率（`RegionMatcher.GetTrafficMultiplier`）
全角数字・全角小数点を半角正規化し、許容範囲 `0.1 <= val <= 20.0` で以下の順に最初の有効値を採用（該当なしは `1.0`）:
1. `[×✕✖＊*]\s*(\d+(?:\.\d+)?)(?!\d)`
2. `(?<![A-Za-z])[xX]\s*(\d+(?:\.\d+)?)(?![A-Za-z0-9])`
3. `(?<![A-Za-z0-9])(\d+(?:\.\d+)?)\s*[×xX✕✖＊*](?![A-Za-z0-9])`
4. `(\d+(?:\.\d+)?)\s*倍`
5. `"二倍"`→`2.0` / `"三倍"`→`3.0` / `"半倍"`→`0.5`

### B.4 地域判定・情報ノード除外正規表現（`RegionMatcher`, `IgnoreCase`）
- **HK**: `香港|HK|Hong\s*Kong|🇭🇰`
- **JP**: `日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵`
- **TW**: `台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼`
- **SG**: `新加坡|狮城|獅城|SG|Singapore|🇸🇬`
- **KR**: `韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷`
- **US**: `美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸`
- **SEA**: `马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩`
- **OTHER**: HK/JP/TW/SG/KR/US/SEA のいずれにも該当しない
- **X2**: `(?:[×xX✕✖＊*]\s*[2２](?:\.0)?|[2２](?:\.0)?\s*[×xX✕✖＊*]|[2２]倍|二倍)(?![0-9０-９])`
- **IPV6**: `(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))`
- **情報ノード除外 (`RxInfoNode`)**: `剩余流量|距离下次|套餐到期|二倍计费|正常计费区|不显示节点|官网|重置|到期|余额|公告|通知|网址|群组|👇|👆|👉|👈|✈️|✈|📢|⚠|🔥|💡|❗|❓|📌|-{5,}|bgp\.bet`
