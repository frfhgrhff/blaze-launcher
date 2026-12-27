using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;

namespace Quartzcraft.WebShell;

/// <summary>Minecraft Java 版服务器列表 Ping（SLP）：用于首页「固定的服务器」显示实时在线人数与开 / 关服。</summary>
public sealed partial class WebBridge
{
    private async Task<object?> ServerPingAsync(JsonElement p)
    {
        var address = Str(p, "address").Trim();
        if (address.Length == 0) return new { ok = false, error = "请输入服务器地址" };

        // 优先走 Rust 原生核心（breeze_server_ping）：带 DNS SRV 查询（_minecraft._tcp.域名）+ SLP 握手。
        // 只直连 域名:25565 会把靠 SRV 指向真实主机 / 端口的在线服务器误判成「关服」。
        // 原生不可用（或 QC_NO_RUST_CORE=1）时回退到下面的 C# 直连实现。
        if (BreezeCore.TryServerPing(address) is { } native)
        {
            string NS(string k) => native.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int? NI(string k) => native.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : (int?)null;
            bool NB(string k) => native.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            if (!NB("ok"))
            {
                Log.Warn("WebBridge", $"服务器探测失败（Rust 核心）：{address} → {NS("error")}（{NI("latencyMs") ?? 0}ms）");
                return new { ok = false, address, host = NS("host"), port = NI("port") ?? 25565, srv = NB("srv"), error = NS("error"), online = (int?)null, latencyMs = NI("latencyMs") ?? 0, engine = BreezeCore.Version };
            }
            Log.Info("WebBridge", $"服务器在线（Rust 核心）：{address} → {NS("resolvedHost")}:{NI("resolvedPort") ?? 25565}{(NB("srv") ? "（SRV）" : "")} 在线 {NI("online")}/{NI("max")}，{NI("latencyMs") ?? 0}ms");
            return new
            {
                ok = true,
                address,
                host = NS("host"),
                port = NI("port") ?? 25565,
                resolvedHost = NS("resolvedHost"),
                resolvedPort = NI("resolvedPort") ?? 25565,
                srv = NB("srv"),
                online = NI("online"),
                max = NI("max"),
                version = NS("version"),
                motd = NS("motd"),
                protocol = NI("protocol"),
                latencyMs = NI("latencyMs") ?? 0,
                engine = BreezeCore.Version,
            };
        }

        try
        {
            var (host, port) = SplitAddress(address);
            var sw = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var result = await ProbeAsync(host, port, cts.Token);
            sw.Stop();
            return new
            {
                ok = true,
                address,
                host,
                port,
                online = result.Online,
                max = result.Max,
                version = result.Version,
                motd = result.Motd,
                protocol = result.Protocol,
                latencyMs = (int)sw.ElapsedMilliseconds,
            };
        }
        catch (OperationCanceledException)
        {
            return new { ok = false, address, error = "连接超时（4 秒）", online = (int?)null };
        }
        catch (Exception ex)
        {
            return new { ok = false, address, error = ex.Message, online = (int?)null };
        }
    }

    private static (string Host, int Port) SplitAddress(string address)
    {
        var s = address.Trim();
        if (s.StartsWith("minecraft://", StringComparison.OrdinalIgnoreCase)) s = s["minecraft://".Length..];
        s = s.TrimEnd('/');
        var port = 25565;
        if (s.StartsWith('['))
        {
            var end = s.IndexOf(']');
            if (end > 0)
            {
                var host = s[1..end];
                if (end + 1 < s.Length && s[end + 1] == ':' && int.TryParse(s[(end + 2)..], out var p)) port = p;
                return (host, port);
            }
        }
        var colon = s.LastIndexOf(':');
        if (colon > 0 && s.IndexOf(':') == colon && int.TryParse(s[(colon + 1)..], out var parsed)) return (s[..colon], parsed);
        return (s, port);
    }

    private sealed record PingInfo(int? Online, int? Max, string Version, string Motd, int? Protocol);

    private static async Task<PingInfo> ProbeAsync(string host, int port, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, ct);
        var stream = tcp.GetStream();

