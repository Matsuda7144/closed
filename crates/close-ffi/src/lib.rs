//! `close` プロトコル v1 の C ABI 動的ライブラリ（`close_core.dll`）。
//!
//! すべてのエクスポート関数は `std::panic::catch_unwind` で保護され、
//! Rust パニックを絶対に FFI 境界の外へ漏らさない。
//! コールバックに渡されるポインタはコールバック実行中のみ有効である。

use std::cell::RefCell;
use std::collections::HashMap;
use std::ffi::c_void;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::ptr;
use std::slice;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use close_node::{
    AddressBook, ConnectionPathSummary, ModerationSnapshot, NodeConfig, NodeEvent, NodeStats,
    PrivacyMode, PublisherHandle, PublisherNode, RelaySetting, SubscriberHandle, SubscriberNode,
    TransportKind,
};
use close_protocol::{
    ChannelSigner, CodecConfig, InviteTicket, MediaObject, PeerId, TrackKind,
};
use serde::{Deserialize, Serialize};
use tokio::runtime::Runtime;
use tokio::task::JoinHandle;

/// FFI ステータスコード：成功。
pub const CLOSE_OK: i32 = 0;
/// FFI ステータスコード：引数不正（ヌルポインタや UTF-8 / JSON 不正）。
pub const CLOSE_ERR_INVALID_ARG: i32 = -1;
/// FFI ステータスコード：実行時エラー。
pub const CLOSE_ERR_RUNTIME: i32 = -2;
/// FFI ステータスコード：内部パニックを捕捉。
pub const CLOSE_ERR_PANIC: i32 = -99;

thread_local! {
    static LAST_ERROR: RefCell<String> = const { RefCell::new(String::new()) };
}

fn set_last_error(msg: impl Into<String>) {
    LAST_ERROR.with(|slot| {
        *slot.borrow_mut() = msg.into();
    });
}

fn run_ffi<F: FnOnce() -> Result<(), (i32, String)>>(f: F) -> i32 {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(())) => {
            set_last_error("");
            CLOSE_OK
        }
        Ok(Err((code, msg))) => {
            set_last_error(msg);
            code
        }
        Err(_) => {
            set_last_error("Rust 内部でパニックが発生しました");
            CLOSE_ERR_PANIC
        }
    }
}

unsafe fn read_utf8<'a>(ptr: *const u8, len: usize, field: &str) -> Result<&'a str, (i32, String)> {
    if len == 0 {
        return Ok("");
    }
    if ptr.is_null() {
        return Err((CLOSE_ERR_INVALID_ARG, format!("{field} が null です")));
    }
    let bytes = unsafe { slice::from_raw_parts(ptr, len) };
    std::str::from_utf8(bytes)
        .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("{field} が不正な UTF-8 です: {e}")))
}

