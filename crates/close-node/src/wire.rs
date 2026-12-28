//! QUIC ストリーム上の有界フレーム送受信・Group 配送・共有ファンアウト基盤。

use std::collections::{HashMap, VecDeque};
use std::future::Future;
use std::pin::Pin;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::task::{Context as TaskContext, Poll};
use std::time::Duration;

use anyhow::{Context, Result, anyhow};
use close_protocol::{
    ChannelId, ChatMessage, ControlMessage, ERR_FRAME_TOO_LARGE, ERR_GROUP_EXPIRED,
    ERR_INVALID_SIGNATURE, ERR_NORMAL_CLOSE, ERR_PROTOCOL_VIOLATION, FRAME_HEADER_LEN, FrameKind,
    GroupDigestHasher, GroupHeader, GroupTrailer, MAX_CONTROL_FRAME_BYTES, MAX_GOP_STREAM_BYTES,
    MAX_GROUP_BYTES, MAX_OBJECT_BYTES, MediaObject, PRIORITY_AUDIO, PRIORITY_CHAT, PRIORITY_VIDEO,
    PeerHint, PeerId, ProtocolError, TrackKind, UNI_STREAM_CHAT_BROADCAST, UNI_STREAM_MEDIA_GROUP,
    UNI_STREAM_VIDEO_GOP, decode_frame_header, decode_frame_payload, encode_frame,
    verify_chat_message, verify_group_trailer,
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

/// 1 Video GOP 用の単方向 QUIC ストリームをキャンセル監視付きでオープンし、種別タグを書き込む。
pub async fn open_video_gop_stream_cancellable(
    conn: &Connection,
    mut cancel_rx: oneshot::Receiver<()>,
) -> Result<Option<SendStream>> {
    let mut send = tokio::select! {
        biased;
        _ = &mut cancel_rx => return Ok(None),
        res = conn.open_uni() => res.context("Video GOP 用単方向ストリームのオープンに失敗")?,
    };
    let _ = send.set_priority(PRIORITY_VIDEO);
    tokio::select! {
        biased;
        _ = &mut cancel_rx => {
            let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
            return Ok(None);
        }
        res = send.write_all(&[UNI_STREAM_VIDEO_GOP]) => {
            res?;
        }
    }
    Ok(Some(send))
}

/// 既存の Video GOP 単方向ストリームへ 1 チャンク（`[GroupHeader][MediaObject*][GroupTrailer]`）を
/// `finish()` せずに書き込む。キャンセル時は即 `RESET_STREAM(ERR_GROUP_EXPIRED)` を送る。
pub async fn write_group_on_stream_cancellable(
    mut send: SendStream,
    group: &CompleteGroup,
    mut cancel_rx: oneshot::Receiver<()>,
    object_pacing: Option<Duration>,
) -> Result<(Option<SendStream>, GroupSendOutcome)> {
    tokio::select! {
        biased;
        _ = &mut cancel_rx => {
            let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
            return Ok((None, GroupSendOutcome::ResetExpired));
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
                return Ok((None, GroupSendOutcome::ResetExpired));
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
                    return Ok((None, GroupSendOutcome::ResetExpired));
                }
                _ = tokio::time::sleep(delay) => {}
            }
        }
    }

    tokio::select! {
        biased;
        _ = &mut cancel_rx => {
            let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
            return Ok((None, GroupSendOutcome::ResetExpired));
        }
        res = write_frame(&mut send, FrameKind::GroupTrailer, &group.trailer, MAX_CONTROL_FRAME_BYTES) => {
            res?;
        }
    }

    Ok((Some(send), GroupSendOutcome::Completed))
}

