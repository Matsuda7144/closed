//! RFC-0001 §8.1 バイナリフレーミング。
//!
//! フォーマット: `[version: u8][frame_kind: u8][payload_len: u32 BE][postcard payload]`

use serde::Serialize;
use serde::de::DeserializeOwned;

use crate::constants::PROTOCOL_VERSION;
use crate::error::ProtocolError;
use crate::types::FrameKind;

/// フレームヘッダの固定バイト長（version 1B + kind 1B + len 4B）。
pub const FRAME_HEADER_LEN: usize = 6;

/// デコード済みフレームヘッダ。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FrameHeader {
    pub version: u8,
    pub kind: FrameKind,
    pub payload_len: usize,
}

/// 値を `postcard` でシリアライズし、固定ヘッダ付きフレームへエンコードする。
pub fn encode_frame<T: Serialize>(
    kind: FrameKind,
    value: &T,
    max_payload_len: usize,
) -> Result<Vec<u8>, ProtocolError> {
    let payload = postcard::to_stdvec(value).map_err(|e| ProtocolError::Codec(e.to_string()))?;
    if payload.len() > max_payload_len {
        return Err(ProtocolError::FrameTooLarge {
            len: payload.len(),
            max: max_payload_len,
        });
    }

    let mut out = Vec::with_capacity(FRAME_HEADER_LEN + payload.len());
    out.push(PROTOCOL_VERSION);
    out.push(kind as u8);
    out.extend_from_slice(&(payload.len() as u32).to_be_bytes());
    out.extend_from_slice(&payload);
    Ok(out)
}

/// 先頭 6 バイトからヘッダを解析し、バージョン・種別・上限長を検証する。
pub fn decode_frame_header(
    header_bytes: &[u8],
    max_payload_len: usize,
) -> Result<FrameHeader, ProtocolError> {
    if header_bytes.len() < FRAME_HEADER_LEN {
        return Err(ProtocolError::TruncatedHeader(header_bytes.len()));
    }

    let version = header_bytes[0];
    if version != PROTOCOL_VERSION {
        return Err(ProtocolError::UnsupportedVersion {
            expected: PROTOCOL_VERSION,
            actual: version,
        });
    }

    let kind = FrameKind::try_from(header_bytes[1])?;
    let payload_len = u32::from_be_bytes([
        header_bytes[2],
        header_bytes[3],
        header_bytes[4],
        header_bytes[5],
    ]) as usize;

    if payload_len > max_payload_len {
        return Err(ProtocolError::FrameTooLarge {
            len: payload_len,
            max: max_payload_len,
        });
    }

    Ok(FrameHeader {
        version,
        kind,
        payload_len,
    })
}

/// ペイロードバイト列を指定型へデシリアライズする。
pub fn decode_frame_payload<T: DeserializeOwned>(payload: &[u8]) -> Result<T, ProtocolError> {
    postcard::from_bytes(payload).map_err(|e| ProtocolError::Codec(e.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::constants::MAX_CONTROL_FRAME_BYTES;
    use crate::types::{ChannelId, ControlMessage, PeerId};

    #[test]
    fn frame_roundtrip() {
        let msg = ControlMessage::Hello {
            protocol_version: PROTOCOL_VERSION,
            peer_id: PeerId([1u8; 32]),
            channel_id: ChannelId([2u8; 32]),
            relay_only: true,
            want_relay: false,
            ancestors: vec![],
        };

        let encoded = encode_frame(FrameKind::Control, &msg, MAX_CONTROL_FRAME_BYTES).unwrap();
        let header = decode_frame_header(&encoded[..FRAME_HEADER_LEN], MAX_CONTROL_FRAME_BYTES).unwrap();
        assert_eq!(header.version, PROTOCOL_VERSION);
        assert_eq!(header.kind, FrameKind::Control);
        assert_eq!(header.payload_len, encoded.len() - FRAME_HEADER_LEN);

        let decoded: ControlMessage = decode_frame_payload(&encoded[FRAME_HEADER_LEN..]).unwrap();
        assert_eq!(decoded, msg);
    }

    #[test]
    fn reject_bad_version_and_oversize() {
        let bad_ver = [99u8, FrameKind::Control as u8, 0, 0, 0, 1];
        assert!(matches!(
            decode_frame_header(&bad_ver, 1024),
            Err(ProtocolError::UnsupportedVersion {
                expected: 1,
                actual: 99
            })
        ));

        let big_len = (2048u32).to_be_bytes();
        let oversize = [PROTOCOL_VERSION, FrameKind::Control as u8, big_len[0], big_len[1], big_len[2], big_len[3]];
        assert!(matches!(
            decode_frame_header(&oversize, 1024),
            Err(ProtocolError::FrameTooLarge { len: 2048, max: 1024 })
        ));
    }
}
