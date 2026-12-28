//! レビュー指摘（映像の分割単位と破棄単位の不整合）の再現・回帰テスト。
//!
//! 以下の 3 ケースで「受信が空でない」「先頭がキーフレーム」「次 GOP キーフレームが届いて復帰」
//! 「同一 GOP 内で欠番のまま後続差分を渡さない」こと、および輻輳時の `dropped_groups` 計上・
//! 16 MiB キャッシュ上限超過時の不完全 GOP 非キャッシュを検証する。

use std::sync::Arc;
use std::time::Duration;

use close_node::{
    AddressBook, CompleteGroup, NodeConfig, NodeEvent, PrivacyMode, PublisherNode, RelaySetting,
    SubscriberNode,
};
use close_protocol::{ChannelSigner, CodecConfig, FLAG_KEYFRAME, MediaObject, TrackKind};
use tokio::sync::broadcast;

fn local_config(max_children: usize, test_object_pacing: Option<Duration>) -> NodeConfig {
    NodeConfig {
        privacy: PrivacyMode::Standard,
        relay: RelaySetting::Disabled,
        max_children,
        group_cache_capacity: 2,
        child_queue_capacity: 8,
        chat_history_capacity: 16,
        max_redirects: 8,
        handshake_timeout: Duration::from_secs(5),
        hint_interval: Duration::from_secs(5),
        test_object_pacing,
        ..NodeConfig::default()
    }
}

fn sample_configs() -> Vec<CodecConfig> {
    vec![CodecConfig {
        track_id: 1,
        kind: TrackKind::Video,
        codec_id: "av01".into(),
        config_version: 1,
        config_bytes: b"av1C-sample".to_vec(),
        width: Some(1280),
        height: Some(720),
        sample_rate: None,
        channels: None,
    }]
}

fn make_keyframe_group(pts_us: i64, payload_len: usize) -> Vec<MediaObject> {
    vec![MediaObject {
        object_seq: 0,
        pts_us,
        dts_us: pts_us,
        flags: FLAG_KEYFRAME,
        payload: vec![0xAA; payload_len],
    }]
}

fn make_delta_group(frame_count: usize, base_pts_us: i64, payload_len: usize) -> Vec<MediaObject> {
    (0..frame_count)
        .map(|i| MediaObject {
            object_seq: i as u32,
            pts_us: base_pts_us + (i as i64) * 33_333,
            dts_us: base_pts_us + (i as i64) * 33_333,
            flags: 0,
            payload: vec![0x55; payload_len],
        })
        .collect()
}

/// 直前 Group の次に「非キーフレーム先頭」の Group が来たのに `group_seq` が連番でない場合、
/// 同一 GOP 内のチャンク欠損（破損した差分フレーム列が渡された証拠）として返す。
fn find_broken_gop_gap(groups: &[Arc<CompleteGroup>]) -> Option<(u64, u64)> {
    for pair in groups.windows(2) {
        let prev = &pair[0];
        let curr = &pair[1];
        let curr_is_kf = curr.objects.first().is_some_and(|o| o.is_keyframe());
        if !curr_is_kf && curr.header.group_seq != prev.header.group_seq + 1 {
            return Some((prev.header.group_seq, curr.header.group_seq));
        }
    }
    None
}

