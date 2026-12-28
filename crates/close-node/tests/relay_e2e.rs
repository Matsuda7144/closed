//! `close-node` のローカル E2E 統合テスト。
//!
//! 外部ネットワークへ依存せず `RelaySetting::Disabled` + `AddressBook` によって
//! 多段リレー・途中参加・チャット・リダイレクト・フェイルオーバー・設定検証を実証する。

use std::time::Duration;

use close_node::{
    AddressBook, NodeConfig, NodeEvent, PrivacyMode, PublisherNode, RelaySetting, SubscriberNode,
};
use close_protocol::{ChannelSigner, CodecConfig, FLAG_KEYFRAME, MediaObject, TrackKind};
use tokio::sync::broadcast;

fn local_config(max_children: usize) -> NodeConfig {
    NodeConfig {
        privacy: PrivacyMode::Standard,
        relay: RelaySetting::Disabled,
        max_children,
        group_cache_capacity: 2,
        child_queue_capacity: 16,
        chat_history_capacity: 16,
        max_redirects: 8,
        handshake_timeout: Duration::from_secs(5),
        hint_interval: Duration::from_secs(1),
        test_object_pacing: None,
        ..NodeConfig::default()
    }
}

fn sample_configs() -> Vec<CodecConfig> {
    vec![
        CodecConfig {
            track_id: 1,
            kind: TrackKind::Video,
            codec_id: "av01".into(),
            config_version: 1,
            config_bytes: b"av1C-sample".to_vec(),
            width: Some(1280),
            height: Some(720),
            sample_rate: None,
            channels: None,
        },
        CodecConfig {
            track_id: 2,
            kind: TrackKind::Audio,
            codec_id: "opus".into(),
            config_version: 1,
            config_bytes: b"OpusHead".to_vec(),
            width: None,
            height: None,
            sample_rate: Some(48_000),
            channels: Some(2),
        },
    ]
}

fn sample_video_objects(seed: u8) -> Vec<MediaObject> {
    vec![
        MediaObject {
            object_seq: 0,
            pts_us: 0,
            dts_us: 0,
            flags: FLAG_KEYFRAME,
            payload: vec![seed; 1024],
        },
        MediaObject {
            object_seq: 1,
            pts_us: 33_333,
            dts_us: 33_333,
            flags: 0,
            payload: vec![seed.wrapping_add(1); 512],
        },
    ]
}

async fn wait_for_group(
    rx: &mut broadcast::Receiver<NodeEvent>,
    target_seq: u64,
    timeout: Duration,
) -> bool {
    let result = tokio::time::timeout(timeout, async {
        loop {
            match rx.recv().await {
                Ok(NodeEvent::MediaGroup(g)) if g.header.group_seq == target_seq => return true,
                Ok(_) => continue,
                Err(_) => return false,
            }
        }
    })
    .await;
    result.unwrap_or(false)
}

async fn wait_for_chat(
    rx: &mut broadcast::Receiver<NodeEvent>,
    expected_text: &str,
    timeout: Duration,
) -> Option<u64> {
    let result = tokio::time::timeout(timeout, async {
        loop {
            match rx.recv().await {
                Ok(NodeEvent::Chat(c)) if c.text == expected_text => return Some(c.chat_seq),
                Ok(_) => continue,
                Err(_) => return None,
            }
        }
    })
    .await;
    result.unwrap_or(None)
}

async fn wait_connected(rx: &mut broadcast::Receiver<NodeEvent>, timeout: Duration) -> bool {
    let result = tokio::time::timeout(timeout, async {
        loop {
            match rx.recv().await {
                Ok(NodeEvent::Connected { .. }) => return true,
                Ok(_) => continue,
                Err(_) => return false,
            }
        }
    })
    .await;
    result.unwrap_or(false)
}

