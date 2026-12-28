using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Closed.Core.Interop;

namespace Closed.Core.Media;

/// <summary>
/// 受信した Classic / Enhanced RTMP メディアフレームを FLV ストリームへ無劣化で再構成し、
/// ループバック HTTP（<c>http://127.0.0.1:&lt;port&gt;/live/&lt;token&gt;.flv</c>）で <c>libmpv</c> 等へ供給するサーバー。
/// </summary>
public sealed class LoopbackFlvStreamServer : IAsyncDisposable
{
    private const int MaxGopTags = 180;
    private const int MaxClients = 8;
    private const int MaxHeaderBytes = 4096;
    private readonly string _accessToken = GenerateAccessToken();
    private readonly object _gate = new();
    private readonly List<Channel<byte[]>> _clients = [];
    private readonly List<byte[]> _currentGopTags = [];
    private readonly CancellationTokenSource _cts = new();
    private TaskCompletionSource _configReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private byte[]? _videoConfigBody;
    private byte[]? _audioConfigBody;
    private byte[]? _videoHeaderTag;
    private byte[]? _audioHeaderTag;
    private long? _baseDtsUs;
    private bool _hasSentKeyframe;

    public int BoundPort { get; private set; }
    public string StreamUrl => $"http://127.0.0.1:{BoundPort}/live/{_accessToken}.flv";

    private static string GenerateAccessToken()
    {
        Span<byte> raw = stackalloc byte[16];
        RandomNumberGenerator.Fill(raw);
        return Convert.ToHexStringLower(raw);
    }

