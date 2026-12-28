//! ノード内部・公開イベント用のデータモデル。

use std::collections::HashMap;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use close_protocol::{ChatMessage, CodecConfig, GroupHeader, GroupTrailer, MediaObject, PeerHint, PeerId};
use iroh::EndpointAddr;
use tokio::sync::RwLock;

/// 検証済みまたは配信前の完全な 1 `Group`。
#[derive(Debug, Clone)]
pub struct CompleteGroup {
    pub header: GroupHeader,
    pub objects: Vec<MediaObject>,
    pub trailer: GroupTrailer,
}

/// プライバシー安全な接続経路種別（生 IP アドレスは保持しない）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum TransportKind {
    /// UDP ホールパンチング等による直接 IP 経路。
    Direct,
    /// 暗号化ブラインドリレー経由の経路。
    Relay,
    /// 未確定。
    #[default]
    Unknown,
}

/// プライバシー安全な接続経路サマリ（生 IP アドレスを含まない）。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ConnectionPathSummary {
    pub selected: TransportKind,
    pub has_ip_path: bool,
    pub has_relay_path: bool,
    pub rtt_ms: Option<u64>,
}

/// 購読者・配信者が受け取る制御／メディア／チャットイベント。
#[derive(Debug, Clone)]
pub enum NodeEvent {
    /// 上流ピアへの接続が完了した。
    Connected {
        parent: PeerId,
        depth: u16,
        title: String,
        configs: Vec<CodecConfig>,
    },
    /// 署名検証済み（またはローカル生成）のメディア Group。
    MediaGroup(Arc<CompleteGroup>),
    /// 配信者署名済みのチャットメッセージ。
    Chat(ChatMessage),
    /// バックアップ親候補一覧が更新された。
    PeerHintsUpdated(Vec<PeerHint>),
    /// 配信者からコーデック初期化情報が更新された。
    ConfigsUpdated(Vec<CodecConfig>),
    /// 上流接続の経路・RTT 情報が更新された（生 IP 非含有）。
    PathUpdated(ConnectionPathSummary),
    /// 容量上限等により別ピアへリダイレクトされた。
    Redirected { to: PeerId },
    /// 上流切断または異常検知によりフェイルオーバーを開始した。
    FailoverStarted { reason: String },
    /// 署名不正や上限超過などのセキュリティ異常を検知した。
    SecurityViolation { peer: PeerId, reason: String },
    /// 上流接続が終了し、再接続先が尽きた。
    UpstreamClosed { reason: String },
}

/// ノードの稼働統計スナップショット。
#[derive(Debug, Clone, Default)]
pub struct NodeStats {
    pub connected: bool,
    pub depth: Option<u16>,
    pub child_count: usize,
    pub groups_published_or_received: u64,
    pub groups_dropped_backpressure: u64,
    /// 送信途中で古い Video Group を `RESET_STREAM` 破棄した回数。
    pub groups_reset_expired: u64,
    /// 受信側で遅延到着の古い Video Group を `STOP_SENDING` スキップした回数。
    pub groups_skipped_expired: u64,
    /// 送信側でオープンした Video GOP 単方向ストリーム数（1 GOP = 1 ストリームの計測用）。
    pub video_gop_streams_opened: u64,
    pub chats_delivered: u64,
    pub security_violations: u64,
    /// 上流接続の経路サマリ（生 IP 非含有）。
    pub upstream_path: Option<ConnectionPathSummary>,
}

/// ローカルテストや直接アドレス解決のための任意 `PeerId -> EndpointAddr` レジストリ。
///
/// 通常のインターネット環境（`RelaySetting::DefaultN0` 等）では不要であり、
/// `RelaySetting::Disabled` のローカル E2E テストでの名前解決に用いる。
#[derive(Clone, Default)]
pub struct AddressBook {
    inner: Arc<RwLock<HashMap<PeerId, EndpointAddr>>>,
}

impl AddressBook {
    /// 新しい空のアドレス帳を作成する。
    pub fn new() -> Self {
        Self::default()
    }

    /// ピアの `EndpointAddr` を登録する。
    pub async fn insert(&self, peer_id: PeerId, addr: EndpointAddr) {
        self.inner.write().await.insert(peer_id, addr);
    }

    /// 登録済みの `EndpointAddr` を取得する。
    pub async fn get(&self, peer_id: PeerId) -> Option<EndpointAddr> {
        self.inner.read().await.get(&peer_id).cloned()
    }
}

/// 現在の Unix 時刻をマイクロ秒で返す。
pub fn now_unix_us() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_micros() as u64
}
