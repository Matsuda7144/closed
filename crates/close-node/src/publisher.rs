//! 配信者ノード（Publisher）。
//!
//! 映像・音声 Group への Ed25519 署名付与、下流リレー／視聴者の受け入れ、
//! 容量超過時の `Redirect`、チャット集約・連番付与・署名配布、および `PeerHints` 通知を担う。

use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use anyhow::{Context, Result, anyhow};
use close_protocol::{
    ChannelId, ChannelSigner, CodecConfig, ControlMessage, ERR_NORMAL_CLOSE, GroupDigestHasher,
    GroupHeader, InviteTicket, MAX_ANCESTOR_HOPS, MAX_CHAT_TEXT_BYTES, MAX_PEER_HINTS,
    MAX_SENDER_NAME_BYTES, MediaObject, PRIORITY_CONTROL, PROTOCOL_VERSION, PeerHint, PeerId,
    TrackKind, verify_chat_post,
};
use iroh::endpoint::VarInt;
use iroh::{Endpoint, EndpointAddr};
use tokio::sync::{Mutex, OwnedSemaphorePermit, RwLock, Semaphore, broadcast, mpsc};
use tokio::task::JoinHandle;
use tracing::{debug, info, warn};

use crate::config::{NodeConfig, PrivacyMode};
use crate::endpoint::{bind_endpoint, endpoint_has_advertised_ip_addrs, endpoint_id_to_peer_id};
use crate::model::{
    AddressBook, CompleteGroup, ConnectionPathSummary, NodeEvent, NodeStats, now_unix_us,
};
use crate::wire::{AbortOnDrop, ChildRegistry, read_control, spawn_child_writer, write_control};

/// タイムアウト中のピア情報。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TimeoutEntry {
    pub peer_id: PeerId,
    pub remaining_secs: u64,
}

/// 配信者が現在適用しているモデレーション状態のスナップショット。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ModerationSnapshot {
    pub ng_words: Vec<String>,
    pub timeouts: Vec<TimeoutEntry>,
    pub banned_peers: Vec<PeerId>,
}

/// 配信ノード単位で管理する NG ワード / タイムアウト / BAN 状態。
struct ModerationState {
    ng_words: Vec<String>,
    timeouts: HashMap<PeerId, Instant>,
    banned_peers: HashSet<PeerId>,
}

impl ModerationState {
    const MAX_NG_WORDS: usize = 256;
    const MAX_PEERS: usize = 1024;

    fn new() -> Self {
        Self {
            ng_words: Vec::new(),
            timeouts: HashMap::new(),
            banned_peers: HashSet::new(),
        }
    }

    fn set_ng_words(&mut self, words: Vec<String>) {
        let mut normalized = Vec::new();
        let mut seen = HashSet::new();
        for w in words {
            let clean = w.trim().to_lowercase();
            if clean.is_empty() {
                continue;
            }
            if seen.insert(clean.clone()) {
                normalized.push(clean);
                if normalized.len() >= Self::MAX_NG_WORDS {
                    break;
                }
            }
        }
        self.ng_words = normalized;
    }

    fn prune_expired(&mut self, now: Instant) {
        self.timeouts.retain(|_, until| *until > now);
    }

    fn timeout_peer(&mut self, peer_id: PeerId, duration: Duration) {
        let now = Instant::now();
        self.prune_expired(now);
        if duration.is_zero() {
            self.timeouts.remove(&peer_id);
            return;
        }
        if !self.timeouts.contains_key(&peer_id) && self.timeouts.len() >= Self::MAX_PEERS {
            if let Some(evict) = self.timeouts.keys().next().copied() {
                self.timeouts.remove(&evict);
            }
        }
        self.timeouts.insert(peer_id, now + duration);
    }

    fn ban_peer(&mut self, peer_id: PeerId) {
        self.timeouts.remove(&peer_id);
        if !self.banned_peers.contains(&peer_id) && self.banned_peers.len() >= Self::MAX_PEERS {
            if let Some(evict) = self.banned_peers.iter().next().copied() {
                self.banned_peers.remove(&evict);
            }
        }
        self.banned_peers.insert(peer_id);
    }

    fn unban_peer(&mut self, peer_id: PeerId) {
        self.banned_peers.remove(&peer_id);
        self.timeouts.remove(&peer_id);
    }

