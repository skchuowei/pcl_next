using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PCL.Download.Servers;

namespace PCL.Download.Tests;

/// <summary>RCON 客户端：用本机回环假服务端验证认证、命令回显、密码错误与超时。</summary>
public class RconClientTests
{
    [Fact]
    public async Task ExecuteAsync_认证成功时返回命令回显()
    {
        await using var server = new FakeRconServer("secret", "There are 2 of a max of 20 players online");
        var reply = await RconClient.ExecuteAsync("127.0.0.1", server.Port, "secret", "list",
            TimeSpan.FromSeconds(3));
        Assert.Equal("There are 2 of a max of 20 players online", reply);
        Assert.Equal("list", server.LastCommand);
    }

    [Fact]
    public async Task ExecuteAsync_密码错误时抛认证异常()
    {
        await using var server = new FakeRconServer("secret", "ok");
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            RconClient.ExecuteAsync("127.0.0.1", server.Port, "wrong", "list", TimeSpan.FromSeconds(3)));
        Assert.Contains("认证失败", ex.Message);
        Assert.Null(server.LastCommand);
    }

    [Fact]
    public async Task ExecuteAsync_服务端不回包时超时()
    {
        await using var server = new FakeRconServer("secret", "never", hangOnCommand: true);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            RconClient.ExecuteAsync("127.0.0.1", server.Port, "secret", "list", TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task ExecuteAsync_空命令直接拒绝()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RconClient.ExecuteAsync("127.0.0.1", RconClient.DefaultPort, "secret", "   "));
    }

    /// <summary>只处理一条连接的极简 RCON 假服务端。</summary>
    private sealed class FakeRconServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serveTask;
        private readonly string _password;
        private readonly string _response;
        private readonly bool _hangOnCommand;

        public int Port { get; }
        public string? LastCommand { get; private set; }

        public FakeRconServer(string password, string response, bool hangOnCommand = false)
        {
            _password = password;
            _response = response;
            _hangOnCommand = hangOnCommand;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serveTask = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                var stream = client.GetStream();
                var auth = await ReadPacketAsync(stream, _cts.Token);
                if (auth.Type != 3)
                {
                    await WritePacketAsync(stream, -1, 0, "", _cts.Token);
                    return;
                }
                if (auth.Body != _password)
                {
                    await WritePacketAsync(stream, -1, 0, "", _cts.Token);
                    return;
                }
                await WritePacketAsync(stream, auth.Id, 2, "", _cts.Token);
                var command = await ReadPacketAsync(stream, _cts.Token);
                if (_hangOnCommand)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token);
                    return;
                }
                LastCommand = command.Body;
                await WritePacketAsync(stream, command.Id, 0, _response, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                // 测试用后取消，正常退出
            }
            catch (IOException)
            {
                // 客户端超时断开，同样视为流程结束
            }
        }

        private static async Task<(int Id, int Type, string Body)> ReadPacketAsync(NetworkStream stream,
            CancellationToken cancellationToken)
        {
            var lengthBytes = new byte[4];
            await ReadExactAsync(stream, lengthBytes, cancellationToken);
            var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
            var payload = new byte[length];
            await ReadExactAsync(stream, payload, cancellationToken);
            var id = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
            var type = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
            return (id, type, Encoding.UTF8.GetString(payload, 8, length - 10));
        }

        private static async Task WritePacketAsync(NetworkStream stream, int id, int type, string body,
            CancellationToken cancellationToken)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var length = 4 + 4 + bodyBytes.Length + 2;
            var buffer = new byte[4 + length];
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), length);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), id);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), type);
            bodyBytes.CopyTo(buffer.AsSpan(12));
            await stream.WriteAsync(buffer, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken);
                if (count == 0) throw new IOException("closed");
                read += count;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _serveTask; } catch (Exception) { /* 测试清理异常不影响结果 */ }
            _cts.Dispose();
        }
    }
}