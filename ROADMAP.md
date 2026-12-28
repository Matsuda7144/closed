# closed / close ロードマップ

## 全体方針

汎用 P2P ライブ配信プラットフォームとして設計が歪まないよう、**「仕様ドラフト → ヘッドレス CLI 実証 → Windows アプリ統合」** の順序で進める。GUI 統合はプロトコルの NAT 越え・遅延・フェイルオーバーを実機で叩き終えた後に開始する。

---

## Phase 0：仕様・設計基盤（現在のフェーズ）

- [x] リポジトリ骨格（`.gitignore`, `README.md`, `ROADMAP.md`）
- [x] プロトコル仕様ドラフト（[RFC-0001](docs/rfcs/RFC-0001-CLOSE-PROTOCOL-V1.md)）
- [x] Rust（`iroh`）コア ↔ .NET 10 Windows アプリのハイブリッド境界設計（[HYBRID-BOUNDARY.md](docs/architecture/HYBRID-BOUNDARY.md)）
- [x] 初期 ADR 策定
  - [ADR-0001](docs/adr/ADR-0001-PROJECT-VISION-AND-HYBRID-STACK.md)
  - [ADR-0002](docs/adr/ADR-0002-TWO-TIER-IP-PRIVACY-MODEL.md)

---

## Phase 1：最小ヘッドレス PoC（CLI 実証・実 WAN / Relay-Only 実証完了）

**目標**: GUI を作らずに、以下 1 本の実メディア配信・多段リレー・チャット・IP 秘匿モードを通す。

```text
OBS (RTMP) または合成映像 → Publisher → Relay A → Relay B → Viewer → libmpv 再生
```

- **環境準備**
  - [x] Rust ツールチェーン（`rustc 1.101.0` / `cargo 1.101.0`）および MSVC ビルドツールの動作確認
  - [x] `iroh = "1.7.0"` の採用と依存解決・`Cargo.lock` 固定
- **`crates/close-protocol`**（I/O 非依存の純粋クレート）
  - [x] 長さプレフィックス付きフレーミング、バージョン検証、ハード上限チェック
  - [x] `Control` / `Chat` / `GroupHeader` / `Object` の型定義と `postcard` シリアライザ
  - [x] Ed25519 + BLAKE3 による `GroupHeader` / `ChatBroadcast` 署名・検証ロジック
  - [x] 招待チケット（`close://v1/...`）のエンコード／デコード（生 IP 系パラメータ拒否）
  - [x] 単体テスト 6 件 PASS
- **`crates/close-node`**（`iroh` ベースの非同期ノード）
  - [x] `Endpoint` 起動（標準モード / `clear_ip_transports()` による Relay-Only モード / カスタムリレー URL 指定）
  - [x] 1 Group = 1 QUIC 単方向ストリーム配送と優先度設定（Control > Chat > Audio > Video）
  - [x] 送信途中 Video `Group` の `RESET_STREAM(ERR_GROUP_EXPIRED)` リアルタイム破棄と、受信側の `STOP_SENDING(ERR_GROUP_EXPIRED)` スキップ（署名検証後のみ `latest_video_seq` 更新でシーケンス汚染防止）
  - [x] 有界送信キューによるバックプレッシャー（満杯時の古い Group ドロップ）
  - [x] 途中参加（Late Join）向けの最新 `CodecConfig` + 直近 Group / チャットキャッシュ
  - [x] 視聴者 → 配信者 → 全ツリー配布のネイティブチャット経路（高優先度・重複排除）
  - [x] 容量超過時の `Redirect` 自動追従および `PeerHints`（上流親候補含む）による親切断時フェイルオーバー
  - [x] プライバシー安全な接続経路診断（`TransportKind`・`has_ip_path`・`has_relay_path`・`rtt_ms`、生 IP 非含有）
  - [x] オフライン E2E 統合テスト 6 件 PASS（多段リレー・途中参加・チャット・リダイレクト・フェイルオーバー・輻輳 `RESET_STREAM`・改ざん検知フェイルオーバー・Relay-Only 設定検証）
  - [x] 実 WAN（`presets::N0`）E2E テスト 2 件 PASS（招待チケットのみでの接続、および `RelayOnly` 時の `advertised_ip=false`・`has_ip_path=false` 実証）
    - 実測メモ（2026-12-28、※ `gop_latencies_ms` は `Group` 送出時刻→受信・検証完了のネットワーク伝送遅延であり、カメラ→画面のエンドツーエンド遅延ではない）:
      - `Standard`: `gop_latencies_ms=[119.7, 13.7, 13.9]`（`rtt_ms=220`、途中経過で `Direct` / 低遅延へ移行）
      - `RelayOnly`: `advertised_ip=false`, `selected=Relay`, `has_ip_path=false`, `has_relay_path=true`, `rtt_ms=372`, `gop_latencies_ms=[165.0, 193.4, 200.5]`（国内自前 `iroh-relay` で大幅短縮可能）
- **`crates/close-cli`**
  - [x] `publish` / `relay` / `view` サブコマンド（合成 GOP 配信、署名検証、遅延・経路サマリ `[PATH]`・`reset` 数表示、標準入力チャット、Ctrl+C 有限終了）
- **外部実機・受入検証（任意・Phase 2 と並行可）**
  - [ ] 異ネットワーク間（例：自宅回線＋スマホテザリング）での 2 端末手動実証
  - [ ] OBS 実映像入力および `libmpv` 再生との接続検証（Phase 2 で本格統合）

---