fn is_keyframe_start(group: &CompleteGroup) -> bool {
    group.objects.first().is_some_and(|o| o.is_keyframe())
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

async fn collect_video_until(
    rx: &mut broadcast::Receiver<NodeEvent>,
    target_seq: u64,
    timeout: Duration,
) -> Vec<Arc<CompleteGroup>> {
    let mut received = Vec::new();
    let _ = tokio::time::timeout(timeout, async {
        loop {
            match rx.recv().await {
                Ok(NodeEvent::MediaGroup(g)) if g.header.kind == TrackKind::Video => {
                    let seq = g.header.group_seq;
                    received.push(g);
                    if seq >= target_seq {
                        break;
                    }
                }
                Ok(_) => continue,
                Err(broadcast::error::RecvError::Lagged(n)) => {
                    panic!("events_tx lagged by {n}");
                }
                Err(broadcast::error::RecvError::Closed) => break,
            }
        }
    })
    .await;
    received
}

#[tokio::test]
async fn repro_late_join_30fps_8s_gop_delivers_broken_gop_with_missing_chunks() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    let pub_node = PublisherNode::start(
        local_config(4, None),
        signer,
        "途中参加8秒GOP再現",
        sample_configs(),
    )
    .await
    .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr())
        .await;
    let ticket = pub_node.invite_ticket();

    // 30fps・キーフレーム間隔 8 秒（240 フレーム）を LiveGroupAssembler 相当で分割：
    // #1 = KF 1 フレーム、#2..#60 = 差分 4 フレームずつ、#61 = 差分 3 フレーム（計 61 チャンク、16 MiB 未満）
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(0, 1024))
        .await
        .unwrap();
    for seq in 2..=50u64 {
        let base_pts = ((seq - 1) as i64) * 4 * 33_333;
        pub_node
            .publish_group(1, TrackKind::Video, 1, make_delta_group(4, base_pts, 256))
            .await
            .unwrap();
    }

    // GOP の途中（#50 送出後）で Viewer が途中参加
    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0, None), ticket, Some(book))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // 同一 GOP の残りチャンク #51..#61 を送出
    for seq in 51..=61u64 {
        let frames = if seq == 61 { 3 } else { 4 };
        let base_pts = ((seq - 1) as i64) * 4 * 33_333;
        pub_node
            .publish_group(1, TrackKind::Video, 1, make_delta_group(frames, base_pts, 256))
            .await
            .unwrap();
        tokio::time::sleep(Duration::from_millis(5)).await;
    }
    // Debug ビルドで 61 本の UniStream 送信＆署名検証が完了する時間を確保してから次 GOP #62 を送る。
    tokio::time::sleep(Duration::from_millis(1500)).await;
    // 次 GOP の先頭キーフレーム #62 を送出
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(8_000_000, 1024))
        .await
        .unwrap();

    let received = collect_video_until(&mut v_ev, 62, Duration::from_secs(5)).await;
    let stats = pub_node.stats().await;
    let seqs: Vec<u64> = received.iter().map(|g| g.header.group_seq).collect();
    let gap = find_broken_gop_gap(&received);
    eprintln!(
        "[repro_late_join] pub_dropped={}, pub_reset={}, received_count={}, first={:?}, last={:?}, gap={:?}",
        stats.groups_dropped_backpressure,
        stats.groups_reset_expired,
        seqs.len(),
        seqs.first(),
        seqs.last(),
        gap
    );

    viewer.shutdown().await;
    pub_node.shutdown().await;

    assert!(!received.is_empty(), "受信が空ではないこと");
    assert!(
        is_keyframe_start(&received[0]),
        "先頭 Group はキーフレームであること (actual first_seq={})",
        received[0].header.group_seq
    );
    assert!(
        seqs.contains(&62),
        "次 GOP のキーフレーム #62 が届いて復帰していること"
    );
    assert!(
        gap.is_none(),
        "同一 GOP 内でチャンク欠損のまま後続差分フレームが受信されました: {gap:?}"
    );
    assert_eq!(
        seqs,
        (1..=62u64).collect::<Vec<_>>(),
        "16 MiB 未満の 8 秒 GOP は途中欠けなく #1..#62 が連続で届くこと"
    );
}

