//! 実 WAN（`presets::N0` 公開リレー／ディスカバリ）での E2E 実証テスト。
//!
//! 外部ネットワークへ接続するため `#[ignore]` を付与している。
//! 実行方法:
//!   `cargo test -p close-node --test wan_relay_e2e -- --ignored --nocapture`

use std::time::Duration;

use close_node::{
    NodeConfig, NodeEvent, PrivacyMode, PublisherNode, RelaySetting, SubscriberNode,
    TransportKind, now_unix_us,
};
use close_protocol::{ChannelSigner, CodecConfig, FLAG_KEYFRAME, InviteTicket, MediaObject, TrackKind};
use tokio::sync::broadcast;

fn wan_config(privacy: PrivacyMode, max_children: usize) -> NodeConfig {
    NodeConfig {
        privacy,
        relay: RelaySetting::DefaultN0,
        max_children,
        group_cache_capacity: 2,
        child_queue_capacity: 16,
        chat_history_capacity: 16,
        max_redirects: 8,
        handshake_timeout: Duration::from_secs(20),
        hint_interval: Duration::from_secs(5),
        test_object_pacing: None,
        ..NodeConfig::default()
    }
}

fn sample_configs() -> Vec<CodecConfig> {
    vec![CodecConfig {
        track_id: 1,
        kind: TrackKind::Video,
        codec_id: "av01".into(),
        config_version: 1,
        config_bytes: b"av1C-wan".to_vec(),
        width: Some(1280),
        height: Some(720),
        sample_rate: None,
        channels: None,
    }]
}

fn sample_gop(seed: u8) -> Vec<MediaObject> {
    vec![
        MediaObject {
            object_seq: 0,
            pts_us: 0,
            dts_us: 0,
            flags: FLAG_KEYFRAME,
            payload: vec![seed; 4096],
        },
        MediaObject {
            object_seq: 1,
            pts_us: 33_333,
            dts_us: 33_333,
            flags: 0,
            payload: vec![seed.wrapping_add(1); 2048],
        },
    ]
}

async fn wait_connected(rx: &mut broadcast::Receiver<NodeEvent>, timeout: Duration) -> bool {
    tokio::time::timeout(timeout, async {
        loop {
            match rx.recv().await {
                Ok(NodeEvent::Connected { .. }) => return true,
                Ok(_) => continue,
                Err(_) => return false,
            }
        }
    })
    .await
    .unwrap_or(false)
}

#[tokio::test]
#[ignore = "実 WAN (presets::N0) 接続を行うため手動実行する"]
async fn wan_standard_p2p_over_n0_ticket_only() {
    let signer = ChannelSigner::generate();
    let pub_node = PublisherNode::start(
        wan_config(PrivacyMode::Standard, 4),
        signer,
        "WAN標準テスト",
        sample_configs(),
    )
    .await
    .unwrap();
    let ticket_uri = pub_node.invite_uri().unwrap();
    let ticket = InviteTicket::from_uri(&ticket_uri).unwrap();
    println!(
        "[WAN-Standard] Ticket発行完了 (pub advertised_ip={})",
        pub_node.has_advertised_ip_addrs()
    );

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(wan_config(PrivacyMode::Standard, 0), ticket, None)
            .await
            .unwrap();
    assert!(
        wait_connected(&mut v_ev, Duration::from_secs(25)).await,
        "WAN 経由で InviteTicket のみから接続できること"
    );

    // 署名付き GOP 3 本と双方向チャットを検証
    let mut pub_ev = pub_node.subscribe_events();
    let mut latencies_ms = Vec::new();
    for seq in 1..=3u64 {
        pub_node
            .publish_group(1, TrackKind::Video, 1, sample_gop(seq as u8))
            .await
            .unwrap();
        let lat = tokio::time::timeout(Duration::from_secs(15), async {
            loop {
                match v_ev.recv().await {
                    Ok(NodeEvent::MediaGroup(g)) if g.header.group_seq == seq => {
                        return Some(
                            (now_unix_us().saturating_sub(g.header.created_at_us)) as f64 / 1000.0,
                        );
                    }
                    Ok(_) => continue,
                    Err(_) => return None,
                }
            }
        })
        .await
        .unwrap_or(None);
        let lat = lat.expect("WAN 経由で GOP を受信できること");
        latencies_ms.push(lat);
    }

    viewer.post_chat("WanViewer", "WAN hello").await.unwrap();
    let pub_got_chat = tokio::time::timeout(Duration::from_secs(10), async {
        loop {
            match pub_ev.recv().await {
                Ok(NodeEvent::Chat(c)) if c.text == "WAN hello" => return true,
                Ok(_) => continue,
                Err(_) => return false,
            }
        }
    })
    .await
    .unwrap_or(false);
    assert!(pub_got_chat, "Publisher が Viewer からのチャットを受信できること");

    let path = viewer.upstream_path().await;
    println!(
        "[WAN-Standard] upstream_path={path:?} gop_latencies_ms={latencies_ms:.1?}"
    );
    assert_eq!(viewer.stats().await.security_violations, 0);

    viewer.shutdown().await;
    pub_node.shutdown().await;
}

