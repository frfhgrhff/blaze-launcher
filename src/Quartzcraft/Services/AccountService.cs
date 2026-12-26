using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

public sealed class AccountChangedEventArgs : EventArgs
{
    public Account? Account { get; init; }
}

/// <summary>
/// 账号服务：离线账号（UUID = 名字的 MD5）、微软账号（设备码 OAuth，需要应用注册 ID）、
/// 第三方登录（authlib-injector 风格接口，例如 LittleSkin / Blessing Skin）。
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "拥有 SemaphoreSlim 的门闩，但类型是进程级单例，随 App 一起存活。")]
public sealed class AccountService
{
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly AppServices _app;

    /// <summary>
    /// 微软账号登录用的 Azure 客户端 ID。
    ///
    /// 正版登录需要用户在 Azure 门户注册一个「移动和桌面应用」并填入它的客户端 ID，
    /// 这是微软的强制要求（不能内置通用 ID）。
    /// 用户填在「设置 → 账号」里，这里读出来用。
    /// </summary>
    /// <summary>
    /// 公共桌面客户端 ID（与 Axolotl 启动器使用同一公开客户端：原生应用 + PKCE / 设备码流程，不含任何密钥）。
    /// 用户留空时直接用它，正版登录开箱可用；填了自定义 Azure 客户端 ID 则优先用用户的。
    /// </summary>
    public const string DefaultMicrosoftClientId = "c7104738-eff0-4fc9-a4ad-59e2c72ec691";

    public string MicrosoftClientId =>
        string.IsNullOrWhiteSpace(_app.Settings.MicrosoftClientId)
            ? DefaultMicrosoftClientId
            : _app.Settings.MicrosoftClientId.Trim();

    public AccountStore Store { get; }
    public event EventHandler<AccountChangedEventArgs>? Changed;

    public AccountService(AppServices app)
    {
        _app = app;
        Store = app.AccountStore;
    }

    public Account? Current => Store.FindById(Store.SelectedId) ?? Store.Snapshot().FirstOrDefault();

    public void Select(Account? account)
    {
        Store.SelectedId = account?.Id;
        Store.Save();
        Changed?.Invoke(this, new AccountChangedEventArgs { Account = account });
    }

    public void Save()
    {
        Store.Save();
        Changed?.Invoke(this, new AccountChangedEventArgs { Account = Current });
    }

    public void Remove(Account account)
    {
        lock (Store.Sync)
        {
            Store.Accounts.Remove(account);
            if (Store.SelectedId == account.Id) Store.SelectedId = Store.Accounts.FirstOrDefault()?.Id;
        }
        Save();
    }

    public Account AddOffline(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("请输入玩家名");
        if (name.Length > 16) throw new ArgumentException("玩家名不能超过 16 个字符");
        if (!name.All(c => char.IsLetterOrDigit(c) || c == '_')) throw new ArgumentException("玩家名只能包含字母、数字和下划线");

        var account = new Account
        {
            Name = name,
            Uuid = OfflineUuid(name),
            Type = AccountType.Offline,
        };
        lock (Store.Sync) Store.Accounts.Add(account);
        Select(account);
        Log.Info("Account", $"添加离线账号 {name}");
        return account;
    }

    /// <summary>
    /// 离线账号的 UUID。算法是 Minecraft 官方约定：<c>UUID.nameUUIDFromBytes("OfflinePlayer:" + name)</c>，
    /// 也就是 MD5 版本 3 的 UUID。这里**不能**换成 SHA256——换了生成的 UUID 和服务端不一致，
    /// 玩家的离线存档 / 权限组会全部对不上。
    /// </summary>
#pragma warning disable CA5351 // MD5 是协议要求，不是用来做安全摘要
    public static string OfflineUuid(string name)
    {
        var md5 = System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        return Convert.ToHexString(md5).ToLowerInvariant();
    }
#pragma warning restore CA5351

    // ------------------------------------------------------------ 第三方登录（authlib-injector 风格）