#[tokio::test]
async fn three_hop_media_late_join_and_chat() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    let pub_node = PublisherNode::start(local_config(4), signer, "テスト配信", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    // Relay を Publisher に接続
    let (relay, mut relay_ev) =
        SubscriberNode::connect_with_events(local_config(4), ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    book.insert(relay.peer_id(), relay.endpoint_addr()).await;
    assert!(wait_connected(&mut relay_ev, Duration::from_secs(5)).await);

    // Viewer1 を Relay へ直接接続（entry を Relay に差し替え）
    let mut relay_ticket = ticket.clone();
    relay_ticket.entry = Some(relay.peer_id());
    let (viewer1, mut v1_ev) =
        SubscriberNode::connect_with_events(local_config(0), relay_ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut v1_ev, Duration::from_secs(5)).await);

    // Publisher から GOP #1 を送出 → Relay → Viewer1 へ届くこと
    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(1))
        .await
        .unwrap();
    assert!(wait_for_group(&mut relay_ev, 1, Duration::from_secs(5)).await);
    assert!(wait_for_group(&mut v1_ev, 1, Duration::from_secs(5)).await);

    // Viewer1 がチャット投稿 → Relay → Publisher → 全ノードへ署名付き配布されること
    viewer1.post_chat("Alice", "こんにちは！").await.unwrap();
    assert_eq!(
        wait_for_chat(&mut relay_ev, "こんにちは！", Duration::from_secs(5)).await,
        Some(1)
    );
    assert_eq!(
        wait_for_chat(&mut v1_ev, "こんにちは！", Duration::from_secs(5)).await,
        Some(1)
    );

    // 途中参加 Viewer2 を Relay に接続 → キャッシュ済みの GOP #1 とチャット #1 が順序問わず届くこと
    let (viewer2, mut v2_ev) =
        SubscriberNode::connect_with_events(local_config(0), relay_ticket, Some(book.clone()))
            .await
            .unwrap();
    let mut got_group = false;
    let mut got_chat_seq = None;
    let late_ok = tokio::time::timeout(Duration::from_secs(5), async {
        while !(got_group && got_chat_seq.is_some()) {
            match v2_ev.recv().await {
                Ok(NodeEvent::MediaGroup(g)) if g.header.group_seq == 1 => {
                    got_group = true;
                }
                Ok(NodeEvent::Chat(c)) if c.text == "こんにちは！" => {
                    got_chat_seq = Some(c.chat_seq);
                }
                Ok(_) => {}
                Err(_) => break,
            }
        }
        got_group && got_chat_seq == Some(1)
    })
    .await
    .unwrap_or(false);
    assert!(late_ok, "途中参加で GOP #1 とチャット #1 を受信できること");

    viewer2.shutdown().await;
    viewer1.shutdown().await;
    relay.shutdown().await;
    pub_node.shutdown().await;
}

#[tokio::test]
async fn capacity_redirect_to_relay() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    // Publisher は子 1 件のみ受付
    let pub_node = PublisherNode::start(local_config(1), signer, "上限テスト", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    // Relay が Publisher の唯一のスロットを占有
    let (relay, mut relay_ev) =
        SubscriberNode::connect_with_events(local_config(4), ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    book.insert(relay.peer_id(), relay.endpoint_addr()).await;
    assert!(wait_connected(&mut relay_ev, Duration::from_secs(5)).await);

    // Viewer は Publisher のチケットで接続 → Redirect により自動で Relay へ接続
    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket, Some(book.clone()))
            .await
            .unwrap();

    let mut saw_redirect = false;
    let mut saw_connected = false;
    let ok = tokio::time::timeout(Duration::from_secs(5), async {
        while !(saw_redirect && saw_connected) {
            match v_ev.recv().await {
                Ok(NodeEvent::Redirected { to }) => {
                    assert_eq!(to, relay.peer_id());
                    saw_redirect = true;
                }
                Ok(NodeEvent::Connected { parent, depth, .. }) => {
                    assert_eq!(parent, relay.peer_id());
                    assert_eq!(depth, 2);
                    saw_connected = true;
                }
                Ok(_) => {}
                Err(_) => break,
            }
        }
        saw_redirect && saw_connected
    })
    .await
    .unwrap_or(false);
    assert!(
        ok,
        "Redirect 経由で Relay に接続できること (saw_redirect={saw_redirect}, saw_connected={saw_connected})"
    );

    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(7))
        .await
        .unwrap();
    assert!(wait_for_group(&mut v_ev, 1, Duration::from_secs(5)).await);

    viewer.shutdown().await;
    relay.shutdown().await;
    pub_node.shutdown().await;
}