        using (var ms = new MemoryStream())
        {
            WriteVarInt(ms, 0x00);                     // handshake
            WriteVarInt(ms, 0x2F6);                    // protocol 758 (兼容性占位；大多数服务器不校验)
            WriteString(ms, host);
            ms.WriteByte((byte)(port >> 8)); ms.WriteByte((byte)(port & 0xFF));
            WriteVarInt(ms, 1);                        // next state = status
            await WritePacketAsync(stream, ms.ToArray(), ct);
            // status request
            using var req = new MemoryStream();
            WriteVarInt(req, 0x00);
            await WritePacketAsync(stream, req.ToArray(), ct);
        }

        var length = await ReadVarIntAsync(stream, ct);
        if (length <= 0 || length > 2 * 1024 * 1024) throw new InvalidOperationException("服务器返回的数据长度异常");
        var payload = await ReadExactAsync(stream, length, ct);
        using var rd = new MemoryStream(payload);
        var packetId = await ReadVarIntAsync(rd, ct);
        if (packetId != 0x00) throw new InvalidOperationException("不是状态响应包");
        var json = await ReadStringAsync(rd, ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        int? online = null, max = null, protocol = null;
        string version = "", motd = "";
        if (root.TryGetProperty("players", out var players))
        {
            if (players.TryGetProperty("online", out var on) && on.TryGetInt32(out var onv)) online = onv;
            if (players.TryGetProperty("max", out var mx) && mx.TryGetInt32(out var mxv)) max = mxv;
        }
        if (root.TryGetProperty("version", out var v))
        {
            if (v.TryGetProperty("name", out var vn) && vn.ValueKind == JsonValueKind.String) version = vn.GetString() ?? "";
            if (v.TryGetProperty("protocol", out var pr) && pr.TryGetInt32(out var prv)) protocol = prv;
        }
        if (root.TryGetProperty("description", out var desc)) motd = FlattenMotd(desc);
        return new PingInfo(online, max, version, motd, protocol);
    }

    private static string FlattenMotd(JsonElement desc)
    {
        if (desc.ValueKind == JsonValueKind.String) return desc.GetString() ?? "";
        if (desc.ValueKind == JsonValueKind.Object)
        {
            var sb = new StringBuilder();
            if (desc.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) sb.Append(t.GetString());
            if (desc.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Array)
                foreach (var e in extra.EnumerateArray()) sb.Append(FlattenMotd(e));
            return sb.ToString();
        }
        if (desc.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var e in desc.EnumerateArray()) sb.Append(FlattenMotd(e));
            return sb.ToString();
        }
        return "";
    }

    private static void WriteVarInt(Stream s, int value)
    {
        var v = unchecked((uint)value);
        do
        {
            var b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            s.WriteByte(b);
        } while (v != 0);
    }

    private static void WriteString(Stream s, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteVarInt(s, bytes.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    private static async Task WritePacketAsync(Stream s, byte[] data, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        WriteVarInt(ms, data.Length);
        ms.Write(data, 0, data.Length);
        await s.WriteAsync(ms.ToArray(), ct);
    }

    private static async Task<int> ReadVarIntAsync(Stream s, CancellationToken ct)
    {
        var result = 0;
        for (var i = 0; i < 5; i++)
        {
            var buf = new byte[1];
            var n = await s.ReadAsync(buf, ct);
            if (n == 0) throw new EndOfStreamException("服务器关闭了连接");
            var b = buf[0];
            result |= (b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0) return result;
        }
        throw new InvalidDataException("VarInt 过长");
    }

    private static async Task<byte[]> ReadExactAsync(Stream s, int length, CancellationToken ct)
    {
        var buf = new byte[length];
        var got = 0;
        while (got < length)
        {
            var n = await s.ReadAsync(buf.AsMemory(got, length - got), ct);
            if (n == 0) throw new EndOfStreamException("服务器提前关闭了连接");
            got += n;
        }
        return buf;
    }

    private static async Task<string> ReadStringAsync(Stream s, CancellationToken ct)
    {
        var len = await ReadVarIntAsync(s, ct);
        if (len < 0 || len > 2 * 1024 * 1024) throw new InvalidDataException("字符串长度异常");
        var buf = await ReadExactAsync(s, len, ct);
        return Encoding.UTF8.GetString(buf);
    }
}
