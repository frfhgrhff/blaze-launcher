using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Quartzcraft.Services.Skin;

/// <summary>按正版玩家名拉取皮肤时可能遇到的失败原因，界面据此决定提示语气。</summary>
public enum MojangSkinError
{
    /// <summary>玩家名不符合正版规则（3–16 位字母 / 数字 / 下划线）。</summary>
    InvalidName,
    /// <summary>Mojang 查无此人（HTTP 404 / 204），或该玩家没有公开档案。</summary>
    NotFound,
    /// <summary>8 秒内没有完成任何一步请求。</summary>
    Timeout,
    /// <summary>被 Mojang 限流（HTTP 429 / 403）。</summary>
    RateLimited,
    /// <summary>下载回来的内容不是合法皮肤 PNG。</summary>
    NotPng,
    /// <summary>玩家存在，但档案里没有 SKIN 纹理（使用默认皮肤）。</summary>
    NoSkin,
    /// <summary>网络层错误：DNS、连接被拒、TLS 失败等。</summary>
    Network,
    /// <summary>Mojang 返回了无法解析的内容（多半被代理 / 防火墙 / 登录页替换）。</summary>
    BadResponse,
}

/// <summary>带用户可读中文提示的皮肤拉取异常。Message 可以直接显示在界面上。</summary>
public sealed class MojangSkinException : Exception
{
    public MojangSkinError Kind { get; }
    public int? StatusCode { get; }

    public MojangSkinException(MojangSkinError kind, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        StatusCode = statusCode;
    }
}

/// <summary>一次成功拉取的结果：玩家身份 + 皮肤 / 披风地址 + 已下载并校验过的 PNG。</summary>
public sealed record MojangSkinProfile(
    string Name,
    string Uuid,
    string SkinUrl,
    string? CapeUrl,
    string Model,
    byte[] Png,
    int Width,
    int Height)
{
    /// <summary>皮肤来源文案：这类条目一律来自 Mojang 官方接口。</summary>
    public string SourceText => "正版（Mojang 官方）";

    public string ModelText => Model == "slim" ? "纤细（Alex）" : "经典（Steve）";
}

/// <summary>
/// Mojang 官方皮肤接口的最小客户端：
///
///   1. <c>api.mojang.com/users/profiles/minecraft/{name}</c> 拿 32 位 UUID；
///   2. <c>sessionserver.mojang.com/session/minecraft/profile/{uuid}</c> 拿
///      properties[textures].value（base64 的 JSON），解出 SKIN / CAPE 地址；
///   3. 下载 <c>textures.minecraft.net/texture/...</c> 的 PNG，并校验文件头与尺寸。
///
/// 整个流程共用 8 秒的总超时（不是每步 8 秒），避免「三步都卡满」时用户等 24 秒。
/// 这个类刻意不依赖 Avalonia / Log，方便用临时控制台入口单独跑真实网络自测。
/// </summary>
public static class MojangSkinClient
{
    public const string ProfileEndpoint = "https://api.mojang.com/users/profiles/minecraft/";
    public const string SessionEndpoint = "https://sessionserver.mojang.com/session/minecraft/profile/";

    /// <summary>整条链路（查 UUID + 查皮肤 + 下载 PNG）的总超时。</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>皮肤 PNG 最大允许 2MB；官方皮肤只有几 KB，超过基本可以判定不是皮肤。</summary>
    private const int MaxPngBytes = 2 * 1024 * 1024;

    private static readonly Regex NamePattern = new("^[A-Za-z0-9_]{3,16}$", RegexOptions.Compiled);

    private static readonly HttpClient Client = CreateClient();

