//! 視聴・中継ノード（Subscriber / Relay）。
//!
//! - `max_children == 0`: 視聴専用（Viewer）
//! - `max_children > 0`: 中継兼視聴（Relay）
//!
//! `Redirect` の自動追従、Group/Chat の Ed25519 署名検証、
//! 署名異常時の即切断・フェイルオーバー、`PeerHints` を用いたバックアップ親への自動切替を担う。

use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::time::{Duration, Instant};

use anyhow::{Context, Result, anyhow};
use close_protocol::{
    ChannelId, CodecConfig, ControlMessage, ERR_GROUP_EXPIRED, ERR_INVALID_SIGNATURE,
    ERR_NORMAL_CLOSE, InviteTicket, MAX_ANCESTOR_HOPS, MAX_CHAT_TEXT_BYTES,
    MAX_CODEC_CONFIG_BYTES, MAX_PEER_HINTS, MAX_SENDER_NAME_BYTES, MAX_TITLE_BYTES,
    PRIORITY_CONTROL, PROTOCOL_VERSION, PeerHint, PeerId, PeerSigner, UNI_STREAM_CHAT_BROADCAST,
    UNI_STREAM_MEDIA_GROUP, UNI_STREAM_VIDEO_GOP, verify_chat_post,
};
use iroh::endpoint::VarInt;
use iroh::{Endpoint, EndpointAddr};
use tokio::sync::{OwnedSemaphorePermit, RwLock, Semaphore, broadcast, mpsc};
use tokio::task::JoinHandle;
use tracing::{debug, info};

use crate::config::{NodeConfig, PrivacyMode, RelaySetting};
use crate::endpoint::{
    bind_endpoint_with_signer, endpoint_has_advertised_ip_addrs, endpoint_id_to_peer_id,
    peer_id_to_endpoint_id, summarize_connection_paths,
};
use crate::model::{AddressBook, ConnectionPathSummary, NodeEvent, NodeStats, now_unix_us};
use crate::publisher::{ChatRateLimiter, is_chat_post_timestamp_valid};
use crate::wire::{
    AbortOnDrop, ChildRegistry, RecvGopChunkOutcome, RecvGroupOutcome, read_control,
    recv_and_verify_chat, recv_and_verify_group_with_latest, recv_video_gop_chunk,
    spawn_child_writer, write_control,
};

/// `SubscriberNode` の構築用エントリポイント。
pub struct SubscriberNode;

impl SubscriberNode {
    /// 招待チケットでチャンネルへ接続する。
    ///
    /// `address_book` は主にローカルテスト用（`RelaySetting::Disabled`）の任意の名前解決表。
    /// 通常の `iroh` ネットワーク利用時は `None` を渡す。
    pub async fn connect(
        config: NodeConfig,
        ticket: InviteTicket,
        address_book: Option<AddressBook>,
    ) -> Result<SubscriberHandle> {
        let (handle, _events) = Self::connect_with_events(config, ticket, address_book).await?;
        Ok(handle)
    }

    /// イベント購読 Receiver を接続開始前に確保しつつチャンネルへ接続する。
    ///
    /// 高速な接続完了時の `Redirected` / `Connected` / 初期キャッシュイベントの取り逃しを防ぐ。
    pub async fn connect_with_events(
        config: NodeConfig,
        ticket: InviteTicket,
        address_book: Option<AddressBook>,
    ) -> Result<(SubscriberHandle, broadcast::Receiver<NodeEvent>)> {
        let config = resolve_subscriber_config(config, &ticket);
        let (endpoint, peer_signer) = bind_endpoint_with_signer(&config).await?;
        let my_peer_id = endpoint_id_to_peer_id(endpoint.id());
        let channel_id = ticket.channel_id;
        let initial_entry = ticket.initial_entry();
        let ticket_relay_url = ticket.relay_url.clone();

        let children = ChildRegistry::with_video_cache_bytes(
            config.max_children,
            config.child_queue_capacity,
            config.group_cache_capacity,
            config.chat_history_capacity,
            config.video_cache_max_bytes,
        );

        let (events_tx, initial_events_rx) = broadcast::channel(256);
        let (chat_out_tx, chat_out_rx) = mpsc::channel::<ControlMessage>(128);
        let (shutdown_tx, shutdown_rx) = tokio::sync::watch::channel(false);

        let state = Arc::new(SubscriberState {
            channel_id,
            my_peer_id,
            peer_signer,
            config: config.clone(),
            ticket_relay_url,
            children: children.clone(),
            address_book,
            title: Arc::new(RwLock::new(ticket.title.clone().unwrap_or_default())),
            configs: Arc::new(RwLock::new(Vec::new())),
            connected: Arc::new(AtomicBool::new(false)),
            current_depth: Arc::new(RwLock::new(None)),
            current_parent: Arc::new(RwLock::new(None)),
            active_conn: Arc::new(RwLock::new(None)),
            upstream_path: Arc::new(RwLock::new(None)),
            groups_received: Arc::new(AtomicU64::new(0)),
            groups_skipped_expired: Arc::new(AtomicU64::new(0)),
            chats_delivered: Arc::new(AtomicU64::new(0)),
            security_violations: Arc::new(AtomicU64::new(0)),
            seen_chat_seqs: Arc::new(RwLock::new(BoundedSeqSet::new(4096))),
            latest_keyframe_seq: Arc::new(RwLock::new(HashMap::new())),
            hints: Arc::new(RwLock::new(HashMap::new())),
            banned_peers: Arc::new(RwLock::new(HashSet::new())),
            relay_rate_limiter: std::sync::Mutex::new(ChatRateLimiter::new()),
            events_tx: events_tx.clone(),
            chat_out_tx,
        });

        let mut tasks = Vec::new();

        // リレー可能ノード（max_children > 0）なら下流受け入れループを起動する（同時ハンドシェイク上限付き）。
        if config.max_children > 0 {
            const MAX_CONCURRENT_HANDSHAKES: usize = 32;
            let accept_endpoint = endpoint.clone();
            let accept_state = state.clone();
            let mut accept_shutdown = shutdown_rx.clone();
            let handshake_sem = Arc::new(Semaphore::new(MAX_CONCURRENT_HANDSHAKES));
            let accept_task = tokio::spawn(async move {
                loop {
                    tokio::select! {
                        biased;
                        res = accept_shutdown.changed() => {
                            if res.is_err() || *accept_shutdown.borrow() {
                                break;
                            }
                        }
                        incoming = accept_endpoint.accept() => {
                            let Some(incoming) = incoming else {
                                break;
                            };
                            let Ok(permit) = handshake_sem.clone().try_acquire_owned() else {
                                debug!("Relay 同時ハンドシェイク上限のため接続を拒否しました");
                                continue;
                            };
                            let st = accept_state.clone();
                            tokio::spawn(async move {
                                if let Err(e) = handle_relay_downstream(incoming, st, permit).await {
                                    debug!("Relay 下流セッション終了: {e}");
                                }
                            });
                        }
                    }
                }
            });
            tasks.push(accept_task);
        }

        // 上流接続・Redirect 追従・フェイルオーバーループ
        let up_endpoint = endpoint.clone();
        let up_state = state.clone();
        let up_shutdown = shutdown_rx.clone();
        let up_task = tokio::spawn(async move {
            run_upstream_loop(up_endpoint, up_state, initial_entry, chat_out_rx, up_shutdown).await;
        });
        tasks.push(up_task);

        info!(
            channel = %channel_id.short(),
            peer = %my_peer_id.short(),
            max_children = config.max_children,
            privacy = ?config.privacy,
            "SubscriberNode を起動しました"
        );

        Ok((
            SubscriberHandle {
                endpoint,
                state,
                shutdown_tx,
                tasks,
            },
            initial_events_rx,
        ))
    }
}

