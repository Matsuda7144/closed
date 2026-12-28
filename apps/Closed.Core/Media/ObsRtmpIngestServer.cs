using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Closed.Core.Interop;

namespace Closed.Core.Media;

/// <summary>OBS から抽出した 1 つのエンコード済みメディアフレーム。</summary>
public sealed record ObsEncodedFrame(
    ushort TrackId,
    CloseTrackKind Kind,
    uint ConfigVersion,
    bool IsGroupStart,
    long PtsUs,
    long DtsUs,
    byte Flags,
    byte[] TagBody);

/// <summary>
/// IPv4 ループバック専用の OBS RTMP / Enhanced RTMP v2 取り込みサーバー。
/// Classic（AVC / AAC）および Enhanced RTMP v2（AV1 / HEVC / VP9 / Opus / FLAC）を受け入れ、
/// FLV タグ本体バイト列を無劣化で <see cref="ClosePublisher"/> へ渡せる形式で抽出する。
/// </summary>
public sealed class ObsRtmpIngestServer : IAsyncDisposable
{
    public const string ApplicationName = "live";
    public static readonly string[] EnhancedFourCcList = ["av01", "hvc1", "vp09", "Opus", "fLaC"];

    private readonly string _expectedStreamKey;
    private readonly int _requestedPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _clientGate = new();
    private readonly HashSet<TcpClient> _openClients = [];
    private readonly SemaphoreSlim _handshakeGate = new(4, 4);
    private TcpListener? _listener;
    private TcpClient? _publishedClient;
    private Task? _acceptLoop;
    private int _stopped;
    private uint _configVersion;
    private CloseCodecConfig? _videoConfig;
    private CloseCodecConfig? _audioConfig;

    public event Action<IReadOnlyList<CloseCodecConfig>>? ConfigsUpdated;
    public event Action<ObsEncodedFrame>? FrameReceived;
    public event Action<bool>? PublisherStateChanged;
    public event Action<string>? DiagnosticMessage;

    public int BoundPort { get; private set; }
    public string ServerUrl => $"rtmp://127.0.0.1:{BoundPort}/{ApplicationName}";

    public ObsRtmpIngestServer(int port = 1935, string? streamKey = null)
    {
        _requestedPort = port;
        _expectedStreamKey = string.IsNullOrWhiteSpace(streamKey) ? GenerateStreamKey() : streamKey;
    }

    public static string GenerateStreamKey()
    {
        Span<byte> raw = stackalloc byte[16];
        RandomNumberGenerator.Fill(raw);
        return Convert.ToHexStringLower(raw);
    }

