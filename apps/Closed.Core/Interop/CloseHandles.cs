using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Closed.Core.Interop;

/// <summary>共有 Rust Tokio ランタイムのマネージラッパー。</summary>
public sealed class CloseRuntime : IDisposable
{
    private nint _handle;

    public CloseRuntime()
    {
        CloseNative.ThrowIfFailed(CloseNative.close_runtime_create(out _handle));
    }

    internal nint Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle == 0, this);
            return _handle;
        }
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
        {
            CloseNative.close_runtime_free(h);
        }
    }
}

/// <summary>配信ノード（Publisher）のマネージラッパー。</summary>
public sealed unsafe class ClosePublisher : IDisposable
{
    private nint _handle;
    private GCHandle _selfPin;
    private int _disposed;

    /// <summary>チャット・制御イベント通知。</summary>
    public event Action<CloseNodeEvent>? EventReceived;

    private ClosePublisher(nint handle, GCHandle selfPin)
    {
        _handle = handle;
        _selfPin = selfPin;
    }

    public static ClosePublisher Start(CloseRuntime runtime, CloseNodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(options);

        var instance = new ClosePublisher(0, default);
        var pin = GCHandle.Alloc(instance);
        var jsonBytes = CloseNative.SerializeOptionsJson(options);
        try
        {
            nint handle;
            fixed (byte* ptr = jsonBytes)
            {
                var status = CloseNative.close_publisher_start(
                    runtime.Handle,
                    ptr,
                    (nuint)jsonBytes.Length,
                    &OnEventCallback,
                    GCHandle.ToIntPtr(pin),
                    out handle);
                CloseNative.ThrowIfFailed(status);
            }

            instance._handle = handle;
            instance._selfPin = pin;
            return instance;
        }
        catch
        {
            if (pin.IsAllocated)
            {
                pin.Free();
            }
            throw;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEventCallback(nint userData, byte* jsonPtr, nuint jsonLen)
    {
        try
        {
            if (userData == 0 || jsonPtr is null || jsonLen == 0)
            {
                return;
            }
            var handle = GCHandle.FromIntPtr(userData);
            if (handle.Target is not ClosePublisher self || Volatile.Read(ref self._disposed) != 0)
            {
                return;
            }
            var ev = CloseNative.ParseEventJson(new ReadOnlySpan<byte>(jsonPtr, (int)jsonLen));
            if (ev is not null)
            {
                self.EventReceived?.Invoke(ev);
            }
        }
        catch
        {
            // コールバック外（Rust スレッド）へマネージ例外を絶対に伝播させない。
        }
    }

    public ClosePublisherInfo GetInfo()
    {
        CloseNative.ThrowIfFailed(CloseNative.close_publisher_get_info_json(GetHandle(), out var ptr, out var len));
        var json = CloseNative.ConsumeUtf8(ptr, len);
        return JsonSerializer.Deserialize<ClosePublisherInfo>(json) ?? new ClosePublisherInfo();
    }

    public void SetConfigs(IReadOnlyList<CloseCodecConfig> configs)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(configs);
        fixed (byte* ptr = json)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_publisher_set_configs_json(GetHandle(), ptr, (nuint)json.Length));
        }
    }

    public void PushObject(
        ushort trackId,
        CloseTrackKind kind,
        uint configVersion,
        bool isGroupStart,
        long ptsUs,
        long dtsUs,
        byte flags,
        ReadOnlySpan<byte> payload)
    {
        fixed (byte* ptr = payload)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_publisher_push_object(
                GetHandle(),
                trackId,
                (byte)kind,
                configVersion,
                isGroupStart ? (byte)1 : (byte)0,
                ptsUs,
                dtsUs,
                flags,
                ptr,
                (nuint)payload.Length));
        }
    }

    public void Flush()
    {
        CloseNative.ThrowIfFailed(CloseNative.close_publisher_flush(GetHandle()));
    }

    public void PostChat(string senderName, string text)
    {
        var nameBytes = Encoding.UTF8.GetBytes(senderName);
        var textBytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* nPtr = nameBytes)
        fixed (byte* tPtr = textBytes)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_publisher_post_chat(
                GetHandle(), nPtr, (nuint)nameBytes.Length, tPtr, (nuint)textBytes.Length));
        }
    }

    public void SetNgWords(IEnumerable<string> words)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(words.ToArray());
        fixed (byte* ptr = json)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_publisher_set_ng_words_json(GetHandle(), ptr, (nuint)json.Length));
        }
    }

    public void TimeoutPeer(string peerIdBase32, ulong durationSeconds)
    {
        var peerBytes = Encoding.UTF8.GetBytes(peerIdBase32);
        fixed (byte* ptr = peerBytes)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_publisher_timeout_peer(GetHandle(), ptr, (nuint)peerBytes.Length, durationSeconds));
        }
    }

    public void BanPeer(string peerIdBase32)
    {
        var peerBytes = Encoding.UTF8.GetBytes(peerIdBase32);
        fixed (byte* ptr = peerBytes)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_publisher_ban_peer(GetHandle(), ptr, (nuint)peerBytes.Length));
        }
    }

    public void UnbanPeer(string peerIdBase32)
    {
        var peerBytes = Encoding.UTF8.GetBytes(peerIdBase32);
        fixed (byte* ptr = peerBytes)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_publisher_unban_peer(GetHandle(), ptr, (nuint)peerBytes.Length));
        }
    }

    public CloseModerationSnapshot GetModerationSnapshot()
    {
        CloseNative.ThrowIfFailed(CloseNative.close_publisher_get_moderation_json(GetHandle(), out var ptr, out var len));
        var json = CloseNative.ConsumeUtf8(ptr, len);
        return JsonSerializer.Deserialize<CloseModerationSnapshot>(json)
            ?? new CloseModerationSnapshot([], [], []);
    }

    public CloseNodeStats GetStats()
    {
        CloseNative.ThrowIfFailed(CloseNative.close_publisher_get_stats_json(GetHandle(), out var ptr, out var len));
        var json = CloseNative.ConsumeUtf8(ptr, len);
        return JsonSerializer.Deserialize<CloseNodeStats>(json) ?? new CloseNodeStats();
    }

    private nint GetHandle()
    {
        var h = Volatile.Read(ref _handle);
        ObjectDisposedException.ThrowIf(h == 0, this);
        return h;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
        {
            // Rust 側イベントタスク完了後に戻るため、直後の GCHandle.Free() は安全。
            CloseNative.close_publisher_stop_and_free(h);
        }
        if (_selfPin.IsAllocated)
        {
            _selfPin.Free();
        }
    }
}

