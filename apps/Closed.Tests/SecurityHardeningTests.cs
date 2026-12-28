using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Closed.Core.Media;
using Closed.Core.Playback;
using Closed.Core.Settings;
using Xunit;

namespace Closed.Tests;

public sealed class SecurityHardeningTests
{
    [Fact]
    public void TryNormalizeExternalWebUrl_RejectsPhishingAndControlUrls()
    {
        Assert.Equal("https://example.com/path?a=1", PlayerStatusFormatter.TryNormalizeExternalWebUrl("https://example.com/path?a=1"));
        Assert.Equal("http://example.com/", PlayerStatusFormatter.TryNormalizeExternalWebUrl("http://example.com"));

        // フィッシング用 UserInfo、制御文字、バックスラッシュ、危険スキーム、2048 文字超を拒否
        Assert.Null(PlayerStatusFormatter.TryNormalizeExternalWebUrl("https://example.com@evil.test/login"));
        Assert.Null(PlayerStatusFormatter.TryNormalizeExternalWebUrl("javascript:alert(1)"));
        Assert.Null(PlayerStatusFormatter.TryNormalizeExternalWebUrl("file:///C:/Windows/win.ini"));
        Assert.Null(PlayerStatusFormatter.TryNormalizeExternalWebUrl("https://example.com/a\nb"));
        Assert.Null(PlayerStatusFormatter.TryNormalizeExternalWebUrl("https://example.com/a%0db"));
        Assert.Null(PlayerStatusFormatter.TryNormalizeExternalWebUrl(@"https://example.com\foo"));
        Assert.Null(PlayerStatusFormatter.TryNormalizeExternalWebUrl("https://example.com/" + new string('a', 2049)));
    }

    [Fact]
    public void AppSettingsStore_IgnoresOversizedSettingsFile()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"closed_oversized_{Guid.NewGuid():N}.json");
        try
        {
            using (var fs = File.Create(tempFile))
            {
                fs.SetLength(AppSettingsStore.MaxSettingsFileBytes + 1024);
            }

            var loaded = AppSettingsStore.Load(tempFile);
            Assert.Equal(new AppSettings().Normalize().PublishTitle, loaded.PublishTitle);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task LibMpvRuntimeProvisioner_RejectsZipWithTooManyEntries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"closed_mpv_zip_test_{Guid.NewGuid():N}");
        var zipPath = Path.Combine(tempDir, "too_many.zip");
        Directory.CreateDirectory(tempDir);
        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                for (var i = 0; i < LibMpvRuntimeProvisioner.MaxArchiveEntries + 2; i++)
                {
                    var entry = zip.CreateEntry($"f_{i}.txt");
                    using var s = entry.Open();
                    s.WriteByte(0x41);
                }
            }

            var zipBytes = await File.ReadAllBytesAsync(zipPath);
            var sha256 = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
            using var handler = new StubZipHandler(zipBytes);
            var provisioner = new LibMpvRuntimeProvisioner(
                "https://github.com/mpv-player/mpv/releases/download/v0.42.0/test.zip",
                sha256,
                handler);

            var targetDir = Path.Combine(tempDir, "out");
            var result = await provisioner.ProvisionAsync(targetDir);
            Assert.False(result.Succeeded);
            Assert.Contains("ファイル数が上限", result.ErrorMessage ?? string.Empty);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ObsRtmpIngestServer_IdleUnauthenticatedClientDoesNotBlockValidObs()
    {
        const string streamKey = "valid-key-after-idle";
        await using var server = new ObsRtmpIngestServer(port: 0, streamKey: streamKey);
        server.Start();

        // 未認証のまま何も送らず放置するローカルクライアント
        using var idleClient = new TcpClient();
        await idleClient.ConnectAsync("127.0.0.1", server.BoundPort);

        // 別接続の正当な OBS クライアントが即座に publish できること
        using var obsClient = new TcpClient();
        await obsClient.ConnectAsync("127.0.0.1", server.BoundPort);
        await using var stream = obsClient.GetStream();

        var c0c1 = new byte[1537];
        c0c1[0] = 3;
        await stream.WriteAsync(c0c1);

        var s0s1s2 = new byte[3073];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await stream.ReadExactlyAsync(s0s1s2, cts.Token);
        await stream.WriteAsync(s0s1s2.AsMemory(1, 1536), cts.Token);

        await SendCommandAsync(stream, 3, 0, RtmpAmf0.Encode("connect", 1.0, new Dictionary<string, object?> { ["app"] = "live" }), cts.Token);
        await SendCommandAsync(stream, 3, 0, RtmpAmf0.Encode("createStream", 2.0, null), cts.Token);
        await SendCommandAsync(stream, 5, 1, RtmpAmf0.Encode("publish", 3.0, null, streamKey, "live"), cts.Token);

        var buf = new byte[4096];
        var total = string.Empty;
        while (!total.Contains("NetStream.Publish.Start", StringComparison.Ordinal))
        {
            var n = await stream.ReadAsync(buf, cts.Token);
            Assert.True(n > 0, "Publish.Start を受信する前に切断されました。");
            total += System.Text.Encoding.Latin1.GetString(buf, 0, n);
        }

        Assert.Contains("NetStream.Publish.Start", total);
    }

    private static async Task SendCommandAsync(NetworkStream stream, byte csid, uint msgStreamId, byte[] payload, CancellationToken ct)
    {
        var header = new byte[12];
        header[0] = csid;
        header[4] = (byte)((payload.Length >> 16) & 0xFF);
        header[5] = (byte)((payload.Length >> 8) & 0xFF);
        header[6] = (byte)(payload.Length & 0xFF);
        header[7] = 20;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), msgStreamId);
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(payload, ct);
    }

    private sealed class StubZipHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            resp.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(resp);
        }
    }
}