struct SubscriberState {
    channel_id: ChannelId,
    my_peer_id: PeerId,
    peer_signer: PeerSigner,
    config: NodeConfig,
    ticket_relay_url: Option<String>,
    children: ChildRegistry,
    address_book: Option<AddressBook>,
    title: Arc<RwLock<String>>,
    configs: Arc<RwLock<Vec<CodecConfig>>>,
    connected: Arc<AtomicBool>,
    current_depth: Arc<RwLock<Option<u16>>>,
    current_parent: Arc<RwLock<Option<PeerHint>>>,
    active_conn: Arc<RwLock<Option<iroh::endpoint::Connection>>>,
    upstream_path: Arc<RwLock<Option<ConnectionPathSummary>>>,
    groups_received: Arc<AtomicU64>,
    groups_skipped_expired: Arc<AtomicU64>,
    chats_delivered: Arc<AtomicU64>,
    security_violations: Arc<AtomicU64>,
    seen_chat_seqs: Arc<RwLock<BoundedSeqSet>>,
    latest_keyframe_seq: Arc<RwLock<HashMap<u16, u64>>>,
    hints: Arc<RwLock<HashMap<PeerId, PeerHint>>>,
    banned_peers: Arc<RwLock<HashSet<PeerId>>>,
    relay_rate_limiter: std::sync::Mutex<ChatRateLimiter>,
    events_tx: broadcast::Sender<NodeEvent>,
    chat_out_tx: mpsc::Sender<ControlMessage>,
}

const MAX_STORED_HINTS: usize = 64;
const MAX_TRACKS: usize = 16;

/// 直近 `capacity` 件のみを保持する有界重複排除セット（長時間配信でのメモリ肥大化防止）。
struct BoundedSeqSet {
    set: HashSet<u64>,
    order: VecDeque<u64>,
    capacity: usize,
}

impl BoundedSeqSet {
    fn new(capacity: usize) -> Self {
        Self {
            set: HashSet::new(),
            order: VecDeque::new(),
            capacity: capacity.max(1),
        }
    }

    fn insert(&mut self, seq: u64) -> bool {
        if !self.set.insert(seq) {
            return false;
        }
        self.order.push_back(seq);
        while self.order.len() > self.capacity {
            if let Some(old) = self.order.pop_front() {
                self.set.remove(&old);
            }
        }
        true
    }
}

fn validate_configs(configs: &[CodecConfig]) -> Result<(), String> {
    if configs.len() > MAX_TRACKS {
        return Err(format!("CodecConfig のトラック数が上限 ({MAX_TRACKS}) を超過しています"));
    }
    for cfg in configs {
        if cfg.config_bytes.len() > MAX_CODEC_CONFIG_BYTES {
            return Err(format!(
                "CodecConfig.config_bytes が上限 ({MAX_CODEC_CONFIG_BYTES} bytes) を超過しています"
            ));
        }
    }
    Ok(())
}

/// 起動済み視聴／中継ノードの操作ハンドル。
pub struct SubscriberHandle {
    endpoint: Endpoint,
    state: Arc<SubscriberState>,
    shutdown_tx: tokio::sync::watch::Sender<bool>,
    tasks: Vec<JoinHandle<()>>,
}

impl SubscriberHandle {
    /// チャンネル ID を返す。
    pub fn channel_id(&self) -> ChannelId {
        self.state.channel_id
    }

    /// 自身の `PeerId` を返す。
    pub fn peer_id(&self) -> PeerId {
        self.state.my_peer_id
    }

    /// `iroh` の `EndpointAddr` を返す。
    pub fn endpoint_addr(&self) -> EndpointAddr {
        self.endpoint.addr()
    }

    /// 広告アドレスに IP アドレスが含まれているかどうかを返す。
    pub fn has_advertised_ip_addrs(&self) -> bool {
        endpoint_has_advertised_ip_addrs(&self.endpoint)
    }

    /// 現在の上流接続のプライバシー安全な経路サマリを返す（生 IP 非含有）。
    pub async fn upstream_path(&self) -> Option<ConnectionPathSummary> {
        self.state.upstream_path.read().await.clone()
    }

    /// 接続中の各子ピアのプライバシー安全な経路サマリを返す（生 IP 非含有）。
    pub async fn child_paths(&self) -> Vec<(PeerId, ConnectionPathSummary)> {
        self.state.children.child_paths().await
    }

    /// イベント購読用 Receiver を返す。
    pub fn subscribe_events(&self) -> broadcast::Receiver<NodeEvent> {
        self.state.events_tx.subscribe()
    }

    /// 上流経由で配信者へチャットを投稿する（自身の `PeerId` 秘密鍵で署名付与）。
    pub async fn post_chat(
        &self,
        sender_name: impl Into<String>,
        text: impl Into<String>,
    ) -> Result<()> {
        let sender_name = sender_name.into();
        let text = text.into();
        let timestamp_us = now_unix_us();
        let signature = self.state.peer_signer.sign_chat_post(
            self.state.channel_id,
            &sender_name,
            &text,
            timestamp_us,
        );
        let msg = ControlMessage::ChatPost {
            sender: self.state.my_peer_id,
            sender_name,
            text,
            timestamp_us,
            signature,
        };
        self.state
            .chat_out_tx
            .send(msg)
            .await
            .map_err(|_| anyhow!("チャット送信チャネルが閉じられています"))
    }

    /// 現在の統計スナップショットを返す。
    pub async fn stats(&self) -> NodeStats {
        NodeStats {
            connected: self.state.connected.load(Ordering::Relaxed),
            depth: *self.state.current_depth.read().await,
            child_count: self.state.children.child_count().await,
            groups_published_or_received: self.state.groups_received.load(Ordering::Relaxed),
            groups_dropped_backpressure: self.state.children.dropped_groups(),
            groups_reset_expired: self.state.children.reset_expired_groups(),
            groups_skipped_expired: self.state.groups_skipped_expired.load(Ordering::Relaxed),
            video_gop_streams_opened: self.state.children.video_gop_streams_opened(),
            chats_delivered: self.state.chats_delivered.load(Ordering::Relaxed),
            security_violations: self.state.security_violations.load(Ordering::Relaxed),
            upstream_path: self.state.upstream_path.read().await.clone(),
        }
    }

    /// 有限時間でノードを停止・クリーンアップする。
    pub async fn shutdown(mut self) {
        let _ = self.shutdown_tx.send(true);
        if let Some(conn) = self.state.active_conn.write().await.take() {
            conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"shutdown");
        }
        self.state.children.clear_and_close(b"shutdown").await;
        for mut task in self.tasks.drain(..) {
            if tokio::time::timeout(Duration::from_millis(500), &mut task)
                .await
                .is_err()
            {
                task.abort();
            }
        }
        let _ = tokio::time::timeout(Duration::from_secs(2), self.endpoint.close()).await;
    }
}

impl Drop for SubscriberHandle {
    fn drop(&mut self) {
        let _ = self.shutdown_tx.send(true);
        for task in &self.tasks {
            task.abort();
        }
    }
}

fn resolve_subscriber_config(mut config: NodeConfig, ticket: &InviteTicket) -> NodeConfig {
    if config.relay == RelaySetting::DefaultN0 {
        if let Some(url) = ticket.relay_url.as_ref().filter(|s| !s.trim().is_empty()) {
            config.relay = RelaySetting::Custom(url.clone());
        }
    }
    config
}

fn build_peer_endpoint_addr(
    peer_id: PeerId,
    hint_relay_url: Option<&str>,
    ticket_relay_url: Option<&str>,
    config_relay_url: Option<&str>,
) -> Result<EndpointAddr> {
    let endpoint_id = peer_id_to_endpoint_id(peer_id)?;
    let mut addr = EndpointAddr::from(endpoint_id);
    if let Some(raw) = hint_relay_url.or(ticket_relay_url).or(config_relay_url) {
        if let Ok(parsed) = url::Url::parse(raw.trim()) {
            addr = addr.with_relay_url(iroh::RelayUrl::from(parsed));
        }
    }
    Ok(addr)
}

async fn resolve_addr(state: &SubscriberState, peer_id: PeerId) -> Result<EndpointAddr> {
    if let Some(book) = &state.address_book {
        if let Some(addr) = book.get(peer_id).await {
            return Ok(addr);
        }
    }
    let hint_relay = state
        .hints
        .read()
        .await
        .get(&peer_id)
        .and_then(|h| h.relay_url.clone());
    build_peer_endpoint_addr(
        peer_id,
        hint_relay.as_deref(),
        state.ticket_relay_url.as_deref(),
        state.config.advertised_relay_url().as_deref(),
    )
}