## Phase 2：Windows アプリ統合（`closed` デスクトップ版・実装＆ローカル E2E 完了）

**目標**: Phase 1 で確定した `close` v1 を C ABI 経由で .NET 10 Windows アプリへ統合し、実用クライアントを構築する。

- **`crates/close-ffi`**
  - [x] [HYBRID-BOUNDARY.md](docs/architecture/HYBRID-BOUNDARY.md) に基づく C ABI（`close_core.dll`）
  - [x] パニック境界（`catch_unwind`）、スレッドローカルエラー取得、明示的バッファ解放、イベント完了待機シャットダウン、ライブ Group アセンブラ
  - [x] Rust 側スモークテスト PASS（`ffi_publish_subscribe_smoke`）
- **`apps/Closed.Core`**（.NET 10）
  - [x] `[LibraryImport("close_core")]` + `[UnmanagedCallersOnly]` による安全な FFI ラッパー（`CloseRuntime` / `ClosePublisher` / `CloseSubscriber`）
  - [x] ループバック RTMP / Enhanced RTMP v2 取り込みサーバー（`ObsRtmpIngestServer`：Classic AVC/AAC + Enhanced `av01`/`hvc1`/`vp09`/`Opus`/`fLaC`）
  - [x] ループバック HTTP-FLV 配信サーバー（`LoopbackFlvStreamServer`：Classic / Enhanced FLV 無劣化再構成）
- **`apps/Closed.Windows`**（.NET 10 Windows デスクトップアプリ）
  - [x] `LibMpvLocator`（既存 `PeerCast Nova` 導入済み `libmpv-2.dll` を含む安全自動検出）＋ `LibMpvPlayer`（`wid` 埋め込み・低遅延設定）
  - [x] 視聴／リレータブ（招待チケット、標準 / Relay-Only 切替、中継上限、任意リレー URL、経路＆RTT 表示、音量／ミュート／FLV URL コピー）
  - [x] 配信 (OBS) タブ（タイトル、プライバシーモード、RTMP ポート、自動ストリームキー、チケット／URL コピー、広告 IP 有無表示）
  - [x] 内蔵チャットサイドパネル（配信者署名付き・連番表示・Enter 送信）
- **`apps/Closed.Tests`**（xUnit E2E テスト）
  - [x] `Ffi_Publish_Subscribe_Media_And_Chat_EndToEnd`
  - [x] `ObsRtmp_To_Close_To_LoopbackFlv_EndToEnd`
  - [x] `EnhancedRtmpV2_Av1_Opus_Parse_And_Forward`
- **品質・セキュリティ・UI 整備（完了）**
  - [x] ポップアウトプレイヤー（ショートカット・マウスジェスチャー・サイズ制御・公式 `libmpv` 自動導入）
  - [x] 配信者モデレーション（NG ワード / タイムアウト / BAN・マルチホップ送信者 Ed25519 署名検証）
  - [x] セキュリティ監査修正（サイズ上限・レート制限・DPAPI キー保護・展開安全性強化）
  - [x] GOP 整合性修正（バイト上限キャッシュ・`pending` 上限整合・欠損 GOP 破棄・`TrackReorder` 単体＆再現テスト）
  - [x] 標準モード IP 可視性の README / UI 明記と配信者既定 `Relay-Only` 化、CLI 遅延表記（`net_latency`）の明確化
- **実機受け入れ確認（次ステップ）**
  - [ ] 実 OBS Studio から `Closed.Windows` へ配信し、別端末・`libmpv` で映像・音声・チャットを通す手動受け入れ確認
  - [ ] PeerCast Nova の録画・無劣化 MP4 リマックス基盤や追っかけ再生 UI の移植（必要に応じ拡張）

---

## Phase 2.5：次期優先課題（Phase 3 から前倒し・基本対応完了）

- [x] **プロトコル構造改善：「1 Video GOP = 1 QUIC ストリーム（ストリーム内チャンク署名）」への移行**
  - `UNI_STREAM_VIDEO_GOP = 0x03` により GOP 内の順序逆転・欠番バッファ超過・タイムアウト誤破棄を構造的に解消
  - 受信側での厳格な先頭キーフレーム・連番・累積上限（64 MiB）検証を実装し、RFC-0001 へ反映
- [x] **自前 `iroh-relay`（配信者向け高帯域リレー）対応の前倒し**
  - 招待チケットおよび `PeerHint` の `relay_url` を視聴者が手動入力なしで自動適用し、`EndpointAddr::with_relay_url` で直接解決
  - Windows UI（視聴・配信タブ）へ URL 検証＆ **「疎通確認」** ボタンを追加
  - 構築ガイド（[SELF-HOSTED-RELAY.md](docs/guides/SELF-HOSTED-RELAY.md)）と Docker Compose テンプレート（[deploy/self-hosted-relay/](deploy/self-hosted-relay/)）を整備

---

## Phase 3：拡張・プロダクト化

- 自前 `iroh-relay` の自動構成・ホスティング支援（基本対応・ガイドは Phase 2.5 へ前倒し）
- プライベート／招待限定配信向けのエンドツーエンド暗号化（視聴鍵・招待トークン）
- マルチトラック／ABR（高画質層＋低帯域層の同時配信・上り帯域に応じた自動切替）
- 署名付き分散ディレクトリ（チャンネル一覧・検索・複数ディレクトリフェデレーション）
- 複数親／ストライピング等のさらなる耐障害性向上
- インストーラー、コード署名、自動更新、クラッシュ診断の整備
