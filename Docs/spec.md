# MC2CheckerGui 設計仕様書（段階実装・UIフレームワーク非依存版）

対象: WPF 版 `MC2CheckerGui`（net11.0-windows）。Avalonia UI / WinUI 3 への移植用。
方針:
- **§1 → §2 → §3 → §4 → §5 → §6 の順に上から実装することで、各ステップ単体でビルド・検証が完結する依存順**に再構成している。
- 元の設計仕様書および追加した「コネクション」タブ・ノードグループ名変更・「自動監視」タブ関連機能の**全仕様・全計算式・全正規表現・全定数を一切省略・圧縮せずそのまま保持**している。
- コードで確認できた事実のみ記載。確認できない項目・未実装は「**【未実装/未確認】**」と明記する。

---

## 目次
- **§1. プロジェクト基盤・データモデル・永続化・ローカライズ**
- **§2. 外部プロセス制御（mihomo）・購読取得・ルーターAPI連携**
- **§3. 計測エンジン・ネットワーク通信ロジック**
- **§4. メインウィンドウ・スピードテスト画面・結果ペイン**
- **§5. 「コネクション」タブ・設定/IPフィルタダイアログ・全体結合**
- **§6. 「自動監視」タブ・自動死活監視・フェイルオーバー機能（新規設計）**
- **§7. 現時点での未実装・仮実装（TODO）リスト**
- **§8. WinUI 3 移植詳細仕様・落とし穴回避ガイド**
- **付録A. 計測モード一覧**
- **付録B. 定数・正規表現一覧**

---

## §1. プロジェクト基盤・データモデル・永続化・ローカライズ

**この章のゴール**: UI フレームワークに依存しないモデル層・設定保存・日別ログ・多言語管理・ユーティリティを実装し、最初にコンパイルが通る土台を作る。

### 1.1 目的とアプリ概要
Clash/Mihomo 形式のプロキシ購読（サブスクリプション）のノードを、ローカルで起動した **mihomo コア**経由で一括計測するツール。
計測項目: Ping(204)、YouTube/Gemini/Antigravity の地域・解禁判定、Google/GitHub/Cloudflare/YouTube/Twitter(X)/Telegram/任意URL のダウンロード速度。
補助機能: ルーター(Mihomo External Controller)のプロキシグループ操作、リアルタイム接続（Connections）監視・フィルタ・列カスタマイズ・切断、結果タブの保存/読込、多言語(ja/en/zh)。

### 1.2 非機能・ポータブル・例外要件
- **ポータブル構成**: 設定・キャッシュ・ログ・ツールはすべて**実行ファイルのディレクトリ基準**（レジストリ不使用）。発行は自己完結(SelfContained)・win-x64・単一ファイル圧縮・ReadyToRun。
- **外部バイナリ依存**:
  | 依存 | 内容 |
  |---|---|
  | `tools\mihomo.exe` | MetaCubeX/mihomo (windows-amd64)。無ければ初回ロード時に GitHub Releases から自動DL（§2.1）。**プロキシプロトコル処理・ローカルプロキシ・API はすべて mihomo が担当** |
  | Microsoft Edge WebView2 Runtime | YouTube Cookie 取得（§3.6）のみ使用。無い場合は Cookie 自動取得不可 |
  | インターネット接続 | GitHub API、各テスト先、ルーター External Controller API |
- **NuGet パッケージ（元実装）**:
  | パッケージ | 版 | 用途 | 移植時の扱い |
  |---|---|---|---|
  | Emoji.Wpf | 0.3.4 | ログ・グループ名・コネクション列（`Chains`, `Outbound`）のカラー絵文字描画 | WPF固有。移植先は標準のカラー絵文字描画で代替 |
  | Microsoft.Web.WebView2 | 1.0.4370.26 | YouTube ログイン/Cookie取得 | Avalonia は代替（WebView 系パッケージ）要検討。**新規外部パッケージ追加なので要確認** |
  | WTelegramClient | 4.4.13 | Telegram MTProto クライアント | UI非依存。そのまま使用可 |
  | YoutubeExplode | 6.6.4 | YouTube ストリームURL解決・ダウンロード | UI非依存。そのまま使用可 |
- **プロジェクト設定・Windows 依存**: `UseWindowsForms=true`（`NotifyIcon` タスクトレイ常駐用）、`AllowUnsafeBlocks=true`、`SatelliteResourceLanguages=ja;en;zh-Hans`。ルーター設定編集・ルールセット取得/再起動には Windows 標準の `ssh.exe` を使用する。
- **Win32 P/Invoke**: `shlwapi!StrCmpLogicalW`（自然順ソート）、`dwmapi`（ダーク化）。他OSでは自然順比較を自前実装する。
- **未処理例外**: UIスレッド例外は握りつぶしてエラーダイアログ表示、AppDomain 例外は `[HH:mm:ss] [FATAL] {ex}` を同期でログファイルへ追記。
- **終了時**: ログ書込キューを最大2秒待ってフラッシュ。

### 1.3 ファイル配置（すべて実行ファイルディレクトリ基準）
| パス | 形式 | 内容 |
|---|---|---|
| `settings.json` | JSON(インデント, UTF-8 BOMなし) | `AppSettings` |
| `tabs_session.json` | JSON(コンパクト) | `TabsSessionData` |
| `auto_monitor_state.json` | JSON(インデント, UTF-8 BOMなし) | `AutoMonitorSnapshot`（自動監視キャッシュ・当日統計、§6.5） |
| `yaml\sub_{hex}.yaml` | YAML生データ | 購読キャッシュ。`hex = SHA256(UTF8(url.Trim()))` の先頭8バイトを小文字hex |
| `logs\yyyy-MM-dd.log` | テキスト | 日別ログ |
| `tools\mihomo.exe` | バイナリ | mihomo本体 |
| `tools\tools_meta.json` | JSON | `{ "Mihomo": { "Version": tag, "ReleaseDate": 日時 } }` |
| `tools\tg_config.json` | JSON | `{ "ApiId","ApiHash","Phone" }` |
| `tools\tg_session.dat` | WTelegram セッション | Telegramログイン状態 |
| `tools\youtube_cookies.txt` | Netscape cookies | YouTube Cookie |
| `tools\bak\youtube_cookies.txt` | 同上 | バックアップ（保存の度に上書き、世代なし） |
| `tools\yt_webview_profile\` | WebView2ユーザーデータ | ログイン保持 |
| `tools\runtime_cache\` | 実行時 | スピードテスト用 mihomo 作業ディレクトリ（`config.yaml`, `sub_nodes.yaml`）。mihomo.exe の隣の `runtime_cache` |
| `tools\monitor_runtime_cache\` | 実行時 | 自動監視専用 mihomo 作業ディレクトリ（`mihomo_monitor.exe`, `config.yaml`, `sub_0.yaml` 等）。スピードテスト用プロセスと競合しないよう別名コピーして起動（§6.2） |
| `tools\remote_edit\` | 実行時 | ルーター SSH 編集用の一時作業ディレクトリ（`MMU_Airports.yaml` 等） |
| 結果JSON | ユーザー指定 | `SavedResultFile`（既定名 `mc2checker_yyyy-MM-dd.json`） |

JSONは大文字小文字を区別しない読込（Source Generator `AppJsonContext` 推奨）。`AppJsonContext` 登録型: `AppSettings`, `TabsSessionData`, `SavedResultFile`, `TelegramConfig`, `ToolsMetadataStore`, `ProxySwitchPayload`, `ConnectionsResponse`, `AutoMonitorConfig`, `AutoMonitorSnapshot`。読込失敗(例外)は握りつぶして null、保存失敗も握りつぶし（**エラー通知なし**）。

### 1.4 `AppSettings`（settings.json）
| キー | 型 | 既定値 | 説明 |
|---|---|---|---|
| Profiles | List<SubscriptionProfile>? | null | プロファイル一覧 |
| ActiveProfileId | string? | null | |
| SubUrlHistory | List<string>? | null | 旧版移行用。読込時 `Profile N` 名で取込 |
| MihomoPath | string? | null | UIから編集不可。DL時に自動保存 |
| RouterApiUrl | string? | null(UI既定 `http://192.168.50.1:9990`) | |
| RouterSecret | string? | null | 平文保存 |
| RouterGroupNames | List<string>? | null | 表示グループ順序 |
| Language | string | `"ja"` | ja/en/zh |
| WindowWidth / WindowHeight | double | 0 | |
| WindowLeft / WindowTop | double? | null | |
| IsMaximized | bool | false | 最大化時は RestoreBounds を保存 |
| LeftPaneWidth / RightPaneWidth / TopSubWidth / TopStartWidth | double | 0 | |
| MiddlePaneHeight / BottomPaneHeight / LogPaneHeight | double | 0 | |
| SelectedTestModeTag | string | `"PING_204"` | |
| CustomTargetUrl | string | `""` | |
| NodeFilterText | string | `""` | |
| NodeExcludeText | string | `"×2 ipv6"` | |
| ResultFilterText / ResultExcludeText | string | `""` | 左ペインのみ保存 |
| ResultColumnWidths | Dictionary<int,double> | {} | 列インデックス1〜14のうち可視で幅>0のもの（左ペインのみ）。復元は幅>=30。**詳細(最終列)は対象外** |
| UiUpdateIntervalMs | int | 500 | |
| MeasureTimeoutMs | int | 5000 | |
| YellowThresholdMs | int | 400 | |
| RedThresholdMs | int | 800 | |
| ParallelConcurrency | int | 12 | |
| MeasureIpMode | string | `"IPV4"` | IPV4/IPV6/DUAL |
| ShowSelectedNodesOnly / ShowIpv4BadgeOnly / ShowIpv6BadgeOnly | bool | false | |
| ConnectionVisibleColumns | List<string>? | null（既定9列） | コネクションタブの表示列キー順序（§5.2）。null または空時は `["Host", "Close", "RuleDest", "Chains", "DlSpeed", "UlSpeed", "DlTotal", "UlTotal", "Duration"]` |
| ConnectionUpdateIntervalMs | int | 1000 | コネクションタブの自動更新間隔（ms）。選択可能値: `100` / `200` / `500` / `1000` |
| ConnectionCollectEnabled | bool | true | コネクションタブの自動収集 ON/OFF 状態 |
| AutoMonitor | AutoMonitorConfig? | null（既定インスタンス生成） | 自動死活監視・フェイルオーバー機能の設定一式（§6.5） |

読込時補正: `timeout<500→5000`、`yellow<=0→400`、`red<=yellow→max(800, yellow+100)`、`concurrency` は 1〜48 にクランプ。

### 1.5 `SubscriptionProfile`
| プロパティ | 型 | 既定 | 永続化 |
|---|---|---|---|
| Id | string | GUID(N)先頭12桁 | ○ |
| Url | string | "" | ○ |
| SelectedNodes | List<string>? | null(=全選択) | ○ |
| Name | string | "Profile" | ○ |
| UploadBytes / DownloadBytes / TotalBytes | long | 0 | ○ |
| ExpireUnix | long | 0 | ○ |
| LastUpdated | DateTime? | null | ○ |
| IsSelected, IsUpdating | bool | false | ✕ UI専用 |
| TrafficText, UsagePercent, ExpireText, LastUpdatedText | 計算 | | ✕ |

### 1.6 メモリ上のモデル・ファイルモデル
**`MeasureResult`**（JSON永続対象、コンストラクタ引数=プロパティ）:
| プロパティ | 型 | 既定 | JSON |
|---|---|---|---|
| Index | int | - | ○ 測定対象ノードの連番 |
| SubOrder | int | 0 | ○ 0=親行、1,2…=サブ行（Twitter の画像/動画行） |
| Node | string | - | ○ |
| Status | string | - | ○ `OK/CN/NG/DEAD/-`/測定中/待機中 |
| RegionCode | string | - | ○ |
| Ipv4 / Ipv6 | string | `"-"` | ○ |
| Ipv4Host / Ipv6Host | string | `"-"` | ○ |
| Ipv4LatencyMs / Ipv6LatencyMs | double? | null | ○ |
| AvgSpeed / PeakSpeed | double? | null | ○ (MB/s) |
| TotalMb | double? | null | ○ |
| StartupSec | double? | null | ○ |
| Detail | string | - | ○ |
| TrafficMultiplierOverride | double? | null | ○ |
| IsSelected | bool | true | ✕ |
| IsPrimaryRow | bool | `SubOrder==0` | ✕ |
| IndexText | string | SubOrder==0 なら Index | ✕ |
| TrafficMultiplier | double | `Override ?? GetTrafficMultiplier(Node)` | ✕ |
| BilledTotalMb | double? | `TotalMb×TrafficMultiplier` | ✕ |
| StatusKind / IsCancelledRow / TotalMbDisplay | 計算 | | ✕ |
全プロパティは変更通知付き（ObservableObject）。測定中にリアルタイム更新される。

**`ConnectionsResponse` / `ConnectionItem` / `ConnectionMetadata`**（Mihomo `/connections` JSON デシリアライズ用、`AppJsonContext` 登録対象）:
- `ConnectionsResponse`: `DownloadTotal(long)`, `UploadTotal(long)`, `Memory(long)`, `Connections(List<ConnectionItem>)`。
- `ConnectionMetadata`: `Network`, `Type`, `SourceIP`, `DestinationIP`, `SourcePort`, `DestinationPort`, `Host`, `ProcessPath`（すべて `string`）。
- `ConnectionItem`（`INotifyPropertyChanged` 実装、キャッシュ済み表示プロパティ保持）:
  - JSONプロパティ: `Id(string)`, `Metadata(ConnectionMetadata)`, `Upload(long)`, `Download(long)`, `Start(DateTimeOffset)`, `Chains(List<string>)`, `Rule(string)`, `RulePayload(string)`。
  - キャッシュ表示プロパティ:
    - `HostDisplay`: `Metadata.Host`（空の場合は `Metadata.DestinationIP`）。IPv6（`:` を含み `[` で始まらない）は `[host]` に括り、`DestinationPort` があれば `:{DestinationPort}` を付与。
    - `RuleDisplay`: `RulePayload` ありなら `"{Rule} ({RulePayload})"`、なしなら `Rule`。
    - `ChainsDisplay`: `Chains` 配列を逆順にし `" ◎ "` で連結表示。
    - `OutboundNodeDisplay`: `Chains.Count > 0 ? Chains[0] : ""`。
    - `SourceIpOnly`: `string.IsNullOrWhiteSpace(Metadata.SourceIP) ? "Inner" : Metadata.SourceIP`（ルーター内部通信を `"Inner"` 表記）。
    - `SourceDisplay`: `Metadata.SourcePort` ありなら `"{SourceIpOnly}:{Metadata.SourcePort}"`、なしなら `SourceIpOnly`。
    - `NetworkTypeDisplay`: `Metadata.Type` ありなら `"{Metadata.Network.ToUpperInvariant()} / {Metadata.Type}"`、なしなら `Metadata.Network.ToUpperInvariant()`。
    - `TypeOnlyDisplay`: `Metadata.Type`。
    - `ProcessDisplay`: `string.IsNullOrWhiteSpace(Metadata.ProcessPath) ? "" : Path.GetFileName(Metadata.ProcessPath)`。
    - `RuleNameOnly`: `Rule`。
    - `SourcePortOnly`: `Metadata.SourcePort`、`SniffHostOnly`: `Metadata.Host`、`DestinationIpOnly`: `Metadata.DestinationIP`、`DestinationPortOnly`: `Metadata.DestinationPort`。
    - `SourcePortNum` / `DestPortNum`: 数値ソート用整数（パース不可時は `0`）。
    - `DownloadSpeedText` / `UploadSpeedText`: `B/s` / `KB/s` / `MB/s` / `GB/s`（0以下は `"0 B/s"`）。
    - `DownloadTotalText` / `UploadTotalText`: `B` / `KB` / `MB` / `GB` / `TB`。
    - `DurationText`: `>=1h`→`"{(int)TotalHours}h {Minutes}m"`、`>=1m`→`"{Minutes}m {Seconds}s"`、他→`"{Math.Max(0, (int)TotalSeconds)}s"`。
    - `SearchTarget`（遅延構築）: 全テキスト列（`HostDisplay`, `RuleDisplay`, `ChainsDisplay`, `DownloadSpeedText`, `UploadSpeedText`, `DownloadTotalText`, `UploadTotalText`, `DurationText`, `NetworkTypeDisplay`, `Metadata.Type`, `ProcessDisplay`, `Metadata.ProcessPath`, `Rule`, `OutboundNodeDisplay`, `SourceDisplay`, `Metadata.Host`, `Metadata.DestinationIP`, `Metadata.DestinationPort`）をスペース連結した検索用キャッシュ文字列。`_searchTargetDirty` フラグが立っている場合のみ、検索で実際に参照されたタイミングで再構築する（通常監視時の不要な文字列生成・GC を排除）。
    - `DownloadSpeedBps` / `UploadSpeedBps` / `IsActive`。
    - `FormatBytes` / `FormatBytesPerSec`: 単位配列（`ByteUnits` / `SpeedUnits`）を `static readonly` で共有し、呼び出し毎の配列確保を排除。
  - `InitializeStaticDisplay(downSpeed, upSpeed, now)`: ワーカースレッド上で初回文字列を構築し、`_searchTargetDirty = true` を設定。
  - `ApplyLiveUpdate(download, upload, downSpeed, upSpeed, isActive, now, notifyUi)`: 表示文字列（`DownloadTotalText`, `UploadTotalText`, `DownloadSpeedText`, `UploadSpeedText`, `DurationText`）が実際に変化した項目のみ更新し、ビューポート内表示中（`notifyUi == true`）のみ `PropertyChanged` を発火する。変化があった場合は `_searchTargetDirty = true` のみ立てて即時結合は行わない。

**`NodeItem`**: Index(int,不変), Name(string,不変), IsSelected, HasIpv4, HasIpv6。
**`RouterProxyGroupItem`**: GroupName, DisplayIcon, DisplayTitle（先頭の絵文字/記号1要素を分離: サロゲートペア or U+2190–2BFF）, GroupType, AllNodes(List<string>), CurrentNode, IsSelectable(AllNodes>0 ∧ type∈Selector/URLTest/Fallback/LoadBalance)。
**`RouterRuleProviderInfo` / `RouterRuleEntryViewModel`**（`Models\RouterRuleModels.cs`、ルールセットダイアログ用）: `RouterRuleProviderInfo`（`Name`, `Type`, `VehicleType`, `Behavior`, `Format`, `RuleCount`, `UpdatedAt`, `Path`, `Url`）、`RouterRuleEntryViewModel`（`Index`, `ApiIndex`, `RuleType`, `Payload`, `ProxyTarget`, `RuleCount`, `IsRuleEnabled`, `IsSelected`, `IsBinaryMrs`, `FilteredEntries`, `EntryFilterText`, `RawFileContent`, `ResolvedRemotePath` 等）。
**`LogLineItem`**: BaseText(不変), Text(可変)。
**`ResultTabItem`**: Id(12桁), Title, TestModeTag, TargetUrl, Summary, FilterText, ExcludeText, SpeedFilterKey(`AVG_SPEED`), SpeedFilterMin, LatencyFilterKey(`IPV4_LATENCY`), LatencyFilterMax, PaneIndex(0左/1右), CreatedAt, IsDefaultEmpty, IsSaved, Results(ObservableCollection<MeasureResult>)。
**`TwitterTierMetric`**: Ok, AvgMbs, PeakMbs, TotalMb, TtfbMs?, IpVersion, IpAddress, Detail, Host="-", Ipv4="-", Ipv6="-"。
**`TelegramConfig`**: ApiId, ApiHash, Phone。**`ToolMetadata`**: Version?, ReleaseDate?。**`ProxySwitchPayload`**: `name`。

**結果ファイル `SavedResultFile`**:
```json
{ "Format": "MC2CheckerResult", "Version": 1, "Title": "...", "TestModeTag": "...", "TargetUrl": "...",
  "Summary": "...", "SavedAt": "日時", "Results": [ MeasureResult... ] }
```
- 保存: インデント付き、UTF-8 BOMなし。
- 読込検証: ルートがオブジェクト／`Format` が文字列 `MC2CheckerResult`／`Results` が配列／`Version>=1`／各要素の `Node`,`Status` が非null。いずれか不成立は読込失敗。
- 読込: 複数選択可。新規タブに追加（空の既定タブが1つあれば再利用）、`IsSaved=true`、`CreatedAt=SavedAt`、タイトル空ならファイル名。

**セッション `TabsSessionData`（tabs_session.json）**:
`{ ActiveTabId, RightActiveTabId, IsSplitView, Tabs: [SavedTabState] }`。`SavedTabState` = `ResultTabItem` の永続項目（Id, Title, TestModeTag, TargetUrl, Summary, フィルタ6項目, PaneIndex, CreatedAt, IsDefaultEmpty, IsSaved, Results）。終了時およびタブ操作・測定完了毎に保存。復元: `PaneIndex==1`→右。左が空なら空タブ追加。`IsSplitView` または右タブがあれば分割復元。

### 1.7 ログファイル管理（`LogFileService`）
- `logs\yyyy-MM-dd.log`（日別＝ローテーション単位）、UTF-8 BOMなし。保持30日（起動時、名前が日付形式で30日より古い `*.log` を削除）。
- 起動時、新しい日から逆順に最大3000行（空行除外）を読み、時系列順にUIログ先頭へ挿入。
- 書込: 無制限チャネル＋専用ワーカーが1行ごとに `AppendAllText`（バッチ化なし、実質即時）。進行中行の更新はファイル最終行の置換（末尾から8KBチャンクで最終行頭を探し切詰め再書込）。クリア時は全 `logs\*.log` を削除。例外はすべて握りつぶし。