    public async Task<Account> AddThirdPartyAsync(string apiBase, string email, string password, CancellationToken ct = default)
    {
        var baseUri = apiBase.TrimEnd('/');
        if (!baseUri.StartsWith("http", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("API 地址需以 http(s):// 开头");

        using var req = new HttpRequestMessage(HttpMethod.Post, baseUri + "/authserver/authenticate");
        req.Content = new StringContent(Json.Serialize(new
        {
            username = email,
            password,
            agent = new { name = "Minecraft", version = 1 },
            requestUser = true,
        }), Encoding.UTF8, "application/json");

        using var resp = await DownloadService.Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExtractError(body) ?? $"登录失败（HTTP {(int)resp.StatusCode}）");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var accessToken = root.GetProperty("accessToken").GetString()!;
        var profile = root.GetProperty("selectedProfile");
        var name = profile.GetProperty("name").GetString()!;
        var id = profile.GetProperty("id").GetString()!;
        if (id.Length == 32) id = $"{id[..8]}-{id[8..12]}-{id[12..16]}-{id[16..20]}-{id[20..]}";

        var account = new Account
        {
            Name = name,
            Uuid = id,
            Type = AccountType.ThirdParty,
            AccessToken = accessToken,
            AuthServer = baseUri,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        };
        await TryFillProfileAsync(account, ct);
        lock (Store.Sync)
        {
            Store.Accounts.RemoveAll(a => a.Type == AccountType.ThirdParty && a.Uuid == account.Uuid && a.AuthServer == baseUri);
            Store.Accounts.Add(account);
        }
        Select(account);
        Log.Info("Account", $"第三方登录成功：{name}");
        return account;
    }

    private static string? ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errorMessage", out var msg)) return msg.GetString();
            if (doc.RootElement.TryGetProperty("error", out var err)) return err.ValueKind == JsonValueKind.String ? err.GetString() : err.ToString();
        }
        catch { }
        return null;
    }

    // ------------------------------------------------------------ 微软登录（设备码流程）

    public sealed record DeviceCodeInfo(string UserCode, string VerificationUri, string DeviceCode, int ExpiresInSeconds, int IntervalSeconds);

    [SuppressMessage("Reliability", "CA2000", Justification = "HttpContent 由 HttpClient 在请求结束时释放，此处只是把所有权传出去。")]
    public async Task<DeviceCodeInfo?> StartMicrosoftLoginAsync(string clientId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("尚未配置微软应用客户端 ID。正版登录需要你到「设置 → 账号」填写一个 Azure 客户端 ID（免费申请，步骤见设置页说明）。在此之前可以先用「离线账号」进游戏。");

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = "XboxLive.signin offline_access",
        };
        using var resp = await DownloadService.Http.PostAsync(
            "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode",
            new FormUrlEncodedContent(form), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = ExtractError(body) ?? body[..Math.Min(200, body.Length)];
            if (body.Contains("unauthorized_client") || body.Contains("invalid_client"))
                err = "客户端 ID 无效，或这个 Azure 应用没有开启「个人 Microsoft 帐户」(consumers) 登录（" + err + "）";
            else if (body.Contains("invalid_request"))
                err = "设备码请求被拒绝：请检查客户端 ID 是否是「移动和桌面应用」类型（" + err + "）";
            throw new InvalidOperationException($"获取设备码失败：{err}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        return new DeviceCodeInfo(
            root.GetProperty("user_code").GetString()!,
            root.GetProperty("verification_uri").GetString()!,
            root.GetProperty("device_code").GetString()!,
            root.GetProperty("expires_in").GetInt32(),
            root.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5);
    }

    /// <summary>轮询设备码授权结果，成功后完成 Xbox Live / XSTS / Minecraft 认证。</summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "HttpContent 由 HttpClient 在请求结束时释放，此处只是把所有权传出去。")]
    public async Task<Account?> PollMicrosoftLoginAsync(string clientId, DeviceCodeInfo info, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow.AddSeconds(info.ExpiresInSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(info.IntervalSeconds, 2)), ct);
            using var resp = await DownloadService.Http.PostAsync(
                "https://login.microsoftonline.com/consumers/oauth2/v2.0/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["client_id"] = clientId,
                    ["device_code"] = info.DeviceCode,
                }), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (body.Contains("authorization_pending")) continue;
                if (body.Contains("slow_down")) { await Task.Delay(5000, ct); continue; }
                if (body.Contains("expired_token")) return null;
                throw new InvalidOperationException(ExtractError(body) ?? "微软登录失败");
            }
            using var doc = JsonDocument.Parse(body);
            var access = doc.RootElement.GetProperty("access_token").GetString()!;
            var refresh = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
            return await CompleteMicrosoftAsync(access, refresh, ct);
        }
        return null;
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "HttpContent 由 HttpClient 在请求结束时释放，此处只是把所有权传出去。")]
    public async Task<Account> CompleteMicrosoftAsync(string msAccessToken, string? refreshToken, CancellationToken ct = default, bool select = true)
    {
        // 1) Xbox Live 用户认证
        var xblBody = Json.Serialize(new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = $"d={msAccessToken}",
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT",
        });
        using var xblResp = await DownloadService.Http.PostAsync("https://user.auth.xboxlive.com/user/authenticate",
            new StringContent(xblBody, Encoding.UTF8, "application/json"), ct);
        var xblText = await xblResp.Content.ReadAsStringAsync(ct);
        if (!xblResp.IsSuccessStatusCode) throw new InvalidOperationException($"Xbox Live 认证失败：{(int)xblResp.StatusCode}");
        using var xblDoc = JsonDocument.Parse(xblText);
        var xblToken = xblDoc.RootElement.GetProperty("Token").GetString()!;
        var uhs = xblDoc.RootElement.GetProperty("DisplayClaims").GetProperty("xui")[0].GetProperty("uhs").GetString()!;

        // 2) XSTS 授权
        var xstsBody = Json.Serialize(new
        {
            Properties = new { SandboxId = "RETAIL", UserTokens = new[] { xblToken } },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT",
        });
        using var xstsResp = await DownloadService.Http.PostAsync("https://xsts.auth.xboxlive.com/xsts/authorize",
            new StringContent(xstsBody, Encoding.UTF8, "application/json"), ct);
        var xstsText = await xstsResp.Content.ReadAsStringAsync(ct);
        if (!xstsResp.IsSuccessStatusCode)
        {
            // 借鉴 PCL2 的 Xbox 错误码提示（XErr 字段）
            string hint;
            if (xstsText.Contains("2148916233")) hint = "该微软账号还没有 Xbox 账户，请先到 xbox.com 注册（或登录一次 Xbox 应用）后再试";
            else if (xstsText.Contains("2148916238")) hint = "该账号年龄不足 13 岁（或出生日期未填写），请到 account.live.com 修改出生日期后再试";
            else if (xstsText.Contains("2148916235")) hint = "当前网络所在的国家或地区无法登录 Xbox Live，请更换网络 / 节点后再试";
            else if (xstsText.Contains("2148916227")) hint = "该微软账号已被 Xbox Live 封禁，无法登录";
            else hint = $"该账号可能没有 Xbox 档案，或年龄限制不允许登录 Minecraft（HTTP {(int)xstsResp.StatusCode}）";
            throw new InvalidOperationException("XSTS 授权失败：" + hint);
        }
        using var xstsDoc = JsonDocument.Parse(xstsText);
        var xstsToken = xstsDoc.RootElement.GetProperty("Token").GetString()!;
        var xuid = xstsDoc.RootElement.TryGetProperty("DisplayClaims", out var dc) && dc.GetProperty("xui")[0].TryGetProperty("xid", out var xidEl) ? xidEl.GetString() : null;

        // 3) Minecraft 登录
        using var mcResp = await DownloadService.Http.PostAsync("https://api.minecraftservices.com/authentication/login_with_xbox",
            new StringContent(Json.Serialize(new { identityToken = $"XBL3.0 x={uhs};{xstsToken}" }), Encoding.UTF8, "application/json"), ct);
        var mcText = await mcResp.Content.ReadAsStringAsync(ct);
        if (!mcResp.IsSuccessStatusCode)
        {
            // 同样参考 PCL2：429 太频繁 / 403 当前 IP 异常 / 503 服务问题 / 其他再按「没有 Java 版」提示
            var st = (int)mcResp.StatusCode;
            string reason;
            if (st == 429) reason = "登录尝试太过频繁，请等几分钟后再试";
            else if (st == 403) reason = "当前 IP 的登录尝试异常；如果用了 VPN 或加速器，请关掉或换节点后再试";
            else if (st == 503) reason = "Mojang 服务器暂时不可用，请稍后再试";
            else if (mcText.Contains("ACCOUNT_SUSPENDED")) reason = "该账号已被封禁，无法登录";
            else reason = "请确认该账号已拥有 Minecraft Java 版（HTTP " + st + "）";
            throw new InvalidOperationException("Minecraft 登录失败：" + reason);
        }
        using var mcDoc = JsonDocument.Parse(mcText);
        var mcToken = mcDoc.RootElement.GetProperty("access_token").GetString()!;
        var expiresIn = mcDoc.RootElement.TryGetProperty("expires_in", out var ei) ? ei.GetInt64() : 86400;

        // 4) 获取档案
        var profile = await GetProfileWithTokenAsync(mcToken, ct);

        var account = new Account
        {
            Name = profile.Name,
            Uuid = profile.Uuid,
            Type = AccountType.Microsoft,
            AccessToken = mcToken,
            RefreshToken = refreshToken,
            Xuid = xuid,
            ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
        };
        await TryFillProfileAsync(account, ct);
        Store.ReplaceMicrosoft(account.Uuid, account);
        // 刷新令牌时不能顺手改掉「当前账号」：否则后台刷新 B 会把界面切到 B，
        // 用户点了启动 A，实际启动的却是 B。
        if (select) Select(account);
        Log.Info("Account", $"微软登录成功：{account.Name}");
        return account;
    }

    private static async Task<(string Name, string Uuid)> GetProfileWithTokenAsync(string mcToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", mcToken);
        using var resp = await DownloadService.Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException("该账号没有 Minecraft Java 版档案");
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("name").GetString()!,
                doc.RootElement.GetProperty("id").GetString()!);
    }

    private async Task TryFillProfileAsync(Account account, CancellationToken ct)
    {
        try
        {
            if (account.Type == AccountType.Microsoft && !account.IsExpired)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", account.AccessToken);
                using var resp = await DownloadService.Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("skins", out var skins) || skins.GetArrayLength() == 0) return;
                var skin = skins[0];
                account.SkinUrl = skin.TryGetProperty("url", out var u) ? u.GetString() : null;
                account.SkinModel = skin.TryGetProperty("variant", out var v) ? v.GetString() : "classic";
                if (doc.RootElement.TryGetProperty("capes", out var capes) && capes.GetArrayLength() > 0)
                    account.CapeUrl = capes[0].TryGetProperty("url", out var cu) ? cu.GetString() : null;
                Save();
            }
            else
            {
                // 离线账号从第三方皮肤站尝试拉取（可选，失败静默）
                account.SkinModel ??= "classic";
            }
        }
        catch (Exception ex) { Log.Debug("Account", $"皮肤信息获取失败：{ex.Message}"); }
    }

    /// <summary>确保账号可启动：微软账号 token 过期时尝试刷新。</summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "HttpContent 由 HttpClient 在请求结束时释放，此处只是把所有权传出去。")]
    public async Task<bool> EnsureValidAsync(Account account, CancellationToken ct = default)
    {
        if (account.Type != AccountType.Microsoft || !account.IsExpired) return true;
        if (string.IsNullOrEmpty(MicrosoftClientId) || string.IsNullOrEmpty(account.RefreshToken)) return false;

        await _refreshGate.WaitAsync(ct);
        try
        {
            using var resp = await DownloadService.Http.PostAsync(
                "https://login.microsoftonline.com/consumers/oauth2/v2.0/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = MicrosoftClientId,
                    ["refresh_token"] = account.RefreshToken!,
                    ["scope"] = "XboxLive.signin offline_access",
                }), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) { Log.Warn("Account", "刷新微软登录失败，需重新登录"); return false; }
            using var doc = JsonDocument.Parse(body);
            var access = doc.RootElement.GetProperty("access_token").GetString()!;
            var refresh = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : account.RefreshToken;
            var refreshed = await CompleteMicrosoftAsync(access, refresh, ct, select: false);

            // 新令牌必须写回调用方手里的那个对象：调用方已经拿着这个引用去拼启动参数了，
            // 只替换 Store 里的对象，它就会带着过期 token 启动，进游戏提示「会话失效」。
            if (!ReferenceEquals(refreshed, account))
            {
                account.AccessToken = refreshed.AccessToken;
                account.RefreshToken = refreshed.RefreshToken;
                account.ExpiresAt = refreshed.ExpiresAt;
                account.Xuid = refreshed.Xuid ?? account.Xuid;
                // Store 里换成同一个对象，保证 Id 不变（历史记录 / 收藏都按 Id 关联）
                Store.ReplaceMicrosoft(refreshed.Uuid, account);
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Account", $"刷新失败：{ex.Message}");
            return false;
        }
        finally { _refreshGate.Release(); }
    }
}
