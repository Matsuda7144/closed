using System.Globalization;

namespace Closed.Core.Playback;

/// <summary>再生速度・音声遅延・映像変換・ウィンドウ倍率計算を集約する純粋ロジック。</summary>
public static class PlayerControlMath
{
    // 再生速度
    public const double MinSpeed = 0.5;
    public const double MaxSpeed = 4.0;
    public static double[] SpeedPresets { get; } = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];

    // 音声遅延（秒）
    public const double MinAudioDelaySeconds = -5.0;
    public const double MaxAudioDelaySeconds = 5.0;
    public const double AudioDelayStepSeconds = 0.05;

    // 映像変換（アスペクト比・ズーム）
    public static string[] AspectRatioOptions { get; } = ["-1", "16:9", "4:3", "21:9", "1:1"];
    public const double MinZoom = -0.5;
    public const double MaxZoom = 1.0;
    public const double ZoomStep = 0.1;

    // ウィンドウサイズ計算
    public const int MinVideoWidth = 240;
    public const int MinVideoHeight = 135;
    public const int MaxVideoWidth = 3840;
    public const int MaxVideoHeight = 2160;
    public static int[] ScalePresets { get; } = [25, 50, 75, 100, 125, 150, 200];
    public static (int Width, int Height)[] FixedSizePresets { get; } =
    [
        (640, 360),
        (960, 540),
        (1280, 720),
        (1600, 900),
    ];
    public const int DefaultSnapDistance = 12;
    public const int MinMiniPlayerWidth = 240;
    public const int MinMiniPlayerHeight = 135;
    public const int MaxMiniPlayerWidth = 1280;
    public const int MaxMiniPlayerHeight = 720;
    public const int DefaultMiniPlayerWidth = 400;
    public const int DefaultMiniPlayerHeight = 225;
    public const int MiniPlayerEdgeMargin = 16;
    private const int DefaultNativeWidth = 1280;
    private const int DefaultNativeHeight = 720;

    public static double ClampSpeed(double speed) =>
        double.IsFinite(speed) ? Math.Clamp(speed, MinSpeed, MaxSpeed) : 1.0;

    public static double StepSpeed(double current, int direction)
    {
        var clamped = ClampSpeed(current);
        if (direction > 0)
        {
            foreach (var preset in SpeedPresets)
            {
                if (preset > clamped + 0.001)
                {
                    return preset;
                }
            }

            return SpeedPresets[^1];
        }

        if (direction < 0)
        {
            for (var i = SpeedPresets.Length - 1; i >= 0; i--)
            {
                if (SpeedPresets[i] < clamped - 0.001)
                {
                    return SpeedPresets[i];
                }
            }

            return SpeedPresets[0];
        }

        return clamped;
    }

    public static string FormatSpeedLabel(double speed) =>
        string.Create(CultureInfo.InvariantCulture, $"{ClampSpeed(speed):0.##}x");

    public static double ClampAudioDelay(double seconds)
    {
        if (!double.IsFinite(seconds))
        {
            return 0.0;
        }

        var clamped = Math.Clamp(seconds, MinAudioDelaySeconds, MaxAudioDelaySeconds);
        var rounded = Math.Round(clamped * 1000.0) / 1000.0;
        return rounded == 0.0 ? 0.0 : rounded;
    }

    public static string FormatAudioDelayLabel(double seconds)
    {
        var ms = (int)Math.Round(ClampAudioDelay(seconds) * 1000.0);
        if (ms == 0)
        {
            return "0ms";
        }

        return ms > 0
            ? string.Create(CultureInfo.InvariantCulture, $"+{ms}ms")
            : string.Create(CultureInfo.InvariantCulture, $"{ms}ms");
    }

    public static string NormalizeAspectRatio(string? ratio) => ratio switch
    {
        "16:9" or "4:3" or "21:9" or "1:1" => ratio,
        _ => "-1",
    };

    public static string CycleAspectRatio(string? current)
    {
        var normalized = NormalizeAspectRatio(current);
        var index = Array.IndexOf(AspectRatioOptions, normalized);
        if (index < 0 || index >= AspectRatioOptions.Length - 1)
        {
            return AspectRatioOptions[0];
        }

        return AspectRatioOptions[index + 1];
    }

    public static string FormatAspectRatioLabel(string? ratio) => NormalizeAspectRatio(ratio) switch
    {
        "16:9" => "16:9",
        "4:3" => "4:3",
        "21:9" => "21:9",
        "1:1" => "1:1",
        _ => "自動",
    };

    public static double ClampZoom(double zoom)
    {
        if (!double.IsFinite(zoom))
        {
            return 0.0;
        }

        var clamped = Math.Clamp(zoom, MinZoom, MaxZoom);
        var rounded = Math.Round(clamped * 100.0) / 100.0;
        return rounded == 0.0 ? 0.0 : rounded;
    }

    public static string FormatZoomPercent(double zoom)
    {
        var percent = (int)Math.Round(Math.Pow(2.0, ClampZoom(zoom)) * 100.0);
        return string.Create(CultureInfo.InvariantCulture, $"{percent}%");
    }

    public static (int Width, int Height) ScaleVideoSize(int nativeW, int nativeH, int scalePercent)
    {
        var baseW = nativeW > 0 ? nativeW : DefaultNativeWidth;
        var baseH = nativeH > 0 ? nativeH : DefaultNativeHeight;
        var factor = Math.Clamp(scalePercent, 10, 400) / 100.0;
        return ClampVideoSize(baseW * factor, baseH * factor, (double)baseW / baseH);
    }

    public static (int Width, int Height) StepVideoSize(
        int currentW,
        int currentH,
        int nativeW,
        int nativeH,
        int notches)
    {
        var baseW = currentW > 0 ? currentW : DefaultNativeWidth;
        var baseH = currentH > 0 ? currentH : DefaultNativeHeight;
        var aspect = (nativeW > 0 && nativeH > 0)
            ? (double)nativeW / nativeH
            : (double)baseW / baseH;
        if (!double.IsFinite(aspect) || aspect <= 0.1)
        {
            aspect = (double)DefaultNativeWidth / DefaultNativeHeight;
        }

        if (notches == 0)
        {
            return ClampVideoSize(baseW, baseH, aspect);
        }

        // 1 ノッチあたり ±10% で拡大・縮小する。
        var factor = Math.Pow(1.1, Math.Clamp(notches, -10, 10));
        var targetW = baseW * factor;
        var targetH = targetW / aspect;
        return ClampVideoSize(targetW, targetH, aspect);
    }

    public static (int Left, int Top) SnapToWorkArea(
        int left,
        int top,
        int width,
        int height,
        int workLeft,
        int workTop,
        int workRight,
        int workBottom,
        int snapDistance = DefaultSnapDistance)
    {
        var snappedLeft = left;
        var snappedTop = top;
        var dist = Math.Max(0, snapDistance);

        if (Math.Abs(left - workLeft) <= dist)
        {
            snappedLeft = workLeft;
        }
        else if (Math.Abs((left + width) - workRight) <= dist)
        {
            snappedLeft = workRight - width;
        }

        if (Math.Abs(top - workTop) <= dist)
        {
            snappedTop = workTop;
        }
        else if (Math.Abs((top + height) - workBottom) <= dist)
        {
            snappedTop = workBottom - height;
        }

        return (snappedLeft, snappedTop);
    }

    public static (int Left, int Top, int Width, int Height) ComputeToggledSidePanelOuterRect(
        int currentLeft,
        int currentTop,
        int currentWidth,
        int currentHeight,
        int deltaWidth,
        int minWidth,
        int workLeft,
        int workTop,
        int workRight,
        int workBottom)
    {
        var workWidth = Math.Max(1, workRight - workLeft);
        var workHeight = Math.Max(1, workBottom - workTop);
        var effectiveMinWidth = Math.Clamp(minWidth, 1, workWidth);

        var nextWidth = Math.Clamp(currentWidth + deltaWidth, effectiveMinWidth, workWidth);
        var nextHeight = Math.Clamp(currentHeight, 1, workHeight);

        var nextLeft = currentLeft;
        var nextTop = currentTop;
        if (nextLeft + nextWidth > workRight)
        {
            nextLeft = Math.Max(workLeft, workRight - nextWidth);
        }
        if (nextLeft < workLeft)
        {
            nextLeft = workLeft;
        }
        if (nextTop + nextHeight > workBottom)
        {
            nextTop = Math.Max(workTop, workBottom - nextHeight);
        }
        if (nextTop < workTop)
        {
            nextTop = workTop;
        }

        return (nextLeft, nextTop, nextWidth, nextHeight);
    }

    public static (int Left, int Top, int Width, int Height) ComputeMiniPlayerBounds(
        int? savedLeft,
        int? savedTop,
        int savedWidth,
        int savedHeight,
        int workLeft,
        int workTop,
        int workRight,
        int workBottom,
        bool savedVisibleOnAnyMonitor)
    {
        var workWidth = Math.Max(MinMiniPlayerWidth, workRight - workLeft);
        var workHeight = Math.Max(MinMiniPlayerHeight, workBottom - workTop);
        var width = Math.Min(
            workWidth,
            Math.Clamp(savedWidth > 0 ? savedWidth : DefaultMiniPlayerWidth, MinMiniPlayerWidth, MaxMiniPlayerWidth));
        var height = Math.Min(
            workHeight,
            Math.Clamp(savedHeight > 0 ? savedHeight : DefaultMiniPlayerHeight, MinMiniPlayerHeight, MaxMiniPlayerHeight));

        if (savedLeft is { } left && savedTop is { } top)
        {
            if (savedVisibleOnAnyMonitor)
            {
                return (left, top, width, height);
            }

            if (left + width > workLeft && left < workRight && top + height > workTop && top < workBottom)
            {
                var clampedLeft = Math.Clamp(left, workLeft, Math.Max(workLeft, workRight - width));
                var clampedTop = Math.Clamp(top, workTop, Math.Max(workTop, workBottom - height));
                return (clampedLeft, clampedTop, width, height);
            }
        }

        var defaultLeft = Math.Max(workLeft, workRight - width - MiniPlayerEdgeMargin);
        var defaultTop = Math.Max(workTop, workBottom - height - MiniPlayerEdgeMargin);
        return (defaultLeft, defaultTop, width, height);
    }

    private static (int Width, int Height) ClampVideoSize(double width, double height, double aspect)
    {
        var w = width;
        var h = height;

        if (w > MaxVideoWidth)
        {
            w = MaxVideoWidth;
            h = w / aspect;
        }
        if (h > MaxVideoHeight)
        {
            h = MaxVideoHeight;
            w = h * aspect;
        }
        if (w < MinVideoWidth)
        {
            w = MinVideoWidth;
            h = w / aspect;
        }
        if (h < MinVideoHeight)
        {
            h = MinVideoHeight;
            w = h * aspect;
        }

        return (
            Math.Clamp((int)Math.Round(w), MinVideoWidth, MaxVideoWidth),
            Math.Clamp((int)Math.Round(h), MinVideoHeight, MaxVideoHeight));
    }
}