#[tokio::test]
async fn repro_congested_sender_drops_mid_gop_chunks_and_continues_broken_deltas() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    // 1 オブジェクト 8ms ペーシング＋1 チャンク 512 KiB × 80 チャンク（約 40 MiB > pending 上限 32 MiB）
    let pub_node = PublisherNode::start(
        local_config(4, Some(Duration::from_millis(8))),
        signer,
        "輻輳時GOP欠損再現",
        sample_configs(),
    )
    .await
    .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr())
        .await;
    let ticket = pub_node.invite_ticket();

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0, None), ticket, Some(book))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // #1(KF) + #2..#81(各 2 オブジェクト × 256 KiB = 512 KiB、計 40 MiB 強) を連続投入
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(0, 256 * 1024))
        .await
        .unwrap();
    tokio::time::sleep(Duration::from_millis(5)).await;
    for seq in 2..=81u64 {
        let base_pts = ((seq - 1) as i64) * 2 * 33_333;
        pub_node
            .publish_group(
                1,
                TrackKind::Video,
                1,
                make_delta_group(2, base_pts, 256 * 1024),
            )
            .await
            .unwrap();
    }
    // 送信キュー溢れ・破棄を確定させた後、同一 GOP の差分ではなく次 GOP のキーフレーム #82 を送出
    tokio::time::sleep(Duration::from_millis(800)).await;
    pub_node
        .publish_group(
            1,
            TrackKind::Video,
            1,
            make_keyframe_group(8_000_000, 256 * 1024),
        )
        .await
        .unwrap();

    let received = collect_video_until(&mut v_ev, 82, Duration::from_secs(15)).await;
    let stats = pub_node.stats().await;
    let seqs: Vec<u64> = received.iter().map(|g| g.header.group_seq).collect();
    let gap = find_broken_gop_gap(&received);
    eprintln!(
        "[repro_congested] pub_dropped={}, pub_reset={}, received_count={}, first={:?}, last={:?}, gap={:?}",
        stats.groups_dropped_backpressure,
        stats.groups_reset_expired,
        seqs.len(),
        seqs.first(),
        seqs.last(),
        gap
    );

    viewer.shutdown().await;
    pub_node.shutdown().await;

    assert!(!received.is_empty(), "受信が空ではないこと");
    assert!(
        is_keyframe_start(&received[0]),
        "先頭 Group はキーフレームであること (actual first_seq={})",
        received[0].header.group_seq
    );
    assert!(
        seqs.contains(&82),
        "次 GOP のキーフレーム #82 が届いて復帰していること"
    );
    assert!(
        stats.groups_dropped_backpressure > 0,
        "輻輳による破棄が dropped_groups に計上されていること (actual={})",
        stats.groups_dropped_backpressure
    );
    assert!(
        gap.is_none(),
        "輻輳時に同一 GOP の中盤チャンクが欠落したまま後続差分フレームが受信されました: {gap:?}"
    );
}

#[tokio::test]
async fn repro_late_join_gop_exceeding_16mib_cache_limit() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    let pub_node = PublisherNode::start(
        local_config(4, None),
        signer,
        "16MiBキャッシュ上限テスト",
        sample_configs(),
    )
    .await
    .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr())
        .await;
    let ticket = pub_node.invite_ticket();

    // 1 チャンク 1 MiB × 20 チャンク = 20 MiB（> 16 MiB キャッシュ上限）
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(0, 1024 * 1024))
        .await
        .unwrap();
    for seq in 2..=20u64 {
        let base_pts = ((seq - 1) as i64) * 33_333;
        pub_node
            .publish_group(1, TrackKind::Video, 1, make_delta_group(1, base_pts, 1024 * 1024))
            .await
            .unwrap();
    }

    // 16 MiB を超えた GOP の途中で Viewer が途中参加
    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0, None), ticket, Some(book))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // 同一 GOP の差分 #21 を送出（不完全な GOP 1 なので破棄されるべき）
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_delta_group(1, 20 * 33_333, 1024 * 1024))
        .await
        .unwrap();
    tokio::time::sleep(Duration::from_millis(200)).await;
    // 次 GOP のキーフレーム #22 を送出（ここから開始すべき）
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(8_000_000, 1024 * 1024))
        .await
        .unwrap();

    let received = collect_video_until(&mut v_ev, 22, Duration::from_secs(10)).await;
    let seqs: Vec<u64> = received.iter().map(|g| g.header.group_seq).collect();
    let gap = find_broken_gop_gap(&received);
    eprintln!(
        "[repro_cache_16mib] received_count={}, first={:?}, last={:?}, gap={:?}",
        seqs.len(),
        seqs.first(),
        seqs.last(),
        gap
    );

    viewer.shutdown().await;
    pub_node.shutdown().await;

    assert!(!received.is_empty(), "受信が空ではないこと");
    assert!(
        is_keyframe_start(&received[0]),
        "先頭 Group はキーフレームであること (actual first_seq={})",
        received[0].header.group_seq
    );
    assert!(
        seqs.contains(&22),
        "次 GOP のキーフレーム #22 が届いて復帰していること"
    );
    assert_eq!(
        received[0].header.group_seq, 22,
        "16 MiB キャッシュ上限を超えた不完全 GOP 1 はキャッシュ配信されず、次キーフレーム #22 から開始すること (actual seqs={seqs:?})"
    );
    assert!(
        gap.is_none(),
        "同一 GOP 内でチャンク欠損のまま後続差分フレームが受信されました: {gap:?}"
    );
}