    fn is_banned(&self, peer_id: PeerId) -> bool {
        self.banned_peers.contains(&peer_id)
    }

    fn check_chat(&mut self, sender: PeerId, sender_name: &str, text: &str) -> Result<(), &'static str> {
        if self.banned_peers.contains(&sender) {
            return Err("banned");
        }
        let now = Instant::now();
        self.prune_expired(now);
        if self.timeouts.contains_key(&sender) {
            return Err("timeout");
        }
        if !self.ng_words.is_empty() {
            let lower_text = text.to_lowercase();
            let lower_name = sender_name.to_lowercase();
            if self
                .ng_words
                .iter()
                .any(|w| lower_text.contains(w) || lower_name.contains(w))
            {
                return Err("ng_word");
            }
        }
        Ok(())
    }

    fn snapshot(&mut self) -> ModerationSnapshot {
        let now = Instant::now();
        self.prune_expired(now);
        let mut timeouts: Vec<TimeoutEntry> = self
            .timeouts
            .iter()
            .map(|(peer_id, until)| TimeoutEntry {
                peer_id: *peer_id,
                remaining_secs: until.saturating_duration_since(now).as_secs().max(1),
            })
            .collect();
        timeouts.sort_by(|a, b| a.peer_id.cmp(&b.peer_id));

        let mut banned_peers: Vec<PeerId> = self.banned_peers.iter().copied().collect();
        banned_peers.sort();

        ModerationSnapshot {
            ng_words: self.ng_words.clone(),
            timeouts,
            banned_peers,
        }
    }
}

/// `PublisherNode` の構築用エントリポイント。
pub struct PublisherNode;

impl PublisherNode {
    /// 新しい配信ノードを起動する。
    pub async fn start(
        config: NodeConfig,
        signer: ChannelSigner,
        title: impl Into<String>,
        configs: Vec<CodecConfig>,
    ) -> Result<PublisherHandle> {
        Self::start_with_address_book(config, signer, title, configs, None).await
    }