### 1.8 多言語管理（`LocalizationService`）
- **言語別キー定義ファイル**: 全翻訳キーおよび日・英・中の文言・プレースホルダー（`{0}`, `{1}` 等）の完全な定義は、別ファイル **`localization_keys.md`** を参照すること。
- **言語切替・API仕様**: `ja` / `en` / `zh` の 3 言語をサポートし、`Get(key)` および `Format(key, args)` を提供する。言語切替時は内部キャッシュと UI バインディングを即時更新し、`settings.json` の `Language` に保存する。
- **移植時の汎用化設計**: UI フレームワーク固有の `ResourceDictionary` 差し替えに依存せず、`INotifyPropertyChanged`（インデクサ `this[key]`）または `LanguageChanged` イベント経由で各 UI フレームワークへバインドする構造が推奨される。
- **固定ログ文言**: 一部の診断ログ（`[Cookie] …`、`[事前解析] …`、`DL時間：`、`[自動監視]`、`[SSH]`、`[ルールセット]` 等）や `RulesetDialog` 内の一部の初期/集計ラベル（`全て {0}` / `RuleSet {0}` / `個別ルール {0}` / `選択: ...` 等）はローカライズ対象外で日本語固定となっている。
- **キー一覧同期**: `LocalizationService.Entries` 全458キーを `localization_keys.md` へ同期済み（旧10キー廃止・新規48キー追記）。

---

## §2. 外部プロセス制御（mihomo）・購読取得・ルーターAPI連携

**この章のゴール**: `mihomo.exe` のダウンロード・起動・ノード切替、サブスクリプション YAML の取得・キャッシュ、ルーター REST API（グループ切替・接続監視/切断）を実装する。

### 2.1 mihomo 自動取得・更新 (`ToolDownloadService`)
- 最新取得: `GET https://api.github.com/repos/MetaCubeX/mihomo/releases/latest`（UA `MC2CheckerGui/1.0`、タイムアウト12秒、認証なし）。使用フィールド: `tag_name`, `published_at`, `assets[].name`, `assets[].browser_download_url`。
- アセット選択: 名前に `windows` と `amd64` を含み、`compatible` を含まず、`.zip` で終わる最初の1件。無ければ例外「asset not found」。
- DL: タイムアウト3分、`ResponseHeadersRead`、64KiBバッファで `tools\{AssetName}` へ保存 → `tools\_mihomo_extract` へ展開(上書き) → 配下を再帰検索し**最初の `*.exe`** を `tools\mihomo.exe` へ上書きコピー → 更新日時を `published_at` に設定 → `tools_meta.json` 保存 → 展開フォルダとZIP削除。**ハッシュ/署名検証なし。**
- 進捗: UI更新間隔毎に（現在速度, 総MB, 経過秒）を通知。総サイズ不明のため%表示なし。表示 `{≥1MB/s: F2 MB/s, 未満: F1 KB/s} ({mb:F1} MB / {elapsed:F1}s)`。
- パス解決: 設定値(環境変数展開)→exe相対→`tools\mihomo.exe`→null。
- 新版判定: ローカルexeなし/最新不明→false。メタの Version があれば先頭 `v/V` を除いた文字列が**不一致なら新版**（大小比較ではない）。Versionなしなら `published_at > exeの更新日時+5分`。
- UI: 起動時に自動確認（失敗は無視）。更新ボタン: 実行中mihomo停止→DL→（アクティブプロファイルあれば）再ロード。DL中は停止ボタン有効。

### 2.2 ローカルプロキシ制御（`LocalMihomoService` / mihomo 組み込み方式）
**方式**: 外部プロセス `mihomo.exe` を起動し、全測定トラフィックは**ローカルの HTTP/SOCKS 混在(mixed)ポート**経由で流す。ノード切替は mihomo の REST API で行う。

起動手順 (`StartAndFetchNodesAsync`):
1. 既存インスタンスを停止。**同一実行パスの**既存 mihomo プロセスのみ Kill（他の Clash Verge 等は終了させない）。50ms待機。
2. セッションシークレット = `Guid.NewGuid().ToString("N")`。作業dir = `{mihomo.exeのdir}\runtime_cache`。
3. `sub_nodes.yaml`（購読バイト列そのまま）と `config.yaml` を書込（UTF-8 BOMなし）。
4. `mihomo.exe -d "{workDir}" -f "{configFile}"`（非表示、stdout/stderr を直近20行のキューに保持）。
5. `GET http://127.0.0.1:19090/proxies/TEST_GROUP` を50ms間隔でポーリング（Bearer認証、1リクエスト5秒/接続3秒）。成功したら `all[]` を返す。プロセス早期終了なら例外（終了コード＋直近ログ）、全体タイムアウト(10秒)で `TimeoutException`（最後のエラー＋mihomoログ付き）。失敗時は mihomo 停止。

**生成 config.yaml**（`MeasureIpMode` が `IPV6`/`DUAL` なら `enableIpv6=true`、`ip-version` は `dual`、他は `ipv4`）:
```yaml
mixed-port: 17890
allow-lan: false
bind-address: 127.0.0.1
mode: rule
log-level: silent
ipv6: {true|false}
dns:
  enable: true
  enhanced-mode: redir-host
  ipv6: {true|false}
  nameserver:
    - [https://1.1.1.1/dns-query](https://1.1.1.1/dns-query)
    - [https://dns.google/dns-query](https://dns.google/dns-query)
external-controller: 127.0.0.1:19090
secret: "{セッションシークレット}"
listeners:            # w = 0..47 (48本)
  - name: in_{w}
    type: mixed
    port: {17890 + 1 + w}
    listen: 127.0.0.1
proxy-providers:
  sub:
    type: file
    path: ./sub_nodes.yaml
    override:
      ip-version: {dual|ipv4}
proxy-groups:
  - name: "TEST_GROUP"          # type: select, use: [sub]
  - name: "TEST_GROUP_{w}"      # w = 0..47, type: select, use: [sub]
rules:
  - IN-NAME,in_{w},TEST_GROUP_{w}   # w = 0..47
  - MATCH,TEST_GROUP
```
**ルーティングの意味**:
- 17890 (`TEST_GROUP`): 直列計測用（速度系）。ノード切替は `PUT /proxies/TEST_GROUP`。
- 17891〜17938 (`in_{w}` → `TEST_GROUP_{w}`): 並列計測用の**ワーカー専用ポート**。スロット w は固有のセレクタグループに紐づくため、ノードを同時に別々に切替えられる。
- API: `http://127.0.0.1:19090`、`Authorization: Bearer {secret}`。

**ノード切替** `SwitchNodeAsync`: `PUT /proxies/{Uri.EscapeDataString(group)}` Body `{"name":"<node>"}` → 成功(2xx)なら true。切替後に 30〜50ms 待機してから計測開始。

**計測用 HttpClient** `CreateProxyHttpClient(timeoutSec, port=17890)`:
- Proxy=`http://127.0.0.1:{port}`、リダイレクト最大8、接続タイムアウト3秒、`PooledConnectionLifetime=0`（接続再利用しない）、`Connection: close`、自動解凍(GZip/Deflate/Brotli)。
- `User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36`、`Accept-Language: en-US,en;q=0.9`。
- `Timeout = timeoutSec`。

**Telegram のみ別方式**: HTTPではなく生TCPで `127.0.0.1:17890` に接続し、**SOCKS5** を試し、失敗時は **HTTP CONNECT** にフォールバック（§3.4.5）。

### 2.3 サブスクリプション取得・YAML処理（`SubscriptionService`）
**重要な前提**:
**アプリ本体はYAMLをパースせず、プロトコル個別のパラメータ解析も実装していない。** 購読YAML(Clash形式)は**そのまま mihomo の proxy-provider(file) に渡し**、ノード名一覧は mihomo の REST API から取得する。したがってプロトコル（Shadowsocks, VMess, VLESS, Trojan, Hysteria2, TUIC, WireGuard 等）の必須/任意パラメータ検証・不正ノードスキップは **mihomo が行う（アプリ側コードには存在しない）**。
**【未実装/未確認】** 独自YAMLパーサー、`vmess://` 等のURIスキームパーサー、Base64購読の復号は存在しない。移植版が mihomo を使い続けるなら新規実装不要。

**購読ダウンロード (`DownloadSubscriptionAsync`)**:
- `GET {url}`、`User-Agent: clash-verge/v1.7.7`、プロキシ不使用、リダイレクト追従、自動解凍(全方式)、接続タイムアウト10秒・全体25秒。`EnsureSuccessStatusCode`（非2xxは例外）。
- 本文(byte[])をそのまま保持。
- ヘッダ `subscription-userinfo` を正規表現 `(upload|download|total|expire)\s*=\s*(\d+)`（大小無視）で解析 → UploadBytes/DownloadBytes/TotalBytes/ExpireUnix。
- プロファイル名の決定順:
  1. ヘッダ `profile-title`（`base64:` 接頭辞なら Base64→UTF-8復号、失敗時は無視して次へ）
  2. `Content-Disposition` の `filename*=UTF-8''...`（RFC5987）→ `filename=...`。URLデコードし拡張子を除去。
  3. 本文先頭4096バイトの `proxy-groups:` 以降の最初の `- name:` の値（引用符除去）
  4. 取得できなければ null（既存名を維持）
- 成功時: YAMLを `yaml\sub_{hex}.yaml` にキャッシュ、プロファイルの使用量・名前・LastUpdated を更新、保存。
- 失敗時: ステータス「読込エラー」＋ログ＋エラーダイアログ（アクティブ化時は mihomo 停止）。

**ノード一覧の取得と除外**:
1. `mihomo.StartAndFetchNodesAsync(path, yamlBytes, 10秒)` → `GET /proxies/TEST_GROUP` の `all[]` の文字列をそのまま候補とする（§2.2）。
2. **情報ノード除外**（正規表現、大小無視）: `剩余流量|距离下次|套餐到期|二倍计费|正常计费区|不显示节点|官网|重置|到期|余额|公告|通知|网址|群组|👇|👆|👉|👈|✈️|✈|📢|⚠|🔥|💡|❗|❓|📌|-{5,}|bgp\.bet`。
3. ログに「候補数-除外数」と除外数を出力。

### 2.4 ルーターAPI連携（`RouterApiService`）
共通: 共有 `HttpClient`（`UseProxy = false`）、HTTP タイムアウト5秒（接続3秒）。Secret が空でなければ `Authorization: Bearer {secret}`。

- **グループ取得** `GET {base}/proxies`: `proxies` 内で `type ∈ {Selector, URLTest, Fallback, LoadBalance}` のみ採用。取得: `type`, `now`, `all[]`。`all` からは情報ノード正規表現(§2.3)に一致するもの・空文字を除外。DIRECT/REJECT/GLOBAL は除外。
- **既定表示グループ**: `["Manual","YouTube","Google","AI","GitHub","Chat","Twitter(X)"]`。ユーザー定義(`RouterGroupNames`)があればそれを優先。順に `IsGroupMatch` で最初に一致したものを重複なく採用。
- `IsGroupMatch(name,target)`: 大文字小文字無視で完全一致、または `name` が `" "+target` で終わる（`📹 YouTube` ⇔ `YouTube`）。
- **ノード切替** `PUT {base}/proxies/{Uri.EscapeDataString(group)}` Body `{"name":"<node>"}`（`application/json`）。
- **割当** `AssignNodeAsync`: `GET /proxies/{group}`（401/404は即返却）→ `all` から最適ノード解決（①完全一致 ②末尾の ` [..]` 接尾辞除去して一致 ③`raw+" "` 前方一致/`" "+raw` 後方一致の最短 ④部分一致の最短 ⑤raw）→ PUT。401/400はエラー結果を返す。成功時、グループが `Manual` なら、`Main Proxy` グループの現在値が当該グループでなければ PUT で切替（失敗は無視）。
  - UI側エラー: 行未選択、URL空、401(認証)、404(グループなし)、400(ノードなし。グループ内ノード先頭5件を例示)、その他は接続エラーダイアログ。サブ行選択時は同Indexの親行のノード名を使用。
- **接続切断** `CloseGroupConnectionsAsync`: `GET /connections` の `connections[]` のうち `chains[]` のいずれかがグループ名と `IsGroupMatch`（双方向）、または（グループが `Manual` の時）`Main Proxy` に一致するものの `id` を収集し、並列度8で `DELETE /connections/{id}`。成功件数>0 ならステータスに追記。
- **テスト用退避と UI 同期**: 測定開始時、ルーターURLが設定されていれば、保護対象グループ **`Final`** と **`Manual`** の両方を対象に現在ノードを取得し、DIRECT でなければ PUT で `DIRECT` に切替（両方確認後 300ms 待機）し、`SyncRouterGroupCurrentNode(group, "DIRECT")` で右ペインのグループ一覧表示を即時同期する（`_isLoadingRouterGroups = true` で `SelectionChanged` 再発火を抑止）。テスト実行中に右クリック割当やコンボボックス変更で保護対象グループ（`Main Proxy` 経由の `Manual` 含む）が操作された場合は即時変更せず DIRECT を維持したまま終了後切替先（`_deferredTestGroupRestoreNodes` / `_deferredTestGroupReassigned`）を差し替える。測定終了(finally)で元のノードまたは差し替え先ノードへ復元・切替（`RestoreGroupNodeAsync`、元が空/DIRECTなら何もしない。差し替え時は `ensureMasterUsesManual: true` ＋ `CloseGroupConnectionsAsync` も実行）し、同じく `SyncRouterGroupCurrentNode` で表示を復元する。切替失敗は警告ログのみで続行。
- **Mihomo Connections API（コネクションタブ用）**:
  - `GET {baseUrl}/connections`: アクティブ接続一覧（`connections[]`）、全体累計転送量（`downloadTotal`, `uploadTotal`）、メモリ使用量（`memory`）を `ConnectionsResponse` として取得する。
  - `DELETE {baseUrl}/connections/{id}`: 指定 ID の接続を切断する（`Uri.EscapeDataString(id)`）。
  - `DELETE {baseUrl}/connections`: すべてのアクティブ接続を一括切断する。
- **Mihomo Rules / RuleProviders API（ルールセットダイアログ用）**:
  - `GET {baseUrl}/rules` ＋ `GET {baseUrl}/providers/rules`（`FetchRulesWithProvidersAsync`）: ルール一覧とルールプロバイダ詳細を並列取得し `RouterRuleEntryViewModel` リストを組み立てる。
  - `PATCH {baseUrl}/rules/disable`（`SetRulesDisabledAsync`）: `{ "<apiIndex>": true|false, ... }` でルールの有効/無効を一括切替（再起動不要）。404/405 時は非対応エラー。
  - `PUT {baseUrl}/providers/rules/{name}`（`ReloadRuleProviderAsync`）: ローカルファイル型ルールセットをメモリへ即時再読込。
  - `PUT {baseUrl}/configs?force=true`（`HotReloadConfigAsync`）: `{"path": "<remoteConfigPath>"}` で実行中 YAML 設定をホットリロード。

### 2.5 ルーター SSH 連携・`.mrs` 逆変換（`RouterSshService` / `MrsConverterService`）
- **SSH 連携 (`RouterSshService`)**: Windows 標準 `ssh.exe` ＋一時 AskPass スクリプトによる自動パスワード応答、Base64 エンコード済みシェルスクリプト実行を使用。既定資格情報: `DefaultSshUser = "hide"` / `DefaultSshPassword = "admin@1234"`。既定対象パス: `/koolshare/merlinclash/yaml_bak/MMU_Airports.yaml`。
  - `OpenRemoteFileInDefaultEditorAsync`: SSH で対象 YAML を `tools\remote_edit\` へ取得しシステム既定エディタで開く。`FileSystemWatcher` ＋ SHA-256 ハッシュ比較で保存を検知し自動アップロード同期。
  - `ResolveRuleProviderRemotePathAsync` / `ReadRemoteTextFileAsync` / `ReadRemoteBinaryFileAsync` / `WriteRemoteTextFileAsync`: ルールプロバイダの実ファイルパス解決・読み書き。
  - `RestartMagicCatling2Async`: ルーター上の Magic Catling 2 を再起動。
- **`.mrs` 逆変換 (`MrsConverterService`)**: `ConvertMrsToEntriesAsync` により一時 `.mrs` ファイルをローカルの `mihomo.exe convert-ruleset <domain|ipcidr> mrs <in> <out>`（タイムアウト 30 秒）でテキスト形式へ逆変換し、空行・`#` コメント行を除外したルール行一覧を返す。behavior 未指定時は `domain` → `ipcidr` の順に試行。

---

## §3. 計測エンジン・ネットワーク通信ロジック

**この章のゴール**: 判定系4モード（並列）および速度系7モード（直列）の全計測ロジックと、YouTube Cookie・Telegram MTProto 処理を実装する。

### 3.1 共通制御・一時停止ゲート
- **`AsyncPauseGate`**: `Pause()` で未完了 `TaskCompletionSource` を作成、`Resume()` で完了、`WaitAsync(ct)` は完了済なら即 return、未完了なら待機（`ct` 対応）。各ノード処理の前に `await gate.WaitAsync(ct)`。Esc 押下時に `Pause`、ダイアログ後に必ず `Resume`。
- **測定中の行表示**: 速度系の測定中は1秒周期(`PeriodicTimer`)で `Detail` を `"{基本文言} ({経過秒}s)"` 形式に更新。ノードが完了(`nodeRunActive=0`)した後は更新しない。

### 3.2 Exit IP / 国コード / 実アクセス先IP
**(a) ノード出口国コード** `LookupNodeExitCountryAsync(client)`:
- 1リクエストのタイムアウト = `clamp(MeasureTimeoutMs, 1500, 3500)` ms。
- `GET http://1.1.1.1/cdn-cgi/trace`（IPV6は `http://[2606:4700:4700::1111]/cdn-cgi/trace`）。
- レスポンステキストの `loc=XX` 行を抽出。大文字化し、長さ2〜3・全てA-Z・`XX`/`T1`でない場合のみ有効、他は `"-"`。
- 順序: `IPV6`=v6のみ。`IPV4`=v4のみ。`DUAL`=v4→（`-`なら）v6。
- 失敗は `"-"`（例外は握りつぶす。ただしキャンセルは伝播）。
- 注: JSON APIは使用していない。出口IPアドレス自体は取得・表示しない。

**(b) 実アクセス先IPの解決（DoH, プロキシ経由）** `ResolveHostIpsViaProxyAsync(client, host, nodeName)`:
- host が `-`/空→`("-","-")`。`[v6]` 形式や `host:port` からホスト部のみ抽出。IPリテラルならそのまま返す。
- IPモード: `needV4 = mode != IPV6`、`needV6 = mode != IPV4`。
- キャッシュ: キー `"{nodeName}|{ipMode}|{host}"`、有効5分、最大2048件（超過で全クリア）。いずれかのIPが取得できたときだけ保存。
- 各レコードタイプのDoH（A=type 1 / AAAA=type 28）を並列実行。タイムアウト `clamp(MeasureTimeoutMs,1500,4000)` ms（エンドポイント毎）。
- エンドポイント順: `https://1.1.1.1/dns-query?name={host}&type={A|AAAA}` → `https://8.8.8.8/dns-query?...`。`Accept: application/dns-json`。非2xx/例外なら次へ。
- JSON `Answer[]` のうち `type==期待値` の `data` をIPパースし、型に合致する最初の1つを採用。なければ `"-"`。

**(c) 実際に接続したIPの検出** `DetectTestedIpInfoAsync(apiClient, apiPort, nodeName, ct, isDead, proxyClient, expectedHost)`:
1. `isDead` なら `("-","-","-")`。
2. `GET http://127.0.0.1:19090/connections` の `connections[]` を**末尾から**走査。`chains[]` のいずれかが `nodeName` と完全一致(Ordinal)する接続のみ対象。
3. `metadata.host`（IPリテラルなら空扱い）、`metadata.destinationIP` を取得。host/destIP が補助ホスト集合 `{api4.ipify.org, api6.ipify.org, api.ipify.org, ip-api.com, ipwho.is, 1.1.1.1, 8.8.8.8, 2606:4700:4700::1111}` に含まれる接続は除外。
4. `expectedHost` 指定時: host が一致しない接続は、まだ `foundHost` 未設定ならフォールバック候補として保持してスキップ。一致したら採用してbreak。`expectedHost` なしなら最初に host or destIP を持つ接続を採用。
5. `foundDestIp` が有効IPなら `(IPv4|IPv6, ip, host)` を返す。
6. 無ければ DoH解決（`proxyClient` 指定時）。優先: `IPV6`ならv6、次にv4、次にv6。
7. すべて失敗なら `(IPモードがIPV6ならIPv6、他IPv4, "-", host)`。

### 3.3 判定系モード（並列実行: Ping / YouTube Region / Gemini / Antigravity）
共通: タイムアウト = `max(500ms, MeasureTimeoutMs)`（リンクCTSで`CancelAfter`）。ユーザーキャンセルは伝播、その他例外は `DEAD`（詳細「接続タイムアウト」）。ダウンロード総量 `TotalMb = round(bytes/1048576, 2)`。

**(1) `PING_204`** (`CheckGstaticPingEndpointAsync`):
- URL既定 `http://www.gstatic.com/generate_204`（不正URLも既定に置換）。
1. DoHで host の v4/v6 を解決。
2. 各IP（IPモードで要求されたもののみ）へ HTTP GET: `http`スキームなら URL のホストをIPリテラルに置換（v6は`[]`）、`Host` ヘッダは元ホスト(+非既定ポート)。`ResponseHeadersRead`。成功条件=ステータス 200〜399。レイテンシ=`Stopwatch`でヘッダ受信までのms。通信量は固定 `0.001` MB。
3. 両方失敗かつ DoH結果も両方 `-` の場合のみ、元URLへの直接GETでフォールバック（成功なら v6のみ要求時は v6列、他は v4列に `ms` を設定し `Host` のみ表示、IPは`-`）。
4. 出力: `IPV4`: 成功→OK(v4のms) / 失敗→DEAD。`IPV6`: 同様。`DUAL`: 両方成功→OK(両ms)、片方→OK(その片方)、なし→DEAD。
5. 判定がOKのときのみ、さらに§3.2(a)で地域コードを取得。
- 詳細文言: `IPv4: {ms:F0}ms` / デュアル文言（リソースキー `Detail_DualOkFmt` 等）。