unsafe fn write_owned_bytes(
    data: Vec<u8>,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> Result<(), (i32, String)> {
    if out_ptr.is_null() || out_len.is_null() {
        return Err((CLOSE_ERR_INVALID_ARG, "出力ポインタが null です".into()));
    }
    let boxed = data.into_boxed_slice();
    let len = boxed.len();
    let ptr = Box::into_raw(boxed) as *mut u8;
    unsafe {
        *out_ptr = ptr;
        *out_len = len;
    }
    Ok(())
}

/// メディアフレーム受信コールバック（Data Plane）。
/// `data_ptr` はコールバック実行中のみ有効。
pub type CloseOnMediaObjectFn = Option<
    extern "C" fn(
        user_data: *mut c_void,
        track_id: u16,
        track_kind: u8,
        group_seq: u64,
        object_seq: u32,
        pts_us: i64,
        dts_us: i64,
        flags: u8,
        data_ptr: *const u8,
        data_len: usize,
    ),
>;

/// 制御・チャット・経路イベント受信コールバック（Control Plane: UTF-8 JSON）。
/// `json_ptr` はコールバック実行中のみ有効。
pub type CloseOnEventJsonFn = Option<
    extern "C" fn(
        user_data: *mut c_void,
        json_ptr: *const u8,
        json_len: usize,
    ),
>;

/// コールバック関数と `user_data` を別スレッドへ安全に送るためのラッパー。
#[derive(Clone, Copy)]
struct SendPtr(*mut c_void);
unsafe impl Send for SendPtr {}
unsafe impl Sync for SendPtr {}

/// 共有 Tokio ランタイムおよびローカルテスト用 `AddressBook` ハンドル。
pub struct CloseRuntimeHandle {
    rt: Arc<Runtime>,
    address_book: AddressBook,
}

/// ライブ配信時にフレームを低遅延ミニチャンク／GOP 単位で束ねるアセンブラ。
struct PendingTrack {
    kind: TrackKind,
    config_version: u32,
    objects: Vec<MediaObject>,
    started_at: Instant,
}

struct LiveGroupAssembler {
    tracks: HashMap<u16, PendingTrack>,
}

impl LiveGroupAssembler {
    const MAX_TRACKS: usize = 16;

    fn new() -> Self {
        Self {
            tracks: HashMap::new(),
        }
    }

    /// 1 フレームを追加し、送出すべき過去チャンクがあれば返す。
    fn push(
        &mut self,
        track_id: u16,
        kind: TrackKind,
        config_version: u32,
        is_group_start: bool,
        mut obj: MediaObject,
    ) -> Result<Vec<(u16, TrackKind, u32, Vec<MediaObject>)>, (i32, String)> {
        if !self.tracks.contains_key(&track_id) && self.tracks.len() >= Self::MAX_TRACKS {
            return Err((
                CLOSE_ERR_INVALID_ARG,
                format!("トラック数が上限 ({}) を超過しています", Self::MAX_TRACKS),
            ));
        }
        let mut ready = Vec::new();
        if is_group_start {
            if let Some(prev) = self.tracks.remove(&track_id) {
                if !prev.objects.is_empty() {
                    ready.push((track_id, prev.kind, prev.config_version, prev.objects));
                }
            }
        }

        let entry = self.tracks.entry(track_id).or_insert_with(|| PendingTrack {
            kind,
            config_version,
            objects: Vec::new(),
            started_at: Instant::now(),
        });
        entry.kind = kind;
        entry.config_version = config_version;
        obj.object_seq = entry.objects.len() as u32;
        entry.objects.push(obj);

        let (max_objs, max_age) = match kind {
            TrackKind::Video => (4, Duration::from_millis(60)),
            TrackKind::Audio => (3, Duration::from_millis(60)),
            _ => (1, Duration::from_millis(50)),
        };

        // キーフレーム到着時は 1 コマ目を最速で届けるため即座にフラッシュする。
        let flush_now = is_group_start
            || entry.objects.len() >= max_objs
            || entry.started_at.elapsed() >= max_age;

        if flush_now {
            if let Some(flushed) = self.tracks.remove(&track_id) {
                ready.push((track_id, flushed.kind, flushed.config_version, flushed.objects));
            }
        }
        Ok(ready)
    }

    /// 保留中の全トラックを即座にフラッシュする。
    fn flush_all(&mut self) -> Vec<(u16, TrackKind, u32, Vec<MediaObject>)> {
        let mut out = Vec::new();
        for (track_id, pending) in self.tracks.drain() {
            if !pending.objects.is_empty() {
                out.push((track_id, pending.kind, pending.config_version, pending.objects));
            }
        }
        out
    }
}

/// 配信ノードハンドル。
pub struct ClosePublisherHandle {
    rt: Arc<Runtime>,
    pub_handle: Option<PublisherHandle>,
    assembler: Mutex<LiveGroupAssembler>,
    event_stop_tx: tokio::sync::watch::Sender<bool>,
    event_task: Option<JoinHandle<()>>,
}

/// 視聴・中継ノードハンドル。
pub struct CloseSubscriberHandle {
    rt: Arc<Runtime>,
    sub_handle: Option<SubscriberHandle>,
    event_stop_tx: tokio::sync::watch::Sender<bool>,
    event_task: Option<JoinHandle<()>>,
}

// ---------------------------------------------------------------------------
// JSON DTO（Control Plane のみ。生 IP は一切含めない）
// ---------------------------------------------------------------------------

#[derive(Debug, Deserialize)]
struct FfiCodecConfigDto {
    track_id: u16,
    kind: u8,
    codec_id: String,
    #[serde(default = "default_config_version")]
    config_version: u32,
    #[serde(default)]
    config_bytes: Vec<u8>,
    width: Option<u32>,
    height: Option<u32>,
    sample_rate: Option<u32>,
    channels: Option<u16>,
}

fn default_config_version() -> u32 {
    1
}

#[derive(Debug, Serialize)]
struct FfiCodecConfigOutDto {
    track_id: u16,
    kind: u8,
    codec_id: String,
    config_version: u32,
    config_bytes: Vec<u8>,
    width: Option<u32>,
    height: Option<u32>,
    sample_rate: Option<u32>,
    channels: Option<u16>,
}

#[derive(Debug, Deserialize)]
struct FfiNodeConfigDto {
    #[serde(default)]
    title: String,
    #[serde(default = "default_privacy")]
    privacy: String,
    #[serde(default = "default_relay")]
    relay: String,
    relay_url: Option<String>,
    #[serde(default = "default_max_children")]
    max_children: usize,
    #[serde(default)]
    configs: Vec<FfiCodecConfigDto>,
}

fn default_privacy() -> String {
    "standard".into()
}

fn default_relay() -> String {
    "default_n0".into()
}

fn default_max_children() -> usize {
    4
}

#[derive(Debug, Serialize)]
struct FfiPublisherInfoDto {
    channel_id: String,
    peer_id: String,
    ticket_uri: String,
    advertised_ip: bool,
}

#[derive(Debug, Serialize)]
struct FfiPathSummaryDto {
    selected: &'static str,
    has_ip_path: bool,
    has_relay_path: bool,
    rtt_ms: Option<u64>,
}

#[derive(Debug, Serialize)]
struct FfiTimeoutEntryDto {
    peer_id: String,
    remaining_secs: u64,
}

#[derive(Debug, Serialize)]
struct FfiModerationSnapshotDto {
    ng_words: Vec<String>,
    timeouts: Vec<FfiTimeoutEntryDto>,
    banned_peers: Vec<String>,
}

fn moderation_to_dto(snap: ModerationSnapshot) -> FfiModerationSnapshotDto {
    FfiModerationSnapshotDto {
        ng_words: snap.ng_words,
        timeouts: snap
            .timeouts
            .into_iter()
            .map(|t| FfiTimeoutEntryDto {
                peer_id: t.peer_id.to_base32(),
                remaining_secs: t.remaining_secs,
            })
            .collect(),
        banned_peers: snap.banned_peers.into_iter().map(|p| p.to_base32()).collect(),
    }
}

#[derive(Debug, Serialize)]
struct FfiStatsDto {
    connected: bool,
    depth: Option<u16>,
    child_count: usize,
    groups_published_or_received: u64,
    groups_dropped_backpressure: u64,
    groups_reset_expired: u64,
    groups_skipped_expired: u64,
    chats_delivered: u64,
    security_violations: u64,
    upstream_path: Option<FfiPathSummaryDto>,
}

#[derive(Debug, Serialize)]
#[serde(tag = "type", rename_all = "snake_case")]
enum FfiEventDto {
    Connected {
        parent: String,
        depth: u16,
        title: String,
        configs: Vec<FfiCodecConfigOutDto>,
    },
    ConfigsUpdated {
        configs: Vec<FfiCodecConfigOutDto>,
    },
    Chat {
        chat_seq: u64,
        sender: String,
        sender_name: String,
        text: String,
        timestamp_us: u64,
        is_publisher: bool,
    },
    PathUpdated {
        path: FfiPathSummaryDto,
    },
    Redirected {
        to: String,
    },
    FailoverStarted {
        reason: String,
    },
    SecurityViolation {
        peer: String,
        reason: String,
    },
    UpstreamClosed {
        reason: String,
    },
}

fn track_kind_from_u8(v: u8) -> Result<TrackKind, (i32, String)> {
    match v {
        1 => Ok(TrackKind::Video),
        2 => Ok(TrackKind::Audio),
        3 => Ok(TrackKind::Chat),
        4 => Ok(TrackKind::Metadata),
        other => Err((CLOSE_ERR_INVALID_ARG, format!("未知の track_kind: {other}"))),
    }
}

fn track_kind_to_u8(kind: TrackKind) -> u8 {
    match kind {
        TrackKind::Video => 1,
        TrackKind::Audio => 2,
        TrackKind::Chat => 3,
        TrackKind::Metadata => 4,
    }
}

fn dto_to_codec_config(dto: FfiCodecConfigDto) -> Result<CodecConfig, (i32, String)> {
    Ok(CodecConfig {
        track_id: dto.track_id,
        kind: track_kind_from_u8(dto.kind)?,
        codec_id: dto.codec_id,
        config_version: dto.config_version,
        config_bytes: dto.config_bytes,
        width: dto.width,
        height: dto.height,
        sample_rate: dto.sample_rate,
        channels: dto.channels,
    })
}

fn codec_config_to_dto(cfg: &CodecConfig) -> FfiCodecConfigOutDto {
    FfiCodecConfigOutDto {
        track_id: cfg.track_id,
        kind: track_kind_to_u8(cfg.kind),
        codec_id: cfg.codec_id.clone(),
        config_version: cfg.config_version,
        config_bytes: cfg.config_bytes.clone(),
        width: cfg.width,
        height: cfg.height,
        sample_rate: cfg.sample_rate,
        channels: cfg.channels,
    }
}

fn path_to_dto(p: &ConnectionPathSummary) -> FfiPathSummaryDto {
    FfiPathSummaryDto {
        selected: match p.selected {
            TransportKind::Direct => "direct",
            TransportKind::Relay => "relay",
            TransportKind::Unknown => "unknown",
        },
        has_ip_path: p.has_ip_path,
        has_relay_path: p.has_relay_path,
        rtt_ms: p.rtt_ms,
    }
}

fn stats_to_dto(st: NodeStats) -> FfiStatsDto {
    FfiStatsDto {
        connected: st.connected,
        depth: st.depth,
        child_count: st.child_count,
        groups_published_or_received: st.groups_published_or_received,
        groups_dropped_backpressure: st.groups_dropped_backpressure,
        groups_reset_expired: st.groups_reset_expired,
        groups_skipped_expired: st.groups_skipped_expired,
        chats_delivered: st.chats_delivered,
        security_violations: st.security_violations,
        upstream_path: st.upstream_path.as_ref().map(path_to_dto),
    }
}

fn parse_node_config(dto: &FfiNodeConfigDto) -> Result<(NodeConfig, bool), (i32, String)> {
    let privacy = match dto.privacy.as_str() {
        "standard" => PrivacyMode::Standard,
        "relay_only" => PrivacyMode::RelayOnly,
        other => {
            return Err((
                CLOSE_ERR_INVALID_ARG,
                format!("未知の privacy モード: {other}"),
            ));
        }
    };
    let (relay, is_local_disabled) = match dto.relay.as_str() {
        "default_n0" => (RelaySetting::DefaultN0, false),
        "custom" => {
            let url = dto
                .relay_url
                .clone()
                .filter(|s| !s.trim().is_empty())
                .ok_or_else(|| {
                    (
                        CLOSE_ERR_INVALID_ARG,
                        "relay='custom' の場合は relay_url が必須です".into(),
                    )
                })?;
            (RelaySetting::Custom(url), false)
        }
        "disabled" => (RelaySetting::Disabled, true),
        other => {
            return Err((CLOSE_ERR_INVALID_ARG, format!("未知の relay 設定: {other}")));
        }
    };
    let cfg = NodeConfig {
        privacy,
        relay,
        max_children: dto.max_children,
        ..NodeConfig::default()
    };
    cfg.validate()
        .map_err(|e| (CLOSE_ERR_INVALID_ARG, e.to_string()))?;
    Ok((cfg, is_local_disabled))
}

fn emit_event_json(on_event: CloseOnEventJsonFn, user_data: SendPtr, ev: &FfiEventDto) {
    let Some(cb) = on_event else {
        return;
    };
    if let Ok(json) = serde_json::to_vec(ev) {
        cb(user_data.0, json.as_ptr(), json.len());
    }
}

fn node_event_to_dto(ev: NodeEvent) -> Option<FfiEventDto> {
    match ev {
        NodeEvent::Connected {
            parent,
            depth,
            title,
            configs,
        } => Some(FfiEventDto::Connected {
            parent: parent.to_base32(),
            depth,
            title,
            configs: configs.iter().map(codec_config_to_dto).collect(),
        }),
        NodeEvent::ConfigsUpdated(configs) => Some(FfiEventDto::ConfigsUpdated {
            configs: configs.iter().map(codec_config_to_dto).collect(),
        }),
        NodeEvent::Chat(c) => Some(FfiEventDto::Chat {
            chat_seq: c.chat_seq,
            sender: c.sender.to_base32(),
            sender_name: c.sender_name,
            text: c.text,
            timestamp_us: c.timestamp_us,
            is_publisher: c.sender.as_bytes() == c.channel_id.as_bytes(),
        }),
        NodeEvent::PathUpdated(p) => Some(FfiEventDto::PathUpdated {
            path: path_to_dto(&p),
        }),
        NodeEvent::Redirected { to } => Some(FfiEventDto::Redirected {
            to: to.to_base32(),
        }),
        NodeEvent::FailoverStarted { reason } => Some(FfiEventDto::FailoverStarted { reason }),
        NodeEvent::SecurityViolation { peer, reason } => Some(FfiEventDto::SecurityViolation {
            peer: peer.to_base32(),
            reason,
        }),
        NodeEvent::UpstreamClosed { reason } => Some(FfiEventDto::UpstreamClosed { reason }),
        NodeEvent::MediaGroup(_) | NodeEvent::PeerHintsUpdated(_) => None,
    }
}

// ---------------------------------------------------------------------------
// エクスポート C ABI 関数
// ---------------------------------------------------------------------------

/// 共有 Tokio ランタイムを生成する。
#[unsafe(no_mangle)]
pub extern "C" fn close_runtime_create(out_rt: *mut *mut CloseRuntimeHandle) -> i32 {
    run_ffi(|| {
        if out_rt.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "out_rt が null です".into()));
        }
        let rt = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(4)
            .enable_all()
            .thread_name("close-core")
            .build()
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("Tokio ランタイム作成失敗: {e}")))?;

        let handle = Box::new(CloseRuntimeHandle {
            rt: Arc::new(rt),
            address_book: AddressBook::new(),
        });
        unsafe {
            *out_rt = Box::into_raw(handle);
        }
        Ok(())
    })
}