    /// 任意の `AddressBook`（主にローカルテスト用）へ自身のアドレスを自動登録しつつ起動する。
    pub async fn start_with_address_book(
        config: NodeConfig,
        signer: ChannelSigner,
        title: impl Into<String>,
        configs: Vec<CodecConfig>,
        address_book: Option<AddressBook>,
    ) -> Result<PublisherHandle> {
        let endpoint = bind_endpoint(&config).await?;
        let my_peer_id = endpoint_id_to_peer_id(endpoint.id());
        if let Some(book) = address_book {
            book.insert(my_peer_id, endpoint.addr()).await;
        }
        let channel_id = signer.channel_id();
        let title = title.into();

        let children = ChildRegistry::with_video_cache_bytes(
            config.max_children,
            config.child_queue_capacity,
            config.group_cache_capacity,
            config.chat_history_capacity,
            config.video_cache_max_bytes,
        );

        let (events_tx, _) = broadcast::channel(256);
        let (chat_in_tx, mut chat_in_rx) = mpsc::channel::<(PeerId, String, String)>(256);
        let (shutdown_tx, mut shutdown_rx) = tokio::sync::watch::channel(false);

        let state = Arc::new(PublisherState {
            signer,
            channel_id,
            my_peer_id,
            title: title.clone(),
            configs: Arc::new(RwLock::new(configs)),
            config: config.clone(),
            children: children.clone(),
            next_group_seq: Arc::new(Mutex::new(HashMap::new())),
            next_chat_seq: Arc::new(AtomicU64::new(1)),
            groups_published: Arc::new(AtomicU64::new(0)),
            chats_delivered: Arc::new(AtomicU64::new(0)),
            events_tx: events_tx.clone(),
            chat_in_tx,
            chat_rate_limiter: std::sync::Mutex::new(ChatRateLimiter::new()),
            seen_chat_post_sigs: std::sync::Mutex::new(BoundedSigSet::new(2048)),
            moderation: std::sync::Mutex::new(ModerationState::new()),
        });

        // 下流からの ChatPost 集約・署名・配布タスク
        let chat_state = state.clone();
        let mut chat_shutdown = shutdown_rx.clone();
        let chat_task = tokio::spawn(async move {
            loop {
                tokio::select! {
                    biased;
                    res = chat_shutdown.changed() => {
                        if res.is_err() || *chat_shutdown.borrow() {
                            break;
                        }
                    }
                    maybe_post = chat_in_rx.recv() => {
                        match maybe_post {
                            Some((sender, sender_name, text)) => {
                                if let Err(e) = chat_state.broadcast_signed_chat(sender, sender_name, text).await {
                                    warn!("チャット配布に失敗: {e}");
                                }
                            }
                            None => break,
                        }
                    }
                }
            }
        });

        // PeerHints 定期配布タスク
        let hint_state = state.clone();
        let mut hint_shutdown = shutdown_rx.clone();
        let hint_interval = config.hint_interval;
        let hint_task = tokio::spawn(async move {
            let mut interval = tokio::time::interval(hint_interval);
            interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
            loop {
                tokio::select! {
                    biased;
                    res = hint_shutdown.changed() => {
                        if res.is_err() || *hint_shutdown.borrow() {
                            break;
                        }
                    }
                    _ = interval.tick() => {
                        let hints = hint_state.children.peer_hints(None, MAX_PEER_HINTS).await;
                        hint_state
                            .children
                            .broadcast_control(ControlMessage::PeerHints { hints })
                            .await;
                    }
                }
            }
        });

        // 下流接続受け入れループ（同時ハンドシェイク上限付き）
        const MAX_CONCURRENT_HANDSHAKES: usize = 32;
        let accept_endpoint = endpoint.clone();
        let accept_state = state.clone();
        let handshake_sem = Arc::new(Semaphore::new(MAX_CONCURRENT_HANDSHAKES));
        let accept_task = tokio::spawn(async move {
            loop {
                tokio::select! {
                    biased;
                    res = shutdown_rx.changed() => {
                        if res.is_err() || *shutdown_rx.borrow() {
                            break;
                        }
                    }
                    incoming = accept_endpoint.accept() => {
                        let Some(incoming) = incoming else {
                            break;
                        };
                        let Ok(permit) = handshake_sem.clone().try_acquire_owned() else {
                            debug!("同時ハンドシェイク上限のため接続を拒否しました");
                            continue;
                        };
                        let st = accept_state.clone();
                        tokio::spawn(async move {
                            if let Err(e) = handle_publisher_downstream(incoming, st, permit).await {
                                debug!("下流セッション終了: {e}");
                            }
                        });
                    }
                }
            }
        });

        info!(
            channel = %channel_id.short(),
            peer = %my_peer_id.short(),
            privacy = ?config.privacy,
            "PublisherNode を起動しました"
        );

        Ok(PublisherHandle {
            endpoint,
            state,
            shutdown_tx,
            tasks: vec![chat_task, hint_task, accept_task],
        })
    }
}

struct PublisherState {
    signer: ChannelSigner,
    channel_id: ChannelId,
    my_peer_id: PeerId,
    title: String,
    configs: Arc<RwLock<Vec<CodecConfig>>>,
    config: NodeConfig,
    children: ChildRegistry,
    next_group_seq: Arc<Mutex<HashMap<u16, u64>>>,
    next_chat_seq: Arc<AtomicU64>,
    groups_published: Arc<AtomicU64>,
    chats_delivered: Arc<AtomicU64>,
    events_tx: broadcast::Sender<NodeEvent>,
    chat_in_tx: mpsc::Sender<(PeerId, String, String)>,
    chat_rate_limiter: std::sync::Mutex<ChatRateLimiter>,
    seen_chat_post_sigs: std::sync::Mutex<BoundedSigSet>,
    moderation: std::sync::Mutex<ModerationState>,
}

/// `ChatPost` タイムスタンプ許容ずれ（±5 分）。
pub(crate) const CHAT_POST_MAX_SKEW_US: u64 = 300_000_000;

/// `ChatPost` タイムスタンプが許容窓内かを検証する。
pub(crate) fn is_chat_post_timestamp_valid(timestamp_us: u64) -> bool {
    let now = now_unix_us();
    now.abs_diff(timestamp_us) <= CHAT_POST_MAX_SKEW_US
}

/// リプレイ防止用の有界署名重複排除セット。
struct BoundedSigSet {
    set: HashSet<[u8; 64]>,
    order: VecDeque<[u8; 64]>,
    capacity: usize,
}

impl BoundedSigSet {
    fn new(capacity: usize) -> Self {
        Self {
            set: HashSet::new(),
            order: VecDeque::new(),
            capacity: capacity.max(1),
        }
    }