**(2) `YT_REGION`** (`CheckYouTubeRegionAsync`) — 既定URL `https://music.youtube.com/`:
1. `GET url`（リダイレクト追従）。HTTPコード、最終URL、本文UTF-8を取得。レイテンシ=ヘッダ〜到達までms。
2. gl コード抽出: 正規表現1 `"INNERTUBE_CONTEXT_GL"\s*:\s*"([A-Z]{2})"`、なければ2 `"gl"\s*:\s*"([A-Z]{2})"`。無ければ「不明」(ローカライズ文字列)。
3. **CN判定**（いずれか）: `gl == "CN"` / 本文に `not available in your area` / `not available in your country` / `YouTube Music is not available`（大小無視）/ 最終URLに `unsupported` / HTTP 403。→ ステータス `CN`。
4. `gl`が判明 ∧ HTTP 200 → `OK`。
5. それ以外 → `CN`（「制限/判定不能」詳細）。
6. 例外/タイムアウト → `DEAD`。
- **Premium判定は実装されていない。**【未実装】

**(3) `GEMINI`** (`CheckGeminiUnlockAsync`) — 既定URL `https://gemini.google.com/`:
1. GET。国コード抽出: `,2,1,200,"([A-Z]{2,3})"` → なければ `"countryCode"\s*:\s*"([A-Z]{2,3})"`。
2. 最終URLに `consent.google.com` → `OK`（同意画面は解禁扱い）。
3. **ブロック判定**: 国コードが未対応集合 `{CN,CHN,RU,RUS,BY,BLR,KP,PRK,IR,IRN,SY,SYR,CU,CUB}` に含まれる / 最終URLに `unsupported` or `google.com/gemini/faq` / 本文に `Gemini isn't currently supported`・`isn't available in your country`・`not available in your country` / HTTP 403 → `NG`。
4. HTTP 200 ∧ 国コード判明 → `OK`。それ以外 → `NG`（判定不能）。例外 → `DEAD`。

**(4) `ANTIGRAVITY`** (`CheckAntigravityUnlockAsync`) — 既定URL `https://antigravity.google/`:
- 3リクエストを並列: ①指定URL(GET本文) ②`GET https://daily-cloudcode-pa.googleapis.com/`（`ResponseHeadersRead`、403時のみ本文取得）③`GET https://gemini.google.com/`（国コード取得用）。通信量=①+③。
- ①が到達不可→`DEAD`。
- 国コードは③の本文から Gemini と同じ正規表現で抽出。
- **ブロック判定**: 国コードが未対応集合 / ②が403かつ本文に `UNSUPPORTED_LOCATION` / ①の最終URLに`unsupported` / ①の本文に `not available in your country`・`not currently available in your location` / ①がHTTP 403 → `NG`。
- ②が到達不可 → `NG`。①が200〜399 ∧ 国コード判明 → `OK`。①が200〜399 ∧ ③最終URLが `consent.google.com` → `OK`。それ以外 → `NG`。

**判定系の結果行の組立** (YT_REGION/GEMINI/ANTIGRAVITY): 判定ステータスとは別に対象ホストをDoH解決して並列実行（`Task.WhenAll`）。`DEAD`でなければ IP/Host を設定。DoHで両方`-`の場合はIPモードに応じ v4/v6 の Host のみ設定。レイテンシ = プローブのms（IP値がある列にのみ設定、`round(…,0)`）。`RegionCode` は判定の国コード(`gl`/国)。
- 集計: OK / (CN+NG) / DEAD を数えてタブSummaryに表示。

### 3.4 速度系モード（直列実行：ノード順に1つずつ）
共通: `checkClient` (タイムアウト=MeasureTimeoutMs) と `speedClient` (タイムアウト=14秒、`DirectMaxTimeSeconds(12)+2`) を使用。直列用ポート17890、ノードは `TEST_GROUP` に切替。各ノードの前に PauseGate 待機。ノード切替失敗→ログのみで次のノードへ。
結果行は測定開始時に追加（Status=測定中）。出口国コードを並行取得し、`RegionCode` が `-` の間に適用。

速度単位は **MB/s = バイト数 / 1048576 / 秒**（Mbps ではない）。表示は小数2桁。

#### 3.4.1 HTTPバースト計測 (`HttpBurstMeasurer`) — Google / Twitter画像・動画
引数: `urls[]`, `targetMaxBytes`, `maxSampleSec`, `warmupSec`, `hardTimeoutSec`, `minValidBytes`, `monitorIntervalMs(=UI更新間隔)`, `perStreamRangeBytes`。
1. `urls` の要素ごとに**並列ストリーム**で `GET`（`ResponseHeadersRead`）。`perStreamRangeBytes>0` なら `Range: bytes=0-{N-1}`。非2xxなら最初のエラーコードを記録して終了。
2. 最初に応答したストリームの時刻を `dlStart` とし、TTFB=`round(経過ms,0)`（開始〜ヘッダ受信）。同時に実IP検出(§3.2c)を非同期開始。
3. 各ストリームは 64KiB バッファ(ArrayPool)で読み込み、全ストリーム合計を `totalBytes`、`elapsed<=warmupSec` の間の分を `warmupBytes` に加算。
4. 終了条件: `elapsed >= maxSampleSec` または `totalBytes >= targetMaxBytes` で全体キャンセル。`hardTimeoutSec` でも打ち切り。
5. モニタ（`monitorIntervalMs`毎）: 区間(dt≥0.05s)の `(Δbytes/1048576)/dt` をサンプルとし最大値を `peak` に保持。進捗通知: `curSec>0.05` かつ `curBytes>0` で `curAvg = (curSec > warmup+0.12 ∧ curBytes>warmupBytes) ? (curBytes−warmupBytes)/1048576/(curSec−warmup) : curBytes/1048576/curSec`、`peak=max(peak, curAvg)`、`totalMb=round(curBytes/1048576,2)`。
6. 最終: `finalBytes > minValidBytes` ∧ 開始済みなら成功。`dlSec=max(経過,0.05)`、`avgMbs`は上式と同じ（ウォームアップ除外）、`peakOut=round(max(peak,avg),2)`、`totalMb=round(finalBytes/1048576,2)`。失敗時は最後のHTTPエラーコードを返す。

#### 3.4.2 モード別パラメータ
| モード | 接続先 | 方式 | 上限/制限 |
|---|---|---|---|
| `GOOGLE_SPEED` | URLが空 or `https://www.google.com` → `https://dl.google.com/chrome/install/ChromeStandaloneSetup64.exe`、他は指定URL | バースト: 同URL×**3並列** | targetMax 10MiB / maxSample 3.0s / warmup 0.45s / hardTimeout 8s / minValid 65536B / Range 各4MiB |
| `TWITTER` | ①サイト `GET https://x.com/robots.txt`（本文を4KBバッファで全読み）②画像3URL ③動画3URL | 3段階を順次 | ②targetMax 4MiB/maxSample 1.3s/warmup 0.25s/hard 3.5s/minValid 1024B/Range 各2MiB ③targetMax 6MiB/1.5s/0.30s/3.5s/1024B/Range 各3MiB |
| `GITHUB` | 入力URL（既定 `https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe`）。`github.com/` を含むURLは先に `HEAD` でリダイレクト先を解決（失敗は無視） | 直接DL（§3.4.3） | maxBytes 5MiB |
| `CLOUDFLARE` | 入力URL（既定 `https://speed.cloudflare.com/__down?bytes=5000000`） | 直接DL | maxBytes 3MiB |
| `CUSTOM_URL` | 入力URL | 直接DL | maxBytes は Cloudflare と同じ 3MiB（コード上 `GITHUB` 以外は `CloudflareMaxBytes`） |
| `YT_SPEED` | 入力URL（既定 `https://www.youtube.com/watch?v=gd6l71tK6PY`） | §3.4.4 | |
| `TELEGRAM` | 入力URL（既定 `https://t.me/DC_Speed_Test/68`） | §3.4.5 | |

Twitter 画像URL: `https://pbs.twimg.com/media/HW8EzXvbsAI8r_o?format=png&name=4096x4096`、`.../HW8EzXrbsAcohRR?...`、`.../HYfzftub0AAtzUC?...`。
Twitter 動画URL: `https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/45000/48000/3840x2160/MosYI3ZbZzfdOyTd.m4s`、`.../48000/51000/3840x2160/ovdSqTKEC_68V5TT.m4s`、`.../24000/27000/3840x2160/OpsmOIAcdAVOsgZq.m4s`。入力URLに `video.twimg.com` を含む場合は動画段のみそのURL×3を使用。

**Twitterサイト段** (`MeasureTwitterSiteAsync`): タイムアウト=max(500,MeasureTimeoutMs)。`x.com` のDoHを並行。`GET https://x.com/robots.txt`、`TTFB=round(ヘッダまで ms)`。HTTP<200 or ≥400 → NG。本文を全読みし `avgMbs=(bytes/1048576)/max(dlSec,0.01)`（peak=avg）、IPは v4優先で採用。
**Twitter行構成**: サイト行(SubOrder=0)・画像行(1)・動画行(2)の3行（画像/動画行の名前は固定ラベル、待機中から開始）。ノード名に倍率が含まれる場合、サブ行に `TrafficMultiplierOverride` を設定。ノード全体の成否 = 3段のいずれかがOKなら成功。進捗に応じて前段を `OK`、次段を `測定中` に遷移。

#### 3.4.3 直接ダウンロード (`MeasureDirectDownloadAsync`)
1. `GET url` に `Range: bytes=0-{maxBytes-1}`。TTFB待機は `max(500, MeasureTimeoutMs)` ms。ステータスが 200/206 以外なら失敗 `HTTP {code}`。
2. ヘッダ受信後 `dlCts.CancelAfter(12s)`。`latencySec = ヘッダまで秒`、最終ホスト=リダイレクト後のURIホスト。実IP検出(§3.2c)を開始。
3. 64KiBずつ読み、`totalBytes < maxBytes` の間継続。0.2秒以上経過毎に区間速度 `sample = Δbytes/dt/1048576` で peak 更新し、UI更新間隔毎に進捗通知。
4. 成功条件 `totalBytes > 102400` ∧ 開始済み。`dlSec=max(経過,0.05)`、`avg=round(totalBytes/dlSec/1048576,2)`、`peak=round(max(peak,avg),2)`、`totalMb=round(totalBytes/1048576,1)`、`latency=round(latencySec,3)`、`dl=round(dlSec,2)`。
5. 失敗時詳細: 「ダウンロードタイムアウト」(`Detail_DirectTimeout`)。
- 結果行: OK 時 `Detail = "[{ipver}] TTFB {latency:F2}s / DL {dl:F2}s"`（倍率≠1 なら通信量を括弧追記）。DEAD 時 `Detail=エラー文`、速度/通信量は null。

#### 3.4.4 YouTube 速度 (`YT_SPEED`)
**事前解析**（測定開始前、最大 `min(3,ノード数)` ノード試行）:
- `TEST_GROUP` を試行ノードに切替→`ResolveYouTubeStreamUrlAsync`（YoutubeExplode）。成功すれば `resolvedYtStreamUrl` を得て**全ノードで直接HTTP計測**（§3.4.3、maxBytes=35MiB）に使用。失敗なら次ノード。ただしエラーに `Requested format is not available` を含めば打ち切り。
- ストリーム選択 (`SelectBestSpeedTestStream`): ①映像のみ(video-only)で `MaxHeight<=1080` のうちビットレート最大 ②なければ muxed のうちビットレート最大 ③なければ全ストリームのビットレート最大。URLに `.m3u8` を含む場合は失敗（「HLS形式のため個別計測へ切替」）。
- マニフェスト取得タイムアウト `max(6000, MeasureTimeoutMs)` ms。動画ID不正→失敗。

**ノード毎の計測**:
1. 直リンクがあれば §3.4.3 で測定（`StartupSec = latencySec`、Detail=`"[IPver] {通信量} (Direct) DL時間：{秒:F1} s"`）。成功ならそのノードは完了。
2. 失敗（または直リンクなし）→ `MeasureYouTubeBurstAsync`:
   - ローカルプロキシ(17890)＋`SocketsHttpHandler`（`UseCookies=false`、証明書検証**無効**(常に許可)、HttpClientタイムアウト無限）で YoutubeExplode クライアントを作成。
   - マニフェスト取得（同上タイムアウト）→ストリーム選択→ `GetAsync(streamInfo)` で開始。最初の読込のタイムアウト `max(3000, MeasureTimeoutMs)` ms。0バイトなら失敗「受信データ不足」。
   - 初回受信時刻 `StartupSec = round(開始〜最初のバイト 秒, 2)`。以降 64KiB 読み込み。最大 `YtMaxDurationSeconds(5.0)` 秒 または `YtTargetMaxBytes(35MiB)` で終了（DLトークンは+2秒の余裕）。0.2秒毎に区間速度でpeak更新、UI更新間隔毎に進捗。
   - 成功条件: `totalBytes>=10240` ∧ `finalSec>0.05`。`avg = (totalBytes/1048576)/finalSec`、`peak=max(measuredPeak, avg)`、`totalMb=totalBytes/1048576`。
   - 失敗時の理由: 取得エラー文 / タイムアウト `(ms / 最終段階)` / 受信データ不足 `(NB / 最終段階)`。
3. 実IPは測定中に最大3回まで `/connections` から検出（未検出なら終了後に再検出）。

**Bot判定時のCookieフォールバック** (`ExecuteWithYtCookieFallbackAsync`): まずCookieなしで実行。失敗かつエラー文に `not a bot` / `Sign in` / `LOGIN_REQUIRED` / `403` / `Forbidden` / `unplayable` を含む場合のみ以下を順に実施（成功か Bot以外のエラーで終了）:
 1. `tools\youtube_cookies.txt`（または exe直下）が無ければバックアップから復元→あれば**Cookie付きで再試行**。
 2. なお失敗かつバックアップが現行と異なれば、バックアップで置換して再試行。
 3. なお失敗なら `refreshCookiesAsync`（§3.6）→ Cookie更新できれば再試行。**Cookie更新は1測定セッションにつき最大1回**。

#### 3.4.5 Telegram 速度 — 「DC1〜DC5」について（重要）
**【確認結果】** 実装は DC1〜DC5 を個別に狙い撃ちするテストではない。**指定された1つの `t.me/{channel}/{msgId}` のメディア（既定 `https://t.me/DC_Speed_Test/68`）を1ノードにつき1回ダウンロード**し、そのメディアが置かれているDC（`doc.dc_id`/`photo.dc_id`）と接続先IPからDC番号(1〜5)を**推定して表示**する。TDLib は使用せず、**MTProto（WTelegramClient）**。DC1〜DC5 の接続先ホスト名/固定IPリストをアプリが保持して接続しているわけではなく、WTelegramClient が決めた接続先IPを後からDC番号に変換している。
- `DC_Speed_Test` チャンネルの各DC用メッセージURLを切り替える仕組み（DCごとのURL一覧）は **【未実装】**。ユーザーがURL欄に各DC用メッセージURLを入力する運用。

**前提設定**: `tools\tg_config.json`（ApiId/ApiHash/Phone。いずれか空なら未設定扱い）。未設定なら設定ダイアログを出し、キャンセルで測定中止。セッションは `tools\tg_session.dat`。
**認証** (`EnsureAuthorizedAsync`): 最初の対象ノードに切替後に実行。`client.Login(phone)` を繰り返し、要求されたステップ（`verification_code`/`password`(2FA)/`name`/`email`/`email_verification_code`）ごとにUIダイアログで入力を取得（入力空はキャンセル扱い）。各ステップのタイムアウト `max(30000, MeasureTimeoutMs)` ms。未対応ステップは例外。

**クライアント設定**: `device_model=Desktop`, `application_version=1.0`, `system_lang_code=en`, `lang_code=en`, `MaxAutoReconnects=2`, `FilePartSize=512KiB`。
**ソケット接続方式** (`TcpHandler` を差し替え): WTelegram が接続しようとする `host:port` を、ローカルmihomo `127.0.0.1:17890` 経由で確立する。
- `IPV6` モードで宛先が IPv4 なら、推定DCに対応する固定IPv6へ置換: DC1 `2001:b28:f23d:f001::a` / DC2 `2001:67c:4e8:f002::a` / DC3 `2001:b28:f23d:f003::a` / DC4 `2001:67c:4e8:f004::a` / DC5 `2001:b28:f23f:f005::a`。失敗時は元の宛先で再試行。
- **SOCKS5**（認証なし）を先に試行: `05 01 00`→応答`05 00`、`CONNECT`(IPv4=0x01/IPv6=0x04/ドメイン=0x03, RFC1928)→応答`05 00`。接続タイムアウト `max(3000, MeasureTimeoutMs)` ms。
- 失敗時（キャンセル以外）**HTTP CONNECT** にフォールバック: `CONNECT {host:port} HTTP/1.1\r\nHost: ...\r\nProxy-Connection: Keep-Alive\r\n\r\n`、応答ヘッダを `\r\n\r\n` まで1バイトずつ読み、ステータス行に ` 200` を含めば成功。
- TCP NoDelay=true。

**計測手順** (`MeasureMediaAsync`):
1. URL を正規表現 `t\.me/([A-Za-z0-9_]+)/(\d+)` で解析。不正→「URL不正」。
2. ログイン確認（`Login`）→ここまでの経過 `latencySec = round(秒,2)`（＝接続レイテンシ。`LatencyMs = round(latencySec×1000)`）。タイムアウト `max(5000, MeasureTimeoutMs)`。
3. `Contacts_ResolveUsername(channel)`（Channelでなければ失敗「メディアなし」）→ `Channels_GetMessages(channel, msgId)`（指定ID優先、なければ先頭のMessage）→ メディア抽出（Document または Photo。なければ「メディアなし」）。タイムアウト `max(5000, MeasureTimeoutMs)`。
4. DL方式の選択:
   - **並列チャンク方式**（`Document` ∧ `doc.size >= 1MiB(=512KiB×2)`）: メディアDC用クライアントを `GetClientForDC(-dc_id)` で取得（失敗時はフォールバック）。**512KiB チャンク × 4 並列ワーカー**（`ParallelChunkWorkers=4`）。各ワーカーは共有オフセットを `Interlocked.Add(512KiB)` で取り、`Upload_GetFile(location, offset, 512KiB, precise:true, cdn_supported:false)`。上限オフセット `min(doc.size, 10MiB + 512KiB×4)`。`Upload_File` 以外（CDNリダイレクト等）や、データ0受信前の `RpcException`(FILE_MIGRATE等)は標準DLへフォールバック。空チャンク/EOF/目標到達で全ワーカー終了。ワーカー毎の瞬間速度 `chunkBytes/chunkSec/1048576` と累計MBをスレッド別表示に使用（UI更新間隔と250msの大きい方で間引き）。
   - **標準方式**: `client.DownloadFileAsync(doc|photo, BurstMeasureStream)`。ディスク書込なしで受信バイトだけ記録するダミーStream（Write で計測し、目標到達で `BurstCompletedException`）。
5. **終了条件**: 累計 `>= 10MiB（TargetMaxBytes）` または 計測開始から `>= 12秒（MaxDownloadSeconds）`。**最初のバイト待ちタイムアウト** `firstByteTimeoutSec = max(5, MeasureTimeoutMs/1000)`（監視タスクが150ms毎に確認、超過で全体キャンセル）。全体 `CancelAfter(firstByteTimeout + 12 + 2)` 秒。
6. **スループット算出**:
   - 計測開始時刻 = **最初にバイトを受信した時刻**（`BurstSpeedTracker._startTs`）。
   - 1秒移動窓: 直近`PeakWindowSeconds=1.0`秒のサンプル（(経過秒, 累計bytes)）を保持（要素>2のとき窓外を削除）。窓の最古との `dt>=0.35s` のとき `windowMbs=(Δbytes/1048576)/dt` で peak 更新。
   - 進捗通知（UI更新間隔毎）: `avg = elapsed>0.1 ? round((total/1048576)/elapsed, 2) : 0`、`peak=round(max(peak,avg),2)`、`MB=round(total/1048576, 2)`。
   - 最終: `finalBytes > 102400 ∧ elapsed > 0.05` なら成功。`elapsed=max(finalElapsed, 0.2)`、**`avgMbs = round(finalBytes/elapsed/1048576, 2)`**、`peak=round(max(peak,avg),2)`、`totalMb=round(finalBytes/1048576,1)`。失敗は「受信タイムアウト」。
