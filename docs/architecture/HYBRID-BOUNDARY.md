# Rust コア ↔ .NET 10 Windows アプリ ハイブリッド境界設計

このドキュメントは、`closed` における **Rust プロトコルコア（`close_core.dll`）** と **.NET 10 Windows アプリ（`Closed.Windows`）** の責務分離、FFI 境界、メモリ所有権、および PeerCast Nova 資産の選択的再利用方針を定める。

---

## 1. 全体構成と依存方向

PeerCast Nova で確立した **Control Plane / Data Plane 分離** と **有界バックプレッシャー** を、そのまま言語境界（Rust ↔ .NET）に適用する。

```text
┌────────────────────────────────────────────────────────────────────┐
│  apps/Closed.Windows (.NET 10 / Windows)                           │
│  - UI（配信・視聴・リレー状態・設定・内蔵チャット）                 │
│  - OBS 取り込み（Enhanced RTMP v2 → CodecConfig + 生フレーム抽出）  │
│  - 再生（libmpv）・追っかけ再生・録画・無劣化 MP4 リマックス        │
└─────────────────────────┬────────────────────────┬─────────────────┘
       Control API (低頻度)│                        │ Data API (高頻度)
  スナップショット/コマンド│                        │ 借用スライス/有界キュー
┌─────────────────────────▼────────────────────────▼─────────────────┐
│  crates/close-ffi (C ABI: close_core.dll)                          │
│  - 不透明ハンドル（*mut CloseNodeHandle）                          │
│  - パニックを絶対に FFI 境界の外へ漏らさない（catch_unwind）        │
└─────────────────────────────────┬──────────────────────────────────┘
                                  │
┌─────────────────────────────────▼──────────────────────────────────┐
│  crates/close-node (Rust / tokio / iroh)                           │
│  - iroh Endpoint 管理（標準 / Relay-Only / カスタムリレー）         │
│  - リレーツリー・PeerHint・自動フェイルオーバー・有界バッファ       │
│  - Chat 集約・モデレーションフック・高優先度配布                    │
└─────────────────────────────────┬──────────────────────────────────┘
                                  │
┌─────────────────────────────────▼──────────────────────────────────┐
│  crates/close-protocol (Rust / I/O 非依存)                         │
│  - フレーミング / 型定義 / 上限チェック / Ed25519 署名検証          │
└────────────────────────────────────────────────────────────────────┘
```

---

## 2. 責務分離

| 関心事 | Rust コア（`close-*`） | .NET 10 アプリ（`Closed.Windows`） |
|---|---|---|
| QUIC / `iroh` / NAT 越え / Relay-Only | **所有** | 触らない（設定値を渡すだけ） |
| `EndpointId` / `ChannelId` 鍵管理・署名検証 | **所有** | 公開 ID / 招待 URI のみ扱う |
| リレーツリー・フェイルオーバー・GOP 破棄 | **所有** | 状態スナップショットを表示 |
| チャット配送・連番検証・レート制限 | **所有** | UI 表示・入力・NG ルール評価・モデレーション操作 |
| OBS（RTMP / Enhanced RTMP v2）受信 | 触らない | **所有**（フレーム単位に分解して Rust へ渡す） |
| 映像/音声デコード・表示（`libmpv`） | 触らない | **所有**（Rust から受けたフレームを供給） |
| 録画・タイムシフト・MP4 リマックス | 触らない | **所有** |
| 設定ファイル永続化・自動更新・OS 連携 | 触らない（鍵ファイルパス等は引数で受領） | **所有** |

---

## 3. クレート／プロジェクト構成

| パス | 役割 | 開始フェーズ |
|---|---|---|
| `crates/close-protocol` | 純粋な型・フレーミング・招待 URI・署名検証。ネットワークや tokio に依存しない。 | Phase 1 |
| `crates/close-node` | `iroh` トランスポート、リレーエンジン、チャット配送、IP 保護モード制御。 | Phase 1 |
| `crates/close-cli` | `publish` / `relay` / `view` / `chat` の検証用 CLI。 | Phase 1 |
| `crates/close-ffi` | `cdylib` として `close_core.dll` を生成する薄い C ABI ラッパー。 | Phase 2 |
| `apps/Closed.Windows` | .NET 10 の Windows デスクトップアプリ本体。 | Phase 2 |

---

## 4. C ABI 境界設計（`close_core.dll` 案）

.NET 10 側からは **`[LibraryImport("close_core")]`（ソース生成 P/Invoke）** で呼び出す。  
文字列はすべて **UTF-8（ptr + len）** とし、複雑な構造体や可変長データは固定ヘッダ＋明示的な長さ、またはバージョン付き JSON（Control Plane のみ）に限定する。

### 4.1 API サーフェス最小案

