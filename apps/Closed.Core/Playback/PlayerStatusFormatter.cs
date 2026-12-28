using System.Globalization;
using System.Text;

namespace Closed.Core.Playback;

/// <summary>ポップアウトプレイヤー下部ステータスバーに表示するスナップショット（生 IP 非含有）。</summary>
public sealed record PlayerStatusSnapshot(
    string Title,
    string? Codec,
    string? Route,
    int ChildCount,
    double? BitrateKbps,
    double? Fps,
    int Width,
    int Height,
    string? Hwdec,
    double? CpuPercent,
    TimeSpan Uptime,
    string? LoudnessBadge = null);

/// <summary>
/// PeerCast Nova（PCRPlayer 風）の下部ステータスバーおよびチャット OSD 文字列フォーマッタ。
/// </summary>
public static class PlayerStatusFormatter
{
    public static string FormatLeftText(PlayerStatusSnapshot s)
    {
        var sb = new StringBuilder(160);
        var title = SanitizeInline(s.Title);
        var codec = SanitizeInline(s.Codec);
        if (!string.IsNullOrEmpty(title))
        {
            sb.Append(title);
            if (!string.IsNullOrEmpty(codec))
            {
                sb.Append(" (").Append(codec).Append(')');
            }
        }

        if (!string.IsNullOrEmpty(s.Route) || s.ChildCount > 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            var route = string.IsNullOrEmpty(s.Route) ? "Connecting" : s.Route;
            sb.Append('[').Append(route).Append(" | 子=").Append(s.ChildCount.ToString(CultureInfo.InvariantCulture)).Append(']');
        }

        if (!string.IsNullOrEmpty(s.LoudnessBadge))
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(s.LoudnessBadge);
        }

        var metrics = new List<string>(4);
        if (s.BitrateKbps is > 0)
        {
            metrics.Add(string.Create(CultureInfo.InvariantCulture, $"{s.BitrateKbps.Value:F0} kbps"));
        }
        if (s.Fps is > 0.5)
        {
            metrics.Add(string.Create(CultureInfo.InvariantCulture, $"({s.Fps.Value:F0})"));
        }
        if (s.Width > 0 && s.Height > 0)
        {
            metrics.Add(string.Create(CultureInfo.InvariantCulture, $"{s.Width}x{s.Height}"));
        }
        if (!string.IsNullOrEmpty(s.Hwdec) && s.Hwdec != "-")
        {
            metrics.Add($"[{s.Hwdec}]");
        }

        if (metrics.Count > 0)
        {
            if (sb.Length > 0) sb.Append("  ");
            sb.Append(string.Join(' ', metrics));
        }

        return sb.ToString();
    }

    public static string FormatUptime(TimeSpan uptime)
    {
        var clamped = uptime < TimeSpan.Zero ? TimeSpan.Zero : uptime;
        var hours = (long)Math.Floor(clamped.TotalHours);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{hours:00}:{clamped.Minutes:00}:{clamped.Seconds:00}");
    }

    public static string FormatRightTimeText(TimeSpan uptime, bool showClock, DateTime now) =>
        showClock
            ? now.ToString("HH:mm", CultureInfo.InvariantCulture)
            : FormatUptime(uptime);

    public static string FormatVolumeText(int volume0To100, bool muted)
    {
        if (muted)
        {
            return "MUTE";
        }
        var clamped = Math.Clamp(volume0To100, 0, 100);
        return string.Create(CultureInfo.InvariantCulture, $"{clamped}%");
    }

    /// <summary>
    /// PeerCast Nova の <c>FormatLatestPostOsdAss</c> 準拠の ASS オーバーレイ文字列を生成する。
    /// </summary>
    public static string FormatChatOsdAss(string senderName, string text, int maxBodyLength = 90)
    {
        var name = SanitizeInline(senderName);
        var body = SanitizeInline(text);
        if (body.Length > maxBodyLength)
        {
            body = string.Concat(body.AsSpan(0, Math.Max(1, maxBodyLength - 1)), "…");
        }

        var line = string.IsNullOrEmpty(name) ? body : $"{name}: {body}";
        var escaped = line
            .Replace("$", "$$", StringComparison.Ordinal)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("{", "\\{", StringComparison.Ordinal)
            .Replace("}", "\\}", StringComparison.Ordinal);

        return $"${{osd-ass-cc/0}}{{\\an1\\fs22\\b1\\bord2\\shad1\\c&HFFFFFF&\\3c&H000000&}}{escaped}";
    }

    /// <summary>
    /// 外部ブラウザで開く URL を厳格に検証・正規化する（フィッシング用の UserInfo・制御文字・バックスラッシュ等を拒否）。
    /// </summary>
    public static string? TryNormalizeExternalWebUrl(string? rawUrl)
    {
        const int maxLength = 2048;
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            rawUrl.Length > maxLength ||
            rawUrl.Any(char.IsControl) ||
            rawUrl.Contains('\\'))
        {
            return null;
        }

        var trimmed = rawUrl.Trim();
        if (trimmed.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 ||
            uri.AbsoluteUri.Length > maxLength)
        {
            return null;
        }

        try
        {
            if (Uri.UnescapeDataString(trimmed).Any(char.IsControl))
            {
                return null;
            }
        }
        catch
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    private static string SanitizeInline(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }
        var sb = new StringBuilder(value.Length);
        var prevSpace = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString().TrimEnd();
    }
}
