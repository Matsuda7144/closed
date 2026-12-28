//! QUIC ストリーム上の有界フレーム送受信・Group 配送・共有ファンアウト基盤。

use std::collections::{HashMap, VecDeque};
use std::future::Future;
use std::pin::Pin;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::task::{Context as TaskContext, Poll};
use std::time::Duration;

use anyhow::{Context, Result, anyhow};
use close_protocol::{
    ChannelId, ChatMessage, ControlMessage, ERR_FRAME_TOO_LARGE, ERR_GROUP_EXPIRED,
    ERR_INVALID_SIGNATURE, ERR_NORMAL_CLOSE, ERR_PROTOCOL_VIOLATION, FRAME_HEADER_LEN, FrameKind,
    GroupDigestHasher, GroupHeader, GroupTrailer, MAX_CONTROL_FRAME_BYTES, MAX_GROUP_BYTES,
    MAX_OBJECT_BYTES, MediaObject, PRIORITY_AUDIO, PRIORITY_CHAT, PRIORITY_VIDEO, PeerHint, PeerId,
    ProtocolError, TrackKind, UNI_STREAM_CHAT_BROADCAST, UNI_STREAM_MEDIA_GROUP,
    decode_frame_header, decode_frame_payload, encode_frame, verify_chat_message,
    verify_group_trailer,
};
use iroh::endpoint::{Connection, RecvStream, SendStream, VarInt};
use serde::Serialize;
use serde::de::DeserializeOwned;
use tokio::sync::{RwLock, mpsc, oneshot};

/// Drop 時に内部タスクを確実に `abort()` し、孤児タスク化を防ぐガード。
pub(crate) struct AbortOnDrop(pub(crate) tokio::task::JoinHandle<()>);

impl AbortOnDrop {
    pub(crate) fn abort(&self) {
        self.0.abort();
    }
}

impl Drop for AbortOnDrop {
    fn drop(&mut self) {
        self.0.abort();
    }
}

impl Future for AbortOnDrop {
    type Output = Result<(), tokio::task::JoinError>;

    fn poll(mut self: Pin<&mut Self>, cx: &mut TaskContext<'_>) -> Poll<Self::Output> {
        Pin::new(&mut self.0).poll(cx)
    }
}

use crate::endpoint::summarize_connection_paths;
use crate::model::{CompleteGroup, ConnectionPathSummary};

/// 単一フレームを送信する。
pub async fn write_frame<T: Serialize>(
    send: &mut SendStream,
    kind: FrameKind,
    value: &T,
    max_payload_len: usize,
) -> Result<()> {
    let encoded = encode_frame(kind, value, max_payload_len)?;
    send.write_all(&encoded)
        .await
        .context("ストリームへのフレーム書き込みに失敗しました")?;
    Ok(())
}

/// 単一フレームを上限チェック付きで受信する。
///
/// 上限超過時はペイロードを確保せずにストリームを停止してエラーを返す。
pub async fn read_frame<T: DeserializeOwned>(
    recv: &mut RecvStream,
    expected_kind: FrameKind,
    max_payload_len: usize,
) -> Result<T> {
    let mut header_buf = [0u8; FRAME_HEADER_LEN];
    recv.read_exact(&mut header_buf)
        .await
        .context("フレームヘッダの読み込みに失敗しました")?;

    let header = match decode_frame_header(&header_buf, max_payload_len) {
        Ok(h) => h,
        Err(e) => {
            let code = match e {
                ProtocolError::FrameTooLarge { .. } => ERR_FRAME_TOO_LARGE,
                _ => ERR_PROTOCOL_VIOLATION,
            };
            let _ = recv.stop(VarInt::from_u32(code));
            return Err(e.into());
        }
    };

    if header.kind != expected_kind {
        let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
        return Err(ProtocolError::UnexpectedFrameKind {
            expected: expected_kind as u8,
            actual: header.kind as u8,
        }
        .into());
    }

    let mut payload = vec![0u8; header.payload_len];
    recv.read_exact(&mut payload)
        .await
        .context("フレームペイロードの読み込みに失敗しました")?;

    Ok(decode_frame_payload(&payload)?)
}

/// Control メッセージを送信する。
pub async fn write_control(send: &mut SendStream, msg: &ControlMessage) -> Result<()> {
    write_frame(send, FrameKind::Control, msg, MAX_CONTROL_FRAME_BYTES).await
}