7. **接続統計サンプラ**（DL中 300ms 毎）: `GET /connections` で `chains` に当該ノード名を含み、`metadata.destinationIP` が有効IPの接続を集計。`download` バイトが `>=32768` の接続を「アクティブ」とし、接続ID毎に差分から接続別速度（`(Δbytes/1048576)/dt`, 初回は `bytes/1048576/max(0.25, 前回ポーリングからの秒)`）を算出し **スレッド番号を採番**して `スレッドN: … MB/s` ログ表示（並列方式の場合はワーカー別速度を優先表示）。`maxActiveStreams` = アクティブ接続の最大同時数、`IpVersion` = `IPv4`/`IPv6`/`IPv4+IPv6`/`-`。
8. **DC推定** `InferTelegramDcFromIp(ip)`（付録Bのテーブル参照、上から順に評価）。該当なし→0（「DC?」）。表示 `Telegram DC{n}`。最終DC = サンプラ検出 > メディアの dc_id > TCP接続時の検出。
9. 結果行: `Status=OK`、`RegionCode = "DC{n} ({出口国})"`（国なしなら `DC{n}`、DC不明は `DC?`）、`Ipv4/Ipv6/Host`＝宛先IP/`Telegram DC{n}`、レイテンシ列=`round(latencySec×1000)`。`Detail = "[{IPver} x{ストリーム数}] DC{n} | {通信量} | 接続 {latencySec:F2}s"`。失敗は `DEAD`＋エラー文。
10. **スレッド数**: 並列チャンク方式=4固定。標準方式=mihomo接続から検出した同時アクティブ接続数（可変）。

### 3.5 並列実行制御（判定系モード）
- 並列数 `requested = clamp(ParallelConcurrency, 1, 48)`、実際 `concurrency = min(requested, 対象ノード数)`。設定値は再起動不要（次回開始時に反映）。
- スロット `0..concurrency-1`、各スロットに専用 `HttpClient`（ポート `17890+1+slot`、タイムアウト=`max(0.5, MeasureTimeoutMs/1000)`秒）。
- `SemaphoreSlim(concurrency)` で同時実行制限。`ConcurrentQueue<int>` でスロットを払い出し、完了時に返却。
- 各ノードのタスク: `PauseGate.WaitAsync` → セマフォ取得 → スロット取得 → PauseGate再待機 → `ct.ThrowIfCancellationRequested` → `TEST_GROUP_{slot}` へノード切替（失敗なら「切替失敗」ログで終了）→ 30ms待機 → 計測 → UIスレッドで結果行追加・ログ・Summary更新（UI反映前に `ct.IsCancellationRequested` を確認し、キャンセル済なら何もしない）。
- 全タスクを `Task.WhenAll`。終了時に全ワーカー HttpClient を破棄。
- 速度系モードは**ノード単位で逐次実行**（並列なし）。ノード単位の並列度設定は適用されない。
- **キャンセル**: 1つの `CancellationTokenSource`。各 HTTP/ストリーム読込・待機に `CancellationToken` を伝播。`OperationCanceledException` は `ct.IsCancellationRequested` の場合のみ上位へ再スロー、タイムアウト由来のキャンセルは「失敗」として処理。
- **リトライ**: 汎用リトライ機構は**存在しない**。例外: DoHは2サーバー(1.1.1.1→8.8.8.8)を順にフォールバック、Telegramは SOCKS5→HTTP CONNECT フォールバックと `MaxAutoReconnects=2`、YouTube Bot判定時の Cookie 段階的再試行（§3.4.4）、`YT_SPEED` 事前解析の最大3ノード試行。【汎用リトライ未実装】
- 結果行のIP表示: 判定後に `UpdateNodeIpBadges` でノード一覧のバッジを更新。ログのIPタグは `IPV4`: `[v4:{ip}]`、`IPV6`: `[v6:{ip}]`、`DUAL`: `[v4:{ip} / v6:{ip}]`（DEAD時は付けない）。

### 3.6 YouTube Cookie 取得 (`YouTubeCookieService`)
- ログイン判定Cookie名: `LOGIN_INFO`, `SID`, `__Secure-1PSID`, `__Secure-3PSID`（値が空でなく、セッションCookieまたは有効期限が未来）。
- Netscape 形式出力: ヘッダ `# Netscape HTTP Cookie File` / `# Generated by MC2CheckerGui (WebView2)`、各行タブ区切り7列 `domain, includeSubdomains(domainが'.'始まりならTRUE), path(空は"/"), secure(TRUE/FALSE), expiresUnix(セッション=0), name, value`（値のCR/LF除去）、`domain\tpath\tname` 重複はスキップ、domain/name 空はスキップ。0件なら保存失敗。出力時に `#HttpOnly_` は付けない。
- 読込: 空行・`#`始まり(ただし`#HttpOnly_`は接頭辞を剥がしてHttpOnly扱い)、7列未満・期限切れ・重複はスキップ。
- 保存: `tools\youtube_cookies.txt`（UTF-8 BOMなし）＋ `tools\bak\youtube_cookies.txt` に毎回同内容を上書き。
- **サイレント更新** `TrySilentRefreshAsync`: プロファイル(`tools\yt_webview_profile`)が無い→「要ログイン」。WebView2ランタイム無し→エラー。排他ロック下で、画面外(−32000,−32000)・1×1・タスクバー非表示の不可視ウィンドウにWebView2を配置。**WebView2のプロキシは `--proxy-server="http://127.0.0.1:17890"`（ローカルmihomo経由）**。`https://www.youtube.com/` へ遷移し最大15秒ナビ完了待ち→1200ms待機→Cookie出力（ログイン必須）。ログイン無効なら「要ログイン」。
- **ログインダイアログ**: 要ログイン時のみ確認→WebView2ウィンドウ(1020×720)でサインイン(`https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F`)。1.5秒間隔でログインCookieを監視し、保存ボタンを強調。ボタン: [サインイン][既定ブラウザで開く][ファイルから取込(Netscape cookies.txt)][キャンセル][保存]。取込: Cookie0件は拒否、ログインCookieなしは確認。
- **移植注意**: WebView2 依存部は移植先のWebViewコントロールで代替が必要。代替が難しい場合は「cookies.txt 取込のみ」で機能縮小可能（その場合は【機能縮小として要確認】）。

---

## §4. メインウィンドウ・スピードテスト画面・結果ペイン

**この章のゴール**: ダークテーマ基盤、起動時白フラッシュ防止、カラー絵文字描画ヘルパー、トップレベルタブ枠、スピードテスト画面全体、および左右分割可能な結果ペインを実装する。

### 4.1 ダークテーマ・白フラッシュ防止・カラー絵文字描画
- **ダークモード統一**: 全ウィンドウ・ダイアログ・タイトルバーをダークで統一。
  - 主要色: BgMain `#1E1E1E` / BgPanel `#252526` / BgInput `#2D2D30` / BgDisabled `#232326` / BgHover `#3E3E42` / Border `#3F3F46` / Text `#E6E6E6` / TextMuted `#8A8A8A` / Accent `#0E639C` / AccentHover `#1177BB`。
  - ステータスバー背景 `#007ACC`・文字白。開始ボタン `#0E70C0`、停止・全切断ボタン `#B92B27`。
  - 状態色: OK `#4EC9B0` / CN `#DCDCAA` / NG `#CE9178` / DEAD `#858585` / 測定中 `#FFD54F` / 警告・エラー `#F44747`。
  - 選択ハイライト色（ノードカード・IPフィルタ行）: 背景 `#1C3347` / 枠線 `#0E639C` または `#2196F3` / 強調文字 `#66C2FF`。
- **起動時の白画面フラッシュ防止**:
  - `MainWindow` および自作ダイアログ（`AppDialog`）のすべてに共通処理（`AttachDarkWindowChrome`）を適用。
  - `SourceInitialized`（ウィンドウハンドル生成直後）で Win32 DWM により `DWMWA_USE_IMMERSIVE_DARK_MODE(20)=1`、`DWMWA_CAPTION_COLOR(35)=0x001E1E1E`（`#1E1E1E`）、`DWMWA_CLOAK(13)=1`（描画完了まで非表示化）を設定。
  - 同時に `WM_ERASEBKGND` をフックしてクライアント領域を `#1E1E1E` の GDI ブラシで塗りつぶし、起動直後・リサイズ時の白フラッシュを防止。
  - `ContentRendered`（最小化起動等で発火しない場合の保険として `Loaded` 後の `ContextIdle`）で `DwmFlush()` を呼んでから `DWMWA_CLOAK=0` で表示。
  - 移植先では「ウィンドウ背景色を初期から `#1E1E1E` にする＋表示前にタイトルバーをダーク化＋初回描画完了後に表示」で同等動作を実現すること。
  - メインウィンドウは `WindowStartupLocation=Manual`、保存位置が仮想スクリーン内(±100/50px)のときのみ復元。
- **カラー絵文字描画ヘルパーの最適化仕様（`EmojiTextHelper`）**:
  - **高速ファストパス**: 文字列を `ReadOnlySpan<char>` で走査し、サロゲートペア・記号領域（`U+2190..U+2BFF`）・異体字セレクタ/ZWJ（`U+200D`, `U+20E3`, `U+FE0F`, `U+3030`, `U+303D`, `U+3297`, `U+3299`）を含まない場合は `Emoji.Wpf` を一切呼び出さず通常の `TextBlock.Text` として直接描画する。
  - **3段階キャッシュ**:
    1. `LastRenderedText`: セルの仮想化リサイクル時に前回と同一文字列が再バインドされた場合は再構築を即スキップ。
    2. `ParsedCache`: 正規表現によるテキスト/絵文字トークン分割結果をキャッシュ（上限 `2048` 件、超過でクリア）。
    3. `EmojiCache`: 絵文字ごとの生成済み `DrawingImage`（`Freeze()` 済み）を共有再利用。

### 4.2 メインウィンドウとトップレベルタブ構成
既定 1180×830、最小 960×600。ルート余白14。構成:
- **行 0 (`*`)**: トップレベル `TabControl`（`MainTopTabControl`、下部余白 `6`）。
  - タブバー帯: 背景 `#1B1B1D`、枠線 `BorderBrushDark`（`1,1,1,0`）、余白 `4,4,4,0`。
  - タブアイテム: 上角丸 `6,6,0,0`、高さ `30`、最小幅 `125`、非選択 `#262629`、ホバー `#313136`、選択時 `#333337`＋上辺2px青アクセント `#2196F3`（結果タブ `ResultPaneControl` と同一デザイン）。
  - コンテンツ枠: 背景 `#1E1E1E`、1px枠線 `BorderBrushDark`。
  - タブ1: **スピードテスト**（`Tab_SpeedTest`: `スピードテスト` / `Speed Test` / `速度测试`、既定選択）
  - タブ2: **コネクション**（`Tab_Connections`: `コネクション` / `Connections` / `连接`、§5 で実装）
  - タブ3: **自動監視**（`Tab_AutoMonitor`: `自動監視` / `Auto Monitor` / `自动监控`、§6 で実装）
- **行 1 (`Auto`)**: 共通ステータスバー（5区画＋終了ボタン、`#007ACC`）: ステータス文言 | 区切り | 選択タブの Summary | `mihomo: {バージョン or 日付 or 未取得}` ＋更新ボタン(新版あり時は赤「NEW」バッジ `#D83B01`) | 言語選択(日本語=ja / English=en / 简体中文=zh) | 終了ボタン (`BtnExitApp`)。
- **タスクトレイ常駐（`MainWindow.TrayIcon.cs`）**: ウィンドウ最小化時および閉じる（×）ボタン押下時は終了せずタスクトレイへ格納（初回閉じる時のみ2秒バルーン通知 `Tray_MinimizedTip`）。トレイアイコンの左クリック/ダブルクリックで復元、右クリックメニュー「表示 (`Tray_Show`)」/「終了 (`Tray_Exit`)」またはステータスバー「終了」ボタンでのみ完全終了する。

タブ1「スピードテスト」内の行構成（上→下、余白 `8`）:
| 行 | 内容 | 高さ |
|---|---|---|
| 0 | 上段（左右2カラム：`ColNodeSelect` 1.55* 最小500 / スプリッタ8 / `ColRouterGroups` 1* 最小320） | 1.75*（最小285） |
| 1 | 水平スプリッタ | 6 |
| 2 | 結果セクション | 1.45*（最小145） |
| 3 | 水平スプリッタ | 6 |
| 4 | ログ | 0.65*（最小70） |

ペインサイズ（`LeftPaneWidth` / `RightPaneWidth` / `TopSubWidth` / `TopStartWidth` / `MiddlePaneHeight` / `BottomPaneHeight` / `LogPaneHeight`）は `settings.json` に保存/復元（§1.4）。

### 4.3 スピードテスト上段 左ペイン（2段・左上横並び構成）
上段左ペインは **行0（`Auto`、下余白8）** と **行1（`*`）** の2段で構成され、**行0は左右2カラム（横並び）** に分割される:
- **左上・左列 (`ColTopSub`: 1.25*, 最小240)**: **(a) プロファイル グループ**
- **左上・中央列 (幅8)**: 垂直スプリッタ (`GridSplitter`)
- **左上・右列 (`ColTopStart`: 1*, 最小240)**: **(b) スピードテスト（測定実行）グループ**
- **左下・全幅 (行1, `*`)**: **(c) ノード一覧 グループ**

**(a) プロファイル グループ**
- 1行目: ラベル「プロファイル:」＋ URL 入力 `TxtSubUrl`（高26）＋ボタン「読込」`BtnLoadSub`（Primary, 右余白5）・「更新」`BtnUpdateSub`。
- 2行目: プロファイルカード横スクロール一覧 `ListProfiles`（高さ68〜76、カード幅205、右余白8、角丸6）。
  - カード背景/枠線: 非選択時は bg `#252526` / border `#3F3F46`（ホバー時 `#3794FF`）。**選択中 (`IsSelected == true`) の1枚のみ** bg `#1E2B3A` / border `#2196F3`（左枠2px）・タイトル文字 `#3794FF`。
  - 1行目: 名前(Bold 13)＋最終更新の相対時間(10pt `#8E8E93`: 60秒未満=`Time_JustNow`, 60分未満=`{m}分前`, 24時間未満=`{h}時間前`, 以上=`{d}日前`)＋更新ボタン(22×22、更新中は 0.9秒/周で回転、色 `#3794FF`)。
  - 2行目: 左=使用量テキスト（`TotalBytes > 0` なら `"{使用量} / {総量}"`、以下なら `"-"`。単位: `>=1TB` は `F2 TB`, `>=1GB` は `F0 GB`, 他は `F0 MB`）、右=有効期限（`ExpireUnix > 0` なら `yyyy-MM-dd`、以下なら `"-"`）。
  - 最下段: ProgressBar 高3 (0–100)。
  - 1分毎に全カード再描画。
  - 右クリックメニュー: 更新 / 削除（**確認なし**。YAMLキャッシュは削除しない。アクティブ削除時は mihomo 停止＆ノード一覧クリア）。**並べ替え機能なし**。
  - 左クリックでアクティブ化（キャッシュ優先、§2.3）。ビジー中は選択/更新/削除無効。
- 操作詳細:
  - 「読込」: URL空→アクティブがあれば再読込、無ければ「URL未入力」。入力あり→欄クリア、同一URL(Ordinal)既存なら強制更新、新規なら名前 `Profile {件数+1}` で追加・強制ダウンロード・アクティブ化。
  - 「更新」: 全プロファイルを順次ダウンロード・保存。アクティブがあれば mihomo 再ロード。0件なら「URL未入力」。

**(b) スピードテスト（測定実行）グループ（プロファイルの右側に配置）**
- 3行構成（縦並び）:
  - 行0: ラベル「測定モード:」＋ 測定モード ComboBox（付録A、既定 `PING_204`、ドロップダウン最大高600）。
  - 行2: ラベル「Test URL:」＋ テストURL TextBox（Enter で開始）。モードにより既定URL自動入力・読取専用（付録A）。モード切替時、現URLが既定URLのいずれかなら新モードの既定URLに置換（なければ空）。ユーザー入力値は保持。`TELEGRAM` モード選択時のみ直下に `PanelTelegramDcButtons`（`BtnTelegramDc1`/`2`/`4`/`5`: `https://t.me/DC_Speed_Test/65`〜`68`）を表示し、クリックで URL 欄へ即セット＋保存する。
  - 行4: 2カラムグリッド（`1.4*` / 間隔8 / `1*`）で左に「開始」`BtnStart`（高32、有効条件: 非ビジー ∧ 表示中かつ選択済みノード数>0 ∧ mihomo 起動中）、右に「中止」`BtnCancel`（高32、実行中のみ有効）。

**(c) ノード一覧 グループ**（※DataGridではなくカード型リスト）
1. 絞込 TextBox(AND)＋×、除外 TextBox(OR)＋`[×2]` (`BtnExcludeX2`)・`[IPv6]` (`BtnExcludeIpv6`) トグルボタン（`TxtNodeExclude` 内の該当キーワードをトグル追加/削除）＋×。**除外の既定値 `"×2 ipv6"`**。
2. ボタン列: [全選択][全解除][HK][JP][TW][SG][KR][US][SEA][OTHER][×2][IPv6]。選択数ラベル「選択: n / m」。チェック「選択中のみ」「IPv4」「IPv6」。
   - **選択数ラベル「選択: n / m」の厳密仕様**: 分母 `m` は**現在のテキスト/IPバッジフィルタ条件（`MatchesNodeTextFilter`、ただし「選択中のみ」チェックは除く）に合致する表示対象ノード総数**、分子 `n` は**その表示対象ノードのうち `IsSelected == true` の件数**（全ノード数ではなくフィルタ後母数でカウントする）。
   - **[全選択] / [全解除] ボタン**: 現在画面に表示中のノード（`GetVisibleNodes()`）のみを対象に `IsSelected` を `true` / `false` に一括設定する（非表示ノードの選択状態は変更しない）。
   - **地域ボタン**: 表示中ノードのうち該当すべてが選択済みなら解除、そうでなければ選択（トグル）。
   - **結果ペインとの選択連動**: 結果一覧の左ペインで絞り込み・除外フィルタを実行した場合、400ms デバウンス後（Enter/フォーカス喪失は即時）に**結果一覧で非表示になったノードの `IsSelected` を自動的に `false` へ同期解除**する（`SyncFilteredOutSelection`）。ノード一覧側のテキストフィルタ入力だけでは `IsSelected` 自体は書き換えず、分母 `m` と分子 `n` の表示および「全選択/全解除/地域ボタン」の操作対象をフィルタ後一覧に限定する。
3. ノードカード一覧（折返し横並び、1枚の幅235）: CheckBox＋ノード名（省略表示、ToolTip=全名）＋ `HasIpv6` 時のみ「IPv6」バッジ（bg `#1E3A5F` / border `#4FC3F7` / text `#81D4FA`）。選択時 bg `#1C3347`/border `#0E639C`。IPv4バッジUIは無い。
- `HasIpv4/6` は測定結果のIP文字列から更新（IPv6=':'を含む、IPv4='.'を含み "-" 以外）。
- 絞込: ノード名のみ対象、80ms デバウンス。トークンは半角/全角スペース区切り、大文字小文字無視の部分一致。AND(絞込)=全トークン含む、OR(除外)=いずれか含む。
- 「IPv4」チェック=IPv4を持つノードのみ。ただし**誰もIPv4を持たない状態では「IPv6を持たない」をIPv4とみなす**。
- プロファイル切替時に「選択中のみ」を自動OFF。

### 4.4 スピードテスト上段 右ペイン「MC2 ノードグループ」
- **[更新] (`BtnRefreshRouterGroups`)・[追加] (`BtnAddRouterGroup`)・[編集] (`BtnEditRouterYaml`)・[ルールセット] (`BtnRuleset`)・[MC2再起動] (`BtnResetMc2`) ボタン**、ルーターAPI URL（既定 `http://192.168.50.1:9990`、幅190）、Secret（平文TextBox、最小幅60〜最大260）、状態ラベル（初期=「未取得」）。
  - `[編集]`: SSH でルーターの `MMU_Airports.yaml` を取得しシステム既定エディタで開き、保存を監視して自動アップロード同期（§2.5）。
  - `[ルールセット]`: モードレスウィンドウ `RulesetDialog`（920×740）を開く。ルール一覧取得（`GET /rules` + `/providers/rules`）、フィルタ（全て/RuleSet/個別ルール）＆正規表現検索、Shift+クリック範囲選択＋一括有効/無効切替（`PATCH /rules/disable`）、カード展開でのテキスト/YAML読込または `.mrs` オンデマンド SSH 取得＆`mihomo convert-ruleset` 逆変換（メモリキャッシュ＆一時 `.mrs.txt` 外部閲覧）、テキストルールその場編集・保存＆再起動なし即時反映（`PUT /providers/rules/{name}` / `PUT /configs?force=true`）に対応。
  - `[MC2再起動]`: 確認ダイアログ後、SSH で Magic Catling 2 を再起動し 2.5 秒後にグループ一覧を自動再取得。
- グループ行: [ハンドル(幅105: アイコン絵文字幅20＋タイトル太字)] [ノード選択ComboBox(現在ノード, 選択可能時のみ有効)] [削除ボタン (`BtnRemoveRouterGroup`)]。
- 並べ替え: ハンドルをドラッグ。最小ドラッグ距離で開始、ゴースト表示（`アイコン タイトル — 現在ノード`）、上下端24px以内で12pxずつ自動スクロール、中央線を跨ぐと移動。グループ1個以下はドラッグ不可。
- ComboBox変更: PUT 切替→接続切断→ステータス更新。失敗時はステータスのみ（コンボは戻さない）。初期設定時の変更イベントは無視。
- 追加: 全グループ取得→表示中を除外→名前順→ピッカーダイアログ(440×480、フィルタ入力、チェックリスト `"{GroupName}  [{GroupType}]"`、[追加][キャンセル])。追加分は末尾へ、`RouterGroupNames` 保存。
- 削除: 確認なしで一覧から除去し保存（ルーター側は変更しない）。

