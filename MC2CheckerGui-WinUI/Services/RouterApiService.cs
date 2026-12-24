using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MC2CheckerGui.Core;
using MC2CheckerGui.Models;
using MC2CheckerGui.Serialization;

namespace MC2CheckerGui.Services;

public sealed record RouterAssignResult(
    bool Success,
    int StatusCode,
    string ResolvedGroup,
    string ResolvedNode,
    int TotalNodesInGroup,
    List<string> SampleNodes,
    string? ErrorMessage);

public sealed class RouterApiService : IDisposable
{
    public const string MasterProxyGroupName = "🎯 Proxy";

    public static readonly string[] DefaultDisplayGroupTargets =
        ["♻️ Manual", "YouTube", "Google", "AI", "GitHub", "Chat", "Twitter(X)"];

    public static readonly string[] ProtectedTestGroups = ["Final", "Manual"];

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly HttpClient _client;

    public RouterApiService()
    {
        _client = MihomoHttpHelper.CreateDirectApiClient();
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string baseUrl, string path, string? secret, HttpContent? content = null)
    {
        string cleanBase = baseUrl.Trim().TrimEnd('/');
        var req = new HttpRequestMessage(method, $"{cleanBase}{path}") { Content = content };
        if (!string.IsNullOrWhiteSpace(secret))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.Trim());
        return req;
    }

    public static bool IsGroupMatch(string name, string target)
    {
        if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase)) return true;
        return name.EndsWith(" " + target, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<List<RouterProxyGroupItem>> FetchAllSelectableGroupsAsync(string baseUrl, string? secret, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, baseUrl, "/proxies", secret);
        using var resp = await _client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        var result = new List<RouterProxyGroupItem>();
        if (!doc.RootElement.TryGetProperty("proxies", out var proxiesObj) || proxiesObj.ValueKind != JsonValueKind.Object)
            return result;

        // Mihomo の GLOBAL.all には proxy-groups が YAML の定義順で格納されるため、その順序マップを構築
        var orderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (proxiesObj.TryGetProperty("GLOBAL", out var globalObj)
            && globalObj.TryGetProperty("all", out var globalAllProp)
            && globalAllProp.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var n in globalAllProp.EnumerateArray())
            {
                string? name = n.GetString();
                if (!string.IsNullOrWhiteSpace(name))
                    orderMap.TryAdd(name, idx++);
            }
        }

        foreach (var prop in proxiesObj.EnumerateObject())
        {
            string groupName = prop.Name;
            if (groupName is "DIRECT" or "REJECT" or "GLOBAL") continue;

            var obj = prop.Value;
            string type = obj.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "" : "";
            if (type is not ("Selector" or "URLTest" or "Fallback" or "LoadBalance")) continue;

            string now = obj.TryGetProperty("now", out var nProp) ? nProp.GetString() ?? "" : "";
            var allNodes = new List<string>();
            if (obj.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in allProp.EnumerateArray())
                {
                    string? nodeStr = n.GetString();
                    if (!string.IsNullOrWhiteSpace(nodeStr) && !RegionMatcher.IsInfoNode(nodeStr))
                        allNodes.Add(nodeStr);
                }
            }

            var (icon, title) = RouterProxyGroupItem.SplitLeadingEmoji(groupName);
            result.Add(new RouterProxyGroupItem
            {
                GroupName = groupName,
                DisplayIcon = icon,
                DisplayTitle = title,
                GroupType = type,
                AllNodes = allNodes,
                CurrentNode = now
            });
        }

        if (orderMap.Count > 0)
        {
            result = [.. result.OrderBy(g => orderMap.GetValueOrDefault(g.GroupName, int.MaxValue))];
        }

        return result;
    }

    public static List<RouterProxyGroupItem> FilterDisplayGroups(List<RouterProxyGroupItem> allGroups, List<string>? savedGroupNames)
    {
        var targets = (savedGroupNames is { Count: > 0 } ? savedGroupNames : [.. DefaultDisplayGroupTargets]);
        var selected = new List<RouterProxyGroupItem>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets)
        {
            var match = allGroups.FirstOrDefault(g => !usedNames.Contains(g.GroupName) && IsGroupMatch(g.GroupName, target));
            if (match is not null)
            {
                usedNames.Add(match.GroupName);
                selected.Add(match);
            }
        }
        return selected;
    }

    public async Task<bool> SwitchGroupNodeAsync(string baseUrl, string? secret, string groupName, string nodeName, CancellationToken ct = default)
    {
        using var content = MihomoHttpHelper.CreateProxySwitchContent(nodeName);
        using var req = CreateRequest(HttpMethod.Put, baseUrl, $"/proxies/{Uri.EscapeDataString(groupName)}", secret, content);
        using var resp = await _client.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<RouterAssignResult> AssignNodeAsync(
        string baseUrl,
        string? secret,
        string groupName,
        string rawNodeName,
        bool ensureMasterUsesManual = true,
        CancellationToken ct = default)
    {
        using var getReq = CreateRequest(HttpMethod.Get, baseUrl, $"/proxies/{Uri.EscapeDataString(groupName)}", secret);
        using var getResp = await _client.SendAsync(getReq, ct);
        int status = (int)getResp.StatusCode;
        if (status is 401 or 404)
            return new RouterAssignResult(false, status, groupName, rawNodeName, 0, [], null);

        getResp.EnsureSuccessStatusCode();

        await using var stream = await getResp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var allNodes = new List<string>();
        if (doc.RootElement.TryGetProperty("all", out var allProp) && allProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var n in allProp.EnumerateArray())
            {
                string? s = n.GetString();
                if (!string.IsNullOrWhiteSpace(s)) allNodes.Add(s);
            }
        }

        string candidate = ResolveBestMatchingNode(allNodes, rawNodeName);
        using var putContent = MihomoHttpHelper.CreateProxySwitchContent(candidate);
        using var putReq = CreateRequest(HttpMethod.Put, baseUrl, $"/proxies/{Uri.EscapeDataString(groupName)}", secret, putContent);
        using var putResp = await _client.SendAsync(putReq, ct);

        int putStatus = (int)putResp.StatusCode;
        if (!putResp.IsSuccessStatusCode)
        {
            string errBody = await putResp.Content.ReadAsStringAsync(ct);
            return new RouterAssignResult(false, putStatus, groupName, candidate, allNodes.Count, [.. allNodes.Take(5)], errBody);
        }

        // 「Manual」の場合は「🎯 Proxy」も連動切替
        if (ensureMasterUsesManual && IsGroupMatch(groupName, "Manual"))
        {
            try
            {
                using var modeReq = CreateRequest(HttpMethod.Get, baseUrl, $"/proxies/{Uri.EscapeDataString(MasterProxyGroupName)}", secret);
                using var modeResp = await _client.SendAsync(modeReq, ct);
                if (modeResp.IsSuccessStatusCode)
                {
                    await using var mStream = await modeResp.Content.ReadAsStreamAsync(ct);
                    using var mDoc = await JsonDocument.ParseAsync(mStream, cancellationToken: ct);
                    string nowMode = mDoc.RootElement.TryGetProperty("now", out var nowP) ? nowP.GetString() ?? "" : "";
                    if (!string.Equals(nowMode, groupName, StringComparison.OrdinalIgnoreCase))
                    {
                        await SwitchGroupNodeAsync(baseUrl, secret, MasterProxyGroupName, groupName, ct);
                    }
                }
            }
            catch { /* 🎯 Proxy 切替失敗は無視 */ }
        }

        return new RouterAssignResult(true, putStatus, groupName, candidate, allNodes.Count, [], null);
    }

    private static string ResolveBestMatchingNode(List<string> all, string raw)
    {
        if (all.Count == 0) return raw;

        // 1. 完全一致
        var exact = all.FirstOrDefault(n => string.Equals(n, raw, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        // 先頭の国旗絵文字（Regional Indicator ペア / サブディビジョン旗 / Variation Selector）と空白を除去
        static string StripLeadingFlags(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var runes = s.EnumerateRunes().ToArray();
            int i = 0;
            while (i < runes.Length)
            {
                int v = runes[i].Value;
                if (v is >= 0x1F1E6 and <= 0x1F1FF
                    && i + 1 < runes.Length
                    && runes[i + 1].Value is >= 0x1F1E6 and <= 0x1F1FF)
                {
                    i += 2;
                    continue;
                }
                if (v == 0x1F3F4)
                {
                    i++;
                    while (i < runes.Length && runes[i].Value is >= 0xE0020 and <= 0xE007F)
                        i++;
                    continue;
                }
                if (v is 0xFE0F or 0x200D || Rune.IsWhiteSpace(runes[i]))
                {
                    i++;
                    continue;
                }
                break;
            }
            if (i == 0) return s;
            var sb = new StringBuilder();
            for (; i < runes.Length; i++) sb.Append(runes[i].ToString());
            return sb.ToString().TrimStart();
        }

        // 末尾の [..] 接尾辞を除去
        static string StripBracketSuffix(string s)
        {
            int idx = s.LastIndexOf(" [", StringComparison.Ordinal);
            return (idx > 0 && s.EndsWith(']')) ? s[..idx].Trim() : s;
        }

        static string NormalizeNodeName(string s) => StripLeadingFlags(StripBracketSuffix(s)).Trim();

        // 2. 末尾の [..] 接尾辞と先頭の国旗を除去して一致
        string normRaw = NormalizeNodeName(raw);
        string rawNoFlags = StripLeadingFlags(raw).Trim();
        var normMatch = all.FirstOrDefault(n =>
            string.Equals(NormalizeNodeName(n), normRaw, StringComparison.OrdinalIgnoreCase));
        if (normMatch is not null) return normMatch;

        // 3. 国旗を除いた名前で前方一致 / 後方一致の最短
        var affixes = all
            .Select(n => (Original: n, NoFlags: StripLeadingFlags(n).Trim()))
            .Where(x => x.NoFlags.StartsWith(rawNoFlags + " ", StringComparison.OrdinalIgnoreCase)
                     || x.NoFlags.EndsWith(" " + rawNoFlags, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.NoFlags.Length)
            .Select(x => x.Original)
            .FirstOrDefault();
        if (affixes is not null) return affixes;

        // 4. 部分一致の最短（生文字列・国旗除去後の両方）
        var partial = all
            .Where(n => n.Contains(raw, StringComparison.OrdinalIgnoreCase)
                     || (!string.IsNullOrEmpty(normRaw) && NormalizeNodeName(n).Contains(normRaw, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(n => n.Length)
            .FirstOrDefault();
        if (partial is not null) return partial;

        // 5. フォールバック
        return raw;
    }

    public async Task<int> CloseGroupConnectionsAsync(string baseUrl, string? secret, string groupName, CancellationToken ct = default)
    {
        var connResp = await GetConnectionsAsync(baseUrl, secret, ct);
        if (connResp?.Connections is not { Count: > 0 }) return 0;

        bool isManual = IsGroupMatch(groupName, "Manual");
        var targetIds = new List<string>();

        foreach (var c in connResp.Connections)
        {
            if (string.IsNullOrEmpty(c.Id) || c.Chains is not { Count: > 0 }) continue;
            bool matched = c.Chains.Any(ch =>
                IsGroupMatch(ch, groupName) || IsGroupMatch(groupName, ch)
                || (isManual && IsGroupMatch(ch, "Proxy")));
            if (matched)
                targetIds.Add(c.Id);
        }

        if (targetIds.Count == 0) return 0;

        int closedCount = 0;
        using var sem = new SemaphoreSlim(8);
        var tasks = targetIds.Select(async id =>
        {
            await sem.WaitAsync(ct);
            try
            {
                if (await CloseConnectionAsync(baseUrl, secret, id, ct))
                    Interlocked.Increment(ref closedCount);
            }
            finally
            {
                sem.Release();
            }
        });
        await Task.WhenAll(tasks);
        return closedCount;
    }

    public async Task<string?> GetGroupCurrentNodeAsync(string baseUrl, string? secret, string groupName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;
        try
        {
            using var getReq = CreateRequest(HttpMethod.Get, baseUrl, $"/proxies/{Uri.EscapeDataString(groupName)}", secret);
            using var getResp = await _client.SendAsync(getReq, ct);
            if (!getResp.IsSuccessStatusCode) return null;

            await using var stream = await getResp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.TryGetProperty("now", out var nowP) ? nowP.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<Dictionary<string, string>> TrySwitchProtectedGroupsToDirectAsync(
        string baseUrl,
        string? secret,
        Action<string, string>? onGroupSwitched = null,
        Action<string>? onWarning = null,
        CancellationToken ct = default)
    {
        var saved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(baseUrl)) return saved;

        try
        {
            var allGroups = await FetchAllSelectableGroupsAsync(baseUrl, secret, ct);
            var switchedGroups = new List<string>();

            foreach (string target in ProtectedTestGroups)
            {
                var matched = allGroups.FirstOrDefault(g => IsGroupMatch(g.GroupName, target));
                if (matched is null) continue;

                string current = matched.CurrentNode;
                if (string.IsNullOrWhiteSpace(current) || string.Equals(current, "DIRECT", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (await SwitchGroupNodeAsync(baseUrl, secret, matched.GroupName, "DIRECT", ct))
                {
                    saved[matched.GroupName] = current;
                    switchedGroups.Add(matched.GroupName);
                    onGroupSwitched?.Invoke(matched.GroupName, "DIRECT");
                }
                else
                {
                    onWarning?.Invoke(LocalizationService.Instance.Format("Log_Router_DirectSwitchFailGrpFmt", matched.GroupName));
                }
            }

            if (switchedGroups.Count > 0)
            {
                foreach (string g in switchedGroups)
                {
                    await CloseGroupConnectionsAsync(baseUrl, secret, g, ct);
                }
                await Task.Delay(300, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            onWarning?.Invoke(LocalizationService.Instance.Format("Log_Router_DirectSwitchFailFmt", ex.Message));
        }

        return saved;
    }

    public async Task RestoreGroupNodeAsync(string baseUrl, string? secret, string groupName, string? originalNode)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(groupName)
            || string.IsNullOrWhiteSpace(originalNode)
            || string.Equals(originalNode, "DIRECT", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            await SwitchGroupNodeAsync(baseUrl, secret, groupName, originalNode, CancellationToken.None);
        }
        catch { }
    }

    // §2.4 Mihomo Rules / RuleProviders API
    public async Task<List<RouterRuleEntryViewModel>> FetchRulesWithProvidersAsync(string baseUrl, string? secret, CancellationToken ct = default)
    {
        var rulesTask = SendGetJsonAsync(baseUrl, "/rules", secret, ct);
        var providersTask = SendGetJsonAsync(baseUrl, "/providers/rules", secret, ct);
        await Task.WhenAll(rulesTask, providersTask);

        var providerMap = new Dictionary<string, RouterRuleProviderInfo>(StringComparer.OrdinalIgnoreCase);
        using var providersDoc = providersTask.Result;
        if (providersDoc is not null && providersDoc.RootElement.TryGetProperty("providers", out var pObj) && pObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in pObj.EnumerateObject())
            {
                providerMap[prop.Name] = ParseRuleProviderInfo(prop.Name, prop.Value);
            }
        }

        var list = new List<RouterRuleEntryViewModel>();
        using var rulesDoc = rulesTask.Result;
        if (rulesDoc is not null && rulesDoc.RootElement.TryGetProperty("rules", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var item in rArr.EnumerateArray())
            {
                string ruleType = item.TryGetProperty("type", out var rt) ? rt.GetString() ?? "" : "";
                string payload = item.TryGetProperty("payload", out var pl) ? pl.GetString() ?? "" : "";
                string proxy = item.TryGetProperty("proxy", out var px) ? px.GetString() ?? "" : "";
                int apiIndex = item.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : idx;
                int size = item.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt32() : 0;
                bool disabled = item.TryGetProperty("disabled", out var ds) && ds.ValueKind == JsonValueKind.True;

                RouterRuleProviderInfo? provider = null;
                if (string.Equals(ruleType, "RuleSet", StringComparison.OrdinalIgnoreCase))
                    providerMap.TryGetValue(payload, out provider);

                list.Add(new RouterRuleEntryViewModel
                {
                    Index = idx + 1,
                    ApiIndex = apiIndex,
                    RuleType = ruleType,
                    Payload = payload,
                    ProxyTarget = proxy,
                    RuleCount = provider?.RuleCount ?? size,
                    Provider = provider,
                    IsRuleEnabled = !disabled,
                    IsBinaryMrs = string.Equals(provider?.Format, "mrs", StringComparison.OrdinalIgnoreCase)
                                  || (provider?.Path?.EndsWith(".mrs", StringComparison.OrdinalIgnoreCase) ?? false)
                });
                idx++;
            }
        }

        return list;
    }

    private async Task<JsonDocument?> SendGetJsonAsync(string baseUrl, string path, string? secret, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, baseUrl, path, secret);
        using var resp = await _client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    public async Task<(bool Supported, string? ErrorMessage)> SetRulesDisabledAsync(
        string baseUrl,
        string? secret,
        Dictionary<int, bool> disableMap,
        CancellationToken ct = default)
    {
        if (disableMap.Count == 0) return (true, null);

        var sb = new StringBuilder("{");
        bool first = true;
        foreach (var kv in disableMap)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(kv.Key).Append("\":").Append(kv.Value ? "true" : "false");
        }
        sb.Append('}');

        using var content = new StringContent(sb.ToString(), Utf8NoBom, "application/json");
        using var req = CreateRequest(HttpMethod.Patch, baseUrl, "/rules/disable", secret, content);
        using var resp = await _client.SendAsync(req, ct);
        if ((int)resp.StatusCode is 404 or 405)
            return (false, $"HTTP {(int)resp.StatusCode} (Unsupported)");

        if (!resp.IsSuccessStatusCode)
            return (false, $"HTTP {(int)resp.StatusCode}");

        return (true, null);
    }

    public async Task<bool> ReloadRuleProviderAsync(string baseUrl, string? secret, string providerName, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Put, baseUrl, $"/providers/rules/{Uri.EscapeDataString(providerName)}", secret);
        using var resp = await _client.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<RouterRuleProviderInfo?> FetchRuleProviderAsync(string baseUrl, string? secret, string providerName, CancellationToken ct = default)
    {
        using var providersDoc = await SendGetJsonAsync(baseUrl, "/providers/rules", secret, ct);
        if (providersDoc is null
            || !providersDoc.RootElement.TryGetProperty("providers", out var pObj)
            || pObj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in pObj.EnumerateObject())
        {
            if (string.Equals(prop.Name, providerName, StringComparison.OrdinalIgnoreCase))
                return ParseRuleProviderInfo(prop.Name, prop.Value);
        }
        return null;
    }

    private static RouterRuleProviderInfo ParseRuleProviderInfo(string name, JsonElement v) => new()
    {
        Name = name,
        Type = v.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "",
        VehicleType = v.TryGetProperty("vehicleType", out var vt) ? vt.GetString() ?? "" : "",
        Behavior = v.TryGetProperty("behavior", out var bh) ? bh.GetString() ?? "" : "",
        Format = v.TryGetProperty("format", out var fm) ? fm.GetString() ?? "" : "",
        RuleCount = v.TryGetProperty("ruleCount", out var rc) && rc.ValueKind == JsonValueKind.Number ? rc.GetInt32() : 0,
        UpdatedAt = v.TryGetProperty("updatedAt", out var ua) ? ua.GetString() ?? "" : "",
        Path = v.TryGetProperty("path", out var pt) ? pt.GetString() ?? "" : "",
        Url = v.TryGetProperty("url", out var ul) ? ul.GetString() ?? "" : ""
    };

    public async Task<bool> HotReloadConfigAsync(string baseUrl, string? secret, string remoteConfigPath, CancellationToken ct = default)
    {
        string escaped = remoteConfigPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        using var content = new StringContent($"{{\"path\":\"{escaped}\"}}", Utf8NoBom, "application/json");
        using var req = CreateRequest(HttpMethod.Put, baseUrl, "/configs?force=true", secret, content);
        using var resp = await _client.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<ConnectionsResponse?> GetConnectionsAsync(string baseUrl, string? secret, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, baseUrl, "/connections", secret);
        using var resp = await _client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Compact.ConnectionsResponse, ct);
    }

    public async Task<bool> CloseConnectionAsync(string baseUrl, string? secret, string connectionId, CancellationToken ct = default)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Delete, baseUrl, $"/connections/{Uri.EscapeDataString(connectionId)}", secret);
            using var resp = await _client.SendAsync(req, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> CloseAllConnectionsAsync(string baseUrl, string? secret, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Delete, baseUrl, "/connections", secret);
        using var resp = await _client.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    public void Dispose() => _client.Dispose();
}