async fn run_upstream_loop(
    endpoint: Endpoint,
    state: Arc<SubscriberState>,
    initial_entry: PeerId,
    mut chat_out_rx: mpsc::Receiver<ControlMessage>,
    mut shutdown_rx: tokio::sync::watch::Receiver<bool>,
) {
    // 次に試す親候補キュー（初期エントリから開始）。
    let mut candidates: Vec<PeerId> = vec![initial_entry];
    let mut attempted_in_round: HashSet<PeerId> = HashSet::new();
    let mut redirect_count: usize = 0;

    loop {
        if *shutdown_rx.borrow() {
            break;
        }

        // candidates が空になったら保持している hints + initial_entry から補充。
        if candidates.is_empty() {
            let banned = state.banned_peers.read().await;
            let mut next_round: Vec<PeerId> = state
                .hints
                .read()
                .await
                .values()
                .filter(|h| {
                    h.peer_id != state.my_peer_id
                        && !banned.contains(&h.peer_id)
                        && !attempted_in_round.contains(&h.peer_id)
                })
                .map(|h| h.peer_id)
                .collect();
            if !banned.contains(&initial_entry)
                && initial_entry != state.my_peer_id
                && !attempted_in_round.contains(&initial_entry)
                && !next_round.contains(&initial_entry)
            {
                next_round.push(initial_entry);
            }
            if next_round.is_empty() {
                let _ = state.events_tx.send(NodeEvent::UpstreamClosed {
                    reason: "利用可能な接続先ピアがありません".into(),
                });
                break;
            }
            candidates = next_round;
        }

        let target = candidates.remove(0);
        if target == state.my_peer_id || state.banned_peers.read().await.contains(&target) {
            continue;
        }
        attempted_in_round.insert(target);

        let target_addr = match resolve_addr(&state, target).await {
            Ok(addr) => addr,
            Err(e) => {
                debug!(peer = %target.short(), "アドレス解決失敗: {e}");
                continue;
            }
        };

        let conn = match tokio::time::timeout(
            state.config.handshake_timeout,
            endpoint.connect(target_addr, close_protocol::ALPN),
        )
        .await
        {
            Ok(Ok(c)) => c,
            Ok(Err(e)) => {
                debug!(peer = %target.short(), "上流接続失敗: {e}");
                continue;
            }
            Err(_) => {
                debug!(peer = %target.short(), "上流接続タイムアウト");
                continue;
            }
        };

        let (mut ctrl_send, mut ctrl_recv) = match conn.open_bi().await {
            Ok(pair) => pair,
            Err(e) => {
                debug!("Control ストリームオープン失敗: {e}");
                continue;
            }
        };
        let _ = ctrl_send.set_priority(PRIORITY_CONTROL);

        let hello = ControlMessage::Hello {
            protocol_version: PROTOCOL_VERSION,
            peer_id: state.my_peer_id,
            channel_id: state.channel_id,
            relay_only: state.config.privacy == PrivacyMode::RelayOnly,
            want_relay: state.config.max_children > 0,
            ancestors: vec![state.my_peer_id],
        };
        if let Err(e) = write_control(&mut ctrl_send, &hello).await {
            debug!("Hello 送信失敗: {e}");
            continue;
        }

        let reply = match tokio::time::timeout(
            state.config.handshake_timeout,
            read_control(&mut ctrl_recv),
        )
        .await
        {
            Ok(Ok(msg)) => msg,
            Ok(Err(e)) => {
                debug!("Welcome/Redirect 受信失敗: {e}");
                continue;
            }
            Err(_) => {
                debug!("Welcome/Redirect 受信タイムアウト");
                continue;
            }
        };

        match reply {
            ControlMessage::Redirect { hints } => {
                redirect_count += 1;
                if redirect_count > state.config.max_redirects {
                    let _ = state.events_tx.send(NodeEvent::UpstreamClosed {
                        reason: "Redirect 上限回数を超過しました".into(),
                    });
                    break;
                }
                let mut hmap = state.hints.write().await;
                let mut redirected_to = None;
                for h in hints.into_iter().take(MAX_PEER_HINTS).rev() {
                    if h.peer_id != state.my_peer_id {
                        redirected_to = Some(h.peer_id);
                        if !hmap.contains_key(&h.peer_id) && hmap.len() >= MAX_STORED_HINTS {
                            if let Some(evict) = hmap.keys().next().copied() {
                                hmap.remove(&evict);
                            }
                        }
                        hmap.insert(h.peer_id, h.clone());
                        candidates.insert(0, h.peer_id);
                        attempted_in_round.remove(&h.peer_id);
                    }
                }
                if let Some(to) = redirected_to {
                    let _ = state.events_tx.send(NodeEvent::Redirected { to });
                }
                conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"redirect");
                continue;
            }
            ControlMessage::Welcome {
                peer_id: parent_id,
                channel_id,
                title,
                depth,
                configs,
                hints,
            } => {
                if channel_id != state.channel_id {
                    state.banned_peers.write().await.insert(target);
                    state.security_violations.fetch_add(1, Ordering::Relaxed);
                    let _ = state.events_tx.send(NodeEvent::SecurityViolation {
                        peer: target,
                        reason: "Welcome の ChannelId 不一致".into(),
                    });
                    conn.close(VarInt::from_u32(ERR_INVALID_SIGNATURE), b"channel mismatch");
                    continue;
                }
                if title.len() > MAX_TITLE_BYTES {
                    state.banned_peers.write().await.insert(target);
                    state.security_violations.fetch_add(1, Ordering::Relaxed);
                    let _ = state.events_tx.send(NodeEvent::SecurityViolation {
                        peer: target,
                        reason: "Welcome の title が上限を超過しています".into(),
                    });
                    conn.close(VarInt::from_u32(ERR_INVALID_SIGNATURE), b"title too long");
                    continue;
                }
                if let Err(reason) = validate_configs(&configs) {
                    state.banned_peers.write().await.insert(target);
                    state.security_violations.fetch_add(1, Ordering::Relaxed);
                    let _ = state.events_tx.send(NodeEvent::SecurityViolation {
                        peer: target,
                        reason,
                    });
                    conn.close(VarInt::from_u32(ERR_INVALID_SIGNATURE), b"invalid configs");
                    continue;
                }

                attempted_in_round.clear();
                redirect_count = 0;

                *state.title.write().await = title.clone();
                *state.configs.write().await = configs.clone();
                *state.current_depth.write().await = Some(depth + 1);
                *state.current_parent.write().await = Some(PeerHint {
                    peer_id: parent_id,
                    depth,
                    relay_only: false,
                    relay_url: state.config.advertised_relay_url(),
                });
                state.connected.store(true, Ordering::Relaxed);

                update_hints(&state, &hints, Some(target)).await;

                let _ = state.events_tx.send(NodeEvent::Connected {
                    parent: parent_id,
                    depth: depth + 1,
                    title,
                    configs,
                });

                info!(
                    parent = %parent_id.short(),
                    depth = depth + 1,
                    "上流ピアへ接続完了しました"
                );

                let violation = run_connected_session(
                    conn.clone(),
                    ctrl_send,
                    ctrl_recv,
                    state.clone(),
                    parent_id,
                    &mut chat_out_rx,
                    &mut shutdown_rx,
                )
                .await;

                state.connected.store(false, Ordering::Relaxed);
                *state.current_depth.write().await = None;
                *state.current_parent.write().await = None;
                *state.upstream_path.write().await = None;

                if *shutdown_rx.borrow() {
                    conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"shutdown");
                    break;
                }

                let reason = if let Some(v) = violation {
                    state.banned_peers.write().await.insert(parent_id);
                    state.security_violations.fetch_add(1, Ordering::Relaxed);
                    let _ = state.events_tx.send(NodeEvent::SecurityViolation {
                        peer: parent_id,
                        reason: v.clone(),
                    });
                    conn.close(VarInt::from_u32(ERR_INVALID_SIGNATURE), b"security violation");
                    v
                } else {
                    conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"failover");
                    "上流接続が切断されました".into()
                };

                let _ = state.events_tx.send(NodeEvent::FailoverStarted { reason });
                // 切断時は保持している hints を再接続候補に先頭投入（自身・BAN 済み除外）。
                let banned = state.banned_peers.read().await;
                let mut backups: Vec<PeerId> = state
                    .hints
                    .read()
                    .await
                    .values()
                    .filter(|h| h.peer_id != state.my_peer_id && !banned.contains(&h.peer_id))
                    .map(|h| h.peer_id)
                    .collect();
                if !banned.contains(&initial_entry)
                    && initial_entry != state.my_peer_id
                    && !backups.contains(&initial_entry)
                {
                    backups.push(initial_entry);
                }
                candidates = backups;
                attempted_in_round.clear();
            }
            ControlMessage::Bye { reason, .. } => {
                debug!(peer = %target.short(), "上流から拒否されました: {reason}");
                conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"bye");
            }
            other => {
                debug!(peer = %target.short(), "想定外のハンドシェイク応答: {:?}", other);
                conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"unexpected");
            }
        }
    }
}

