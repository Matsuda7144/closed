//! `close` プロトコル v1 の非同期 P2P ノード実装（`iroh` / QUIC ベース）。
//!
//! 配信ノード（`PublisherHandle`）と視聴・中継ノード（`SubscriberHandle`）を提供する。

pub mod config;
pub mod endpoint;
pub mod model;
pub mod publisher;
pub mod subscriber;
pub mod wire;

pub use config::{
    ConfigError, DEFAULT_CHILD_VIDEO_PENDING_MAX_BYTES, DEFAULT_VIDEO_CACHE_MAX_BYTES, NodeConfig,
    PrivacyMode, RelaySetting,
};
pub use endpoint::{
    bind_endpoint, endpoint_has_advertised_ip_addrs, endpoint_id_to_peer_id,
    peer_id_to_endpoint_id, summarize_connection_paths,
};
pub use model::{
    AddressBook, CompleteGroup, ConnectionPathSummary, NodeEvent, NodeStats, TransportKind,
    now_unix_us,
};
pub use publisher::{ModerationSnapshot, PublisherHandle, PublisherNode, TimeoutEntry};
pub use subscriber::{SubscriberHandle, SubscriberNode};
