<p align="center">
  <img src="apps/Closed.Windows/Assets/closed.png" width="96" alt="Closed icon" />
</p>

<h1 align="center">Closed</h1>

<p align="center">
  ポート開放不要・低遅延・高画質・内蔵チャット・IP 保護を備えた、次世代 P2P ライブ配信プラットフォーム（プロトコル: <code>close/1</code>）
</p>

---

**Closed** は、**`close`** プロトコル（ALPN: `/close/1`）を中核とした P2P ライブ配信基盤および Windows デスクトップアプリです。  
既存の PeerCast / PCP との互換性をあえて持たず、現代のネットワーク環境（IPv4 over IPv6 / CGNAT / モバイル回線）と現代のコーデック（AV1 / HEVC / Opus 等）を前提にゼロから設計されています。

---

## 5 つのコア価値

1. **ポート開放不要（Zero Port-Forwarding）**  
   `iroh` / QUIC による UDP ホールパンチングと暗号化ブラインドリレーの自動フォールバックを標準装備。CGNAT や MAP-E / DS-Lite 環境でも設定なしで配信・中継できます。
2. **低遅延（Low Latency）**  
   `Track / Group (GOP) / Object` モデルで **1 Video GOP = 1 QUIC 単方向ストリーム（`UNI_STREAM_VIDEO_GOP`）** として配送し、GOP 内の順序保証・Head-of-Line Blocking 解消・各 60ms ミニチャンク逐次署名検証を両立。回線輻輳時や新キーフレーム到着時は旧 GOP を即 `RESET_STREAM` し、最新映像へ追従します。
3. **高画質・コンテナ非依存（Modern Codecs）**  
   FLV 等の古いコンテナをワイヤーに流さず、`CodecConfig`＋タイムスタンプ付き生フレームオブジェクトとして配送。Enhanced RTMP v2 経由で AV1 / HEVC / VP9 / H.264、Opus / FLAC / AAC を無劣化のまま扱えます。
4. **内蔵リアルタイムチャット（Native Chat Track）**  
   映像・音声とは別トラック／高優先度ストリームでチャットを配送。配信者および送信者双方の Ed25519 署名と連番付与により、マルチホップ中継でもなりすましや誤 BAN を防ぎます。
5. **2 段階 IP 保護モデル（Privacy by Design）**  
   標準モードでもディレクトリ・招待チケット・UI・チャットには生 IP アドレスを一切出しません（`EndpointId` のみ）。ただし、**標準モードで直接 P2P 接続が確立された場合、ネットワーク層では接続先の相手ピアに自分の IP アドレスが見えます**。隣接ピアからも IP を隠蔽したい場合は IP 秘匿モード（`Relay-Only`）を使用してください（Windows アプリの配信者初期設定は安全側の `Relay-Only` です）。

---

## 実装済み機能

### プロトコルコア（Rust / `iroh 1.7.0`）
- 標準 P2P 優先モード / IP 秘匿（`RelayOnly`）モード切替
- 生 IP 非含有の招待チケット（`close://v1/...`）および厳格なリレー URL 検証
- Ed25519 + BLAKE3 増分ダイジェストによるメディア Group 署名検証・改ざん検知時の即切断＆フェイルオーバー
- マルチホップ対応の署名付き `ChatPost`（送信者本人検証・リプレイ防止・タイムスタンプ検証）
- 容量上限時の自動 `Redirect` と `PeerHints` によるバックアップ親自動切替
- 配信者モデレーション（NG ワード / タイムアウト / BAN・即時切断、配信者自身は保護、リレー経由の孫ピア単位で適用）
- 各種リソース上限（同時ハンドシェイク / 単方向ストリーム / トラック数 / レート制限 / 各種サイズ上限）

### Windows デスクトップアプリ（.NET 10 / `libmpv`）
- **OBS Studio 連携**：IPv4 ループバック専用の RTMP / Enhanced RTMP v2 取り込みサーバー（`AV1` / `HEVC` / `VP9` / `AVC` / `Opus` / `FLAC` / `AAC`）、未認証ハンドシェイク並列化＆3 秒タイムアウト、配信停止時の即時強制切断
- **ポップアウトプレイヤー**：
  - `libmpv-2.dll` 埋め込み低遅延再生・D3D11VA ゼロコピー HW デコード
  - 公式 `libmpv`（LGPL `v0.42.0`）ワンクリック自動導入（SHA-256 検証・承認済み GitHub CDN 限定・展開サイズ＆エントリ上限・Zip Slip / リパースポイント防止）
  - ネイティブチャットサイドパネル・配信者 `[配信者]` ゴールドバッジ・コメント OSD（`$` エスケープ無害化）
  - キーボードショートカット一式（`F`/`F11`, `Esc`, `P`, `B`, `C`, `T`, `Space`, `R`, `[`/`]`/`Backspace`, `↑`/`↓`/`M`/`N`, `A`/`Shift+A`, `G`/`K`/`Z`/`Shift+Z`/`0`, `S`/`Shift+S`, `←`/`→`）※入力欄フォーカス中・`Ctrl`/`Alt` 押下時は自動無効化
  - 右ドラッグマウスジェスチャー 14 種（OSD プレビュー・`Esc` キャンセル対応）、右クリック＋ホイール動作切替、ミドルクリック動作切替
  - 倍率メニュー（`25%〜200%`）・固定サイズメニュー・起動時 100% 自動リサイズ・チャット開閉時の映像サイズ維持・画面端スナップ＆枠なし端リサイズ・ミニプレイヤー位置／サイズ個別記憶