async fn update_hints(state: &SubscriberState, hints: &[PeerHint], exclude: Option<PeerId>) {
    let mut map = state.hints.write().await;
    for h in hints.iter().take(MAX_PEER_HINTS) {
        if h.peer_id != state.my_peer_id && Some(h.peer_id) != exclude {
            if !map.contains_key(&h.peer_id) && map.len() >= MAX_STORED_HINTS {
                if let Some(evict) = map.keys().next().copied() {
                    map.remove(&evict);
                }
            }
            map.insert(h.peer_id, h.clone());
        }
    }
    let snapshot: Vec<PeerHint> = map.values().cloned().collect();
    let _ = state.events_tx.send(NodeEvent::PeerHintsUpdated(snapshot));
}

/// 接続確立後の上流セッション処理。セキュリティ違反時はその理由を `Some(reason)` で返す。
async fn run_connected_session(
    conn: iroh::endpoint::Connection,
    mut ctrl_send: iroh::endpoint::SendStream,
    mut ctrl_recv: iroh::endpoint::RecvStream,
    state: Arc<SubscriberState>,
    parent_id: PeerId,
    chat_out_rx: &mut mpsc::Receiver<ControlMessage>,
    shutdown_rx: &mut tokio::sync::watch::Receiver<bool>,
) -> Option<String> {
    let (violation_tx, mut violation_rx) = mpsc::channel::<String>(4);

    // shutdown() が即座に QUIC 接続を閉じられるようアクティブ接続を登録する。
    *state.active_conn.write().await = Some(conn.clone());

    // 初期の経路情報を記録・通知する（生 IP は含まない）。
    let initial_path = summarize_connection_paths(&conn);
    *state.upstream_path.write().await = Some(initial_path.clone());
    let _ = state.events_tx.send(NodeEvent::PathUpdated(initial_path));

    // 経路・RTT の定期監視タスク（変化時のみ PathUpdated イベントを発行）。
    let path_conn = conn.clone();
    let path_state = state.clone();
    let path_task = AbortOnDrop(tokio::spawn(async move {
        let mut last = summarize_connection_paths(&path_conn);
        let mut interval = tokio::time::interval(Duration::from_secs(1));
        interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
        loop {
            interval.tick().await;
            let current = summarize_connection_paths(&path_conn);
            if current != last {
                last = current.clone();
                *path_state.upstream_path.write().await = Some(current.clone());
                let _ = path_state.events_tx.send(NodeEvent::PathUpdated(current));
            } else {
                *path_state.upstream_path.write().await = Some(current);
            }
        }
    }));

    // Control 受信ループ
    let ctrl_state = state.clone();
    let ctrl_violation_tx = violation_tx.clone();
    let ctrl_task = tokio::spawn(async move {
        loop {
            match read_control(&mut ctrl_recv).await {
                Ok(ControlMessage::PeerHints { hints }) => {
                    update_hints(&ctrl_state, &hints, Some(parent_id)).await;
                }
                Ok(ControlMessage::ConfigsUpdated { configs }) => {
                    if let Err(reason) = validate_configs(&configs) {
                        let _ = ctrl_violation_tx.try_send(reason);
                        break;
                    }
                    *ctrl_state.configs.write().await = configs.clone();
                    ctrl_state.children.clear_media_cache().await;
                    let _ = ctrl_state
                        .events_tx
                        .send(NodeEvent::ConfigsUpdated(configs.clone()));
                    if ctrl_state.config.max_children > 0 {
                        ctrl_state
                            .children
                            .broadcast_control(ControlMessage::ConfigsUpdated { configs })
                            .await;
                    }
                }
                Ok(ControlMessage::Bye { .. }) => break,
                Ok(_) => {}
                Err(_) => break,
            }
        }
    });

    // 単方向ストリーム（MediaGroup / ChatBroadcast）受信ループ
    let uni_conn = conn.clone();
    let uni_state = state.clone();
    let uni_violation_tx = violation_tx.clone();
    let reorder: Arc<tokio::sync::Mutex<HashMap<u16, TrackReorder>>> =
        Arc::new(tokio::sync::Mutex::new(HashMap::new()));

    // リオーダーバッファ内の欠番滞留を解放する定期フラッシュタスク
    // Video は QUIC 再送（初期 PTO 333ms+）を許容する 1000ms、Audio 等は低遅延優先の 200ms とする。
    let flush_reorder = reorder.clone();
    let flush_state = state.clone();
    let reorder_flush_task = AbortOnDrop(tokio::spawn(async move {
        let mut interval = tokio::time::interval(Duration::from_millis(25));
        interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
        loop {
            interval.tick().await;
            let flushed = {
                let mut map = flush_reorder.lock().await;
                let mut out = Vec::new();
                for track in map.values_mut() {
                    let max_wait = if track.is_video() {
                        Duration::from_millis(1000)
                    } else {
                        Duration::from_millis(200)
                    };
                    out.extend(track.flush_stale(max_wait));
                }
                out
            };
            for g in flushed {
                flush_state.groups_received.fetch_add(1, Ordering::Relaxed);
                let _ = flush_state.events_tx.send(NodeEvent::MediaGroup(g.clone()));
                if flush_state.config.max_children > 0 {
                    flush_state.children.broadcast_group(g).await;
                }
            }
        }
    }));

    let uni_task = tokio::spawn(async move {
        const MAX_CONCURRENT_UNI_STREAMS: usize = 16;
        let uni_sem = Arc::new(Semaphore::new(MAX_CONCURRENT_UNI_STREAMS));
        let (gop_notify_tx, _) = tokio::sync::watch::channel(0u64);
        let video_gate: Arc<tokio::sync::Mutex<HashMap<u16, u64>>> =
            Arc::new(tokio::sync::Mutex::new(HashMap::new()));
        loop {
            let mut recv = match uni_conn.accept_uni().await {
                Ok(r) => r,
                Err(_) => break,
            };
            let Ok(permit) = uni_sem.clone().acquire_owned().await else {
                break;
            };
            let st = uni_state.clone();
            let vtx = uni_violation_tx.clone();
            let ro = reorder.clone();
            let notify_tx = gop_notify_tx.clone();
            let gate = video_gate.clone();
            tokio::spawn(async move {
                let _permit = permit;
                let mut tag = [0u8; 1];
                if recv.read_exact(&mut tag).await.is_err() {
                    return;
                }
                match tag[0] {
                    UNI_STREAM_VIDEO_GOP => {
                        let mut gop_total_bytes: usize = 0;
                        let first = match recv_video_gop_chunk(
                            &mut recv,
                            st.channel_id,
                            None,
                            &st.latest_keyframe_seq,
                            &mut gop_total_bytes,
                        )
                        .await
                        {
                            Ok(RecvGopChunkOutcome::Chunk(g)) => Arc::new(g),
                            Ok(RecvGopChunkOutcome::EndOfGop)
                            | Ok(RecvGopChunkOutcome::SkippedExpired) => {
                                st.groups_skipped_expired.fetch_add(1, Ordering::Relaxed);
                                return;
                            }
                            Err(e) => {
                                if is_security_error(&e) {
                                    let _ = vtx.try_send(e.to_string());
                                } else {
                                    debug!("Video GOP 先頭チャンク受信エラー: {e}");
                                }
                                return;
                            }
                        };

                        let gop_track_id = first.header.track_id;
                        let gop_start_seq = first.header.group_seq;
                        {
                            let mut gmap = gate.lock().await;
                            if let Some(&last_seq) = gmap.get(&gop_track_id) {
                                if gop_start_seq <= last_seq {
                                    let _ = recv.stop(VarInt::from_u32(ERR_GROUP_EXPIRED));
                                    st.groups_skipped_expired.fetch_add(1, Ordering::Relaxed);
                                    return;
                                }
                            }
                            gmap.insert(gop_track_id, gop_start_seq);
                        }

                        // 既存 GOP ストリームへ新キーフレーム確定を通知し、自身の購読は通知後に開始する。
                        notify_tx.send_modify(|n| *n = n.saturating_add(1));
                        let mut gop_notify_rx = notify_tx.subscribe();

                        st.groups_received.fetch_add(1, Ordering::Relaxed);
                        let _ = st.events_tx.send(NodeEvent::MediaGroup(first.clone()));
                        if st.config.max_children > 0 {
                            st.children.broadcast_group(first).await;
                        }

                        let mut expected_seq = gop_start_seq.saturating_add(1);
                        loop {
                            let maybe_chunk_res = {
                                let mut read_fut = Box::pin(recv_video_gop_chunk(
                                    &mut recv,
                                    st.channel_id,
                                    Some((gop_track_id, expected_seq)),
                                    &st.latest_keyframe_seq,
                                    &mut gop_total_bytes,
                                ));
                                loop {
                                    tokio::select! {
                                        biased;
                                        res = &mut read_fut => break Some(res),
                                        changed = gop_notify_rx.changed() => {
                                            if changed.is_err() {
                                                break None;
                                            }
                                            let superseded = st
                                                .latest_keyframe_seq
                                                .read()
                                                .await
                                                .get(&gop_track_id)
                                                .is_some_and(|&kf| kf > gop_start_seq);
                                            if superseded {
                                                break None;
                                            }
                                        }
                                    }
                                }
                            };
                            let Some(chunk_res) = maybe_chunk_res else {
                                let _ = recv.stop(VarInt::from_u32(ERR_GROUP_EXPIRED));
                                st.groups_skipped_expired.fetch_add(1, Ordering::Relaxed);
                                break;
                            };

                            match chunk_res {
                                Ok(RecvGopChunkOutcome::EndOfGop) => break,
                                Ok(RecvGopChunkOutcome::SkippedExpired) => {
                                    st.groups_skipped_expired.fetch_add(1, Ordering::Relaxed);
                                    break;
                                }
                                Ok(RecvGopChunkOutcome::Chunk(chunk)) => {
                                    let chunk = Arc::new(chunk);
                                    {
                                        let mut gmap = gate.lock().await;
                                        if gmap.get(&gop_track_id).copied()
                                            != Some(expected_seq.saturating_sub(1))
                                        {
                                            let _ = recv.stop(VarInt::from_u32(ERR_GROUP_EXPIRED));
                                            st.groups_skipped_expired.fetch_add(1, Ordering::Relaxed);
                                            break;
                                        }
                                        gmap.insert(gop_track_id, expected_seq);
                                    }
                                    expected_seq = expected_seq.saturating_add(1);
                                    st.groups_received.fetch_add(1, Ordering::Relaxed);
                                    let _ = st.events_tx.send(NodeEvent::MediaGroup(chunk.clone()));
                                    if st.config.max_children > 0 {
                                        st.children.broadcast_group(chunk).await;
                                    }
                                }
                                Err(e) => {
                                    if is_security_error(&e) {
                                        let _ = vtx.try_send(e.to_string());
                                    } else {
                                        debug!("Video GOP チャンク受信エラー: {e}");
                                    }
                                    break;
                                }
                            }
                        }
                    }
                    UNI_STREAM_MEDIA_GROUP => {
                        match recv_and_verify_group_with_latest(
                            &mut recv,
                            st.channel_id,
                            &st.latest_keyframe_seq,
                        )
                        .await
                        {
                            Ok(RecvGroupOutcome::Verified(group)) => {
                                let group = Arc::new(group);
                                let to_emit = {
                                    let mut map = ro.lock().await;
                                    if !map.contains_key(&group.header.track_id)
                                        && map.len() >= MAX_TRACKS
                                    {
                                        Vec::new()
                                    } else {
                                        let kind = group.header.kind;
                                        let track = map
                                            .entry(group.header.track_id)
                                            .or_insert_with(|| TrackReorder::new(kind));
                                        track.push(group)
                                    }
                                };
                                for g in to_emit {
                                    st.groups_received.fetch_add(1, Ordering::Relaxed);
                                    let _ = st.events_tx.send(NodeEvent::MediaGroup(g.clone()));
                                    if st.config.max_children > 0 {
                                        st.children.broadcast_group(g).await;
                                    }
                                }
                            }
                            Ok(RecvGroupOutcome::SkippedExpired) => {
                                st.groups_skipped_expired.fetch_add(1, Ordering::Relaxed);
                                debug!("期限切れまたは新しい GOP 到達済みの Group をスキップしました");
                            }
                            Err(e) => {
                                if is_security_error(&e) {
                                    let _ = vtx.try_send(e.to_string());
                                } else {
                                    debug!("Group 受信エラー: {e}");
                                }
                            }
                        }
                    }
                    UNI_STREAM_CHAT_BROADCAST => {
                        match recv_and_verify_chat(&mut recv, st.channel_id).await {
                            Ok(chat) => {
                                let is_new = st.seen_chat_seqs.write().await.insert(chat.chat_seq);
                                if is_new {
                                    st.chats_delivered.fetch_add(1, Ordering::Relaxed);
                                    let _ = st.events_tx.send(NodeEvent::Chat(chat.clone()));
                                    if st.config.max_children > 0 {
                                        st.children.broadcast_chat(chat).await;
                                    }
                                }
                            }
                            Err(e) => {
                                if is_security_error(&e) {
                                    let _ = vtx.try_send(e.to_string());
                                } else {
                                    debug!("Chat 受信エラー: {e}");
                                }
                            }
                        }
                    }
                    other => {
                        debug!("未知の単方向ストリームタグ: 0x{other:02x}");
                    }
                }
            });
        }
    });

    let mut ctrl_done = AbortOnDrop(ctrl_task);
    let mut uni_done = AbortOnDrop(uni_task);
    let mut security_reason = None;

    loop {
        tokio::select! {
            biased;
            res = shutdown_rx.changed() => {
                if res.is_err() || *shutdown_rx.borrow() {
                    break;
                }
            }
            Some(v) = violation_rx.recv() => {
                security_reason = Some(v);
                break;
            }
            Some(post) = chat_out_rx.recv() => {
                if write_control(&mut ctrl_send, &post).await.is_err() {
                    break;
                }
            }
            _ = &mut ctrl_done => {
                break;
            }
            _ = &mut uni_done => {
                break;
            }
        }
    }

    ctrl_done.abort();
    uni_done.abort();
    reorder_flush_task.abort();
    path_task.abort();
    *state.active_conn.write().await = None;
    security_reason
}

