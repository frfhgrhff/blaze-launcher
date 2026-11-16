using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Quartzcraft.Services;

/// <summary>
/// 极简 Source RCON 客户端。Minecraft 服务端在 server.properties 里
/// 打开 <c>enable-rcon=true</c> 并设置 <c>rcon.password</c> 后即可用。
/// 假人 BOT 依赖 Carpet 模组的 <c>/player</c> 指令。
/// </summary>
public sealed class RconClient : IAsyncDisposable
{
    private TcpClient? _client;
    private NetworkStream? _stream;
    private int _requestId = 1;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool Connected => _client?.Connected == true;
    public string Host { get; private set; } = "";
    public int Port { get; private set; }
    public bool Compatible { get; private set; }

    public async Task ConnectAsync(string host, int port, string password, CancellationToken ct = default)
    {
        await DisconnectAsync();
        var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        _client = client;
        _stream = client.GetStream();
        Host = host;
        Port = port;

        var id = _requestId++;
        await SendPacketAsync(id, 3, password, ct);
        var (respId, _, _) = await ReadPacketAsync(ct);
        if (respId == -1)
        {
            await DisconnectAsync();
            throw new InvalidOperationException("RCON 密码错误");
        }
        Compatible = true;
    }

    public async Task<string> SendCommandAsync(string command, CancellationToken ct = default)
    {
        if (_stream is null) throw new InvalidOperationException("尚未连接 RCON");
        await _gate.WaitAsync(ct);
        try
        {
            var id = _requestId++;
            await SendPacketAsync(id, 2, command, ct);
            var (respId, _, body) = await ReadPacketAsync(ct);
            if (respId != id)
                throw new IOException("RCON 响应序号不匹配");
            return body;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SendPacketAsync(int id, int type, string body, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var buffer = new byte[payload.Length + 14];
        WriteInt(buffer, 0, payload.Length + 10);
        WriteInt(buffer, 4, id);
        WriteInt(buffer, 8, type);
        Buffer.BlockCopy(payload, 0, buffer, 12, payload.Length);
        // 结尾两个 0 已经在 new byte[] 里
        await _stream!.WriteAsync(buffer, ct);
        await _stream.FlushAsync(ct);
    }

    private async Task<(int Id, int Type, string Body)> ReadPacketAsync(CancellationToken ct)
    {
        var header = new byte[4];
        await ReadExactAsync(header, ct);
        var length = ReadInt(header, 0);
        if (length < 10 || length > 16 * 1024 * 1024)
            throw new IOException("RCON 包长度异常：" + length);

        var data = new byte[length];
        await ReadExactAsync(data, ct);
        var id = ReadInt(data, 0);
        var type = ReadInt(data, 4);
        var body = Encoding.UTF8.GetString(data, 8, length - 10);
        return (id, type, body);
    }

    private async Task ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            // 服务端卡死或网络半开时 ReadAsync 会一直挂着，调用方（UI 线程）就跟着死等。
            // 每次读都套一层超时，超时按「连接不可用」处理。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            int read;
            try
            {
                read = await _stream!.ReadAsync(buffer.AsMemory(offset), timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("RCON 读取超时（15 秒无响应）");
            }
            if (read <= 0) throw new IOException("RCON 连接已断开");
            offset += read;
        }
    }

    private static void WriteInt(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static int ReadInt(byte[] buffer, int offset) =>
        buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);

    public async Task DisconnectAsync()
    {
        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        _stream = null;
        _client = null;
        Compatible = false;
        await Task.CompletedTask;
    }

    /// <summary>断开连接并释放内部同步量（_gate 之前从不释放，属于资源泄漏）。</summary>
    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _gate.Dispose();
    }
}
