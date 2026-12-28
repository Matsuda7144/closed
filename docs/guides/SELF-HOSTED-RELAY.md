# 自前 `iroh-relay` 構築ガイド（Closed / `close/1`）

`Closed` は既定で公開リレー（`presets::N0`）を使用しますが、**本番の高画質配信（4〜12 Mbps 以上）や `Relay-Only` モードでの安定・低遅延運用**では、配信者自身が国内 VPS 上に用意した自前 `iroh-relay` の利用を推奨します。

---

## 1. 公開リレーと自前リレーの違い

| 項目 | 公開リレー（n0） | 自前 `iroh-relay`（国内 VPS） |
| --- | --- | --- |
| 準備コスト | 不要（初期設定） | VPS + ドメイン + Docker |
| 帯域・レート制限 | 共用（高画質配信に不向き） | 専有（契約回線上限まで） |
| 遅延（RTT 目安） | 数百 ms になる場合あり | 国内間なら概ね 5〜25 ms |
| 自宅 IP 秘匿（`Relay-Only`） | 対応 | 対応（隣接ピアから自宅 IP 隠蔽） |

> 暗号化はクライアント間の **TLS 1.3 エンドツーエンド** のため、リレーサーバー自身も映像・音声・チャットの内容は読めません。

---

## 2. 必要なもの

1. **Linux VPS**（Ubuntu 24.04 等、国内リージョン推奨・メモリ 1 GB 以上・上り帯域に余裕のあるプラン）
2. **独自ドメインまたはサブドメイン**（例: `relay.example.com`）
   - **ドメインが必須な理由**: `Closed` は招待チケットや UI に生 IP を含めない設計（`ADR-0002`）のため、`https://1.2.3.4` のような生 IP 指定 URL は拒否します。
3. **開放ポート**:
   - `80/tcp`（Let's Encrypt 認証・HTTP）
   - `443/tcp`（HTTPS / WebSocket リレー本体）
   - `3478/udp`（STUN）

---

## 3. 起動手順（Docker Compose）

リポジトリ内のテンプレート（[deploy/self-hosted-relay/](../../deploy/self-hosted-relay/)）を利用できます。

1. DNS に `relay.example.com` の A レコード（必要なら AAAA レコード）を登録します。
2. VPS へテンプレート（`docker-compose.yml` と `relay.toml`）を配置します。
3. [relay.toml](../../deploy/self-hosted-relay/relay.toml) を編集し、`hostname` と TLS 証明書設定（`Manual` または `LetsEncrypt`）を合わせます。
4. コンテナを起動します。

```bash
docker compose up -d
docker compose logs -f
```

---

## 4. `Closed` アプリでの設定と視聴者の挙動

### 配信者側
1. メイン画面の **「配信 (OBS)」** タブを開きます（既定の接続設定は安全側の `IP秘匿（Relay-Only）`）。
2. **`リレーURL(任意)`** に `https://relay.example.com` を入力します。
3. 横の **「疎通確認」** ボタンを押し、`疎通 OK（relay.example.com / HTTP ... / RTT ...ms）` と表示されることを確認します。
4. **「配信開始」** を押すと、発行される招待チケット（`close://v1/...?relay=https%3A%2F%2Frelay.example.com...`）に自前リレー URL が自動で埋め込まれます。

### 視聴者側
- **手動でリレー URL を入力する必要はありません。**
- 配信者から受け取った招待チケットを貼り付けて接続するだけで、`Closed` コアがチケットおよび `PeerHint` 内の `relay_url` を自動適用して自前リレー経由で接続・リダイレクト・フェイルオーバーします。

---

## 5. 帯域の目安（`Relay-Only` 配信時）

配信者 → リレーの入力 1 本 ＋ リレーから直接子（`max_children`）への出力本数ぶんの上り帯域を消費します。

| 配信ビットレート | 子数 2（計 2 本出力） | 子数 4（計 4 本出力） | 子数 8（計 8 本出力） |
| --- | --- | --- | --- |
| 3 Mbps | 約 6 Mbps | 約 12 Mbps | 約 24 Mbps |
| 6 Mbps | 約 12 Mbps | 約 24 Mbps | 約 48 Mbps |
| 10 Mbps | 約 20 Mbps | 約 40 Mbps | 約 80 Mbps |

※ リレー配下の視聴者同士が標準モードで P2P 中継すれば、リレーサーバーの帯域消費は配信者の直接の子数分に抑えられます。

---

## 6. セキュリティと運用の注意点

- **HTTPS 必須**: 本番運用は必ず `https://`（開発用ローカル検証のみ `http://localhost` を許可）を使用してください。
- **メトリクス非公開**: `enable_metrics = true` にする場合は外部公開せず `127.0.0.1` に限定してください。
- **転送量課金に注意**: クラウド VPS は月間転送量の上限・従量課金条件を事前に確認してください。
- **URL に生 IP・認証情報を含めない**: `https://1.2.3.4` や `https://user:pass@relay.example.com` は `Closed` 側で拒否されます。