#[tokio::test]
async fn upstream_failover_continues_stream() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    let pub_node = PublisherNode::start(local_config(4), signer, "フェイルオーバー", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    // Relay1 を Publisher に接続
    let (relay1, mut r1_ev) =
        SubscriberNode::connect_with_events(local_config(4), ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    book.insert(relay1.peer_id(), relay1.endpoint_addr()).await;
    assert!(wait_connected(&mut r1_ev, Duration::from_secs(5)).await);

    // Viewer は Relay1 に接続（Relay1 の Welcome から Publisher の hint が共有される）
    let mut r1_ticket = ticket.clone();
    r1_ticket.entry = Some(relay1.peer_id());
    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), r1_ticket, Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // GOP #1 を Relay1 経由で受信
    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(1))
        .await
        .unwrap();
    assert!(wait_for_group(&mut v_ev, 1, Duration::from_secs(5)).await);

    // Relay1 を強制停止
    relay1.shutdown().await;

    // 少し待ってから GOP #2 を送出。Viewer が Publisher へ自動フェイルオーバーして受信できること
    tokio::time::sleep(Duration::from_millis(200)).await;
    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(2))
        .await
        .unwrap();
    assert!(
        wait_for_group(&mut v_ev, 2, Duration::from_secs(8)).await,
        "Relay1 停止後も自動フェイルオーバーで GOP #2 を受信できること"
    );

    viewer.shutdown().await;
    pub_node.shutdown().await;
}

#[test]
fn relay_only_config_validation() {
    let invalid = NodeConfig {
        privacy: PrivacyMode::RelayOnly,
        relay: RelaySetting::Disabled,
        ..NodeConfig::default()
    };
    assert!(invalid.validate().is_err());

    let valid_custom = NodeConfig {
        privacy: PrivacyMode::RelayOnly,
        relay: RelaySetting::Custom("https://relay.example.com".into()),
        ..NodeConfig::default()
    };
    assert!(valid_custom.validate().is_ok());

    let invalid_scheme = NodeConfig {
        privacy: PrivacyMode::RelayOnly,
        relay: RelaySetting::Custom("ftp://relay.example.com".into()),
        ..NodeConfig::default()
    };
    assert!(invalid_scheme.validate().is_err());
}

