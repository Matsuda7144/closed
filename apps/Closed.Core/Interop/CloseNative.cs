using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Closed.Core.Interop;

/// <summary>`close_core.dll` の C ABI 宣言（ソース生成 `[LibraryImport]`）。</summary>
internal static unsafe partial class CloseNative
{
    public const string LibraryName = "close_core";
    public const int CloseOk = 0;

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_runtime_create(out nint outRt);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void close_runtime_free(nint rt);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_last_error_copy(out nint outPtr, out nuint outLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void close_bytes_free(nint ptr, nuint len);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_start(
        nint rt,
        byte* configJsonPtr,
        nuint configJsonLen,
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> onEvent,
        nint userData,
        out nint outPub);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_get_info_json(nint pub, out nint outPtr, out nuint outLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_set_configs_json(
        nint pub,
        byte* configsJsonPtr,
        nuint configsJsonLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_push_object(
        nint pub,
        ushort trackId,
        byte trackKind,
        uint configVersion,
        byte isGroupStart,
        long ptsUs,
        long dtsUs,
        byte flags,
        byte* dataPtr,
        nuint dataLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_flush(nint pub);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_post_chat(
        nint pub,
        byte* namePtr,
        nuint nameLen,
        byte* textPtr,
        nuint textLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_set_ng_words_json(
        nint pub,
        byte* jsonPtr,
        nuint jsonLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_timeout_peer(
        nint pub,
        byte* peerIdPtr,
        nuint peerIdLen,
        ulong durationSecs);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_ban_peer(
        nint pub,
        byte* peerIdPtr,
        nuint peerIdLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_unban_peer(
        nint pub,
        byte* peerIdPtr,
        nuint peerIdLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_get_moderation_json(nint pub, out nint outPtr, out nuint outLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_publisher_get_stats_json(nint pub, out nint outPtr, out nuint outLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void close_publisher_stop_and_free(nint pub);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_subscriber_start(
        nint rt,
        byte* configJsonPtr,
        nuint configJsonLen,
        byte* ticketPtr,
        nuint ticketLen,
        delegate* unmanaged[Cdecl]<nint, ushort, byte, ulong, uint, long, long, byte, byte*, nuint, void> onObject,
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> onEvent,
        nint userData,
        out nint outSub);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_subscriber_post_chat(
        nint sub,
        byte* namePtr,
        nuint nameLen,
        byte* textPtr,
        nuint textLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int close_subscriber_get_stats_json(nint sub, out nint outPtr, out nuint outLen);

    [LibraryImport(LibraryName)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void close_subscriber_stop_and_free(nint sub);

    /// <summary>戻り値がエラーの場合にスレッドローカルのエラーメッセージを取得して例外化する。</summary>
    public static void ThrowIfFailed(int status)
    {
        if (status == CloseOk)
        {
            return;
        }

        var message = "不明なエラー";
        if (close_last_error_copy(out var ptr, out var len) == CloseOk)
        {
            try
            {
                if (ptr != 0 && len > 0)
                {
                    message = Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)ptr, (int)len));
                }
            }
            finally
            {
                close_bytes_free(ptr, len);
            }
        }

        throw new CloseNativeException(status, message);
    }

    public static string ConsumeUtf8(nint ptr, nuint len)
    {
        try
        {
            if (ptr == 0 || len == 0)
            {
                return string.Empty;
            }
            return Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)ptr, (int)len));
        }
        finally
        {
            close_bytes_free(ptr, len);
        }
    }

    public static byte[] SerializeOptionsJson(CloseNodeOptions options)
    {
        var dto = new
        {
            title = options.Title,
            privacy = options.Privacy == ClosePrivacyMode.RelayOnly ? "relay_only" : "standard",
            relay = options.Relay switch
            {
                CloseRelayMode.DefaultN0 => "default_n0",
                CloseRelayMode.Custom => "custom",
                CloseRelayMode.Disabled => "disabled",
                _ => "default_n0",
            },
            relay_url = options.RelayUrl,
            max_children = options.MaxChildren,
            configs = options.Configs,
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto);
    }

    public static CloseNodeEvent? ParseEventJson(ReadOnlySpan<byte> utf8Json)
    {
        using var doc = JsonDocument.Parse(utf8Json.ToArray());
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp))
        {
            return null;
        }

        return typeProp.GetString() switch
        {
            "connected" => new CloseNodeEvent.Connected(
                root.GetProperty("parent").GetString() ?? "",
                root.GetProperty("depth").GetUInt16(),
                root.GetProperty("title").GetString() ?? "",
                root.TryGetProperty("configs", out var cfg)
                    ? cfg.Deserialize<List<CloseCodecConfig>>() ?? []
                    : []),
            "configs_updated" => new CloseNodeEvent.ConfigsUpdated(
                root.TryGetProperty("configs", out var cfgs)
                    ? cfgs.Deserialize<List<CloseCodecConfig>>() ?? []
                    : []),
            "chat" => new CloseNodeEvent.Chat(new CloseChatMessage(
                root.GetProperty("chat_seq").GetUInt64(),
                root.GetProperty("sender").GetString() ?? "",
                root.GetProperty("sender_name").GetString() ?? "",
                root.GetProperty("text").GetString() ?? "",
                root.GetProperty("timestamp_us").GetUInt64(),
                root.TryGetProperty("is_publisher", out var isPubProp) && isPubProp.GetBoolean())),
            "path_updated" => new CloseNodeEvent.PathUpdated(
                root.GetProperty("path").Deserialize<ClosePathSummary>() ?? new ClosePathSummary()),
            "redirected" => new CloseNodeEvent.Redirected(
                root.GetProperty("to").GetString() ?? ""),
            "failover_started" => new CloseNodeEvent.FailoverStarted(
                root.GetProperty("reason").GetString() ?? ""),
            "security_violation" => new CloseNodeEvent.SecurityViolation(
                root.GetProperty("peer").GetString() ?? "",
                root.GetProperty("reason").GetString() ?? ""),
            "upstream_closed" => new CloseNodeEvent.UpstreamClosed(
                root.GetProperty("reason").GetString() ?? ""),
            _ => null,
        };
    }
}
