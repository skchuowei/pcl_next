using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace PCL.Download.Servers;

/// <summary>
/// Minecraft RCON（Source RCON 协议）的最小客户端：
/// 连接 → 密码认证 → 发送一条命令并读取回显，用完即关，不维护长连接。
/// 协议包为小端序：Length(4) + RequestId(4) + Type(4) + Body + 两个 NUL。
/// </summary>
public sealed class RconClient : IDisposable
{
    public const int DefaultPort = 25575;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private const int TypeResponse = 0;
    private const int TypeExecCommand = 2;
    private const int TypeAuth = 3;
    private const int MaxPacketLength = 1024 * 1024;

    private readonly TcpClient _client = new();
    private NetworkStream? _stream;
    private int _nextId = 1;
    private bool _disposed;

    public async Task ConnectAsync(string host, int port, TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("RCON 地址不能为空。", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "RCON 端口必须在 1–65535 之间。");
        if (timeout <= TimeSpan.Zero) timeout = DefaultTimeout;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        try
        {
            await _client.ConnectAsync(host.Trim(), port, linked.Token).ConfigureAwait(false);
            _stream = _client.GetStream();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"连接 RCON 服务器 {host}:{port} 超时。");
        }
        catch (SocketException ex)
        {
            throw new IOException($"无法连接 RCON 服务器 {host}:{port}：{ex.Message}", ex);
        }
    }

    /// <summary>发送认证包；密码错误时服务端返回 RequestId = -1。</summary>
    public async Task AuthenticateAsync(string password, TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero) timeout = DefaultTimeout;
        var requestId = _nextId++;
        await SendPacketAsync(requestId, TypeAuth, password ?? "", cancellationToken).ConfigureAwait(false);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var (id, _, _) = await ReadPacketAsync(linked.Token).ConfigureAwait(false);
                if (id == -1)
                    throw new UnauthorizedAccessException("RCON 认证失败：密码错误，或服务端未启用 RCON。");
                if (id == requestId) return;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("等待 RCON 认证响应超时。");
        }
    }

    /// <summary>发送一条命令，返回服务端回显文本（空回显返回空字符串）。</summary>
    public async Task<string> SendCommandAsync(string command, TimeSpan timeout = default,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("RCON 命令不能为空。", nameof(command));
        if (timeout <= TimeSpan.Zero) timeout = DefaultTimeout;
        var requestId = _nextId++;
        await SendPacketAsync(requestId, TypeExecCommand, command.Trim(), cancellationToken).ConfigureAwait(false);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var (id, type, body) = await ReadPacketAsync(linked.Token).ConfigureAwait(false);
                if (id == requestId && type == TypeResponse) return body;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("等待 RCON 命令响应超时。");
        }
    }

    /// <summary>一次连接完成认证并执行一条命令，适合「测试连接」与单条远程命令。</summary>
    public static async Task<string> ExecuteAsync(string host, int port, string password, string command,
        TimeSpan timeout = default, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("RCON 命令不能为空。", nameof(command));
        if (timeout <= TimeSpan.Zero) timeout = DefaultTimeout;
        using var client = new RconClient();
        await client.ConnectAsync(host, port, timeout, cancellationToken).ConfigureAwait(false);
        await client.AuthenticateAsync(password, timeout, cancellationToken).ConfigureAwait(false);
        return await client.SendCommandAsync(command, timeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendPacketAsync(int requestId, int type, string body, CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new InvalidOperationException("RCON 尚未连接。");
        var bodyBytes = Encoding.UTF8.GetBytes(body ?? "");
        var packetLength = 4 + 4 + bodyBytes.Length + 2;
        var buffer = new byte[4 + packetLength];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), packetLength);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), requestId);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), type);
        bodyBytes.CopyTo(buffer.AsSpan(12));
        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Id, int Type, string Body)> ReadPacketAsync(CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new InvalidOperationException("RCON 尚未连接。");
        var lengthBytes = new byte[4];
        await ReadExactlyAsync(stream, lengthBytes, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length < 10 || length > MaxPacketLength)
            throw new InvalidDataException($"RCON 数据包长度非法：{length}");

        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);
        var id = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
        var type = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
        var body = Encoding.UTF8.GetString(payload, 8, length - 10);
        return (id, type, body);
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken)
                .ConfigureAwait(false);
            if (count == 0) throw new IOException("RCON 连接已被服务端关闭。");
            read += count;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream?.Dispose(); } catch (Exception) { /* 连接已断时关闭异常可忽略 */ }
        try { _client.Dispose(); } catch (Exception) { /* 同上 */ }
    }
}