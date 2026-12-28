//! `close` プロトコル v1 のデータ型定義。

use std::fmt;

use data_encoding::BASE32_NOPAD;
use serde::{Deserialize, Serialize};

use crate::error::ProtocolError;

/// 64 バイト固定長配列（Ed25519 署名）を serde で扱うためのヘルパーモジュール。
mod serde_sig64 {
    use serde::de::Error;
    use serde::{Deserializer, Serializer};

    pub fn serialize<S>(bytes: &[u8; 64], serializer: S) -> Result<S::Ok, S::Error>
    where
        S: Serializer,
    {
        serializer.serialize_bytes(bytes)
    }

    pub fn deserialize<'de, D>(deserializer: D) -> Result<[u8; 64], D::Error>
    where
        D: Deserializer<'de>,
    {
        struct Visitor64;

        impl<'de> serde::de::Visitor<'de> for Visitor64 {
            type Value = [u8; 64];

            fn expecting(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                formatter.write_str("64 bytes Ed25519 signature")
            }

            fn visit_bytes<E>(self, v: &[u8]) -> Result<Self::Value, E>
            where
                E: Error,
            {
                v.try_into()
                    .map_err(|_| E::invalid_length(v.len(), &"64 bytes"))
            }

            fn visit_seq<A>(self, mut seq: A) -> Result<Self::Value, A::Error>
            where
                A: serde::de::SeqAccess<'de>,
            {
                let mut out = [0u8; 64];
                for (i, slot) in out.iter_mut().enumerate() {
                    *slot = seq
                        .next_element()?
                        .ok_or_else(|| Error::invalid_length(i, &"64 bytes"))?;
                }
                Ok(out)
            }
        }

        deserializer.deserialize_bytes(Visitor64)
    }
}

/// 32 バイト公開鍵を小文字パディングなし Base32 でエンコードする。
fn encode_id_base32(bytes: &[u8; 32]) -> String {
    BASE32_NOPAD.encode(bytes).to_ascii_lowercase()
}

/// Base32 文字列を 32 バイト配列へデコードする。
fn decode_id_base32(input: &str) -> Result<[u8; 32], ProtocolError> {
    let upper = input.trim().to_ascii_uppercase();
    let decoded = BASE32_NOPAD
        .decode(upper.as_bytes())
        .map_err(|e| ProtocolError::InvalidId(e.to_string()))?;
    decoded
        .try_into()
        .map_err(|v: Vec<u8>| ProtocolError::InvalidId(format!("32 bytes 必須 (実際: {})", v.len())))
}

/// 配信チャンネル識別子（配信者の Ed25519 公開鍵 32 bytes）。
#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
pub struct ChannelId(pub [u8; 32]);

impl ChannelId {
    /// バイト配列を返す。
    pub fn as_bytes(&self) -> &[u8; 32] {
        &self.0
    }

    /// 小文字・パディングなし Base32 表記へ変換する。
    pub fn to_base32(self) -> String {
        encode_id_base32(&self.0)
    }

    /// Base32 表記から復元する。
    pub fn from_base32(s: &str) -> Result<Self, ProtocolError> {
        Ok(Self(decode_id_base32(s)?))
    }

    /// ログ表示用の短縮表記。
    pub fn short(self) -> String {
        let full = self.to_base32();
        full[..12.min(full.len())].to_string()
    }
}

impl fmt::Display for ChannelId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.to_base32())
    }
}

impl fmt::Debug for ChannelId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "ChannelId({})", self.short())
    }
}

/// ノード識別子（`iroh` の `EndpointId` と同じ Ed25519 公開鍵 32 bytes）。
#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
pub struct PeerId(pub [u8; 32]);

impl PeerId {
    /// バイト配列を返す。
    pub fn as_bytes(&self) -> &[u8; 32] {
        &self.0
    }

    /// 小文字・パディングなし Base32 表記へ変換する。
    pub fn to_base32(self) -> String {
        encode_id_base32(&self.0)
    }

    /// Base32 表記から復元する。
    pub fn from_base32(s: &str) -> Result<Self, ProtocolError> {
        Ok(Self(decode_id_base32(s)?))
    }

    /// ログ表示用の短縮表記。
    pub fn short(self) -> String {
        let full = self.to_base32();
        full[..12.min(full.len())].to_string()
    }
}

impl fmt::Display for PeerId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.to_base32())
    }
}

impl fmt::Debug for PeerId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "PeerId({})", self.short())
    }
}

/// トラック種別（RFC-0001 §5.2）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum TrackKind {
    Video,
    Audio,
    Chat,
    Metadata,
}

/// ワイヤーエンベロープのフレーム種別。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum FrameKind {
    Control = 0x01,
    GroupHeader = 0x10,
    MediaObject = 0x11,
    GroupTrailer = 0x12,
    ChatBroadcast = 0x20,
}