/// 新しい Video GOP ストリームをオープンし、先頭キーフレームチャンクを書き込む（1 本の `cancel_rx` で一貫制御）。
async fn send_on_new_video_gop_stream_cancellable(
    conn: &Connection,
    group: &CompleteGroup,
    mut cancel_rx: oneshot::Receiver<()>,
    object_pacing: Option<Duration>,
    gop_streams_counter: &AtomicU64,
) -> Result<(Option<SendStream>, GroupSendOutcome)> {
    let mut send = tokio::select! {
        biased;
        _ = &mut cancel_rx => return Ok((None, GroupSendOutcome::ResetExpired)),
        res = conn.open_uni() => res.context("Video GOP 用単方向ストリームのオープンに失敗")?,
    };
    let _ = send.set_priority(PRIORITY_VIDEO);
    tokio::select! {
        biased;
        _ = &mut cancel_rx => {
            let _ = send.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
            return Ok((None, GroupSendOutcome::ResetExpired));
        }
        res = send.write_all(&[UNI_STREAM_VIDEO_GOP]) => {
            res?;
        }
    }
    gop_streams_counter.fetch_add(1, Ordering::Relaxed);
    write_group_on_stream_cancellable(send, group, cancel_rx, object_pacing).await
}

/// `UNI_STREAM_VIDEO_GOP` から 1 チャンク読み込んだ結果。
#[derive(Debug)]
pub enum RecvGopChunkOutcome {
    /// 署名検証と連番・キーフレーム構造検証を通過したチャンク。
    Chunk(CompleteGroup),
    /// 正常な GOP ストリーム終端（FIN）。
    EndOfGop,
    /// `RESET_STREAM(ERR_GROUP_EXPIRED)` または新キーフレーム到達済みのためスキップ。
    SkippedExpired,
}