/// 共有 Tokio ランタイムを解放する。
#[unsafe(no_mangle)]
pub extern "C" fn close_runtime_free(rt: *mut CloseRuntimeHandle) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !rt.is_null() {
            unsafe {
                drop(Box::from_raw(rt));
            }
        }
    }));
}

/// 現スレッドで最後に発生したエラーメッセージ（UTF-8）をコピーして返す。
/// 返却されたバッファは `close_bytes_free` で解放すること。
#[unsafe(no_mangle)]
pub extern "C" fn close_last_error_copy(out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    match catch_unwind(AssertUnwindSafe(|| {
        let msg = LAST_ERROR.with(|slot| slot.borrow().clone());
        unsafe { write_owned_bytes(msg.into_bytes(), out_ptr, out_len) }
    })) {
        Ok(Ok(())) => CLOSE_OK,
        Ok(Err((code, _))) => code,
        Err(_) => CLOSE_ERR_PANIC,
    }
}

/// Rust が割り当てたバイトバッファを解放する。
#[unsafe(no_mangle)]
pub extern "C" fn close_bytes_free(ptr: *mut u8, len: usize) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !ptr.is_null() {
            unsafe {
                let _ = Box::from_raw(ptr::slice_from_raw_parts_mut(ptr, len));
            }
        }
    }));
}

