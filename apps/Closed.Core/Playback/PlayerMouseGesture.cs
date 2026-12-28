using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace Closed.Core.Playback;

/// <summary>右ドラッグジェスチャーのストローク方向。</summary>
public enum PlayerMouseGestureDirection
{
    Up,
    Down,
    Left,
    Right,
}

/// <summary>マウスジェスチャーおよびミドルクリックへ割り当て可能なプレイヤー操作。</summary>
public enum PlayerMouseGestureAction
{
    None = 0,
    VolumeUp = 1,
    VolumeDown = 2,
    ToggleMute = 3,
    SeekBack5 = 4,
    SeekForward5 = 5,
    TogglePause = 6,
    Reload = 7,
    ToggleFullscreen = 8,
    ToggleBorderless = 9,
    ToggleAlwaysOnTop = 10,
    Screenshot = 11,
    Scale100 = 12,
    Minimize = 13,
    Close = 14,
    FocusChatInput = 15,
    ToggleMiniPlayer = 16,
}

/// <summary>右クリックを押しながらのマウスホイール操作に割り当てる動作。</summary>
public enum PlayerRightWheelAction
{
    WindowScale = 0,
    Seek = 1,
    Volume = 2,
    None = 3,
}

/// <summary>右ボタン解放時のジェスチャー完了結果。</summary>
public readonly record struct PlayerMouseGestureCompletion(
    bool SuppressContextMenu,
    string Sequence);

/// <summary>マウスジェスチャーの既定割り当て、正規化、表示文字列フォーマットを提供する。</summary>
public static class PlayerMouseGestureCatalog
{
    public static IReadOnlyDictionary<string, PlayerMouseGestureAction> DefaultBindings { get; } =
        new ReadOnlyDictionary<string, PlayerMouseGestureAction>(
            new Dictionary<string, PlayerMouseGestureAction>(StringComparer.Ordinal)
            {
                ["U"] = PlayerMouseGestureAction.VolumeUp,
                ["D"] = PlayerMouseGestureAction.VolumeDown,
                ["L"] = PlayerMouseGestureAction.SeekBack5,
                ["R"] = PlayerMouseGestureAction.SeekForward5,
                ["UD"] = PlayerMouseGestureAction.Reload,
                ["DU"] = PlayerMouseGestureAction.TogglePause,
                ["DR"] = PlayerMouseGestureAction.Close,
                ["DL"] = PlayerMouseGestureAction.ToggleMute,
                ["UR"] = PlayerMouseGestureAction.ToggleFullscreen,
                ["UL"] = PlayerMouseGestureAction.ToggleBorderless,
                ["RU"] = PlayerMouseGestureAction.ToggleAlwaysOnTop,
                ["RD"] = PlayerMouseGestureAction.Screenshot,
                ["LU"] = PlayerMouseGestureAction.Scale100,
                ["LD"] = PlayerMouseGestureAction.Minimize,
            });

    public static IReadOnlyList<PlayerRightWheelAction> RightWheelOptions { get; } =
    [
        PlayerRightWheelAction.WindowScale,
        PlayerRightWheelAction.Seek,
        PlayerRightWheelAction.Volume,
        PlayerRightWheelAction.None,
    ];

    public static IReadOnlyList<PlayerMouseGestureAction> MiddleClickOptions { get; } =
    [
        PlayerMouseGestureAction.ToggleMute,
        PlayerMouseGestureAction.TogglePause,
        PlayerMouseGestureAction.Scale100,
        PlayerMouseGestureAction.ToggleFullscreen,
        PlayerMouseGestureAction.ToggleBorderless,
        PlayerMouseGestureAction.ToggleMiniPlayer,
        PlayerMouseGestureAction.ToggleAlwaysOnTop,
        PlayerMouseGestureAction.FocusChatInput,
        PlayerMouseGestureAction.None,
    ];

    private static readonly string[] OrderedHelpSequences =
    [
        "U", "D", "L", "R",
        "UD", "DU", "DR", "DL",
        "UR", "UL", "RU", "RD",
        "LU", "LD",
    ];

    public static string? NormalizeSequence(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var builder = new StringBuilder(PlayerMouseGestureTracker.MaxSteps);
        char? previous = null;
        foreach (var ch in raw.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }

            var normalized = ch switch
            {
                'U' or 'u' or '↑' => 'U',
                'D' or 'd' or '↓' => 'D',
                'L' or 'l' or '←' => 'L',
                'R' or 'r' or '→' => 'R',
                _ => '\0',
            };

            if (normalized == '\0')
            {
                return null;
            }

            if (previous == normalized)
            {
                continue;
            }

            if (builder.Length >= PlayerMouseGestureTracker.MaxSteps)
            {
                return null;
            }

            builder.Append(normalized);
            previous = normalized;
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }

    public static string FormatArrows(string? sequence)
    {
        if (string.IsNullOrEmpty(sequence))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(sequence.Length);
        foreach (var ch in sequence)
        {
            builder.Append(ch switch
            {
                'U' or 'u' or '↑' => '↑',
                'D' or 'd' or '↓' => '↓',
                'L' or 'l' or '←' => '←',
                'R' or 'r' or '→' => '→',
                _ => ch,
            });
        }

        return builder.ToString();
    }

    public static PlayerMouseGestureAction ResolveAction(
        string? sequence,
        IReadOnlyDictionary<string, string>? overrides = null)
    {
        var normalized = NormalizeSequence(sequence);
        if (normalized is null)
        {
            return PlayerMouseGestureAction.None;
        }

        if (overrides is not null &&
            overrides.TryGetValue(normalized, out var customName) &&
            Enum.TryParse<PlayerMouseGestureAction>(customName, ignoreCase: true, out var customAction) &&
            Enum.IsDefined(customAction))
        {
            return customAction;
        }

        return DefaultBindings.TryGetValue(normalized, out var defaultAction)
            ? defaultAction
            : PlayerMouseGestureAction.None;
    }

    public static string GetActionLabel(PlayerMouseGestureAction action) => action switch
    {
        PlayerMouseGestureAction.VolumeUp => "音量を上げる (+10%)",
        PlayerMouseGestureAction.VolumeDown => "音量を下げる (-10%)",
        PlayerMouseGestureAction.ToggleMute => "ミュート切替",
        PlayerMouseGestureAction.SeekBack5 => "5秒戻す",
        PlayerMouseGestureAction.SeekForward5 => "5秒進める",
        PlayerMouseGestureAction.TogglePause => "再生 / 一時停止",
        PlayerMouseGestureAction.Reload => "再読込",
        PlayerMouseGestureAction.ToggleFullscreen => "フルスクリーン切替",
        PlayerMouseGestureAction.ToggleBorderless => "枠なし表示切替",
        PlayerMouseGestureAction.ToggleMiniPlayer => "ミニプレイヤー切替",
        PlayerMouseGestureAction.ToggleAlwaysOnTop => "最前面に固定切替",
        PlayerMouseGestureAction.Screenshot => "スナップショット保存",
        PlayerMouseGestureAction.Scale100 => "倍率 100%",
        PlayerMouseGestureAction.Minimize => "最小化",
        PlayerMouseGestureAction.Close => "プレイヤーを閉じる",
        PlayerMouseGestureAction.FocusChatInput => "チャット入力欄へフォーカス",
        _ => "なし",
    };

    public static string GetRightWheelLabel(PlayerRightWheelAction action) => action switch
    {
        PlayerRightWheelAction.WindowScale => "ウィンドウ拡大 / 縮小 (±10%)",
        PlayerRightWheelAction.Seek => "シーク (±5秒)",
        PlayerRightWheelAction.Volume => "音量変更 (±5%)",
        _ => "なし",
    };

    public static string FormatOsdPreview(string sequence, PlayerMouseGestureAction action)
    {
        var arrows = FormatArrows(sequence);
        if (string.IsNullOrEmpty(arrows))
        {
            return string.Empty;
        }

        return action == PlayerMouseGestureAction.None
            ? $"ジェスチャー: {arrows}"
            : $"ジェスチャー: {arrows}  {GetActionLabel(action)}";
    }