    fn insert(&mut self, sig: [u8; 64]) -> bool {
        if !self.set.insert(sig) {
            return false;
        }
        self.order.push_back(sig);
        while self.order.len() > self.capacity {
            if let Some(old) = self.order.pop_front() {
                self.set.remove(&old);
            }
        }
        true
    }
}

/// ピア単位のスライディングウィンドウ型チャットレート制限。
pub(crate) struct ChatRateLimiter {
    peers: HashMap<PeerId, VecDeque<Instant>>,
}

impl ChatRateLimiter {
    const WINDOW: Duration = Duration::from_secs(5);
    const MAX_PER_WINDOW: usize = 5;
    const MAX_TRACKED_PEERS: usize = 256;

    pub(crate) fn new() -> Self {
        Self {
            peers: HashMap::new(),
        }
    }

    pub(crate) fn allow(&mut self, peer_id: PeerId) -> bool {
        let now = Instant::now();
        if !self.peers.contains_key(&peer_id) && self.peers.len() >= Self::MAX_TRACKED_PEERS {
            self.peers.retain(|_, q| {
                while let Some(&front) = q.front() {
                    if now.duration_since(front) >= Self::WINDOW {
                        q.pop_front();
                    } else {
                        break;
                    }
                }
                !q.is_empty()
            });
            if self.peers.len() >= Self::MAX_TRACKED_PEERS {
                if let Some(evict_key) = self.peers.keys().next().copied() {
                    self.peers.remove(&evict_key);
                }
            }
        }

        let history = self.peers.entry(peer_id).or_default();
        while let Some(&front) = history.front() {
            if now.duration_since(front) >= Self::WINDOW {
                history.pop_front();
            } else {
                break;
            }
        }
        if history.len() >= Self::MAX_PER_WINDOW {
            return false;
        }
        history.push_back(now);
        true
    }
}

impl PublisherState {
    async fn broadcast_signed_chat(
        &self,
        sender: PeerId,
        sender_name: String,
        text: String,
    ) -> Result<()> {
        let trimmed = text.trim();
        if trimmed.is_empty() {
            return Ok(());
        }
        if trimmed.len() > MAX_CHAT_TEXT_BYTES {
            return Err(anyhow!("チャット本文が上限 ({MAX_CHAT_TEXT_BYTES} bytes) を超過しています"));
        }
        let name = if sender_name.trim().is_empty() {
            sender.short()
        } else if sender_name.len() > MAX_SENDER_NAME_BYTES {
            return Err(anyhow!("投稿者名が上限 ({MAX_SENDER_NAME_BYTES} bytes) を超過しています"));
        } else {
            sender_name.trim().to_string()
        };

        let seq = self.next_chat_seq.fetch_add(1, Ordering::Relaxed);
        let msg = self
            .signer
            .sign_chat(seq, sender, name, trimmed.to_string(), now_unix_us());

        self.chats_delivered.fetch_add(1, Ordering::Relaxed);
        let _ = self.events_tx.send(NodeEvent::Chat(msg.clone()));
        self.children.broadcast_chat(msg).await;
        Ok(())
    }
}

/// 起動済み配信ノードの操作ハンドル。
pub struct PublisherHandle {
    endpoint: Endpoint,
    state: Arc<PublisherState>,
    shutdown_tx: tokio::sync::watch::Sender<bool>,
    tasks: Vec<JoinHandle<()>>,
}

impl PublisherHandle {
    /// チャンネル識別子（Ed25519 公開鍵）を返す。
    pub fn channel_id(&self) -> ChannelId {
        self.state.channel_id
    }

    /// 配信ノード自身の `PeerId` を返す。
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

    /// 接続中の各子ピアのプライバシー安全な経路サマリを返す（生 IP 非含有）。
    pub async fn child_paths(&self) -> Vec<(PeerId, ConnectionPathSummary)> {
        self.state.children.child_paths().await
    }

    /// 招待チケット（生 IP 非含有）を生成する。
    pub fn invite_ticket(&self) -> InviteTicket {
        let mut ticket = InviteTicket::new(self.state.channel_id);
        if self.state.my_peer_id.0 != self.state.channel_id.0 {
            ticket.entry = Some(self.state.my_peer_id);
        }
        ticket.relay_url = self.state.config.advertised_relay_url();
        ticket.title = Some(self.state.title.clone());
        ticket
    }