/// 配信ノード（Publisher）を起動する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_start(
    rt_ptr: *mut CloseRuntimeHandle,
    config_json_ptr: *const u8,
    config_json_len: usize,
    on_event: CloseOnEventJsonFn,
    user_data: *mut c_void,
    out_pub: *mut *mut ClosePublisherHandle,
) -> i32 {
    run_ffi(|| {
        if rt_ptr.is_null() || out_pub.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "rt または out_pub が null です".into()));
        }
        let rt_handle = unsafe { &*rt_ptr };
        let cfg_str = unsafe { read_utf8(config_json_ptr, config_json_len, "config_json")? };
        let dto: FfiNodeConfigDto = serde_json::from_str(cfg_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("config_json 解析失敗: {e}")))?;
        let (node_cfg, is_local_disabled) = parse_node_config(&dto)?;
        let configs = dto
            .configs
            .into_iter()
            .map(dto_to_codec_config)
            .collect::<Result<Vec<_>, _>>()?;

        let signer = ChannelSigner::generate();
        let title = if dto.title.trim().is_empty() {
            "closed-stream".into()
        } else {
            dto.title
        };
        let book = if is_local_disabled {
            Some(rt_handle.address_book.clone())
        } else {
            None
        };

        let pub_handle = rt_handle
            .rt
            .block_on(PublisherNode::start_with_address_book(
                node_cfg, signer, title, configs, book,
            ))
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("Publisher 起動失敗: {e}")))?;

        let mut events_rx = pub_handle.subscribe_events();
        let (event_stop_tx, mut event_stop_rx) = tokio::sync::watch::channel(false);
        let send_ud = SendPtr(user_data);

        let event_task = rt_handle.rt.spawn(async move {
            loop {
                tokio::select! {
                    biased;
                    res = event_stop_rx.changed() => {
                        if res.is_err() || *event_stop_rx.borrow() {
                            break;
                        }
                    }
                    ev = events_rx.recv() => {
                        match ev {
                            Ok(e) => {
                                if let Some(dto) = node_event_to_dto(e) {
                                    emit_event_json(on_event, send_ud, &dto);
                                }
                            }
                            Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                            Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                        }
                    }
                }
            }
        });

        let wrapped = Box::new(ClosePublisherHandle {
            rt: rt_handle.rt.clone(),
            pub_handle: Some(pub_handle),
            assembler: Mutex::new(LiveGroupAssembler::new()),
            event_stop_tx,
            event_task: Some(event_task),
        });
        unsafe {
            *out_pub = Box::into_raw(wrapped);
        }
        Ok(())
    })
}