#[tokio::test]
async fn late_join_8s_134_chunks_uses_single_stream_per_gop_and_delivers_all() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    let pub_node = PublisherNode::start(
        local_config(4, None),
        signer,
        "134チャンク単一ストリーム検証",
        sample_configs(),
    )
    .await
    .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr())
        .await;
    let ticket = pub_node.invite_ticket();

    // 8 秒 GOP を 60ms 分割した 134 チャンク（#1 = KF、#2..#100 途中参加前に投入）
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(0, 1024))
        .await
        .unwrap();
    for seq in 2..=100u64 {
        let base_pts = ((seq - 1) as i64) * 2 * 33_333;
        pub_node
            .publish_group(1, TrackKind::Video, 1, make_delta_group(2, base_pts, 256))
            .await
            .unwrap();
    }

    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0, None), ticket, Some(book))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // 同一 GOP のライブ分 #101..#134 を送出
    for seq in 101..=134u64 {
        let base_pts = ((seq - 1) as i64) * 2 * 33_333;
        pub_node
            .publish_group(1, TrackKind::Video, 1, make_delta_group(2, base_pts, 256))
            .await
            .unwrap();
    }
    // GOP 1 の全 134 チャンクが受信側へ届いたことを確認してから次 GOP のキーフレーム #135 を送る
    // （未送出中に #135 を送ると最新 GOP 優先で GOP 1 が意図通り即 RESET されるため）。
    let mut received = collect_video_until(&mut v_ev, 134, Duration::from_secs(10)).await;
    // 次 GOP の先頭キーフレーム #135 を送出
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(8_000_000, 1024))
        .await
        .unwrap();

    received.extend(collect_video_until(&mut v_ev, 135, Duration::from_secs(5)).await);
    let stats = pub_node.stats().await;
    let seqs: Vec<u64> = received.iter().map(|g| g.header.group_seq).collect();
    let gap = find_broken_gop_gap(&received);
    eprintln!(
        "[single_stream_134] gop_streams={}, pub_dropped={}, pub_reset={}, received_count={}, first={:?}, last={:?}, gap={:?}",
        stats.video_gop_streams_opened,
        stats.groups_dropped_backpressure,
        stats.groups_reset_expired,
        seqs.len(),
        seqs.first(),
        seqs.last(),
        gap
    );

    viewer.shutdown().await;
    pub_node.shutdown().await;

    assert_eq!(
        seqs,
        (1..=135u64).collect::<Vec<_>>(),
        "134 チャンク GOP の途中参加でも全チャンク #1..#135 が欠落・誤破棄なく連続到達すること"
    );
    assert!(
        gap.is_none(),
        "同一 GOP 内でチャンク欠損のまま後続差分が渡されています: {gap:?}"
    );
    assert_eq!(
        stats.video_gop_streams_opened, 2,
        "135 チャンク送出でもオープンされた Video GOP ストリームは GOP 2 本分のみであること"
    );
}

