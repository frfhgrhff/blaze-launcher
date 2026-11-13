using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quartzcraft.Services;

namespace Quartzcraft.Models;

public sealed class Rule
{
    public string Action { get; set; } = "allow"; // allow / disallow
    public OsRule? Os { get; set; }

    /// <summary>
    /// 版本 JSON 里的特性开关。
    /// 注意：Mojang 在 1.21.x 的官方文件里会写出 <c>"is_quick_play_realms": null</c>，
    /// 所以这里必须是可空布尔 —— 用 <c>bool</c> 会让整份版本 JSON 反序列化失败，
    /// 表现为「启动游戏失败」。
    /// </summary>
    public Dictionary<string, bool?>? Features { get; set; }

    [JsonIgnore]
    public bool IsAllow => string.Equals(Action, "allow", StringComparison.OrdinalIgnoreCase);
}

public sealed class OsRule
{
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Arch { get; set; }
}

/// <summary>
/// 宽容的日期转换器。Mojang 用严格的 ISO 格式，但 Fabric loader 会写出
/// <c>"2026-11-07T01:31:16+0000"</c>（时区不带冒号）——System.Text.Json 默认解析器
/// 直接抛异常，整份版本 JSON 报废，表现为「启动游戏失败」。
/// </summary>
public sealed class LenientDateTimeConverter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.String)
        {
            // 有的整合包会写 Unix 时间戳（秒/毫秒）
            if (reader.TokenType == JsonTokenType.Number)
            {
                if (reader.TryGetInt64(out var ts))
                    return ts > 99_999_999_999
                        ? DateTimeOffset.FromUnixTimeMilliseconds(ts).UtcDateTime
                        : DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime;
            }
            throw new JsonException($"无法把 {reader.TokenType} 解析成日期");
        }

        var s = reader.GetString();
        if (string.IsNullOrWhiteSpace(s)) return null;

        // +0000 → +00:00：补上时区冒号（这是 Fabric 写法的唯一差别）
        if (s.Length > 5 && (s[^5] == '+' || s[^5] == '-') && s[^3] != ':' && char.IsDigit(s[^4]) && char.IsDigit(s[^3]))
            s = s[..^2] + ":" + s[^2..];

        if (DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
            return dt;
        return null; // 解析不了也不该毁掉整份 JSON
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteStringValue(value.Value);
        else writer.WriteNullValue();
    }
}

/// <summary>Mojang/第三方 版本 JSON 的数据模型（同时兼容 Fabric / Forge / NeoForge / Quilt 的扩展写法）。</summary>
public sealed class McVersionJson
{
    public string Id { get; set; } = "";
    public string? InheritsFrom { get; set; }
    public string? Type { get; set; }
    [JsonConverter(typeof(LenientDateTimeConverter))] public DateTime? ReleaseTime { get; set; }
    [JsonConverter(typeof(LenientDateTimeConverter))] public DateTime? Time { get; set; }
    public string? Jar { get; set; }
    public string? MainClass { get; set; }
    public string? MinecraftArguments { get; set; }      // 旧版 minecraftArguments，会被自动 token 化
    public ArgumentsJson? Arguments { get; set; }
    public List<MinecraftLibrary>? Libraries { get; set; }
    [JsonConverter(typeof(AssetIndexConverter))] public AssetIndexJson? AssetIndex { get; set; }
    [JsonConverter(typeof(AssetIndexConverter))] public AssetIndexJson? Assets { get; set; }
    public int ComplianceLevel { get; set; }
    public int MinimumLauncherVersion { get; set; }
    public Dictionary<string, DownloadItemInfo>? Downloads { get; set; }
    public JavaVersionJson? JavaVersion { get; set; }
    public List<object?>? Extra { get; set; }

    [JsonIgnore] public string? ParentJsonDirectory { get; set; }

    public sealed class DownloadItemInfo
    {
        public string? Url { get; set; }
        public string? Path { get; set; }
        public string? Sha1 { get; set; }
        public long Size { get; set; }
    }
}

public sealed class ArgumentsJson
{
    public List<object>? Game { get; set; }
    public List<object>? Jvm { get; set; }
}

public sealed class AssetIndexJson
{
    public string? Id { get; set; }
    public string? Url { get; set; }
    public string? Sha1 { get; set; }
    public long Size { get; set; }
    public long TotalSize { get; set; }
}

