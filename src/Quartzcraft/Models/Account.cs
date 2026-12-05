using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Quartzcraft.Core;

namespace Quartzcraft.Models;

public enum AccountType { Offline, Microsoft, ThirdParty }

public sealed class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public AccountType Type { get; set; } = AccountType.Offline;
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public string? Xuid { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? SkinUrl { get; set; }
    public string? CapeUrl { get; set; }
    public string? SkinModel { get; set; } = "classic";
    public string? AuthServer { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime LastUsedAt { get; set; } = DateTime.Now;

    [JsonIgnore] public bool IsExpired => Type == AccountType.Microsoft && ExpiresAt.HasValue && ExpiresAt.Value <= DateTime.UtcNow.AddMinutes(2);
    [JsonIgnore] public string TypeName => Type switch
    {
        AccountType.Microsoft => "微软账号",
        AccountType.ThirdParty => "第三方登录",
        _ => "离线账号"
    };
    [JsonIgnore] public bool HasSkin => !string.IsNullOrEmpty(SkinUrl);
    [JsonIgnore] public string Initial => string.IsNullOrEmpty(Name) ? "?" : Name[..1].ToUpperInvariant();
}

/// <summary>启动器整体状态（launcher.json）。</summary>
public sealed class LauncherState
{
    public double DownloadInstances { get; set; }
    public int LaunchCount { get; set; }
    public TimeSpan TotalPlayTime { get; set; }
    public DateTime? LastLaunch { get; set; }
    public int TotalDownloads { get; set; }
}

/// <summary>"最近游玩 / 固定到首页" 条目。</summary>
public sealed class RecentEntry
{
    public string Kind { get; set; } = "instance";   // instance / world / server
    public string GameDir { get; set; } = "";
    public string Instance { get; set; } = "";
    public string Target { get; set; } = "";          // 世界文件夹名 / 服务器地址
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public string? Extra { get; set; }
    public bool Pinned { get; set; }
    public DateTime LastPlayed { get; set; } = DateTime.Now;
    public int PlayCount { get; set; }

    [JsonIgnore] public string Key => $"{Kind}|{GameDir}|{Instance}|{Target}";
    [JsonIgnore] public string KindLabel => Kind switch { "world" => "世界", "server" => "服务器", _ => "实例" };
}

public sealed class RecentStore
{
    public List<RecentEntry> Entries { get; set; } = new();

    public static RecentStore Load() => Json.Load<RecentStore>(Paths.RecentFile) ?? new RecentStore();
    public void Save() => Json.Save(Paths.RecentFile, this);
}

public sealed class AccountStore
{
    public List<Account> Accounts { get; set; } = new();
    public string? SelectedId { get; set; }

    /// <summary>
    /// 账号集合会被两条线程同时碰：启动线程刷新令牌时替换 Microsoft 账号，UI 线程在
    /// 渲染账号栏 / 拼启动参数时枚举。List 不是线程安全的，枚举中遇到 RemoveAll 会直接抛
    /// “Collection was modified”。所有读写统一走这把锁，对外只给 Snapshot()。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public object Sync { get; } = new();

    public List<Account> Snapshot()
    {
        lock (Sync) return Accounts.ToList();
    }

    public Account? FindById(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (Sync) return Accounts.FirstOrDefault(a => a.Id == id);
    }

    /// <summary>用同一个对象替换同 UUID 的微软账号（保持 Id 不变，收藏/历史仍能关联）。</summary>
    public void ReplaceMicrosoft(string uuid, Account account)
    {
        lock (Sync)
        {
            Accounts.RemoveAll(a => a.Type == AccountType.Microsoft && a.Uuid == uuid);
            Accounts.Add(account);
        }
    }

    public static AccountStore Load() => Json.Load<AccountStore>(Paths.AccountsFile) ?? new AccountStore();

    /// <summary>上次保存是否失败（杀毒软件拦截写盘时会失败，UI 要提示用户）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LastSaveFailed { get; private set; }

    public bool Save()
    {
        var ok = Json.Save(Paths.AccountsFile, this);
        LastSaveFailed = !ok;
        return ok;
    }
}
