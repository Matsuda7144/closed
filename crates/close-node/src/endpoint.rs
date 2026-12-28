//! `iroh::Endpoint` の生成・プライバシーモード適用・ID 変換ヘルパー。

use anyhow::{Context, Result};
use close_protocol::{ALPN, PeerId, PeerSigner};
use iroh::endpoint::{Connection, presets};
use iroh::{Endpoint, EndpointId, RelayMap, RelayMode, RelayUrl, SecretKey};

use crate::config::{NodeConfig, PrivacyMode, RelaySetting};
use crate::model::{ConnectionPathSummary, TransportKind};

/// 設定に従って `iroh::Endpoint` をバインドする。
///
/// - `PrivacyMode::RelayOnly` の場合は `clear_ip_transports()` により直接 IP トランスポートを無効化する。
/// - `RelaySetting::Custom` の場合は指定 URL のリレーのみを利用する。
/// - `RelaySetting::Disabled` の場合はリレーを使わず直接接続のみ（主にローカルテスト用）。
pub async fn bind_endpoint(config: &NodeConfig) -> Result<Endpoint> {
    let (endpoint, _signer) = bind_endpoint_with_signer(config).await?;
    Ok(endpoint)
}

/// 同一の Ed25519 シード鍵から `iroh::Endpoint` と `PeerSigner` のペアを生成してバインドする。
pub async fn bind_endpoint_with_signer(config: &NodeConfig) -> Result<(Endpoint, PeerSigner)> {
    config.validate().context("NodeConfig の検証に失敗しました")?;

    let secret_bytes = PeerSigner::generate_secret_bytes();
    let peer_signer = PeerSigner::from_secret_bytes(secret_bytes);
    let secret_key = SecretKey::from_bytes(&secret_bytes);

    let mut builder = match &config.relay {
        RelaySetting::DefaultN0 => Endpoint::builder(presets::N0),
        RelaySetting::Custom(url_str) => {
            let parsed: url::Url = url_str
                .parse()
                .context("カスタムリレー URL のパースに失敗しました")?;
            let relay_url = RelayUrl::from(parsed);
            let relay_map = RelayMap::from_iter([relay_url]);
            Endpoint::builder(presets::Minimal).relay_mode(RelayMode::Custom(relay_map))
        }
        RelaySetting::Disabled => Endpoint::builder(presets::Minimal).relay_mode(RelayMode::Disabled),
    };

    builder = builder.secret_key(secret_key).alpns(vec![ALPN.to_vec()]);

    if config.privacy == PrivacyMode::RelayOnly {
        builder = builder.clear_ip_transports();
    }

    let endpoint = builder
        .bind()
        .await
        .context("iroh Endpoint のバインドに失敗しました")?;
    debug_assert_eq!(endpoint.id().as_bytes(), peer_signer.peer_id().as_bytes());

    // リレー有効時はリレー接続がオンラインになるのを短時間待機する（オフライン環境でもハングしないよう上限付き）。
    if !matches!(config.relay, RelaySetting::Disabled) {
        let _ = tokio::time::timeout(std::time::Duration::from_secs(5), endpoint.online()).await;
    }

    Ok((endpoint, peer_signer))
}

/// `iroh::EndpointId` を `close_protocol::PeerId` へ変換する。
pub fn endpoint_id_to_peer_id(id: EndpointId) -> PeerId {
    PeerId(*id.as_bytes())
}

/// `close_protocol::PeerId` を `iroh::EndpointId` へ変換する。
pub fn peer_id_to_endpoint_id(peer_id: PeerId) -> Result<EndpointId> {
    EndpointId::from_bytes(peer_id.as_bytes()).context("PeerId から EndpointId への変換に失敗しました")
}

/// 接続の経路情報をプライバシー安全なサマリへ変換する（生 IP アドレスは一切参照・出力しない）。
pub fn summarize_connection_paths(conn: &Connection) -> ConnectionPathSummary {
    let mut summary = ConnectionPathSummary::default();
    for path in conn.paths().iter() {
        let is_ip = path.is_ip();
        let is_relay = path.is_relay();
        if is_ip {
            summary.has_ip_path = true;
        }
        if is_relay {
            summary.has_relay_path = true;
        }
        if path.is_selected() {
            summary.selected = if is_ip {
                TransportKind::Direct
            } else if is_relay {
                TransportKind::Relay
            } else {
                TransportKind::Unknown
            };
            summary.rtt_ms = Some(path.rtt().as_millis() as u64);
        }
    }
    summary
}

/// エンドポイントが広告アドレスに IP アドレスを含んでいるかどうかを返す。
///
/// `PrivacyMode::RelayOnly`（`clear_ip_transports()`）では `false` であることを期待する。
pub fn endpoint_has_advertised_ip_addrs(endpoint: &Endpoint) -> bool {
    endpoint.addr().ip_addrs().next().is_some()
}
