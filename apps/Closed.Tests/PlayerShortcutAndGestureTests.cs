using Closed.Core.Playback;
using Closed.Core.Settings;
using Xunit;

namespace Closed.Tests;

public sealed class PlayerShortcutAndGestureTests
{
    [Fact]
    public void Tracker_IgnoresBelowThreshold_AndAggregatesSameDirection()
    {
        var tracker = new PlayerMouseGestureTracker(strokeThreshold: 28);
        tracker.Begin(100, 100);

        Assert.True(tracker.IsActive);
        Assert.False(tracker.Update(110, 105));
        Assert.Equal(0, tracker.StepCount);

        Assert.True(tracker.Update(100, 60)); // 上
        Assert.Equal("U", tracker.Sequence);

        // 同じ方向への継続移動は 1 ステップに集約される。
        Assert.False(tracker.Update(100, 20));
        Assert.Equal("U", tracker.Sequence);

        Assert.True(tracker.Update(100, 60)); // 下
        Assert.Equal("UD", tracker.Sequence);

        var completion = tracker.End();
        Assert.True(completion.SuppressContextMenu);
        Assert.Equal("UD", completion.Sequence);
        Assert.False(tracker.IsActive);
    }

    [Fact]
    public void Tracker_LimitsMaxSteps_AndHandlesWheelAndCancel()
    {
        var tracker = new PlayerMouseGestureTracker(strokeThreshold: 20);
        tracker.Begin(0, 0);

        Assert.True(tracker.Update(0, -30));   // U
        Assert.True(tracker.Update(30, -30));  // R
        Assert.True(tracker.Update(30, 0));    // D
        Assert.True(tracker.Update(0, 0));     // L
        Assert.True(tracker.Update(0, -30));   // U
        Assert.True(tracker.Update(30, -30));  // R (6 steps max)
        Assert.False(tracker.Update(30, 0));   // 上限超過
        Assert.Equal(PlayerMouseGestureTracker.MaxSteps, tracker.StepCount);
        Assert.Equal("URDLUR", tracker.Sequence);

        tracker.MarkWheelUsed();
        var wheelCompletion = tracker.End();
        Assert.True(wheelCompletion.SuppressContextMenu);
        Assert.Equal(string.Empty, wheelCompletion.Sequence);

        tracker.Begin(10, 10);
        Assert.True(tracker.Update(50, 10));
        Assert.True(tracker.Cancel());
        Assert.False(tracker.IsActive);
        Assert.Equal(0, tracker.StepCount);
    }

    [Fact]
    public void Catalog_NormalizesResolvesAndFormatsHelp()
    {
        Assert.Equal("UD", PlayerMouseGestureCatalog.NormalizeSequence(" ↑↑ ↓↓ "));
        Assert.Equal("UR", PlayerMouseGestureCatalog.NormalizeSequence("ur"));
        Assert.Null(PlayerMouseGestureCatalog.NormalizeSequence("UX"));
        Assert.Null(PlayerMouseGestureCatalog.NormalizeSequence("   "));

        Assert.Equal(PlayerMouseGestureAction.VolumeUp, PlayerMouseGestureCatalog.ResolveAction("U"));
        Assert.Equal(PlayerMouseGestureAction.VolumeDown, PlayerMouseGestureCatalog.ResolveAction("D"));
        Assert.Equal(PlayerMouseGestureAction.SeekBack5, PlayerMouseGestureCatalog.ResolveAction("L"));
        Assert.Equal(PlayerMouseGestureAction.SeekForward5, PlayerMouseGestureCatalog.ResolveAction("R"));
        Assert.Equal(PlayerMouseGestureAction.Reload, PlayerMouseGestureCatalog.ResolveAction("UD"));
        Assert.Equal(PlayerMouseGestureAction.TogglePause, PlayerMouseGestureCatalog.ResolveAction("DU"));
        Assert.Equal(PlayerMouseGestureAction.Close, PlayerMouseGestureCatalog.ResolveAction("DR"));
        Assert.Equal(PlayerMouseGestureAction.ToggleMute, PlayerMouseGestureCatalog.ResolveAction("DL"));
        Assert.Equal(PlayerMouseGestureAction.ToggleFullscreen, PlayerMouseGestureCatalog.ResolveAction("UR"));
        Assert.Equal(PlayerMouseGestureAction.ToggleBorderless, PlayerMouseGestureCatalog.ResolveAction("UL"));
        Assert.Equal(PlayerMouseGestureAction.ToggleAlwaysOnTop, PlayerMouseGestureCatalog.ResolveAction("RU"));
        Assert.Equal(PlayerMouseGestureAction.Screenshot, PlayerMouseGestureCatalog.ResolveAction("RD"));
        Assert.Equal(PlayerMouseGestureAction.Scale100, PlayerMouseGestureCatalog.ResolveAction("LU"));
        Assert.Equal(PlayerMouseGestureAction.Minimize, PlayerMouseGestureCatalog.ResolveAction("LD"));

        var preview = PlayerMouseGestureCatalog.FormatOsdPreview("UD", PlayerMouseGestureAction.Reload);
        Assert.Contains("↑↓", preview);
        Assert.Contains("再読込", preview);

        var help = PlayerMouseGestureCatalog.FormatHelpText(
            enabled: true,
            PlayerRightWheelAction.WindowScale,
            PlayerMouseGestureAction.FocusChatInput);
        Assert.Contains("Space", help);
        Assert.Contains("Shift+S", help);
        Assert.Contains("チャット入力欄へフォーカス", help);
        Assert.Contains("↑↓", help);
    }