/// <summary>視聴・中継ノード（Subscriber / Relay）のマネージラッパー。</summary>
public sealed unsafe class CloseSubscriber : IDisposable
{
    private nint _handle;
    private GCHandle _selfPin;
    private int _disposed;

    /// <summary>署名検証済みメディアフレーム通知（所有コピー済み）。</summary>
    public event Action<CloseMediaFrame>? MediaFrameReceived;

    /// <summary>チャット・経路・接続・セキュリティイベント通知。</summary>
    public event Action<CloseNodeEvent>? EventReceived;

    private CloseSubscriber(nint handle, GCHandle selfPin)
    {
        _handle = handle;
        _selfPin = selfPin;
    }

    public static CloseSubscriber Connect(CloseRuntime runtime, CloseNodeOptions options, string ticketUri)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(ticketUri);

        var instance = new CloseSubscriber(0, default);
        var pin = GCHandle.Alloc(instance);
        var jsonBytes = CloseNative.SerializeOptionsJson(options);
        var ticketBytes = Encoding.UTF8.GetBytes(ticketUri);
        try
        {
            nint handle;
            fixed (byte* jPtr = jsonBytes)
            fixed (byte* tPtr = ticketBytes)
            {
                var status = CloseNative.close_subscriber_start(
                    runtime.Handle,
                    jPtr,
                    (nuint)jsonBytes.Length,
                    tPtr,
                    (nuint)ticketBytes.Length,
                    &OnObjectCallback,
                    &OnEventCallback,
                    GCHandle.ToIntPtr(pin),
                    out handle);
                CloseNative.ThrowIfFailed(status);
            }

            instance._handle = handle;
            instance._selfPin = pin;
            return instance;
        }
        catch
        {
            if (pin.IsAllocated)
            {
                pin.Free();
            }
            throw;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnObjectCallback(
        nint userData,
        ushort trackId,
        byte trackKind,
        ulong groupSeq,
        uint objectSeq,
        long ptsUs,
        long dtsUs,
        byte flags,
        byte* dataPtr,
        nuint dataLen)
    {
        try
        {
            if (userData == 0)
            {
                return;
            }
            var handle = GCHandle.FromIntPtr(userData);
            if (handle.Target is not CloseSubscriber self || Volatile.Read(ref self._disposed) != 0)
            {
                return;
            }
            var payload = dataPtr is not null && dataLen > 0
                ? new ReadOnlySpan<byte>(dataPtr, (int)dataLen).ToArray()
                : [];
            var frame = new CloseMediaFrame(
                trackId,
                (CloseTrackKind)trackKind,
                groupSeq,
                objectSeq,
                ptsUs,
                dtsUs,
                flags,
                payload);
            self.MediaFrameReceived?.Invoke(frame);
        }
        catch
        {
            // コールバック外へ例外を漏らさない。
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEventCallback(nint userData, byte* jsonPtr, nuint jsonLen)
    {
        try
        {
            if (userData == 0 || jsonPtr is null || jsonLen == 0)
            {
                return;
            }
            var handle = GCHandle.FromIntPtr(userData);
            if (handle.Target is not CloseSubscriber self || Volatile.Read(ref self._disposed) != 0)
            {
                return;
            }
            var ev = CloseNative.ParseEventJson(new ReadOnlySpan<byte>(jsonPtr, (int)jsonLen));
            if (ev is not null)
            {
                self.EventReceived?.Invoke(ev);
            }
        }
        catch
        {
            // コールバック外へ例外を漏らさない。
        }
    }

    public void PostChat(string senderName, string text)
    {
        var nameBytes = Encoding.UTF8.GetBytes(senderName);
        var textBytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* nPtr = nameBytes)
        fixed (byte* tPtr = textBytes)
        {
            CloseNative.ThrowIfFailed(CloseNative.close_subscriber_post_chat(
                GetHandle(), nPtr, (nuint)nameBytes.Length, tPtr, (nuint)textBytes.Length));
        }
    }

    public CloseNodeStats GetStats()
    {
        CloseNative.ThrowIfFailed(CloseNative.close_subscriber_get_stats_json(GetHandle(), out var ptr, out var len));
        var json = CloseNative.ConsumeUtf8(ptr, len);
        return JsonSerializer.Deserialize<CloseNodeStats>(json) ?? new CloseNodeStats();
    }

    private nint GetHandle()
    {
        var h = Volatile.Read(ref _handle);
        ObjectDisposedException.ThrowIf(h == 0, this);
        return h;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0)
        {
            CloseNative.close_subscriber_stop_and_free(h);
        }
        if (_selfPin.IsAllocated)
        {
            _selfPin.Free();
        }
    }
}