#[tokio::test]
async fn inflight_video_group_reset_on_congestion() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    // 1 Object ごとに 80ms の送信ペーシングを入れ、送信途中キャンセルを決定論的に再現する。
    let mut pub_cfg = local_config(4);
    pub_cfg.test_object_pacing = Some(Duration::from_millis(80));
    let pub_node = PublisherNode::start(pub_cfg, signer, "輻輳リセットテスト", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket, Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // 12 Object（送信完了まで約 960ms）の Video GOP #1 を送出
    let slow_gop1: Vec<MediaObject> = (0..12)
        .map(|i| MediaObject {
            object_seq: i,
            pts_us: (i as i64) * 33_333,
            dts_us: (i as i64) * 33_333,
            flags: if i == 0 { FLAG_KEYFRAME } else { 0 },
            payload: vec![(i & 0xFF) as u8; 512],
        })
        .collect();
    pub_node
        .publish_group(1, TrackKind::Video, 1, slow_gop1)
        .await
        .unwrap();

    // GOP #1 送信途中に GOP #2 と高優先度チャットを送出
    tokio::time::sleep(Duration::from_millis(120)).await;
    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(9))
        .await
        .unwrap();
    pub_node.post_chat("Publisher", "緊急メッセージ").await.unwrap();

    let mut got_gop2 = false;
    let mut got_chat = false;
    let ok = tokio::time::timeout(Duration::from_secs(5), async {
        while !(got_gop2 && got_chat) {
            match v_ev.recv().await {
                Ok(NodeEvent::MediaGroup(g)) if g.header.group_seq == 2 => got_gop2 = true,
                Ok(NodeEvent::Chat(c)) if c.text == "緊急メッセージ" => got_chat = true,
                Ok(_) => {}
                Err(_) => break,
            }
        }
        got_gop2 && got_chat
    })
    .await
    .unwrap_or(false);
    assert!(ok, "GOP #2 と高優先度チャットが到達すること (gop2={got_gop2}, chat={got_chat})");

    // 送信途中キャンセル（RESET_STREAM）が 1 回以上発生していること
    let mut reset_seen = false;
    for _ in 0..20 {
        if pub_node.stats().await.groups_reset_expired >= 1 {
            reset_seen = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
    assert!(reset_seen, "古い Video GOP #1 が RESET_STREAM で破棄されること");
    assert_eq!(viewer.stats().await.security_violations, 0);

    viewer.shutdown().await;
    pub_node.shutdown().await;
}

#[tokio::test]
async fn tampered_group_signature_triggers_security_disconnect_and_failover() {
    use close_node::{bind_endpoint, endpoint_id_to_peer_id, now_unix_us, wire};
    use close_protocol::{
        ControlMessage, FrameKind, GroupDigestHasher, GroupHeader, MAX_CONTROL_FRAME_BYTES,
        MAX_OBJECT_BYTES, PeerHint, PROTOCOL_VERSION, UNI_STREAM_MEDIA_GROUP,
    };

    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    let channel_id = signer.channel_id();

    let pub_node = PublisherNode::start(local_config(4), signer.clone(), "正規配信", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;

    // 偽装中継ピア：Welcome で正規 Publisher を hint しつつ、1bit 改ざんした Group を送る
    let rogue_ep = bind_endpoint(&local_config(4)).await.unwrap();
    let rogue_id = endpoint_id_to_peer_id(rogue_ep.id());
    book.insert(rogue_id, rogue_ep.addr()).await;

    let pub_id = pub_node.peer_id();
    let rogue_ep_clone = rogue_ep.clone();
    let rogue_task = tokio::spawn(async move {
        let Some(incoming) = rogue_ep_clone.accept().await else {
            return;
        };
        let Ok(conn) = incoming.await else {
            return;
        };
        let Ok((mut ctrl_send, mut ctrl_recv)) = conn.accept_bi().await else {
            return;
        };
        let Ok(ControlMessage::Hello { .. }) = wire::read_control(&mut ctrl_recv).await else {
            return;
        };
        let _ = wire::write_control(
            &mut ctrl_send,
            &ControlMessage::Welcome {
                peer_id: rogue_id,
                channel_id,
                title: "偽装中継".into(),
                depth: 1,
                configs: sample_configs(),
                hints: vec![PeerHint {
                    peer_id: pub_id,
                    depth: 0,
                    relay_only: false,
                    relay_url: None,
                }],
            },
        )
        .await;

        let header = GroupHeader {
            channel_id,
            track_id: 1,
            kind: TrackKind::Video,
            group_seq: 1,
            config_version: 1,
            created_at_us: now_unix_us(),
        };
        let obj = MediaObject {
            object_seq: 0,
            pts_us: 0,
            dts_us: 0,
            flags: FLAG_KEYFRAME,
            payload: vec![0xAA; 256],
        };
        let mut hasher = GroupDigestHasher::new(&header);
        hasher.update_object(&obj);
        let (count, digest) = hasher.finalize();
        let mut bad_trailer = signer.sign_group_trailer(&header, count, digest);
        // 署名を 1 ビット改ざん
        bad_trailer.signature[0] ^= 0x01;

        if let Ok(mut send) = conn.open_uni().await {
            let _ = send.write_all(&[UNI_STREAM_MEDIA_GROUP]).await;
            let _ = wire::write_frame(&mut send, FrameKind::GroupHeader, &header, MAX_CONTROL_FRAME_BYTES).await;
            let _ = wire::write_frame(&mut send, FrameKind::MediaObject, &obj, MAX_OBJECT_BYTES).await;
            let _ = wire::write_frame(&mut send, FrameKind::GroupTrailer, &bad_trailer, MAX_CONTROL_FRAME_BYTES).await;
            let _ = send.finish();
        }
        let _ = tokio::time::timeout(Duration::from_secs(3), conn.closed()).await;
    });

    // 正規 Publisher にもあらかじめ GOP #1 をキャッシュしておく
    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(5))
        .await
        .unwrap();

    let mut ticket = pub_node.invite_ticket();
    ticket.entry = Some(rogue_id);
    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket, Some(book.clone()))
            .await
            .unwrap();

    let mut saw_violation = false;
    let mut recovered_from_pub = false;
    let mut got_valid_gop1 = false;
    let _ = PROTOCOL_VERSION;
    let ok = tokio::time::timeout(Duration::from_secs(8), async {
        while !(saw_violation && recovered_from_pub && got_valid_gop1) {
            match v_ev.recv().await {
                Ok(NodeEvent::SecurityViolation { peer, .. }) if peer == rogue_id => {
                    saw_violation = true;
                }
                Ok(NodeEvent::Connected { parent, .. }) if parent == pub_id => {
                    recovered_from_pub = true;
                }
                Ok(NodeEvent::MediaGroup(g)) if g.header.group_seq == 1 && recovered_from_pub => {
                    got_valid_gop1 = true;
                }
                Ok(_) => {}
                Err(_) => break,
            }
        }
        saw_violation && recovered_from_pub && got_valid_gop1
    })
    .await
    .unwrap_or(false);

    assert!(
        ok,
        "署名改ざん検知後に正規親へフェイルオーバーできること (violation={saw_violation}, recovered={recovered_from_pub}, gop1={got_valid_gop1})"
    );
    assert!(viewer.stats().await.security_violations >= 1);

    viewer.shutdown().await;
    rogue_task.abort();
    let _ = tokio::time::timeout(Duration::from_secs(2), rogue_ep.close()).await;
    pub_node.shutdown().await;
}