#[tokio::test]
#[ignore = "実 WAN (presets::N0) + Relay-Only IP 秘匿検証のため手動実行する"]
async fn wan_relay_only_hides_publisher_ip_over_n0() {
    let signer = ChannelSigner::generate();
    let pub_node = PublisherNode::start(
        wan_config(PrivacyMode::RelayOnly, 4),
        signer,
        "WAN IP秘匿テスト",
        sample_configs(),
    )
    .await
    .unwrap();
    assert!(
        !pub_node.has_advertised_ip_addrs(),
        "RelayOnly 配信者は IP アドレスを広告しないこと"
    );

    let ticket_uri = pub_node.invite_uri().unwrap();
    let ticket = InviteTicket::from_uri(&ticket_uri).unwrap();
    println!(
        "[WAN-RelayOnly] Ticket発行完了 (pub advertised_ip={})",
        pub_node.has_advertised_ip_addrs()
    );

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(wan_config(PrivacyMode::Standard, 0), ticket, None)
            .await
            .unwrap();
    assert!(
        wait_connected(&mut v_ev, Duration::from_secs(25)).await,
        "RelayOnly 配信者へ InviteTicket のみから接続できること"
    );

    // 署名付き GOP 3 本を送出して安定通信を確認
    let mut latencies_ms = Vec::new();
    for seq in 1..=3u64 {
        pub_node
            .publish_group(1, TrackKind::Video, 1, sample_gop((seq + 10) as u8))
            .await
            .unwrap();
        let lat = tokio::time::timeout(Duration::from_secs(15), async {
            loop {
                match v_ev.recv().await {
                    Ok(NodeEvent::MediaGroup(g)) if g.header.group_seq == seq => {
                        return Some(
                            (now_unix_us().saturating_sub(g.header.created_at_us)) as f64 / 1000.0,
                        );
                    }
                    Ok(_) => continue,
                    Err(_) => return None,
                }
            }
        })
        .await
        .unwrap_or(None);
        let lat = lat.expect("RelayOnly 経由で GOP を受信できること");
        latencies_ms.push(lat);
    }

    // 経路のプライバシー検証（直接 IP パスが存在せずリレーのみであること）
    let path = viewer.upstream_path().await.expect("upstream_path が取得できること");
    println!(
        "[WAN-RelayOnly] upstream_path={path:?} gop_latencies_ms={latencies_ms:.1?}"
    );
    assert!(
        !path.has_ip_path,
        "RelayOnly 配信者に対して直接 IP パスが存在しないこと: {path:?}"
    );
    assert!(path.has_relay_path, "リレーパスが存在すること: {path:?}");
    assert_eq!(
        path.selected,
        TransportKind::Relay,
        "選択経路が Relay であること: {path:?}"
    );
    assert_eq!(viewer.stats().await.security_violations, 0);

    viewer.shutdown().await;
    pub_node.shutdown().await;
}
