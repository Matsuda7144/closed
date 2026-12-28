//! ノード設定（プライバシーモード・リレー設定・リソース上限）。

use std::time::Duration;

use thiserror::Error;

/// IP 保護モード（ADR-0002）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PrivacyMode {
    /// 標準モード：UDP ホールパンチングによる直接 P2P を優先し、不可時のみリレーへフォールバック。
    Standard,
    /// IP 秘匿モード：`clear_ip_transports()` で直接 IP を無効化し、ブラインドリレー経由のみで通信。
    RelayOnly,
}

/// `iroh` のリレーサーバー設定。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RelaySetting {
    /// `iroh` 標準（number0）の公開リレーとディスカバリを利用する。
    DefaultN0,
    /// 自前または指定 URL の `iroh-relay` のみを利用する。
    Custom(String),
    /// リレーを完全に無効化する（主にローカルテスト用）。
    Disabled,
}

/// 設定検証エラー。
#[derive(Debug, Error)]
pub enum ConfigError {
    #[error("PrivacyMode::RelayOnly では RelaySetting::Disabled を指定できません")]
    RelayOnlyWithoutRelay,

    #[error("カスタムリレー URL が不正です: {0}")]
    InvalidRelayUrl(String),
}

/// 途中参加用に保持する映像 GOP キャッシュの既定最大バイト数（16 MiB）。
pub const DEFAULT_VIDEO_CACHE_MAX_BYTES: usize = 16 * 1024 * 1024;
/// 子ピア送信タスクの映像 `pending` キュー既定最大バイト数（キャッシュ上限の 2 倍 = 32 MiB）。
pub const DEFAULT_CHILD_VIDEO_PENDING_MAX_BYTES: usize = 32 * 1024 * 1024;

/// 配信／中継／視聴ノードの共通設定。
#[derive(Debug, Clone)]
pub struct NodeConfig {
    /// 2 段階 IP 保護モード。
    pub privacy: PrivacyMode,
    /// リレーサーバー設定。
    pub relay: RelaySetting,
    /// 同時に受け入れる最大下流子ピア数（0 = 視聴のみ、1 以上 = リレー可能）。
    pub max_children: usize,
    /// 途中参加（Late Join）用に保持する非映像トラックあたりの最大 Group 数。
    pub group_cache_capacity: usize,
    /// 途中参加用に保持する映像トラック 1 GOP あたりの最大バイト数。
    pub video_cache_max_bytes: usize,
    /// 各子ピアへの有界送信キュー容量（映像チャネルは最低 256 件を確保）。
    pub child_queue_capacity: usize,
    /// 各子ピアの映像送信 `pending` バッファ最大バイト数。
    pub child_video_pending_max_bytes: usize,
    /// 途中参加時に送出する直近チャット履歴の最大件数。
    pub chat_history_capacity: usize,
    /// `Redirect` を自動追従する最大回数。
    pub max_redirects: usize,
    /// ハンドシェイクタイムアウト。
    pub handshake_timeout: Duration,
    /// `PeerHints` の定期送信間隔。
    pub hint_interval: Duration,
    /// 決定論的テスト専用：Group 内の各 `MediaObject` 送信間に挟む任意待機（通常運用は `None`）。
    pub test_object_pacing: Option<Duration>,
}

impl Default for NodeConfig {
    fn default() -> Self {
        Self {
            privacy: PrivacyMode::Standard,
            relay: RelaySetting::DefaultN0,
            max_children: 4,
            group_cache_capacity: 2,
            video_cache_max_bytes: DEFAULT_VIDEO_CACHE_MAX_BYTES,
            child_queue_capacity: 8,
            child_video_pending_max_bytes: DEFAULT_CHILD_VIDEO_PENDING_MAX_BYTES,
            chat_history_capacity: 32,
            max_redirects: 8,
            handshake_timeout: Duration::from_secs(10),
            hint_interval: Duration::from_secs(5),
            test_object_pacing: None,
        }
    }
}

impl NodeConfig {
    /// 設定の整合性を検証する。
    pub fn validate(&self) -> Result<(), ConfigError> {
        if self.privacy == PrivacyMode::RelayOnly && self.relay == RelaySetting::Disabled {
            return Err(ConfigError::RelayOnlyWithoutRelay);
        }
        if let RelaySetting::Custom(url_str) = &self.relay {
            let parsed = url::Url::parse(url_str)
                .map_err(|e| ConfigError::InvalidRelayUrl(e.to_string()))?;
            if matches!(
                parsed.host(),
                Some(url::Host::Ipv4(_) | url::Host::Ipv6(_))
            ) {
                return Err(ConfigError::InvalidRelayUrl(
                    "生 IP アドレスを含むリレー URL は許可されていません".into(),
                ));
            }
            let is_https = parsed.scheme() == "https";
            let is_local_http =
                parsed.scheme() == "http" && parsed.host_str() == Some("localhost");
            if !is_https && !is_local_http {
                return Err(ConfigError::InvalidRelayUrl(
                    "https://（または開発用 http://localhost）スキームが必要です".into(),
                ));
            }
        }
        Ok(())
    }

    /// このノードの `RelaySetting` から公開してよいカスタムリレー URL を返す。
    pub fn advertised_relay_url(&self) -> Option<String> {
        match &self.relay {
            RelaySetting::Custom(url) => Some(url.clone()),
            _ => None,
        }
    }
}