impl TryFrom<u8> for FrameKind {
    type Error = ProtocolError;

    fn try_from(value: u8) -> Result<Self, Self::Error> {
        match value {
            0x01 => Ok(Self::Control),
            0x10 => Ok(Self::GroupHeader),
            0x11 => Ok(Self::MediaObject),
            0x12 => Ok(Self::GroupTrailer),
            0x20 => Ok(Self::ChatBroadcast),
            other => Err(ProtocolError::UnknownFrameKind(other)),
        }
    }
}

/// `MediaObject.flags`：キーフレーム（ランダムアクセス可能）。
pub const FLAG_KEYFRAME: u8 = 0x01;

/// `MediaObject.flags`：輻輳時に単独で破棄可能。
pub const FLAG_DISCARDABLE: u8 = 0x02;

/// トラックのコーデック初期化情報（コンテナ非依存）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CodecConfig {
    pub track_id: u16,
    pub kind: TrackKind,
    /// 例: `"av01"`, `"hev1"`, `"avc1"`, `"opus"`, `"mp4a"`
    pub codec_id: String,
    pub config_version: u32,
    pub config_bytes: Vec<u8>,
    pub width: Option<u32>,
    pub height: Option<u32>,
    pub sample_rate: Option<u32>,
    pub channels: Option<u16>,
}

/// 1 つの `Group`（映像は GOP、音声は固定時間単位）のヘッダ。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct GroupHeader {
    pub channel_id: ChannelId,
    pub track_id: u16,
    pub kind: TrackKind,
    pub group_seq: u64,
    pub config_version: u32,
    /// 配信者における生成時刻（Unix エポックからのマイクロ秒）。
    pub created_at_us: u64,
}

/// `Group` 内の 1 フレーム／チャンク。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct MediaObject {
    pub object_seq: u32,
    pub pts_us: i64,
    pub dts_us: i64,
    pub flags: u8,
    pub payload: Vec<u8>,
}

impl MediaObject {
    /// キーフレームかどうかを返す。
    pub fn is_keyframe(&self) -> bool {
        (self.flags & FLAG_KEYFRAME) != 0
    }
}

/// `Group` 末尾に付与されるダイジェストと配信者の Ed25519 署名。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct GroupTrailer {
    pub object_count: u32,
    pub digest: [u8; 32],
    #[serde(with = "serde_sig64")]
    pub signature: [u8; 64],
}

/// 配信者が連番・時刻・署名付与した内蔵チャットメッセージ。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ChatMessage {
    pub channel_id: ChannelId,
    pub chat_seq: u64,
    pub sender: PeerId,
    pub sender_name: String,
    pub text: String,
    pub timestamp_us: u64,
    #[serde(with = "serde_sig64")]
    pub signature: [u8; 64],
}

/// バックアップ親候補／リダイレクト先情報。
///
/// IP アドレスやポート番号は一切保持しない（RFC-0001 §3, §7.3）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PeerHint {
    pub peer_id: PeerId,
    /// 配信者からのホップ数（配信者自身 = 0）。
    pub depth: u16,
    /// 対象ノードが Relay-Only モードかどうか。
    pub relay_only: bool,
    /// 任意のカスタムリレー URL（生 IP 非含有）。
    pub relay_url: Option<String>,
}

/// 双方向 Control Stream 上で交換する制御メッセージ。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub enum ControlMessage {
    /// 下流 → 上流の初期挨拶。ループ検知用に祖先 `PeerId` リストを含む。
    Hello {
        protocol_version: u8,
        peer_id: PeerId,
        channel_id: ChannelId,
        relay_only: bool,
        want_relay: bool,
        ancestors: Vec<PeerId>,
    },
    /// 上流 → 下流の接続承認。
    Welcome {
        peer_id: PeerId,
        channel_id: ChannelId,
        title: String,
        depth: u16,
        configs: Vec<CodecConfig>,
        hints: Vec<PeerHint>,
    },
    /// 上流が容量上限のため別ピアを案内する。
    Redirect { hints: Vec<PeerHint> },
    /// 購読開始要求。
    Subscribe { track_ids: Vec<u16> },
    /// 購読解除要求。
    Unsubscribe { track_ids: Vec<u16> },
    /// バックアップ親候補の定期・差分通知。
    PeerHints { hints: Vec<PeerHint> },
    /// 配信開始後または変更時のコーデック初期化情報更新。
    ConfigsUpdated { configs: Vec<CodecConfig> },
    /// 視聴者 → 上流（最終的に配信者）への署名付きチャット投稿要求。
    ChatPost {
        sender: PeerId,
        sender_name: String,
        text: String,
        timestamp_us: u64,
        #[serde(with = "serde_sig64")]
        signature: [u8; 64],
    },
    /// 明示的な切断通知。
    Bye { code: u32, reason: String },
}