    [Fact]
    public void PlayerControlMath_ComputesSpeedDelayAspectZoomAndSize()
    {
        Assert.Equal(1.25, PlayerControlMath.StepSpeed(1.0, +1));
        Assert.Equal(0.75, PlayerControlMath.StepSpeed(1.0, -1));
        Assert.Equal(0.5, PlayerControlMath.StepSpeed(0.5, -1));
        Assert.Equal(2.0, PlayerControlMath.StepSpeed(2.0, +1));
        Assert.Equal("1.25x", PlayerControlMath.FormatSpeedLabel(1.25));

        Assert.Equal(0.0, PlayerControlMath.ClampAudioDelay(double.NaN));
        Assert.Equal(5.0, PlayerControlMath.ClampAudioDelay(9.0));
        Assert.Equal(-5.0, PlayerControlMath.ClampAudioDelay(-9.0));
        Assert.Equal("0ms", PlayerControlMath.FormatAudioDelayLabel(0.0));
        Assert.Equal("+50ms", PlayerControlMath.FormatAudioDelayLabel(0.05));
        Assert.Equal("-50ms", PlayerControlMath.FormatAudioDelayLabel(-0.05));

        var r = "-1";
        Assert.Equal("16:9", r = PlayerControlMath.CycleAspectRatio(r));
        Assert.Equal("4:3", r = PlayerControlMath.CycleAspectRatio(r));
        Assert.Equal("21:9", r = PlayerControlMath.CycleAspectRatio(r));
        Assert.Equal("1:1", r = PlayerControlMath.CycleAspectRatio(r));
        Assert.Equal("-1", PlayerControlMath.CycleAspectRatio(r));
        Assert.Equal("自動", PlayerControlMath.FormatAspectRatioLabel("-1"));

        Assert.Equal("100%", PlayerControlMath.FormatZoomPercent(0.0));
        Assert.Equal("200%", PlayerControlMath.FormatZoomPercent(1.0));
        Assert.Equal(PlayerControlMath.MinZoom, PlayerControlMath.ClampZoom(-5.0));

        Assert.Equal((1280, 720), PlayerControlMath.ScaleVideoSize(0, 0, 100));
        Assert.Equal((960, 540), PlayerControlMath.ScaleVideoSize(1920, 1080, 50));

        var (upW, upH) = PlayerControlMath.StepVideoSize(1000, 563, 1920, 1080, +1);
        Assert.True(upW > 1000 && upH > 563);
        var (dnW, dnH) = PlayerControlMath.StepVideoSize(1000, 563, 1920, 1080, -1);
        Assert.True(dnW < 1000 && dnH < 563);
    }