fn is_security_error(err: &anyhow::Error) -> bool {
    if matches!(
        err.downcast_ref::<close_protocol::ProtocolError>(),
        Some(
            close_protocol::ProtocolError::InvalidSignature(_)
                | close_protocol::ProtocolError::UnexpectedFrameKind { .. }
        )
    ) {
        return true;
    }
    let msg = err.to_string();
    msg.contains("署名")
        || msg.contains("ダイジェスト")
        || msg.contains("ChannelId")
        || msg.contains("プロトコル違反")
}

/// 並列受信された同一トラックの `Group` を厳密な `group_seq` 昇順へ整列する有界バッファ。
///
/// Video トラックでは GOP の完全性を最優先し、欠番やバッファ溢れ・期限超過が 1 つでも確定したら
/// 同一 GOP の残りの差分チャンクをすべて破棄して次のキーフレーム先頭 Group まで待機する
/// （破損した差分フレーム列をデコーダへ絶対に渡さない）。
struct TrackReorder {
    is_video: bool,
    awaiting_keyframe: bool,
    next_seq: Option<u64>,
    buffered: BTreeMap<u64, Arc<crate::model::CompleteGroup>>,
    first_buffered_at: Option<Instant>,
}

impl TrackReorder {
    // 受信側の並列 UniStream 検証（最大 16 本）による到着順の前後で正常 GOP を誤破棄しないよう余裕を持たせる。
    const MAX_BUFFERED: usize = 64;