    public void Start()
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("RTMP 取り込みサーバーは既に起動済みです。");
        }
        _listener = new TcpListener(IPAddress.Loopback, _requestedPort);
        _listener.Start(backlog: 2);
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
        DiagnosticMessage?.Invoke($"OBS RTMP 待機開始: {ServerUrl}");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        var activeSessions = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                var acquired = false;
                try
                {
                    acquired = await _handshakeGate.WaitAsync(0, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    CloseClientSafely(client);
                    break;
                }
                if (!acquired)
                {
                    // 未認証ハンドシェイク並列上限超過時は即時切断し、正当な OBS 接続枠を守る。
                    CloseClientSafely(client);
                    continue;
                }

                lock (_clientGate)
                {
                    if (Volatile.Read(ref _stopped) != 0)
                    {
                        _handshakeGate.Release();
                        CloseClientSafely(client);
                        break;
                    }
                    _openClients.Add(client);
                }

                var sessionTask = Task.Run(() => RunClientSessionAsync(client, ct), CancellationToken.None);
                activeSessions.RemoveAll(t => t.IsCompleted);
                activeSessions.Add(sessionTask);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) when (Volatile.Read(ref _stopped) != 0) { }
        finally
        {
            if (activeSessions.Count > 0)
            {
                try
                {
                    await Task.WhenAny(Task.WhenAll(activeSessions), Task.Delay(1000)).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private async Task RunClientSessionAsync(TcpClient client, CancellationToken ct)
    {
        var handshakePermitHeld = true;
        var promotedToPublisher = false;
        try
        {
            await using var stream = client.GetStream();
            await HandleSessionAsync(client, stream, ct, () =>
            {
                lock (_clientGate)
                {
                    if (Volatile.Read(ref _stopped) != 0 || _publishedClient is not null)
                    {
                        return false;
                    }
                    _publishedClient = client;
                    promotedToPublisher = true;
                }
                if (handshakePermitHeld)
                {
                    handshakePermitHeld = false;
                    _handshakeGate.Release();
                }
                PublisherStateChanged?.Invoke(true);
                return true;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref _stopped) != 0) { }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _stopped) == 0)
            {
                DiagnosticMessage?.Invoke($"OBS RTMP セッション終了: {ex.Message}");
            }
        }
        finally
        {
            if (handshakePermitHeld)
            {
                _handshakeGate.Release();
            }
            lock (_clientGate)
            {
                _openClients.Remove(client);
                if (ReferenceEquals(_publishedClient, client))
                {
                    _publishedClient = null;
                }
            }
            CloseClientSafely(client);
            if (promotedToPublisher)
            {
                PublisherStateChanged?.Invoke(false);
            }
        }
    }

    private async Task HandleSessionAsync(TcpClient client, NetworkStream stream, CancellationToken ct, Func<bool> tryPromotePublisher)
    {
        _ = client;
        // ハンドシェイク〜publish 認証完了までは 3 秒タイムアウト＋メッセージ長 64 KiB に制限する。
        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authCts.CancelAfter(TimeSpan.FromSeconds(3));

        await PerformSimpleHandshakeAsync(stream, authCts.Token).ConfigureAwait(false);
        // 1 バイト単位の TCP recv システムコールを削減するため、ハンドシェイク完了後に読込側のみバッファリングする。
        await using var bufferedRead = new BufferedStream(stream, 65536);
        var reader = new RtmpChunkReader(bufferedRead, count =>
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
            {
                return;
            }
            _ = SendProtocolControlUInt32Async(stream, 3, count, ct)
                .ContinueWith(static _ => { }, TaskContinuationOptions.OnlyOnFaulted);
        })
        {
            MaxMessageBytes = 64 * 1024,
        };

        var published = false;
        while (!ct.IsCancellationRequested)
        {
            var readToken = published ? ct : authCts.Token;
            var msg = await reader.ReadAsync(readToken).ConfigureAwait(false);
            if (msg.Type is >= 1 and <= 6)
            {
                await HandleControlAsync(stream, reader, msg, readToken).ConfigureAwait(false);
            }
            else if (msg.Type == 20)
            {
                var stop = await HandleCommandAsync(stream, msg, v =>
                {
                    if (v)
                    {
                        if (!tryPromotePublisher())
                        {
                            return false;
                        }
                        published = true;
                        authCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        reader.MaxMessageBytes = 4 * 1024 * 1024;
                        return true;
                    }
                    published = false;
                    return true;
                }, readToken).ConfigureAwait(false);
                if (stop)
                {
                    break;
                }
            }
            else if (published && msg.Type is 8 or 9)
            {
                HandleMediaMessage(msg);
            }
        }
    }

    private static async Task PerformSimpleHandshakeAsync(NetworkStream stream, CancellationToken ct)
    {
        var c0c1 = new byte[1537];
        await stream.ReadExactlyAsync(c0c1, ct).ConfigureAwait(false);
        if (c0c1[0] != 3)
        {
            throw new InvalidDataException("RTMP v3 のみ対応しています。");
        }

        var response = new byte[3073];
        response[0] = 3;
        RandomNumberGenerator.Fill(response.AsSpan(9, 1528));
        c0c1.AsSpan(1, 1536).CopyTo(response.AsSpan(1537));
        await stream.WriteAsync(response, ct).ConfigureAwait(false);

        var c2 = new byte[1536];
        await stream.ReadExactlyAsync(c2, ct).ConfigureAwait(false);
    }

    private static async Task HandleControlAsync(
        NetworkStream stream, RtmpChunkReader reader, RtmpMessage msg, CancellationToken ct)
    {
        switch (msg.Type)
        {
            case 1 when msg.Payload.Length == 4:
                reader.SetChunkSize(BinaryPrimitives.ReadUInt32BigEndian(msg.Payload));
                break;
            case 2 when msg.Payload.Length == 4:
                reader.Abort(BinaryPrimitives.ReadUInt32BigEndian(msg.Payload));
                break;
            case 5 when msg.Payload.Length == 4:
                reader.AcknowledgementWindow = BinaryPrimitives.ReadUInt32BigEndian(msg.Payload);
                break;
            case 4 when msg.Payload.Length == 6 && BinaryPrimitives.ReadUInt16BigEndian(msg.Payload) == 6:
                var pong = msg.Payload.ToArray();
                pong[1] = 7;
                await SendChunkMessageAsync(stream, 2, 4, 0, pong, ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task<bool> HandleCommandAsync(
        NetworkStream stream, RtmpMessage msg, Func<bool, bool> setPublished, CancellationToken ct)
    {
        var values = RtmpAmf0.Decode(msg.Payload);
        if (values.Count < 2 || values[0] is not string name || values[1] is not double txId)
        {
            return false;
        }

        switch (name)
        {
            case "connect":
                await SendProtocolControlUInt32Async(stream, 5, 2_500_000, ct).ConfigureAwait(false);
                await SendPeerBandwidthAsync(stream, 2_500_000, ct).ConfigureAwait(false);
                await SendProtocolControlUInt32Async(stream, 1, 4096, ct).ConfigureAwait(false);

                var props = new Dictionary<string, object?>
                {
                    ["fmsVer"] = "FMS/3,5,7,7009",
                    ["capabilities"] = 31.0,
                    ["fourCcList"] = EnhancedFourCcList,
                };
                var info = new Dictionary<string, object?>
                {
                    ["level"] = "status",
                    ["code"] = "NetConnection.Connect.Success",
                    ["description"] = "Connection succeeded.",
                    ["objectEncoding"] = 0.0,
                    ["fourCcList"] = EnhancedFourCcList,
                };
                await SendChunkMessageAsync(stream, 3, 20, 0, RtmpAmf0.Encode("_result", txId, props, info), ct)
                    .ConfigureAwait(false);
                return false;

            case "createStream":
                await SendChunkMessageAsync(stream, 3, 20, 0, RtmpAmf0.Encode("_result", txId, null, 1.0), ct)
                    .ConfigureAwait(false);
                return false;

            case "publish":
                var providedKey = values.Count >= 4 && values[3] is string s ? s : "";
                // クエリパラメータ付きキーを正規化
                var cleanKey = providedKey.Split('?', 2)[0];
                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(cleanKey),
                        Encoding.UTF8.GetBytes(_expectedStreamKey)))
                {
                    var reject = new Dictionary<string, object?>
                    {
                        ["level"] = "error",
                        ["code"] = "NetStream.Publish.BadName",
                        ["description"] = "Invalid stream key.",
                    };
                    await SendChunkMessageAsync(stream, 5, 20, 1, RtmpAmf0.Encode("onStatus", 0.0, null, reject), ct)
                        .ConfigureAwait(false);
                    DiagnosticMessage?.Invoke("ストリームキー不一致のため OBS 接続を拒否しました。");
                    return true;
                }

                if (!setPublished(true))
                {
                    var busy = new Dictionary<string, object?>
                    {
                        ["level"] = "error",
                        ["code"] = "NetStream.Publish.BadName",
                        ["description"] = "Already publishing.",
                    };
                    await SendChunkMessageAsync(stream, 5, 20, 1, RtmpAmf0.Encode("onStatus", 0.0, null, busy), ct)
                        .ConfigureAwait(false);
                    return true;
                }

                // Stream Begin (event 0, stream 1)
                var begin = new byte[6];
                BinaryPrimitives.WriteUInt32BigEndian(begin.AsSpan(2, 4), 1);
                await SendChunkMessageAsync(stream, 2, 4, 0, begin, ct).ConfigureAwait(false);

                var okStatus = new Dictionary<string, object?>
                {
                    ["level"] = "status",
                    ["code"] = "NetStream.Publish.Start",
                    ["description"] = "Publishing started.",
                };
                await SendChunkMessageAsync(stream, 5, 20, 1, RtmpAmf0.Encode("onStatus", 0.0, null, okStatus), ct)
                    .ConfigureAwait(false);
                DiagnosticMessage?.Invoke("OBS 配信の受信を開始しました。");
                return false;

            case "releaseStream":
            case "FCPublish":
                await SendChunkMessageAsync(stream, 3, 20, 0, RtmpAmf0.Encode("_result", txId, null, null), ct)
                    .ConfigureAwait(false);
                return false;

            case "FCUnpublish":
            case "deleteStream":
                _ = setPublished(false);
                return true;

            default:
                return false;
        }
    }

    private void HandleMediaMessage(RtmpMessage msg)
    {
        var body = msg.Payload;
        if (body.Length < 2)
        {
            return;
        }

        var dtsUs = (long)msg.Timestamp * 1000L;

        if (msg.Type == 9)
        {
            var isEx = (body[0] & 0x80) != 0;
            if (isEx)
            {
                if (body.Length < 5)
                {
                    return;
                }
                var packetType = body[0] & 0x0F;
                var frameType = (body[0] >> 4) & 0x07;
                var fourCc = Encoding.ASCII.GetString(body, 1, 4);
                var isKeyframe = frameType == 1;

                // SequenceStart (0) または ModEx なしの初期設定ヘッダ
                if (packetType == 0)
                {
                    UpdateCodecConfig(isVideo: true, fourCc.ToLowerInvariant(), body);
                    return;
                }
                // SequenceEnd (2) / Metadata (4) は転送しない
                if (packetType is 2 or 4)
                {
                    return;
                }

                // CodedFrames (1) の場合は 24bit 符号付き CTS を読む
                long ctsMs = 0;
                if (packetType == 1 && body.Length >= 8)
                {
                    ctsMs = ReadSignedInt24(body.AsSpan(5, 3));
                }
                var ptsUs = dtsUs + ctsMs * 1000L;
                var flags = isKeyframe ? CloseMediaFrame.FlagKeyframe : (byte)0;
                FrameReceived?.Invoke(new ObsEncodedFrame(
                    TrackId: 1,
                    Kind: CloseTrackKind.Video,
                    ConfigVersion: Math.Max(1, _configVersion),
                    IsGroupStart: isKeyframe,
                    PtsUs: ptsUs,
                    DtsUs: dtsUs,
                    Flags: flags,
                    TagBody: body));
            }
            else
            {
                // Classic FLV Video (AVC = CodecID 7)
                if (body.Length < 5)
                {
                    return;
                }
                var frameType = (body[0] >> 4) & 0x0F;
                var avcPacketType = body[1];
                if (avcPacketType == 0)
                {
                    UpdateCodecConfig(isVideo: true, "avc1", body);
                    return;
                }
                if (avcPacketType != 1)
                {
                    return;
                }
                var ctsMs = ReadSignedInt24(body.AsSpan(2, 3));
                var ptsUs = dtsUs + (long)ctsMs * 1000L;
                var isKeyframe = frameType == 1;
                var flags = isKeyframe ? CloseMediaFrame.FlagKeyframe : (byte)0;
                FrameReceived?.Invoke(new ObsEncodedFrame(
                    TrackId: 1,
                    Kind: CloseTrackKind.Video,
                    ConfigVersion: Math.Max(1, _configVersion),
                    IsGroupStart: isKeyframe,
                    PtsUs: ptsUs,
                    DtsUs: dtsUs,
                    Flags: flags,
                    TagBody: body));
            }
        }
        else if (msg.Type == 8)
        {
            var soundFormat = (body[0] >> 4) & 0x0F;
            if (soundFormat == 9)
            {
                // Enhanced RTMP v2 Audio
                if (body.Length < 5)
                {
                    return;
                }
                var audioPacketType = body[0] & 0x0F;
                var fourCc = Encoding.ASCII.GetString(body, 1, 4);
                if (audioPacketType == 0)
                {
                    UpdateCodecConfig(isVideo: false, fourCc, body);
                    return;
                }
                if (audioPacketType is 2 or 4 or 5)
                {
                    return;
                }
                FrameReceived?.Invoke(new ObsEncodedFrame(
                    TrackId: 2,
                    Kind: CloseTrackKind.Audio,
                    ConfigVersion: Math.Max(1, _configVersion),
                    IsGroupStart: false,
                    PtsUs: dtsUs,
                    DtsUs: dtsUs,
                    Flags: 0,
                    TagBody: body));
            }
            else if (soundFormat == 10)
            {
                // Classic AAC
                var aacPacketType = body[1];
                if (aacPacketType == 0)
                {
                    UpdateCodecConfig(isVideo: false, "mp4a", body);
                    return;
                }
                FrameReceived?.Invoke(new ObsEncodedFrame(
                    TrackId: 2,
                    Kind: CloseTrackKind.Audio,
                    ConfigVersion: Math.Max(1, _configVersion),
                    IsGroupStart: false,
                    PtsUs: dtsUs,
                    DtsUs: dtsUs,
                    Flags: 0,
                    TagBody: body));
            }
        }
    }

    private void UpdateCodecConfig(bool isVideo, string codecId, byte[] tagBody)
    {
        _configVersion++;
        var cfg = new CloseCodecConfig
        {
            TrackId = isVideo ? (ushort)1 : (ushort)2,
            Kind = isVideo ? (byte)CloseTrackKind.Video : (byte)CloseTrackKind.Audio,
            CodecId = codecId,
            ConfigVersion = _configVersion,
            ConfigBytes = tagBody.ToArray(),
        };
        if (isVideo)
        {
            _videoConfig = cfg;
        }
        else
        {
            _audioConfig = cfg;
        }

        var list = new List<CloseCodecConfig>(2);
        if (_videoConfig is not null) list.Add(_videoConfig);
        if (_audioConfig is not null) list.Add(_audioConfig);
        ConfigsUpdated?.Invoke(list);
        DiagnosticMessage?.Invoke($"コーデック検出: {(isVideo ? "Video" : "Audio")} = {codecId}");
    }

    private static int ReadSignedInt24(ReadOnlySpan<byte> s)
    {
        var v = (s[0] << 16) | (s[1] << 8) | s[2];
        return (v & 0x800000) != 0 ? v | unchecked((int)0xFF000000) : v;
    }

    private static Task SendProtocolControlUInt32Async(
        NetworkStream stream, byte msgType, uint value, CancellationToken ct)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, value);
        return SendChunkMessageAsync(stream, 2, msgType, 0, payload, ct);
    }

    private static Task SendPeerBandwidthAsync(NetworkStream stream, uint bandwidth, CancellationToken ct)
    {
        var payload = new byte[5];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), bandwidth);
        payload[4] = 2; // Dynamic
        return SendChunkMessageAsync(stream, 2, 6, 0, payload, ct);
    }

    private static async Task SendChunkMessageAsync(
        NetworkStream stream, byte csid, byte msgType, uint msgStreamId, byte[] payload, CancellationToken ct)
    {
        const int chunkSize = 4096;
        using var ms = new MemoryStream(12 + payload.Length + 16);
        ms.WriteByte(csid); // fmt=0
        ms.Write([0, 0, 0]); // timestamp
        ms.WriteByte((byte)((payload.Length >> 16) & 0xFF));
        ms.WriteByte((byte)((payload.Length >> 8) & 0xFF));
        ms.WriteByte((byte)(payload.Length & 0xFF));
        ms.WriteByte(msgType);
        Span<byte> sid = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(sid, msgStreamId);
        ms.Write(sid);

        var offset = 0;
        while (offset < payload.Length)
        {
            if (offset > 0)
            {
                ms.WriteByte((byte)(0xC0 | csid)); // fmt=3
            }
            var len = Math.Min(chunkSize, payload.Length - offset);
            ms.Write(payload, offset, len);
            offset += len;
        }
        await stream.WriteAsync(ms.ToArray(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// リスナーと接続中の OBS TCP ソケットを即座に強制切断する（複数回呼び出し安全）。
    /// </summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }
        try { _cts.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        ForceDisconnectActiveClient();
    }

    private void ForceDisconnectActiveClient()
    {
        List<TcpClient> clients;
        lock (_clientGate)
        {
            clients = [.. _openClients];
            _openClients.Clear();
            _publishedClient = null;
        }
        foreach (var client in clients)
        {
            CloseClientSafely(client);
        }
    }

    private static void CloseClientSafely(TcpClient client)
    {
        try { client.Client.Shutdown(SocketShutdown.Both); } catch { }
        try { client.Close(); } catch { }
        try { client.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        var loopCompleted = true;
        if (_acceptLoop is not null)
        {
            var finished = await Task.WhenAny(_acceptLoop, Task.Delay(1500)).ConfigureAwait(false);
            loopCompleted = ReferenceEquals(finished, _acceptLoop);
            if (loopCompleted)
            {
                try { await _acceptLoop.ConfigureAwait(false); } catch { }
            }
        }
        if (loopCompleted)
        {
            try { _cts.Dispose(); } catch { }
        }
    }
}
