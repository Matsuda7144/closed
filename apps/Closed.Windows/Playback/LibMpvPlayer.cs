using System.Globalization;
using System.Runtime.InteropServices;
using Closed.Core.Playback;

namespace Closed.Windows.Playback;

/// <summary><c>libmpv</c> のハードウェアデコードモード。</summary>
public enum LibMpvHwdecMode
{
    D3d11va = 0,
    AutoSafe = 1,
    AutoCopy = 2,
    Software = 3,
}

/// <summary>リアルタイム音量自動調整（ラウドネス正規化）モード。</summary>
public enum LibMpvLoudnessMode
{
    Off = 0,
    Standard = 1,
    Strong = 2,
}

/// <summary><c>libmpv</c> の現在の描画・デコード診断情報。</summary>
public sealed record LibMpvDiagnostics(string Vo, string HwdecCurrent, string VideoCodec);

/// <summary><c>libmpv</c> から読み取った再生統計。</summary>
public sealed record LibMpvPlaybackStats(int Width, int Height, double? Fps, double? BitrateBps);

/// <summary>
/// <c>libmpv-2.dll</c>（Client API v2）を動的ロードして WinForms パネルへ埋め込む最小低遅延プレイヤー。
/// </summary>
public sealed unsafe class LibMpvPlayer : IDisposable
{
    private const uint ExpectedApiMajor = 2;
    private const int MpvFormatInt64 = 4;
    private const int MpvFormatDouble = 5;
    private const string LoudnessFilterLabel = "closed_loudnorm";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ClientApiVersionFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint CreateFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitializeFn(nint ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TerminateDestroyFn(nint ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetOptionStringFn(nint ctx, byte* name, byte* data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetPropertyStringFn(nint ctx, byte* name, byte* data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CommandFn(nint ctx, byte** args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint WaitEventFn(nint ctx, double timeoutSeconds);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void WakeupFn(nint ctx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte* GetPropertyStringFn(nint ctx, byte* name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPropertyInt64Fn(nint ctx, byte* name, int format, out long data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetPropertyDoubleFn(nint ctx, byte* name, int format, out double data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeFn(void* data);

    private readonly object _gate = new();
    private nint _library;
    private nint _ctx;
    private readonly TerminateDestroyFn _destroy;
    private readonly SetPropertyStringFn _setPropertyString;
    private readonly CommandFn _command;
    private readonly WaitEventFn _waitEvent;
    private readonly WakeupFn _wakeup;
    private readonly GetPropertyStringFn _getPropertyString;
    private readonly GetPropertyInt64Fn _getPropertyInt64;
    private readonly GetPropertyDoubleFn _getPropertyDouble;
    private readonly FreeFn _free;
    private readonly Thread _eventThread;
    private volatile bool _disposed;
    private string? _lastUrl;

    public string LibraryPath { get; }

    private LibMpvPlayer(string libraryPath, nint library, nint windowHandle, LibMpvHwdecMode hwdecMode)
    {
        LibraryPath = libraryPath;
        _library = library;

        var apiVersion = Bind<ClientApiVersionFn>(library, "mpv_client_api_version")();
        if ((apiVersion >> 16) != ExpectedApiMajor)
        {
            throw new InvalidOperationException("libmpv Client API v2 ではない DLL が指定されました。");
        }

        _destroy = Bind<TerminateDestroyFn>(library, "mpv_terminate_destroy");
        var initialize = Bind<InitializeFn>(library, "mpv_initialize");
        var setOption = Bind<SetOptionStringFn>(library, "mpv_set_option_string");
        _setPropertyString = Bind<SetPropertyStringFn>(library, "mpv_set_property_string");
        _command = Bind<CommandFn>(library, "mpv_command");
        _waitEvent = Bind<WaitEventFn>(library, "mpv_wait_event");
        _wakeup = Bind<WakeupFn>(library, "mpv_wakeup");
        _getPropertyString = Bind<GetPropertyStringFn>(library, "mpv_get_property_string");
        _getPropertyInt64 = Bind<GetPropertyInt64Fn>(library, "mpv_get_property");
        _getPropertyDouble = Bind<GetPropertyDoubleFn>(library, "mpv_get_property");
        _free = Bind<FreeFn>(library, "mpv_free");

        _ctx = Bind<CreateFn>(library, "mpv_create")();
        if (_ctx == 0)
        {
            throw new InvalidOperationException("mpv_create が失敗しました。");
        }

        var hwdecOption = MapHwdecOption(hwdecMode);

        // PeerCast Nova 実戦検証済みの Windows 低遅延 FLV オプション群（強制 vo=gpu / cache=no は外す）。
        SetOpt(setOption, "config", "no");
        SetOpt(setOption, "load-scripts", "no");
        SetOpt(setOption, "input-default-bindings", "no");
        SetOpt(setOption, "input-vo-keyboard", "no");
        SetOpt(setOption, "osc", "no");
        SetOpt(setOption, "wid", windowHandle.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
        SetOpt(setOption, "hwdec-codecs", "all");
        SetOpt(setOption, "hwdec", hwdecOption);
        SetOpt(setOption, "keep-open", "no");
        SetOpt(setOption, "demuxer", "lavf");
        SetOpt(setOption, "demuxer-lavf-format", "flv");
        SetOpt(setOption, "demuxer-lavf-o", "fflags=+nobuffer");
        SetOpt(setOption, "demuxer-lavf-analyzeduration", "0.25");
        SetOpt(setOption, "stream-buffer-size", "4k");
        SetOpt(setOption, "demuxer-readahead-secs", "0.3");
        SetOpt(setOption, "cache-secs", "0.3");
        SetOpt(setOption, "cache-pause-wait", "0.15");
        SetOpt(setOption, "cache-pause-initial", "no");
        SetOpt(setOption, "audio-buffer", "0.05");
        SetOpt(setOption, "video-latency-hacks", "yes");
        SetOpt(setOption, "vd-lavc-threads", "2");

        var initRc = initialize(_ctx);
        if (initRc < 0)
        {
            _destroy(_ctx);
            _ctx = 0;
            throw new InvalidOperationException($"mpv_initialize が失敗しました (rc={initRc})。");
        }

        _eventThread = new Thread(DrainEventsLoop)
        {
            IsBackground = true,
            Name = "closed-libmpv-events",
        };
        _eventThread.Start();
    }

    private void DrainEventsLoop()
    {
        while (!_disposed)
        {
            var ctx = Volatile.Read(ref _ctx);
            if (ctx == 0)
            {
                break;
            }
            var evPtr = _waitEvent(ctx, -1.0);
            if (evPtr == 0)
            {
                break;
            }
            // mpv_event.event_id (int32)
            var eventId = *(int*)evPtr;
            if (eventId == 1) // MPV_EVENT_SHUTDOWN
            {
                break;
            }
            if (eventId == 0) // MPV_EVENT_NONE（スピン防止）
            {
                Thread.Sleep(10);
            }
        }
    }

    public static LibMpvPlayer Open(
        string libraryPath,
        nint windowHandle,
        LibMpvHwdecMode hwdecMode = LibMpvHwdecMode.D3d11va)
    {
        if (!LibMpvLocator.IsSafeLibraryPath(libraryPath) || !File.Exists(libraryPath))
        {
            throw new FileNotFoundException("有効な libmpv-2.dll が見つかりません。", libraryPath);
        }

        var lib = NativeLibrary.Load(
            libraryPath,
            typeof(LibMpvPlayer).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        try
        {
            return new LibMpvPlayer(libraryPath, lib, windowHandle, hwdecMode);
        }
        catch
        {
            NativeLibrary.Free(lib);
            throw;
        }
    }

    public LibMpvDiagnostics GetDiagnostics()
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return new LibMpvDiagnostics("-", "-", "-");
            }
            return new LibMpvDiagnostics(
                ReadPropString("current-vo"),
                ReadPropString("hwdec-current"),
                ReadPropString("video-codec"));
        }
    }

    public LibMpvPlaybackStats? TryReadStats()
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return null;
            }
            var w = TryReadInt64("video-params/w") ?? 0;
            var h = TryReadInt64("video-params/h") ?? 0;
            var fps = TryReadDouble("estimated-vf-fps");
            if (fps is null or <= 0.5)
            {
                fps = TryReadDouble("container-fps");
            }
            var vb = TryReadDouble("video-bitrate") ?? 0;
            var ab = TryReadDouble("audio-bitrate") ?? 0;
            double? totalBps = (vb + ab) > 0 ? vb + ab : null;
            return new LibMpvPlaybackStats((int)w, (int)h, fps, totalBps);
        }
    }

    private static string MapHwdecOption(LibMpvHwdecMode mode) => mode switch
    {
        LibMpvHwdecMode.D3d11va => "d3d11va,d3d11va-copy,auto-safe",
        LibMpvHwdecMode.AutoCopy => "auto-copy",
        LibMpvHwdecMode.Software => "no",
        _ => "auto-safe,d3d11va-copy",
    };

    public void SetHardwareDecodeMode(LibMpvHwdecMode mode)
    {
        var option = MapHwdecOption(mode);
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("hwdec", option);
        }
    }

    public void SetAspectRatio(string option)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("video-aspect-override", option);
        }
    }

    public void SetCropBlackBars(bool crop)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("panscan", crop ? "1.0" : "0.0");
        }
    }