/// Control メッセージを受信する。
pub async fn read_control(recv: &mut RecvStream) -> Result<ControlMessage> {
    read_frame(recv, FrameKind::Control, MAX_CONTROL_FRAME_BYTES).await
}

/// キャンセル付き `Group` 送信の結果。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum GroupSendOutcome {
    /// 最後まで送信完了した。
    Completed,
    /// 新しい Video Group 到達により `RESET_STREAM(ERR_GROUP_EXPIRED)` で破棄した。
    ResetExpired,
}

/// 受信側 `Group` 検証の結果。
#[derive(Debug)]
pub enum RecvGroupOutcome {
    /// 署名検証まで正常完了した Group。
    Verified(CompleteGroup),
    /// 既に新しい Group を受信済みのため `STOP_SENDING(ERR_GROUP_EXPIRED)` でスキップした。
    SkippedExpired,
}

/// 1 つの `CompleteGroup` を新しい単方向 QUIC ストリームで送信する。
pub async fn send_group_stream(conn: &Connection, group: &CompleteGroup) -> Result<()> {
    let (_tx, rx) = oneshot::channel();
    let _ = send_group_stream_cancellable(conn, group, rx, None).await?;
    Ok(())
}

/// キャンセル可能な単方向 QUIC ストリームで 1 つの `CompleteGroup` を送信する。
///
/// `cancel_rx` が発火した時点で即座に `RESET_STREAM(ERR_GROUP_EXPIRED)` を送信して中断する。
pub async fn send_group_stream_cancellable(
    conn: &Connection,
    group: &CompleteGroup,
    mut cancel_rx: oneshot::Receiver<()>,
    object_pacing: Option<Duration>,
) -> Result<GroupSendOutcome> {
    let mut send = tokio::select! {
        biased;
        _ = &mut cancel_rx => return Ok(GroupSendOutcome::ResetExpired),
        res = conn.open_uni() => res.context("Group 用単方向ストリームのオープンに失敗")?,
    };
    let priority = match group.header.kind {
        TrackKind::Audio => PRIORITY_AUDIO,
        TrackKind::Video => PRIORITY_VIDEO,
        TrackKind::Chat => PRIORITY_CHAT,
        TrackKind::Metadata => PRIORITY_AUDIO,
    };
    let _ = send.set_priority(priority);

    tokio::select! {
        biased;
        _ = &mut cancel_rx => {
            let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
            return Ok(GroupSendOutcome::ResetExpired);
        }
        res = send.write_all(&[UNI_STREAM_MEDIA_GROUP]) => {
            res?;
        }
    }

    tokio::select! {
        biased;
        _ = &mut cancel_rx => {
            let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
            return Ok(GroupSendOutcome::ResetExpired);
        }
        res = write_frame(&mut send, FrameKind::GroupHeader, &group.header, MAX_CONTROL_FRAME_BYTES) => {
            res?;
        }
    }

    for obj in &group.objects {
        tokio::select! {
            biased;
            _ = &mut cancel_rx => {
                let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
                return Ok(GroupSendOutcome::ResetExpired);
            }
            res = write_frame(&mut send, FrameKind::MediaObject, obj, MAX_OBJECT_BYTES) => {
                res?;
            }
        }

        if let Some(delay) = object_pacing {
            tokio::select! {
                biased;
                _ = &mut cancel_rx => {
                    let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
                    return Ok(GroupSendOutcome::ResetExpired);
                }
                _ = tokio::time::sleep(delay) => {}
            }
        }
    }

    tokio::select! {
        biased;
        _ = &mut cancel_rx => {
            let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
            return Ok(GroupSendOutcome::ResetExpired);
        }
        res = write_frame(&mut send, FrameKind::GroupTrailer, &group.trailer, MAX_CONTROL_FRAME_BYTES) => {
            res?;
        }
    }

    send.finish().context("Group ストリームの終了通知に失敗")?;
    Ok(GroupSendOutcome::Completed)
}

/// 1 つの `ChatMessage` を新しい高優先度単方向 QUIC ストリームで送信する。
pub async fn send_chat_stream(conn: &Connection, msg: &ChatMessage) -> Result<()> {
    let mut send = conn.open_uni().await.context("Chat 用単方向ストリームのオープンに失敗")?;
    let _ = send.set_priority(PRIORITY_CHAT);

    send.write_all(&[UNI_STREAM_CHAT_BROADCAST]).await?;
    write_frame(
        &mut send,
        FrameKind::ChatBroadcast,
        msg,
        MAX_CONTROL_FRAME_BYTES,
    )
    .await?;
    send.finish().context("Chat ストリームの終了通知に失敗")?;
    Ok(())
}