    fn new(kind: close_protocol::TrackKind) -> Self {
        let is_video = kind == close_protocol::TrackKind::Video;
        Self {
            is_video,
            awaiting_keyframe: is_video,
            next_seq: None,
            buffered: BTreeMap::new(),
            first_buffered_at: None,
        }
    }

    fn is_video(&self) -> bool {
        self.is_video
    }

    fn drain_contiguous_at(
        &mut self,
        start_seq: u64,
        now: Instant,
    ) -> (u64, Vec<Arc<crate::model::CompleteGroup>>) {
        let mut ready = Vec::new();
        let mut cur = start_seq;
        while let Some(g) = self.buffered.remove(&cur) {
            ready.push(g);
            cur = cur.saturating_add(1);
        }
        if self.buffered.is_empty() {
            self.first_buffered_at = None;
        } else if !ready.is_empty() {
            // 先頭が前進したため、現在の欠番待ち開始時刻をリセットして正常な並列到着での誤破棄を防ぐ。
            self.first_buffered_at = Some(now);
        }
        (cur, ready)
    }

    fn push(&mut self, group: Arc<crate::model::CompleteGroup>) -> Vec<Arc<crate::model::CompleteGroup>> {
        self.push_at(group, Instant::now())
    }

    fn push_at(
        &mut self,
        group: Arc<crate::model::CompleteGroup>,
        now: Instant,
    ) -> Vec<Arc<crate::model::CompleteGroup>> {
        let seq = group.header.group_seq;
        if self.is_video {
            return self.push_video_at(seq, group, now);
        }

        // 非 Video（Audio 等）は従来通り連続昇順で送出し、滞留上限超過時は最古から進める。
        match self.next_seq {
            None => {
                if seq == 1 {
                    self.buffered.retain(|k, _| *k > seq);
                    let (next, mut rest) = self.drain_contiguous_at(seq.saturating_add(1), now);
                    self.first_buffered_at = if self.buffered.is_empty() {
                        None
                    } else {
                        Some(now)
                    };
                    self.next_seq = Some(next);
                    let mut ready = Vec::with_capacity(1 + rest.len());
                    ready.push(group);
                    ready.append(&mut rest);
                    return ready;
                }
                if self.buffered.is_empty() {
                    self.first_buffered_at = Some(now);
                }
                self.buffered.insert(seq, group);
                if self.buffered.len() > Self::MAX_BUFFERED {
                    return self.force_advance_oldest_at(now);
                }
                Vec::new()
            }
            Some(expected) => {
                if seq < expected {
                    return Vec::new();
                }
                if self.buffered.is_empty() {
                    self.first_buffered_at = Some(now);
                }
                self.buffered.insert(seq, group);
                let (mut cur, mut ready) = self.drain_contiguous_at(expected, now);
                while self.buffered.len() > Self::MAX_BUFFERED {
                    if let Some((oldest_seq, oldest_group)) = self.buffered.pop_first() {
                        ready.push(oldest_group);
                        let (next, mut rest) =
                            self.drain_contiguous_at(oldest_seq.saturating_add(1), now);
                        cur = next;
                        ready.append(&mut rest);
                    }
                }
                if self.buffered.is_empty() {
                    self.first_buffered_at = None;
                }
                self.next_seq = Some(cur);
                ready
            }
        }
    }

    fn push_video_at(
        &mut self,
        seq: u64,
        group: Arc<crate::model::CompleteGroup>,
        now: Instant,
    ) -> Vec<Arc<crate::model::CompleteGroup>> {
        let is_kf = group.objects.first().is_some_and(|o| o.is_keyframe());

        if let Some(expected) = self.next_seq {
            // 巻き戻しは絶対禁止：既に送出・破棄済みの seq より古い Group はキーフレームでも破棄。
            if seq < expected {
                return Vec::new();
            }
        }

        if is_kf {
            // 新しい GOP のキーフレーム先頭が到着したら、旧 GOP の未送出欠番を捨てて即座に再開する。
            self.awaiting_keyframe = false;
            self.buffered.retain(|k, _| *k > seq);
            let (next, mut rest) = self.drain_contiguous_at(seq.saturating_add(1), now);
            self.first_buffered_at = if self.buffered.is_empty() {
                None
            } else {
                Some(now)
            };
            self.next_seq = Some(next);
            let mut ready = Vec::with_capacity(1 + rest.len());
            ready.push(group);
            ready.append(&mut rest);
            return ready;
        }

        if self.awaiting_keyframe {
            // 直後にキーフレームが順序逆転で届く可能性があるため有界一時バッファに保持する。
            if self.buffered.is_empty() {
                self.first_buffered_at = Some(now);
            }
            self.buffered.insert(seq, group);
            if self.buffered.len() > Self::MAX_BUFFERED {
                return self.discard_broken_video_gop_at(now);
            }
            return Vec::new();
        }

        // 健全な GOP 受信中（awaiting_keyframe == false なので next_seq は必ず Some）
        let expected = self.next_seq.unwrap_or(seq);
        if self.buffered.is_empty() {
            self.first_buffered_at = Some(now);
        }
        self.buffered.insert(seq, group);
        let (next, ready) = self.drain_contiguous_at(expected, now);
        self.next_seq = Some(next);

        if self.buffered.len() > Self::MAX_BUFFERED {
            // 同一 GOP 内で欠番が確定したため、残りの差分を全破棄して次のキーフレームから再開する。
            let mut out = ready;
            out.extend(self.discard_broken_video_gop_at(now));
            return out;
        }
        ready
    }

    fn discard_broken_video_gop_at(
        &mut self,
        now: Instant,
    ) -> Vec<Arc<crate::model::CompleteGroup>> {
        // バッファ内に既に次 GOP のキーフレームがあればそこから即復帰する。
        let next_kf_seq = self
            .buffered
            .iter()
            .find(|(_, g)| g.objects.first().is_some_and(|o| o.is_keyframe()))
            .map(|(seq, _)| *seq);

        if let Some(kf_seq) = next_kf_seq {
            let kf_group = self.buffered.remove(&kf_seq).expect("kf_seq exists");
            self.buffered.retain(|k, _| *k > kf_seq);
            self.awaiting_keyframe = false;
            let (next, mut rest) = self.drain_contiguous_at(kf_seq.saturating_add(1), now);
            self.first_buffered_at = if self.buffered.is_empty() {
                None
            } else {
                Some(now)
            };
            self.next_seq = Some(next);
            let mut ready = Vec::with_capacity(1 + rest.len());
            ready.push(kf_group);
            ready.append(&mut rest);
            return ready;
        }

        // キーフレームが存在しないため、同一 GOP の破損差分を全破棄し次キーフレームを待つ。
        if let Some((&max_seq, _)) = self.buffered.last_key_value() {
            let floor = max_seq.saturating_add(1);
            self.next_seq = Some(self.next_seq.map_or(floor, |cur| cur.max(floor)));
        }
        self.buffered.clear();
        self.first_buffered_at = None;
        self.awaiting_keyframe = true;
        Vec::new()
    }

    fn flush_stale(&mut self, max_wait: Duration) -> Vec<Arc<crate::model::CompleteGroup>> {
        self.flush_stale_at(max_wait, Instant::now())
    }

    fn flush_stale_at(
        &mut self,
        max_wait: Duration,
        now: Instant,
    ) -> Vec<Arc<crate::model::CompleteGroup>> {
        if self.buffered.is_empty() {
            return Vec::new();
        }
        let Some(started) = self.first_buffered_at else {
            return Vec::new();
        };
        if now.saturating_duration_since(started) < max_wait {
            return Vec::new();
        }
        if self.is_video {
            self.discard_broken_video_gop_at(now)
        } else {
            self.force_advance_oldest_at(now)
        }
    }

