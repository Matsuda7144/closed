//! Ed25519 署名・検証および `Group` 増分ダイジェスト計算。

use blake3::Hasher;
use ed25519_dalek::{Signature, Signer, SigningKey, Verifier, VerifyingKey};
use rand::rngs::OsRng;

use crate::error::ProtocolError;
use crate::types::{ChannelId, ChatMessage, GroupHeader, GroupTrailer, MediaObject, PeerId};

/// `Group` ダイジェスト計算用のドメイン分離文字列。
const GROUP_DIGEST_DOMAIN: &[u8] = b"close/v1/group-digest";
/// `Group` 署名対象ドメイン分離文字列。
const GROUP_SIG_DOMAIN: &[u8] = b"close/v1/group-sig";
/// チャット署名対象ドメイン分離文字列。
const CHAT_SIG_DOMAIN: &[u8] = b"close/v1/chat-sig";
/// 視聴者チャット投稿（マルチホップ認証）署名対象ドメイン分離文字列。
const CHAT_POST_SIG_DOMAIN: &[u8] = b"close/v1/chat-post-sig";

/// 配信者が保持するチャンネル署名鍵（Ed25519）。
#[derive(Clone)]
pub struct ChannelSigner {
    signing_key: SigningKey,
}

impl ChannelSigner {
    /// OS の暗号論的乱数を用いて新しいチャンネル鍵を生成する。
    pub fn generate() -> Self {
        let signing_key = SigningKey::generate(&mut OsRng);
        Self { signing_key }
    }

    /// 32 バイトの秘密鍵から復元する。
    pub fn from_secret_bytes(secret: [u8; 32]) -> Self {
        let signing_key = SigningKey::from_bytes(&secret);
        Self { signing_key }
    }

    /// 公開鍵である `ChannelId` を返す。
    pub fn channel_id(&self) -> ChannelId {
        ChannelId(self.signing_key.verifying_key().to_bytes())
    }

    /// 32 バイトの秘密鍵バイト列を返す（永続化用途）。
    pub fn to_secret_bytes(&self) -> [u8; 32] {
        self.signing_key.to_bytes()
    }

    /// `GroupHeader` と計算済みダイジェストに対して Ed25519 署名し、`GroupTrailer` を生成する。
    pub fn sign_group_trailer(
        &self,
        header: &GroupHeader,
        object_count: u32,
        digest: [u8; 32],
    ) -> GroupTrailer {
        let payload = group_signature_input(header, object_count, &digest);
        let signature: Signature = self.signing_key.sign(&payload);
        GroupTrailer {
            object_count,
            digest,
            signature: signature.to_bytes(),
        }
    }

    /// 連番・時刻付与済みのチャットメッセージに署名して `ChatMessage` を返す。
    pub fn sign_chat(
        &self,
        chat_seq: u64,
        sender: PeerId,
        sender_name: String,
        text: String,
        timestamp_us: u64,
    ) -> ChatMessage {
        let mut msg = ChatMessage {
            channel_id: self.channel_id(),
            chat_seq,
            sender,
            sender_name,
            text,
            timestamp_us,
            signature: [0u8; 64],
        };
        let input = chat_signature_input(&msg);
        msg.signature = self.signing_key.sign(&input).to_bytes();
        msg
    }
}

/// `Group` 内の `MediaObject` を到着順に投入してダイジェストを算出する増分ハッシャー。
pub struct GroupDigestHasher {
    hasher: Hasher,
    object_count: u32,
}

impl GroupDigestHasher {
    /// `GroupHeader` に紐づく新しい増分ハッシャーを初期化する。
    pub fn new(header: &GroupHeader) -> Self {
        let mut hasher = Hasher::new();
        hasher.update(GROUP_DIGEST_DOMAIN);
        hasher.update(header.channel_id.as_bytes());
        hasher.update(&header.track_id.to_be_bytes());
        hasher.update(&[track_kind_byte(header.kind)]);
        hasher.update(&header.group_seq.to_be_bytes());
        hasher.update(&header.config_version.to_be_bytes());
        hasher.update(&header.created_at_us.to_be_bytes());
        Self {
            hasher,
            object_count: 0,
        }
    }

