using System.Buffers.Binary;
using System.Net.Sockets;
using Closed.Core.Media;
using Xunit;

namespace Closed.Tests;

public sealed class ObsRtmpIngestServerTests
{
    [Fact]
    public async Task Stop_ImmediatelyDisconnectsConnectedRtmpClient()
    {
        const string streamKey = "test-stream-key-1234";
        await using var server = new ObsRtmpIngestServer(port: 0, streamKey: streamKey);
        server.Start();
        var port = server.BoundPort;

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        client.NoDelay = true;
        await using var stream = client.GetStream();

        // RTMP シンプルハンドシェイク (C0+C1 -> S0+S1+S2 -> C2)
        var c0c1 = new byte[1537];
        c0c1[0] = 3;
        await stream.WriteAsync(c0c1);

        var s0s1s2 = new byte[3073];
        await stream.ReadExactlyAsync(s0s1s2);
        Assert.Equal(3, s0s1s2[0]);

        await stream.WriteAsync(s0s1s2.AsMemory(1, 1536));

        // connect -> createStream -> publish
        await SendCommandAsync(stream, 3, 0, RtmpAmf0.Encode("connect", 1.0, new Dictionary<string, object?> { ["app"] = "live" }));
        await SendCommandAsync(stream, 3, 0, RtmpAmf0.Encode("createStream", 2.0, null));
        await SendCommandAsync(stream, 5, 1, RtmpAmf0.Encode("publish", 3.0, null, streamKey, "live"));

        // サーバー応答（_result / onStatus 等）が来るまで短く受信し、ダミー映像タグを送信
        using var drainCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var scratch = new byte[4096];
        try
        {
            while (!drainCts.IsCancellationRequested)
            {
                var n = await stream.ReadAsync(scratch, drainCts.Token);
                if (n == 0) break;
            }
        }
        catch (OperationCanceledException) { }

        // ダミー映像メッセージ送信（配信中状態の維持）
        await SendChunkAsync(stream, 6, 9, 1, [0x17, 0x01, 0x00, 0x00, 0x00, 0x01]);

        // Stop() により接続中のクライアントが 2 秒以内に切断されること
        server.Stop();

        using var disconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var disconnected = false;
        try
        {
            while (!disconnectCts.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(scratch, disconnectCts.Token);
                if (read == 0)
                {
                    disconnected = true;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            disconnected = true;
        }
        Assert.True(disconnected, "Stop() 後に OBS 側 TCP 接続が 2 秒以内に切断されませんでした。");

        await server.DisposeAsync();

        // ポートが解放され、同じポートで直ちに再起動できること
        await using var server2 = new ObsRtmpIngestServer(port: port, streamKey: streamKey);
        server2.Start();
        Assert.Equal(port, server2.BoundPort);
    }

    private static Task SendCommandAsync(NetworkStream stream, byte csid, uint msgStreamId, byte[] payload) =>
        SendChunkAsync(stream, csid, 20, msgStreamId, payload);

    private static async Task SendChunkAsync(NetworkStream stream, byte csid, byte msgType, uint msgStreamId, byte[] payload)
    {
        var header = new byte[12];
        header[0] = csid; // fmt=0
        header[4] = (byte)((payload.Length >> 16) & 0xFF);
        header[5] = (byte)((payload.Length >> 8) & 0xFF);
        header[6] = (byte)(payload.Length & 0xFF);
        header[7] = msgType;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), msgStreamId);

        await stream.WriteAsync(header);
        await stream.WriteAsync(payload);
    }
}