### 4.5 スピードテスト中段 結果セクション
**共通設定バー**（左から横並び配置）:
| 項目 | 値 |
|---|---|
| UI更新間隔 | 100/200/**500(既定)**/1000 ms |
| タイムアウト | 数値入力（数字のみ許可、`TextChanged` で `>=500` なら即時反映、`LostFocus` で `5000` 補正＆保存）、既定 `5000` ms |
| 警告(Yellow)閾値 | 数値入力（`TextChanged` で即時反映＆結果グリッド遅延色再描画）、既定 `400` ms |
| 遅延(Red)閾値 | 数値入力（`TextChanged` で即時反映＆結果グリッド遅延色再描画）、既定 `800` ms |
| 並列数 | 8/**12(既定)**/16/24/32/48 |
| IPモード（ラジオ） | `IPV4`(既定) / `IPV6` / `DUAL`(表示「IPv4+IPv6」) |

IPモード可否: `CUSTOM_URL`=DUALのみ / `GITHUB`,`TWITTER`=IPV4のみ / 他=全て可。選択中が無効化されたら DUAL→IPV4→IPV6 の順で自動切替。ビジー中は無効。IPモード変更時、アクティブプロファイルを再ロード（非ビジー時）。

**結果ペイン (`ResultPaneControl`)**: 左ペイン（常時）＋右ペイン（分割時のみ、間に幅8の `GridSplitter`）。分割は「比較」用の2ペイン並列表示であり、**差分/比較の専用ロジックは存在しない**。
- 各ペインの縦3段構成:
  - **行0 (`Auto`) フィルタバー**: [絞込(120幅)＋×] [除外(120幅)＋×] [下限: 速度種別Combo(`AVG_SPEED`/`PEAK_SPEED`)＋数値(52幅) MB/s＋×] [上限: 遅延種別Combo(`IPV4_LATENCY`/`IPV6_LATENCY`)＋数値(52幅) ms＋×] [件数ラベル `表示: {表示行数} / {全行数}`]。
  - **行1 (`Auto`) タブバー**: 左列 (`*`) に横スクロール可能なタブ一覧（ホイールで横スクロール）、**右列 (`Auto`) に `[分割トグル(左のみ)] [クリア] [結果読込(左のみ)]` を右寄せ配置**。
  - **行2 (`*`) 測定結果グリッド (`DataGrid`)**。
- 分割ON: 右が空なら左の最後のタブ(アクティブなら一つ前)を右へ移動、1つしかなければ空タブ新規作成。分割OFF: 右タブを左へ戻す。

**タブ**:
- タイトル: 既定「測定結果」、測定開始時は `"{モード名} ({HH:mm})"`。幅115–220、高30、上辺2pxアクセント線（左 `#2196F3`/右 `#4EC9B0`）、×ボタン、中クリックで閉じる。
- ツールチップ: Title / `yyyy-MM-dd HH:mm:ss` / TargetUrl / Summary（空は省略）。
- コンテキストメニュー: 閉じる（測定中タブは無効） / 他を閉じる（タブ2件以上時有効） / 右側を閉じる（右隣タブあり時有効）。
- 閉じる時、結果あり ∧ 未保存なら Yes/No/Cancel で JSON保存を促す（複数閉じる時は「すべていいえ(L)」付き）。測定中タブは閉じ/クリア不可。クリアは確認なし。
- ドラッグ&ドロップ: 同ペイン内=並べ替え（他タブの中央線を跨いだら `Tabs.Move`）、別ペインへ移動。非分割時、「`Y > 65` ∧ `X > 幅の52%` ∧ `左タブ数 > 1`」で右へドロップ（右48%を `#224EC9B0` / 枠 `#4EC9B0` でハイライト）。
- 左ペインが空になれば空の既定タブを生成。右が空になれば分割解除。

### 4.6 結果グリッド全カラム定義・ソート・フィルタ・コンテキストメニュー
共通: 読取専用、行高26、水平罫線のみ、行/列の仮想化。奇数行 `#252526`、偶数行 `#2A2A2D`、ヘッダ `#333337` SemiBold、選択 `#264F78`。**行全体の色分けはなく、セル単位で着色**。

| # | 列名 | プロパティ(型) | 表示形式 | 幅 | ソートキー | 色/備考 |
|---|---|---|---|---|---|---|
| 0 | ☑(ヘッダに全選択3状態) | `IsSelected`(bool) | CheckBox | 34固定 | IsSelected | サブ行は非表示 |
| 1 | `#` | `IndexText`(string) | SubOrder==0 のみ Index 数字、他は空 | Auto | Index | 右寄せ `#858585` |
| 2 | ノード名 | `Node` | そのまま | Auto | 自然順(StrCmpLogical) | |
| 3 | 判定 | `Status` | OK/CN/NG/DEAD/測定中/他 | Auto | Status | Bold中央、色は下記 |
| 4 | 地域 | `RegionCode` | そのまま | Auto | RegionCode | 中央 |
| 5 | 平均速度 | `AvgSpeed`(double?) | `{0:F2} MB/s`、null→`-` | Auto | 数値 | 中央 |
| 6 | 最高速度 | `PeakSpeed`(double?) | `{0:F2} MB/s` | Auto | 数値 | 中央 |
| 7 | 通信量 | `TotalMbDisplay` | `{TotalMb:F1} MB`。倍率≠1 なら `{raw:F1} MB ({raw×倍率:F1} MB)`。null→`-` | Auto | TotalMb数値 | 中央 |
| 8 | IPv4 | `Ipv4` | そのまま | 125(右ペイン120) | Ipv4 | 中央 |
| 9 | Host (v4) | `Ipv4Host` | そのまま | Auto | Ipv4Host | 省略表示＋ToolTip |
| 10 | 応答(v4) | `Ipv4LatencyMs`(double?) | `{0:F0} ms`、null→`-` | 75(70) | 数値 | SemiBold、遅延色 |
| 11 | IPv6 | `Ipv6` | そのまま | 210(190) | Ipv6 | 中央 |
| 12 | Host (v6) | `Ipv6Host` | そのまま | Auto | Ipv6Host | |
| 13 | 応答(v6) | `Ipv6LatencyMs`(double?) | `{0:F0} ms` | 75(70) | 数値 | 遅延色 |
| 14 | 初回受信 | `StartupSec`(double?) | `{0:F2} s`、null→`-` | 78(75) | 数値 | `#9CDCFE`。`YT_SPEED` タブまたは値を持つ行がある時のみ表示 |
| 15 | 詳細 | `Detail` | そのまま | Auto(最終) | Detail | 省略表示＋ToolTip(空/"-"は無効)。`Detail==「キャンセル」`の行は `#F44747` |

- **ステータス色 (`StatusKind`)**: `OK`/`CN`/`NG`/`DEAD` はその文字列。ローカライズ済み「測定中」文字列と一致 → `TESTING`、それ以外 `OTHER`。色: OK `#4EC9B0`, CN `#DCDCAA`, NG `#CE9178`, DEAD `#858585`, TESTING `#FFD54F`, OTHER 既定色。
- **遅延色**: 入力が null/NaN/負 → `#E6E6E6`。`yellow=YellowThresholdMs`(400)、`red=max(yellow, RedThresholdMs)`(800)。`ms<yellow`→緑 `#4EC9B0`、`ms<red`→黄 `#FFD54F`、以上→赤 `#F44747`。閾値変更時はグリッド再描画。
- **IP列の可視制御**: IPv4 3列(8–10)、IPv6 3列(11–13)の表示切替。開始時はモード指定(v4表示=`mode!="IPV6"`、v6表示=`mode!="IPV4"`)。結果表示時は、行に有効値(`-`/空以外)が1つでもあれば該当列を表示、双方なしなら設定IPモードに従う。非表示列は Width=0。
- **ソート**:
  - ヘッダクリックで **降順→昇順→解除** の3状態循環。ヘッダに▲/▼を付与。
  - **グループ単位ソート**: 同じ `Index` の行（Twitter の3行など）は常に隣接し `SubOrder` 昇順。グループ代表値で並べる。
    - 数値列(AvgSpeed, PeakSpeed, TotalMb, Ipv4/6LatencyMs, StartupSec): 降順=グループ内最大、昇順=最小。null は常に末尾。同値は Index 順。
    - Node: 親行(SubOrder=0)の自然順比較。
    - Status: グループ内最良ステータス（OK=1<CN=2<NG=3<他=4）の行の Status 文字列を OrdinalIgnoreCase で比較（※rank順ではなく文字列比較。元実装の挙動）。
    - 他の文字列列: 親行の値。空/"-" は常に末尾。OrdinalIgnoreCase。
    - `IsSelected`: 親行の bool。`#`: Index。
- **フィルタバー（各ペイン上部、状態はタブ毎）**:
  - 絞込(AND, 120幅)＋×、除外(OR)＋×。
  - 速度下限: 種別 ComboBox(`AVG_SPEED`平均/`PEAK_SPEED`最大) ＋ 数値(数字と小数点1つのみ) MB/s、`>=` 判定。
  - 遅延上限: 種別(`IPV4_LATENCY`/`IPV6_LATENCY`) ＋ 数値 ms、`<=` 判定。
  - 件数表示「表示: {表示行数} / {全行数}」（`#9CDCFE`）。
  - 検索対象テキスト: `Node, Status, RegionCode, Ipv4, Ipv4Host, Ipv6, Ipv6Host, AvgSpeed(F2), PeakSpeed(F2), TotalMb(F1), Ipv4LatencyMs(F0), Ipv6LatencyMs(F0)` をスペース連結（**Detail は除外**）。
  - **判定はグループ単位**（同一Indexの全行を結合）。除外一致→非表示、絞込不一致→非表示。数値フィルタ: 速度=グループ内最大、遅延=グループ内最小で判定、null は不合格。
  - 入力は60msデバウンス、Enter/フォーカス喪失で即時反映、コンボ変更は即時。
  - **左ペインのみ**: フィルタで非表示になったノードを、400msデバウンス後（Enter/フォーカス喪失は即時）にノード一覧の選択から自動解除。
- **選択連動**: 行CheckBox ⇔ ノード一覧 `IsSelected` ⇔ 全タブ全行の同名ノード `IsSelected` を双方向同期。ヘッダCheckBoxは表示中の primary 行を全選択/全解除（3状態）。
- **全 `DataGrid` 共通の列ヘッダ・ソート標準（`DataGridColumnAutoFitHelper`）**:
  - 本アプリ内のすべての `DataGrid`（スピードテスト結果・コネクション一覧・自動監視の2グリッド）において、**列ヘッダクリックの3状態ソート（`1. 降順 ▼` → `2. 昇順 ▲` → `3. なし`）** と **列ヘッダ専用右クリックメニュー（「列サイズを自動調整」「全列サイズを自動調整」のみ表示）** を標準適用する。
  - 列ヘッダ右クリック時はデータ行用メニュー（ノード割当・コピー・切断等）を一切表示しない（`IsInsideColumnHeader` でバブリングを判定）。データ行が存在しない空白領域での右クリック時はメニューを開かない。
- **グリッド コンテキストメニュー（データ行右クリック時のみ表示）**:
  - 割当（単一行選択時のみ）: **現在ルーターから取得した選択可能グループ一覧（`GetRouterGroupsProvider`）から `Menu_AssignToGroupFmt` で動的に生成**（各グループへの割当）。§2.4 参照。
  - コピー（クリックしたセル。複数行は同列を改行結合）、全てコピー（表示中のテキスト列をタブ区切り、行は改行。チェック列除く）。
  - キーボード: Shift+F10/アプリケーションキーでメニュー。

### 4.7 ログ領域と操作フロー（状態遷移）
**ログ領域**:
- 1行 = `[HH:mm:ss] {msg}`。等幅(Consolas 12)、折返し、複数選択可、Ctrl+C で選択行を改行結合コピー、「クリア」ボタン（確認ダイアログ→表示クリア＋**全ログファイル削除**）。
- UI保持上限 3000 行。**3300 行超で古い行を 3000 行まで削除**。追記時に末尾へ自動スクロール（スクロール位置保持なし）。
- 行は `BaseText`(不変)＋可変 `Text`。進行中行（DL速度表示など）は `BaseText + suffix` に更新（`UpdateLogSuffix`）。

**ユーザー操作フロー（状態遷移）**:
```
[Idle]
  ├─ 「読込/更新」→ [Loading] → (成功) [Ready: ノード一覧あり, mihomo起動中] / (失敗) [Idle]+エラー表示
[Ready]
  └─ 「開始」(選択ノード>0) → 検証 → [Running]
[Running]
  ├─ 正常完了 → ステータス「Ready」→ [Ready]
  ├─ 「停止」/Esc → 確認ダイアログ(Escは一時停止しYes/No) → Yes: CancellationToken.Cancel → [Cancelling] → [Ready]
  └─ 例外 → ステータス「エラー終了」＋ログ → [Ready]
```
開始処理:
1. mihomo未起動→「購読未読込」ダイアログで中止。選択ノード0→「ノード未選択」。
2. `YT_SPEED`/`GITHUB`/`CLOUDFLARE`/`CUSTOM_URL` でURL空→「URL未入力」ダイアログ。
3. 新規結果タブ作成(`PrepareTabForNewMeasurement`)、UIを実行中状態に（ビジー、開始無効/停止有効、IPモード等ロック）、`PauseGate` を Resume、新 `CancellationTokenSource` 作成。
4. ルーターの `Final` と `Manual` を一時DIRECT化（300ms待機）し、右ペイン UI を同期（§2.4）。
5. `WaitForLocalProxyPortsListeningAsync` で必要なローカルプロキシポート（並列時は `17891..17890+concurrency`、直列時は `17890`）のリスン完了を待機（最大200回確認）後、モード別ランナー実行（§3.3 / §3.4）。
終了処理(finally):
- キャンセル時: 結果行のうち状態が「測定中」「待機中」の行を `Status="-"`, `Detail="キャンセル"`（固定文言 `Status_RowCancelled`）に更新。ステータス「キャンセル」＋完了ログ(`FormatCompletionLog`)。
- `Final` / `Manual` 復元（またはテスト中に差し替えられた切替先ノードへ切替＋接続切断）および右ペイン UI 同期、実行中タブ解除、結果再描画、タブセッション保存(`tabs_session.json`)、UIを待機状態へ、選択数更新、CTS破棄。
- 完了ログ: 全行の `BilledTotalMb`（倍率適用後）合計。≥1024MBならMBとGB併記、>0ならMB、0以下は基本メッセージのみ。
- キーボード: Esc = 停止（実行中のみ、確認付き）。テストURL欄で Enter = 開始。ダイアログ = Y/N/C(/L=すべていいえ) ショートカット。

---

## §5. 「コネクション」タブ・設定/IPフィルタダイアログ・全体結合

**この章のゴール**: コネクションタブの UI・リアルタイムポーリング・高速スクロール最適化・2つの専用ダイアログ（複数 IP フィルタ／列カスタマイズ）・右クリック列幅自動調整を実装し、アプリ全体を完成させる。

### 5.1 コネクションタブのツールバー（全要素日英中ローカライズ対応）
上部ツールバー（背景 `#252526`, 枠線 `#3F3F46`, 角丸 `4`, パディング `8,6`, 下余白 `6`）に左から順で配置する:

1. **収集ON/OFFトグルボタン（`BtnConnCollectToggle`、高さ `28`、右余白 `10`）**:
   - ラベルは ON 時 `Conn_CollectOn`、OFF 時 `Conn_CollectOff`（既定 ON、`AppSettings.ConnectionCollectEnabled` に永続化）。ON に戻した瞬間は速度スパイク防止のため `_lastConnectionsSnapshotTime` をリセットしてタイマー再開＋即時取得する。
2. **状態フィルタ（角丸カプセル型セグメントボタン＋件数表示）**:
   - 外枠角丸 `14`（背景 `#161618` / 枠線 `#34343A` / 余白 `3`）の中に3つのセグメントボタン（角丸 `11`、パディング `12,3`、選択時は白ピル `#EDEDEF`＋黒文字 `#141416`、非選択時は透過＋`#A0A0A6`）を横並び配置する。
   - `ACTIVE`（既定選択）：`アクティブ {0}` / `Active {0}` / `活跃 {0}`（現在アクティブな接続のみ表示）
   - `CLOSED`：`クローズ {0}` / `Closed {0}` / `已关闭 {0}`（切断済み・終了済みの接続履歴のみ表示、最大 `MaxClosedConnections = 500` 件保持）
   - `ALL`：`全て {0}` / `All {0}` / `全部 {0}`（アクティブ・切断済みの両方を表示）
3. **IPフィルタボタン（`BtnConnIpFilter`、高さ `28`、左余白 `10`）**:
   - ラベルは未絞り込み時 `IPフィルタ` / `IP Filter` / `IP 筛选`、個別 IP 選択時は `IPフィルタ ({N})` / `IP Filter ({N})` / `IP 筛选 ({N})`。
   - クリックで **IPフィルタダイアログ（`ConnectionIpFilterDialog`）** をモーダル表示する（§5.3）。
4. **検索ボックス（`TxtConnSearch`、幅 `280`、高さ `28`＋クリアボタン `×`）**:
   - **全テキスト列**（ホスト、ルール/宛先、代理チェーン、DL/UL速度、DL/UL量、接続時間、プロトコル、タイプ、プロセス名、プロセスパス、ルール名、出站ノード、送信元、スニッフホスト、宛先IP、宛先ポート）を連結したキャッシュ文字列 `SearchTarget` に対し、正規表現（`RegexOptions.IgnoreCase | RegexOptions.Compiled`）でリアルタイム絞り込みを行う（`60ms` デバウンス）。不正な正規表現の入力途中は大小文字無視の部分一致に自動フォールバックする。
5. **右端操作ボタン群**（左から順、高さ `28`）:
   - **更新間隔（`CmbConnUpdateInterval`: ラベル `Label_UpdateInterval`＋ComboBox）**: ポーリング間隔を `100ms` / `200ms` / `500ms` / **`1000ms`（既定）** から選択。変更は即時反映され `AppSettings.ConnectionUpdateIntervalMs` に永続化される。
   - **MC2を開く（`BtnConnOpenMc2`: `MC2を開く` / `Open MC2` / `打开 MC2`）**: クリックで既定の外部ブラウザ（`UseShellExecute = true`）にて `http://192.168.50.1:9990/ui/zashboard/#/` を開く。
   - **設定（`BtnConnSettings`: スパナ＆ドライバー交差アイコン＋テキスト `設定` / `Setting` / `设置`）**: クリックで **コネクション設定ダイアログ（`ConnectionColumnsDialog`）** を開き、テーブル表示列の追加・削除・並び替えを行う（§5.4）。
   - **更新（`Btn_Update`: `更新` / `Update` / `更新`）**: スクロール抑制（`_lastUserScrollTick`）をリセットして即時 `GET /connections` を実行する。
   - **クリア（`BtnConnClear`: `クリア` / `Clear` / `清除`）**: 記録済みの全履歴（アクティブ・クローズ済み含む `_masterConnections` / `_masterMap` / `_displayedConnections` / `_prevByteCounters`）を即座に空にし、件数表示を 0 にリセットして、その時点から接続情報を再記録する。
   - **選択切断（`Conn_CloseSelected`: `選択切断` / `Close Selected` / `断开所选`）**: 選択中のアクティブ接続に対して `DELETE /connections/{id}` を実行する。
   - **全切断（`Conn_CloseAll`: `全切断` / `Close All` / `断开全部`、`#B92B27`）**: `DELETE /connections` を実行して全アクティブ接続を切断する。

### 5.2 コネクション一覧グリッド（`GridConnections`: `DataGrid`）と高速化仕様
- **20種類のカスタマイズ可能カラム**（キー・日英中見出し・対応データ・既定表示・カラー絵文字有無）:
  | キー | 日 / 英 / 中 | 内容 | 既定表示 | 既定幅 | カラー絵文字 |
  |---|---|---|---|---|---|
  | `Host` | ホスト / Host / 主机 | `metadata.host`（空なら `destinationIP`）＋`:destinationPort`（IPv6は `[addr]:port`） | ○ (1) | 250 | ✕ |
  | `Close` | 切断 / Close / 关闭 | 行単位の `×` ボタン（クリックで `DELETE /connections/{id}`） | ○ (2) | 50 | ✕ |
  | `RuleDest` | ルール / 宛先 / Rule / Dest / 规则 / 目标 | `rulePayload` ありなら `{rule} ({rulePayload})`、なしなら `{rule}` | ○ (3) | 200 | ✕ |
  | `Chains` | 代理チェーン / Chains / 代理链 | `chains` 配列を逆順にし ` ◎ ` で連結 | ○ (4) | 270 | ○ |
  | `DlSpeed` | DL速度 / DL speed / 下载速度 | 前回スナップショットとのバイト差分 ÷ 経過秒（`B/s`〜`GB/s`） | ○ (5) | 95 | ✕ |
  | `UlSpeed` | UL速度 / UL speed / 上传速度 | 前回スナップショットとのバイト差分 ÷ 経過秒（`B/s`〜`GB/s`） | ○ (6) | 95 | ✕ |
  | `DlTotal` | DL量 / DL / 下载 | 累計ダウンロード量（`B`〜`TB`） | ○ (7) | 85 | ✕ |
  | `UlTotal` | UL量 / UL / 上传 | 累計アップロード量（`B`〜`TB`） | ○ (8) | 85 | ✕ |
  | `Duration` | 接続時間 / Connect time / 连接时间 | `start` 時刻からの経過時間（`Xs` / `Xm Ys` / `Xh Ym`） | ○ (9) | 80 | ✕ |
  | `Protocol` | プロトコル / Protocol / 协议 | `{NETWORK} / {Type}`（`Type` 空なら `{NETWORK}`） | ✕ | 115 | ✕ |
  | `Type` | タイプ / Type / 类型 | `metadata.type`（例: `HTTP`, `Socks5`, `Inner`） | ✕ | 85 | ✕ |
  | `Process` | プロセス / Process / 进程 | `metadata.processPath` のファイル名部分 | ✕ | 140 | ✕ |
  | `RuleOnly` | ルール / Rule / 规则 | `rule` のみ | ✕ | 130 | ✕ |
  | `Outbound` | 出站ノード / Outbound / 出站节点 | `chains[0]`（最終出口ノード名） | ✕ | 210 | ○ |
  | `SourceIp` | 送信元IP / Source IP / 源IP | `metadata.sourceIP`（空の場合は `"Inner"` と表示） | ✕ | 130 | ✕ |
  | `SourcePort` | 送信元ポート / Source port / 源端口 | `metadata.sourcePort` | ✕ | 90 | ✕ |
  | `SourceFull` | 送信元 / Source / 源地址 | `{SourceIp}:{sourcePort}`（ポート空なら `{SourceIp}`） | ✕ | 150 | ✕ |
  | `SniffHost` | スニッフホスト / Sniff host / 嗅探主机 | `metadata.host` | ✕ | 200 | ✕ |
  | `DestIp` | 遠端アドレス / Remote address / 远端地址 | `metadata.destinationIP` | ✕ | 135 | ✕ |
  | `DestPort` | 遠端ポート / Remote port / 远端端口 | `metadata.destinationPort` | ✕ | 85 | ✕ |

