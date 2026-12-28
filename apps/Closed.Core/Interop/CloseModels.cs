using System.Text.Json;
using System.Text.Json.Serialization;

namespace Closed.Core.Interop;

/// <summary>IP 保護モード（ADR-0002）。</summary>
public enum ClosePrivacyMode
{
    Standard,
    RelayOnly,
}

/// <summary>リレー設定。</summary>
public enum CloseRelayMode
{
    DefaultN0,
    Custom,
    Disabled,
}

/// <summary>トラック種別。</summary>
public enum CloseTrackKind : byte
{
    Video = 1,
    Audio = 2,
    Chat = 3,
    Metadata = 4,
}

/// <summary>ノード起動オプション。</summary>
public sealed record CloseNodeOptions
{
    public string Title { get; init; } = "closed-stream";
    public ClosePrivacyMode Privacy { get; init; } = ClosePrivacyMode.Standard;
    public CloseRelayMode Relay { get; init; } = CloseRelayMode.DefaultN0;
    public string? RelayUrl { get; init; }
    public int MaxChildren { get; init; } = 4;
    public IReadOnlyList<CloseCodecConfig> Configs { get; init; } = [];
}

/// <summary>コーデック初期化情報（コンテナ非依存／RTMP タグ本体保持）。</summary>
public sealed record CloseCodecConfig
{
    [JsonPropertyName("track_id")]
    public ushort TrackId { get; init; }

    [JsonPropertyName("kind")]
    public byte Kind { get; init; }

    [JsonPropertyName("codec_id")]
    public string CodecId { get; init; } = string.Empty;

    [JsonPropertyName("config_version")]
    public uint ConfigVersion { get; init; } = 1;

    [JsonPropertyName("config_bytes")]
    [JsonConverter(typeof(ByteArrayAsNumberArrayConverter))]
    public byte[] ConfigBytes { get; init; } = [];

    [JsonPropertyName("width")]
    public uint? Width { get; init; }

    [JsonPropertyName("height")]
    public uint? Height { get; init; }

    [JsonPropertyName("sample_rate")]
    public uint? SampleRate { get; init; }

    [JsonPropertyName("channels")]
    public ushort? Channels { get; init; }
}

/// <summary>配信ノード識別・チケット情報。</summary>
public sealed record ClosePublisherInfo
{
    [JsonPropertyName("channel_id")]
    public string ChannelId { get; init; } = string.Empty;

    [JsonPropertyName("peer_id")]
    public string PeerId { get; init; } = string.Empty;

    [JsonPropertyName("ticket_uri")]
    public string TicketUri { get; init; } = string.Empty;

    [JsonPropertyName("advertised_ip")]
    public bool AdvertisedIp { get; init; }
}

/// <summary>プライバシー安全な接続経路サマリ（生 IP 非含有）。</summary>
public sealed record ClosePathSummary
{
    [JsonPropertyName("selected")]
    public string Selected { get; init; } = "unknown";

    [JsonPropertyName("has_ip_path")]
    public bool HasIpPath { get; init; }

    [JsonPropertyName("has_relay_path")]
    public bool HasRelayPath { get; init; }

    [JsonPropertyName("rtt_ms")]
    public ulong? RttMs { get; init; }
}

/// <summary>ノード統計スナップショット。</summary>
public sealed record CloseNodeStats
{
    [JsonPropertyName("connected")]
    public bool Connected { get; init; }

    [JsonPropertyName("depth")]
    public ushort? Depth { get; init; }

    [JsonPropertyName("child_count")]
    public int ChildCount { get; init; }

    [JsonPropertyName("groups_published_or_received")]
    public ulong GroupsPublishedOrReceived { get; init; }

    [JsonPropertyName("groups_dropped_backpressure")]
    public ulong GroupsDroppedBackpressure { get; init; }

    [JsonPropertyName("groups_reset_expired")]
    public ulong GroupsResetExpired { get; init; }

    [JsonPropertyName("groups_skipped_expired")]
    public ulong GroupsSkippedExpired { get; init; }

    [JsonPropertyName("chats_delivered")]
    public ulong ChatsDelivered { get; init; }

    [JsonPropertyName("security_violations")]
    public ulong SecurityViolations { get; init; }

    [JsonPropertyName("upstream_path")]
    public ClosePathSummary? UpstreamPath { get; init; }
}

/// <summary>タイムアウト中の視聴ピア情報。</summary>
public sealed record CloseTimeoutEntry(
    [property: JsonPropertyName("peer_id")] string PeerId,
    [property: JsonPropertyName("remaining_secs")] ulong RemainingSecs);

/// <summary>配信ノードのモデレーション状態スナップショット。</summary>
public sealed record CloseModerationSnapshot(
    [property: JsonPropertyName("ng_words")] IReadOnlyList<string> NgWords,
    [property: JsonPropertyName("timeouts")] IReadOnlyList<CloseTimeoutEntry> Timeouts,
    [property: JsonPropertyName("banned_peers")] IReadOnlyList<string> BannedPeers);

/// <summary>内蔵チャットメッセージ。</summary>
public sealed record CloseChatMessage(
    ulong ChatSeq,
    string Sender,
    string SenderName,
    string Text,
    ulong TimestampUs,
    bool IsPublisher = false);

/// <summary>受信／送出する 1 フレーム（ペイロード所有コピー）。</summary>
public sealed record CloseMediaFrame(
    ushort TrackId,
    CloseTrackKind Kind,
    ulong GroupSeq,
    uint ObjectSeq,
    long PtsUs,
    long DtsUs,
    byte Flags,
    byte[] Payload)
{
    public const byte FlagKeyframe = 0x01;
    public bool IsKeyframe => (Flags & FlagKeyframe) != 0;
}

/// <summary>Rust コアから届く制御・チャット・経路イベント。</summary>
public abstract record CloseNodeEvent
{
    public sealed record Connected(string Parent, ushort Depth, string Title, IReadOnlyList<CloseCodecConfig> Configs) : CloseNodeEvent;
    public sealed record ConfigsUpdated(IReadOnlyList<CloseCodecConfig> Configs) : CloseNodeEvent;
    public sealed record Chat(CloseChatMessage Message) : CloseNodeEvent;
    public sealed record PathUpdated(ClosePathSummary Path) : CloseNodeEvent;
    public sealed record Redirected(string To) : CloseNodeEvent;
    public sealed record FailoverStarted(string Reason) : CloseNodeEvent;
    public sealed record SecurityViolation(string Peer, string Reason) : CloseNodeEvent;
    public sealed record UpstreamClosed(string Reason) : CloseNodeEvent;
}

/// <summary>FFI 経由で Rust コアが返したエラー例外。</summary>
public sealed class CloseNativeException(int statusCode, string message)
    : Exception($"close_core error ({statusCode}): {message}")
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// <c>byte[]</c> を Rust <c>serde</c> の <c>Vec&lt;u8&gt;</c> 互換の JSON 数値配列として相互変換するコンバータ。
/// </summary>
public sealed class ByteArrayAsNumberArrayConverter : JsonConverter<byte[]>
{
    public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetBytesFromBase64();
        }
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"byte[] には数値配列または Base64 文字列が必要です: {reader.TokenType}");
        }
        var list = new List<byte>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return [.. list];
            }
            list.Add(reader.GetByte());
        }
        throw new JsonException("byte[] 配列が途中で終了しています。");
    }

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var b in value)
        {
            writer.WriteNumberValue(b);
        }
        writer.WriteEndArray();
    }
}