- **配信者管理 UI**：GitHub Dark 配色、オリジナルアイコン、配信者初期設定 `IP秘匿（Relay-Only）` とプライバシー注意表示、コメント右クリックからのモデレーション＆短縮 `PeerId` 表示切替
- **設定自動保存・機密保護**：`%LOCALAPPDATA%\Closed\settings.json` へ原子的保存（ストリームキーは Windows DPAPI 暗号化保護）

---

## ディレクトリ構成

```text
closed/
├─ Cargo.toml                           # Rust ワークスペース定義
├─ Closed.sln                           # .NET 10 ソリューション
├─ crates/
│  ├─ close-protocol/                   # 純粋フレーミング・型定義・Ed25519 署名・チケット検証
│  ├─ close-node/                       # iroh トランスポート・リレー・チャット・モデレーション
│  ├─ close-ffi/                        # C ABI 動的ライブラリ（close_core.dll）
│  └─ close-cli/                        # ヘッドレス PoC 用 CLI
├─ apps/
│  ├─ Closed.Core/                      # FFI ラッパー・OBS RTMP 取り込み・FLV 供給・設定・libmpv 導入
│  ├─ Closed.Windows/                   # .NET 10 WinForms アプリ（MainForm / PopoutPlayerForm）
│  └─ Closed.Tests/                     # xUnit 単体・結合テスト
└─ docs/
   ├─ rfcs/
   │  └─ RFC-0001-CLOSE-PROTOCOL-V1.md  # close プロトコル v1 仕様ドラフト
   ├─ architecture/
   │  └─ HYBRID-BOUNDARY.md             # Rust コア ↔ .NET 10 境界設計
   └─ adr/
      ├─ ADR-0001-PROJECT-VISION-AND-HYBRID-STACK.md
      └─ ADR-0002-TWO-TIER-IP-PRIVACY-MODEL.md
```

---

## ビルド・起動手順

### 前提ツール
- Windows 10 / 11（64-bit）
- **Rust ツールチェーン（`rustup` / `cargo`）＋ MSVC ビルドツール**
- **.NET 10 SDK**

### ビルドと起動

```powershell
# 1. Rust プロトコルコア（close_core.dll）を Release ビルド
cargo build --workspace --release

# 2. .NET 10 Windows アプリを Release ビルド
dotnet build Closed.sln -c Release

# 3. 起動
.\apps\Closed.Windows\bin\Release\net10.0-windows\Closed.Windows.exe
```

初回再生時に `libmpv-2.dll` が見つからない場合は、視聴タブの **「公式 libmpv 導入」** ボタンから自動ダウンロード・SHA-256 検証・配置ができます。

### テスト実行

```powershell
cargo test --workspace
dotnet test Closed.sln -c Release --no-build
```

> 実 WAN 環境（`presets::N0`）を使う結合テスト `wan_relay_e2e` はデフォルトで `ignored` に設定されています。

### 運用・計測上の注意
- **公開リレー（n0）と自前リレー**：デフォルトの公開リレー（`presets::N0`）は接続確認や小規模配信向けです。本番の高画質配信では帯域・遅延の面から**自前 `iroh-relay` の URL 指定を推奨**します（構築手順は [SELF-HOSTED-RELAY.md](docs/guides/SELF-HOSTED-RELAY.md)、Docker テンプレートは [deploy/self-hosted-relay/](deploy/self-hosted-relay/)）。UI の **「疎通確認」** ボタンから設定を事前検証できます。
- **遅延指標の意味**：CLI やテスト出力の `net_latency` / `gop_latencies_ms` は **`Group` の送出時刻から受信・署名検証完了までのネットワーク伝送遅延**です。カメラ・OBS エンコード・プレイヤー描画までを含むエンドツーエンド遅延ではありません。

---

## ドキュメント一覧

- ロードマップ: [ROADMAP.md](ROADMAP.md)
- 自前 `iroh-relay` 構築ガイド: [SELF-HOSTED-RELAY.md](docs/guides/SELF-HOSTED-RELAY.md)（テンプレート: [deploy/self-hosted-relay/](deploy/self-hosted-relay/)）
- プロトコル仕様ドラフト: [RFC-0001-CLOSE-PROTOCOL-V1.md](docs/rfcs/RFC-0001-CLOSE-PROTOCOL-V1.md)
- ハイブリッド境界設計: [HYBRID-BOUNDARY.md](docs/architecture/HYBRID-BOUNDARY.md)
- 設計判断記録（ADR）:
  - [ADR-0001: プロジェクト方針と Rust/iroh + .NET 10 ハイブリッド構成](docs/adr/ADR-0001-PROJECT-VISION-AND-HYBRID-STACK.md)
  - [ADR-0002: 2 段階 IP 保護モデル](docs/adr/ADR-0002-TWO-TIER-IP-PRIVACY-MODEL.md)