- **3段階ソート（1. 降順 `▼` → 2. 昇順 `▲` → 3. なし）**:
  - 列ヘッダクリックで **`1. 降順 ▼` → `2. 昇順 ▲` → `3. なし`** の3状態を循環する（全グリッド統一仕様）。
  - `DlSpeed`, `UlSpeed`, `DlTotal`, `UlTotal`, `SourcePort`, `DestPort` は数値比較、`Duration` は `start` 時刻比較（開始時刻が古いほど長い）、その他は `StringComparison.OrdinalIgnoreCase` で比較する。
- **高速スクロール・1000〜2000件超対応の軽量化アーキテクチャ**:
  - 絵文字描画が必要な列（`Chains`, `Outbound`）と `Close` 列以外の全テキスト列は最軽量な `DataGridTextColumn`（`Seal()` 済みスタイル＋フリーズ済みブラシ）で構築する。
  - `EnableRowVirtualization="True"`, `VirtualizingPanel.VirtualizationMode="Recycling"`, `ScrollViewer.CanContentScroll="True"`, `VirtualizingPanel.CacheLength="8,8"` を有効化し、`VirtualizingPanel.ScrollUnit="Pixel"` は使用しない。
  - **ビューポート限定通知**: `ScrollViewer` の現在表示範囲（約30〜40行、`_visibleViewportIds`）に含まれる行のみ UI スレッドで `ApplyLiveUpdate(..., notifyUi: true)` による `PropertyChanged` を発火する。画面外の全行は `Task.Run` 内のワーカースレッドで `notifyUi: false` にて静かに更新し、UI スレッド負荷とバインディング通知を大幅に削減する。
  - **バックグラウンド集約・O(N) 差分同期**: 速度計算・新規アイテム初期化・フィルタリング・ソートをすべて `Task.Run` で実行。新規追加は `InsertRange(0, ...)` で O(N) 化。UI 反映時の差分同期は `Dictionary` 検索で O(N) 化し、増減 25 件超または `Move` 25 回超の場合はスクロール位置と選択行を復元しつつ `ReplaceAllPreservingView` で1回に集約する。
  - **正規表現キャッシュ**: 検索ボックスの文字列が変化したときのみ `Regex` をコンパイルしてキャッシュし、毎ティックの再コンパイルを排除する。
  - **再構築・動的ソートの間引き**: ポーリングタイマー（`DispatcherPriority.Background`、100/200/500/1000ms）で数値更新は設定間隔どおり反映しつつ、リスト再構築および動的列ソート（`DlSpeed` / `UlSpeed` / `DlTotal` / `UlTotal` / `Duration`）は最大 **`400ms` 間隔**（`ListRebuildThrottleMs`）に集約する。
  - **操作中・非表示中の更新抑止**: マウスホイール（`PreviewMouseWheel`）・スクロール（`ScrollChanged`）から **600ms 間** に加え、マウスボタン押下中（`PreviewMouseDown` / `Mouse.LeftButton`・`RightButton == Pressed`）および右クリックメニュー表示中（`_isConnContextMenuOpen`）は UI 更新を完全にスキップし、ドラッグ開始時の引っかかりや右クリックのカクつきを防止する。さらに、コネクションタブが非表示（別タブ選択・最小化・非表示）の間は UI リスト再構築を遅延（`_needsUiSyncOnVisible` / `_hasPendingListRebuild`）し、再表示時に一括反映する。
  - **セルツールチップ**: `GridConnectionsCell_ToolTipOpening` で `Close` 列以外の空でないセル値のみ動的にツールチップを設定する。
- **複数選択・右クリックメニュー分離（列ヘッダ vs データ行）**:
  - `SelectionMode="Extended"`（`Ctrl` / `Shift` 複数選択、`Ctrl+A` 全選択、`Ctrl+C` 表示順 TSV コピー、ステータスバーへコピー件数通知）。
  - **列ヘッダ右クリック時**（`DataGridColumnAutoFitHelper` 共通メニュー）:
    1. `列サイズを自動調整` / `Auto-fit Column Width` / `自动调整列宽`: 対象列の幅を `FormattedText` で計測し、「表示中全行の最長テキスト幅（＋余白 `18px`、絵文字列は `28px`）」と「列名 + `▼` の幅（＋余白 `24px`）」の大きい方（`46..900px` にクランプ）へ調整。
    2. `全列サイズを自動調整` / `Auto-fit All Column Widths` / `自动调整所有列宽`: 全表示列に対して一括調整。
  - **データ行右クリック時のみ**（単一・複数行選択時。空白領域では非表示）:
    1. `コピー` / `Copy` / `复制`（右クリックした列のセル値。複数行選択時は同列を改行結合）
    2. `選択行を全てコピー (Ctrl+C)` / `Copy All Selected Rows (Ctrl+C)` / `复制所选整行 (Ctrl+C)`
    3. `すべて選択 (Ctrl+A)` / `Select All (Ctrl+A)` / `全选 (Ctrl+A)`
    4. `選択した接続を切断` / `Close Selected Connections` / `断开所选连接`
- **下部サマリーバー**:
  - 現在のアクティブ接続数、合計 DL/UL 速度、Mihomo 全体累計 DL/UL 量（`downloadTotal` / `uploadTotal`）、メモリ使用量（`memory`）を1行で表示する。

### 5.3 IPフィルタダイアログ (`ConnectionIpFilterDialog`, 420×480)
- **リアルタイム更新**: ダイアログ表示中も 1 秒タイマー（`DispatcherPriority.Background`）で現在接続中の全送信元 IP（`Inner` / IPv4 / IPv6）を取得し、新規 IP が検出されたら既存のチェック状態・スクロール位置・検索ボックスの絞り込み状態を維持したまま `Inner → IPv4 → IPv6` 順（`Inner` ランク0、IPv4 ランク1、IPv6 ランク2、同一ランク内は `Ordinal` 昇順）の正しい位置へ自動挿入する。
- **排他・複数選択ルール**:
  - 先頭に「全て（`All` / `全部`）」＋区切り線、その下に `Inner`、IPv4 アドレス一覧、IPv6 アドレス一覧を配置する。
  - 「全て」は単独選択のみ（チェックすると個別 IP のチェックがすべて自動解除される）。
  - 個別の `Inner` / IPv4 / IPv6 は複数選択上限なし（1つでもチェックすると「全て」が自動解除され、すべての個別チェックを外すと自動的に「全て」に戻る）。
  - チェックオンの行はダークブルーハイライト（背景 `#1C3347` / 枠線 `#2196F3` / 文字 `#66C2FF` SemiBold）で強調表示する。
  - 上部検索ボックスで IP リストを部分一致絞り込みでき、「確定（`Confirm` / `确定`）」押下で接続一覧へ即座に反映する（デフォルトは「全て」＝空セット）。

### 5.4 コネクション設定ダイアログ (`ConnectionColumnsDialog`, 540×560)
- 左ペイン「**アクティブ** / **Active** / **已启用**」（現在表示中の列・件数バッジ付き）と右ペイン「**利用可能** / **Available** / **可用**」（非表示の列・件数バッジ付き）の2ペイン構成。
- 各項目は角丸 `14` のピル型カード（左端グリップ `=`、中央ラベル、右端 `×` または `+` ボタン）で表示。
- **操作方法**:
  - **ドラッグ＆ドロップ**: カードの任意箇所（テキスト要素上を含む）を掴んでドラッグすると、カーソルに追従する半透明フローティングゴーストカード（背景 `#28384A` / 枠線 `#3794FF`）とドロップ挿入位置を示す青い水平ライン（`3px`）が表示され、上下端 `28px` 以内で自動スクロールする。ドロップ時に同ペイン内の並び替え、または左右ペイン間の追加・削除が確定する（アクティブ列は最低1列必須）。
  - **ボタン操作**: アクティブ側の `×` で利用可能へ移動、利用可能側の `+` でアクティブ末尾へ追加。
  - **下部ボタン**: 左端に「既定に戻す / Reset / 恢复默认」、右端に「保存 / Save / 保存」（確定して `AppSettings.ConnectionVisibleColumns` に永続化）と「キャンセル / Cancel / 取消」。

### 5.5 全体結合・起動終了シーケンス
- **起動時**: `settings.json` 復元 → ウィンドウ表示 → 過去ログ読込・ルーターグループ取得・mihomo 新版確認を並列実行 → アクティブプロファイルがあれば自動ロード → `tabs_session.json` 復元 → `AutoMonitor.Enabled == true` の場合は自動監視エンジン（§6）を自動起動。
- **言語切替時**: `LocalizationService.SetLanguage` → スピードテスト結果グリッドヘッダ更新 → `RefreshConnectionsLocalization()` → `RefreshAutoMonitorLocalization()` → `settings.json` 保存。
- **終了時**: `_rulesetDialog?.Close()` → `DisposeTrayIcon()` → `tabs_session.json`・`settings.json` 保存 → コネクションタイマー停止 → `_autoMonitorService?.FlushStateSave()` ＆ 自動監視エンジン・監視専用 `mihomo` プロセス停止 → スピードテスト用 `mihomo` プロセス停止 → ログ書込キューを最大2秒待機してフラッシュ。

---

## §6. 「自動監視」タブ・自動死活監視・フェイルオーバー機能（新規設計）

**この章のゴール**: メイン画面の 3 つ目のタブ「自動監視」として、複数プロファイルを横断するゼロダウンタイム指向のノード監視・即時退避・裏最適化エンジンおよび専用 UI を実装する。

### 6.1 概要と設計思想
MC2 ルーターの各ノードグループ（`Manual`, `YouTube`, `Google`, `AI`, `GitHub`, `Chat`, `Twitter(X)` 等）に対して、以下の体験を省通信量（目安 **20〜25 MB/日・約 0.6〜0.75 GB/月**）で提供する。
1. **常時ホットスタンバイ**: 異常が起きてから候補を探すのではなく、裏側で常に「確実に生きている高品質な予備ノード（2〜3 件）」を待機させておく。
2. **パッシブ異常検知 ＋ 高頻度死活チェック**: 日常の実トラフィック（`/connections`）の停滞・急落を 0 KB で常時監視しつつ、時間帯別（昼 / 夜ピーク）の軽量並列 Ping で死活を確認する。
3. **リトライなし即時退避 → 裏最適化 → 本切替**: NG を検知した瞬間に待ち時間 0 秒でスタンバイ先頭へ退避してネットを即復旧させ、裏側で全プロファイルの指定地域ノードから品質テストを行い、退避先より明確に優れる場合のみ本切替する。

### 6.2 専用マージ Mihomo インスタンス（`AutoMonitorMihomoService`）
「スピードテスト」タブ（単一プロファイル計測）の `LocalMihomoService` とはプロセス・ポート・作業ディレクトリを完全に分離する。
- **ポート帯**:
  - 直列・速度テスト用 `mixed-port`: **`17950`**（グループ `MON_GROUP`）
  - 並列 Ping 用ワーカーポート: **`17951`〜`17998`**（最大 48 本、`MON_IN_{w}` → `MON_GROUP_{w}`）
  - 外部コントローラー API: **`127.0.0.1:19091`**（専用ランダム Secret）
- **プロセス競合防止と複数プロファイル統合**:
  - `LocalMihomoService.KillOrphanedLocalMihomo`（同一パス終了）と競合しないよう、`mihomo.exe` を作業ディレクトリ `tools\monitor_runtime_cache\mihomo_monitor.exe` に別名コピー（サイズ・更新日時が異なる時のみ自動同期）して独立起動する。
  - アプリ登録・キャッシュ済みの**全プロファイル**（`yaml\sub_{hex}.yaml`）を `sub_0.yaml`, `sub_1.yaml`, ... としてコピーし、Mihomo ネイティブの複数 `proxy-providers` として読み込む（自前 YAML パースを行わない）。
  - 複数プロファイル登録時は各プロバイダに `override.additional-suffix: " [{プロファイル名}]"` を付与してノード名衝突を回避し、ルーター側の `all` ノード名とは `ResolveLocalNodeName`（完全一致 → サフィックス除去一致 → 部分一致）で双方向解決する。
  - プロファイル更新時は監視専用 mihomo をリロードする。
- **手動テストとの排他制御**:
  - スピードテスト実行中（`_runningTab != null`）は帯域競合とルーター `Final` 切替の衝突を避けるため、自動監視のアクティブプローブおよび品質テストを自動一時停止し、測定完了後に再開する（パッシブ監視のみ継続可）。

### 6.3 3層ハイブリッド監視・フェイルオーバーエンジン（`AutoMonitorService`）

#### (a) 監視対象グループの解決と重複排除
- 監視有効なグループ一覧についてルーター `GET /proxies` から現在選択ノード（`now`）を取得する。
- `now` が `DIRECT` / `REJECT`、または他のグループ名（例: `🎯 Main Proxy`）を指しているグループはスキップし、**実ノードが直接割り当てられているグループ**のみを監視対象とする（例: `Google` 等が `Main Proxy` を指し、`Main Proxy` が `Manual` を指している場合、実質的に `Manual` のみが監視対象）。
- 複数グループが同一の実ノードを参照している場合、同一サイクル内のプローブ結果をノード名キャッシュで共有し、二重計測を防ぐ。

#### (b) Layer 1: パッシブ・トラフィック監視（常時・0 KB）
- ルーター `GET /connections` を LAN 内で定期ポーリング（通常時間帯 `3秒` / 夜間ピーク `2秒` 間隔）。外部通信量は **0 KB**。
- 監視対象グループごとに、直近 30 秒の DL/UL 速度の移動平均とアクティブ接続推移をメモリ上で学習・追跡する。
- 以下のいずれかを検知した瞬間に、該当ノードに対する **Layer 2（即時死活チェック）** を割り込み発火する（クールダウン `PassiveTriggerCooldownSec = 30` 秒間は連打を抑止）：
  1. **ストール検知**: 対象ノードで新規接続が連続発生、またはアップロード通信（`≥ 1 KB/s`）が発生しているにもかかわらず、`5秒` 連続でダウンロードが極小（`< 2 KB/s`）のまま停滞。
  2. **転送中急落検知**: 直近まで高速受信（`≥ 1.0 MB/s`）していた接続が切断されないまま、移動平均の `15%` 以下かつ `< 0.2 MB/s` の状態が `5秒` 連続で継続。
- ※ 無通信（アイドル状態）は正常とみなし発火させない。

#### (c) Layer 2: グループ別ターゲット特化・高頻度死活監視
- **対象**: 現在使用中のアクティブノード ＋ 各グループのスタンバイプール（上位 2〜3 ノード）。
- **グループ別並列エンドポイント**（2〜3 拠点を並列実行、タイムアウト既定 `3000ms`、1回あたり約 2〜3 KB）:
  | グループ | チェック1（基準） | チェック2（サービス固有 / 汎用） |
  |---|---|---|
  | `Manual`（その他汎用含む） | `http://www.gstatic.com/generate_204` | `https://cp.cloudflare.com/generate_204` ＋ `http://captive.apple.com/hotspot-detect.html` |
  | `YouTube` | `http://www.gstatic.com/generate_204` | `https://www.youtube.com/generate_204` (GET 204) |
  | `Google` | `http://www.gstatic.com/generate_204` | `https://www.google.com/generate_204` (GET 204) |
  | `AI` | `http://www.gstatic.com/generate_204` | `https://gemini.google.com/robots.txt` (HEAD) |
  | `GitHub` | `http://www.gstatic.com/generate_204` | `https://github.com/robots.txt` (HEAD) |
  | `Chat` | `http://www.gstatic.com/generate_204` | `https://api.telegram.org` (HEAD) |
  | `Twitter(X)` | `http://www.gstatic.com/generate_204` | `https://x.com/robots.txt` (HEAD) |
  *(※ HTTP 200〜499 の応答受信は到達成功扱いとし、接続エラー・DNS失敗・タイムアウト・5xx を失敗とする。サービス固有グループでは Cloudflare / Apple への Ping は行わない。)*
- **判定基準**:
  - 全エンドポイント失敗 → **`DEAD`**
  - `gstatic` は成功するがサービス固有エンドポイントが失敗 → **`SERVICE_NG`**
  - 応答時間が遅延異常しきい値（既定 **`1200 ms`**）を超過 → **`HIGH_LATENCY`**
- **スタンバイ鮮度維持**: スタンバイプール内のノードが `DEAD` / `SERVICE_NG` になった場合は即座にプールから除外し、残数が `1` 件以下になったら裏側で自動補充スキャンを起動する。

#### (d) Layer 3: 2段階フェイルオーバー ＆ 品質再選定（緊急退避 → 裏最適化 → 本切替）
1. **Step 1: 緊急退避（リトライなし・0秒切替）**
   - アクティブノードが `DEAD` または `SERVICE_NG` となった瞬間、そのノードを **`DeadBlacklistMinutes = 10` 分間ブラックリスト入り**させ、リトライ待ちを行わず事前に生存確認済みの**スタンバイプール先頭ノードへ即座にルーター切替**（`RouterApiService.AssignNodeAsync`）を実行する。スタンバイプールが空の場合は `FindEmergencyAliveNodeAsync` により優先条件順に並列 Ping で生存ノードを緊急探索して切替する。
   - `Manual` グループの場合は既存仕様通り `Main Proxy` も連動切替される。
   - 切替直後に旧ノードのアクティブ接続を切断（`CloseGroupConnectionsAsync`、オプション ON 時）し、`MainWindow.SyncRouterGroupCurrentNode` で右ペイン UI を即時同期する。
2. **Step 2: 裏側での地域候補品質テスト ＆ 事前判定キャッシュ（YouTube CN / AI アンロック）**
   - 緊急退避の完了直後、および定期リフレッシュ時に実行する。
   - **グループ固有の事前判定要件（`ResolveCapabilityRequirements`）**:
     - `YouTube` グループ: YouTube Region CN（`https://www.youtube.com/premium` で判定）のノードを優先。全滅時は `IsYouTubeCnDepleted = true`（UI 警告表示）として通常ロジックへフォールバック。
     - `AI` グループ: Gemini（`https://gemini.google.com/`）かつ Antigravity（`https://antigravity.google/`）両方 `OK` のノードが必須。
     - `Manual` グループ: ルーター上で `YouTube` / `AI` グループが `Main Proxy` を参照している場合、それぞれの要件を継承する。
     - 判定結果は `NodeCapabilityRecord` として各設定日数（既定 `7` 日）キャッシュされ、未判定・期限切れ分のみ並列更新する。
   - 優先条件（`Condition 1` → 全滅時 `Condition 2` → `Condition 3` …）に合致する**全プロファイルのノード群**（現在の退避先ノードを含む、ブラックリスト中ノードは除外）を抽出。
   - まず全候補へグループ別並列 Ping を実行し、生存かつ遅延異常しきい値内のノードを遅延昇順にソート。
   - 上位候補（既定 上位 **`5`** ノード）に対し**マイクロ速度テスト**（既定 URL `https://speed.cloudflare.com/__down?bytes=1048576`、上限 **`0.5〜1.0 MB`** 既定 `0.5 MB`、最大 **`3秒`** で途中打ち切り）を実施し、応答速度と DL 速度を計測する。
   - 品質スコア算出（参考式）: `Score = (AvgSpeedMbs * 100.0) - (LatencyMs * 0.15)`。
3. **Step 3: 快適ライン判定 ＆ 本切替（アップグレード）**
   - 現在の退避先ノードが **快適ライン（応答 `≤ 800 ms` かつ DL 速度 `≥ 2.0 MB/s`）** を満たしている場合は、通信の二度切れを防ぐため本切替をスキップし、そのまま維持する。
   - 快適ライン未満の場合、最良候補が退避先より以下のいずれかを満たすときのみ本切替を実行する：
     - DL 速度が **+30% 以上 かつ +2.0 MB/s 以上** 高い
     - 応答速度が **150 ms 以上** 短縮（かつ DL 速度が退避先の `80%` 以上を維持）
   - 品質テストの結果上位 **2〜3 ノード**（現在使用中ノードを除く）をそのまま**次期のホットスタンバイプール**として格納する。
   - **クールダウン**: 同一グループへの過剰な切替を防ぐため、切替後 **`15分`**（設定可）は遅延・速度理由の再切替を抑制する（`DEAD` / `SERVICE_NG` 時はクールダウン中でも即退避）。

### 6.4 時間帯別スケジュール（昼夜自動切替）
| パラメータ | 通常時間帯（既定 `01:00〜19:00`） | 夜間ピーク（既定 `19:00〜01:00`） |
|---|---|---|
| パッシブ監視（`/connections`） | 3秒おき（0 KB） | 2秒おき（0 KB） |
| 高頻度死活監視（アクティブ＋スタンバイ） | 5分おき | **1分おき** |
| スタンバイ品質リフレッシュ（マイクロ速度含む） | 3時間おき | **1時間おき** |