/// 単方向ストリームから 1 つの `CompleteGroup` を受信し、増分ダイジェストと Ed25519 署名を検証する。
pub async fn recv_and_verify_group(
    recv: &mut RecvStream,
    expected_channel: ChannelId,
) -> Result<CompleteGroup> {
    let latest = Arc::new(RwLock::new(HashMap::new()));
    match recv_and_verify_group_with_latest(recv, expected_channel, &latest).await? {
        RecvGroupOutcome::Verified(g) => Ok(g),
        RecvGroupOutcome::SkippedExpired => Err(anyhow!("Group が期限切れのためスキップされました")),
    }
}

/// 単方向ストリームから 1 つの `CompleteGroup` を受信・署名検証する。
///
/// 既に新しい Video Group を受信済みの場合は `STOP_SENDING(ERR_GROUP_EXPIRED)` で即時スキップし、
/// セキュリティ違反とは明確に区別して `RecvGroupOutcome::SkippedExpired` を返す。
pub async fn recv_and_verify_group_with_latest(
    recv: &mut RecvStream,
    expected_channel: ChannelId,
    latest_video_seq: &Arc<RwLock<HashMap<u16, u64>>>,
) -> Result<RecvGroupOutcome> {
    let header: GroupHeader = read_frame(recv, FrameKind::GroupHeader, MAX_CONTROL_FRAME_BYTES).await?;
    if header.channel_id != expected_channel {
        let _ = recv.stop(VarInt::from_u32(ERR_INVALID_SIGNATURE));
        return Err(ProtocolError::InvalidSignature("GroupHeader の ChannelId 不一致").into());
    }

    if header.kind == TrackKind::Video {
        let map = latest_video_seq.read().await;
        if let Some(&latest) = map.get(&header.track_id) {
            // 同一 GOP 内のミニチャンク並列受信を誤破棄しないよう、
            // 明らかに古い seq のみを早期スキップ対象とする（厳密整列は TrackReorder が担当）。
            if header.group_seq + 8 < latest {
                let _ = recv.stop(VarInt::from_u32(ERR_GROUP_EXPIRED));
                return Ok(RecvGroupOutcome::SkippedExpired);
            }
        }
    }

    let mut hasher = GroupDigestHasher::new(&header);
    let mut objects = Vec::new();
    let mut total_bytes: usize = 0;

    loop {
        let mut hdr_buf = [0u8; FRAME_HEADER_LEN];
        if let Err(e) = recv.read_exact(&mut hdr_buf).await {
            if is_group_expired_reset(&e) {
                return Ok(RecvGroupOutcome::SkippedExpired);
            }
            return Err(e).context("Group 要素ヘッダの読み込みに失敗しました");
        }

        // Object か Trailer かで上限を切り替えるため、まず最大長でヘッダ解析する。
        let fh = decode_frame_header(&hdr_buf, MAX_OBJECT_BYTES).map_err(|e| {
            let _ = recv.stop(VarInt::from_u32(ERR_FRAME_TOO_LARGE));
            e
        })?;

        match fh.kind {
            FrameKind::MediaObject => {
                total_bytes = total_bytes.saturating_add(fh.payload_len);
                if total_bytes > MAX_GROUP_BYTES {
                    let _ = recv.stop(VarInt::from_u32(ERR_FRAME_TOO_LARGE));
                    return Err(ProtocolError::GroupTooLarge {
                        len: total_bytes,
                        max: MAX_GROUP_BYTES,
                    }
                    .into());
                }
                let mut payload = vec![0u8; fh.payload_len];
                if let Err(e) = recv.read_exact(&mut payload).await {
                    if is_group_expired_reset(&e) {
                        return Ok(RecvGroupOutcome::SkippedExpired);
                    }
                    return Err(e).context("MediaObject ペイロード読み込みに失敗しました");
                }
                let obj: MediaObject = decode_frame_payload(&payload)?;
                hasher.update_object(&obj);
                objects.push(obj);
            }
            FrameKind::GroupTrailer => {
                if fh.payload_len > MAX_CONTROL_FRAME_BYTES {
                    let _ = recv.stop(VarInt::from_u32(ERR_FRAME_TOO_LARGE));
                    return Err(ProtocolError::FrameTooLarge {
                        len: fh.payload_len,
                        max: MAX_CONTROL_FRAME_BYTES,
                    }
                    .into());
                }
                let mut payload = vec![0u8; fh.payload_len];
                if let Err(e) = recv.read_exact(&mut payload).await {
                    if is_group_expired_reset(&e) {
                        return Ok(RecvGroupOutcome::SkippedExpired);
                    }
                    return Err(e).context("GroupTrailer ペイロード読み込みに失敗しました");
                }
                let trailer: GroupTrailer = decode_frame_payload(&payload)?;
                let (count, digest) = hasher.finalize();
                if let Err(e) = verify_group_trailer(expected_channel, &header, count, digest, &trailer)
                {
                    let _ = recv.stop(VarInt::from_u32(ERR_INVALID_SIGNATURE));
                    return Err(e.into());
                }
                // 偽装親によるシーケンス汚染（DoS）を防ぐため、署名検証成功後にのみ最新 seq を記録する。
                // またトラック数の上限を 16 に制限してメモリ膨張を防ぐ。
                if header.kind == TrackKind::Video {
                    let mut map = latest_video_seq.write().await;
                    if let Some(entry) = map.get_mut(&header.track_id) {
                        if header.group_seq > *entry {
                            *entry = header.group_seq;
                        }
                    } else if map.len() < 16 {
                        map.insert(header.track_id, header.group_seq);
                    }
                }
                return Ok(RecvGroupOutcome::Verified(CompleteGroup {
                    header,
                    objects,
                    trailer,
                }));
            }
            other => {
                let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
                return Err(anyhow!("Group ストリーム内に想定外のフレーム種別: {:?}", other));
            }
        }
    }
}

