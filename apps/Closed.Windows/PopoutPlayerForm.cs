using System.Diagnostics;
using System.Runtime.InteropServices;
using Closed.Core.Interop;
using Closed.Core.Media;
using Closed.Core.Playback;
using Closed.Core.Settings;
using Closed.Windows.Playback;
using Closed.Windows.Settings;

namespace Closed.Windows;

/// <summary>
/// PeerCast Nova 内蔵プレイヤー風の独立ポップアウトウィンドウ。
/// 左／中央に全面 <c>libmpv</c> 映像、右側に <c>close</c> ネイティブチャットサイドパネル、
/// 下部に PCRPlayer 風ステータスバー（24px）を備える。
/// </summary>
public sealed class PopoutPlayerForm : Form, IMessageFilter
{
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const int WmMButtonUp = 0x0208;
    private const int WmMouseWheel = 0x020A;
    private const int WmCancelMode = 0x001F;
    private const int WmCaptureChanged = 0x0215;
    private const int WmKeyDown = 0x0100;
    private const int WmNcHitTest = 0x0084;
    private const int WmMoving = 0x0216;
    private const int MaxChatChars = 32_000;
    private const int NormalMinFormWidth = 240;
    private const int NormalMinFormHeight = 160;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private readonly CloseRuntime _runtime;
    private readonly CloseNodeOptions _nodeOptions;
    private readonly string _ticketUri;
    private readonly string? _libMpvPath;
    private readonly Action<PopoutPlayerSettings>? _onSettingsChanged;
    private readonly DateTime _startedAt = DateTime.Now;
    private readonly ToolTip _toolTip = new();
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 500 };

    // レイアウト部品
    private readonly SplitContainer _split;
    private readonly Panel _videoPanel = new() { Dock = DockStyle.Fill, BackColor = Color.Black };
    private readonly FlowLayoutPanel _hoverOverlay;
    private readonly Label _lblChatHeader;
    private readonly RichTextBox _rtbChat;
    private readonly TextBox _txtChatName;
    private readonly TextBox _txtChatInput;
    private readonly Button _btnSendChat;
    private readonly Panel _statusBar;
    private readonly Label _lblStatusLeft;
    private readonly Label _lblStatusTime;
    private readonly Label _lblStatusVolume;
    private readonly ContextMenuStrip _menu;
    private readonly List<(LibMpvHwdecMode Mode, ToolStripMenuItem Item)> _hwdecMenuItems = [];
    private readonly List<(double Speed, ToolStripMenuItem Item)> _speedMenuItems = [];
    private readonly List<(string Ratio, ToolStripMenuItem Item)> _aspectMenuItems = [];
    private readonly List<(LibMpvLoudnessMode Mode, ToolStripMenuItem Item)> _loudnessMenuItems = [];
    private readonly List<(PlayerRightWheelAction Action, ToolStripMenuItem Item)> _rightWheelMenuItems = [];
    private readonly List<(PlayerMouseGestureAction Action, ToolStripMenuItem Item)> _middleClickMenuItems = [];
    private readonly List<(int Percent, ToolStripMenuItem Item)> _scaleMenuItems = [];
    private readonly PlayerMouseGestureTracker _gestureTracker = new();

    // メニュー同期対象
    private ToolStripMenuItem? _miPause;
    private ToolStripMenuItem? _miAutoResize100;
    private ToolStripMenuItem? _miChat;
    private ToolStripMenuItem? _miOsd;
    private ToolStripMenuItem? _miTop;
    private ToolStripMenuItem? _miBorderless;
    private ToolStripMenuItem? _miMini;
    private ToolStripMenuItem? _miFull;
    private ToolStripMenuItem? _miCrop;
    private ToolStripMenuItem? _miMute;
    private ToolStripMenuItem? _miAudioDelayMenu;
    private ToolStripMenuItem? _miZoomMenu;
    private ToolStripMenuItem? _miGesturesEnabled;

    // 再生・通信リソース
    private CloseSubscriber? _subscriber;
    private LoopbackFlvStreamServer? _flvServer;
    private LibMpvPlayer? _mpvPlayer;
    private ClosePathSummary? _lastPath;
    private string _channelTitle = "接続中…";
    private string? _primaryVideoCodec;
    private int _chatCount;
    private long _receivedFrames;
    private bool _showClock;
    private bool _showChatPanel = true;
    private bool _chatOsdEnabled;
    private bool _borderless;
    private bool _miniPlayer;
    private bool _fullscreen;
    private bool _cropBlackBars;
    private bool _muted;
    private bool _paused;
    private int _volume = 80;
    private int _savedSideWidth = 320;
    private string _aspectRatio = "-1";
    private double _playbackSpeed = 1.0;
    private double _audioDelaySeconds;
    private double _videoZoom;
    private bool _mouseGesturesEnabled = true;
    private bool _autoResizeTo100PercentOnStart;
    private bool _appliedInitialAutoResize;
    private bool _userResized;
    private int _nativeVideoWidth;
    private int _nativeVideoHeight;
    private bool _preMiniTopMost;
    private WindowBoundsSettings? _miniBounds;
    private PlayerRightWheelAction _rightWheelAction = PlayerRightWheelAction.WindowScale;
    private PlayerMouseGestureAction _middleClickAction = PlayerMouseGestureAction.ToggleMute;
    private LibMpvHwdecMode _hwdecMode;
    private LibMpvLoudnessMode _loudnessMode = LibMpvLoudnessMode.Off;
    private FormWindowState _prevWindowState = FormWindowState.Normal;
    private FormBorderStyle _prevBorderStyle = FormBorderStyle.Sizable;
    private Rectangle _prevBounds;
    private TimeSpan _lastCpuTime = Process.GetCurrentProcess().TotalProcessorTime;
    private DateTime _lastCpuAt = DateTime.UtcNow;
    private bool _suppressSettingsNotify;
    private bool _cleaningUp;

    public PopoutPlayerForm(
        CloseRuntime runtime,
        CloseNodeOptions nodeOptions,
        string ticketUri,
        string? libMpvPath,
        LibMpvHwdecMode hwdecMode,
        string defaultChatName,
        PopoutPlayerSettings? initialSettings = null,
        Action<PopoutPlayerSettings>? onSettingsChanged = null,
        int cascadeOffset = 0)
    {
        _runtime = runtime;
        _nodeOptions = nodeOptions;
        _ticketUri = ticketUri;
        _libMpvPath = libMpvPath;
        _onSettingsChanged = onSettingsChanged;
        _suppressSettingsNotify = true;

        var cfg = (initialSettings ?? new PopoutPlayerSettings()).Normalize();
        _hwdecMode = initialSettings is not null ? (LibMpvHwdecMode)cfg.HwdecMode : hwdecMode;
        _savedSideWidth = cfg.ChatWidth;
        _showChatPanel = cfg.ShowChatPanel;
        _chatOsdEnabled = cfg.ChatOsdEnabled;
        _borderless = cfg.Borderless;
        _volume = cfg.Volume;
        _muted = cfg.Muted;
        _aspectRatio = cfg.AspectRatio;
        _cropBlackBars = cfg.CropBlackBars;
        _loudnessMode = (LibMpvLoudnessMode)cfg.LoudnessMode;
        _showClock = cfg.ShowClock;
        _mouseGesturesEnabled = cfg.MouseGesturesEnabled;
        _rightWheelAction = (PlayerRightWheelAction)cfg.RightWheelAction;
        _middleClickAction = (PlayerMouseGestureAction)cfg.MiddleClickAction;
        _autoResizeTo100PercentOnStart = cfg.AutoResizeTo100PercentOnStart;
        _miniBounds = cfg.MiniPlayerBounds;
        _preMiniTopMost = cfg.TopMost;

        Text = "Closed";
        ClosedTheme.ApplyAppIcon(this);
        Size = new Size(1220, 620);
        MinimumSize = new Size(NormalMinFormWidth, NormalMinFormHeight);
        BackColor = ClosedTheme.MainBg;
        ForeColor = ClosedTheme.Body;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = cfg.TopMost;
        KeyPreview = true;

        _ = WindowBoundsHelper.TryApplyBounds(this, cfg.Bounds, MinimumSize.Width, MinimumSize.Height, cascadeOffset);
        _prevBounds = Bounds;
        if (_borderless)
        {
            FormBorderStyle = FormBorderStyle.None;
        }

        // 枠なし / ミニプレイヤー時の右上ホバーボタン
        _hoverOverlay = new FlowLayoutPanel
        {
            AutoSize = true,
            BackColor = Color.FromArgb(200, ClosedTheme.BarPanel.R, ClosedTheme.BarPanel.G, ClosedTheme.BarPanel.B),
            Padding = new Padding(2),
            Visible = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
        };
        var btnRestoreFrame = MakeOverlayButton("枠", "枠あり表示へ戻す", (_, _) => SetBorderless(false));
        var btnMiniClose = MakeOverlayButton("×", "ウィンドウを閉じる", (_, _) => Close());
        _hoverOverlay.Controls.Add(btnRestoreFrame);
        _hoverOverlay.Controls.Add(btnMiniClose);
        _videoPanel.Controls.Add(_hoverOverlay);
        _videoPanel.Resize += (_, _) => PositionHoverOverlay();
        _videoPanel.MouseEnter += (_, _) => UpdateHoverOverlayVisibility();
        _videoPanel.MouseLeave += (_, _) => UpdateHoverOverlayVisibility();

        // 右側チャットパネル（GitHub Dark スレートグレー配色）
        var chatContainer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            BackColor = ClosedTheme.ChatBg,
            Margin = Padding.Empty,
        };
        chatContainer.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        chatContainer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        chatContainer.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblChatHeader = new Label
        {
            Text = "[ closed チャット ] (0)",
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarPanel,
            ForeColor = ClosedTheme.HeaderMeta,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(6, 0, 6, 0),
            Margin = Padding.Empty,
            Font = new Font(Font.FontFamily, 9f, FontStyle.Regular),
        };
        var headerLine = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = ClosedTheme.Border };
        _lblChatHeader.Controls.Add(headerLine);

        _rtbChat = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = ClosedTheme.ChatBg,
            ForeColor = ClosedTheme.Body,
            DetectUrls = true,
            ScrollBars = RichTextBoxScrollBars.Vertical,
            WordWrap = true,
            Margin = Padding.Empty,
            Font = new Font("Yu Gothic UI", 9.25f, FontStyle.Regular),
        };
        _rtbChat.LinkClicked += (_, e) => OpenSafeUrl(e.LinkText);

        var inputBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            BackColor = ClosedTheme.BarPanel,
            Padding = new Padding(4, 4, 4, 4),
            Margin = Padding.Empty,
            AutoSize = true,
        };
        inputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 76));
        inputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inputBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _txtChatName = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(defaultChatName) ? "Guest" : defaultChatName,
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarInput,
            ForeColor = ClosedTheme.HeaderName,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0, 0, 4, 0),
        };
        _txtChatInput = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            BorderStyle = BorderStyle.FixedSingle,
            PlaceholderText = "チャットを入力…",
            Margin = new Padding(0, 0, 4, 0),
        };
        _txtChatInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SendChat();
            }
        };
        _btnSendChat = new DarkButton
        {
            Text = "送信",
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = ClosedTheme.Selected,
            ForeColor = ClosedTheme.Body,
            Padding = new Padding(6, 0, 6, 0),
            Margin = Padding.Empty,
            Cursor = Cursors.Hand,
        };
        _btnSendChat.FlatAppearance.BorderColor = ClosedTheme.Accent;
        _btnSendChat.FlatAppearance.MouseOverBackColor = ClosedTheme.SelectedHover;
        _btnSendChat.FlatAppearance.MouseDownBackColor = ClosedTheme.Selected;
        _btnSendChat.Click += (_, _) => SendChat();

        inputBar.Controls.Add(_txtChatName, 0, 0);
        inputBar.Controls.Add(_txtChatInput, 1, 0);
        inputBar.Controls.Add(_btnSendChat, 2, 0);

        chatContainer.Controls.Add(_lblChatHeader, 0, 0);
        chatContainer.Controls.Add(_rtbChat, 0, 1);
        chatContainer.Controls.Add(inputBar, 0, 2);

        // 映像 + 右チャット分割（フォーカス点線を抑止し、通常時は線を表示しない）
        _split = new DarkSplitContainer
        {
            Dock = DockStyle.Fill,
            FixedPanel = FixedPanel.Panel2,
            SplitterBackground = ClosedTheme.ChatBg,
            IdleLineColor = null,
            ActiveLineColor = ClosedTheme.Border,
            BackColor = ClosedTheme.ChatBg,
        };
        _split.Panel1.BackColor = Color.Black;
        _split.Panel1.Controls.Add(_videoPanel);
        _split.Panel2.BackColor = ClosedTheme.ChatBg;
        _split.Panel2.Controls.Add(chatContainer);

        // 下部 PCRPlayer 風ステータスバー（24px）
        _statusBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 24,
            BackColor = ClosedTheme.BarPanel,
        };
        var statusTopLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = ClosedTheme.Border };
        _lblStatusLeft = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = ClosedTheme.HeaderMeta,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(6, 0, 6, 0),
            AutoEllipsis = true,
            Text = "接続中…",
        };
        _lblStatusTime = new Label
        {
            Dock = DockStyle.Right,
            Width = 74,
            ForeColor = ClosedTheme.Body,
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand,
            Text = "00:00:00",
        };
        _lblStatusTime.Click += (_, _) =>
        {
            _showClock = !_showClock;
            RefreshStatus();
            NotifySettingsChanged();
        };
        _lblStatusVolume = new Label
        {
            Dock = DockStyle.Right,
            Width = 54,
            ForeColor = ClosedTheme.HeaderName,
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand,
            Text = "80%",
        };
        _lblStatusVolume.Click += (_, _) => ToggleMute();
        _lblStatusVolume.MouseWheel += (_, e) => AdjustVolume(e.Delta > 0 ? 5 : -5);

        _statusBar.Controls.Add(_lblStatusLeft);
        _statusBar.Controls.Add(_lblStatusTime);
        _statusBar.Controls.Add(_lblStatusVolume);
        _statusBar.Controls.Add(statusTopLine);

        Controls.Add(_split);
        Controls.Add(_statusBar);

        _menu = BuildContextMenu();
        _statusTimer.Tick += (_, _) => RefreshStatus();

        Load += OnFormLoad;
        Deactivate += (_, _) => CancelActiveGesture(showOsd: false);
        FormClosing += OnFormClosing;
        Resize += (_, _) => PositionHoverOverlay();
    }

    private double _lastCpuPct;

    private void OnFormLoad(object? sender, EventArgs e)
    {
        ClosedTheme.ApplyDarkTitleBar(Handle);
        ClosedTheme.ApplyDarkScrollBars(_rtbChat.Handle);

        // 安全な初期スプリッター幅適用
        var min1 = Math.Min(320, Math.Max(120, _split.Width / 2));
        var min2 = Math.Min(220, Math.Max(120, _split.Width / 4));
        if (_split.Width > min1 + min2 + _split.SplitterWidth)
        {
            _split.Panel1MinSize = min1;
            _split.Panel2MinSize = min2;
            _split.SplitterDistance = Math.Clamp(_split.Width - _savedSideWidth, min1, _split.Width - min2 - _split.SplitterWidth);
        }
        _split.Panel2Collapsed = !_showChatPanel;

        _split.SplitterMoved += (_, _) =>
        {
            if (!_fullscreen && !_miniPlayer && !_split.Panel2Collapsed)
            {
                _savedSideWidth = Math.Clamp(_split.Width - _split.SplitterDistance, 180, 800);
                NotifySettingsChanged();
            }
        };
        ResizeEnd += (_, _) =>
        {
            if (_miniPlayer && !_fullscreen && WindowState == FormWindowState.Normal)
            {
                _miniBounds = WindowBoundsHelper.FromRectangle(Bounds, maximized: false);
            }
            else if (!_fullscreen && !_miniPlayer && WindowState == FormWindowState.Normal)
            {
                _userResized = true;
                _prevBounds = Bounds;
            }
            NotifySettingsChanged();
        };

        Application.AddMessageFilter(this);
        StartSession();
        _statusTimer.Start();
        _suppressSettingsNotify = false;
    }

    private void StartSession()
    {
        try
        {
            _flvServer = new LoopbackFlvStreamServer();
            _flvServer.Start();

            _subscriber = CloseSubscriber.Connect(_runtime, _nodeOptions, _ticketUri);
            _subscriber.MediaFrameReceived += frame =>
            {
                _flvServer?.PushFrame(frame);
                Interlocked.Increment(ref _receivedFrames);
            };
            _subscriber.EventReceived += ev =>
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try { BeginInvoke(() => HandleEvent(ev)); } catch { }
                }
            };

            var mpvPath = LibMpvLocator.TryFindAvailableLibraryPath(_libMpvPath);
            if (mpvPath is not null)
            {
                _mpvPlayer = LibMpvPlayer.Open(mpvPath, _videoPanel.Handle, _hwdecMode);
                _mpvPlayer.SetVolume(_volume);
                _mpvPlayer.SetMuted(_muted);
                if (_aspectRatio != "-1")
                {
                    _mpvPlayer.SetAspectRatio(_aspectRatio);
                }
                if (_cropBlackBars)
                {
                    _mpvPlayer.SetCropBlackBars(true);
                }
                if (_loudnessMode != LibMpvLoudnessMode.Off)
                {
                    _mpvPlayer.SetLoudnessNormalization(_loudnessMode);
                }
                _mpvPlayer.LoadUrl(_flvServer.StreamUrl);
            }
            else
            {
                AppendSystemMessage("libmpv-2.dll が見つからないため、右クリック → FLV URL コピーで外部プレイヤーから視聴できます。");
            }
        }
        catch (Exception ex)
        {
            AppendSystemMessage($"接続エラー: {ex.Message}");
            _lblStatusLeft.Text = $"接続エラー: {ex.Message}";
        }
    }

    private void HandleEvent(CloseNodeEvent ev)
    {
        switch (ev)
        {
            case CloseNodeEvent.Connected c:
                _channelTitle = string.IsNullOrWhiteSpace(c.Title) ? "closed 配信" : c.Title;
                UpdateTitleAndChatHeader();
                CaptureVideoCodec(c.Configs);
                _flvServer?.UpdateConfigs(c.Configs);
                AppendSystemMessage($"接続完了（深さ {c.Depth}）");
                break;
            case CloseNodeEvent.ConfigsUpdated u:
                CaptureVideoCodec(u.Configs);
                _flvServer?.UpdateConfigs(u.Configs);
                break;
            case CloseNodeEvent.Chat ch:
                AppendChatMessage(ch.Message);
                if (_chatOsdEnabled)
                {
                    var osdSender = ch.Message.IsPublisher
                        ? $"[配信者] {ch.Message.SenderName}"
                        : ch.Message.SenderName;
                    _mpvPlayer?.ShowChatOsd(osdSender, ch.Message.Text);
                }
                break;
            case CloseNodeEvent.PathUpdated p:
                _lastPath = p.Path;
                break;
            case CloseNodeEvent.Redirected:
                AppendSystemMessage("容量上限のため中継ピアへリダイレクトしました。");
                break;
            case CloseNodeEvent.FailoverStarted f:
                AppendSystemMessage($"フェイルオーバー開始: {f.Reason}");
                break;
            case CloseNodeEvent.SecurityViolation s:
                AppendSystemMessage($"[SECURITY] 署名異常を検知して切断しました: {s.Reason}");
                break;
            case CloseNodeEvent.UpstreamClosed u:
                AppendSystemMessage($"切断: {u.Reason}");
                _lblStatusLeft.Text = $"切断: {u.Reason}";
                break;
        }
    }

    private void CaptureVideoCodec(IReadOnlyList<CloseCodecConfig> configs)
    {
        var video = configs.FirstOrDefault(c => c.Kind == (byte)CloseTrackKind.Video);
        if (video is not null && !string.IsNullOrWhiteSpace(video.CodecId))
        {
            _primaryVideoCodec = video.CodecId.ToUpperInvariant();
        }
    }

    private void AppendChatMessage(CloseChatMessage msg)
    {
        _chatCount++;
        UpdateTitleAndChatHeader();

        var localTime = DateTimeOffset.FromUnixTimeMilliseconds((long)(msg.TimestampUs / 1000UL)).ToLocalTime();
        var atBottom = IsChatAtBottom();

        _rtbChat.SuspendLayout();
        if (_rtbChat.TextLength > 0)
        {
            AppendColoredText(Environment.NewLine, ClosedTheme.Body, false);
        }
        AppendColoredText($"{msg.ChatSeq}: ", ClosedTheme.HeaderName, true);
        if (msg.IsPublisher)
        {
            AppendColoredText("[配信者] ", ClosedTheme.PublisherBadge, true);
        }
        AppendColoredText(msg.SenderName, ClosedTheme.HeaderName, true);
        AppendColoredText($"  {localTime:yyyy/MM/dd(ddd) HH:mm:ss}{Environment.NewLine}", ClosedTheme.HeaderMeta, false);
        AppendColoredText(msg.Text + Environment.NewLine, ClosedTheme.Body, false);
        TrimChatIfNeeded();
        _rtbChat.ResumeLayout();

        if (atBottom)
        {
            _rtbChat.SelectionStart = _rtbChat.TextLength;
            _rtbChat.ScrollToCaret();
        }
    }

    private void AppendSystemMessage(string text)
    {
        _rtbChat.SuspendLayout();
        if (_rtbChat.TextLength > 0)
        {
            AppendColoredText(Environment.NewLine, ClosedTheme.Body, false);
        }
        AppendColoredText($"• {text}{Environment.NewLine}", ClosedTheme.HeaderMeta, false);
        TrimChatIfNeeded();
        _rtbChat.ResumeLayout();
        _rtbChat.SelectionStart = _rtbChat.TextLength;
        _rtbChat.ScrollToCaret();
    }

    private void TrimChatIfNeeded()
    {
        if (_rtbChat.TextLength <= MaxChatChars)
        {
            return;
        }
        var cut = _rtbChat.Text.IndexOf('\n', MaxChatChars / 2);
        var removeLen = cut >= 0 ? cut + 1 : MaxChatChars / 2;
        var prevReadOnly = _rtbChat.ReadOnly;
        _rtbChat.ReadOnly = false;
        _rtbChat.Select(0, Math.Min(removeLen, _rtbChat.TextLength));
        _rtbChat.SelectedText = string.Empty;
        _rtbChat.ReadOnly = prevReadOnly;
    }

    private void AppendColoredText(string text, Color color, bool bold)
    {
        _rtbChat.SelectionStart = _rtbChat.TextLength;
        _rtbChat.SelectionLength = 0;
        _rtbChat.SelectionColor = color;
        _rtbChat.SelectionFont = new Font(_rtbChat.Font, bold ? FontStyle.Bold : FontStyle.Regular);
        _rtbChat.AppendText(text);
    }

    private bool IsChatAtBottom()
    {
        // 末尾付近にいれば自動追従する。
        return _rtbChat.TextLength - _rtbChat.GetCharIndexFromPosition(new Point(1, Math.Max(0, _rtbChat.Height - 24))) < 300;
    }

    private void UpdateTitleAndChatHeader()
    {
        Text = "Closed";
        _lblChatHeader.Text = $"[ {_channelTitle} ] ({_chatCount})";
    }

    private void SendChat()
    {
        var text = _txtChatInput.Text.Trim();
        if (string.IsNullOrEmpty(text) || _subscriber is null)
        {
            return;
        }
        var name = string.IsNullOrWhiteSpace(_txtChatName.Text) ? "Guest" : _txtChatName.Text.Trim();
        try
        {
            _subscriber.PostChat(name, text);
            _txtChatInput.Clear();
        }
        catch (Exception ex)
        {
            AppendSystemMessage($"チャット送信エラー: {ex.Message}");
        }
    }

    private void RefreshStatus()
    {
        if (_cleaningUp || IsDisposed)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var cpuNow = Process.GetCurrentProcess().TotalProcessorTime;
        var wallSec = (now - _lastCpuAt).TotalSeconds;
        if (wallSec >= 0.25)
        {
            _lastCpuPct = Math.Max(0.0, ((cpuNow - _lastCpuTime).TotalSeconds / wallSec / Math.Max(1, Environment.ProcessorCount)) * 100.0);
            _lastCpuTime = cpuNow;
            _lastCpuAt = now;
        }

        CloseNodeStats? st = null;
        try { st = _subscriber?.GetStats(); } catch { }
        var p = _lastPath ?? st?.UpstreamPath;
        var route = p?.Selected switch
        {
            "direct" => "Direct",
            "relay" => "Relay",
            _ => st?.Connected == true ? "Connected" : "Connecting",
        };
        var diag = _mpvPlayer?.GetDiagnostics();
        var stats = _mpvPlayer?.TryReadStats();
        if (stats is { Width: > 0, Height: > 0 })
        {
            _nativeVideoWidth = stats.Width;
            _nativeVideoHeight = stats.Height;
            TryApplyInitialAutoResize();
        }
        var loudnessBadge = _loudnessMode switch
        {
            LibMpvLoudnessMode.Standard => "[音量調整]",
            LibMpvLoudnessMode.Strong => "[音量調整+]",
            _ => null,
        };

        var snap = new PlayerStatusSnapshot(
            Title: _channelTitle,
            Codec: _primaryVideoCodec,
            Route: route,
            ChildCount: st?.ChildCount ?? 0,
            BitrateKbps: stats?.BitrateBps is > 0 ? stats.BitrateBps.Value / 1000.0 : null,
            Fps: stats?.Fps,
            Width: stats?.Width ?? 0,
            Height: stats?.Height ?? 0,
            Hwdec: diag?.HwdecCurrent,
            CpuPercent: _lastCpuPct,
            Uptime: DateTime.Now - _startedAt,
            LoudnessBadge: loudnessBadge);

        _lblStatusLeft.Text = PlayerStatusFormatter.FormatLeftText(snap);
        _lblStatusTime.Text = PlayerStatusFormatter.FormatRightTimeText(snap.Uptime, _showClock, DateTime.Now);
        _lblStatusVolume.Text = PlayerStatusFormatter.FormatVolumeText(_volume, _muted);

        var tip = $"{_channelTitle}\n"
            + $"経路: {route} (ip_path={p?.HasIpPath}, rtt={p?.RttMs?.ToString() ?? "n/a"}ms)\n"
            + $"描画: vo={diag?.Vo ?? "-"} / hwdec={diag?.HwdecCurrent ?? "-"} / CPU={_lastCpuPct:F2}%\n"
            + $"受信: GOP={st?.GroupsPublishedOrReceived ?? 0} / frame={Interlocked.Read(ref _receivedFrames)} / 子={st?.ChildCount ?? 0} / 違反={st?.SecurityViolations ?? 0}";
        _toolTip.SetToolTip(_lblStatusLeft, tip);
        UpdateHoverOverlayVisibility();
    }

    // -----------------------------------------------------------------------
    // 映像子ウィンドウ上のマウス / キーボード操作（IMessageFilter）
    // -----------------------------------------------------------------------

    public bool PreFilterMessage(ref Message m)
    {
        if (_cleaningUp || IsDisposed || !IsHandleCreated)
        {
            return false;
        }

        if (m.Msg == WmKeyDown && Form.ActiveForm == this && !IsTextInputTarget(m.HWnd))
        {
            var mods = Control.ModifierKeys;
            if ((mods & (Keys.Control | Keys.Alt)) == 0)
            {
                var key = (Keys)(m.WParam.ToInt64() & 0xFFFF);
                if (key != Keys.ProcessKey)
                {
                    var shift = (mods & Keys.Shift) != 0;
                    if (TryHandleKeyDown(key, shift))
                    {
                        return true;
                    }
                }
            }
        }

        // ジェスチャー実行中は映像エリア外に出てもマウス移動・ホイール・解放を受け取る。
        if (_gestureTracker.IsActive)
        {
            switch (m.Msg)
            {
                case WmMouseMove:
                    if (_mouseGesturesEnabled && !_gestureTracker.WheelUsed)
                    {
                        var pt = Cursor.Position;
                        if (_gestureTracker.Update(pt.X, pt.Y))
                        {
                            var action = PlayerMouseGestureCatalog.ResolveAction(_gestureTracker.Sequence);
                            var preview = PlayerMouseGestureCatalog.FormatOsdPreview(_gestureTracker.Sequence, action);
                            if (!string.IsNullOrEmpty(preview))
                            {
                                _mpvPlayer?.ShowOsdText(preview, 1200);
                            }
                        }
                    }
                    return true;

                case WmMouseWheel:
                    if (_rightWheelAction != PlayerRightWheelAction.None)
                    {
                        var wheelDelta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                        _gestureTracker.MarkWheelUsed();
                        HandleRightWheel(wheelDelta);
                        return true;
                    }
                    return true;

                case WmRButtonUp:
                    var completion = _gestureTracker.End();
                    _ = ClosedTheme.ReleaseCapture();
                    if (completion.SuppressContextMenu)
                    {
                        if (!string.IsNullOrEmpty(completion.Sequence))
                        {
                            ExecuteGestureSequence(completion.Sequence);
                        }
                        return true;
                    }
                    _menu.Show(Cursor.Position);
                    return true;

                case WmCancelMode:
                case WmCaptureChanged:
                    CancelActiveGesture(showOsd: false);
                    return false;
            }
        }

        if (!IsVideoTarget(m.HWnd))
        {
            return false;
        }

        switch (m.Msg)
        {
            case WmMouseWheel:
                var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                AdjustVolume(delta > 0 ? 5 : -5);
                return true;
            case WmLButtonDblClk:
                if (_miniPlayer) ToggleMiniPlayer();
                else ToggleFullscreen();
                return true;
            case WmMButtonUp:
                if (_middleClickAction != PlayerMouseGestureAction.None)
                {
                    ExecuteMouseGestureAction(_middleClickAction);
                }
                return true;
            case WmRButtonDown:
                if (_mouseGesturesEnabled || _rightWheelAction != PlayerRightWheelAction.None)
                {
                    _menu.Close();
                    var pt = Cursor.Position;
                    _gestureTracker.Begin(pt.X, pt.Y);
                    _ = ClosedTheme.SetCapture(Handle);
                    return true;
                }
                return false;
            case WmRButtonUp:
                _menu.Show(Cursor.Position);
                return true;
            case WmMouseMove when (_borderless || _miniPlayer) && !_fullscreen:
                var moveHit = ClosedTheme.HitTestBorderlessEdge(Bounds, Cursor.Position);
                var resizeCursor = ClosedTheme.GetResizeCursor(moveHit);
                if (resizeCursor is not null)
                {
                    Cursor.Current = resizeCursor;
                }
                return false;
            case WmLButtonDown:
                if (_txtChatInput.Focused || _txtChatName.Focused)
                {
                    ActiveControl = null;
                }
                if ((_borderless || _miniPlayer) && !_fullscreen)
                {
                    var downHit = ClosedTheme.HitTestBorderlessEdge(Bounds, Cursor.Position);
                    if (downHit != 0)
                    {
                        ClosedTheme.BeginResizeWindow(Handle, downHit);
                    }
                    else
                    {
                        ClosedTheme.BeginDragWindow(Handle);
                    }
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private bool TryHandleKeyDown(Keys key, bool shift)
    {
        switch (key)
        {
            case Keys.Escape:
                if (_gestureTracker.IsActive)
                {
                    CancelActiveGesture(showOsd: true);
                    return true;
                }
                if (_fullscreen)
                {
                    ToggleFullscreen();
                    return true;
                }
                if (_miniPlayer)
                {
                    ToggleMiniPlayer();
                    return true;
                }
                if (_borderless)
                {
                    SetBorderless(false, showOsd: true);
                    return true;
                }
                return false;

            case Keys.F:
            case Keys.F11:
                ToggleFullscreen();
                return true;

            case Keys.P:
                ToggleMiniPlayer();
                return true;

            case Keys.B:
                SetBorderless(!_borderless, showOsd: true);
                return true;

            case Keys.C:
                SetChatPanelVisible(!_showChatPanel, showOsd: true);
                return true;

            case Keys.T:
                ToggleAlwaysOnTop();
                return true;

            case Keys.Space:
                TogglePause();
                return true;

            case Keys.R:
                ReloadStream();
                return true;

            case Keys.OemOpenBrackets:
                SetPlaybackSpeed(PlayerControlMath.StepSpeed(_playbackSpeed, -1));
                return true;

            case Keys.OemCloseBrackets:
                SetPlaybackSpeed(PlayerControlMath.StepSpeed(_playbackSpeed, +1));
                return true;

            case Keys.Back:
                SetPlaybackSpeed(1.0);
                return true;

            case Keys.Up:
                AdjustVolume(5);
                return true;

            case Keys.Down:
                AdjustVolume(-5);
                return true;

            case Keys.M:
                ToggleMute();
                return true;

            case Keys.N:
                CycleLoudnessNormalization();
                return true;

            case Keys.A:
                AdjustAudioDelay(shift ? -PlayerControlMath.AudioDelayStepSeconds : PlayerControlMath.AudioDelayStepSeconds);
                return true;

            case Keys.G:
                CycleAspectRatio();
                return true;

            case Keys.K:
                ToggleCropBlackBars();
                return true;

            case Keys.Z:
                AdjustVideoZoom(shift ? -PlayerControlMath.ZoomStep : PlayerControlMath.ZoomStep);
                return true;

            case Keys.D0:
            case Keys.NumPad0:
                ResetVideoTransform();
                return true;

            case Keys.S:
                if (shift) CopyScreenshotToClipboard();
                else SaveScreenshot();
                return true;

            case Keys.Left:
                SeekRelative(shift ? -30.0 : -5.0);
                return true;

            case Keys.Right:
                SeekRelative(shift ? 30.0 : 5.0);
                return true;

            default:
                return false;
        }
    }

    private void CancelActiveGesture(bool showOsd)
    {
        if (!_gestureTracker.IsActive)
        {
            return;
        }
        var hadSteps = _gestureTracker.Cancel();
        _ = ClosedTheme.ReleaseCapture();
        if (showOsd && hadSteps)
        {
            _mpvPlayer?.ShowOsdText("ジェスチャーをキャンセルしました", 1000);
        }
    }

    private void ExecuteGestureSequence(string sequence)
    {
        var action = PlayerMouseGestureCatalog.ResolveAction(sequence);
        if (action == PlayerMouseGestureAction.None)
        {
            var arrows = PlayerMouseGestureCatalog.FormatArrows(sequence);
            if (!string.IsNullOrEmpty(arrows))
            {
                _mpvPlayer?.ShowOsdText($"未割り当てジェスチャー: {arrows}", 1200);
            }
            return;
        }
        ExecuteMouseGestureAction(action);
    }

    private void ExecuteMouseGestureAction(PlayerMouseGestureAction action)
    {
        switch (action)
        {
            case PlayerMouseGestureAction.VolumeUp:
                AdjustVolume(10);
                break;
            case PlayerMouseGestureAction.VolumeDown:
                AdjustVolume(-10);
                break;
            case PlayerMouseGestureAction.ToggleMute:
                ToggleMute();
                break;
            case PlayerMouseGestureAction.SeekBack5:
                SeekRelative(-5.0);
                break;
            case PlayerMouseGestureAction.SeekForward5:
                SeekRelative(5.0);
                break;
            case PlayerMouseGestureAction.TogglePause:
                TogglePause();
                break;
            case PlayerMouseGestureAction.Reload:
                ReloadStream();
                break;
            case PlayerMouseGestureAction.ToggleFullscreen:
                ToggleFullscreen();
                break;
            case PlayerMouseGestureAction.ToggleBorderless:
                SetBorderless(!_borderless, showOsd: true);
                break;
            case PlayerMouseGestureAction.ToggleMiniPlayer:
                ToggleMiniPlayer();
                break;
            case PlayerMouseGestureAction.ToggleAlwaysOnTop:
                ToggleAlwaysOnTop();
                break;
            case PlayerMouseGestureAction.Screenshot:
                SaveScreenshot();
                break;
            case PlayerMouseGestureAction.Scale100:
                ApplyVideoScale(100);
                break;
            case PlayerMouseGestureAction.Minimize:
                WindowState = FormWindowState.Minimized;
                break;
            case PlayerMouseGestureAction.Close:
                Close();
                break;
            case PlayerMouseGestureAction.FocusChatInput:
                FocusChatInput();
                break;
        }
    }

    private void HandleRightWheel(short wheelDelta)
    {
        var notches = wheelDelta / 120;
        if (notches == 0)
        {
            notches = wheelDelta > 0 ? 1 : -1;
        }

        switch (_rightWheelAction)
        {
            case PlayerRightWheelAction.WindowScale:
                if (_fullscreen || WindowState == FormWindowState.Minimized)
                {
                    return;
                }
                var stats = _mpvPlayer?.TryReadStats();
                var nativeW = stats?.Width ?? 0;
                var nativeH = stats?.Height ?? 0;
                var currentW = Math.Max(PlayerControlMath.MinVideoWidth, _videoPanel.Width);
                var currentH = Math.Max(PlayerControlMath.MinVideoHeight, _videoPanel.Height);
                var (nextW, nextH) = PlayerControlMath.StepVideoSize(currentW, currentH, nativeW, nativeH, notches);
                ResizeVideoArea(nextW, nextH);
                _mpvPlayer?.ShowOsdText($"ウィンドウサイズ: {nextW}×{nextH}", 1000);
                break;

            case PlayerRightWheelAction.Seek:
                SeekRelative(notches * 5.0);
                break;

            case PlayerRightWheelAction.Volume:
                AdjustVolume(notches * 5);
                break;
        }
    }

    private bool IsVideoTarget(nint hwnd) =>
        hwnd != 0 && (hwnd == _videoPanel.Handle || ClosedTheme.IsChild(_videoPanel.Handle, hwnd));

    private bool IsTextInputTarget(nint hwnd)
    {
        if (_txtChatInput.Focused || _txtChatName.Focused)
        {
            return true;
        }
        if (hwnd != 0 && (hwnd == _txtChatInput.Handle || hwnd == _txtChatName.Handle))
        {
            return true;
        }
        if (hwnd != 0 && Control.FromHandle(hwnd) is TextBoxBase { ReadOnly: false })
        {
            return true;
        }

        // SplitContainer などの ContainerControl 越しの最深部アクティブコントロールを辿る。
        Control? current = ActiveControl;
        while (current is ContainerControl container && container.ActiveControl is not null)
        {
            current = container.ActiveControl;
        }
        return current is TextBoxBase { ReadOnly: false };
    }

    private void AdjustVolume(int delta)
    {
        _volume = Math.Clamp(_volume + delta, 0, 100);
        _muted = false;
        _mpvPlayer?.SetMuted(false);
        _mpvPlayer?.SetVolume(_volume);
        _mpvPlayer?.ShowOsdText($"音量: {_volume}%", 1000);
        RefreshStatus();
        NotifySettingsChanged();
    }

    private void ToggleMute()
    {
        _muted = !_muted;
        _mpvPlayer?.SetMuted(_muted);
        _mpvPlayer?.ShowOsdText(_muted ? "ミュート" : $"音量: {_volume}%", 1000);
        RefreshStatus();
        NotifySettingsChanged();
    }

    private void TogglePause()
    {
        _paused = !_paused;
        _mpvPlayer?.SetPaused(_paused);
        _mpvPlayer?.ShowOsdText(_paused ? "一時停止" : "再生", 1000);
    }

    private void ReloadStream()
    {
        _paused = false;
        _mpvPlayer?.Reload();
        _mpvPlayer?.ShowOsdText("再読込中…", 1200);
    }

    private void SetPlaybackSpeed(double speed)
    {
        _playbackSpeed = PlayerControlMath.ClampSpeed(speed);
        _mpvPlayer?.SetSpeed(_playbackSpeed);
        _mpvPlayer?.ShowOsdText($"再生速度: {PlayerControlMath.FormatSpeedLabel(_playbackSpeed)}", 1200);
    }

    private void SeekRelative(double seconds)
    {
        _mpvPlayer?.SeekRelative(seconds);
        var label = seconds >= 0 ? $"+{seconds:0}秒" : $"{seconds:0}秒";
        _mpvPlayer?.ShowOsdText($"シーク: {label}", 1000);
    }

    private void AdjustAudioDelay(double deltaSeconds)
    {
        _audioDelaySeconds = PlayerControlMath.ClampAudioDelay(_audioDelaySeconds + deltaSeconds);
        _mpvPlayer?.SetAudioDelay(_audioDelaySeconds);
        _mpvPlayer?.ShowOsdText($"音声遅延: {PlayerControlMath.FormatAudioDelayLabel(_audioDelaySeconds)}", 1200);
    }

    private void SetAudioDelay(double seconds)
    {
        _audioDelaySeconds = PlayerControlMath.ClampAudioDelay(seconds);
        _mpvPlayer?.SetAudioDelay(_audioDelaySeconds);
        _mpvPlayer?.ShowOsdText($"音声遅延: {PlayerControlMath.FormatAudioDelayLabel(_audioDelaySeconds)}", 1200);
    }

    private void CycleLoudnessNormalization()
    {
        var next = _loudnessMode switch
        {
            LibMpvLoudnessMode.Off => LibMpvLoudnessMode.Standard,
            LibMpvLoudnessMode.Standard => LibMpvLoudnessMode.Strong,
            _ => LibMpvLoudnessMode.Off,
        };
        SetLoudness(next);
    }

    private void CycleAspectRatio()
    {
        var next = PlayerControlMath.CycleAspectRatio(_aspectRatio);
        SetAspect(next, showOsd: true);
    }

    private void ToggleCropBlackBars()
    {
        _cropBlackBars = !_cropBlackBars;
        _mpvPlayer?.SetCropBlackBars(_cropBlackBars);
        _mpvPlayer?.ShowOsdText(_cropBlackBars ? "黒帯クロップ: ON" : "黒帯クロップ: OFF", 1200);
        NotifySettingsChanged();
    }

    private void AdjustVideoZoom(double delta)
    {
        _videoZoom = PlayerControlMath.ClampZoom(_videoZoom + delta);
        _mpvPlayer?.SetVideoZoom(_videoZoom);
        _mpvPlayer?.ShowOsdText($"映像ズーム: {PlayerControlMath.FormatZoomPercent(_videoZoom)}", 1200);
    }

    private void ResetVideoTransform()
    {
        _aspectRatio = "-1";
        _cropBlackBars = false;
        _videoZoom = 0.0;
        _mpvPlayer?.SetAspectRatio(_aspectRatio);
        _mpvPlayer?.SetCropBlackBars(false);
        _mpvPlayer?.SetVideoZoom(0.0);
        _mpvPlayer?.ShowOsdText("映像変換をリセットしました", 1200);
        NotifySettingsChanged();
    }

    private void ToggleAlwaysOnTop()
    {
        TopMost = !TopMost;
        _mpvPlayer?.ShowOsdText(TopMost ? "最前面に固定: ON" : "最前面に固定: OFF", 1200);
        NotifySettingsChanged();
    }

    private void TryApplyInitialAutoResize()
    {
        if (!_autoResizeTo100PercentOnStart ||
            _appliedInitialAutoResize ||
            _userResized ||
            _fullscreen ||
            _miniPlayer ||
            WindowState != FormWindowState.Normal ||
            _nativeVideoWidth <= 0 ||
            _nativeVideoHeight <= 0)
        {
            return;
        }

        _appliedInitialAutoResize = true;
        ApplyVideoScale(100, showOsd: false, markUserResized: false);
    }

    private void ApplyVideoScale(int scalePercent, bool showOsd = true, bool markUserResized = true)
    {
        if (WindowState == FormWindowState.Minimized)
        {
            return;
        }
        var stats = _mpvPlayer?.TryReadStats();
        var nativeW = stats?.Width > 0 ? stats.Width : _nativeVideoWidth;
        var nativeH = stats?.Height > 0 ? stats.Height : _nativeVideoHeight;
        var (w, h) = PlayerControlMath.ScaleVideoSize(nativeW, nativeH, scalePercent);
        ResizeVideoArea(w, h, markUserResized);
        if (showOsd)
        {
            _mpvPlayer?.ShowOsdText($"倍率: {scalePercent}% ({w}×{h})", 1200);
        }
    }

    private void ResizeVideoArea(int targetVideoW, int targetVideoH, bool markUserResized = true)
    {
        if (WindowState == FormWindowState.Minimized)
        {
            return;
        }

        if (_fullscreen)
        {
            ToggleFullscreen();
        }

        if (WindowState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Normal;
        }

        if (markUserResized && !_miniPlayer)
        {
            _userResized = true;
        }

        var frameW = Math.Max(0, Width - ClientSize.Width);
        var frameH = Math.Max(0, Height - ClientSize.Height);
        var extraW = _split.Panel2Collapsed ? 0 : Math.Max(180, _split.Width - _split.SplitterDistance) + _split.SplitterWidth;
        var extraH = _statusBar.Visible ? _statusBar.Height : 0;

        var workArea = Screen.FromControl(this).WorkingArea;
        var desiredW = Math.Clamp(targetVideoW + extraW + frameW, MinimumSize.Width, workArea.Width);
        var desiredH = Math.Clamp(targetVideoH + extraH + frameH, MinimumSize.Height, workArea.Height);

        Size = new Size(desiredW, desiredH);
        if (Left + Width > workArea.Right)
        {
            Left = Math.Max(workArea.Left, workArea.Right - Width);
        }
        if (Top + Height > workArea.Bottom)
        {
            Top = Math.Max(workArea.Top, workArea.Bottom - Height);
        }
        if (_miniPlayer)
        {
            _miniBounds = WindowBoundsHelper.FromRectangle(Bounds, maximized: false);
        }
        else
        {
            _prevBounds = Bounds;
        }
        NotifySettingsChanged();
    }

    private void FocusChatInput()
    {
        if (!_showChatPanel && !_fullscreen && !_miniPlayer)
        {
            SetChatPanelVisible(true, showOsd: false);
        }
        if (!_split.Panel2Collapsed)
        {
            _txtChatInput.Focus();
            _mpvPlayer?.ShowOsdText("チャット入力欄", 1000);
        }
    }

    private void SetChatPanelVisible(bool visible, bool showOsd = false)
    {
        if (_showChatPanel == visible)
        {
            return;
        }

        var canResizeWindow = !_fullscreen && !_miniPlayer && WindowState == FormWindowState.Normal;
        if (!visible && !_split.Panel2Collapsed)
        {
            _savedSideWidth = Math.Clamp(_split.Width - _split.SplitterDistance, 180, 800);
        }
        var panelTotal = _savedSideWidth + _split.SplitterWidth;
        _showChatPanel = visible;

        if (canResizeWindow)
        {
            var workArea = Screen.FromControl(this).WorkingArea;
            if (visible)
            {
                var (left, top, width, height) = PlayerControlMath.ComputeToggledSidePanelOuterRect(
                    Left, Top, Width, Height,
                    +panelTotal,
                    MinimumSize.Width,
                    workArea.Left, workArea.Top, workArea.Right, workArea.Bottom);
                Bounds = new Rectangle(left, top, width, height);
                _split.Panel2Collapsed = false;
                var min1 = Math.Max(120, _split.Panel1MinSize);
                var min2 = Math.Max(120, _split.Panel2MinSize);
                if (_split.Width > min1 + min2 + _split.SplitterWidth)
                {
                    _split.SplitterDistance = Math.Clamp(_split.Width - _savedSideWidth, min1, _split.Width - min2 - _split.SplitterWidth);
                }
            }
            else
            {
                _split.Panel2Collapsed = true;
                var (left, top, width, height) = PlayerControlMath.ComputeToggledSidePanelOuterRect(
                    Left, Top, Width, Height,
                    -panelTotal,
                    MinimumSize.Width,
                    workArea.Left, workArea.Top, workArea.Right, workArea.Bottom);
                Bounds = new Rectangle(left, top, width, height);
            }
            _prevBounds = Bounds;
        }
        else
        {
            _split.Panel2Collapsed = !visible || _fullscreen || _miniPlayer;
            if (visible && !_fullscreen && !_miniPlayer)
            {
                var desired = Math.Clamp(_split.Width - _savedSideWidth, 120, Math.Max(120, _split.Width - 120));
                _split.SplitterDistance = desired;
            }
        }

        if (showOsd)
        {
            _mpvPlayer?.ShowOsdText(visible ? "チャット表示: ON" : "チャット表示: OFF", 1200);
        }
        NotifySettingsChanged();
    }

    private void SetBorderless(bool enabled, bool showOsd = false)
    {
        if (_fullscreen)
        {
            return;
        }
        _borderless = enabled;
        FormBorderStyle = enabled ? FormBorderStyle.None : FormBorderStyle.Sizable;
        UpdateHoverOverlayVisibility();
        if (showOsd)
        {
            _mpvPlayer?.ShowOsdText(enabled ? "枠なし表示: ON" : "枠なし表示: OFF", 1200);
        }
        NotifySettingsChanged();
    }

    private void ToggleMiniPlayer()
    {
        if (_fullscreen)
        {
            ToggleFullscreen();
        }
        _miniPlayer = !_miniPlayer;
        if (_miniPlayer)
        {
            var wasMaximized = WindowState == FormWindowState.Maximized;
            _prevWindowState = wasMaximized ? FormWindowState.Maximized : FormWindowState.Normal;
            if (wasMaximized)
            {
                WindowState = FormWindowState.Normal;
            }
            else if (WindowState == FormWindowState.Normal && Bounds.Width >= NormalMinFormWidth && Bounds.Height >= NormalMinFormHeight)
            {
                _prevBounds = Bounds;
            }
            _preMiniTopMost = TopMost;
            _prevBorderStyle = FormBorderStyle;

            var workArea = Screen.FromControl(this).WorkingArea;
            var savedVisible = false;
            if (_miniBounds is { } saved)
            {
                var probe = new Point(saved.X + 40, saved.Y + 40);
                savedVisible = Screen.AllScreens.Any(s => s.WorkingArea.Contains(probe));
            }
            var (left, top, width, height) = PlayerControlMath.ComputeMiniPlayerBounds(
                _miniBounds?.X,
                _miniBounds?.Y,
                _miniBounds?.Width ?? PlayerControlMath.DefaultMiniPlayerWidth,
                _miniBounds?.Height ?? PlayerControlMath.DefaultMiniPlayerHeight,
                workArea.Left,
                workArea.Top,
                workArea.Right,
                workArea.Bottom,
                savedVisible);

            MinimumSize = new Size(PlayerControlMath.MinMiniPlayerWidth, PlayerControlMath.MinMiniPlayerHeight);
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            _statusBar.Visible = false;
            _split.Panel2Collapsed = true;
            Bounds = new Rectangle(left, top, width, height);
            _mpvPlayer?.ShowOsdText("ミニプレイヤー: ON (P で通常表示)", 1500);
        }
        else
        {
            _miniBounds = WindowBoundsHelper.FromRectangle(Bounds, maximized: false);
            MinimumSize = new Size(NormalMinFormWidth, NormalMinFormHeight);
            TopMost = _preMiniTopMost;
            FormBorderStyle = _borderless ? FormBorderStyle.None : _prevBorderStyle;
            _statusBar.Visible = true;
            _split.Panel2Collapsed = !_showChatPanel;
            if (_prevBounds.Width >= NormalMinFormWidth && _prevBounds.Height >= NormalMinFormHeight)
            {
                Bounds = _prevBounds;
            }
            if (_prevWindowState == FormWindowState.Maximized)
            {
                WindowState = FormWindowState.Maximized;
            }
            _mpvPlayer?.ShowOsdText("ミニプレイヤー: OFF", 1200);
            NotifySettingsChanged();
        }
        UpdateHoverOverlayVisibility();
    }

    private void ToggleFullscreen()
    {
        _fullscreen = !_fullscreen;
        if (_fullscreen)
        {
            _prevWindowState = WindowState;
            _prevBorderStyle = FormBorderStyle;
            _prevBounds = Bounds;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            _statusBar.Visible = false;
            _split.Panel2Collapsed = true;
        }
        else
        {
            WindowState = _prevWindowState;
            FormBorderStyle = _borderless ? FormBorderStyle.None : _prevBorderStyle;
            if (_prevWindowState == FormWindowState.Normal && _prevBounds.Width >= 200)
            {
                Bounds = _prevBounds;
            }
            _statusBar.Visible = !_miniPlayer;
            _split.Panel2Collapsed = !_showChatPanel || _miniPlayer;
        }
        UpdateHoverOverlayVisibility();
    }

    private void PositionHoverOverlay()
    {
        _hoverOverlay.Location = new Point(Math.Max(4, _videoPanel.Width - _hoverOverlay.Width - 6), 6);
    }

    private void UpdateHoverOverlayVisibility()
    {
        var show = (_borderless || _miniPlayer) && !_fullscreen &&
                   _videoPanel.ClientRectangle.Contains(_videoPanel.PointToClient(Cursor.Position));
        _hoverOverlay.Visible = show;
        if (show)
        {
            PositionHoverOverlay();
            _hoverOverlay.BringToFront();
        }
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip
        {
            BackColor = ClosedTheme.BarPanel,
            ForeColor = ClosedTheme.Body,
            Renderer = ClosedTheme.CreateMenuRenderer(),
        };

        _miPause = new ToolStripMenuItem("一時停止 (Space)");
        _miPause.Click += (_, _) => TogglePause();

        var miSpeed = new ToolStripMenuItem("再生速度");
        foreach (var preset in PlayerControlMath.SpeedPresets)
        {
            var captured = preset;
            var label = preset switch
            {
                1.0 => "1.0x（標準）",
                1.25 => "1.25x（追いつき）",
                _ => PlayerControlMath.FormatSpeedLabel(preset),
            };
            var item = new ToolStripMenuItem(label);
            item.Click += (_, _) => SetPlaybackSpeed(captured);
            _speedMenuItems.Add((captured, item));
            miSpeed.DropDownItems.Add(item);
        }
        miSpeed.DropDownItems.Add(new ToolStripSeparator());
        AddChoice(miSpeed, "1.0x にリセット (Backspace)", () => SetPlaybackSpeed(1.0));

        var miReload = new ToolStripMenuItem("再読込 (R)");
        miReload.Click += (_, _) => ReloadStream();

        var miScale = new ToolStripMenuItem("倍率");
        foreach (var percent in PlayerControlMath.ScalePresets)
        {
            var captured = percent;
            var item = new ToolStripMenuItem($"{percent}%");
            item.Click += (_, _) => ApplyVideoScale(captured, showOsd: true, markUserResized: true);
            _scaleMenuItems.Add((captured, item));
            miScale.DropDownItems.Add(item);
        }
        miScale.DropDownItems.Add(new ToolStripSeparator());
        _miAutoResize100 = new ToolStripMenuItem("起動時に 100% で開く");
        _miAutoResize100.Click += (_, _) =>
        {
            _autoResizeTo100PercentOnStart = !_autoResizeTo100PercentOnStart;
            _mpvPlayer?.ShowOsdText(
                _autoResizeTo100PercentOnStart ? "起動時に 100% で開く: ON" : "起動時に 100% で開く: OFF",
                1400);
            NotifySettingsChanged();
        };
        miScale.DropDownItems.Add(_miAutoResize100);

        var miSize = new ToolStripMenuItem("サイズ");
        foreach (var (presetW, presetH) in PlayerControlMath.FixedSizePresets)
        {
            var cw = presetW;
            var ch = presetH;
            AddChoice(miSize, $"{cw} × {ch}", () =>
            {
                ResizeVideoArea(cw, ch, markUserResized: true);
                _mpvPlayer?.ShowOsdText($"ウィンドウサイズ: {cw}×{ch}", 1200);
            });
        }

        _miChat = new ToolStripMenuItem("チャットを横に常に表示 (C)");
        _miChat.Click += (_, _) => SetChatPanelVisible(!_showChatPanel, showOsd: true);

        _miOsd = new ToolStripMenuItem("コメント OSD 表示");
        _miOsd.Click += (_, _) =>
        {
            _chatOsdEnabled = !_chatOsdEnabled;
            _mpvPlayer?.ShowOsdText(_chatOsdEnabled ? "コメント OSD: ON" : "コメント OSD: OFF", 1200);
            NotifySettingsChanged();
        };

        _miTop = new ToolStripMenuItem("最前面に表示 (T)");
        _miTop.Click += (_, _) => ToggleAlwaysOnTop();

        _miBorderless = new ToolStripMenuItem("枠なしモード (B)");
        _miBorderless.Click += (_, _) => SetBorderless(!_borderless, showOsd: true);

        _miMini = new ToolStripMenuItem("ミニプレイヤー (P)");
        _miMini.Click += (_, _) => ToggleMiniPlayer();

        _miFull = new ToolStripMenuItem("フルスクリーン (F / F11)");
        _miFull.Click += (_, _) => ToggleFullscreen();

        var miHwdec = new ToolStripMenuItem("ハードウェアデコード");
        AddHwdecChoice(miHwdec, "D3D11VA（推奨）", LibMpvHwdecMode.D3d11va);
        AddHwdecChoice(miHwdec, "自動（auto-safe）", LibMpvHwdecMode.AutoSafe);
        AddHwdecChoice(miHwdec, "自動（auto-copy）", LibMpvHwdecMode.AutoCopy);
        AddHwdecChoice(miHwdec, "オフ（ソフトウェア）", LibMpvHwdecMode.Software);

        var miAspect = new ToolStripMenuItem("画面比率 / ズーム / クロップ");
        foreach (var ratio in PlayerControlMath.AspectRatioOptions)
        {
            var captured = ratio;
            var item = new ToolStripMenuItem(PlayerControlMath.FormatAspectRatioLabel(ratio));
            item.Click += (_, _) => SetAspect(captured, showOsd: true);
            _aspectMenuItems.Add((captured, item));
            miAspect.DropDownItems.Add(item);
        }
        miAspect.DropDownItems.Add(new ToolStripSeparator());
        AddChoice(miAspect, "次の比率へ切替 (G)", CycleAspectRatio);
        _miCrop = new ToolStripMenuItem("黒帯クロップ (K)");
        _miCrop.Click += (_, _) => ToggleCropBlackBars();
        miAspect.DropDownItems.Add(_miCrop);
        miAspect.DropDownItems.Add(new ToolStripSeparator());
        _miZoomMenu = new ToolStripMenuItem("映像ズーム");
        AddChoice(_miZoomMenu, "拡大 (Z)", () => AdjustVideoZoom(PlayerControlMath.ZoomStep));
        AddChoice(_miZoomMenu, "縮小 (Shift+Z)", () => AdjustVideoZoom(-PlayerControlMath.ZoomStep));
        AddChoice(_miZoomMenu, "リセット (0)", ResetVideoTransform);
        miAspect.DropDownItems.Add(_miZoomMenu);

        var miVolume = new ToolStripMenuItem("音量・音声");
        AddChoice(miVolume, "音量を上げる +5% (↑)", () => AdjustVolume(5));
        AddChoice(miVolume, "音量を下げる -5% (↓)", () => AdjustVolume(-5));
        _miMute = new ToolStripMenuItem("ミュート (M)");
        _miMute.Click += (_, _) => ToggleMute();
        miVolume.DropDownItems.Add(_miMute);
        miVolume.DropDownItems.Add(new ToolStripSeparator());

        var miLoud = new ToolStripMenuItem("音量自動調整 (N)");
        AddLoudnessChoice(miLoud, "オフ", LibMpvLoudnessMode.Off);
        AddLoudnessChoice(miLoud, "標準", LibMpvLoudnessMode.Standard);
        AddLoudnessChoice(miLoud, "強め", LibMpvLoudnessMode.Strong);
        miVolume.DropDownItems.Add(miLoud);

        _miAudioDelayMenu = new ToolStripMenuItem("音声遅延");
        AddChoice(_miAudioDelayMenu, "遅らせる +50ms (A)", () => AdjustAudioDelay(PlayerControlMath.AudioDelayStepSeconds));
        AddChoice(_miAudioDelayMenu, "早める -50ms (Shift+A)", () => AdjustAudioDelay(-PlayerControlMath.AudioDelayStepSeconds));
        AddChoice(_miAudioDelayMenu, "リセット (0ms)", () => SetAudioDelay(0.0));
        miVolume.DropDownItems.Add(_miAudioDelayMenu);

        var miShot = new ToolStripMenuItem("スナップショット");
        AddChoice(miShot, "ファイルへ保存 (S)", SaveScreenshot);
        AddChoice(miShot, "クリップボードへコピー (Shift+S)", CopyScreenshotToClipboard);

        var miGesture = new ToolStripMenuItem("マウスジェスチャー");
        _miGesturesEnabled = new ToolStripMenuItem("右ドラッグ ジェスチャーを有効化");
        _miGesturesEnabled.Click += (_, _) =>
        {
            _mouseGesturesEnabled = !_mouseGesturesEnabled;
            _mpvPlayer?.ShowOsdText(_mouseGesturesEnabled ? "マウスジェスチャー: 有効" : "マウスジェスチャー: 無効", 1500);
            NotifySettingsChanged();
        };
        miGesture.DropDownItems.Add(_miGesturesEnabled);
        miGesture.DropDownItems.Add(new ToolStripSeparator());

        var miRightWheel = new ToolStripMenuItem("右クリック + ホイール");
        foreach (var opt in PlayerMouseGestureCatalog.RightWheelOptions)
        {
            var captured = opt;
            var item = new ToolStripMenuItem(PlayerMouseGestureCatalog.GetRightWheelLabel(opt));
            item.Click += (_, _) =>
            {
                _rightWheelAction = captured;
                _mpvPlayer?.ShowOsdText($"右クリック+ホイール: {PlayerMouseGestureCatalog.GetRightWheelLabel(captured)}", 1500);
                NotifySettingsChanged();
            };
            _rightWheelMenuItems.Add((captured, item));
            miRightWheel.DropDownItems.Add(item);
        }
        miGesture.DropDownItems.Add(miRightWheel);

        var miMiddleClick = new ToolStripMenuItem("ミドルクリック");
        foreach (var opt in PlayerMouseGestureCatalog.MiddleClickOptions)
        {
            var captured = opt;
            var item = new ToolStripMenuItem(PlayerMouseGestureCatalog.GetActionLabel(opt));
            item.Click += (_, _) =>
            {
                _middleClickAction = captured;
                _mpvPlayer?.ShowOsdText($"ミドルクリック: {PlayerMouseGestureCatalog.GetActionLabel(captured)}", 1500);
                NotifySettingsChanged();
            };
            _middleClickMenuItems.Add((captured, item));
            miMiddleClick.DropDownItems.Add(item);
        }
        miGesture.DropDownItems.Add(miMiddleClick);
        miGesture.DropDownItems.Add(new ToolStripSeparator());
        AddChoice(miGesture, "ショートカット / ジェスチャー一覧を表示…", ShowShortcutAndGestureHelpDialog);

        var miCopyUrl = new ToolStripMenuItem("ループバック FLV URL コピー");
        miCopyUrl.Click += (_, _) =>
        {
            if (_flvServer is not null) Clipboard.SetText(_flvServer.StreamUrl);
        };

        var miClose = new ToolStripMenuItem("閉じる");
        miClose.Click += (_, _) => Close();

        menu.Items.AddRange([
            _miPause, miSpeed, miReload, new ToolStripSeparator(),
            miScale, miSize, new ToolStripSeparator(),
            _miChat, _miOsd, new ToolStripSeparator(),
            _miTop, _miBorderless, _miMini, _miFull, new ToolStripSeparator(),
            miHwdec, miAspect, miVolume, miShot, miGesture, new ToolStripSeparator(),
            miCopyUrl, miClose,
        ]);

        menu.Opening += (_, _) => SyncContextMenuState();
        SyncContextMenuState();
        return menu;
    }

    private void SyncContextMenuState()
    {
        if (_miPause is not null)
        {
            _miPause.Text = _paused ? "再生を再開 (Space)" : "一時停止 (Space)";
            _miPause.Checked = _paused;
        }
        foreach (var (speed, item) in _speedMenuItems)
        {
            item.Checked = Math.Abs(_playbackSpeed - speed) < 0.001;
        }
        if (_miAutoResize100 is not null)
        {
            _miAutoResize100.Checked = _autoResizeTo100PercentOnStart;
        }
        foreach (var (percent, item) in _scaleMenuItems)
        {
            if (_nativeVideoWidth > 0 && _nativeVideoHeight > 0)
            {
                var (expectedW, expectedH) = PlayerControlMath.ScaleVideoSize(_nativeVideoWidth, _nativeVideoHeight, percent);
                item.Checked = Math.Abs(_videoPanel.Width - expectedW) <= 2 && Math.Abs(_videoPanel.Height - expectedH) <= 2;
            }
            else
            {
                item.Checked = false;
            }
        }
        if (_miChat is not null) _miChat.Checked = _showChatPanel;
        if (_miOsd is not null) _miOsd.Checked = _chatOsdEnabled;
        if (_miTop is not null) _miTop.Checked = TopMost;
        if (_miBorderless is not null) _miBorderless.Checked = _borderless;
        if (_miMini is not null) _miMini.Checked = _miniPlayer;
        if (_miFull is not null) _miFull.Checked = _fullscreen;
        if (_miCrop is not null) _miCrop.Checked = _cropBlackBars;
        if (_miMute is not null) _miMute.Checked = _muted;
        if (_miGesturesEnabled is not null) _miGesturesEnabled.Checked = _mouseGesturesEnabled;
        if (_miZoomMenu is not null)
        {
            _miZoomMenu.Text = $"映像ズーム ({PlayerControlMath.FormatZoomPercent(_videoZoom)})";
        }
        if (_miAudioDelayMenu is not null)
        {
            _miAudioDelayMenu.Text = $"音声遅延 ({PlayerControlMath.FormatAudioDelayLabel(_audioDelaySeconds)})";
        }
        foreach (var (ratio, item) in _aspectMenuItems)
        {
            item.Checked = string.Equals(_aspectRatio, ratio, StringComparison.Ordinal);
        }
        foreach (var (mode, item) in _loudnessMenuItems)
        {
            item.Checked = mode == _loudnessMode;
        }
        foreach (var (action, item) in _rightWheelMenuItems)
        {
            item.Checked = action == _rightWheelAction;
        }
        foreach (var (action, item) in _middleClickMenuItems)
        {
            item.Checked = action == _middleClickAction;
        }
        UpdateHwdecMenuChecks();
    }

    private void AddLoudnessChoice(ToolStripMenuItem parent, string label, LibMpvLoudnessMode mode)
    {
        var item = new ToolStripMenuItem(label);
        item.Click += (_, _) => SetLoudness(mode);
        _loudnessMenuItems.Add((mode, item));
        parent.DropDownItems.Add(item);
    }

    private void AddHwdecChoice(ToolStripMenuItem parent, string label, LibMpvHwdecMode mode)
    {
        var item = new ToolStripMenuItem(label);
        item.Click += (_, _) => SetHwdec(mode);
        _hwdecMenuItems.Add((mode, item));
        parent.DropDownItems.Add(item);
    }

    private void UpdateHwdecMenuChecks()
    {
        foreach (var (mode, item) in _hwdecMenuItems)
        {
            item.Checked = mode == _hwdecMode;
        }
    }

    private static void AddChoice(ToolStripMenuItem parent, string label, Action action)
    {
        var item = new ToolStripMenuItem(label);
        item.Click += (_, _) => action();
        parent.DropDownItems.Add(item);
    }

    private void SetAspect(string ratio, bool showOsd = false)
    {
        _aspectRatio = PlayerControlMath.NormalizeAspectRatio(ratio);
        _mpvPlayer?.SetAspectRatio(_aspectRatio);
        if (showOsd)
        {
            _mpvPlayer?.ShowOsdText($"画面比率: {PlayerControlMath.FormatAspectRatioLabel(_aspectRatio)}", 1200);
        }
        NotifySettingsChanged();
    }

    private void SetHwdec(LibMpvHwdecMode mode)
    {
        _hwdecMode = mode;
        UpdateHwdecMenuChecks();
        _mpvPlayer?.SetHardwareDecodeMode(mode);
        _mpvPlayer?.ShowOsdText($"HWデコード: {mode}", 1200);
        NotifySettingsChanged();
    }

    private void SetLoudness(LibMpvLoudnessMode mode)
    {
        _loudnessMode = mode;
        _mpvPlayer?.SetLoudnessNormalization(mode);
        var label = mode switch
        {
            LibMpvLoudnessMode.Standard => "標準",
            LibMpvLoudnessMode.Strong => "強め",
            _ => "オフ",
        };
        _mpvPlayer?.ShowOsdText($"音量自動調整: {label}", 1200);
        RefreshStatus();
        NotifySettingsChanged();
    }

    private void ShowShortcutAndGestureHelpDialog()
    {
        using var dialog = new Form
        {
            Text = "ショートカット / マウスジェスチャー一覧",
            Size = new Size(560, 560),
            MinimumSize = new Size(420, 360),
            StartPosition = FormStartPosition.CenterParent,
            BackColor = ClosedTheme.MainBg,
            ForeColor = ClosedTheme.Body,
            FormBorderStyle = FormBorderStyle.Sizable,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
        };
        ClosedTheme.ApplyAppIcon(dialog);
        dialog.Load += (_, _) => ClosedTheme.ApplyDarkTitleBar(dialog.Handle);

        var textBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarPanel,
            ForeColor = ClosedTheme.Body,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9.5f, FontStyle.Regular),
            Text = PlayerMouseGestureCatalog.FormatHelpText(_mouseGesturesEnabled, _rightWheelAction, _middleClickAction),
        };
        textBox.HandleCreated += (_, _) => ClosedTheme.ApplyDarkScrollBars(textBox.Handle);

        var btnClose = new DarkButton
        {
            Text = "閉じる",
            Size = new Size(88, 28),
            FlatStyle = FlatStyle.Flat,
            BackColor = ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            DialogResult = DialogResult.OK,
            Cursor = Cursors.Hand,
        };
        btnClose.FlatAppearance.BorderColor = ClosedTheme.Border;
        btnClose.FlatAppearance.MouseOverBackColor = ClosedTheme.Hover;
        btnClose.FlatAppearance.MouseDownBackColor = ClosedTheme.Border;

        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(8),
            BackColor = ClosedTheme.MainBg,
        };
        bottom.Controls.Add(btnClose);

        var wrapper = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10, 10, 10, 0),
            BackColor = ClosedTheme.MainBg,
        };
        wrapper.Controls.Add(textBox);

        dialog.Controls.Add(wrapper);
        dialog.Controls.Add(bottom);
        dialog.AcceptButton = btnClose;
        dialog.CancelButton = btnClose;
        _ = dialog.ShowDialog(this);
    }

    private PopoutPlayerSettings CaptureCurrentSettings()
    {
        var bounds = (_fullscreen || _miniPlayer) && _prevBounds.Width >= MinimumSize.Width && _prevBounds.Height >= MinimumSize.Height
            ? WindowBoundsHelper.FromRectangle(_prevBounds, maximized: _fullscreen && _prevWindowState == FormWindowState.Maximized)
            : WindowBoundsHelper.CaptureBounds(this);
        var sideWidth = (!_fullscreen && !_miniPlayer && !_split.Panel2Collapsed && _split.Width > 0)
            ? Math.Clamp(_split.Width - _split.SplitterDistance, 180, 800)
            : _savedSideWidth;

        return new PopoutPlayerSettings
        {
            Bounds = bounds,
            ChatWidth = sideWidth,
            ShowChatPanel = _showChatPanel,
            ChatOsdEnabled = _chatOsdEnabled,
            TopMost = _miniPlayer ? _preMiniTopMost : TopMost,
            Borderless = _borderless,
            Volume = _volume,
            Muted = _muted,
            HwdecMode = (int)_hwdecMode,
            AspectRatio = _aspectRatio,
            CropBlackBars = _cropBlackBars,
            LoudnessMode = (int)_loudnessMode,
            ShowClock = _showClock,
            MouseGesturesEnabled = _mouseGesturesEnabled,
            RightWheelAction = (int)_rightWheelAction,
            MiddleClickAction = (int)_middleClickAction,
            AutoResizeTo100PercentOnStart = _autoResizeTo100PercentOnStart,
            MiniPlayerBounds = _miniBounds,
        }.Normalize();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmMoving && !_fullscreen && m.LParam != 0 && IsHandleCreated)
        {
            var rect = Marshal.PtrToStructure<NativeRect>(m.LParam);
            var work = Screen.FromHandle(Handle).WorkingArea;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            var (snappedLeft, snappedTop) = PlayerControlMath.SnapToWorkArea(
                rect.Left, rect.Top, width, height,
                work.Left, work.Top, work.Right, work.Bottom);
            rect.Left = snappedLeft;
            rect.Top = snappedTop;
            rect.Right = snappedLeft + width;
            rect.Bottom = snappedTop + height;
            Marshal.StructureToPtr(rect, m.LParam, fDeleteOld: false);
            m.Result = 1;
            return;
        }

        if (m.Msg == WmNcHitTest && (_borderless || _miniPlayer) && !_fullscreen)
        {
            var hit = ClosedTheme.HitTestBorderlessEdge(Bounds, Cursor.Position);
            if (hit != 0)
            {
                m.Result = hit;
                return;
            }
        }

        base.WndProc(ref m);
    }

    private void NotifySettingsChanged()
    {
        if (_suppressSettingsNotify || _cleaningUp || IsDisposed)
        {
            return;
        }
        try
        {
            _onSettingsChanged?.Invoke(CaptureCurrentSettings());
        }
        catch { }
    }

    private void SaveScreenshot()
    {
        if (_mpvPlayer is null)
        {
            return;
        }
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "closed",
            "Screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"closed_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
        _mpvPlayer.CaptureScreenshotToFile(path);
        _mpvPlayer.ShowOsdText($"保存しました: {Path.GetFileName(path)}", 2000);
        AppendSystemMessage($"スクリーンショット保存: {path}");
    }

    private void CopyScreenshotToClipboard()
    {
        if (_mpvPlayer is null)
        {
            return;
        }
        var tempPath = Path.Combine(Path.GetTempPath(), $"closed_shot_{Guid.NewGuid():N}.png");
        try
        {
            _mpvPlayer.CaptureScreenshotToFile(tempPath);
            if (!File.Exists(tempPath))
            {
                _mpvPlayer.ShowOsdText("クリップボードへのコピーに失敗しました", 1500);
                return;
            }
            var info = new FileInfo(tempPath);
            if (info.Length <= 0 || info.Length > 64L * 1024 * 1024)
            {
                _mpvPlayer.ShowOsdText("クリップボードへのコピーに失敗しました", 1500);
                return;
            }
            var bytes = File.ReadAllBytes(tempPath);
            using var ms = new MemoryStream(bytes);
            using var loaded = Image.FromStream(ms);
            using var bmp = new Bitmap(loaded);
            Clipboard.SetImage(bmp);
            _mpvPlayer.ShowOsdText("スクリーンショットをクリップボードにコピーしました", 1500);
        }
        catch (Exception ex)
        {
            _mpvPlayer.ShowOsdText("クリップボードへのコピーに失敗しました", 1500);
            AppendSystemMessage($"スクリーンショットコピー失敗: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch { }
        }
    }

    private static void OpenSafeUrl(string? url)
    {
        var normalized = PlayerStatusFormatter.TryNormalizeExternalWebUrl(url);
        if (normalized is null)
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(normalized) { UseShellExecute = true });
        }
        catch { }
    }

    private static Button MakeOverlayButton(string text, string tip, EventHandler onClick)
    {
        var btn = new DarkButton
        {
            Text = text,
            Size = new Size(28, 24),
            FlatStyle = FlatStyle.Flat,
            BackColor = ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            Margin = new Padding(1),
            Cursor = Cursors.Hand,
        };
        btn.FlatAppearance.BorderColor = ClosedTheme.Border;
        btn.FlatAppearance.MouseOverBackColor = ClosedTheme.Hover;
        btn.FlatAppearance.MouseDownBackColor = ClosedTheme.Border;
        btn.Click += onClick;
        _ = tip;
        return btn;
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_cleaningUp)
        {
            return;
        }
        try
        {
            _onSettingsChanged?.Invoke(CaptureCurrentSettings());
        }
        catch { }
        _cleaningUp = true;
        CancelActiveGesture(showOsd: false);
        try { _statusTimer.Stop(); } catch { }
        try { Application.RemoveMessageFilter(this); } catch { }

        try { _mpvPlayer?.Dispose(); } catch { }
        _mpvPlayer = null;
        try { _subscriber?.Dispose(); } catch { }
        _subscriber = null;
        if (_flvServer is not null)
        {
            var flv = _flvServer;
            _flvServer = null;
            try { _ = flv.DisposeAsync().AsTask(); } catch { }
        }
        try { _toolTip.Dispose(); } catch { }
    }
}