    public void SetLoudnessNormalization(LibMpvLoudnessMode mode)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            RunCommand("af", "remove", $"@{LoudnessFilterLabel}");
            var spec = mode switch
            {
                LibMpvLoudnessMode.Standard => $"@{LoudnessFilterLabel}:lavfi=[dynaudnorm=f=150:g=15:p=0.9:m=10:s=12]",
                LibMpvLoudnessMode.Strong => $"@{LoudnessFilterLabel}:lavfi=[dynaudnorm=f=100:g=11:p=0.85:m=15:s=20]",
                _ => null,
            };
            if (spec is not null)
            {
                RunCommand("af", "add", spec);
            }
        }
    }

    public void ShowOsdText(string text, int durationMs = 1500)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            // プロパティ展開（${...}）を無効化して安全に表示する。
            RunCommand("raw", "show-text", text, durationMs.ToString(CultureInfo.InvariantCulture));
        }
    }

    public void ShowChatOsd(string senderName, string text, int durationMs = 4500)
    {
        // FormatChatOsdAss はユーザー本文内の '$' を '$$' へ無害化済み。
        var assText = PlayerStatusFormatter.FormatChatOsdAss(senderName, text);
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            RunCommand("show-text", assText, durationMs.ToString(CultureInfo.InvariantCulture));
        }
    }

    public void CaptureScreenshotToFile(string filePath)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            RunCommand("screenshot-to-file", filePath, "video");
        }
    }

    private long? TryReadInt64(string name)
    {
        var nBytes = ToUtf8Z(name);
        fixed (byte* nPtr = nBytes)
        {
            return _getPropertyInt64(_ctx, nPtr, MpvFormatInt64, out var val) == 0 ? val : null;
        }
    }

    private double? TryReadDouble(string name)
    {
        var nBytes = ToUtf8Z(name);
        fixed (byte* nPtr = nBytes)
        {
            return _getPropertyDouble(_ctx, nPtr, MpvFormatDouble, out var val) == 0 ? val : null;
        }
    }

    private string ReadPropString(string name)
    {
        var nBytes = ToUtf8Z(name);
        fixed (byte* nPtr = nBytes)
        {
            var raw = _getPropertyString(_ctx, nPtr);
            if (raw is null)
            {
                return "-";
            }
            try
            {
                return System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)raw) ?? "-";
            }
            finally
            {
                _free(raw);
            }
        }
    }

    public void LoadUrl(string url)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            _lastUrl = url;
            RunCommand("loadfile", url, "replace");
        }
    }

    public void Reload()
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0 || string.IsNullOrWhiteSpace(_lastUrl))
            {
                return;
            }
            SetProp("pause", "no");
            RunCommand("loadfile", _lastUrl, "replace");
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("pause", paused ? "yes" : "no");
        }
    }

    public void SetSpeed(double speed)
    {
        var clamped = PlayerControlMath.ClampSpeed(speed);
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("speed", clamped.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    public void SetAudioDelay(double seconds)
    {
        var clamped = PlayerControlMath.ClampAudioDelay(seconds);
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("audio-delay", clamped.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    public void SetVideoZoom(double zoom)
    {
        var clamped = PlayerControlMath.ClampZoom(zoom);
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("video-zoom", clamped.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    public void SeekRelative(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return;
        }
        var clamped = Math.Clamp(seconds, -300.0, 300.0);
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            RunCommand("seek", clamped.ToString("0.###", CultureInfo.InvariantCulture), "relative");
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            RunCommand("stop");
        }
    }

    public void SetVolume(int volume0To100)
    {
        var clamped = Math.Clamp(volume0To100, 0, 100);
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("volume", clamped.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            if (_disposed || _ctx == 0)
            {
                return;
            }
            SetProp("mute", muted ? "yes" : "no");
        }
    }

    private void SetOpt(SetOptionStringFn fn, string name, string value)
    {
        var nBytes = ToUtf8Z(name);
        var vBytes = ToUtf8Z(value);
        fixed (byte* nPtr = nBytes)
        fixed (byte* vPtr = vBytes)
        {
            fn(_ctx, nPtr, vPtr);
        }
    }

    private void SetProp(string name, string value)
    {
        var nBytes = ToUtf8Z(name);
        var vBytes = ToUtf8Z(value);
        fixed (byte* nPtr = nBytes)
        fixed (byte* vPtr = vBytes)
        {
            _setPropertyString(_ctx, nPtr, vPtr);
        }
    }

    private void RunCommand(params string[] args)
    {
        var buffers = new byte[args.Length][];
        var handles = new GCHandle[args.Length];
        var ptrs = stackalloc byte*[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                buffers[i] = ToUtf8Z(args[i]);
                handles[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);
                ptrs[i] = (byte*)handles[i].AddrOfPinnedObject();
            }
            ptrs[args.Length] = null;
            _command(_ctx, ptrs);
        }
        finally
        {
            for (var i = 0; i < handles.Length; i++)
            {
                if (handles[i].IsAllocated)
                {
                    handles[i].Free();
                }
            }
        }
    }

    private static byte[] ToUtf8Z(string text)
    {
        var utf8 = System.Text.Encoding.UTF8.GetBytes(text);
        var z = new byte[utf8.Length + 1];
        utf8.CopyTo(z, 0);
        return z;
    }

    private static T Bind<T>(nint library, string exportName) where T : Delegate
    {
        var addr = NativeLibrary.GetExport(library, exportName);
        return Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    public void Dispose()
    {
        nint ctx;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            ctx = _ctx;
            if (ctx != 0)
            {
                _wakeup(ctx);
            }
        }

        if (_eventThread.IsAlive && Thread.CurrentThread != _eventThread)
        {
            _eventThread.Join(TimeSpan.FromSeconds(2));
        }

        lock (_gate)
        {
            if (_ctx != 0)
            {
                _destroy(_ctx);
                _ctx = 0;
            }
            if (_library != 0)
            {
                NativeLibrary.Free(_library);
                _library = 0;
            }
        }
    }
}
