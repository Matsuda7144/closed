//! `close-protocol` で発生するエラー型定義。

use thiserror::Error;

/// プロトコルエンコード・検証・署名・チケット解析のエラー。
#[derive(Debug, Error)]
pub enum ProtocolError {
    /// 未対応のプロトコルバージョン。
    #[error("未対応のプロトコルバージョンです: expected={expected}, actual={actual}")]
    UnsupportedVersion { expected: u8, actual: u8 },

    /// 未知のフレーム種別。
    #[error("未知のフレーム種別です: 0x{0:02x}")]
    UnknownFrameKind(u8),

    /// 期待したフレーム種別と異なる。
    #[error("想定外のフレーム種別です: expected={expected:?}, actual={actual:?}")]
    UnexpectedFrameKind { expected: u8, actual: u8 },

    /// フレーム長がハード上限を超過。
    #[error("フレームサイズが上限を超過しました: len={len}, max={max}")]
    FrameTooLarge { len: usize, max: usize },

    /// Group の累積バイト長がハード上限を超過。
    #[error("Group サイズが上限を超過しました: len={len}, max={max}")]
    GroupTooLarge { len: usize, max: usize },

    /// 入力データが不足している。
    #[error("フレームヘッダの長さが不足しています: {0} bytes")]
    TruncatedHeader(usize),

    /// 文字列や配列のフィールド長が上限超過。
    #[error("フィールド '{field}' が上限を超過しました: len={len}, max={max}")]
    FieldTooLong {
        field: &'static str,
        len: usize,
        max: usize,
    },

    /// `postcard` のシリアライズ／デシリアライズ失敗。
    #[error("シリアライズ処理に失敗しました: {0}")]
    Codec(String),

    /// Ed25519 署名またはダイジェスト検証に失敗。
    #[error("署名またはダイジェストの検証に失敗しました: {0}")]
    InvalidSignature(&'static str),

    /// Base32 デコードまたは ID 長不正。
    #[error("不正な ID 形式です: {0}")]
    InvalidId(String),

    /// 招待チケット URI の形式不正または禁止パラメータ含有。
    #[error("不正な招待チケット URI です: {0}")]
    InvalidTicket(String),

    /// 招待チケットに禁止された IP / ホスト指定パラメータが含まれている。
    #[error("招待チケットに禁止されたクエリパラメータが含まれています: {0}")]
    ForbiddenTicketParam(String),
}