/// `UNI_STREAM_VIDEO_GOP` ストリームから 1 チャンクを受信し、署名・GOP 構造・連番・上限を厳格検証する。
pub async fn recv_video_gop_chunk(
    recv: &mut RecvStream,
    expected_channel: ChannelId,
    expected_track_and_seq: Option<(u16, u64)>,
    latest_keyframe_seq: &Arc<RwLock<HashMap<u16, u64>>>,
    gop_total_bytes: &mut usize,
) -> Result<RecvGopChunkOutcome> {
    let mut hdr_buf = [0u8; FRAME_HEADER_LEN];
    match recv.read_exact(&mut hdr_buf).await {
        Ok(()) => {}
        Err(iroh::endpoint::ReadExactError::FinishedEarly(0))
            if expected_track_and_seq.is_some() =>
        {
            return Ok(RecvGopChunkOutcome::EndOfGop);
        }
        Err(e) if is_group_expired_reset(&e) => {
            return Ok(RecvGopChunkOutcome::SkippedExpired);
        }
        Err(e) => {
            return Err(e).context("Video GOP チャンクヘッダの読み込みに失敗しました");
        }
    }

    let gh_frame = match decode_frame_header(&hdr_buf, MAX_CONTROL_FRAME_BYTES) {
        Ok(h) => h,
        Err(e) => {
            let code = match e {
                ProtocolError::FrameTooLarge { .. } => ERR_FRAME_TOO_LARGE,
                _ => ERR_PROTOCOL_VIOLATION,
            };
            let _ = recv.stop(VarInt::from_u32(code));
            return Err(anyhow!("プロトコル違反: GroupHeader フレーム解析失敗: {e}"));
        }
    };
    if gh_frame.kind != FrameKind::GroupHeader {
        let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
        return Err(anyhow!(
            "プロトコル違反: Video GOP ストリームで GroupHeader 以外を受信 ({:?})",
            gh_frame.kind
        ));
    }

    let mut gh_payload = vec![0u8; gh_frame.payload_len];
    if let Err(e) = recv.read_exact(&mut gh_payload).await {
        if is_group_expired_reset(&e) {
            return Ok(RecvGopChunkOutcome::SkippedExpired);
        }
        return Err(e).context("Video GOP GroupHeader ペイロード読み込みに失敗しました");
    }
    let header: GroupHeader = decode_frame_payload(&gh_payload).map_err(|e| {
        let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
        anyhow!("プロトコル違反: GroupHeader デコード失敗: {e}")
    })?;

    if header.channel_id != expected_channel {
        let _ = recv.stop(VarInt::from_u32(ERR_INVALID_SIGNATURE));
        return Err(ProtocolError::InvalidSignature("GroupHeader の ChannelId 不一致").into());
    }
    if header.kind != TrackKind::Video {
        let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
        return Err(anyhow!(
            "プロトコル違反: Video GOP ストリームに非 Video トラック ({:?}) が含まれています",
            header.kind
        ));
    }

    if let Some((exp_track, exp_seq)) = expected_track_and_seq {
        if header.track_id != exp_track || header.group_seq != exp_seq {
            let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
            return Err(anyhow!(
                "プロトコル違反: GOP ストリーム内のトラックまたは連番が不整合 (expected track={exp_track} seq={exp_seq}, actual track={} seq={})",
                header.track_id,
                header.group_seq
            ));
        }
    } else {
        let map = latest_keyframe_seq.read().await;
        if let Some(&latest_kf) = map.get(&header.track_id) {
            if header.group_seq < latest_kf {
                let _ = recv.stop(VarInt::from_u32(ERR_GROUP_EXPIRED));
                return Ok(RecvGopChunkOutcome::SkippedExpired);
            }
        }
    }

    let mut hasher = GroupDigestHasher::new(&header);
    let mut objects = Vec::new();
    let mut chunk_bytes: usize = 0;

    loop {
        let mut elem_hdr = [0u8; FRAME_HEADER_LEN];
        if let Err(e) = recv.read_exact(&mut elem_hdr).await {
            if is_group_expired_reset(&e) {
                return Ok(RecvGopChunkOutcome::SkippedExpired);
            }
            return Err(e).context("Video GOP 要素ヘッダの読み込みに失敗しました");
        }

        let fh = decode_frame_header(&elem_hdr, MAX_OBJECT_BYTES).map_err(|e| {
            let _ = recv.stop(VarInt::from_u32(ERR_FRAME_TOO_LARGE));
            e
        })?;

        match fh.kind {
            FrameKind::MediaObject => {
                chunk_bytes = chunk_bytes.saturating_add(fh.payload_len);
                *gop_total_bytes = gop_total_bytes.saturating_add(fh.payload_len);
                if chunk_bytes > MAX_GROUP_BYTES {
                    let _ = recv.stop(VarInt::from_u32(ERR_FRAME_TOO_LARGE));
                    return Err(ProtocolError::GroupTooLarge {
                        len: chunk_bytes,
                        max: MAX_GROUP_BYTES,
                    }
                    .into());
                }
                if *gop_total_bytes > MAX_GOP_STREAM_BYTES {
                    let _ = recv.stop(VarInt::from_u32(ERR_FRAME_TOO_LARGE));
                    return Err(ProtocolError::GroupTooLarge {
                        len: *gop_total_bytes,
                        max: MAX_GOP_STREAM_BYTES,
                    }
                    .into());
                }
                let mut payload = vec![0u8; fh.payload_len];
                if let Err(e) = recv.read_exact(&mut payload).await {
                    if is_group_expired_reset(&e) {
                        return Ok(RecvGopChunkOutcome::SkippedExpired);
                    }
                    return Err(e).context("Video GOP MediaObject ペイロード読み込みに失敗しました");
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
                        return Ok(RecvGopChunkOutcome::SkippedExpired);
                    }
                    return Err(e).context("Video GOP GroupTrailer ペイロード読み込みに失敗しました");
                }
                let trailer: GroupTrailer = decode_frame_payload(&payload)?;
                let (count, digest) = hasher.finalize();
                if let Err(e) =
                    verify_group_trailer(expected_channel, &header, count, digest, &trailer)
                {
                    let _ = recv.stop(VarInt::from_u32(ERR_INVALID_SIGNATURE));
                    return Err(e.into());
                }

                // 署名検証成功後に GOP 境界構造（先頭=KF、非先頭=非KF）を厳格検証する。
                let is_kf = objects.first().is_some_and(|o| o.is_keyframe());
                if expected_track_and_seq.is_none() {
                    if !is_kf {
                        let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
                        return Err(anyhow!(
                            "プロトコル違反: Video GOP ストリーム先頭がキーフレームではありません (seq={})",
                            header.group_seq
                        ));
                    }
                    let mut map = latest_keyframe_seq.write().await;
                    if let Some(entry) = map.get_mut(&header.track_id) {
                        if header.group_seq > *entry {
                            *entry = header.group_seq;
                        }
                    } else if map.len() < 16 {
                        map.insert(header.track_id, header.group_seq);
                    }
                } else if is_kf {
                    let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
                    return Err(anyhow!(
                        "プロトコル違反: Video GOP ストリーム途中に別キーフレームが混入しました (seq={})",
                        header.group_seq
                    ));
                }

                return Ok(RecvGopChunkOutcome::Chunk(CompleteGroup {
                    header,
                    objects,
                    trailer,
                }));
            }
            other => {
                let _ = recv.stop(VarInt::from_u32(ERR_PROTOCOL_VIOLATION));
                return Err(anyhow!(
                    "プロトコル違反: Video GOP ストリーム内に想定外のフレーム種別: {:?}",
                    other
                ));
            }
        }
    }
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

