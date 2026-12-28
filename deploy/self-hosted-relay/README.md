# 自前 `iroh-relay` Docker テンプレート

`Closed`（`close/1`）の高画質・低遅延配信向けの最小 `iroh-relay` 起動テンプレートです。

## 最小起動手順

1. `relay.example.com` の A/AAAA レコードを VPS へ向けます。
2. [relay.toml](relay.toml) の `hostname`（および証明書パスまたは `LetsEncrypt` 設定）を編集します。
3. ファイアウォールで `80/tcp`, `443/tcp`, `3478/udp` を開放します。
4. 起動します:

```bash
docker compose up -d
docker compose logs -f
```

5. `Closed` アプリの配信タブで `リレーURL(任意)` に `https://relay.example.com` を入力し、**「疎通確認」** を押して `疎通 OK` が出ることを確認します。

詳細な要件・帯域目安・セキュリティ上の注意点は [SELF-HOSTED-RELAY.md](../../docs/guides/SELF-HOSTED-RELAY.md) を参照してください。