    /// 1 つの `MediaObject` のヘッダとペイロードをハッシュへ投入する。
    pub fn update_object(&mut self, obj: &MediaObject) {
        self.hasher.update(&obj.object_seq.to_be_bytes());
        self.hasher.update(&obj.pts_us.to_be_bytes());
        self.hasher.update(&obj.dts_us.to_be_bytes());
        self.hasher.update(&[obj.flags]);
        self.hasher.update(&(obj.payload.len() as u64).to_be_bytes());
        self.hasher.update(&obj.payload);
        self.object_count = self.object_count.saturating_add(1);
    }

    /// 最終的な `(object_count, digest)` を返す。
    pub fn finalize(self) -> (u32, [u8; 32]) {
        (self.object_count, *self.hasher.finalize().as_bytes())
    }
}

/// 受信した `GroupTrailer` のダイジェスト・件数・Ed25519 署名を検証する。
pub fn verify_group_trailer(
    expected_channel: ChannelId,
    header: &GroupHeader,
    computed_object_count: u32,
    computed_digest: [u8; 32],
    trailer: &GroupTrailer,
) -> Result<(), ProtocolError> {
    if header.channel_id != expected_channel {
        return Err(ProtocolError::InvalidSignature("ChannelId が一致しません"));
    }
    if trailer.object_count != computed_object_count {
        return Err(ProtocolError::InvalidSignature("Object 件数が一致しません"));
    }
    if trailer.digest != computed_digest {
        return Err(ProtocolError::InvalidSignature("Group ダイジェストが一致しません"));
    }

    let verifying_key = VerifyingKey::from_bytes(expected_channel.as_bytes())
        .map_err(|_| ProtocolError::InvalidSignature("ChannelId 公開鍵が不正です"))?;
    let sig = Signature::from_bytes(&trailer.signature);
    let input = group_signature_input(header, trailer.object_count, &trailer.digest);

    verifying_key
        .verify(&input, &sig)
        .map_err(|_| ProtocolError::InvalidSignature("Group Ed25519 署名が不正です"))
}

/// 受信した `ChatMessage` の `ChannelId` 一致および Ed25519 署名を検証する。
pub fn verify_chat_message(
    expected_channel: ChannelId,
    msg: &ChatMessage,
) -> Result<(), ProtocolError> {
    if msg.channel_id != expected_channel {
        return Err(ProtocolError::InvalidSignature("Chat の ChannelId が一致しません"));
    }

    let verifying_key = VerifyingKey::from_bytes(expected_channel.as_bytes())
        .map_err(|_| ProtocolError::InvalidSignature("ChannelId 公開鍵が不正です"))?;
    let sig = Signature::from_bytes(&msg.signature);
    let input = chat_signature_input(msg);

    verifying_key
        .verify(&input, &sig)
        .map_err(|_| ProtocolError::InvalidSignature("Chat Ed25519 署名が不正です"))
}

fn track_kind_byte(kind: crate::types::TrackKind) -> u8 {
    match kind {
        crate::types::TrackKind::Video => 0x01,
        crate::types::TrackKind::Audio => 0x02,
        crate::types::TrackKind::Chat => 0x03,
        crate::types::TrackKind::Metadata => 0x04,
    }
}

fn group_signature_input(header: &GroupHeader, object_count: u32, digest: &[u8; 32]) -> Vec<u8> {
    let mut buf = Vec::with_capacity(GROUP_SIG_DOMAIN.len() + 32 + 2 + 1 + 8 + 4 + 8 + 4 + 32);
    buf.extend_from_slice(GROUP_SIG_DOMAIN);
    buf.extend_from_slice(header.channel_id.as_bytes());
    buf.extend_from_slice(&header.track_id.to_be_bytes());
    buf.push(track_kind_byte(header.kind));
    buf.extend_from_slice(&header.group_seq.to_be_bytes());
    buf.extend_from_slice(&header.config_version.to_be_bytes());
    buf.extend_from_slice(&header.created_at_us.to_be_bytes());
    buf.extend_from_slice(&object_count.to_be_bytes());
    buf.extend_from_slice(digest);
    buf
}