fn is_group_expired_reset(err: &iroh::endpoint::ReadExactError) -> bool {
    matches!(
        err,
        iroh::endpoint::ReadExactError::ReadError(iroh::endpoint::ReadError::Reset(code))
            if *code == VarInt::from_u32(ERR_GROUP_EXPIRED)
    )
}

/// 単方向ストリームから 1 つの `ChatMessage` を受信し、Ed25519 署名を検証する。
pub async fn recv_and_verify_chat(
    recv: &mut RecvStream,
    expected_channel: ChannelId,
) -> Result<ChatMessage> {
    let msg: ChatMessage = read_frame(recv, FrameKind::ChatBroadcast, MAX_CONTROL_FRAME_BYTES).await?;
    if let Err(e) = verify_chat_message(expected_channel, &msg) {
        let _ = recv.stop(VarInt::from_u32(ERR_INVALID_SIGNATURE));
        return Err(e.into());
    }
    Ok(msg)
}

/// 子ピア送信タスクへ渡すアイテム。
#[derive(Debug, Clone)]
pub enum OutboundItem {
    MediaGroup(Arc<CompleteGroup>),
    Chat(ChatMessage),
    Control(ControlMessage),
}

/// 1 つの下流子ピアに関するメタデータと送信ハンドル。
struct ChildEntry {
    hint: PeerHint,
    conn: Connection,
    tx: mpsc::Sender<OutboundItem>,
    /// 映像専用の有界送信チャネル（直列送出＋新キーフレーム到達時の旧 GOP リセット）。
    video_tx: mpsc::Sender<Arc<CompleteGroup>>,
    /// 音声・メタデータ専用の有界送信チャネル（映像から独立して直列送出）。
    audio_tx: mpsc::Sender<Arc<CompleteGroup>>,
}

/// 配信ノード・中継ノードで共有する下流子ピア管理とファンアウト機構。
#[derive(Clone)]
pub struct ChildRegistry {
    inner: Arc<RwLock<HashMap<PeerId, ChildEntry>>>,
    max_children: usize,
    child_queue_capacity: usize,
    dropped_groups: Arc<AtomicU64>,
    reset_expired_groups: Arc<AtomicU64>,
    /// 途中参加用に保持するトラックごとの最新 Group キャッシュ。
    latest_groups: Arc<RwLock<HashMap<u16, VecDeque<Arc<CompleteGroup>>>>>,
    group_cache_capacity: usize,
    /// 途中参加用に保持する最新チャット履歴。
    chat_history: Arc<RwLock<VecDeque<ChatMessage>>>,
    chat_history_capacity: usize,
}