/// 配信ノードの識別情報と招待チケット URI を UTF-8 JSON で返す。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_get_info_json(
    pub_ptr: *mut ClosePublisherHandle,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let ticket_uri = pub_h
            .invite_uri()
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("チケット生成失敗: {e}")))?;
        let info = FfiPublisherInfoDto {
            channel_id: pub_h.channel_id().to_base32(),
            peer_id: pub_h.peer_id().to_base32(),
            ticket_uri,
            advertised_ip: pub_h.has_advertised_ip_addrs(),
        };
        let bytes = serde_json::to_vec(&info)
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("JSON 生成失敗: {e}")))?;
        unsafe { write_owned_bytes(bytes, out_ptr, out_len) }
    })
}

/// 配信中のコーデック初期化情報を動的に更新し、下流へ通知する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_set_configs_json(
    pub_ptr: *mut ClosePublisherHandle,
    configs_json_ptr: *const u8,
    configs_json_len: usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let json_str = unsafe { read_utf8(configs_json_ptr, configs_json_len, "configs_json")? };
        let dtos: Vec<FfiCodecConfigDto> = serde_json::from_str(json_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("configs_json 解析失敗: {e}")))?;
        let configs = dtos
            .into_iter()
            .map(dto_to_codec_config)
            .collect::<Result<Vec<_>, _>>()?;

        h.rt.block_on(pub_h.update_configs(configs));
        Ok(())
    })
}

/// 1 つのエンコード済みフレームをアセンブラへ投入し、閾値到達時は即 `publish_group` する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_push_object(
    pub_ptr: *mut ClosePublisherHandle,
    track_id: u16,
    track_kind: u8,
    config_version: u32,
    is_group_start: u8,
    pts_us: i64,
    dts_us: i64,
    flags: u8,
    data_ptr: *const u8,
    data_len: usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        if data_len > 0 && data_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "data_ptr が null です".into()));
        }
        if data_len > close_protocol::MAX_OBJECT_BYTES {
            return Err((
                CLOSE_ERR_INVALID_ARG,
                format!(
                    "data_len が上限 ({}) を超過しています",
                    close_protocol::MAX_OBJECT_BYTES
                ),
            ));
        }
        let kind = track_kind_from_u8(track_kind)?;
        let payload = if data_len == 0 {
            Vec::new()
        } else {
            unsafe { slice::from_raw_parts(data_ptr, data_len) }.to_vec()
        };

        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;

        let obj = MediaObject {
            object_seq: 0,
            pts_us,
            dts_us,
            flags,
            payload,
        };
        let ready = {
            let mut asm = h
                .assembler
                .lock()
                .map_err(|_| (CLOSE_ERR_RUNTIME, "アセンブラロックが破損しています".into()))?;
            asm.push(track_id, kind, config_version, is_group_start != 0, obj)?
        };

        for (tid, tk, cv, objects) in ready {
            h.rt.block_on(pub_h.publish_group(tid, tk, cv, objects))
                .map_err(|e| (CLOSE_ERR_RUNTIME, format!("Group 配信失敗: {e}")))?;
        }
        Ok(())
    })
}

/// 保留中の未送出オブジェクトをすべて即座に `publish_group` する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_flush(pub_ptr: *mut ClosePublisherHandle) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let ready = {
            let mut asm = h
                .assembler
                .lock()
                .map_err(|_| (CLOSE_ERR_RUNTIME, "アセンブラロックが破損しています".into()))?;
            asm.flush_all()
        };
        for (tid, tk, cv, objects) in ready {
            h.rt.block_on(pub_h.publish_group(tid, tk, cv, objects))
                .map_err(|e| (CLOSE_ERR_RUNTIME, format!("Group フラッシュ失敗: {e}")))?;
        }
        Ok(())
    })
}