### 6.5 データモデル（`Models/AutoMonitorConfig.cs` / `AutoMonitorState.cs`）
- **`AutoMonitorConfig`**（`settings.json` 永続化対象、`AppJsonContext` 登録）:
  - `Enabled(bool=false)`, `PeakStartHour(int=19)`, `PeakEndHour(int=1)`
  - `NormalPingIntervalSec(int=300)`, `PeakPingIntervalSec(int=60)`
  - `NormalRefreshIntervalMin(int=180)`, `PeakRefreshIntervalMin(int=60)`
  - `YouTubeRegionCheckIntervalDays(int=7)`, `GeminiUnlockCheckIntervalDays(int=7)`, `AntigravityUnlockCheckIntervalDays(int=7)`（各 Clamp `1..90`）
  - `PassivePollNormalSec(int=3)`, `PassivePollPeakSec(int=2)`, `PassiveStallSeconds(int=5)`
  - `DeadTimeoutMs(int=3000)`, `MaxLatencyMs(double=1200)`, `ComfortMaxLatencyMs(double=800)`, `ComfortMinSpeedMbs(double=2.0)`
  - `MicroSpeedMaxMb(double=0.5)`, `MicroSpeedTimeoutSec(int=3)`, `MicroSpeedTopN(int=5)`, `MicroSpeedUrl(string="https://speed.cloudflare.com/__down?bytes=1048576")`
  - `StandbyPoolSize(int=2)`, `CooldownMinutes(int=15)`, `CloseConnectionsOnSwitch(bool=true)`, `FallbackToBestAliveOnAllSlow(bool=true)`
  - `DefaultConditions(List<FailoverCondition>)`（既定2条件: `[HK,JP,SG,TW]` → `[US,KR,SEA,OTHER]`）, `GroupRules(List<MonitorGroupRule>)`
- **`MonitorGroupRule`**: `GroupName(string)`, `Enabled(bool=true)`, `UseCustomConditions(bool=false)`, `CustomConditions(List<FailoverCondition>)`。
- **`FailoverCondition`**: `Regions(List<string>)`（`HK/JP/TW/SG/KR/US/SEA/OTHER` の OR）, `MultiplierTag(TagFilterMode=Exclude)`, `Ipv6Tag(TagFilterMode=Any)`, `IncludeKeywords(string="")`, `ExcludeKeywords(string="")`。
- **`AutoMonitorGroupStatus`**（UI バインド用・Observable）: `GroupName`, `CurrentNode`, `HealthState(OK/HIGH_LATENCY/SERVICE_NG/DEAD/SKIPPED)`, `LiveDlSpeedText`, `LastPingMs`, `LastSpeedMbs`, `StandbyNodesSummary`, `LastCheckedAt`。
- **`AutoMonitorEventEntry`**: `Timestamp`, `GroupName`, `EventType(Failover/Upgrade/Alert/Refresh/Info)`, `FromNode`, `ToNode`, `Reason`, `TrafficMb`。
- **`AutoMonitorSnapshot`（`auto_monitor_state.json` 永続化、`AppJsonContext` 登録）**: `RetentionHours=6.0`（6時間自動期限切れ）。当日累計通信量（`TodayTrafficMb`, `TodayPingTrafficMb`, `TodaySpeedTestTrafficMb`, `TodayGroupTrafficMb`）・稼働カウンタ（`TodayCheckCount`, `TodayFailoverCount`, `TodayUpgradeCount`、日付変更でリセット）、6時間以内の `Groups` / `NodeEvaluations` / `CooldownUntilUtc` / `BlacklistUntilUtc` / `Events`（最大300件） / `Logs`（最大500件）、および週次キャッシュ `NodeCapabilities`（最大設定日数+7日保持）・`IsYouTubeCnDepleted` を保存・復元する。

### 6.6 「自動監視」タブ UI 構成（`Views/Controls/AutoMonitorControl.xaml`）
1. **上部コントロールバー**:
   - 自動監視 ON/OFF トグルスイッチ、現在モードバッジ（`通常時間帯` / `夜間ピーク`）、処理状態テキスト（`TxtMonitorStatus`）、YouTube CN 枯渇警告バッジ（`BadgeNoYtCn`）、`[今すぐチェック]` ボタン、`[スタンバイ補充]` ボタン、当日累計消費通信量表示（例: `本日通信量: 4.8 MB`）。
2. **グループ別ライブ監視ボード（上段 DataGrid）**:
   - 列: `監視ON(CheckBox)` / `グループ` / `現在ノード` / `状態` / `実DL速度` / `最終Ping` / `最終速度` / `スタンバイ候補(1位・2位)` / `最終確認`。
   - `DataGridColumnAutoFitHelper` による列ヘッダクリック3状態ソート（降順▼→昇順▲→なし）および列ヘッダ右クリックの列幅自動調整に対応。
3. **設定・優先条件エディタ（中段・左右分割）**:
   - 左: 昼夜時間帯・監視間隔・遅延異常/快適ライン・マイクロ速度上限・スタンバイ数・クールダウン・**事前判定キャッシュ有効日数（YouTube Region / Gemini / Antigravity）**・接続切断 ON/OFF 等の設定。
   - 右: 共通ルール／選択グループのフォールバック優先条件リスト（`Condition 1, 2, 3...`）。`↑`/`↓` 並び替え、地域トグルボタン群（`HK`〜`OTHER`）、`×2`・`IPv6` の3状態（除外/問わない/必須）、キーワード絞込・除外欄。
4. **切替・監視イベント履歴 ＆ 自動監視ログ（下段）**:
   - イベント履歴グリッド（時刻、種別、グループ、旧ノード → 新ノード、理由、消費通信量、`DataGridColumnAutoFitHelper` 対応）。
   - 自動監視ログ一覧（`ListMonitorLogs`、自動スクロール・Ctrl+C コピー対応）＋クリアボタン（`BtnClearMonitorLogs`）。

---

## §7. 現時点での未実装・仮実装（TODO）リスト

コード内の `TODO/FIXME/NotImplemented` は **0件**。以下は「コード上確認できない/存在しない」項目。

| # | 項目 | 状況 | 移植時の対応 |
|---|---|---|---|
| 1 | 独自YAMLパーサー・プロトコル別パラメータ検証・不正ノードスキップ | **存在しない**（mihomo 任せ） | mihomo 継続なら不要。mihomo を使わない設計にする場合は全面新規（Shadowsocks/VMess/VLESS/Trojan/Hysteria2等のプロキシ実装）で規模極大 |
| 2 | URIスキーム(`vmess://`等)/Base64購読のデコード | 存在しない | 必要なら新規 |
| 3 | YouTube Premium 判定 | 存在しない（地域判定のみ） | 仕様化されていないため要件確認 |
| 4 | Telegram DC1〜DC5 個別測定（DC別URL一覧/自動巡回） | 存在しない（1URL・DC推定表示のみ） | 必要なら DC別メッセージURLの管理とDC別ループを新規実装 |
| 5 | 汎用リトライ（指数バックオフ等） | 存在しない | 必要なら新規 |
| 6 | 結果「比較（diff）」機能 | 存在しない（2ペイン表示のみ） | 2ペイン表示を実装 |
| 7 | Mihomo 実行ファイルのハッシュ/署名検証 | 存在しない | セキュリティ上の補完を検討（要確認） |
| 8 | ルーターSecretの暗号化保存 | 平文保存 | 補完を検討 |
| 9 | プロファイルの並べ替え / YAMLキャッシュ削除 / 削除確認 | 存在しない | 現仕様通りで可 |
| 10 | `MihomoPath` の UI 編集 | 不可（自動保存のみ） | 現仕様通りで可 |
| 11 | 設定/ログ保存失敗の通知 | 例外握りつぶし | 現仕様通りで可 |
| 12 | Windows固有部分: DWMダーク化・白フラッシュ防止, `StrCmpLogicalW`, Emoji.Wpf, WebView2, `Process.MainModule` による同一パスの mihomo 終了 | WPF/Win32依存 | クロスプラットフォーム対応時は代替実装（自然順比較は自前、プロセス終了はOS別） |
| 13 | `mihomo.exe` 前提（Windows amd64 アセット選択固定） | Windows限定 | Avalonia でLinux/macOSを対象にする場合はアセット選択・実行名を拡張（新規） |
| 14 | 一部ログ文言のローカライズ漏れ（`[Cookie]`, `[事前解析]`, `DL時間：`, `スレッドN:`, `合計:`, `DC{n}ダウンロード計測中...` 等） | 日本語固定 | 移植時にリソース化（任意） |
| 15 | `CUSTOM_URL` の最大バイト数が `CloudflareMaxBytes`(3MiB) 流用 | 仮実装的挙動 | 仕様として固定するか専用定数化 |
| 16 | `Status` ソートが rank 順ではなく文字列順 | 元実装の挙動 | 仕様通り再現するか rank 順へ修正するか要確認 |
| 17 | コネクションタブの列幅永続化 | **未実装**（表示列リスト `ConnectionVisibleColumns` のみ永続化、列幅は起動時既定値・右クリック自動調整で変更） | 必要なら `Dictionary<string, double>` で列幅保存を追加 |

---

## 付録A. 計測モード一覧

| Tag | 表示名(ja) | 既定URL | URL欄 | IPモード可否 | 実行形態 |
|---|---|---|---|---|---|
| `PING_204` (既定) | Gstatic Ping (204) | `http://www.gstatic.com/generate_204` | 編集可 | 全可 | 並列 |
| `GOOGLE_SPEED` | Google Speed Test | `https://www.google.com/` | 編集可 | 全可 | 直列 |
| `YT_REGION` | YouTube Region | `https://music.youtube.com/` | 読取専用 | 全可 | 並列 |
| `YT_SPEED` | YouTube Speed Test | `https://www.youtube.com/watch?v=gd6l71tK6PY` | 編集可 | 全可 | 直列 |
| `GEMINI` | Gemini Unlock | `https://gemini.google.com/` | 読取専用 | 全可 | 並列 |
| `ANTIGRAVITY` | Antigravity Unlock | `https://antigravity.google/` | 読取専用 | 全可 | 並列 |
| `GITHUB` | GitHub Speed Test | `https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe` | 編集可 | IPv4のみ | 直列 |
| `TWITTER` | Twitter(X) Speed Test | `https://x.com/` | 編集可 | IPv4のみ | 直列 |
| `TELEGRAM` | Telegram Speed Test | `https://t.me/DC_Speed_Test/68` | 編集可 | 全可 | 直列 |
| `CLOUDFLARE` | Cloudflare Speed Test | `https://speed.cloudflare.com/__down?bytes=5000000` | 編集可 | 全可 | 直列 |
| `CUSTOM_URL` | Custom Speed Test | なし | 編集可 | DUALのみ | 直列 |

---

## 付録B. 定数・正規表現一覧

### B.1 主要定数
| 定数 | 値 |
|---|---|
| mihomo mixed-port(直列用) | 17890 |
| ワーカー用ポート | 17891〜17938 (48本) |
| mihomo API | `127.0.0.1:19090` |
| MC2 Zashboard URL | `http://192.168.50.1:9990/ui/zashboard/#/` |
| コネクション クローズ履歴保持上限 | `500` 件（`MaxClosedConnections`） |
| コネクション 既定更新間隔 / 選択可能値 | `1000` ms / `100`, `200`, `500`, `1000` ms |
| コネクション 操作中の更新抑制時間 | `600` ms（ホイール・スクロール・マウス押下中・右クリックメニュー表示中） |
| コネクション リスト再構築・動的ソート間引き間隔 | `400` ms（`ListRebuildThrottleMs`） |
| セレクタグループ | `TEST_GROUP`, `TEST_GROUP_0`〜`_47` |
| 最大並列 / 既定並列 | 48 / 12 |
| 計測クライアント 接続タイムアウト | 3秒 |
| 購読DL タイムアウト | 接続10秒 / 全体25秒 |
| 購読 User-Agent | `clash-verge/v1.7.7` |
| ブラウザ UA | Chrome/131.0.0.0 (Windows NT 10.0; Win64; x64) |
| `DirectMaxTimeSeconds` | 12.0 |
| `YtMaxDurationSeconds` / `YtTargetMaxBytes` | 5.0 s / 35MiB |
| `BufferSize` | 65536 |
| Telegram: 目標量 / 最大時間 / チャンク / 並列 / 窓 | 10MiB / 12s / 512KiB / 4 / 1.0s |
| Gemini/Antigravity 未対応国 | CN,CHN,RU,RUS,BY,BLR,KP,PRK,IR,IRN,SY,SYR,CU,CUB |
| UI ログ保持 / 削除トリガ | 3000 行 / 3300 行超 |
| ログファイル保持 | 30日 |
| ログ起動時読込 | 最大3000行 |
| DoHキャッシュ / Emojiパースキャッシュ | 5分・最大2048件 / 最大2048件 |
| 単位 | MB = 1048576 bytes、速度 = MB/s |
| 自動監視用 mihomo 実行ファイル / ポート（直列 / 並列 / API） | `tools\monitor_runtime_cache\mihomo_monitor.exe` / `17950` / `17951`〜`17998` / `127.0.0.1:19091` |
| 自動監視 夜間ピーク時間帯（既定） | `19:00`〜`01:00` |
| 自動監視 異常遅延 / 快適ライン（既定） | 異常 `> 1200 ms` / 快適 `≤ 800 ms` かつ `≥ 2.0 MB/s` |
| 自動監視 マイクロ速度上限 / タイムアウト / 上位件数 | `0.5 MB` / `3 s` / 上位 `5` ノード |
| 自動監視 スタンバイ枠数 / クールダウン | `2` ノード / `15` 分 |
| 自動監視 NGブラックリスト / パッシブ連打抑止 | `10` 分（`DeadBlacklistMinutes`） / `30` 秒（`PassiveTriggerCooldownSec`） |
| 自動監視 状態キャッシュ保持 / 履歴上限 | `6.0` 時間（`RetentionHours`） / イベント `300` 件・ログ `500` 件 |
| ルールセット `.mrs` 逆変換タイムアウト | `30` 秒（`ConvertTimeout`） |
| Telegram DC1/2/4/5 既定URL | `https://t.me/DC_Speed_Test/65`, `66`, `67`, `68`（既定は DC5 `68`） |

### B.2 Telegram DC 推定 IP プレフィックス（先頭一致、上から順に評価）
評価順が重要（DC4 の `149.154.167.9` を DC2 の `149.154.167.` より先に判定）。

| DC | IPv4 プレフィックス | IPv6 プレフィックス |
|---|---|---|
| 5 | `91.108.56.` `91.108.57.` `91.108.58.` `91.108.59.` | `2001:b28:f23f:f005:` |
| 1 | `149.154.175.5` | `2001:b28:f23d:f001:` |
| 3 | `149.154.175.1` | `2001:b28:f23d:f003:` |
| 4 | `149.154.167.9` `91.108.4.` | `2001:67c:4e8:f004:` |
| 2 | `149.154.167.` `149.154.164.` `149.154.165.` `149.154.166.` | `2001:67c:4e8:f002:` |

### B.3 通信量倍率 (`RegionMatcher.GetTrafficMultiplier`)
ノード名から課金倍率を推定。null/空→1.0。以下を順に試し、最初の有効値(0.1 ≤ 値 ≤ 20.0)を返す。全角数字(０-９)・全角小数点(．)は半角へ正規化。
1. 記号接頭 `[×✕✖＊*]\s*(数字(.数字)?)`（後続が数字でない）
2. 英字接頭 `(?<![A-Za-z])[xX]\s*数字`（後続が英数字でない）
3. 接尾 `(?<![A-Za-z0-9])数字\s*[×xX✕✖＊*]`（後続が英数字でない）
4. `数字\s*倍`
5. 文字列「二倍」→2.0、「三倍」→3.0、「半倍」→0.5。それ以外 1.0。
`HasNonUnitMultiplier(m)` = 有限 ∧ >0 ∧ `|m−1| ≥ 0.001`。詳細文言の通信量 `FormatDetailTraffic(rawMb, node, fmt)` = `"{raw} MB"`、倍率≠1 なら実課金量(raw×倍率)を併記（リソース `Detail_TrafficWithActualFmt`）。

### B.4 地域ボタン用ノード名判定 (`RegionMatcher.IsMatch`, 大小無視)
- HK=`香港|HK|Hong\s*Kong|🇭🇰`
- JP=`日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵`
- TW=`台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼`
- SG=`新加坡|狮城|獅城|SG|Singapore|🇸🇬`
- KR=`韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷`
- US=`美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸`
- SEA=`马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩`
- X2=`(?:[×xX✕✖＊*]\s*[2２](?:\.0)?|[2２](?:\.0)?\s*[×xX✕✖＊*]|[2２]倍|二倍)(?![0-9０-９])`
- IPV6=`(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))`
- OTHER = HK/JP/TW/SG/KR/US/SEA のいずれにも該当しない。未知キー→false。

---

## §8. WinUI 3 移植詳細仕様・落とし穴回避ガイド

**この章のゴール**: 現行 WPF 版（`net11.0-windows`）から WinUI 3（Windows App SDK / Unpackaged ポータブル）へ移植する際、WPF 固有の癖によるビルドエラーや実行時クラッシュを回避し、1 ステップずつ検証しながら確実に移植を完了させるための具体設計を示す。

### 8.1 プロジェクト構成・ポータブル要件

#### `.csproj` 設定（Unpackaged + 自己完結 + 実行ファイル基準）
- **必須プロパティ**:
  - `<OutputType>WinExe</OutputType>`
  - `<TargetFramework>` は使用する .NET / Windows App SDK がサポートする Windows TFM を指定（例: `net10.0-windows10.0.22621.0` 等、**【要確認】現行 `net11.0-windows` に対する Windows App SDK 対応状況**）
  - `<TargetPlatformMinVersion>10.0.17763.0</TargetPlatformMinVersion>`
  - `<UseWinUI>true</UseWinUI>`
  - `<EnableMsixTooling>true</EnableMsixTooling>`（Unpackaged でもビルドターゲット解決に必要）
  - `<WindowsPackageType>None</WindowsPackageType>`（MSIX 非パッケージ・ポータブル実行の必須設定）
  - `<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>`（ランタイム未導入環境での自己完結実行）
  - `<RuntimeIdentifier>win-x64</RuntimeIdentifier>`（または `<RuntimeIdentifiers>win-x64</RuntimeIdentifiers>`）
  - `<Nullable>enable</Nullable>` / `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` / `<SatelliteResourceLanguages>ja;en;zh-Hans</SatelliteResourceLanguages>`
  - `<ApplicationIcon>MC2CheckerGui.ico</ApplicationIcon>`
  - **禁止設定**: `<UseWPF>true</UseWPF>` および `<UseWindowsForms>true</UseWindowsForms>` は完全削除する。
- **単一ファイル発行（`PublishSingleFile`）の注意**:
  - `WindowsAppSDKSelfContained=true` + `WindowsPackageType=None` は Windows App SDK のネイティブ DLL / `.pri` リソース群を含むため、WPF 版の `PublishSingleFile=true` とそのまま組み合わせると起動失敗・リソース解決失敗を起こす場合がある。ポータブル配布は **自己完結フォルダ配布（`SelfContained=true`, `WindowsAppSDKSelfContained=true`）** を基本とし、単一ファイル化が必要なら `IncludeNativeLibrariesForSelfExtract` 等の動作検証を必須とする【要確認】。