impl ChildRegistry {
    /// 新しい `ChildRegistry` を作成する。
    pub fn new(
        max_children: usize,
        child_queue_capacity: usize,
        group_cache_capacity: usize,
        chat_history_capacity: usize,
    ) -> Self {
        Self {
            inner: Arc::new(RwLock::new(HashMap::new())),
            max_children,
            child_queue_capacity: child_queue_capacity.max(1),
            dropped_groups: Arc::new(AtomicU64::new(0)),
            reset_expired_groups: Arc::new(AtomicU64::new(0)),
            latest_groups: Arc::new(RwLock::new(HashMap::new())),
            group_cache_capacity,
            chat_history: Arc::new(RwLock::new(VecDeque::new())),
            chat_history_capacity,
        }
    }

    /// 現在の接続子ピア数を返す。
    pub async fn child_count(&self) -> usize {
        self.inner.read().await.len()
    }

    /// バックプレッシャーにより破棄された Group 数を返す。
    pub fn dropped_groups(&self) -> u64 {
        self.dropped_groups.load(Ordering::Relaxed)
    }

    /// 送信途中で `RESET_STREAM(ERR_GROUP_EXPIRED)` 破棄された Group 数を返す。
    pub fn reset_expired_groups(&self) -> u64 {
        self.reset_expired_groups.load(Ordering::Relaxed)
    }

    /// `RESET_STREAM` カウンタへの共有ハンドルを返す。
    pub fn reset_counter(&self) -> Arc<AtomicU64> {
        self.reset_expired_groups.clone()
    }

    /// 接続中の各子ピアのプライバシー安全な経路サマリを返す（生 IP 非含有）。
    pub async fn child_paths(&self) -> Vec<(PeerId, ConnectionPathSummary)> {
        self.inner
            .read()
            .await
            .iter()
            .map(|(peer_id, entry)| (*peer_id, summarize_connection_paths(&entry.conn)))
            .collect()
    }

    /// 空き容量があれば子ピアを登録し、制御/チャット・映像・音声の 3 本の受信チャネルを返す。
    pub async fn try_register(
        &self,
        hint: PeerHint,
        conn: Connection,
    ) -> Option<(
        mpsc::Receiver<OutboundItem>,
        mpsc::Receiver<Arc<CompleteGroup>>,
        mpsc::Receiver<Arc<CompleteGroup>>,
    )> {
        let mut map = self.inner.write().await;
        if map.len() >= self.max_children {
            return None;
        }
        let (tx, rx) = mpsc::channel(self.child_queue_capacity.max(16));
        let (video_tx, video_rx) = mpsc::channel(self.child_queue_capacity.max(64));
        let (audio_tx, audio_rx) = mpsc::channel(self.child_queue_capacity.max(32));
        map.insert(
            hint.peer_id,
            ChildEntry {
                hint,
                conn,
                tx,
                video_tx,
                audio_tx,
            },
        );
        Some((rx, video_rx, audio_rx))
    }

    /// 子ピアの登録を解除する。
    pub async fn remove(&self, peer_id: PeerId) {
        self.inner.write().await.remove(&peer_id);
    }