```c
// エラーコード
typedef int32_t CloseStatus; // 0 = OK, 負値 = エラー（引数不正/上限超過/停止済み/署名異常 等）

// 不透明ハンドル
typedef struct CloseNodeHandle CloseNodeHandle;
typedef struct CloseSessionHandle CloseSessionHandle;

// コールバック（Data Plane: ポインタはコールバック実行中のみ有効）
typedef void (*CloseOnMediaObjectFn)(
    void* user_data,
    uint16_t track_id,
    uint64_t group_seq,
    uint32_t object_seq,
    int64_t pts_us,
    int64_t dts_us,
    uint8_t flags,
    const uint8_t* data_ptr,
    size_t data_len
);

// コールバック（Control Plane: UTF-8 JSON イベント。ポインタはコールバック中のみ有効）
typedef void (*CloseOnEventJsonFn)(
    void* user_data,
    const uint8_t* json_ptr,
    size_t json_len
);

// ライフサイクル
CloseStatus close_node_create(const uint8_t* config_json_ptr, size_t config_json_len, CloseNodeHandle** out_node);
CloseStatus close_node_shutdown(CloseNodeHandle* node, uint32_t timeout_ms);
void        close_node_free(CloseNodeHandle* node);

// 配信（Publisher）
CloseStatus close_publish_start(CloseNodeHandle* node, const uint8_t* spec_json_ptr, size_t spec_json_len, CloseSessionHandle** out_session);
CloseStatus close_publish_push_object(
    CloseSessionHandle* session,
    uint16_t track_id,
    uint8_t is_group_start,
    int64_t pts_us,
    int64_t dts_us,
    uint8_t flags,
    const uint8_t* data_ptr,
    size_t data_len
);

// 視聴・リレー（Viewer / Relay）
CloseStatus close_subscribe_start(
    CloseNodeHandle* node,
    const uint8_t* ticket_utf8_ptr,
    size_t ticket_utf8_len,
    uint32_t max_children,
    CloseOnMediaObjectFn on_object,
    CloseOnEventJsonFn on_event,
    void* user_data,
    CloseSessionHandle** out_session
);

// チャット
CloseStatus close_chat_post(CloseSessionHandle* session, const uint8_t* text_utf8_ptr, size_t text_utf8_len);

// セッション停止・解放
CloseStatus close_session_stop(CloseSessionHandle* session, uint32_t timeout_ms);
void        close_session_free(CloseSessionHandle* session);

// Rust が割り当てた返却バッファを解放する必要がある場合の共通解放関数
void        close_bytes_free(uint8_t* ptr, size_t len);
```

### 4.2 所有権・スレッド・安全規約
1. **パニック境界**: すべての `extern "C"` 関数を `std::panic::catch_unwind` で囲み、パニックを .NET プロセスへ伝播させない。
2. **コールバック借用**: `on_object` / `on_event` に渡されるポインタは **コールバック実行中のみ有効**。C# 側で保持が必要な場合は即座に自前の有界プール／チャネルへコピーする。
3. **逆方向（C# → Rust）の借用**: `close_publish_push_object` 等の呼び出し中に Rust が同期コピーまたは所有権移転を終えるため、関数が返った直後に C# 側がバッファを再利用しても安全にする。
4. **有界バックプレッシャー**: Data Plane のコールバックで長時間ブロックしないこと。遅いコンシューマーに対しては Rust 側の有界キューが溢れを検出し、古い Video Group の破棄または明確なイベント通知（`media_dropped`）を発行する。
5. **有限シャットダウン**: `close_node_shutdown` / `close_session_stop` は指定 `timeout_ms` 以内に必ず戻り、残存タスクをキャンセル・クリーンアップしてから `*_free` で解放する。
6. **Control / Data 分離**: ペイロードバイト列を JSON イベントやログに絶対に載せない。

---

## 5. PeerCast Nova 資産の選択的再利用方針（Phase 2）

Phase 2 で `apps/Closed.Windows` を構築する際、PeerCast Nova の資産は **「プロトコル非依存で汎用性の高いもの」のみを選別して流用** し、PeerCast 特有の概念は持ち込まない。

| 分類 | 対象資産 | 方針 | 理由 |
|---|---|---|---|
| **再利用候補** | Enhanced RTMP v2 取り込み（AV1/HEVC/VP9/Opus 等） | 流用・抽出 | OBS からの高画質入力を最短で確立できるため |
| **再利用候補** | `libmpv` 内蔵プレイヤー制御・追っかけ再生 UI | 流用・整理 | Windows 上での安定した低遅延再生実績があるため |
| **再利用候補** | 純 C# 無劣化 MP4 リマックス／録画基盤 | 流用 | コンテナ非依存の生フレーム／タイムスタンプ設計と相性が良いため |
| **再利用候補** | Control/Data Plane 分離・有界リソース・ADR 運用文化 | 設計継承 | 品質・安全性・保守性を維持するため |
| **持ち込まない** | `Nova.Protocol.Pcp` および HTTP/503・FLV 境界前提 | 非採用 | `close` プロトコルと根本的に構造が異なるため |
| **持ち込まない** | レガシー YP（`index.txt` 等）・ポート開放確認／UPnP 前提 | 非採用 | `iroh` の NAT 越え・招待リンク・将来の署名付きディレクトリに置換するため |
| **持ち込まない** | 外部 BBS スレッド・PeCaRecorder 設定インポーター | 非採用 | 汎用プラットフォームではプロトコル内蔵チャットに一本化するため |
