using System.Diagnostics;
using System.Net.Http;

namespace Closed.Core.Network;

/// <summary>自前または指定 <c>iroh-relay</c> サーバーの疎通確認結果（生 IP 非含有）。</summary>
public sealed record RelayProbeResult(
    bool Succeeded,
    long? RttMs,
    int? StatusCode,
    string Message);

/// <summary>
/// カスタム <c>iroh-relay</c> URL の検証および HTTPS/HTTP 疎通確認ヘルパー。
/// 検証ルールは Rust コア（<c>NodeConfig::validate</c> / <c>InviteTicket::from_uri</c>）と一致させる。
/// </summary>
public static class RelayServerProbe
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// リレー URL を検証する。空欄は「公開リレー（n0）を使用」として有効扱い（<paramref name="normalizedUri"/> は <c>null</c>）。
    /// </summary>
    public static bool TryValidateUrl(string? rawUrl, out Uri? normalizedUri, out string? errorMessage)
    {
        normalizedUri = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return true;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            errorMessage = "リレー URL の形式が不正です（例: https://relay.example.com）。";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errorMessage = "認証情報（user:pass@）を含むリレー URL は許可されていません。";
            return false;
        }

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            errorMessage = "生 IP アドレスを含むリレー URL は許可されていません。ドメイン名を指定してください。";
            return false;
        }

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isLocalHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !isLocalHttp)
        {
            errorMessage = "https://（または開発用 http://localhost）スキームを指定してください。";
            return false;
        }

        normalizedUri = uri;
        return true;
    }

    /// <summary>指定リレー URL への到達性と応答時間を計測する（生 IP をメッセージに含めない）。</summary>
    public static async Task<RelayProbeResult> ProbeAsync(
        string? rawUrl,
        HttpMessageInvoker? invoker = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new RelayProbeResult(
                true,
                null,
                null,
                "空欄のため公開リレー（n0）を使用します。");
        }

        if (!TryValidateUrl(rawUrl, out var uri, out var error) || uri is null)
        {
            return new RelayProbeResult(false, null, null, error ?? "リレー URL が不正です。");
        }

        HttpClient? ownedClient = null;
        HttpMessageInvoker client;
        if (invoker is not null)
        {
            client = invoker;
        }
        else
        {
            ownedClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = DefaultTimeout,
            };
            client = ownedClient;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DefaultTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);

            var sw = Stopwatch.StartNew();
            using var resp = await client.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            var status = (int)resp.StatusCode;
            var rttMs = sw.ElapsedMilliseconds;
            if (status >= 500)
            {
                return new RelayProbeResult(
                    false,
                    rttMs,
                    status,
                    $"リレーサーバー応答異常（{uri.Host} / HTTP {status}）");
            }

            return new RelayProbeResult(
                true,
                rttMs,
                status,
                $"疎通 OK（{uri.Host} / HTTP {status} / RTT {rttMs}ms）");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RelayProbeResult(
                false,
                null,
                null,
                $"リレーサーバー接続タイムアウト（{uri.Host} / 5秒超過）");
        }
        catch (HttpRequestException)
        {
            return new RelayProbeResult(
                false,
                null,
                null,
                $"リレーサーバーへ接続できませんでした（{uri.Host} / DNS・TLS・ポート設定を確認してください）");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RelayProbeResult(
                false,
                null,
                null,
                $"疎通確認に失敗しました（{uri.Host}: {ex.GetType().Name}）");
        }
        finally
        {
            ownedClient?.Dispose();
        }
    }
}