    public void Start()
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("Loopback FLV サーバーは既に起動済みです。");
        }
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(backlog: 8);
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
    }

    public void UpdateConfigs(IReadOnlyList<CloseCodecConfig> configs)
    {
        List<(Channel<byte[]> Client, byte[] Tag)> pushedHeaders = [];
        lock (_gate)
        {
            var changed = false;
            foreach (var cfg in configs)
            {
                if (cfg.ConfigBytes.Length == 0)
                {
                    continue;
                }
                if (cfg.Kind == (byte)CloseTrackKind.Video)
                {
                    if (_videoConfigBody is null || !_videoConfigBody.AsSpan().SequenceEqual(cfg.ConfigBytes))
                    {
                        _videoConfigBody = cfg.ConfigBytes.ToArray();
                        _videoHeaderTag = BuildFlvTag(9, 0, cfg.ConfigBytes);
                        changed = true;
                        foreach (var c in _clients) pushedHeaders.Add((c, _videoHeaderTag));
                    }
                }
                else if (cfg.Kind == (byte)CloseTrackKind.Audio)
                {
                    if (_audioConfigBody is null || !_audioConfigBody.AsSpan().SequenceEqual(cfg.ConfigBytes))
                    {
                        _audioConfigBody = cfg.ConfigBytes.ToArray();
                        _audioHeaderTag = BuildFlvTag(8, 0, cfg.ConfigBytes);
                        changed = true;
                        foreach (var c in _clients) pushedHeaders.Add((c, _audioHeaderTag));
                    }
                }
            }

            if (changed)
            {
                _baseDtsUs = null;
                _hasSentKeyframe = false;
                _currentGopTags.Clear();
                if (_videoHeaderTag is not null || _audioHeaderTag is not null)
                {
                    _configReady.TrySetResult();
                }
            }
        }

        foreach (var (client, tag) in pushedHeaders)
        {
            client.Writer.TryWrite(tag);
        }
    }

    public void PushFrame(CloseMediaFrame frame)
    {
        if (frame.Payload.Length == 0)
        {
            return;
        }

        byte[] tag;
        List<Channel<byte[]>> targets;
        lock (_gate)
        {
            if (frame.Kind == CloseTrackKind.Video)
            {
                if (!_hasSentKeyframe)
                {
                    if (!frame.IsKeyframe)
                    {
                        return;
                    }
                    _hasSentKeyframe = true;
                }
            }
            else if (!_hasSentKeyframe && _videoHeaderTag is not null)
            {
                // 映像ありの配信では最初のキーフレーム到着まで音声を保留して A/V 同期を取る。
                return;
            }

            _baseDtsUs ??= frame.DtsUs;
            var tsMs = (uint)Math.Max(0, (frame.DtsUs - _baseDtsUs.Value) / 1000L);
            var tagType = frame.Kind == CloseTrackKind.Video ? (byte)9 : (byte)8;
            tag = BuildFlvTag(tagType, tsMs, frame.Payload);

            // 途中参加クライアントが次のキーフレームを待たず即座に 1 コマ目を出せるよう最新 GOP を保持。
            if (frame.Kind == CloseTrackKind.Video && frame.IsKeyframe)
            {
                _currentGopTags.Clear();
                _currentGopTags.Add(tag);
            }
            else if (_currentGopTags.Count > 0 && _currentGopTags.Count < MaxGopTags)
            {
                _currentGopTags.Add(tag);
            }

            targets = [.. _clients];
        }

        foreach (var ch in targets)
        {
            ch.Writer.TryWrite(tag);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        Channel<byte[]>? queue = null;
        try
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();

            // HTTP ヘッダを 3 秒タイムアウト・上限 4096 bytes で終端まで読む
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(TimeSpan.FromSeconds(3));
            var reqBytes = new byte[MaxHeaderBytes];
            var totalRead = 0;
            var headerEnd = -1;
            while (totalRead < reqBytes.Length)
            {
                var read = await stream.ReadAsync(reqBytes.AsMemory(totalRead), headerCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }
                totalRead += read;
                headerEnd = reqBytes.AsSpan(0, totalRead).IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    break;
                }
            }
            if (headerEnd < 0)
            {
                await WriteAsciiAsync(stream, "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n", ct)
                    .ConfigureAwait(false);
                return;
            }

            var reqText = Encoding.ASCII.GetString(reqBytes, 0, headerEnd);
            var lines = reqText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                await WriteAsciiAsync(stream, "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n", ct)
                    .ConfigureAwait(false);
                return;
            }

            var expectedPathPrefix = $"/live/{_accessToken}.flv";
            var parts = lines[0].Split(' ');
            var requestOk = parts.Length == 3
                && string.Equals(parts[0], "GET", StringComparison.Ordinal)
                && string.Equals(parts[1], expectedPathPrefix, StringComparison.Ordinal)
                && (string.Equals(parts[2], "HTTP/1.1", StringComparison.Ordinal)
                    || string.Equals(parts[2], "HTTP/1.0", StringComparison.Ordinal));
            if (!requestOk)
            {
                await WriteAsciiAsync(stream, "HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n", ct)
                    .ConfigureAwait(false);
                return;
            }

            // Host ヘッダを行単位で完全一致検証（部分一致による DNS リバインディング回避）
            string? hostValue = null;
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }
                if (lines[i].AsSpan(0, colon).Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    hostValue = lines[i][(colon + 1)..].Trim();
                    break;
                }
            }

            var hostAllowed = hostValue is not null
                && (string.Equals(hostValue, $"127.0.0.1:{BoundPort}", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(hostValue, $"localhost:{BoundPort}", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(hostValue, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(hostValue, "localhost", StringComparison.OrdinalIgnoreCase));
            if (!hostAllowed)
            {
                await WriteAsciiAsync(stream, "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n", ct)
                    .ConfigureAwait(false);
                return;
            }

            // 同時接続数上限チェック
            lock (_gate)
            {
                if (_clients.Count >= MaxClients)
                {
                    // ロック外で 503 を返すためフラグ判定
                    queue = null;
                }
                else
                {
                    queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
                    {
                        FullMode = BoundedChannelFullMode.DropOldest,
                        SingleReader = true,
                    });
                    _clients.Add(queue);
                }
            }
            if (queue is null)
            {
                await WriteAsciiAsync(stream, "HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\n\r\n", ct)
                    .ConfigureAwait(false);
                return;
            }

            var header = "HTTP/1.1 200 OK\r\n"
                + "Content-Type: video/x-flv\r\n"
                + "Cache-Control: no-store\r\n"
                + "Connection: close\r\n\r\n";
            await WriteAsciiAsync(stream, header, ct).ConfigureAwait(false);

            // シーケンスヘッダがまだ到着していない場合は最大 10 秒待機してから FLV を開始する。
            Task? waitCfg;
            lock (_gate)
            {
                waitCfg = (_videoHeaderTag is null && _audioHeaderTag is null) ? _configReady.Task : null;
            }
            if (waitCfg is not null)
            {
                try
                {
                    await waitCfg.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
            }

            // FLV v1 ヘッダ + シーケンスヘッダ + 直近 GOP キャッシュ送出
            byte[]? videoHdr;
            byte[]? audioHdr;
            List<byte[]> gopSnapshot;
            lock (_gate)
            {
                videoHdr = _videoHeaderTag;
                audioHdr = _audioHeaderTag;
                gopSnapshot = [.. _currentGopTags];
            }

            byte[] flvHeader = [0x46, 0x4C, 0x56, 0x01, 0x05, 0x00, 0x00, 0x00, 0x09, 0x00, 0x00, 0x00, 0x00];
            await stream.WriteAsync(flvHeader, ct).ConfigureAwait(false);
            if (videoHdr is not null)
            {
                await stream.WriteAsync(videoHdr, ct).ConfigureAwait(false);
            }
            if (audioHdr is not null)
            {
                await stream.WriteAsync(audioHdr, ct).ConfigureAwait(false);
            }
            foreach (var gopTag in gopSnapshot)
            {
                await stream.WriteAsync(gopTag, ct).ConfigureAwait(false);
            }

            await foreach (var tag in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await stream.WriteAsync(tag, ct).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            if (queue is not null)
            {
                lock (_gate)
                {
                    _clients.Remove(queue);
                }
            }
            client.Dispose();
        }
    }

    private static byte[] BuildFlvTag(byte tagType, uint timestampMs, byte[] body)
    {
        var dataLen = body.Length;
        var outBuf = new byte[11 + dataLen + 4];
        outBuf[0] = tagType;
        outBuf[1] = (byte)((dataLen >> 16) & 0xFF);
        outBuf[2] = (byte)((dataLen >> 8) & 0xFF);
        outBuf[3] = (byte)(dataLen & 0xFF);
        outBuf[4] = (byte)((timestampMs >> 16) & 0xFF);
        outBuf[5] = (byte)((timestampMs >> 8) & 0xFF);
        outBuf[6] = (byte)(timestampMs & 0xFF);
        outBuf[7] = (byte)((timestampMs >> 24) & 0xFF);
        // StreamID = 0 (bytes 8..11)
        body.CopyTo(outBuf, 11);
        BinaryPrimitives.WriteUInt32BigEndian(outBuf.AsSpan(11 + dataLen, 4), (uint)(11 + dataLen));
        return outBuf;
    }

    private static async Task WriteAsciiAsync(Stream stream, string text, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        lock (_gate)
        {
            foreach (var ch in _clients)
            {
                ch.Writer.TryComplete();
            }
            _clients.Clear();
        }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}