/// 配信者からチャットを投稿する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_post_chat(
    pub_ptr: *mut ClosePublisherHandle,
    name_ptr: *const u8,
    name_len: usize,
    text_ptr: *const u8,
    text_len: usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let name = unsafe { read_utf8(name_ptr, name_len, "sender_name")? };
        let text = unsafe { read_utf8(text_ptr, text_len, "text")? };
        h.rt.block_on(pub_h.post_chat(name, text))
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("チャット投稿失敗: {e}")))
    })
}

/// 配信ノードの NG ワード一覧を設定する（JSON 文字列配列）。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_set_ng_words_json(
    pub_ptr: *mut ClosePublisherHandle,
    json_ptr: *const u8,
    json_len: usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let json_str = unsafe { read_utf8(json_ptr, json_len, "ng_words_json")? };
        let words: Vec<String> = serde_json::from_str(json_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("ng_words_json 解析失敗: {e}")))?;
        pub_h.set_ng_words(words);
        Ok(())
    })
}

/// 指定ピアを一時的にタイムアウト（発言禁止）にする。`duration_secs == 0` で解除。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_timeout_peer(
    pub_ptr: *mut ClosePublisherHandle,
    peer_id_ptr: *const u8,
    peer_id_len: usize,
    duration_secs: u64,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let peer_str = unsafe { read_utf8(peer_id_ptr, peer_id_len, "peer_id")? };
        let peer_id = PeerId::from_base32(peer_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("peer_id 解析失敗: {e}")))?;
        pub_h
            .timeout_peer(peer_id, duration_secs)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, e.to_string()))
    })
}

/// 指定ピアを BAN し、接続中であれば即座に切断する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_ban_peer(
    pub_ptr: *mut ClosePublisherHandle,
    peer_id_ptr: *const u8,
    peer_id_len: usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let peer_str = unsafe { read_utf8(peer_id_ptr, peer_id_len, "peer_id")? };
        let peer_id = PeerId::from_base32(peer_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("peer_id 解析失敗: {e}")))?;
        h.rt.block_on(pub_h.ban_peer(peer_id))
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, e.to_string()))
    })
}

/// 指定ピアの BAN およびタイムアウトを解除する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_unban_peer(
    pub_ptr: *mut ClosePublisherHandle,
    peer_id_ptr: *const u8,
    peer_id_len: usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let peer_str = unsafe { read_utf8(peer_id_ptr, peer_id_len, "peer_id")? };
        let peer_id = PeerId::from_base32(peer_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("peer_id 解析失敗: {e}")))?;
        pub_h.unban_peer(peer_id);
        Ok(())
    })
}

/// 配信ノードの現在のモデレーション状態を UTF-8 JSON で返す。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_get_moderation_json(
    pub_ptr: *mut ClosePublisherHandle,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let snap = pub_h.moderation_snapshot();
        let bytes = serde_json::to_vec(&moderation_to_dto(snap))
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("モデレーション JSON 生成失敗: {e}")))?;
        unsafe { write_owned_bytes(bytes, out_ptr, out_len) }
    })
}

/// 配信ノードの統計スナップショットを UTF-8 JSON で返す。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_get_stats_json(
    pub_ptr: *mut ClosePublisherHandle,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    run_ffi(|| {
        if pub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "pub_ptr が null です".into()));
        }
        let h = unsafe { &*pub_ptr };
        let pub_h = h
            .pub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Publisher は停止済みです".into()))?;
        let st = h.rt.block_on(pub_h.stats());
        let bytes = serde_json::to_vec(&stats_to_dto(st))
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("統計 JSON 生成失敗: {e}")))?;
        unsafe { write_owned_bytes(bytes, out_ptr, out_len) }
    })
}

/// イベント転送完了を待ってから配信ノードを停止・解放する。
#[unsafe(no_mangle)]
pub extern "C" fn close_publisher_stop_and_free(pub_ptr: *mut ClosePublisherHandle) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if pub_ptr.is_null() {
            return;
        }
        let mut h = unsafe { Box::from_raw(pub_ptr) };
        let _ = h.event_stop_tx.send(true);
        if let Some(task) = h.event_task.take() {
            let _ = h
                .rt
                .block_on(async { tokio::time::timeout(Duration::from_secs(2), task).await });
        }
        if let Some(pub_h) = h.pub_handle.take() {
            h.rt.block_on(pub_h.shutdown());
        }
    }));
}