#[tokio::test]
async fn three_hop_relay_streams_single_gop_per_quic_stream() {
    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    let pub_node = PublisherNode::start(
        local_config(4, None),
        signer,
        "3ホップ単一GOPストリーム検証",
        sample_configs(),
    )
    .await
    .unwrap();
    book.insert(pub_node.peer_id(), pub_node.endpoint_addr())
        .await;
    let pub_ticket = pub_node.invite_ticket();

    let (relay, mut r_ev) =
        SubscriberNode::connect_with_events(local_config(4, None), pub_ticket.clone(), Some(book.clone()))
            .await
            .unwrap();
    assert!(wait_connected(&mut r_ev, Duration::from_secs(5)).await);
    book.insert(relay.peer_id(), relay.endpoint_addr()).await;

    // GOP 1 の途中（#1..#45）までを先に配信（Relay がキャッシュ）
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(0, 1024))
        .await
        .unwrap();
    for seq in 2..=45u64 {
        let base_pts = ((seq - 1) as i64) * 2 * 33_333;
        pub_node
            .publish_group(1, TrackKind::Video, 1, make_delta_group(2, base_pts, 256))
            .await
            .unwrap();
    }
    // Relay が #45 まで受信し終えるのを少し待つ
    let _ = collect_video_until(&mut r_ev, 45, Duration::from_secs(5)).await;

    let mut relay_ticket = pub_ticket;
    relay_ticket.entry = Some(relay.peer_id());
    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0, None), relay_ticket, Some(book))
            .await
            .unwrap();
    assert!(wait_connected(&mut v_ev, Duration::from_secs(5)).await);

    // 同一 GOP の残り #46..#70 を配信し、Viewer 到達後に次 GOP #71(KF) を送出
    for seq in 46..=70u64 {
        let base_pts = ((seq - 1) as i64) * 2 * 33_333;
        pub_node
            .publish_group(1, TrackKind::Video, 1, make_delta_group(2, base_pts, 256))
            .await
            .unwrap();
    }
    let mut received = collect_video_until(&mut v_ev, 70, Duration::from_secs(10)).await;
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(8_000_000, 1024))
        .await
        .unwrap();

    received.extend(collect_video_until(&mut v_ev, 71, Duration::from_secs(5)).await);
    let pub_stats = pub_node.stats().await;
    let relay_stats = relay.stats().await;
    let seqs: Vec<u64> = received.iter().map(|g| g.header.group_seq).collect();
    eprintln!(
        "[three_hop_single_gop] pub_streams={}, relay_streams={}, received_count={}, first={:?}, last={:?}",
        pub_stats.video_gop_streams_opened,
        relay_stats.video_gop_streams_opened,
        seqs.len(),
        seqs.first(),
        seqs.last()
    );

    viewer.shutdown().await;
    relay.shutdown().await;
    pub_node.shutdown().await;

    assert_eq!(seqs, (1..=71u64).collect::<Vec<_>>());
    assert_eq!(pub_stats.video_gop_streams_opened, 2);
    assert_eq!(relay_stats.video_gop_streams_opened, 2);
}