/// ピア自身が `ChatPost` へ署名するための鍵（`iroh::SecretKey` と同一の Ed25519 シード）。
#[derive(Clone)]
pub struct PeerSigner {
    signing_key: SigningKey,
}

impl PeerSigner {
    /// OS の暗号論的乱数を用いて 32 バイトの Ed25519 秘密鍵シードを生成する。
    pub fn generate_secret_bytes() -> [u8; 32] {
        SigningKey::generate(&mut OsRng).to_bytes()
    }

    /// 32 バイトの秘密鍵シードから復元する。
    pub fn from_secret_bytes(secret: [u8; 32]) -> Self {
        Self {
            signing_key: SigningKey::from_bytes(&secret),
        }
    }

    /// 公開鍵に対応する `PeerId` を返す。
    pub fn peer_id(&self) -> PeerId {
        PeerId(self.signing_key.verifying_key().to_bytes())
    }

    /// マルチホップ中継先・配信者でも投稿者本人を検証できる `ChatPost` 署名を付与する。
    pub fn sign_chat_post(
        &self,
        channel_id: ChannelId,
        sender_name: &str,
        text: &str,
        timestamp_us: u64,
    ) -> [u8; 64] {
        let sender = self.peer_id();
        let input = chat_post_signature_input(channel_id, sender, sender_name, text, timestamp_us);
        self.signing_key.sign(&input).to_bytes()
    }
}

/// 受信した `ChatPost` の送信者（`PeerId`）Ed25519 署名を検証する。
pub fn verify_chat_post(
    channel_id: ChannelId,
    sender: PeerId,
    sender_name: &str,
    text: &str,
    timestamp_us: u64,
    signature: &[u8; 64],
) -> Result<(), ProtocolError> {
    let verifying_key = VerifyingKey::from_bytes(sender.as_bytes())
        .map_err(|_| ProtocolError::InvalidSignature("ChatPost 送信者公開鍵が不正です"))?;
    let sig = Signature::from_bytes(signature);
    let input = chat_post_signature_input(channel_id, sender, sender_name, text, timestamp_us);
    verifying_key
        .verify(&input, &sig)
        .map_err(|_| ProtocolError::InvalidSignature("ChatPost Ed25519 署名が不正です"))
}

fn chat_post_signature_input(
    channel_id: ChannelId,
    sender: PeerId,
    sender_name: &str,
    text: &str,
    timestamp_us: u64,
) -> Vec<u8> {
    let name_bytes = sender_name.as_bytes();
    let text_bytes = text.as_bytes();
    let mut buf = Vec::with_capacity(
        CHAT_POST_SIG_DOMAIN.len()
            + 32
            + 32
            + 4
            + name_bytes.len()
            + 4
            + text_bytes.len()
            + 8,
    );
    buf.extend_from_slice(CHAT_POST_SIG_DOMAIN);
    buf.extend_from_slice(channel_id.as_bytes());
    buf.extend_from_slice(sender.as_bytes());
    buf.extend_from_slice(&(name_bytes.len() as u32).to_be_bytes());
    buf.extend_from_slice(name_bytes);
    buf.extend_from_slice(&(text_bytes.len() as u32).to_be_bytes());
    buf.extend_from_slice(text_bytes);
    buf.extend_from_slice(&timestamp_us.to_be_bytes());
    buf
}