#[tokio::test]
async fn subscriber_shutdown_releases_child_and_stays_idle() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    let pub_node = PublisherNode::start(local_config(4), signer, "リーク検証", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    // Relay 可能（accept_task あり）と視聴専用（accept_task なし）の 2 ノードを接続
    let (relay_sub, mut r_ev) =
        SubscriberNode::connect_with_events(local_config(4), ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    let (viewer_sub, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket, Some(book.clone()))
            .await
            .unwrap();

    assert!(wait_connected(&mut r_ev, Duration::from_secs(5)).await);
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(1))
        .await
        .unwrap();
    pub_node
        .publish_group(1, TrackKind::Video, 1, sample_video_objects(2))
        .await
        .unwrap();
    assert!(wait_for_group(&mut r_ev, 2, Duration::from_secs(5)).await);
    assert!(wait_for_group(&mut v_ev, 2, Duration::from_secs(5)).await);

    assert_eq!(pub_node.stats().await.child_count, 2);

    // 1 つ目を明示的 shutdown() → 2 秒以内に child_count が 1 へ減ること
    relay_sub.shutdown().await;
    let mut dropped_to_one = false;
    for _ in 0..40 {
        if pub_node.stats().await.child_count == 1 {
            dropped_to_one = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    assert!(dropped_to_one, "shutdown() 後に親側 child_count が 1 に減ること");

    // 2 つ目を shutdown() せず drop() → Drop でスピンせず安全に停止すること
    drop(viewer_sub);
    tokio::time::sleep(Duration::from_millis(400)).await;
    assert!(pub_node.stats().await.connected);

    pub_node.shutdown().await;
}

#[tokio::test]
async fn publisher_chat_marks_sender_as_channel_id() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    let channel_id = signer.channel_id();

    let pub_node = PublisherNode::start(local_config(4), signer, "配信者チャット検証", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket, Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    pub_node.post_chat("配信者A", "ようこそ").await.unwrap();
    viewer.post_chat("視聴者B", "こんにちは").await.unwrap();

    let mut host_ok = false;
    let mut viewer_ok = false;
    let ok = tokio::time::timeout(Duration::from_secs(5), async {
        while !(host_ok && viewer_ok) {
            match v_ev.recv().await {
                Ok(NodeEvent::Chat(c)) if c.text == "ようこそ" => {
                    assert_eq!(c.sender.as_bytes(), channel_id.as_bytes());
                    assert_eq!(c.sender_name, "配信者A");
                    host_ok = true;
                }
                Ok(NodeEvent::Chat(c)) if c.text == "こんにちは" => {
                    assert_ne!(c.sender.as_bytes(), channel_id.as_bytes());
                    assert_eq!(c.sender_name, "視聴者B");
                    viewer_ok = true;
                }
                Ok(_) => {}
                Err(_) => break,
            }
        }
        host_ok && viewer_ok
    })
    .await
    .unwrap_or(false);
    assert!(ok, "配信者チャットと視聴者チャットが暗号学的に区別できること");

    viewer.shutdown().await;
    pub_node.shutdown().await;
}

#[tokio::test]
async fn chat_rate_limit_drops_spam_without_affecting_host() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    let pub_node = PublisherNode::start(local_config(4), signer, "レート制限テスト", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket, Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // 視聴者から 10 通連続送信 → 5 秒窓の上限 5 通以下に制限されること
    for i in 1..=10 {
        viewer.post_chat("Spammer", format!("spam-{i}")).await.unwrap();
    }
    // 配信者自身の投稿は制限されないこと
    pub_node.post_chat("Host", "host-ok").await.unwrap();

    let mut viewer_count = 0usize;
    let mut got_host = false;
    let deadline = tokio::time::Instant::now() + Duration::from_millis(800);
    while tokio::time::Instant::now() < deadline {
        match tokio::time::timeout(Duration::from_millis(100), v_ev.recv()).await {
            Ok(Ok(NodeEvent::Chat(c))) => {
                if c.text == "host-ok" {
                    got_host = true;
                } else if c.text.starts_with("spam-") {
                    viewer_count += 1;
                }
            }
            Ok(Ok(_)) => {}
            Ok(Err(_)) => break,
            Err(_) => {}
        }
    }

    assert!(viewer_count >= 1 && viewer_count <= 5, "視聴者スパムが 5 通以下に制限されること (actual={viewer_count})");
    assert!(got_host, "配信者自身のチャットはレート制限を受けず到達すること");

    viewer.shutdown().await;
    pub_node.shutdown().await;
}

#[tokio::test]
async fn moderation_ng_words_timeout_and_ban_enforced_at_publisher() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    let pub_node = PublisherNode::start(local_config(4), signer, "モデレーションテスト", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let ticket = pub_node.invite_ticket();

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // 1. NG ワード強制執行（配信者自身は制限外）
    pub_node.set_ng_words(vec!["Forbidden".into()]);
    viewer.post_chat("Viewer", "this is forbidden word").await.unwrap();
    viewer.post_chat("Viewer", "allowed-message").await.unwrap();
    pub_node.post_chat("Host", "host-forbidden-ok").await.unwrap();

    let mut saw_viewer_ng = false;
    let mut saw_viewer_ok = false;
    let mut saw_host_ng = false;
    let deadline = tokio::time::Instant::now() + Duration::from_millis(600);
    while tokio::time::Instant::now() < deadline && !(saw_viewer_ok && saw_host_ng) {
        if let Ok(Ok(NodeEvent::Chat(c))) = tokio::time::timeout(Duration::from_millis(100), v_ev.recv()).await {
            if c.text.contains("forbidden word") { saw_viewer_ng = true; }
            if c.text == "allowed-message" { saw_viewer_ok = true; }
            if c.text == "host-forbidden-ok" { saw_host_ng = true; }
        }
    }
    assert!(!saw_viewer_ng, "視聴者の NG ワード投稿が遮断されること");
    assert!(saw_viewer_ok, "通常投稿は通過すること");
    assert!(saw_host_ng, "配信者自身の投稿は NG ワードでも通過すること");

    // 2. タイムアウト強制執行（1 秒）
    let viewer_id = viewer.peer_id();
    pub_node.timeout_peer(viewer_id, 1).unwrap();
    assert_eq!(pub_node.moderation_snapshot().timeouts.len(), 1);
    viewer.post_chat("Viewer", "during-timeout").await.unwrap();
    tokio::time::sleep(Duration::from_millis(250)).await;
    let mut saw_during_to = false;
    while let Ok(ev) = v_ev.try_recv() {
        if let NodeEvent::Chat(c) = ev {
            if c.text == "during-timeout" { saw_during_to = true; }
        }
    }
    assert!(!saw_during_to, "タイムアウト中の投稿が遮断されること");

    // 期限経過後は再度投稿可能
    tokio::time::sleep(Duration::from_millis(950)).await;
    viewer.post_chat("Viewer", "after-timeout").await.unwrap();
    assert!(wait_for_chat(&mut v_ev, "after-timeout", Duration::from_secs(3)).await.is_some());

    // 3. BAN 即時切断 & 再接続拒否
    pub_node.ban_peer(viewer_id).await.unwrap();
    let mut disconnected = false;
    for _ in 0..40 {
        if pub_node.stats().await.child_count == 0 {
            disconnected = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    assert!(disconnected, "BAN 後に即座に切断されること");
    assert!(pub_node.moderation_snapshot().banned_peers.contains(&viewer_id));

    // 4. Unban 後に再接続・投稿可能
    pub_node.unban_peer(viewer_id);
    assert!(pub_node.moderation_snapshot().banned_peers.is_empty());
    viewer.shutdown().await;

    let (viewer2, mut v2_ev) =
        SubscriberNode::connect_with_events(local_config(0), ticket, Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut v2_ev, Duration::from_secs(5)).await);
    viewer2.post_chat("Viewer2", "reconnected-ok").await.unwrap();
    assert!(wait_for_chat(&mut v2_ev, "reconnected-ok", Duration::from_secs(3)).await.is_some());

    viewer2.shutdown().await;
    pub_node.shutdown().await;
}

#[tokio::test]
async fn multihop_chat_identifies_true_sender_and_ban_does_not_drop_relay() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();

    // 配信者 A（max_children=1） -> 中継リレー B（max_children=2） -> 視聴者 C
    let pub_node = PublisherNode::start(local_config(1), signer, "マルチホップ認証", sample_configs())
        .await
        .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr()).await;
    let mut pub_ev = pub_node.subscribe_events();
    let ticket = pub_node.invite_ticket();

    let (relay_b, mut b_ev) =
        SubscriberNode::connect_with_events(local_config(2), ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut b_ev, Duration::from_secs(5)).await);
    book.insert(relay_b.peer_id(), relay_b.endpoint_addr()).await;

    let mut c_ticket = ticket;
    c_ticket.entry = Some(relay_b.peer_id());
    let (viewer_c, mut c_ev) =
        SubscriberNode::connect_with_events(local_config(0), c_ticket, Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut c_ev, Duration::from_secs(5)).await);

    // 1. C のチャットは中継 B を通っても真の送信者 C の PeerId で配信者に届くこと
    viewer_c.post_chat("孫C", "from-grandchild").await.unwrap();
    let received_by_pub = tokio::time::timeout(Duration::from_secs(3), async {
        loop {
            match pub_ev.recv().await {
                Ok(NodeEvent::Chat(c)) if c.text == "from-grandchild" => return Some(c),
                Ok(_) => continue,
                Err(_) => return None,
            }
        }
    })
    .await
    .ok()
    .flatten()
    .expect("配信者が孫 C のチャットを受信できること");
    assert_eq!(received_by_pub.sender, viewer_c.peer_id());
    assert_ne!(received_by_pub.sender, relay_b.peer_id());

    // 2. C を BAN しても善意の中継 B は切断されず、B の投稿は引き続き通ること
    pub_node.ban_peer(viewer_c.peer_id()).await.unwrap();
    viewer_c.post_chat("孫C", "banned-grandchild-msg").await.unwrap();
    relay_b.post_chat("中継B", "relay-still-alive").await.unwrap();

    let mut saw_banned_c = false;
    let mut saw_relay_b = false;
    let deadline = tokio::time::Instant::now() + Duration::from_millis(800);
    while tokio::time::Instant::now() < deadline && !saw_relay_b {
        if let Ok(Ok(NodeEvent::Chat(c))) = tokio::time::timeout(Duration::from_millis(100), pub_ev.recv()).await {
            if c.text == "banned-grandchild-msg" { saw_banned_c = true; }
            if c.text == "relay-still-alive" && c.sender == relay_b.peer_id() { saw_relay_b = true; }
        }
    }
    assert!(!saw_banned_c, "BAN された孫 C の投稿は遮断されること");
    assert!(saw_relay_b, "善意の中継 B は切断されず投稿できること");
    assert_eq!(pub_node.stats().await.child_count, 1);

    viewer_c.shutdown().await;
    relay_b.shutdown().await;
    pub_node.shutdown().await;
}