    [SuppressMessage("Reliability", "CA2000",
        Justification = "SocketsHttpHandler 的所有权交给 HttpClient，由它的 Dispose 释放。")]
    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
        };
        var client = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BreezeLauncher/1.0 (C# Avalonia; skin fetch)");
        return client;
    }

    /// <summary>
    /// 按玩家名拉取正版皮肤。失败时抛 <see cref="MojangSkinException"/>，Message 已中文化。
    /// endpoint 参数只为自测保留（可指向本地假服务器），正常调用不用传。
    /// </summary>
    public static async Task<MojangSkinProfile> FetchAsync(
        string username,
        CancellationToken ct = default,
        string profileEndpoint = ProfileEndpoint,
        string sessionEndpoint = SessionEndpoint)
    {
        var name = (username ?? "").Trim();
        if (!NamePattern.IsMatch(name))
        {
            throw new MojangSkinException(MojangSkinError.InvalidName,
                "玩家名需为 3–16 位字母、数字或下划线（正版玩家名规则）。");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        var token = deadline.Token;

        try
        {
            var (id, realName) = await ResolveProfileAsync(name, profileEndpoint, token).ConfigureAwait(false);
            var uuid = FormatUuid(id);
            var (skinUrl, capeUrl, model) = await ResolveTexturesAsync(uuid, sessionEndpoint, token).ConfigureAwait(false);
            var png = await DownloadPngAsync(skinUrl, token).ConfigureAwait(false);
            var (width, height) = ValidatePng(png);
            return new MojangSkinProfile(realName, uuid, skinUrl, capeUrl, model, png, width, height);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MojangSkinException(MojangSkinError.Timeout,
                $"连接 Mojang 超时（{Timeout.TotalSeconds:0} 秒内没有完成）。请检查网络、代理或 DNS 后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new MojangSkinException(MojangSkinError.Network,
                "网络错误：无法连接 Mojang（" + ex.Message + "）。请检查网络或代理设置。", null, ex);
        }
    }

    // ------------------------------------------------------------ 第一步：玩家名 → UUID

    private static async Task<(string Id, string Name)> ResolveProfileAsync(
        string name, string profileEndpoint, CancellationToken ct)
    {
        var url = profileEndpoint + Uri.EscapeDataString(name);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var status = (int)resp.StatusCode;

        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw NotFound(name);
        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw RateLimited(429);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw RateLimited(403);
        if (status == 400)
            throw new MojangSkinException(MojangSkinError.InvalidName,
                "Mojang 拒绝了这个玩家名（HTTP 400），请检查拼写与字符。", 400);
        if (!resp.IsSuccessStatusCode)
            throw Bad($"查询玩家档案失败（HTTP {status}）。", status);

        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        // Mojang 对不存在的名字有时给 404，有时给 200 + 空 body，两种都按「查无此人」处理
        if (string.IsNullOrWhiteSpace(text)) throw NotFound(name);

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var idEl) || idEl.GetString() is not { Length: > 0 } id)
                throw Bad("Mojang 返回的玩家档案里没有 UUID。", status);
            var realName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? name : name;
            return (id, realName);
        }
        catch (JsonException ex)
        {
            throw Bad("Mojang 返回的不是有效 JSON（可能被网络代理或防火墙拦截）。", status, ex);
        }
    }

    // ------------------------------------------------------------ 第二步：UUID → 纹理地址

    private static async Task<(string SkinUrl, string? CapeUrl, string Model)> ResolveTexturesAsync(
        string uuid, string sessionEndpoint, CancellationToken ct)
    {
        // 会话服务器要的是不带连字符的 32 位 UUID
        var url = sessionEndpoint + uuid.Replace("-", "");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var status = (int)resp.StatusCode;

        if (resp.StatusCode == HttpStatusCode.NoContent)
            throw new MojangSkinException(MojangSkinError.NotFound,
                "该玩家没有公开的皮肤档案（Mojang 返回 204）。");
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new MojangSkinException(MojangSkinError.NotFound,
                "Mojang 找不到该玩家的皮肤档案（HTTP 404）。");
        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw RateLimited(429);
        if (resp.StatusCode == HttpStatusCode.Forbidden)
            throw RateLimited(403);
        if (!resp.IsSuccessStatusCode)
            throw Bad($"读取皮肤档案失败（HTTP {status}）。", status);

        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
            throw new MojangSkinException(MojangSkinError.NotFound, "该玩家的皮肤档案是空的。");

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Array)
                throw NoSkin();

            string? textureValue = null;
            foreach (var prop in props.EnumerateArray())
            {
                if (prop.ValueKind != JsonValueKind.Object) continue;
                if (!prop.TryGetProperty("name", out var n) || n.GetString() != "textures") continue;
                if (prop.TryGetProperty("value", out var v) && v.GetString() is { Length: > 0 } value)
                {
                    textureValue = value;
                    break;
                }
            }
            if (textureValue is null) throw NoSkin();

            var decoded = DecodeBase64(textureValue);
            using var texDoc = JsonDocument.Parse(decoded);
            if (!texDoc.RootElement.TryGetProperty("textures", out var textures) ||
                textures.ValueKind != JsonValueKind.Object)
                throw NoSkin();

            if (!textures.TryGetProperty("SKIN", out var skinEl) || skinEl.ValueKind != JsonValueKind.Object ||
                !skinEl.TryGetProperty("url", out var skinUrlEl) ||
                skinUrlEl.GetString() is not { Length: > 0 } skinRaw)
                throw NoSkin();

            var model = "classic";
            if (skinEl.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
                meta.TryGetProperty("model", out var modelEl) &&
                string.Equals(modelEl.GetString(), "slim", StringComparison.OrdinalIgnoreCase))
                model = "slim";

            string? capeUrl = null;
            if (textures.TryGetProperty("CAPE", out var capeEl) && capeEl.ValueKind == JsonValueKind.Object &&
                capeEl.TryGetProperty("url", out var capeUrlEl) && capeUrlEl.GetString() is { Length: > 0 } capeRaw)
                capeUrl = NormalizeTextureUrl(capeRaw);

            return (NormalizeTextureUrl(skinRaw), capeUrl, model);
        }
        catch (MojangSkinException) { throw; }
        catch (FormatException ex)
        {
            throw Bad("皮肤纹理数据不是有效的 base64（数据可能被截断）。", status, ex);
        }
        catch (JsonException ex)
        {
            throw Bad("皮肤纹理数据不是有效 JSON（可能被网络代理篡改）。", status, ex);
        }
    }

    private static string DecodeBase64(string value)
    {
        // 标准 base64 偶尔会缺 padding；个别镜像会给出 URL-safe 变体，这里一并容错
        var s = value.Trim().Replace('-', '+').Replace('_', '/');
        var pad = s.Length % 4;
        if (pad == 2) s += "==";
        else if (pad == 3) s += "=";
        return Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }

    private static string NormalizeTextureUrl(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new MojangSkinException(MojangSkinError.BadResponse, "皮肤地址不是有效的 http(s) 链接：" + raw);
        }

        // Mojang 档案里历史上写的是 http://textures.minecraft.net/...，官方现在也支持 https。
        // 统一升级成 https，避免部分网络对明文 http 做劫持或跳转到广告页。
        if (uri.Scheme == Uri.UriSchemeHttp &&
            uri.Host.EndsWith("minecraft.net", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 };
            return builder.Uri.ToString();
        }
        return uri.ToString();
    }

    // ------------------------------------------------------------ 第三步：下载并校验 PNG

    private static async Task<byte[]> DownloadPngAsync(string skinUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, skinUrl);
        req.Headers.Accept.ParseAdd("image/png");
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var status = (int)resp.StatusCode;

        if (resp.StatusCode == HttpStatusCode.TooManyRequests) throw RateLimited(429);
        if (resp.StatusCode == HttpStatusCode.Forbidden) throw RateLimited(403);
        if (!resp.IsSuccessStatusCode)
            throw Bad($"下载皮肤图片失败（HTTP {status}）。", status);

        var declared = resp.Content.Headers.ContentLength;
        if (declared is > MaxPngBytes)
        {
            throw new MojangSkinException(MojangSkinError.NotPng,
                $"皮肤图片异常大（{declared} 字节），已放弃下载。");
        }

        var bytes = await ReadCappedAsync(resp.Content, ct).ConfigureAwait(false);
        ValidatePng(bytes, resp.Content.Headers.ContentType?.MediaType);
        return bytes;
    }

    private static async Task<byte[]> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            if (ms.Length + n > MaxPngBytes)
                throw new MojangSkinException(MojangSkinError.NotPng, "皮肤图片超过 2MB，已放弃下载。");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// 校验 PNG 文件头与 IHDR 尺寸。返回宽高；不是皮肤则抛 <see cref="MojangSkinException"/>。
    /// 单独公开是为了让控制台自测能直接验证「返回非 PNG」这条分支。
    /// </summary>
    public static (int Width, int Height) ValidatePng(byte[] data, string? contentType = null)
    {
        if (!string.IsNullOrWhiteSpace(contentType) &&
            contentType.IndexOf("png", StringComparison.OrdinalIgnoreCase) < 0 &&
            contentType.IndexOf("octet-stream", StringComparison.OrdinalIgnoreCase) < 0)
        {
            throw new MojangSkinException(MojangSkinError.NotPng,
                $"Mojang 返回的不是图片（Content-Type: {contentType}），可能被拦截页替换。");
        }

        ReadOnlySpan<byte> signature = stackalloc byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        if (data is null || data.Length < 33 || !data.AsSpan(0, 8).SequenceEqual(signature))
        {
            throw new MojangSkinException(MojangSkinError.NotPng,
                "返回的内容不是 PNG 图片（可能被网络代理、防火墙或限流页面替换）。");
        }

        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            throw new MojangSkinException(MojangSkinError.NotPng, "PNG 文件缺少 IHDR 头，文件可能已损坏。");

        var width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
        var standard = (width == 64 && (height == 64 || height == 32)) || (width == 128 && height == 128);
        if (!standard)
        {
            throw new MojangSkinException(MojangSkinError.NotPng,
                $"PNG 尺寸 {width}×{height} 不是标准皮肤（需要 64×64 或 64×32）。");
        }
        return (width, height);
    }

    // ------------------------------------------------------------ 小工具

    /// <summary>把 32 位裸 UUID 加上连字符；长度异常时视为接口返回坏数据。</summary>
    public static string FormatUuid(string raw)
    {
        var hex = new string((raw ?? "").Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        if (hex.Length != 32)
            throw new MojangSkinException(MojangSkinError.BadResponse, "Mojang 返回的 UUID 长度异常：" + raw);
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private static MojangSkinException NotFound(string name) =>
        new(MojangSkinError.NotFound,
            $"未找到正版玩家「{name}」。请检查拼写；只有拥有正版 Java 版账号的名字才能查到皮肤。", 404);

    private static MojangSkinException RateLimited(int status) =>
        new(MojangSkinError.RateLimited,
            $"Mojang 接口限流了（HTTP {status}）。请等待几分钟再试，或更换网络环境。", status);

    private static MojangSkinException NoSkin() =>
        new(MojangSkinError.NoSkin, "该玩家存在，但档案里没有皮肤（使用的是默认皮肤）。");

    private static MojangSkinException Bad(string message, int? status = null, Exception? inner = null) =>
        new(MojangSkinError.BadResponse, message, status, inner);
}