fn chat_signature_input(msg: &ChatMessage) -> Vec<u8> {
    let name_bytes = msg.sender_name.as_bytes();
    let text_bytes = msg.text.as_bytes();
    let mut buf = Vec::with_capacity(
        CHAT_SIG_DOMAIN.len() + 32 + 8 + 32 + 4 + name_bytes.len() + 4 + text_bytes.len() + 8,
    );
    buf.extend_from_slice(CHAT_SIG_DOMAIN);
    buf.extend_from_slice(msg.channel_id.as_bytes());
    buf.extend_from_slice(&msg.chat_seq.to_be_bytes());
    buf.extend_from_slice(msg.sender.as_bytes());
    buf.extend_from_slice(&(name_bytes.len() as u32).to_be_bytes());
    buf.extend_from_slice(name_bytes);
    buf.extend_from_slice(&(text_bytes.len() as u32).to_be_bytes());
    buf.extend_from_slice(text_bytes);
    buf.extend_from_slice(&msg.timestamp_us.to_be_bytes());
    buf
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::types::{FLAG_KEYFRAME, TrackKind};

    fn sample_header(channel_id: ChannelId) -> GroupHeader {
        GroupHeader {
            channel_id,
            track_id: 1,
            kind: TrackKind::Video,
            group_seq: 42,
            config_version: 1,
            created_at_us: 1_700_000_000_000,
        }
    }

    #[test]
    fn group_signature_roundtrip_and_tamper_detection() {
        let signer = ChannelSigner::generate();
        let other = ChannelSigner::generate();
        let header = sample_header(signer.channel_id());
        let obj1 = MediaObject {
            object_seq: 0,
            pts_us: 0,
            dts_us: 0,
            flags: FLAG_KEYFRAME,
            payload: vec![1, 2, 3, 4, 5],
        };
        let obj2 = MediaObject {
            object_seq: 1,
            pts_us: 33_333,
            dts_us: 33_333,
            flags: 0,
            payload: vec![10, 20, 30],
        };

        let mut hasher = GroupDigestHasher::new(&header);
        hasher.update_object(&obj1);
        hasher.update_object(&obj2);
        let (count, digest) = hasher.finalize();
        let trailer = signer.sign_group_trailer(&header, count, digest);

        // 正常検証
        assert!(verify_group_trailer(signer.channel_id(), &header, count, digest, &trailer).is_ok());

        // 別チャンネル鍵で拒否
        assert!(verify_group_trailer(other.channel_id(), &header, count, digest, &trailer).is_err());

        // 1 ビット改ざんで拒否
        let mut tampered_obj2 = obj2;
        tampered_obj2.payload[0] ^= 0x01;
        let mut bad_hasher = GroupDigestHasher::new(&header);
        bad_hasher.update_object(&obj1);
        bad_hasher.update_object(&tampered_obj2);
        let (bad_count, bad_digest) = bad_hasher.finalize();
        assert!(
            verify_group_trailer(signer.channel_id(), &header, bad_count, bad_digest, &trailer)
                .is_err()
        );
    }

    #[test]
    fn chat_signature_roundtrip_and_tamper_detection() {
        let signer = ChannelSigner::generate();
        let sender = PeerId([0xAB; 32]);
        let msg = signer.sign_chat(1, sender, "tester".into(), "こんにちは".into(), 123456);

        assert!(verify_chat_message(signer.channel_id(), &msg).is_ok());

        let mut tampered = msg.clone();
        tampered.text = "改ざんされた本文".into();
        assert!(verify_chat_message(signer.channel_id(), &tampered).is_err());
    }

    #[test]
    fn chat_post_signature_roundtrip_and_tamper_detection() {
        let ch = ChannelId([0x11; 32]);
        let other_ch = ChannelId([0x22; 32]);
        let peer_signer = PeerSigner::from_secret_bytes(PeerSigner::generate_secret_bytes());
        let other_peer = PeerSigner::from_secret_bytes(PeerSigner::generate_secret_bytes());
        let ts = 1_700_000_000_000u64;
        let sig = peer_signer.sign_chat_post(ch, "alice", "hello", ts);

        // 正常検証
        assert!(verify_chat_post(ch, peer_signer.peer_id(), "alice", "hello", ts, &sig).is_ok());
        // 別チャンネルへの流用拒否
        assert!(verify_chat_post(other_ch, peer_signer.peer_id(), "alice", "hello", ts, &sig).is_err());
        // なりすまし PeerId 拒否
        assert!(verify_chat_post(ch, other_peer.peer_id(), "alice", "hello", ts, &sig).is_err());
        // 本文改ざん拒否
        assert!(verify_chat_post(ch, peer_signer.peer_id(), "alice", "evil", ts, &sig).is_err());
        // 時刻改ざん拒否
        assert!(verify_chat_post(ch, peer_signer.peer_id(), "alice", "hello", ts + 1, &sig).is_err());
    }
}