- **ポータブルパス基準**:
  - `Directory.GetCurrentDirectory()` や `ms-appx:///` には依存せず、**`AppContext.BaseDirectory`** を基準に `settings.json`, `tools\`, `yaml\`, `logs\` を解決する（`SettingsService`, `LogFileService`, `ToolDownloadService`, `YouTubeCookieService` 等の現行仕様をそのまま維持）。

#### NuGet パッケージ構成
| パッケージ | 現行 WPF 版 | WinUI 3 版の方針 |
|---|---|---|
| `Emoji.Wpf` (`0.3.4`) | 使用 | **完全撤廃**（WinUI 3 標準 `TextBlock` が DirectWrite で `Segoe UI Emoji` をネイティブカラー描画するため不要） |
| `Microsoft.Web.WebView2` (`1.0.4370.26`) | 使用 | **撤廃**（`Microsoft.WindowsAppSDK` 同梱の `Microsoft.UI.Xaml.Controls.WebView2` および `Microsoft.Web.WebView2.Core` を使用） |
| `WTelegramClient` (`4.4.13`) | 使用 | **そのまま再利用**（UI 非依存） |
| `YoutubeExplode` (`6.6.4`) | 使用 | **そのまま再利用**（UI 非依存） |
| `Microsoft.WindowsAppSDK` | なし | **新規追加**（WinUI 3 コア・`WebView2`・`AppWindow`・`DispatcherQueue` 提供） |
| `Microsoft.Windows.SDK.BuildTools` | なし | **新規追加** |

---

### 8.2 WPF → WinUI 3 クラス・API 1対1 置換マッピング表

実コード（`App.xaml.cs`, `MainWindow.*.cs`, `Views/Controls/*`, `Views/Dialogs/*`, `Services/*`, `Helpers/*`）で使用されている WPF / Win32 固有要素のみを対象とする。

| 現行 WPF 実装 | 対象箇所 | WinUI 3 置換先・実装方針 |
|---|---|---|
| `Dispatcher` / `Dispatcher.InvokeAsync` / `DispatcherTimer` | `MainWindow.*.cs`, `ResultPaneControl`, `YouTubeCookieService`, `AppDialog` | **`Microsoft.UI.Dispatching.DispatcherQueue`** / **`DispatcherQueueTimer`**。`MainWindow` 初期化時に `_dispatcherQueue = this.DispatcherQueue;` をキャッシュし、別スレッドからは `_dispatcherQueue.TryEnqueue(() => ...)` で UI 更新する。`async` 処理を待つ必要がある場合（`YouTubeCookieService.TrySilentRefreshAsync` 等）は `TaskCompletionSource` でラップして `TryEnqueue` 内で完了させる。 |
| `Application.OnStartup` / `DispatcherUnhandledException` / `OnExit` | `App.xaml.cs` | `OnLaunched(LaunchActivatedEventArgs args)` で設定読込・言語設定・`MainWindow` 生成＆`Activate()`。未処理例外は `this.UnhandledException += (_, e) => { e.Handled = true; ... }` に加え、`AppDomain.CurrentDomain.UnhandledException` と `TaskScheduler.UnobservedTaskException` を捕捉する。終了時ログフラッシュは `MainWindow.Closed` で実行。 |
| `Window` / `WindowInteropHelper` / `WM_ERASEBKGND` / `DWMWA_USE_IMMERSIVE_DARK_MODE` / `DWMWA_CAPTION_COLOR` / `DWMWA_CLOAK` | `AppDialog.AttachDarkWindowChrome`, `MainWindow.xaml.cs` | **`Microsoft.UI.Xaml.Window`** + **`WinRT.Interop.WindowNative.GetWindowHandle(this)`** + **`Microsoft.UI.Windowing.AppWindow`**（`AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd))`）。<br>・サイズ・位置・最小サイズ・最大化/リサイズ制御: `OverlappedPresenter`（Win11 では `PreferredMinimumWidth`/`PreferredMinimumHeight` または `WM_GETMINMAXINFO` サブクラス化）、`AppWindow.MoveAndResize(new RectInt32(x, y, w, h))`。<br>・ダークタイトルバー: ルート要素に `RequestedTheme="Dark"` を設定し、`AppWindow.TitleBar.BackgroundColor = Color.FromArgb(255, 0x1E, 0x1E, 0x1E)` / `ForegroundColor` / `InactiveBackgroundColor` 等を設定（未対応 OS 環境向けに既存の `DwmSetWindowAttribute(DWMWA_USE_IMMERSIVE_DARK_MODE=20)` 併用も可）。<br>・白フラッシュ防止: コンストラクタで `DWMWA_CLOAK=1` 設定＋ルート `Grid` 背景 `#1E1E1E`（および `WM_ERASEBKGND` フック維持）、初回 `Activated` または `Content.Loaded` 後に `DwmFlush()` + `DWMWA_CLOAK=0` で表示。 |
| `System.Windows.Forms.NotifyIcon` / `ContextMenuStrip` | `MainWindow.TrayIcon.cs` | `UseWindowsForms` 撤廃に伴い、**Win32 `Shell_NotifyIconW`（`NativeMethods` へ `NOTIFYICONDATAW` + ウィンドウサブクラス化 `WM_APP + 1` コールバック追加）** または軽量トレイパッケージ（`H.NotifyIcon.WinUI` 等）で置換。左クリック/ダブルクリックで `AppWindow.Show()` + `OverlappedPresenter.Restore()` + `SetForegroundWindow(hwnd)`。最小化検知は `AppWindow.Changed` で `e.DidPresenterChange && presenter.State == OverlappedPresenterState.Minimized` を判定し `AppWindow.Hide()`。×ボタン格納は `AppWindow.Closing += (_, e) => { if (!_isExitingApplication) { e.Cancel = true; HideToTray(true); } };`。 |
| `MessageBox` / 自作モーダル `AppDialog`（`Window.ShowDialog()`） | `Views/Dialogs/AppDialog.cs` | WinUI 3 には `Window.ShowDialog()` が無い。汎用確認/通知ダイアログは **`ContentDialog`** へ置換する。<br>・**必須**: `dialog.XamlRoot = owner.Content.XamlRoot` を設定（`Loaded` 前は `null` のためガード必須）。<br>・**同時表示制限回避**: WinUI 3 は `ContentDialog` を同時に 2 つ開くと `COMException` でクラッシュするため、`AppDialog` 内に `private static readonly SemaphoreSlim DialogLock = new(1, 1);` を設けて直列化する。<br>・**Enter/Esc 対応**: `PrimaryButtonText` / `SecondaryButtonText` / `CloseButtonText` と `DefaultButton = ContentDialogButton.Primary` を使用。`SavePromptChoice` 等の 4 択や独自ショートカット（`N` キー等）は `ContentDialog` 内 `Content` にカスタムパネル＋`KeyDown` で対応するか、子 `Window`（モーダル風オーナー無効化 `EnableWindow(ownerHwnd, false)`）を使う。 |
| サブダイアログ（`RulesetDialog`, `YouTubeCookieDialog`, `ConnectionColumnsDialog`, `ConnectionIpFilterDialog`, `RouterGroupPickerDialog`, `TelegramSetupDialog`） | `Views/Dialogs/*.cs` | 複雑なレイアウトや一覧・WebView2 を持つダイアログは **`Window`（子ウィンドウ）** として実装する。親ウィンドウの操作をブロックしたい場合は Win32 `EnableWindow(ownerHwnd, false)` → 閉じるときに `EnableWindow(ownerHwnd, true)` + `SetForegroundWindow(ownerHwnd)` を行う。 |
| `Microsoft.Win32.OpenFileDialog` / `SaveFileDialog` | `YouTubeCookieDialog.cs`, `MainWindow.Results.cs` 等 | **`Windows.Storage.Pickers.FileOpenPicker`** / **`FileSavePicker`**。<br>・Unpackaged 必須手順: `WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);` を `PickSingleFileAsync()` / `PickSaveFileAsync()` の直前に必ず呼ぶ。<br>・既知制約: 管理者権限（昇格プロセス）で実行すると WinRT Picker が `COMException` になる仕様があるため、管理者起動も想定する場合は Win32 `GetOpenFileNameW` / `GetSaveFileNameW`（`comdlg32.dll`）をフォールバックまたは標準実装として検討する。 |
| `Microsoft.Web.WebView2.Wpf.WebView2` | `YouTubeCookieService.cs`, `YouTubeCookieDialog.cs` | **`Microsoft.UI.Xaml.Controls.WebView2`**。<br>・プロファイル・プロキシ設定: `var opts = new CoreWebView2EnvironmentOptions($"--proxy-server=http://127.0.0.1:{port}");` → `await CoreWebView2Environment.CreateWithOptionsAsync(null, ProfileDir, opts);` → `await webView.EnsureCoreWebView2Async(env);`。<br>・Cookie 取得: `webView.CoreWebView2.CookieManager.GetCookiesAsync(YouTubeHomeUrl)`（WPF 版と同一 API）。<br>・不可視サイレント更新: `Window` を生成し `AppWindow.MoveAndResize(new RectInt32(-32000, -32000, 1, 1))`、`AppWindow.IsShownInSwitchers = false`、`(AppWindow.Presenter as OverlappedPresenter)!.IsResizable = false` を設定して `Activate()` せず（または最小表示で）`EnsureCoreWebView2Async` → ナビゲーション完了待ち → Cookie 出力後に `Close()`。 |
| `DataGrid`（`GridResults`, `GridConnections`, `GridMonitorGroups`, `GridMonitorEvents`, `RulesetDialog`） | `ResultPaneControl.xaml`, `MainWindow.xaml`, `AutoMonitorControl.xaml`, `RulesetDialog.xaml` | CommunityToolkit DataGrid は重量・メンテナンス停滞気味のため、**`ListView` + `ItemsStackPanel` + `x:Bind`（`OneWay`/`OneTime` 混用）+ 固定行高（`MinHeight=24`/`Height=26`）+ インプレース差分更新** を原則とする。<br>・**列ヘッダ・ソート**: `ListView` 上部に同期 `Grid`（`Border` + `Button` ヘッダ）を配置し、クリックでデータソース側をメモリ内ソート（`ICollectionView` は WinUI 3 に汎用標準実装が無いため `List<T>.Sort` + `ObservableCollection` 差分反映）。<br>・**列幅同期・リサイズ**: 共有 `GridLength` またはヘッダ列の `GridSplitter`（カスタムポインタ制御）ドラッグ時に行テンプレート側の同名列幅（ViewModel/コード上の列幅プロパティ群）を一括更新。<br>・**列自動調整（`DataGridColumnAutoFitHelper` 代替）**: 表示中データまたは先頭 N 件の最大文字幅から計算するか、全列固定・手動リサイズ＋比率リセットで軽量化。<br>・**右クリックメニュー・複数選択・TSV コピー**: `ListViewItem` または `ListView` に `ContextFlyout`（`MenuFlyout`）を設定し、`RightTapped` で `(e.OriginalSource as FrameworkElement)?.DataContext` から対象行を特定。`SelectionMode="Extended"`（または `Multiple`）で `SelectedItems` を取得して TSV 生成＋`Clipboard.SetContent(DataPackage)`。 |
| `GridSplitter` | `MainWindow.xaml`, `AutoMonitorControl.xaml` | WinUI 3 標準に無し。軽量なカスタム `UserControl` / `Border`（`SplitterBar`）を作成し、`PointerPressed`（`CapturePointer` + 開始座標記録）→ `PointerMoved`（`Grid.ColumnDefinitions[col].Width` / `RowDefinitions[row].Height` を `MinWidth`/`MinHeight` クランプ付きで更新）→ `PointerReleased`（`ReleasePointerCapture`）を実装する。カーソルは `ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast / SizeNorthSouth)`。 |
| `TabControl` | `MainWindow.xaml` (`MainTopTabControl`), `ResultPaneControl.xaml` | トップレベルタブ・結果タブともに、現行外観（上角丸 `6,6,0,0`、選択時 `#333337`＋上辺2px `#2196F3`、閉じるボタン、ペイン間ドラッグ移動）をそのまま維持するため、横向き `ListView`（または `ItemsControl` + `ScrollViewer`）のタブバー ＋ `Grid`/`ContentPresenter` のコンテンツ切替で構成する。 |
| `GroupBox` | `MainWindow.xaml`, `AutoMonitorControl.xaml` | WinUI 3 標準に無し。`Header` と `Child` を持つ軽量 `ContentControl`（または `Grid` 2行：`TextBlock` ヘッダ + `Border` 背景 `#252526`・枠線 `#3F3F46`・角丸 4）を共通コントロールとして作成。 |
| `WrapPanel` | `MainWindow.xaml`, `ResultPaneControl.xaml`, `AutoMonitorControl.xaml` | WinUI 3 標準に無し。`Helpers/WrapPanel.cs : Panel`（`MeasureOverride` / `ArrangeOverride` 約40行）を自作して全画面で共通利用。 |
| `Emoji.Wpf` / `EmojiTextBlock` / `EmojiTextHelper` | `ResultPaneControl.xaml`, `MainWindow.xaml`, `Views/Controls/EmojiTextBlock.cs`, `Helpers/EmojiTextHelper.cs` | **完全撤廃**。WinUI 3 標準の `TextBlock`（`TextTrimming="CharacterEllipsis"`, `MaxLines="1"`）にそのまま置換。キャッシュや `OnRender` 自前描画は不要。 |
| ドラッグ＆ドロップ（`PreviewMouseMove` + `SystemParameters.Minimum*DragDistance`） | `MainWindow.Router.cs`, `MainWindow.Results.cs`, `ConnectionColumnsDialog.cs` | `PointerPressed`（`CapturePointer` + `e.GetCurrentPoint(host).Position`）→ `PointerMoved`（移動量 `>= 4px` でドラッグ開始、`Canvas` 上のゴースト `Border` を `Canvas.SetLeft`/`SetTop` で追従、`UIElement.TransformToVisual` でヒット判定）→ `PointerReleased` / `PointerCaptureLost` で確定。 |
| `{DynamicResource ...}`（多言語切替・テーマ参照） | 全 `.xaml` | WinUI 3 には `DynamicResource` が存在しない。色/ブラシは `{StaticResource ...}` へ置換。多言語文字列は `LocalizationService` からのコード側 `Refresh*Localization()`（既存設計）でテキスト再設定するか、`LocalizationService` に `INotifyPropertyChanged` を実装して `{x:Bind loc[Key], Mode=OneWay}` でバインドする。 |
| `Freezable` / `Freeze()` / `BooleanToVisibilityConverter` / `LatencyBrushConverter` | `Themes/DarkTheme.xaml`, `Helpers/LatencyBrushConverter.cs` | WinUI 3 には `Freezable` / `.Freeze()` が無い。静的ブラシは UI スレッド初期化時に `SolidColorBrush` を生成してキャッシュする。`Visibility` 変換や色変換は `IValueConverter`（`Microsoft.UI.Xaml.Data.IValueConverter`）または `x:Bind` 用静的ヘルパー関数 `Helpers.UiBind.Vis(bool)` を利用。 |
| `HandCursorHelper` | `Helpers/HandCursorHelper.cs`, `MainWindow.xaml` | `UIElement.ProtectedCursor`（派生コントロール）またはビヘイビア/アタッチドプロパティで `InputSystemCursor.Create(InputSystemCursorShape.Hand)` を設定（WinUI 3 の `FrameworkElement` 派生クラスから `ProtectedCursor` へアクセスする拡張ヘルパーを 1 つ用意）。 |

---

### 8.3 推奨フォルダ構成・依存順の実装ステップ

各ステップ完了ごとにビルドが通る順序で移植を進めること。

1. **Step 1: プロジェクト骨格 & テーマ・汎用 UI 部品**
   - `MC2CheckerGui.csproj`（Unpackaged WinUI 3 設定）
   - `App.xaml` / `App.xaml.cs`（`OnLaunched`・例外ガード）
   - `Themes/DarkTheme.xaml`（カラー定義・基本 `Style`、WinUI 3 の `ThemeDictionaries` 対応）
   - `Helpers/NativeMethods.cs`（既存 P/Invoke 維持 + トレイ用 `Shell_NotifyIconW` / `SetForegroundWindow` 等を追加）
   - `Helpers/UiBind.cs`（`x:Bind` 用の `Visibility`・数値フォーマット・色変換静的メソッド）
   - `Views/Controls/WrapPanel.cs`, `Views/Controls/GroupBoxControl.xaml(.cs)`, `Views/Controls/GridSplitterControl.xaml(.cs)`
2. **Step 2: Models & Serialization（無改修〜最小改修で即ビルド可能）**
   - `Models/*.cs` 全 11 ファイル（現在 `using System.Windows` 参照 **0 件** のため、そのまま移植可能。`NodeItem` 等に UI 色プロパティを増やす場合のみ `Windows.UI.Color` 等を使用）
   - `Serialization/AppJsonContext.cs`（そのまま移植）
3. **Step 3: 非 UI Services & Helpers**
   - `Helpers/AsyncPauseGate.cs`, `KeywordFilter.cs`, `RegionMatcher.cs`, `ResultComparer.cs`
   - `Services/SettingsService.cs`, `LogFileService.cs`, `ToolDownloadService.cs`, `LocalMihomoService.cs`, `SubscriptionService.cs`, `RouterApiService.cs`, `RouterSshService.cs`, `MrsConverterService.cs`
   - `Services/AutoMonitorMihomoService.cs`, `AutoMonitorProbeService.cs`, `AutoMonitorService.cs`
   - `Services/Measurement/*.cs`（`HttpBurstMeasurer`, `MeasurementConstants`, `NetworkProbeService`, `SpeedTestService`, `TelegramSpeedService`）
   - `Services/LocalizationService.cs`（`Application.Current.Resources` 動的書換部分を削除し、コード更新または `INotifyPropertyChanged` 通知へ変更）
4. **Step 4: ウィンドウ基盤 & 共通ダイアログ**
   - `Helpers/WindowChromeHelper.cs`（`AppWindow` ダークタイトルバー・`DWMWA_CLOAK` 白フラッシュ防止・画面内位置復元・最小サイズ制御）
   - `Views/Dialogs/AppDialog.cs`（`SemaphoreSlim` 直列化付き `ContentDialog` ラッパー + `InitializeWithWindow` 付き `FileOpenPicker`/`FileSavePicker`）
5. **Step 5: サブダイアログ & WebView2 連携**
   - `Services/YouTubeCookieService.cs`（`Microsoft.UI.Xaml.Controls.WebView2` + `AppWindow` 不可視ホストによるサイレント更新）
   - `Views/Dialogs/YouTubeCookieDialog.xaml(.cs)`
   - `Views/Dialogs/ConnectionIpFilterDialog.xaml(.cs)`, `ConnectionColumnsDialog.xaml(.cs)`, `RouterGroupPickerDialog.xaml(.cs)`, `TelegramSetupDialog.xaml(.cs)`, `RulesetDialog.xaml(.cs)`
6. **Step 6: 複合カスタムコントロール**
   - `Views/Controls/ResultPaneControl.xaml(.cs)`（カスタムタブバー + `ListView` 仮想化結果テーブル + ヘッダソート + `MenuFlyout`）
   - `Views/Controls/AutoMonitorControl.xaml(.cs)`（`ListView` 仮想化監視グリッド/イベントグリッド + 設定/条件パネル + ログ）
7. **Step 7: `MainWindow` 結合**
   - `Views/MainWindow.xaml` + partial クラス群（`MainWindow.xaml.cs`, `Profiles`, `Nodes`, `Router`, `Runner`, `Results`, `Logging`, `Connections`, `AutoMonitor`, `TrayIcon`）

---

### 8.4 移植時の既知の落とし穴チェックリスト（本プロジェクト固有）

- [ ] **`{DynamicResource}` の全廃**: WPF XAML に残っているすべての `{DynamicResource ...}` は WinUI 3 で即コンパイルエラーになる。ブラシ類は `{StaticResource ...}`、多言語テキストは `LocalizationService` からの更新または `{x:Bind}` へ置換する。
- [ ] **`x:Bind` の既定モードと `DataTemplate` 内イベント**: `x:Bind` は既定が `Mode=OneTime` のため、動的に変わる値（速度・状態・進捗・フィルタ件数）には必ず `Mode=OneWay` を付ける。`DataTemplate`（`x:DataType` 指定時）内の `CheckBox` / `Button` からは親コントロールのメソッドを直接参照しにくいため、`Click`/`Checked` ハンドラ内で `(sender as FrameworkElement)?.DataContext` からモデルを取得する。
- [ ] **`StringFormat` / `TargetNullValue` の代替**: WinUI 3 の `{Binding}`/`{x:Bind}` は `StringFormat` や `TargetNullValue` を持たない。`MeasureResult`（`AvgSpeed`, `PeakSpeed`, `Ipv4LatencyMs`, `StartupSec` 等）や `ConnectionItem` の数値列は、表示用文字列プロパティまたは `x:Bind` 静的関数（`local:UiBind.FormatSpeed(AvgSpeed)`）で `-` フォールバック付き整形を行う。
- [ ] **`DispatcherQueue.TryEnqueue` と非同期待機**: `TryEnqueue` は `void` コールバックしか受け取らず `await` できない。`YouTubeCookieService.TrySilentRefreshAsync` のように UI スレッド上の非同期完了を待つ場合は、`TaskCompletionSource` を併用する。また `DispatcherQueue` 自体は各バックグラウンド処理開始前に UI スレッドでフィールドへキャッシュしておく。
- [ ] **`ContentDialog` の同時表示クラッシュ・`XamlRoot` 未設定**: 複数箇所から同時にエラーダイアログが飛んでも落ちないよう、`AppDialog.ShowAsync` は必ず `SemaphoreSlim(1, 1)` で排他制御し、`owner.Content?.XamlRoot` が `null` の場合（起動直後・ウィンドウ破棄後）はダイアログを出さずログ出力へフォールバックする。
- [ ] **コネクション一覧の高速更新（`ListView` + 差分更新）**: `MainWindow.Connections.cs` の 100〜1000ms ポーリングで `ItemsSource` を丸ごと差し替えると、スクロール位置リセット・選択解除・CPU 負荷増大が起きる。既存の `ObservableCollection<ConnectionItem>` を `Id` キーでインプレース差分更新（追加・削除・項目プロパティ更新）し、ポインタ押下・ホイール操作後 600ms の更新抑止ロジックを必ず維持する。
- [ ] **タスクトレイ格納と `mihomo` プロセスの確実な終了**: WinUI 3 ではウィンドウを非表示（`AppWindow.Hide()`）にしてもプロセスは生き続ける。通常クローズ（×ボタン）は `AppWindow.Closing` で `e.Cancel = true` + `HideToTray()` とし、トレイの「終了」またはステータスバー「終了」ボタン時のみ `_isExitingApplication = true` にして `Close()` を呼ぶ。`Closed` および `App.UnhandledException` 時に `_mihomo.Dispose()` / `_autoMonitorService.Dispose()` を確実に実行し、`mihomo.exe` / `mihomo_monitor.exe` の孤立プロセスを残さない。
- [ ] **Unpackaged Picker と `AppContext.BaseDirectory`**: `FileOpenPicker` / `FileSavePicker` 呼び出し前の `InitializeWithWindow.Initialize(picker, hwnd)` 忘れは実行時例外になる。すべてのファイル/フォルダパスは `AppContext.BaseDirectory` 基準で解決する。
- [ ] **WPF 固有イベント・プロパティの置換漏れ**:
  - `ContextMenu` → `ContextFlyout`（`MenuFlyout`）
  - `MouseDoubleClick` / `ClickCount == 2` → `DoubleTapped`
  - `PreviewKeyDown`（`Key.Enter`/`Key.Escape`）→ `KeyDown`（`VirtualKey.Enter`/`VirtualKey.Escape`）
  - `Visibility.Collapsed` バインディング → `Helpers.UiBind.Vis(bool)`