    /// 招待チケット URI 文字列を返す。
    pub fn invite_uri(&self) -> Result<String> {
        Ok(self.invite_ticket().to_uri()?)
    }

    /// イベント購読用 Receiver を返す。
    pub fn subscribe_events(&self) -> broadcast::Receiver<NodeEvent> {
        self.state.events_tx.subscribe()
    }

    /// コーデック初期化情報を動的に更新し、旧メディアキャッシュを破棄して全子ピアへ通知する。
    pub async fn update_configs(&self, configs: Vec<CodecConfig>) {
        *self.state.configs.write().await = configs.clone();
        self.state.children.clear_media_cache().await;
        let _ = self
            .state
            .events_tx
            .send(NodeEvent::ConfigsUpdated(configs.clone()));
        self.state
            .children
            .broadcast_control(ControlMessage::ConfigsUpdated { configs })
            .await;
    }

    /// 1 つの `Group` を署名して全下流ピアへ配信する。
    pub async fn publish_group(
        &self,
        track_id: u16,
        kind: TrackKind,
        config_version: u32,
        objects: Vec<MediaObject>,
    ) -> Result<Arc<CompleteGroup>> {
        let group_seq = {
            let mut map = self.state.next_group_seq.lock().await;
            let entry = map.entry(track_id).or_insert(1);
            let current = *entry;
            *entry += 1;
            current
        };

        let header = GroupHeader {
            channel_id: self.state.channel_id,
            track_id,
            kind,
            group_seq,
            config_version,
            created_at_us: now_unix_us(),
        };

        let mut hasher = GroupDigestHasher::new(&header);
        for obj in &objects {
            hasher.update_object(obj);
        }
        let (object_count, digest) = hasher.finalize();
        let trailer = self.state.signer.sign_group_trailer(&header, object_count, digest);

        let group = Arc::new(CompleteGroup {
            header,
            objects,
            trailer,
        });

        self.state.groups_published.fetch_add(1, Ordering::Relaxed);
        let _ = self.state.events_tx.send(NodeEvent::MediaGroup(group.clone()));
        self.state.children.broadcast_group(group.clone()).await;

        Ok(group)
    }

    /// 配信者自身からチャットメッセージを投稿する。
    ///
    /// 暗号学的に偽装不可能な配信者識別のため、`sender` にはチャンネル公開鍵（`ChannelId`）を使用する。
    pub async fn post_chat(
        &self,
        sender_name: impl Into<String>,
        text: impl Into<String>,
    ) -> Result<()> {
        let publisher_sender = PeerId(*self.state.channel_id.as_bytes());
        self.state
            .broadcast_signed_chat(publisher_sender, sender_name.into(), text.into())
            .await
    }

    /// NG ワード一覧を置き換える（大文字・小文字を区別せず部分一致で遮断）。
    pub fn set_ng_words(&self, words: Vec<String>) {
        if let Ok(mut mod_state) = self.state.moderation.lock() {
            mod_state.set_ng_words(words);
        }
    }

    /// 指定ピアを一時的に発言禁止（タイムアウト）にする（`duration_secs == 0` で解除）。
    pub fn timeout_peer(&self, peer_id: PeerId, duration_secs: u64) -> Result<()> {
        if peer_id == self.state.my_peer_id
            || peer_id.as_bytes() == self.state.channel_id.as_bytes()
        {
            return Err(anyhow!("配信者自身をタイムアウトにすることはできません"));
        }
        if let Ok(mut mod_state) = self.state.moderation.lock() {
            mod_state.timeout_peer(peer_id, Duration::from_secs(duration_secs));
        }
        Ok(())
    }

    /// 指定ピアを BAN（永久発言・接続禁止）にし、接続中であれば即座に切断する。
    pub async fn ban_peer(&self, peer_id: PeerId) -> Result<()> {
        if peer_id == self.state.my_peer_id
            || peer_id.as_bytes() == self.state.channel_id.as_bytes()
        {
            return Err(anyhow!("配信者自身を BAN することはできません"));
        }
        if let Ok(mut mod_state) = self.state.moderation.lock() {
            mod_state.ban_peer(peer_id);
        }
        let _ = self.state.children.disconnect_peer(peer_id, b"banned").await;
        Ok(())
    }

    /// 指定ピアの BAN およびタイムアウトを解除する。
    pub fn unban_peer(&self, peer_id: PeerId) {
        if let Ok(mut mod_state) = self.state.moderation.lock() {
            mod_state.unban_peer(peer_id);
        }
    }