    fn force_advance_oldest_at(
        &mut self,
        now: Instant,
    ) -> Vec<Arc<crate::model::CompleteGroup>> {
        let Some((oldest_seq, oldest_group)) = self.buffered.pop_first() else {
            self.first_buffered_at = None;
            return Vec::new();
        };
        let (next, mut rest) = self.drain_contiguous_at(oldest_seq.saturating_add(1), now);
        self.next_seq = Some(next);
        if !self.buffered.is_empty() {
            self.first_buffered_at = Some(now);
        }
        let mut ready = Vec::with_capacity(1 + rest.len());
        ready.push(oldest_group);
        ready.append(&mut rest);
        ready
    }
}

async fn handle_relay_downstream(
    incoming: iroh::endpoint::Incoming,
    state: Arc<SubscriberState>,
    handshake_permit: OwnedSemaphorePermit,
) -> Result<()> {
    let conn = tokio::time::timeout(state.config.handshake_timeout, incoming)
        .await
        .context("Relay 下流ハンドシェイクタイムアウト")??;
    let remote_id = endpoint_id_to_peer_id(conn.remote_id());

    let (mut ctrl_send, mut ctrl_recv) =
        tokio::time::timeout(state.config.handshake_timeout, conn.accept_bi()).await??;
    let _ = ctrl_send.set_priority(PRIORITY_CONTROL);

    let hello =
        tokio::time::timeout(state.config.handshake_timeout, read_control(&mut ctrl_recv)).await??;

    let (peer_id, relay_only, want_relay) = match hello {
        ControlMessage::Hello {
            protocol_version,
            peer_id,
            channel_id,
            relay_only,
            want_relay,
            ancestors,
        } => {
            if protocol_version != PROTOCOL_VERSION || channel_id != state.channel_id {
                let _ = write_control(
                    &mut ctrl_send,
                    &ControlMessage::Bye {
                        code: 1,
                        reason: "バージョンまたは ChannelId が一致しません".into(),
                    },
                )
                .await;
                return Err(anyhow!("Hello 検証失敗"));
            }
            let current_parent_id = state.current_parent.read().await.as_ref().map(|p| p.peer_id);
            let parent_in_ancestors = current_parent_id.is_some_and(|p| ancestors.contains(&p));
            if ancestors.len() > MAX_ANCESTOR_HOPS
                || ancestors.contains(&state.my_peer_id)
                || parent_in_ancestors
            {
                let _ = write_control(
                    &mut ctrl_send,
                    &ControlMessage::Bye {
                        code: 3,
                        reason: "リレーループを検出しました".into(),
                    },
                )
                .await;
                return Err(anyhow!("ループ検出"));
            }
            if peer_id != remote_id {
                return Err(anyhow!("PeerId 不一致"));
            }
            (peer_id, relay_only, want_relay)
        }
        _ => return Err(anyhow!("想定外の初期メッセージ")),
    };

    let my_depth = state.current_depth.read().await.unwrap_or(1);
    let hint = PeerHint {
        peer_id,
        depth: my_depth + 1,
        relay_only,
        relay_url: state.config.advertised_relay_url(),
    };

    let Some((ctrl_rx, video_rx, audio_rx)) = state.children.try_register(hint, conn.clone()).await else {
        let hints = state.children.peer_hints(Some(peer_id), MAX_PEER_HINTS).await;
        let _ = write_control(&mut ctrl_send, &ControlMessage::Redirect { hints }).await;
        let _ = ctrl_send.finish();
        drop(handshake_permit);
        // 相手が Redirect フレームを読み終えて切断するまで短時間待機する。
        let _ = tokio::time::timeout(Duration::from_secs(2), conn.closed()).await;
        return Ok(());
    };

    // 登録直後にキャッシュを取得し、Welcome 送信中の割り込みによる境界重複ウィンドウを最小化する。
    let initial_groups = state.children.cached_groups().await;
    let initial_chats = state.children.cached_chats().await;

    let title = state.title.read().await.clone();
    let configs = state.configs.read().await.clone();
    let mut hints = state.children.peer_hints(Some(peer_id), MAX_PEER_HINTS).await;
    // フェイルオーバー用に自身の上流親候補も下流へ共有する（要求元・自身を除く）。
    if let Some(parent_hint) = state.current_parent.read().await.clone() {
        if parent_hint.peer_id != peer_id
            && parent_hint.peer_id != state.my_peer_id
            && hints.len() < MAX_PEER_HINTS
            && !hints.iter().any(|h| h.peer_id == parent_hint.peer_id)
        {
            hints.push(parent_hint);
        }
    }
    // 上流から得たバックアップ候補も子ピアへ引き継ぐ（自身と要求元を除く）。
    for h in state.hints.read().await.values() {
        if h.peer_id != peer_id
            && h.peer_id != state.my_peer_id
            && hints.len() < MAX_PEER_HINTS
            && !hints.iter().any(|existing| existing.peer_id == h.peer_id)
        {
            hints.push(h.clone());
        }
    }

    write_control(
        &mut ctrl_send,
        &ControlMessage::Welcome {
            peer_id: state.my_peer_id,
            channel_id: state.channel_id,
            title,
            depth: my_depth,
            configs,
            hints,
        },
    )
    .await?;
    // ハンドシェイク完了後はスロットを即座に返却する。
    drop(handshake_permit);

    let writer = AbortOnDrop(spawn_child_writer(
        conn.clone(),
        ctrl_send,
        ctrl_rx,
        video_rx,
        audio_rx,
        initial_groups,
        initial_chats,
        state.children.reset_counter(),
        state.children.dropped_counter(),
        state.children.gop_streams_counter(),
        state.config.child_video_pending_max_bytes,
        state.config.test_object_pacing,
    ));

    if want_relay {
        let updated = state.children.peer_hints(None, MAX_PEER_HINTS).await;
        state
            .children
            .broadcast_control(ControlMessage::PeerHints { hints: updated })
            .await;
    }

    info!(peer = %peer_id.short(), "Relay 下流ピアが接続しました");

    loop {
        match read_control(&mut ctrl_recv).await {
            Ok(ControlMessage::ChatPost {
                sender,
                sender_name,
                text,
                timestamp_us,
                signature,
            }) => {
                // 不正サイズ、空メッセージ、配信者なりすまし、期限外、署名不正を破棄する。
                if text.trim().is_empty()
                    || text.len() > MAX_CHAT_TEXT_BYTES
                    || sender_name.len() > MAX_SENDER_NAME_BYTES
                    || sender.as_bytes() == state.channel_id.as_bytes()
                    || !is_chat_post_timestamp_valid(timestamp_us)
                {
                    continue;
                }
                if verify_chat_post(
                    state.channel_id,
                    sender,
                    &sender_name,
                    &text,
                    timestamp_us,
                    &signature,
                )
                .is_err()
                {
                    debug!(peer = %sender.short(), "Relay で署名不正の ChatPost を破棄しました");
                    continue;
                }
                let allowed = state
                    .relay_rate_limiter
                    .lock()
                    .map(|mut rl| rl.allow(sender))
                    .unwrap_or(false);
                if !allowed {
                    debug!(peer = %sender.short(), "Relay でチャットレート制限超過を破棄しました");
                    continue;
                }
                // 元の sender と signature を保持したまま上流（最終的に配信者）へ転送する。
                let _ = state.chat_out_tx.try_send(ControlMessage::ChatPost {
                    sender,
                    sender_name,
                    text,
                    timestamp_us,
                    signature,
                });
            }
            Ok(ControlMessage::Bye { .. }) => break,
            Ok(_) => {}
            Err(_) => break,
        }
    }

    state.children.remove(peer_id).await;
    writer.abort();
    conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"bye");
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::CompleteGroup;
    use close_protocol::{FLAG_KEYFRAME, GroupHeader, GroupTrailer, MediaObject, TrackKind};

    fn make_group(kind: TrackKind, seq: u64, keyframe: bool) -> Arc<CompleteGroup> {
        Arc::new(CompleteGroup {
            header: GroupHeader {
                channel_id: ChannelId([1u8; 32]),
                track_id: 1,
                kind,
                group_seq: seq,
                config_version: 1,
                created_at_us: seq * 1000,
            },
            objects: vec![MediaObject {
                object_seq: 0,
                pts_us: (seq as i64) * 33_333,
                dts_us: (seq as i64) * 33_333,
                flags: if keyframe { FLAG_KEYFRAME } else { 0 },
                payload: vec![0xAA; 16],
            }],
            trailer: GroupTrailer {
                object_count: 1,
                digest: [0u8; 32],
                signature: [0u8; 64],
            },
        })
    }

    fn seqs(groups: &[Arc<CompleteGroup>]) -> Vec<u64> {
        groups.iter().map(|g| g.header.group_seq).collect()
    }

    #[test]
    fn track_reorder_video_out_of_order_delivers_contiguous() {
        let base = Instant::now();
        let mut ro = TrackReorder::new(TrackKind::Video);

        // 先頭キーフレームとの順序逆転（#2 が先、#1(KF) が後）
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 2, false), base)).is_empty());
        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 1, true), base)),
            vec![1, 2]
        );

        // 同一 GOP 内の順序逆転（#4 -> #3、#6 -> #5）
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 4, false), base)).is_empty());
        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 3, false), base)),
            vec![3, 4]
        );
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 6, false), base)).is_empty());
        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 5, false), base)),
            vec![5, 6]
        );
    }

    #[test]
    fn track_reorder_video_delayed_arrival_and_timer_reset_on_progress() {
        let base = Instant::now();
        let video_wait = Duration::from_millis(1000);
        let mut ro = TrackReorder::new(TrackKind::Video);

        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 1, true), base)),
            vec![1]
        );

        // #2 未着のまま #3 と #5 を先行投入
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 3, false), base)).is_empty());
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 5, false), base)).is_empty());

        // 800ms 経過時点ではまだ破棄されない
        assert!(ro.flush_stale_at(video_wait, base + Duration::from_millis(800)).is_empty());

        // 900ms 時点で #2 が遅着 → [2, 3] が送出され、残る #5 の待ち時刻が 900ms へリセットされる
        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 2, false), base + Duration::from_millis(900))),
            vec![2, 3]
        );

        // 元の基準点からは 1500ms だが、前進時刻 (900ms) からは 600ms のため誤破棄されない
        assert!(ro.flush_stale_at(video_wait, base + Duration::from_millis(1500)).is_empty());

        // 前進時刻 (900ms) から 1050ms 経過（1950ms）で欠番確定し GOP を破棄
        assert!(ro.flush_stale_at(video_wait, base + Duration::from_millis(1950)).is_empty());

        // 破棄後の遅着 #4 や同一 GOP 差分 #6 は一切送出されない
        assert!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 4, false), base + Duration::from_millis(2000)))
                .is_empty()
        );
        assert!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 6, false), base + Duration::from_millis(2000)))
                .is_empty()
        );

        // 次のキーフレーム #7 で復帰
        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 7, true), base + Duration::from_millis(2000))),
            vec![7]
        );
    }

    #[test]
    fn track_reorder_video_more_than_16_ahead_recovers_and_over_max_buffered_drops_without_timeout() {
        assert_eq!(TrackReorder::MAX_BUFFERED, 64);

        let base = Instant::now();
        let mut ro = TrackReorder::new(TrackKind::Video);

        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 1, true), base)),
            vec![1]
        );

        // 前半：#2 未着のまま 16 個超（20 個: #3..=#22）を先行投入しても破棄されず復帰する
        for seq in 3..=22u64 {
            assert!(seqs(&ro.push_at(make_group(TrackKind::Video, seq, false), base)).is_empty());
        }
        let recovered = ro.push_at(
            make_group(TrackKind::Video, 2, false),
            base + Duration::from_millis(500),
        );
        assert_eq!(seqs(&recovered), (2..=22u64).collect::<Vec<_>>());

        // 後半：#23 未着のまま 64 個（#24..=#87）までは保持される
        let t = base + Duration::from_millis(500);
        for seq in 24..=87u64 {
            assert!(seqs(&ro.push_at(make_group(TrackKind::Video, seq, false), t)).is_empty());
        }
        assert_eq!(ro.buffered.len(), TrackReorder::MAX_BUFFERED);
        assert!(!ro.awaiting_keyframe);

        // 65 個目（#88）を同一時刻 t（経過 0ms・1000ms を待たず）に投入した瞬間に GOP が即破棄される
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 88, false), t)).is_empty());
        assert!(ro.awaiting_keyframe);
        assert!(ro.buffered.is_empty());

        // 破棄後の遅着 #23 と同一 GOP 差分 #89 は送出されず、次キーフレーム #90 で復帰
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 23, false), t)).is_empty());
        assert!(seqs(&ro.push_at(make_group(TrackKind::Video, 89, false), t)).is_empty());
        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Video, 90, true), t)),
            vec![90]
        );
    }

    #[test]
    fn track_reorder_audio_stale_advances_after_200ms() {
        let base = Instant::now();
        let audio_wait = Duration::from_millis(200);
        let mut ro = TrackReorder::new(TrackKind::Audio);

        assert_eq!(
            seqs(&ro.push_at(make_group(TrackKind::Audio, 1, false), base)),
            vec![1]
        );
        assert!(seqs(&ro.push_at(make_group(TrackKind::Audio, 3, false), base)).is_empty());

        assert!(ro.flush_stale_at(audio_wait, base + Duration::from_millis(150)).is_empty());
        assert_eq!(
            seqs(&ro.flush_stale_at(audio_wait, base + Duration::from_millis(200))),
            vec![3]
        );
    }

    #[test]
    fn resolve_subscriber_config_applies_ticket_relay_only_when_default_n0() {
        let mut ticket = InviteTicket::new(ChannelId([1u8; 32]));
        ticket.relay_url = Some("https://relay.example.com".into());

        // DefaultN0 の場合はチケットの relay_url を自動適用する
        let resolved_default = resolve_subscriber_config(
            NodeConfig {
                relay: RelaySetting::DefaultN0,
                ..NodeConfig::default()
            },
            &ticket,
        );
        assert_eq!(
            resolved_default.relay,
            RelaySetting::Custom("https://relay.example.com".into())
        );

        // 明示的な Custom 指定は上書きしない
        let resolved_custom = resolve_subscriber_config(
            NodeConfig {
                relay: RelaySetting::Custom("https://override.example.com".into()),
                ..NodeConfig::default()
            },
            &ticket,
        );
        assert_eq!(
            resolved_custom.relay,
            RelaySetting::Custom("https://override.example.com".into())
        );

        // Disabled（ローカルテスト）はそのまま維持する
        let resolved_disabled = resolve_subscriber_config(
            NodeConfig {
                relay: RelaySetting::Disabled,
                ..NodeConfig::default()
            },
            &ticket,
        );
        assert_eq!(resolved_disabled.relay, RelaySetting::Disabled);
    }

    #[test]
    fn build_peer_endpoint_addr_attaches_relay_url_in_priority_order_without_ip() {
        let signer = PeerSigner::from_secret_bytes(PeerSigner::generate_secret_bytes());
        let peer_id = signer.peer_id();

        // hint > ticket > config の優先順
        let a1 = build_peer_endpoint_addr(
            peer_id,
            Some("https://hint.example.com"),
            Some("https://ticket.example.com"),
            Some("https://config.example.com"),
        )
        .unwrap();
        assert_eq!(
            a1.relay_urls().map(|u| u.as_str()).collect::<Vec<_>>(),
            vec!["https://hint.example.com/"]
        );
        assert!(a1.ip_addrs().next().is_none());

        let a2 = build_peer_endpoint_addr(
            peer_id,
            None,
            Some("https://ticket.example.com"),
            Some("https://config.example.com"),
        )
        .unwrap();
        assert_eq!(
            a2.relay_urls().map(|u| u.as_str()).collect::<Vec<_>>(),
            vec!["https://ticket.example.com/"]
        );
        assert!(a2.ip_addrs().next().is_none());

        let a3 = build_peer_endpoint_addr(
            peer_id,
            None,
            None,
            Some("https://config.example.com"),
        )
        .unwrap();
        assert_eq!(
            a3.relay_urls().map(|u| u.as_str()).collect::<Vec<_>>(),
            vec!["https://config.example.com/"]
        );
        assert!(a3.ip_addrs().next().is_none());
    }
}
