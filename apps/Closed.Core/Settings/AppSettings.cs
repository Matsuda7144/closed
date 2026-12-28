using System.Text.Json;
using Closed.Core.Playback;

namespace Closed.Core.Settings;

/// <summary>ウィンドウの位置・サイズ・最大化状態の永続化モデル。</summary>
public sealed record WindowBoundsSettings(
    int X,
    int Y,
    int Width,
    int Height,
    bool Maximized = false);

/// <summary>ポップアウトプレイヤーの表示・再生設定。</summary>
public sealed record PopoutPlayerSettings
{
    public WindowBoundsSettings? Bounds { get; init; }
    public int ChatWidth { get; init; } = 320;
    public bool ShowChatPanel { get; init; } = true;
    public bool ChatOsdEnabled { get; init; }
    public bool TopMost { get; init; }
    public bool Borderless { get; init; }
    public int Volume { get; init; } = 80;
    public bool Muted { get; init; }
    public int HwdecMode { get; init; }
    public string AspectRatio { get; init; } = "-1";
    public bool CropBlackBars { get; init; }
    public int LoudnessMode { get; init; }
    public bool ShowClock { get; init; }
    public bool MouseGesturesEnabled { get; init; } = true;
    public int RightWheelAction { get; init; } = (int)PlayerRightWheelAction.WindowScale;
    public int MiddleClickAction { get; init; } = (int)PlayerMouseGestureAction.ToggleMute;
    public bool AutoResizeTo100PercentOnStart { get; init; }
    public WindowBoundsSettings? MiniPlayerBounds { get; init; }

    public PopoutPlayerSettings Normalize()
    {
        var aspect = PlayerControlMath.NormalizeAspectRatio(AspectRatio);
        var rightWheel = Enum.IsDefined((PlayerRightWheelAction)RightWheelAction)
            ? RightWheelAction
            : (int)PlayerRightWheelAction.WindowScale;
        var middleClick = Enum.IsDefined((PlayerMouseGestureAction)MiddleClickAction)
            ? MiddleClickAction
            : (int)PlayerMouseGestureAction.ToggleMute;
        var miniBounds = MiniPlayerBounds is { } mb
            ? mb with
            {
                Width = Math.Clamp(mb.Width, PlayerControlMath.MinMiniPlayerWidth, PlayerControlMath.MaxMiniPlayerWidth),
                Height = Math.Clamp(mb.Height, PlayerControlMath.MinMiniPlayerHeight, PlayerControlMath.MaxMiniPlayerHeight),
                Maximized = false,
            }
            : null;
        return this with
        {
            ChatWidth = Math.Clamp(ChatWidth, 180, 800),
            Volume = Math.Clamp(Volume, 0, 100),
            HwdecMode = Math.Clamp(HwdecMode, 0, 3),
            AspectRatio = aspect,
            LoudnessMode = Math.Clamp(LoudnessMode, 0, 2),
            RightWheelAction = rightWheel,
            MiddleClickAction = middleClick,
            MiniPlayerBounds = miniBounds,
        };
    }
}