/// 視聴・中継ノード（Subscriber / Relay）を起動・接続する。
#[unsafe(no_mangle)]
pub extern "C" fn close_subscriber_start(
    rt_ptr: *mut CloseRuntimeHandle,
    config_json_ptr: *const u8,
    config_json_len: usize,
    ticket_ptr: *const u8,
    ticket_len: usize,
    on_object: CloseOnMediaObjectFn,
    on_event: CloseOnEventJsonFn,
    user_data: *mut c_void,
    out_sub: *mut *mut CloseSubscriberHandle,
) -> i32 {
    run_ffi(|| {
        if rt_ptr.is_null() || out_sub.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "rt または out_sub が null です".into()));
        }
        let rt_handle = unsafe { &*rt_ptr };
        let cfg_str = unsafe { read_utf8(config_json_ptr, config_json_len, "config_json")? };
        let ticket_str = unsafe { read_utf8(ticket_ptr, ticket_len, "ticket_uri")? };
        let dto: FfiNodeConfigDto = serde_json::from_str(cfg_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("config_json 解析失敗: {e}")))?;
        let (node_cfg, is_local_disabled) = parse_node_config(&dto)?;
        let ticket = InviteTicket::from_uri(ticket_str)
            .map_err(|e| (CLOSE_ERR_INVALID_ARG, format!("招待チケット解析失敗: {e}")))?;
        let book = if is_local_disabled {
            Some(rt_handle.address_book.clone())
        } else {
            None
        };

        let (sub_handle, mut events_rx) = rt_handle
            .rt
            .block_on(SubscriberNode::connect_with_events(node_cfg, ticket, book))
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("Subscriber 起動失敗: {e}")))?;

        let (event_stop_tx, mut event_stop_rx) = tokio::sync::watch::channel(false);
        let send_ud = SendPtr(user_data);

        let event_task = rt_handle.rt.spawn(async move {
            loop {
                tokio::select! {
                    biased;
                    res = event_stop_rx.changed() => {
                        if res.is_err() || *event_stop_rx.borrow() {
                            break;
                        }
                    }
                    ev = events_rx.recv() => {
                        match ev {
                            Ok(NodeEvent::MediaGroup(group)) => {
                                if let Some(cb) = on_object {
                                    let tk = track_kind_to_u8(group.header.kind);
                                    for obj in &group.objects {
                                        cb(
                                            send_ud.0,
                                            group.header.track_id,
                                            tk,
                                            group.header.group_seq,
                                            obj.object_seq,
                                            obj.pts_us,
                                            obj.dts_us,
                                            obj.flags,
                                            obj.payload.as_ptr(),
                                            obj.payload.len(),
                                        );
                                    }
                                }
                            }
                            Ok(other) => {
                                if let Some(dto) = node_event_to_dto(other) {
                                    emit_event_json(on_event, send_ud, &dto);
                                }
                            }
                            Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                            Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                        }
                    }
                }
            }
        });

        let wrapped = Box::new(CloseSubscriberHandle {
            rt: rt_handle.rt.clone(),
            sub_handle: Some(sub_handle),
            event_stop_tx,
            event_task: Some(event_task),
        });
        unsafe {
            *out_sub = Box::into_raw(wrapped);
        }
        Ok(())
    })
}

/// 視聴・中継ノードからチャットを投稿する。
#[unsafe(no_mangle)]
pub extern "C" fn close_subscriber_post_chat(
    sub_ptr: *mut CloseSubscriberHandle,
    name_ptr: *const u8,
    name_len: usize,
    text_ptr: *const u8,
    text_len: usize,
) -> i32 {
    run_ffi(|| {
        if sub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "sub_ptr が null です".into()));
        }
        let h = unsafe { &*sub_ptr };
        let sub_h = h
            .sub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Subscriber は停止済みです".into()))?;
        let name = unsafe { read_utf8(name_ptr, name_len, "sender_name")? };
        let text = unsafe { read_utf8(text_ptr, text_len, "text")? };
        h.rt.block_on(sub_h.post_chat(name, text))
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("チャット投稿失敗: {e}")))
    })
}

/// 視聴・中継ノードの統計スナップショットを UTF-8 JSON で返す。
#[unsafe(no_mangle)]
pub extern "C" fn close_subscriber_get_stats_json(
    sub_ptr: *mut CloseSubscriberHandle,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    run_ffi(|| {
        if sub_ptr.is_null() {
            return Err((CLOSE_ERR_INVALID_ARG, "sub_ptr が null です".into()));
        }
        let h = unsafe { &*sub_ptr };
        let sub_h = h
            .sub_handle
            .as_ref()
            .ok_or_else(|| (CLOSE_ERR_RUNTIME, "Subscriber は停止済みです".into()))?;
        let st = h.rt.block_on(sub_h.stats());
        let bytes = serde_json::to_vec(&stats_to_dto(st))
            .map_err(|e| (CLOSE_ERR_RUNTIME, format!("統計 JSON 生成失敗: {e}")))?;
        unsafe { write_owned_bytes(bytes, out_ptr, out_len) }
    })
}