/// `CompleteGroup` 内の全 `MediaObject` ペイロード合計バイト数を返す。
pub(crate) fn group_payload_bytes(group: &CompleteGroup) -> usize {
    group.objects.iter().fold(0usize, |acc, obj| acc.saturating_add(obj.payload.len()))
}

/// 単方向ストリームから 1 つの `CompleteGroup` を受信・署名検証する。
///
/// 既に新しいキーフレーム先頭の Video Group を受信済みの場合は `STOP_SENDING(ERR_GROUP_EXPIRED)` で
/// 旧 GOP チャンクを即時スキップし、セキュリティ違反とは明確に区別して `RecvGroupOutcome::SkippedExpired` を返す。
pub async fn recv_and_verify_group_with_latest(
    recv: &mut RecvStream,
    expected_channel: ChannelId,
    latest_keyframe_seq: &Arc<RwLock<HashMap<u16, u64>>>,
) -> Result<RecvGroupOutcome> {
    let header: GroupHeader = read_frame(recv, FrameKind::GroupHeader, MAX_CONTROL_FRAME_BYTES).await?;
    if header.channel_id != expected_channel {
        let _ = recv.stop(VarInt::from_u32(ERR_INVALID_SIGNATURE));
        return Err(ProtocolError::InvalidSignature("GroupHeader の ChannelId 不一致").into());
    }

    if header.kind == TrackKind::Video {
        let map = latest_keyframe_seq.read().await;
        if let Some(&latest_kf) = map.get(&header.track_id) {
            // 現行 GOP の全チャンクは group_seq >= latest_kf であるため、
            // strictly より小さい（旧 GOP に属する）チャンクのみを安全に早期スキップする。
            if header.group_seq < latest_kf {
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
                // 偽装親によるシーケンス汚染（DoS）を防ぐため、署名検証成功後かつ
                // キーフレーム先頭 Group のみで最新キーフレーム seq を更新する。
                if header.kind == TrackKind::Video && objects.first().is_some_and(|o| o.is_keyframe())
                {
                    let mut map = latest_keyframe_seq.write().await;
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
    /// 同一 GOP 内で 1 チャンクでも破棄された際、次キーフレームまで残りの差分を捨てるフラグ。
    video_gop_broken: Arc<AtomicBool>,
    /// 音声・メタデータ専用の有界送信チャネル（映像から独立して直列送出）。
    audio_tx: mpsc::Sender<Arc<CompleteGroup>>,
}

/// 映像トラック 1 GOP 分のバイト上限付き途中参加キャッシュ。
#[derive(Default)]
struct VideoGopCache {
    groups: VecDeque<Arc<CompleteGroup>>,
    total_bytes: usize,
    overflowed: bool,
}

/// 配信ノード・中継ノードで共有する下流子ピア管理とファンアウト機構。
#[derive(Clone)]
pub struct ChildRegistry {
    inner: Arc<RwLock<HashMap<PeerId, ChildEntry>>>,
    max_children: usize,
    child_queue_capacity: usize,
    dropped_groups: Arc<AtomicU64>,
    reset_expired_groups: Arc<AtomicU64>,
    video_gop_streams_opened: Arc<AtomicU64>,
    /// 途中参加用に保持する映像トラックごとの最新完全 GOP キャッシュ（バイト上限付き）。
    video_caches: Arc<RwLock<HashMap<u16, VideoGopCache>>>,
    video_cache_max_bytes: usize,
    /// 途中参加用に保持する非映像トラックごとの最新 Group キャッシュ。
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
        Self::with_video_cache_bytes(
            max_children,
            child_queue_capacity,
            group_cache_capacity,
            chat_history_capacity,
            crate::config::DEFAULT_VIDEO_CACHE_MAX_BYTES,
        )
    }

    /// 映像 GOP キャッシュ最大バイト数を指定して `ChildRegistry` を作成する。
    pub fn with_video_cache_bytes(
        max_children: usize,
        child_queue_capacity: usize,
        group_cache_capacity: usize,
        chat_history_capacity: usize,
        video_cache_max_bytes: usize,
    ) -> Self {
        Self {
            inner: Arc::new(RwLock::new(HashMap::new())),
            max_children,
            child_queue_capacity: child_queue_capacity.max(1),
            dropped_groups: Arc::new(AtomicU64::new(0)),
            reset_expired_groups: Arc::new(AtomicU64::new(0)),
            video_gop_streams_opened: Arc::new(AtomicU64::new(0)),
            video_caches: Arc::new(RwLock::new(HashMap::new())),
            video_cache_max_bytes: video_cache_max_bytes.max(1),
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

    /// 破棄カウンタへの共有ハンドルを返す。
    pub fn dropped_counter(&self) -> Arc<AtomicU64> {
        self.dropped_groups.clone()
    }

    /// 送信側でオープンした Video GOP 単方向ストリーム数を返す。
    pub fn video_gop_streams_opened(&self) -> u64 {
        self.video_gop_streams_opened.load(Ordering::Relaxed)
    }

    /// Video GOP 単方向ストリーム数カウンタへの共有ハンドルを返す。
    pub fn gop_streams_counter(&self) -> Arc<AtomicU64> {
        self.video_gop_streams_opened.clone()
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
        // 8 秒 GOP のミニチャンク（約 60〜134 件）や途中参加直後のバーストに耐えるよう最低 256 件を確保する。
        let (video_tx, video_rx) = mpsc::channel(self.child_queue_capacity.max(256));
        let (audio_tx, audio_rx) = mpsc::channel(self.child_queue_capacity.max(32));
        map.insert(
            hint.peer_id,
            ChildEntry {
                hint,
                conn,
                tx,
                video_tx,
                video_gop_broken: Arc::new(AtomicBool::new(false)),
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
        self.video_caches.write().await.clear();
        self.latest_groups.write().await.clear();
    }

    /// Group をキャッシュへ保存し、すべての子ピアへ非ブロッキングに配布する。
    ///
    /// Video トラックはバイト上限付きで GOP 全体をキャッシュする。1 GOP が上限を超過した場合は
    /// 途中欠けキャッシュを作らずその GOP のキャッシュを全破棄する。
    /// また、いずれかの子ピアへの `try_send` が失敗した場合は、同一 GOP の後続差分チャンクも
    /// すべて破棄して `dropped_groups` に計上し、次のキーフレームから復帰させる。
    pub async fn broadcast_group(&self, group: Arc<CompleteGroup>) {
        let is_video = group.header.kind == TrackKind::Video;
        let starts_keyframe = is_video && group.objects.first().is_some_and(|o| o.is_keyframe());

        if self.group_cache_capacity > 0 {
            if is_video {
                let bytes = group_payload_bytes(&group);
                let mut caches = self.video_caches.write().await;
                let entry = caches.entry(group.header.track_id).or_default();
                if starts_keyframe {
                    entry.groups.clear();
                    entry.total_bytes = 0;
                    if bytes <= self.video_cache_max_bytes {
                        entry.overflowed = false;
                        entry.groups.push_back(group.clone());
                        entry.total_bytes = bytes;
                    } else {
                        entry.overflowed = true;
                    }
                } else if !entry.overflowed && !entry.groups.is_empty() {
                    let next_total = entry.total_bytes.saturating_add(bytes);
                    if next_total <= self.video_cache_max_bytes {
                        entry.groups.push_back(group.clone());
                        entry.total_bytes = next_total;
                    } else {
                        // 途中欠け GOP をキャッシュしないよう、上限超過時点で当該 GOP 全体を破棄する。
                        entry.groups.clear();
                        entry.total_bytes = 0;
                        entry.overflowed = true;
                    }
                }
            } else {
                let mut cache = self.latest_groups.write().await;
                let deque = cache.entry(group.header.track_id).or_default();
                deque.push_back(group.clone());
                while deque.len() > self.group_cache_capacity {
                    deque.pop_front();
                }
            }
        }

        if is_video {
            let targets: Vec<(mpsc::Sender<Arc<CompleteGroup>>, Arc<AtomicBool>)> = self
                .inner
                .read()
                .await
                .values()
                .map(|entry| (entry.video_tx.clone(), entry.video_gop_broken.clone()))
                .collect();

            for (tx, broken_flag) in targets {
                if starts_keyframe {
                    broken_flag.store(false, Ordering::Relaxed);
                    if tx.try_send(group.clone()).is_err() {
                        broken_flag.store(true, Ordering::Relaxed);
                        self.dropped_groups.fetch_add(1, Ordering::Relaxed);
                    }
                } else if broken_flag.load(Ordering::Relaxed) {
                    self.dropped_groups.fetch_add(1, Ordering::Relaxed);
                } else if tx.try_send(group.clone()).is_err() {
                    broken_flag.store(true, Ordering::Relaxed);
                    self.dropped_groups.fetch_add(1, Ordering::Relaxed);
                }
            }
        } else {
            let senders: Vec<mpsc::Sender<Arc<CompleteGroup>>> = self
                .inner
                .read()
                .await
                .values()
                .map(|entry| entry.audio_tx.clone())
                .collect();

            for tx in senders {
                if tx.try_send(group.clone()).is_err() {
                    self.dropped_groups.fetch_add(1, Ordering::Relaxed);
                }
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
        let mut out = Vec::new();
        {
            let caches = self.video_caches.read().await;
            for entry in caches.values() {
                if !entry.overflowed {
                    for g in &entry.groups {
                        out.push(g.clone());
                    }
                }
            }
        }
        {
            let cache = self.latest_groups.read().await;
            for deque in cache.values() {
                for g in deque {
                    out.push(g.clone());
                }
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
    dropped_counter: Arc<AtomicU64>,
    gop_streams_counter: Arc<AtomicU64>,
    video_pending_max_bytes: usize,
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

        // 1. 映像 GOP ストリーム直列送出タスク（1 Video GOP = 1 QUIC 単方向ストリーム）
        let v_conn = conn.clone();
        let v_counter = reset_counter.clone();
        let v_dropped = dropped_counter.clone();
        let v_gop_streams = gop_streams_counter.clone();
        let pending_limit = video_pending_max_bytes.max(1);
        let video_task = AbortOnDrop(tokio::spawn(async move {
            let mut pending: VecDeque<(Arc<CompleteGroup>, usize)> = VecDeque::new();
            let mut pending_bytes: usize = 0;
            let mut broken_current_gop = false;
            // トラックごとの現在オープン中の Video GOP 送出ストリーム。
            let mut active_streams: HashMap<u16, SendStream> = HashMap::new();
            // 初期キャッシュと video_rx の境界で重複投入された Group（特にキーフレーム）をスキップするための最大 seq。
            let mut initial_max_seq: HashMap<u16, u64> = HashMap::new();
            for g in initial_video {
                initial_max_seq
                    .entry(g.header.track_id)
                    .and_modify(|m| *m = (*m).max(g.header.group_seq))
                    .or_insert(g.header.group_seq);
                let sz = group_payload_bytes(&g);
                pending_bytes = pending_bytes.saturating_add(sz);
                pending.push_back((g, sz));
            }

            loop {
                let Some((group, group_bytes)) = (if let Some(entry) = pending.pop_front() {
                    pending_bytes = pending_bytes.saturating_sub(entry.1);
                    Some(entry)
                } else {
                    loop {
                        match video_rx.recv().await {
                            Some(g) => {
                                if initial_max_seq
                                    .get(&g.header.track_id)
                                    .is_some_and(|&max_seq| g.header.group_seq <= max_seq)
                                {
                                    continue;
                                }
                                let sz = group_payload_bytes(&g);
                                break Some((g, sz));
                            }
                            None => break None,
                        }
                    }
                }) else {
                    break;
                };

                let _ = group_bytes;
                let track_id = group.header.track_id;
                let starts_kf = group.objects.first().is_some_and(|o| o.is_keyframe());
                if broken_current_gop && !starts_kf {
                    v_dropped.fetch_add(1, Ordering::Relaxed);
                    continue;
                }
                // 途中参加でキャッシュが空／超過だった場合、最初のキーフレーム到達まで何も送らない。
                if !starts_kf && !active_streams.contains_key(&track_id) {
                    continue;
                }
                if starts_kf {
                    broken_current_gop = false;
                    // 直前 GOP が正常完了して開いたままだった場合は FIN で閉じる。
                    if let Some(mut prev) = active_streams.remove(&track_id) {
                        let _ = prev.finish();
                    }
                }

                let (cancel_tx, cancel_rx) = oneshot::channel();
                let mut send_fut = if starts_kf {
                    let conn_ref = &v_conn;
                    let group_ref = &group;
                    let counter_ref = v_gop_streams.as_ref();
                    Box::pin(send_on_new_video_gop_stream_cancellable(
                        conn_ref,
                        group_ref,
                        cancel_rx,
                        object_pacing,
                        counter_ref,
                    )) as Pin<Box<dyn Future<Output = Result<(Option<SendStream>, GroupSendOutcome)>> + Send + '_>>
                } else {
                    let stream = active_streams.remove(&track_id).expect("active_streams contains track_id");
                    Box::pin(write_group_on_stream_cancellable(
                        stream,
                        &group,
                        cancel_rx,
                        object_pacing,
                    )) as Pin<Box<dyn Future<Output = Result<(Option<SendStream>, GroupSendOutcome)>> + Send + '_>>
                };
                let mut cancel_tx = Some(cancel_tx);
                let mut conn_broken = false;

                loop {
                    tokio::select! {
                        biased;
                        res = &mut send_fut => {
                            match res {
                                Ok((Some(stream), GroupSendOutcome::Completed)) => {
                                    active_streams.insert(track_id, stream);
                                }
                                Ok((None, GroupSendOutcome::ResetExpired)) => {
                                    v_counter.fetch_add(1, Ordering::Relaxed);
                                }
                                Ok((Some(mut stream), GroupSendOutcome::ResetExpired)) => {
                                    let _ = stream.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
                                    v_counter.fetch_add(1, Ordering::Relaxed);
                                }
                                Ok((None, GroupSendOutcome::Completed)) => {}
                                Err(_) => {
                                    conn_broken = true;
                                }
                            }
                            break;
                        }
                        maybe_next = video_rx.recv() => {
                            match maybe_next {
                                Some(next_group) => {
                                    if initial_max_seq
                                        .get(&next_group.header.track_id)
                                        .is_some_and(|&max_seq| next_group.header.group_seq <= max_seq)
                                    {
                                        continue;
                                    }
                                    let is_kf_start = next_group
                                        .objects
                                        .first()
                                        .is_some_and(|o| o.is_keyframe());
                                    let next_bytes = group_payload_bytes(&next_group);
                                    if is_kf_start {
                                        // 新しい GOP が来たため旧 GOP の未送出チャンクを破棄し、送信中も即 RESET。
                                        if let Some(mut prev) = active_streams.remove(&next_group.header.track_id) {
                                            let _ = prev.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
                                        }
                                        broken_current_gop = false;
                                        pending.clear();
                                        pending.push_back((next_group, next_bytes));
                                        pending_bytes = next_bytes;
                                        if let Some(tx) = cancel_tx.take() {
                                            let _ = tx.send(());
                                        }
                                    } else if broken_current_gop {
                                        v_dropped.fetch_add(1, Ordering::Relaxed);
                                    } else if pending_bytes.saturating_add(next_bytes) > pending_limit {
                                        // バイト上限超過：破損 GOP の差分を送り続けないよう残りをすべて破棄し次 KF を待つ。
                                        let cleared = pending.len() as u64;
                                        pending.clear();
                                        pending_bytes = 0;
                                        broken_current_gop = true;
                                        v_dropped.fetch_add(cleared + 1, Ordering::Relaxed);
                                        for (_, mut s) in active_streams.drain() {
                                            let _ = s.reset(VarInt::from_u32(ERR_GROUP_EXPIRED));
                                        }
                                        if let Some(tx) = cancel_tx.take() {
                                            let _ = tx.send(());
                                        }
                                    } else {
                                        pending_bytes = pending_bytes.saturating_add(next_bytes);
                                        pending.push_back((next_group, next_bytes));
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

            for (_, mut s) in active_streams.drain() {
                let _ = s.finish();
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