    [Fact]
    public void PopoutSettings_PersistsAndNormalizesShortcutAndGestureFields()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"closed_settings_test_{Guid.NewGuid():N}.json");
        try
        {
            var settings = new AppSettings
            {
                Popout = new PopoutPlayerSettings
                {
                    AspectRatio = "21:9",
                    MouseGesturesEnabled = false,
                    RightWheelAction = (int)PlayerRightWheelAction.Volume,
                    MiddleClickAction = (int)PlayerMouseGestureAction.FocusChatInput,
                },
            };

            AppSettingsStore.Save(settings, tempFile);
            var loaded = AppSettingsStore.Load(tempFile);
            Assert.Equal("21:9", loaded.Popout.AspectRatio);
            Assert.False(loaded.Popout.MouseGesturesEnabled);
            Assert.Equal((int)PlayerRightWheelAction.Volume, loaded.Popout.RightWheelAction);
            Assert.Equal((int)PlayerMouseGestureAction.FocusChatInput, loaded.Popout.MiddleClickAction);

            var invalid = new PopoutPlayerSettings
            {
                AspectRatio = "99:1",
                RightWheelAction = 999,
                MiddleClickAction = -5,
            }.Normalize();
            Assert.Equal("-1", invalid.AspectRatio);
            Assert.Equal((int)PlayerRightWheelAction.WindowScale, invalid.RightWheelAction);
            Assert.Equal((int)PlayerMouseGestureAction.ToggleMute, invalid.MiddleClickAction);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void PlayerControlMath_SnapAndSidePanelAndMiniPlayerBounds()
    {
        // 画面端スナップ（12px 以内は吸着、しきい値外はそのまま）
        Assert.Equal((0, 0), PlayerControlMath.SnapToWorkArea(10, 8, 800, 600, 0, 0, 1920, 1040));
        Assert.Equal((1120, 440), PlayerControlMath.SnapToWorkArea(1112, 432, 800, 600, 0, 0, 1920, 1040));
        Assert.Equal((20, 20), PlayerControlMath.SnapToWorkArea(20, 20, 800, 600, 0, 0, 1920, 1040));

        // チャット開閉時の外枠幅調整（右端はみ出し補正・最小幅クランプ）
        var expanded = PlayerControlMath.ComputeToggledSidePanelOuterRect(
            100, 50, 960, 564, +325, 240, 0, 0, 1920, 1040);
        Assert.Equal((100, 50, 1285, 564), expanded);

        var clampedRight = PlayerControlMath.ComputeToggledSidePanelOuterRect(
            1100, 50, 800, 564, +325, 240, 0, 0, 1920, 1040);
        Assert.Equal(1920, clampedRight.Left + clampedRight.Width);
        Assert.Equal(1125, clampedRight.Width);

        var shrunk = PlayerControlMath.ComputeToggledSidePanelOuterRect(
            100, 50, 400, 564, -300, 240, 0, 0, 1920, 1040);
        Assert.Equal(240, shrunk.Width);

        // ミニプレイヤー位置・サイズ計算（未保存は右下配置）
        var defaultMini = PlayerControlMath.ComputeMiniPlayerBounds(
            null, null, 400, 225, 0, 0, 1920, 1040, savedVisibleOnAnyMonitor: false);
        Assert.Equal((1504, 799, 400, 225), defaultMini);

        // 保存位置が他モニター含め可視ならそのまま復元
        var restoredMini = PlayerControlMath.ComputeMiniPlayerBounds(
            -1200, 100, 320, 180, 0, 0, 1920, 1040, savedVisibleOnAnyMonitor: true);
        Assert.Equal((-1200, 100, 320, 180), restoredMini);

        // サイズ異常値クランプ
        var clampedMini = PlayerControlMath.ComputeMiniPlayerBounds(
            10, 10, 50, 5000, 0, 0, 1920, 1040, savedVisibleOnAnyMonitor: true);
        Assert.Equal(PlayerControlMath.MinMiniPlayerWidth, clampedMini.Width);
        Assert.Equal(PlayerControlMath.MaxMiniPlayerHeight, clampedMini.Height);
    }

    [Fact]
    public void PopoutSettings_PersistsAndNormalizesAutoResizeAndMiniBounds()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"closed_size_settings_{Guid.NewGuid():N}.json");
        try
        {
            var settings = new AppSettings
            {
                Popout = new PopoutPlayerSettings
                {
                    AutoResizeTo100PercentOnStart = true,
                    MiniPlayerBounds = new WindowBoundsSettings(1400, 700, 380, 214, Maximized: true),
                },
            };

            AppSettingsStore.Save(settings, tempFile);
            var loaded = AppSettingsStore.Load(tempFile);
            Assert.True(loaded.Popout.AutoResizeTo100PercentOnStart);
            Assert.NotNull(loaded.Popout.MiniPlayerBounds);
            Assert.Equal(1400, loaded.Popout.MiniPlayerBounds!.X);
            Assert.Equal(700, loaded.Popout.MiniPlayerBounds.Y);
            Assert.Equal(380, loaded.Popout.MiniPlayerBounds.Width);
            Assert.Equal(214, loaded.Popout.MiniPlayerBounds.Height);
            Assert.False(loaded.Popout.MiniPlayerBounds.Maximized);

            var invalidMini = new PopoutPlayerSettings
            {
                MiniPlayerBounds = new WindowBoundsSettings(10, 10, 50, 9000, Maximized: true),
            }.Normalize();
            Assert.Equal(PlayerControlMath.MinMiniPlayerWidth, invalidMini.MiniPlayerBounds!.Width);
            Assert.Equal(PlayerControlMath.MaxMiniPlayerHeight, invalidMini.MiniPlayerBounds.Height);
            Assert.False(invalidMini.MiniPlayerBounds.Maximized);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