    /// 指定した子ピアを登録解除し、QUIC 接続を即座に切断する（BAN 等）。
    pub async fn disconnect_peer(&self, peer_id: PeerId, reason: &[u8]) -> bool {
        let removed = self.inner.write().await.remove(&peer_id);
        if let Some(entry) = removed {
            entry.conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), reason);
            true
        } else {
            false
        }
    }

    /// すべての子ピアの登録を解除し、QUIC 接続を明示的にクローズする（シャットダウン用）。
    pub async fn clear_and_close(&self, reason: &[u8]) {
        let entries: Vec<ChildEntry> = self.inner.write().await.drain().map(|(_, e)| e).collect();
        for entry in entries {
            entry.conn.close(VarInt::from_u32(ERR_NORMAL_CLOSE), reason);
        }
    }

    /// すべての子ピアの登録をクリアし、接続を閉じる（シャットダウン用）。
    pub async fn clear(&self) {
        self.clear_and_close(b"shutdown").await;
    }

    /// 公開可能な子ピアの `PeerHint` 一覧を返す（指定ピアを除外可能）。
    pub async fn peer_hints(&self, exclude: Option<PeerId>, max_count: usize) -> Vec<PeerHint> {
        self.inner
            .read()
            .await
            .iter()
            .filter(|(id, _)| Some(**id) != exclude)
            .take(max_count)
            .map(|(_, entry)| entry.hint.clone())
            .collect()
    }

    /// 途中参加用に保持しているメディア Group キャッシュを全消去する（コーデック変更時）。
    pub async fn clear_media_cache(&self) {
        self.latest_groups.write().await.clear();
    }

    /// Group をキャッシュへ保存し、すべての子ピアへ非ブロッキングに配布する。
    ///
    /// Video トラックは GOP 認識型でキャッシュする：キーフレーム先頭の Group が到着したら
    /// 同一トラックの旧 GOP を置き換え、非キーフレーム先頭（同一 GOP 内の低遅延ミニチャンク）
    /// は上限 32 チャンクまで追記する。
    /// キュー満杯の子ピアに対しては遅延蓄積を防ぐためドロップしてカウンタを増やす。
    pub async fn broadcast_group(&self, group: Arc<CompleteGroup>) {
        if self.group_cache_capacity > 0 {
            let mut cache = self.latest_groups.write().await;
            let deque = cache.entry(group.header.track_id).or_default();
            if group.header.kind == TrackKind::Video {
                let starts_keyframe = group.objects.first().is_some_and(|o| o.is_keyframe());
                if starts_keyframe {
                    deque.clear();
                    deque.push_back(group.clone());
                } else if !deque.is_empty() {
                    const MAX_GOP_MINI_CHUNKS: usize = 32;
                    if deque.len() < MAX_GOP_MINI_CHUNKS {
                        deque.push_back(group.clone());
                    }
                }
            } else {
                deque.push_back(group.clone());
                while deque.len() > self.group_cache_capacity {
                    deque.pop_front();
                }
            }
        }

        let is_video = group.header.kind == TrackKind::Video;
        let senders: Vec<mpsc::Sender<Arc<CompleteGroup>>> = self
            .inner
            .read()
            .await
            .values()
            .map(|entry| {
                if is_video {
                    entry.video_tx.clone()
                } else {
                    entry.audio_tx.clone()
                }
            })
            .collect();

        for tx in senders {
            if tx.try_send(group.clone()).is_err() {
                self.dropped_groups.fetch_add(1, Ordering::Relaxed);
            }
        }
    }

    /// チャットメッセージを履歴へ保存し、高優先度で全子ピアへ配布する。
    pub async fn broadcast_chat(&self, msg: ChatMessage) {
        if self.chat_history_capacity > 0 {
            let mut history = self.chat_history.write().await;
            history.push_back(msg.clone());
            while history.len() > self.chat_history_capacity {
                history.pop_front();
            }
        }

        let senders: Vec<mpsc::Sender<OutboundItem>> = self
            .inner
            .read()
            .await
            .values()
            .map(|entry| entry.tx.clone())
            .collect();

        for tx in senders {
            let _ = tx.try_send(OutboundItem::Chat(msg.clone()));
        }
    }

    /// 制御メッセージを全子ピアへ配布する。
    pub async fn broadcast_control(&self, msg: ControlMessage) {
        let senders: Vec<mpsc::Sender<OutboundItem>> = self
            .inner
            .read()
            .await
            .values()
            .map(|entry| entry.tx.clone())
            .collect();

        for tx in senders {
            let _ = tx.try_send(OutboundItem::Control(msg.clone()));
        }
    }

    /// 途中参加ノード向けに保持中の Group スナップショットを返す。
    pub async fn cached_groups(&self) -> Vec<Arc<CompleteGroup>> {
        let cache = self.latest_groups.read().await;
        let mut out = Vec::new();
        for deque in cache.values() {
            for g in deque {
                out.push(g.clone());
            }
        }
        // 古い順（Audio/Video 含め seq 順）に並べる
        out.sort_by_key(|g| (g.header.created_at_us, g.header.group_seq));
        out
    }

    /// 途中参加ノード向けに保持中のチャット履歴を返す。
    pub async fn cached_chats(&self) -> Vec<ChatMessage> {
        self.chat_history.read().await.iter().cloned().collect()
    }
}