/// <summary>
/// 版本 JSON 里 <c>assets</c> 有两种写法：老版本是字符串（如 <c>"legacy"</c>），
/// 新版本是对象（带 url / sha1）。只按对象反序列化会让整个版本解析直接抛异常，
/// 所以这里两种都接受。
/// </summary>
public sealed class AssetIndexConverter : JsonConverter<AssetIndexJson>
{
    public override bool HandleNull => true;

    public override AssetIndexJson? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.String)
            return new AssetIndexJson { Id = reader.GetString() };

        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        return new AssetIndexJson
        {
            Id = String(root, "id"),
            Url = String(root, "url"),
            Sha1 = String(root, "sha1"),
            Size = Number(root, "size"),
            TotalSize = Number(root, "totalSize"),
        };
    }

    public override void Write(Utf8JsonWriter writer, AssetIndexJson value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Id is not null) writer.WriteString("id", value.Id);
        if (value.Url is not null) writer.WriteString("url", value.Url);
        if (value.Sha1 is not null) writer.WriteString("sha1", value.Sha1);
        if (value.Size > 0) writer.WriteNumber("size", value.Size);
        if (value.TotalSize > 0) writer.WriteNumber("totalSize", value.TotalSize);
        writer.WriteEndObject();
    }

    private static string? String(JsonElement element, string name)
    {
        foreach (var p in element.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        return null;
    }

    private static long Number(JsonElement element, string name)
    {
        foreach (var p in element.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number)
                return p.Value.TryGetInt64(out var v) ? v : 0;
        return 0;
    }
}

public sealed class JavaVersionJson
{
    public string? Component { get; set; }
    public int MajorVersion { get; set; }
}

public sealed class AssetIndexFile
{
    public Dictionary<string, AssetObject>? Objects { get; set; }
    public bool MapToResources { get; set; }

    public sealed class AssetObject
    {
        public string Hash { get; set; } = "";
        public long Size { get; set; }
    }
}

/// <summary>版本清单（version_manifest_v2.json）。</summary>
public sealed class VersionManifest
{
    public VersionManifestLatest? Latest { get; set; }
    public List<VersionManifestEntry>? Versions { get; set; }
    public static string DefaultUrl => "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    public sealed class VersionManifestLatest
    {
        public string? Release { get; set; }
        public string? Snapshot { get; set; }
    }

    public sealed class VersionManifestEntry
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "release";
        public string? Url { get; set; }
        public string? Sha1 { get; set; }
        [JsonConverter(typeof(LenientDateTimeConverter))] public DateTime? ReleaseTime { get; set; }
        [JsonConverter(typeof(LenientDateTimeConverter))] public DateTime? Time { get; set; }

        public string TypeName => Type switch
        {
            "release" => "正式版",
            "snapshot" => "快照",
            "old_beta" => "远古 Beta",
            "old_alpha" => "远古 Alpha",
            _ => Type
        };
    }
}

/// <summary>Fabric 元数据。</summary>
public sealed class FabricLoaderEntry
{
    public string? Version { get; set; }
    public bool Stable { get; set; }
}

/// <summary>合并后的“可启动版本”描述。</summary>
public sealed class ResolvedVersion
{
    public string Id { get; set; } = "";
    public string? JarVersion { get; set; }
    public string? MainClass { get; set; }
    public List<MinecraftLibrary> Libraries { get; } = new();
    public List<string> GameArgumentsFromTokens { get; } = new();     // 旧版 minecraftArguments 拆分后的 token
    public List<JsonArgument> JvmArguments { get; } = new();
    public List<JsonArgument> GameArguments { get; } = new();
    public AssetIndexJson? AssetIndex { get; set; }
    public int JavaMajorVersion { get; set; } = 8;
    public Dictionary<string, McVersionJson.DownloadItemInfo>? ClientDownloads { get; set; }
    public AssetIndexJson? Assets { get; set; }
    public Dictionary<string, bool> Features { get; } = new();
    public string BaseGameDir { get; set; } = "";
    public McVersionJson? Raw { get; set; }
}

/// <summary>参数数组中的一项：字符串 或 条件对象。</summary>
public sealed class JsonArgument
{
    public string? Value { get; set; }
    public List<string>? Values { get; set; }
    public List<Rule>? Rules { get; set; }
}