    public static string FormatHelpText(
        bool enabled,
        PlayerRightWheelAction rightWheelAction,
        PlayerMouseGestureAction middleClickAction,
        IReadOnlyDictionary<string, string>? overrides = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("【キーボードショートカット】");
        builder.AppendLine("  F / F11          : フルスクリーン切替");
        builder.AppendLine("  Esc              : ジェスチャー中止 / 全画面・ミニ・枠なし解除");
        builder.AppendLine("  P                : ミニプレイヤー切替");
        builder.AppendLine("  B                : 枠なし表示切替");
        builder.AppendLine("  C                : チャットサイドパネル表示切替");
        builder.AppendLine("  T                : 最前面に固定切替");
        builder.AppendLine("  Space            : 一時停止 / 再開");
        builder.AppendLine("  R                : ストリーム再読込");
        builder.AppendLine("  [ / ]            : 再生速度ダウン / アップ");
        builder.AppendLine("  Backspace        : 再生速度を 1.0x にリセット");
        builder.AppendLine("  ↑ / ↓          : 音量 +5% / -5%");
        builder.AppendLine("  M                : ミュート切替");
        builder.AppendLine("  N                : 音量自動調整サイクル (オフ / 標準 / 強め)");
        builder.AppendLine("  A / Shift+A      : 音声遅延 +50ms / -50ms");
        builder.AppendLine("  G                : 画面比率サイクル (自動 / 16:9 / 4:3 / 21:9 / 1:1)");
        builder.AppendLine("  K                : 黒帯クロップ切替");
        builder.AppendLine("  Z / Shift+Z      : 映像ズーム拡大 / 縮小");
        builder.AppendLine("  0                : 映像変換をリセット");
        builder.AppendLine("  S                : スクリーンショット保存");
        builder.AppendLine("  Shift+S          : スクリーンショットをクリップボードへコピー");
        builder.AppendLine("  ← / →          : シーク ±5秒 (Shift併用 ±30秒)");
        builder.AppendLine("  ※ チャット入力欄にフォーカス中および Ctrl / Alt 押下時は無効です。");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"【マウス操作】（右ドラッグジェスチャー: {(enabled ? "有効" : "無効")}）");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  右クリック + ホイール : {GetRightWheelLabel(rightWheelAction)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  ミドルクリック        : {GetActionLabel(middleClickAction)}");
        builder.AppendLine("  ホイール              : 音量変更 (±5%)");
        builder.AppendLine("  左ダブルクリック      : フルスクリーン切替 / ミニプレイヤー解除");
        builder.AppendLine();
        builder.AppendLine("【右ドラッグ割り当て一覧（映像エリア上で右ドラッグ）】");

        foreach (var seq in OrderedHelpSequences)
        {
            var action = ResolveAction(seq, overrides);
            builder.AppendLine(CultureInfo.InvariantCulture, $"  {FormatArrows(seq),-4} : {GetActionLabel(action)}");
        }

        builder.AppendLine();
        builder.Append("※ ドラッグ中に Esc キーを押すとジェスチャーをキャンセルできます。");
        return builder.ToString();
    }
}

/// <summary>右ドラッグ操作の移動量から方向シーケンスを追跡するトラッカー。</summary>
public sealed class PlayerMouseGestureTracker
{
    public const int DefaultStrokeThreshold = 28;
    public const int MaxSteps = 6;

    private readonly int _strokeThresholdSquared;
    private readonly List<PlayerMouseGestureDirection> _steps = new(MaxSteps);
    private int _anchorX;
    private int _anchorY;

    public PlayerMouseGestureTracker(int strokeThreshold = DefaultStrokeThreshold)
    {
        var clampedThreshold = Math.Max(4, strokeThreshold);
        _strokeThresholdSquared = clampedThreshold * clampedThreshold;
    }

    public bool IsActive { get; private set; }

    public bool WheelUsed { get; private set; }

    public int StepCount => _steps.Count;

    public string Sequence
    {
        get
        {
            if (_steps.Count == 0)
            {
                return string.Empty;
            }

            Span<char> chars = stackalloc char[_steps.Count];
            for (var i = 0; i < _steps.Count; i++)
            {
                chars[i] = _steps[i] switch
                {
                    PlayerMouseGestureDirection.Up => 'U',
                    PlayerMouseGestureDirection.Down => 'D',
                    PlayerMouseGestureDirection.Left => 'L',
                    PlayerMouseGestureDirection.Right => 'R',
                    _ => ' ',
                };
            }

            return new string(chars);
        }
    }

    public void Begin(int x, int y)
    {
        _steps.Clear();
        _anchorX = x;
        _anchorY = y;
        IsActive = true;
        WheelUsed = false;
    }

    public bool Update(int x, int y)
    {
        if (!IsActive || WheelUsed)
        {
            return false;
        }

        var dx = x - _anchorX;
        var dy = y - _anchorY;
        var distanceSquared = ((long)dx * dx) + ((long)dy * dy);
        if (distanceSquared < _strokeThresholdSquared)
        {
            return false;
        }

        _anchorX = x;
        _anchorY = y;

        var direction = Math.Abs(dx) >= Math.Abs(dy)
            ? (dx >= 0 ? PlayerMouseGestureDirection.Right : PlayerMouseGestureDirection.Left)
            : (dy >= 0 ? PlayerMouseGestureDirection.Down : PlayerMouseGestureDirection.Up);

        if (_steps.Count > 0 && _steps[^1] == direction)
        {
            return false;
        }

        if (_steps.Count >= MaxSteps)
        {
            return false;
        }

        _steps.Add(direction);
        return true;
    }

    public void MarkWheelUsed()
    {
        if (IsActive)
        {
            WheelUsed = true;
        }
    }

    public PlayerMouseGestureCompletion End()
    {
        if (!IsActive)
        {
            return new(false, string.Empty);
        }

        var suppressMenu = WheelUsed || _steps.Count > 0;
        var sequence = WheelUsed ? string.Empty : Sequence;
        Reset();
        return new(suppressMenu, sequence);
    }

    public bool Cancel()
    {
        var hadSteps = IsActive && _steps.Count > 0;
        Reset();
        return hadSteps;
    }

    private void Reset()
    {
        _steps.Clear();
        IsActive = false;
        WheelUsed = false;
    }
}