/// 1 つの子ピアへ制御/チャット・映像・音声を 3 系統で独立直列送出するライタータスクを起動する。
///
/// 無制限の並列 QUIC 単方向ストリーム起動による帯域奪い合い・ストール・順序逆転を防ぎつつ、
/// 送信中に新しいキーフレーム先頭の Video Group が到着した場合のみ旧 GOP を
/// `RESET_STREAM(ERR_GROUP_EXPIRED)` で即座に破棄して最新映像へ追従する。
pub fn spawn_child_writer(
    conn: Connection,
    mut ctrl_send: SendStream,
    mut ctrl_rx: mpsc::Receiver<OutboundItem>,
    mut video_rx: mpsc::Receiver<Arc<CompleteGroup>>,
    mut audio_rx: mpsc::Receiver<Arc<CompleteGroup>>,
    initial_groups: Vec<Arc<CompleteGroup>>,
    initial_chats: Vec<ChatMessage>,
    reset_counter: Arc<AtomicU64>,
    object_pacing: Option<Duration>,
) -> tokio::task::JoinHandle<()> {
    tokio::spawn(async move {
        let mut initial_video = Vec::new();
        let mut initial_audio = Vec::new();
        for g in initial_groups {
            if g.header.kind == TrackKind::Video {
                initial_video.push(g);
            } else {
                initial_audio.push(g);
            }
        }

        // 1. 映像直列送出タスク（同時オープン UniStream は最大 1 本・新キーフレーム時のみ RESET）
        let v_conn = conn.clone();
        let v_counter = reset_counter.clone();
        let video_task = AbortOnDrop(tokio::spawn(async move {
            let mut pending: VecDeque<Arc<CompleteGroup>> = initial_video.into();
            loop {
                let Some(group) = (if let Some(g) = pending.pop_front() {
                    Some(g)
                } else {
                    video_rx.recv().await
                }) else {
                    break;
                };

                let (cancel_tx, cancel_rx) = oneshot::channel();
                let mut send_fut = Box::pin(send_group_stream_cancellable(
                    &v_conn,
                    &group,
                    cancel_rx,
                    object_pacing,
                ));
                let mut cancel_tx = Some(cancel_tx);
                let mut conn_broken = false;

                loop {
                    tokio::select! {
                        biased;
                        res = &mut send_fut => {
                            match res {
                                Ok(GroupSendOutcome::Completed) => {}
                                Ok(GroupSendOutcome::ResetExpired) => {
                                    v_counter.fetch_add(1, Ordering::Relaxed);
                                }
                                Err(_) => {
                                    conn_broken = true;
                                }
                            }
                            break;
                        }
                        maybe_next = video_rx.recv() => {
                            match maybe_next {
                                Some(next_group) => {
                                    let is_kf_start = next_group
                                        .objects
                                        .first()
                                        .is_some_and(|o| o.is_keyframe());
                                    if is_kf_start {
                                        // 新しい GOP が来たため旧 GOP の未送出チャンクを破棄し、送信中も即 RESET。
                                        pending.clear();
                                        pending.push_back(next_group);
                                        if let Some(tx) = cancel_tx.take() {
                                            let _ = tx.send(());
                                        }
                                    } else if pending.len() < 32 {
                                        pending.push_back(next_group);
                                    }
                                }
                                None => {
                                    if let Some(tx) = cancel_tx.take() {
                                        let _ = tx.send(());
                                    }
                                    conn_broken = true;
                                    break;
                                }
                            }
                        }
                    }
                }

                if conn_broken {
                    break;
                }
            }
        }));

        // 2. 音声・メタデータ直列送出タスク（映像送信と完全独立・最大 1 本）
        let a_conn = conn.clone();
        let audio_task = AbortOnDrop(tokio::spawn(async move {
            for g in initial_audio {
                if send_group_stream(&a_conn, &g).await.is_err() {
                    return;
                }
            }
            while let Some(group) = audio_rx.recv().await {
                if send_group_stream(&a_conn, &group).await.is_err() {
                    break;
                }
            }
        }));

        // 3. Control / Chat 最優先直列送出
        for chat in initial_chats {
            if send_chat_stream(&conn, &chat).await.is_err() {
                video_task.abort();
                audio_task.abort();
                return;
            }
        }

        while let Some(item) = ctrl_rx.recv().await {
            let res = match item {
                OutboundItem::Chat(chat) => send_chat_stream(&conn, &chat).await,
                OutboundItem::Control(ctrl) => write_control(&mut ctrl_send, &ctrl).await,
                OutboundItem::MediaGroup(group) => send_group_stream(&conn, &group).await,
            };
            if res.is_err() {
                break;
            }
        }

        video_task.abort();
        audio_task.abort();
    })
}
