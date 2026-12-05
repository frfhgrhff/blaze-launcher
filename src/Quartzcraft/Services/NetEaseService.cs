using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>一条网易服务器记录（Java 或基岩）。</summary>
public sealed class NetEaseServer
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    /// <summary>java / bedrock</summary>
    public string Edition { get; set; } = "java";
    public string? Note { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.Now;
}

public sealed class NetEaseStore
{
    public List<NetEaseServer> Servers { get; set; } = new();
}

/// <summary>
/// 网易服务器条目管理。
///
/// 说明：网易版 Java / 基岩服的登录态走网易自己的账号体系，没有公开的第三方鉴权协议，
/// 启动器无法替用户完成网易登录。这里做的是「保存地址 + 用已有实例直连 / 唤起客户端」，
/// 直连能否成功取决于该服务器是否允许离线 / 外链登录，失败时会把原因原样返回给界面。
/// </summary>
public sealed class NetEaseService
{
    public NetEaseStore Store { get; }

    public NetEaseService()
    {
        try { Store = Json.Load<NetEaseStore>(FilePath) ?? new NetEaseStore(); }
        catch { Store = new NetEaseStore(); }
    }

    public static string FilePath => Path.Combine(Paths.DataDir, "netease-servers.json");

    public void Save()
    {
        try { Json.Save(FilePath, Store); }
        catch (Exception ex) { Log.Warn("NetEase", "保存网易服务器失败：" + ex.Message); }
    }

    public void Add(NetEaseServer server)
    {
        Store.Servers.RemoveAll(s =>
            string.Equals(s.Name, server.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.Address, server.Address, StringComparison.OrdinalIgnoreCase));
        Store.Servers.Add(server);
        Save();
    }

    public void Remove(NetEaseServer server)
    {
        Store.Servers.Remove(server);
        Save();
    }

    /// <summary>把 "host:port" / "host" 拆成 host 与端口（默认 25565）。</summary>
    public static (string Host, int Port) ParseAddress(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return ("", 25565);

        // 去掉可能粘贴进来的协议前缀与路径
        if (text.Contains("://", StringComparison.Ordinal))
        {
            try { text = new Uri(text).Host + (new Uri(text).IsDefaultPort ? "" : ":" + new Uri(text).Port); }
            catch { }
        }

        var colon = text.LastIndexOf(':');
        if (colon > 0 && colon < text.Length - 1
            && int.TryParse(text[(colon + 1)..], out var port) && port is > 0 and <= 65535)
            return (text[..colon], port);
        return (text, 25565);
    }

    public static string ToServerArgument(string? raw)
    {
        var (host, port) = ParseAddress(raw);
        return port == 25565 ? host : host + ":" + port;
    }
}