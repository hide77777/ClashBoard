using System.Text.Json;
using System.Text.Json.Serialization;
using MC2CheckerGui.Models;

namespace MC2CheckerGui.Serialization;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(TabsSessionData))]
[JsonSerializable(typeof(SavedResultFile))]
[JsonSerializable(typeof(ConnectionsResponse))]
[JsonSerializable(typeof(TelegramConfig))]
[JsonSerializable(typeof(SshConfig))]
[JsonSerializable(typeof(ToolMetadata))]
[JsonSerializable(typeof(ProxySwitchPayload))]
[JsonSerializable(typeof(AutoMonitorConfig))]
[JsonSerializable(typeof(AutoMonitorSnapshot))]
public partial class AppJsonContext : JsonSerializerContext
{
    public static readonly AppJsonContext Indented = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public static readonly AppJsonContext Compact = new(new JsonSerializerOptions
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}