/// イベント転送完了を待ってから視聴・中継ノードを停止・解放する。
#[unsafe(no_mangle)]
pub extern "C" fn close_subscriber_stop_and_free(sub_ptr: *mut CloseSubscriberHandle) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if sub_ptr.is_null() {
            return;
        }
        let mut h = unsafe { Box::from_raw(sub_ptr) };
        let _ = h.event_stop_tx.send(true);
        if let Some(task) = h.event_task.take() {
            let _ = h
                .rt
                .block_on(async { tokio::time::timeout(Duration::from_secs(2), task).await });
        }
        if let Some(sub_h) = h.sub_handle.take() {
            h.rt.block_on(sub_h.shutdown());
        }
    }));
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    struct Counters {
        objects: AtomicUsize,
        pub_chats: AtomicUsize,
        viewer_chats: AtomicUsize,
    }

    extern "C" fn on_obj(
        user_data: *mut c_void,
        _track_id: u16,
        _track_kind: u8,
        _group_seq: u64,
        _object_seq: u32,
        _pts_us: i64,
        _dts_us: i64,
        _flags: u8,
        _data_ptr: *const u8,
        _data_len: usize,
    ) {
        let c = unsafe { &*(user_data as *const Counters) };
        c.objects.fetch_add(1, Ordering::Relaxed);
    }

    extern "C" fn on_ev(user_data: *mut c_void, json_ptr: *const u8, json_len: usize) {
        let c = unsafe { &*(user_data as *const Counters) };
        let slice = unsafe { slice::from_raw_parts(json_ptr, json_len) };
        if let Ok(s) = std::str::from_utf8(slice) {
            if s.contains("\"type\":\"chat\"") {
                if s.contains("\"is_publisher\":true") {
                    c.pub_chats.fetch_add(1, Ordering::Relaxed);
                } else if s.contains("\"is_publisher\":false") {
                    c.viewer_chats.fetch_add(1, Ordering::Relaxed);
                }
            }
        }
    }

    #[test]
    fn ffi_publish_subscribe_smoke() {
        let mut rt: *mut CloseRuntimeHandle = ptr::null_mut();
        assert_eq!(close_runtime_create(&mut rt), CLOSE_OK);

        let cfg = r#"{"title":"ffi-test","privacy":"standard","relay":"disabled","max_children":4,"configs":[]}"#;
        let mut pub_h: *mut ClosePublisherHandle = ptr::null_mut();
        assert_eq!(
            close_publisher_start(rt, cfg.as_ptr(), cfg.len(), None, ptr::null_mut(), &mut pub_h),
            CLOSE_OK
        );

        let mut info_ptr: *mut u8 = ptr::null_mut();
        let mut info_len: usize = 0;
        assert_eq!(close_publisher_get_info_json(pub_h, &mut info_ptr, &mut info_len), CLOSE_OK);
        let info_str = unsafe {
            std::str::from_utf8(slice::from_raw_parts(info_ptr, info_len))
                .unwrap()
                .to_string()
        };
        close_bytes_free(info_ptr, info_len);
        let info_val: serde_json::Value = serde_json::from_str(&info_str).unwrap();
        let ticket = info_val["ticket_uri"].as_str().unwrap().to_string();

        let counters = Box::new(Counters {
            objects: AtomicUsize::new(0),
            pub_chats: AtomicUsize::new(0),
            viewer_chats: AtomicUsize::new(0),
        });
        let ud = (&*counters as *const Counters) as *mut c_void;

        let mut sub_h: *mut CloseSubscriberHandle = ptr::null_mut();
        assert_eq!(
            close_subscriber_start(
                rt,
                cfg.as_ptr(),
                cfg.len(),
                ticket.as_ptr(),
                ticket.len(),
                Some(on_obj),
                Some(on_ev),
                ud,
                &mut sub_h,
            ),
            CLOSE_OK
        );

        std::thread::sleep(Duration::from_millis(250));

        let payload = [1u8, 2, 3, 4, 5];
        assert_eq!(
            close_publisher_push_object(
                pub_h,
                1,
                1,
                1,
                1,
                0,
                0,
                close_protocol::FLAG_KEYFRAME,
                payload.as_ptr(),
                payload.len(),
            ),
            CLOSE_OK
        );
        assert_eq!(close_publisher_flush(pub_h), CLOSE_OK);
        assert_eq!(
            close_publisher_post_chat(pub_h, b"Host".as_ptr(), 4, b"welcome".as_ptr(), 7),
            CLOSE_OK
        );
        assert_eq!(
            close_subscriber_post_chat(sub_h, b"FFI".as_ptr(), 3, b"hello".as_ptr(), 5),
            CLOSE_OK
        );

        for _ in 0..40 {
            if counters.objects.load(Ordering::Relaxed) >= 1
                && counters.pub_chats.load(Ordering::Relaxed) >= 1
                && counters.viewer_chats.load(Ordering::Relaxed) >= 1
            {
                break;
            }
            std::thread::sleep(Duration::from_millis(50));
        }

        assert!(counters.objects.load(Ordering::Relaxed) >= 1);
        assert!(counters.pub_chats.load(Ordering::Relaxed) >= 1);
        assert!(counters.viewer_chats.load(Ordering::Relaxed) >= 1);

        // モデレーション C ABI ラウンドトリップ確認
        let ng_json = r#"["BadWord","badword","spam"]"#;
        assert_eq!(
            close_publisher_set_ng_words_json(pub_h, ng_json.as_ptr(), ng_json.len()),
            CLOSE_OK
        );
        let mut mod_ptr: *mut u8 = ptr::null_mut();
        let mut mod_len: usize = 0;
        assert_eq!(
            close_publisher_get_moderation_json(pub_h, &mut mod_ptr, &mut mod_len),
            CLOSE_OK
        );
        let mod_str = unsafe {
            std::str::from_utf8(slice::from_raw_parts(mod_ptr, mod_len))
                .unwrap()
                .to_string()
        };
        close_bytes_free(mod_ptr, mod_len);
        let mod_val: serde_json::Value = serde_json::from_str(&mod_str).unwrap();
        assert_eq!(mod_val["ng_words"].as_array().unwrap().len(), 2);

        close_subscriber_stop_and_free(sub_h);
        close_publisher_stop_and_free(pub_h);
        close_runtime_free(rt);
    }
}