#[tokio::test]
async fn tampered_gop_stream_gap_triggers_security_violation_and_failover() {
    use close_node::{bind_endpoint, endpoint_id_to_peer_id, now_unix_us, wire};
    use close_protocol::{
        ControlMessage, FrameKind, GroupDigestHasher, GroupHeader, MAX_CONTROL_FRAME_BYTES,
        MAX_OBJECT_BYTES, PeerHint, UNI_STREAM_VIDEO_GOP,
    };

    let book = AddressBook::new();
    let signer = ChannelSigner::generate();
    let channel_id = signer.channel_id();

    let pub_node = PublisherNode::start(
        local_config(4, None),
        signer.clone(),
        "正規配信（間引き攻撃検証）",
        sample_configs(),
    )
    .await
    .unwrap();
    let pub_id = pub_node.peer_id();
    book.insert(pub_id, pub_node.endpoint_addr()).await;
    pub_node
        .publish_group(1, TrackKind::Video, 1, make_keyframe_group(0, 512))
        .await
        .unwrap();

    // 正規署名の #1(KF) と #3(delta) を用意し、#2 を間引いた攻撃用ストリームを作る。
    let make_signed = |seq: u64, kf: bool| {
        let header = GroupHeader {
            channel_id,
            track_id: 1,
            kind: TrackKind::Video,
            group_seq: seq,
            config_version: 1,
            created_at_us: now_unix_us(),
        };
        let obj = MediaObject {
            object_seq: 0,
            pts_us: (seq as i64) * 33_333,
            dts_us: (seq as i64) * 33_333,
            flags: if kf { FLAG_KEYFRAME } else { 0 },
            payload: vec![if kf { 0xAA } else { 0x55 }; 256],
        };
        let mut hasher = GroupDigestHasher::new(&header);
        hasher.update_object(&obj);
        let (count, digest) = hasher.finalize();
        let trailer = signer.sign_group_trailer(&header, count, digest);
        (header, obj, trailer)
    };
    let (h1, o1, t1) = make_signed(1, true);
    let (h3, o3, t3) = make_signed(3, false);

    let rogue_ep = bind_endpoint(&local_config(4, None)).await.unwrap();
    let rogue_id = endpoint_id_to_peer_id(rogue_ep.id());
    book.insert(rogue_id, rogue_ep.addr()).await;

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
                title: "間引き偽装中継".into(),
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

        if let Ok(mut send) = conn.open_uni().await {
            let _ = send.write_all(&[UNI_STREAM_VIDEO_GOP]).await;
            let _ = wire::write_frame(&mut send, FrameKind::GroupHeader, &h1, MAX_CONTROL_FRAME_BYTES).await;
            let _ = wire::write_frame(&mut send, FrameKind::MediaObject, &o1, MAX_OBJECT_BYTES).await;
            let _ = wire::write_frame(&mut send, FrameKind::GroupTrailer, &t1, MAX_CONTROL_FRAME_BYTES).await;
            // #2 を間引いて #3(有効署名付き) を送出
            let _ = wire::write_frame(&mut send, FrameKind::GroupHeader, &h3, MAX_CONTROL_FRAME_BYTES).await;
            let _ = wire::write_frame(&mut send, FrameKind::MediaObject, &o3, MAX_OBJECT_BYTES).await;
            let _ = wire::write_frame(&mut send, FrameKind::GroupTrailer, &t3, MAX_CONTROL_FRAME_BYTES).await;
            let _ = send.finish();
        }
        let _ = tokio::time::timeout(Duration::from_secs(3), conn.closed()).await;
    });

    let mut ticket = pub_node.invite_ticket();
    ticket.entry = Some(rogue_id);
    let (viewer, mut v_ev) =
        SubscriberNode::connect_with_events(local_config(0, None), ticket, Some(book))
            .await
            .unwrap();

    let mut saw_violation = false;
    let mut saw_seq3 = false;
    let mut recovered_from_pub = false;
    let mut got_valid_gop1_from_pub = false;
    let ok = tokio::time::timeout(Duration::from_secs(8), async {
        while !(saw_violation && recovered_from_pub && got_valid_gop1_from_pub) {
            match v_ev.recv().await {
                Ok(NodeEvent::SecurityViolation { peer, .. }) if peer == rogue_id => {
                    saw_violation = true;
                }
                Ok(NodeEvent::Connected { parent, .. }) if parent == pub_id => {
                    recovered_from_pub = true;
                }
                Ok(NodeEvent::MediaGroup(g)) => {
                    if g.header.group_seq == 3 {
                        saw_seq3 = true;
                    }
                    if g.header.group_seq == 1 && recovered_from_pub {
                        got_valid_gop1_from_pub = true;
                    }
                }
                Ok(_) => {}
                Err(_) => break,
            }
        }
        saw_violation && recovered_from_pub && got_valid_gop1_from_pub
    })
    .await
    .unwrap_or(false);

    viewer.shutdown().await;
    rogue_task.abort();
    let _ = tokio::time::timeout(Duration::from_secs(2), rogue_ep.close()).await;
    pub_node.shutdown().await;

    assert!(
        !saw_seq3,
        "間引かれた後の破損差分 #3 はデコーダへ絶対に渡されないこと"
    );
    assert!(
        ok,
        "GOP ストリーム内の連番間引きをセキュリティ違反として検知し正規親へフェイルオーバーできること (violation={saw_violation}, recovered={recovered_from_pub}, gop1={got_valid_gop1_from_pub})"
    );
}
