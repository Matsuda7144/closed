//! IP アドレス非含有の招待チケット URI（`close://v1/<channel_id>[?...]`）。

use url::Url;

use crate::constants::MAX_TITLE_BYTES;
use crate::error::ProtocolError;
use crate::types::{ChannelId, PeerId};

/// チケットに含めることを禁止する生 IP／直接アドレス系クエリキー。
const FORBIDDEN_QUERY_KEYS: &[&str] = &["ip", "addr", "address", "host", "port", "direct"];

/// チャンネルへ接続するための招待チケット。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct InviteTicket {
    pub channel_id: ChannelId,
    /// 配信者の初期接続先 `EndpointId`（`ChannelId` と別鍵の場合等に指定）。
    pub entry: Option<PeerId>,
    /// 任意のカスタムリレー URL。
    pub relay_url: Option<String>,
    /// 表示用の任意タイトル。
    pub title: Option<String>,
}

impl InviteTicket {
    /// 新しい招待チケットを作成する。
    pub fn new(channel_id: ChannelId) -> Self {
        Self {
            channel_id,
            entry: None,
            relay_url: None,
            title: None,
        }
    }

    /// 招待チケットを `close://v1/<channel_id>` 形式の URI 文字列へ変換する。
    pub fn to_uri(&self) -> Result<String, ProtocolError> {
        let mut url = Url::parse(&format!("close://v1/{}", self.channel_id.to_base32()))
            .map_err(|e| ProtocolError::InvalidTicket(e.to_string()))?;

        let has_query = self.entry.is_some() || self.relay_url.is_some() || self.title.is_some();
        if has_query {
            let mut pairs = url.query_pairs_mut();
            if let Some(entry) = self.entry {
                pairs.append_pair("entry", &entry.to_base32());
            }
            if let Some(relay) = &self.relay_url {
                pairs.append_pair("relay", relay);
            }
            if let Some(title) = &self.title {
                if title.len() > MAX_TITLE_BYTES {
                    return Err(ProtocolError::FieldTooLong {
                        field: "title",
                        len: title.len(),
                        max: MAX_TITLE_BYTES,
                    });
                }
                pairs.append_pair("title", title);
            }
        }

        Ok(url.to_string())
    }

    /// URI 文字列から招待チケットを解析する。
    pub fn from_uri(uri: &str) -> Result<Self, ProtocolError> {
        let url = Url::parse(uri.trim()).map_err(|e| ProtocolError::InvalidTicket(e.to_string()))?;
        if url.scheme() != "close" {
            return Err(ProtocolError::InvalidTicket(format!(
                "スキームは close:// が必要です (実際: {})",
                url.scheme()
            )));
        }
        if url.host_str() != Some("v1") {
            return Err(ProtocolError::InvalidTicket(format!(
                "未対応のチケットバージョンです: {:?}",
                url.host_str()
            )));
        }

        let path = url.path().trim_start_matches('/');
        if path.is_empty() || path.contains('/') {
            return Err(ProtocolError::InvalidTicket(
                "チャンネル ID パスが不正です".into(),
            ));
        }
        let channel_id = ChannelId::from_base32(path)?;

        let mut ticket = Self::new(channel_id);
        for (key, value) in url.query_pairs() {
            let lower = key.to_ascii_lowercase();
            if FORBIDDEN_QUERY_KEYS.contains(&lower.as_str()) {
                return Err(ProtocolError::ForbiddenTicketParam(key.into_owned()));
            }
            match lower.as_str() {
                "entry" => {
                    ticket.entry = Some(PeerId::from_base32(&value)?);
                }
                "relay" => {
                    let parsed = Url::parse(&value).map_err(|e| {
                        ProtocolError::InvalidTicket(format!("relay URL が不正です: {e}"))
                    })?;
                    if matches!(
                        parsed.host(),
                        Some(url::Host::Ipv4(_) | url::Host::Ipv6(_))
                    ) {
                        return Err(ProtocolError::ForbiddenTicketParam("relay".into()));
                    }
                    let is_https = parsed.scheme() == "https";
                    let is_local_http =
                        parsed.scheme() == "http" && parsed.host_str() == Some("localhost");
                    if !is_https && !is_local_http {
                        return Err(ProtocolError::InvalidTicket(
                            "relay URL は https://（または開発用 http://localhost）が必要です"
                                .into(),
                        ));
                    }
                    ticket.relay_url = Some(value.into_owned());
                }
                "title" => {
                    if value.len() > MAX_TITLE_BYTES {
                        return Err(ProtocolError::FieldTooLong {
                            field: "title",
                            len: value.len(),
                            max: MAX_TITLE_BYTES,
                        });
                    }
                    ticket.title = Some(value.into_owned());
                }
                _ => {
                    // 将来拡張用の未知パラメータは無視する。
                }
            }
        }

        Ok(ticket)
    }

    /// 初期接続先として使うべき `PeerId` を返す。
    pub fn initial_entry(&self) -> PeerId {
        self.entry.unwrap_or(PeerId(self.channel_id.0))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ticket_roundtrip() {
        let mut ticket = InviteTicket::new(ChannelId([7u8; 32]));
        ticket.entry = Some(PeerId([9u8; 32]));
        ticket.relay_url = Some("https://relay.example.com".into());
        ticket.title = Some("テスト配信".into());

        let uri = ticket.to_uri().unwrap();
        assert!(uri.starts_with("close://v1/"));
        let parsed = InviteTicket::from_uri(&uri).unwrap();
        assert_eq!(parsed, ticket);
    }

    #[test]
    fn ticket_rejects_bad_scheme_and_ip_params() {
        let ch = ChannelId([1u8; 32]).to_base32();
        assert!(InviteTicket::from_uri(&format!("http://v1/{ch}")).is_err());
        assert!(InviteTicket::from_uri(&format!("close://v2/{ch}")).is_err());
        assert!(matches!(
            InviteTicket::from_uri(&format!("close://v1/{ch}?ip=1.2.3.4")),
            Err(ProtocolError::ForbiddenTicketParam(_))
        ));
        assert!(matches!(
            InviteTicket::from_uri(&format!("close://v1/{ch}?addr=127.0.0.1:7144")),
            Err(ProtocolError::ForbiddenTicketParam(_))
        ));
        assert!(matches!(
            InviteTicket::from_uri(&format!("close://v1/{ch}?relay=https://1.2.3.4")),
            Err(ProtocolError::ForbiddenTicketParam(_))
        ));
        assert!(matches!(
            InviteTicket::from_uri(&format!("close://v1/{ch}?relay=https://[::1]")),
            Err(ProtocolError::ForbiddenTicketParam(_))
        ));
        assert!(InviteTicket::from_uri(&format!(
            "close://v1/{ch}?relay=http://relay.example.com"
        ))
        .is_err());
        assert!(InviteTicket::from_uri(&format!(
            "close://v1/{ch}?relay=http://localhost:3340"
        ))
        .is_ok());
    }
}
