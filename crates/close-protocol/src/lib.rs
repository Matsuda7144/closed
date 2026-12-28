//! `close` プロトコル v1 の純粋実装クレート（I/O・非同期ランタイム非依存）。
//!
//! フレーミング、型定義、ハード上限チェック、Ed25519 署名・検証、
//! および招待チケット URI のエンコード／デコードを提供する。

pub mod constants;
pub mod crypto;
pub mod error;
pub mod framing;
pub mod ticket;
pub mod types;

pub use constants::*;
pub use crypto::{
    ChannelSigner, GroupDigestHasher, PeerSigner, verify_chat_message, verify_chat_post,
    verify_group_trailer,
};
pub use error::ProtocolError;
pub use framing::{FRAME_HEADER_LEN, FrameHeader, decode_frame_header, decode_frame_payload, encode_frame};
pub use ticket::InviteTicket;
pub use types::{
    ChannelId, ChatMessage, CodecConfig, ControlMessage, FLAG_DISCARDABLE, FLAG_KEYFRAME,
    FrameKind, GroupHeader, GroupTrailer, MediaObject, PeerHint, PeerId, TrackKind,
};