/// <summary>アプリケーション全体の永続化設定（平文のストリームキーは保持しない）。</summary>
public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;

    // メインウィンドウ
    public WindowBoundsSettings? MainBounds { get; init; }
    public int MainChatWidth { get; init; } = 300;
    public int ActiveTab { get; init; }

    // 視聴 / リレー
    public string LastTicketUri { get; init; } = string.Empty;
    public int ViewPrivacyIndex { get; init; }
    public int ViewMaxChildren { get; init; } = 4;
    public string ViewRelayUrl { get; init; } = string.Empty;
    public int ViewHwdecMode { get; init; }
    public string DefaultChatName { get; init; } = "Guest";
    public string LibMpvPath { get; init; } = string.Empty;

    // 配信 (OBS)
    public string PublishTitle { get; init; } = "closed テスト配信";
    /// <summary>配信者の初期プライバシー設定は安全側の IP 秘匿（Relay-Only = 1）。</summary>
    public int PublishPrivacyIndex { get; init; } = 1;
    public int PublishMaxChildren { get; init; } = 4;
    public int RtmpPort { get; init; } = 1935;
    public string PublishRelayUrl { get; init; } = string.Empty;
    public string PublishChatName { get; init; } = "配信者";
    /// <summary>DPAPI（現在ユーザー限定）で保護された Base64 エンコード済みストリームキー。</summary>
    public string? ProtectedStreamKey { get; init; }

    // ポップアウトプレイヤー
    public PopoutPlayerSettings Popout { get; init; } = new();

    // 配信者モデレーション（永続化対象）
    public IReadOnlyList<string> NgWords { get; init; } = [];
    public IReadOnlyList<string> BannedPeers { get; init; } = [];
    public bool ShowChatShortPeerId { get; init; }

    public AppSettings Normalize() => this with
    {
        SchemaVersion = 1,
        MainChatWidth = Math.Clamp(MainChatWidth, 220, 700),
        ActiveTab = ActiveTab == 1 ? 1 : 0,
        LastTicketUri = LastTicketUri ?? string.Empty,
        ViewPrivacyIndex = Math.Clamp(ViewPrivacyIndex, 0, 1),
        ViewMaxChildren = Math.Clamp(ViewMaxChildren, 0, 64),
        ViewRelayUrl = ViewRelayUrl ?? string.Empty,
        ViewHwdecMode = Math.Clamp(ViewHwdecMode, 0, 3),
        DefaultChatName = string.IsNullOrWhiteSpace(DefaultChatName) ? "Guest" : DefaultChatName.Trim(),
        LibMpvPath = LibMpvPath ?? string.Empty,
        PublishTitle = string.IsNullOrWhiteSpace(PublishTitle) ? "closed テスト配信" : PublishTitle,
        PublishPrivacyIndex = Math.Clamp(PublishPrivacyIndex, 0, 1),
        PublishMaxChildren = Math.Clamp(PublishMaxChildren, 1, 64),
        RtmpPort = Math.Clamp(RtmpPort, 1024, 65535),
        PublishRelayUrl = PublishRelayUrl ?? string.Empty,
        PublishChatName = string.IsNullOrWhiteSpace(PublishChatName) ? "配信者" : PublishChatName.Trim(),
        Popout = (Popout ?? new PopoutPlayerSettings()).Normalize(),
        NgWords = NormalizeList(NgWords, 256, lowerCase: true),
        BannedPeers = NormalizeList(BannedPeers, 1024, lowerCase: false),
    };

    private static List<string> NormalizeList(IReadOnlyList<string>? source, int maxCount, bool lowerCase)
    {
        if (source is null || source.Count == 0)
        {
            return [];
        }
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in source)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            var item = lowerCase ? raw.Trim().ToLowerInvariant() : raw.Trim();
            if (seen.Add(item))
            {
                result.Add(item);
                if (result.Count >= maxCount)
                {
                    break;
                }
            }
        }
        return result;
    }
}

/// <summary>
/// <see cref="AppSettings"/> を JSON ファイルへ原子的に保存・読み込みするストア。
/// </summary>
public static class AppSettingsStore
{
    public const long MaxSettingsFileBytes = 1024L * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string DefaultSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Closed",
        "settings.json");

    public static AppSettings Load(string? path = null)
    {
        var target = string.IsNullOrWhiteSpace(path) ? DefaultSettingsPath : path;
        try
        {
            if (!File.Exists(target))
            {
                return new AppSettings().Normalize();
            }
            var info = new FileInfo(target);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxSettingsFileBytes)
            {
                return new AppSettings().Normalize();
            }
            var json = File.ReadAllText(target);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return (loaded ?? new AppSettings()).Normalize();
        }
        catch
        {
            // 破損 JSON や読み取り失敗時もアプリ起動を妨げず既定値へフォールバックする。
            return new AppSettings().Normalize();
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var target = string.IsNullOrWhiteSpace(path) ? DefaultSettingsPath : path;
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(settings.Normalize(), JsonOptions);
        var tmpPath = target + ".tmp";
        File.WriteAllText(tmpPath, json);
        File.Move(tmpPath, target, overwrite: true);
    }
}
