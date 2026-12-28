//! RFC-0001 に準拠したプロトコル定数・ハード上限・優先度・エラーコード。

/// QUIC ハンドシェイクで使用する ALPN 識別子。
pub const ALPN: &[u8] = b"/close/1";

/// ワイヤープロトコルバージョン（v1）。
pub const PROTOCOL_VERSION: u8 = 1;

/// 単方向ストリーム先頭の種別タグ：メディア Group 配送。
pub const UNI_STREAM_MEDIA_GROUP: u8 = 0x01;

/// 単方向ストリーム先頭の種別タグ：配信者署名済みチャット配布。
pub const UNI_STREAM_CHAT_BROADCAST: u8 = 0x02;

/// 単方向ストリーム先頭の種別タグ：1 Video GOP = 1 ストリーム連続チャンク配送。
pub const UNI_STREAM_VIDEO_GOP: u8 = 0x03;

// ---------------------------------------------------------------------------
// RFC-0001 §8.2 ハード上限（DoS 対策）
// ---------------------------------------------------------------------------

/// Control メッセージの最大ペイロード長（64 KiB）。
pub const MAX_CONTROL_FRAME_BYTES: usize = 64 * 1024;

/// `CodecConfig` 内の初期化バイト列の最大長（16 KiB）。
pub const MAX_CODEC_CONFIG_BYTES: usize = 16 * 1024;

/// 単一 `MediaObject`（フレーム）の最大バイト長（4 MiB）。
pub const MAX_OBJECT_BYTES: usize = 4 * 1024 * 1024;

/// 単一 `Group` 累積ペイロードの最大バイト長（32 MiB）。
pub const MAX_GROUP_BYTES: usize = 32 * 1024 * 1024;

/// 1 Video GOP ストリーム累積ペイロードの最大バイト長（64 MiB）。
pub const MAX_GOP_STREAM_BYTES: usize = 64 * 1024 * 1024;

/// チャット本文の最大長（512 UTF-8 bytes）。
pub const MAX_CHAT_TEXT_BYTES: usize = 512;

/// チャット投稿者名の最大長（64 UTF-8 bytes）。
pub const MAX_SENDER_NAME_BYTES: usize = 64;

/// 1 回の `PeerHints` 通知に含められる最大候補数。
pub const MAX_PEER_HINTS: usize = 16;

/// リレーループ検知用の祖先リスト最大ホップ数。
pub const MAX_ANCESTOR_HOPS: usize = 32;

/// チャンネルタイトルの最大長（256 UTF-8 bytes）。
pub const MAX_TITLE_BYTES: usize = 256;

// ---------------------------------------------------------------------------
// QUIC エラーコード（RESET_STREAM / STOP_SENDING / CLOSE）
// ---------------------------------------------------------------------------

/// 古い Video Group が送信期限切れのため破棄された。
pub const ERR_GROUP_EXPIRED: u32 = 0x0101;

/// Group または Chat の Ed25519 署名検証に失敗した。
pub const ERR_INVALID_SIGNATURE: u32 = 0x0201;

/// フレームまたは Group がハード上限を超過した。
pub const ERR_FRAME_TOO_LARGE: u32 = 0x0202;

/// 想定外のメッセージ順序・バージョン不一致などプロトコル違反。
pub const ERR_PROTOCOL_VIOLATION: u32 = 0x0203;

/// 正常なセッション終了。
pub const ERR_NORMAL_CLOSE: u32 = 0x0000;

// ---------------------------------------------------------------------------
// QUIC ストリーム優先度（値が大きいほど高優先度）
// ---------------------------------------------------------------------------

/// Control Stream（双方向）の優先度。
pub const PRIORITY_CONTROL: i32 = 100;

/// Chat Broadcast Stream（単方向）の優先度。
pub const PRIORITY_CHAT: i32 = 80;

/// Audio Group Stream（単方向）の優先度。
pub const PRIORITY_AUDIO: i32 = 50;

/// Video Group Stream（単方向）の優先度。
pub const PRIORITY_VIDEO: i32 = 20;