    /// 現在のモデレーション状態（NG ワード / タイムアウト / BAN）のスナップショットを返す。
    pub fn moderation_snapshot(&self) -> ModerationSnapshot {
        self.state
            .moderation
            .lock()
            .map(|mut m| m.snapshot())
            .unwrap_or_default()
    }

    /// 現在の統計スナップショットを返す。
    pub async fn stats(&self) -> NodeStats {
        NodeStats {
            connected: true,
            depth: Some(0),
            child_count: self.state.children.child_count().await,
            groups_published_or_received: self.state.groups_published.load(Ordering::Relaxed),
            groups_dropped_backpressure: self.state.children.dropped_groups(),
            groups_reset_expired: self.state.children.reset_expired_groups(),
            groups_skipped_expired: 0,
            video_gop_streams_opened: self.state.children.video_gop_streams_opened(),
            chats_delivered: self.state.chats_delivered.load(Ordering::Relaxed),
            security_violations: 0,
            upstream_path: None,
        }
    }

    /// 有限時間でノードを停止・クリーンアップする。
    pub async fn shutdown(mut self) {
        let _ = self.shutdown_tx.send(true);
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

impl Drop for PublisherHandle {
    fn drop(&mut self) {
        let _ = self.shutdown_tx.send(true);
        for task in &self.tasks {
            task.abort();
        }
    }
}

async fn handle_publisher_downstream(
    incoming: iroh::endpoint::Incoming,
    state: Arc<PublisherState>,
    handshake_permit: OwnedSemaphorePermit,
) -> Result<()> {
    let conn = tokio::time::timeout(state.config.handshake_timeout, incoming)
        .await
        .context("下流接続ハンドシェイクがタイムアウトしました")??;
    let remote_id = endpoint_id_to_peer_id(conn.remote_id());

    let (mut ctrl_send, mut ctrl_recv) = tokio::time::timeout(state.config.handshake_timeout, conn.accept_bi())
        .await
        .context("Control ストリーム受付がタイムアウトしました")??;
    let _ = ctrl_send.set_priority(PRIORITY_CONTROL);

    let hello = tokio::time::timeout(state.config.handshake_timeout, read_control(&mut ctrl_recv))
        .await
        .context("Hello 受信がタイムアウトしました")??;

    let (peer_id, relay_only, want_relay) = match hello {
        ControlMessage::Hello {
            protocol_version,
            peer_id,
            channel_id,
            relay_only,
            want_relay,
            ancestors,
        } => {
            if protocol_version != PROTOCOL_VERSION {
                let _ = write_control(
                    &mut ctrl_send,
                    &ControlMessage::Bye {
                        code: 1,
                        reason: format!("未対応バージョン: {protocol_version}"),
                    },
                )
                .await;
                return Err(anyhow!("未対応プロトコルバージョン: {protocol_version}"));
            }
            if channel_id != state.channel_id {
                let _ = write_control(
                    &mut ctrl_send,
                    &ControlMessage::Bye {
                        code: 2,
                        reason: "ChannelId が一致しません".into(),
                    },
                )
                .await;
                return Err(anyhow!("ChannelId 不一致"));
            }
            if ancestors.len() > MAX_ANCESTOR_HOPS || ancestors.contains(&state.my_peer_id) {
                let _ = write_control(
                    &mut ctrl_send,
                    &ControlMessage::Bye {
                        code: 3,
                        reason: "リレーループまたはホップ上限超過を検出しました".into(),
                    },
                )
                .await;
                return Err(anyhow!("ループ検出"));
            }
            if peer_id != remote_id {
                let _ = write_control(
                    &mut ctrl_send,
                    &ControlMessage::Bye {
                        code: 4,
                        reason: "PeerId と TLS 認証鍵が一致しません".into(),
                    },
                )
                .await;
                return Err(anyhow!("PeerId なりすまし検出"));
            }
            let is_banned = state
                .moderation
                .lock()
                .map(|m| m.is_banned(remote_id))
                .unwrap_or(false);
            if is_banned {
                let _ = write_control(
                    &mut ctrl_send,
                    &ControlMessage::Bye {
                        code: 5,
                        reason: "このチャンネルでは接続が制限されています".into(),
                    },
                )
                .await;
                return Err(anyhow!("BAN 済みピアからの接続を拒否しました"));
            }
            (peer_id, relay_only, want_relay)
        }
        other => {
            return Err(anyhow!("想定外の初期メッセージ: {:?}", other));
        }
    };

    let hint = PeerHint {
        peer_id,
        depth: 1,
        relay_only: relay_only || state.config.privacy == PrivacyMode::RelayOnly && !want_relay,
        relay_url: state.config.advertised_relay_url(),
    };

    let Some((ctrl_rx, video_rx, audio_rx)) = state.children.try_register(hint.clone(), conn.clone()).await else {
        // 容量上限のため既存の子ピア（リレー候補）へ Redirect する。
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

    let configs = state.configs.read().await.clone();
    let hints = state.children.peer_hints(Some(peer_id), MAX_PEER_HINTS).await;
    write_control(
        &mut ctrl_send,
        &ControlMessage::Welcome {
            peer_id: state.my_peer_id,
            channel_id: state.channel_id,
            title: state.title.clone(),
            depth: 0,
            configs,
            hints,
        },
    )
    .await?;
    // ハンドシェイク完了後はスロットを即座に返却する。
    drop(handshake_permit);

    // 新しいリレー可能子が参加したら、他の既存子にもバックアップ親候補を通知する。
    if want_relay {
        let updated = state.children.peer_hints(None, MAX_PEER_HINTS).await;
        state
            .children
            .broadcast_control(ControlMessage::PeerHints { hints: updated })
            .await;
    }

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

    info!(peer = %peer_id.short(), want_relay, "下流ピアが接続しました");

    // 下流からの Control / ChatPost 受信ループ
    loop {
        match read_control(&mut ctrl_recv).await {
            Ok(ControlMessage::ChatPost {
                sender,
                sender_name,
                text,
                timestamp_us,
                signature,
            }) => {
                // 配信者鍵（ChannelId）と同じ PeerId のなりすまし投稿は拒否する。
                if sender.as_bytes() == state.channel_id.as_bytes() {
                    continue;
                }
                if text.trim().is_empty()
                    || text.len() > MAX_CHAT_TEXT_BYTES
                    || sender_name.len() > MAX_SENDER_NAME_BYTES
                {
                    continue;
                }
                if !is_chat_post_timestamp_valid(timestamp_us) {
                    debug!(peer = %sender.short(), "タイムスタンプ範囲外のため投稿を破棄しました");
                    continue;
                }
                if let Err(e) = verify_chat_post(
                    state.channel_id,
                    sender,
                    &sender_name,
                    &text,
                    timestamp_us,
                    &signature,
                ) {
                    debug!(peer = %sender.short(), "ChatPost 署名検証失敗のため破棄: {e}");
                    continue;
                }
                let is_fresh = state
                    .seen_chat_post_sigs
                    .lock()
                    .map(|mut s| s.insert(signature))
                    .unwrap_or(false);
                if !is_fresh {
                    debug!(peer = %sender.short(), "リプレイ投稿を破棄しました");
                    continue;
                }
                // 署名検証済みの真の投稿者（マルチホップの孫ピア含む）でモデレーションとレート制限を適用。
                let mod_result = state
                    .moderation
                    .lock()
                    .map(|mut m| m.check_chat(sender, &sender_name, &text))
                    .unwrap_or(Err("lock_error"));
                if let Err(reason) = mod_result {
                    debug!(peer = %sender.short(), reason, "モデレーションにより投稿を破棄しました");
                    continue;
                }
                let allowed = state
                    .chat_rate_limiter
                    .lock()
                    .map(|mut rl| rl.allow(sender))
                    .unwrap_or(false);
                if !allowed {
                    debug!(peer = %sender.short(), "チャットレート制限により投稿を破棄しました");
                    continue;
                }
                let _ = state.chat_in_tx.try_send((sender, sender_name, text));
            }
            Ok(ControlMessage::Bye { .. }) => {
                break;
            }
            Ok(ControlMessage::Subscribe { .. }) | Ok(ControlMessage::Unsubscribe { .. }) => {
                // PoC では全トラック購読扱い。
            }
            Ok(_) => {}
            Err(_) => break,
        }
    }

    state.children.remove(peer_id).await;
    writer.abort();
    conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), b"bye");
    info!(peer = %peer_id.short(), "下流ピアが切断しました");
    Ok(())
}
