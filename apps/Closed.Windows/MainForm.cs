using System.Diagnostics;
using Closed.Core.Interop;
using Closed.Core.Media;
using Closed.Core.Network;
using Closed.Core.Playback;
using Closed.Core.Settings;
using Closed.Windows.Playback;
using Closed.Windows.Settings;

namespace Closed.Windows;

/// <summary>
/// <c>closed</c> メインコントロールハブ。
/// 視聴・リレーは PeerCast Nova 風の独立ウィンドウ（<see cref="PopoutPlayerForm"/>）として複数起動できる。
/// </summary>
public sealed class MainForm : Form
{
    private readonly CloseRuntime _runtime = new();
    private readonly List<PopoutPlayerForm> _popouts = [];
    private readonly System.Windows.Forms.Timer _statsTimer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 500 };
    private AppSettings _settings;
    private SplitContainer _mainSplit = null!;
    private bool _suppressSave;
    private int _activeTabIndex;

    // 視聴 / リレー ランチャー
    private readonly TextBox _txtTicket = MakeTextBox();
    private readonly ComboBox _cmbViewPrivacy = MakePrivacyCombo();
    private readonly Label _lblViewPrivacyNote = new()
    {
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderMeta,
        Margin = new Padding(4, 0, 4, 4),
    };
    private readonly NumericUpDown _numViewMaxChildren = MakeNumeric(0, 64, 4);
    private readonly TextBox _txtViewRelayUrl = MakeTextBox();
    private readonly Button _btnProbeViewRelay = MakeInlineButton("疎通確認", 72);
    private readonly Label _lblViewRelayStatus = new()
    {
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderMeta,
        Padding = new Padding(4, 0, 4, 2),
        Visible = false,
    };
    private readonly TextBox _txtLibMpvPath = MakeTextBox();
    private readonly Button _btnInstallMpv = MakeInlineButton("公式 libmpv 導入", 116);
    private readonly Label _lblMpvStatus = new()
    {
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderMeta,
        Padding = new Padding(4, 2, 4, 2),
        Visible = false,
    };
    private CancellationTokenSource? _mpvProvisionCts;
    private readonly ComboBox _cmbHwdec = MakeHwdecCombo();
    private readonly TextBox _txtDefaultName = MakeTextBox("Guest");
    private readonly Button _btnPopout = MakeButton("接続してポップアウト再生", true);
    private readonly Label _lblViewCount = MakeStatusLabel("起動中のプレイヤー: 0");

    // 配信 (OBS) 用
    private readonly TextBox _txtPubTitle = MakeTextBox("closed テスト配信");
    private readonly ComboBox _cmbPubPrivacy = MakePrivacyCombo();
    private readonly Label _lblPubPrivacyNote = new()
    {
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderMeta,
        Margin = new Padding(4, 0, 4, 4),
    };
    private readonly NumericUpDown _numPubMaxChildren = MakeNumeric(1, 64, 4);
    private readonly TextBox _txtPubRelayUrl = MakeTextBox();
    private readonly Button _btnProbePubRelay = MakeInlineButton("疎通確認", 72);
    private readonly Label _lblPubRelayStatus = new()
    {
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderMeta,
        Padding = new Padding(4, 0, 4, 2),
        Visible = false,
    };
    private readonly NumericUpDown _numRtmpPort = MakeNumeric(1024, 65535, 1935);
    private readonly TextBox _txtStreamKey = MakeTextBox();
    private readonly TextBox _txtObsUrl = MakeReadOnlyTextBox();
    private readonly TextBox _txtShareTicket = MakeReadOnlyTextBox();
    private readonly Button _btnStartPub = MakeButton("配信開始", true);
    private readonly Button _btnStopPub = MakeButton("配信停止", false);
    private readonly Button _btnWatchSelf = MakeButton("自局をポップアウトで視聴", false);
    private readonly Label _lblPubStatus = MakeStatusLabel("停止中");
    private readonly TextBox _txtPubLog = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BackColor = ClosedTheme.ChatBg,
        ForeColor = ClosedTheme.Body,
        BorderStyle = BorderStyle.FixedSingle,
    };

    // 配信者向けチャット（右クリックモデレーション対応オーナードロー ListBox）
    private const int MaxChatItems = 500;
    private sealed record ChatLogEntry(DateTime Time, CloseChatMessage? Message, string? SystemText);
    private readonly List<ChatLogEntry> _chatEntries = [];
    private readonly ListBox _lstChatLog = new()
    {
        Dock = DockStyle.Fill,
        BackColor = ClosedTheme.ChatBg,
        ForeColor = ClosedTheme.Body,
        BorderStyle = BorderStyle.FixedSingle,
        DrawMode = DrawMode.OwnerDrawVariable,
        IntegralHeight = false,
    };
    private readonly ContextMenuStrip _chatMenu = new()
    {
        BackColor = ClosedTheme.BarPanel,
        ForeColor = ClosedTheme.Body,
        Renderer = ClosedTheme.CreateMenuRenderer(),
    };
    private readonly TextBox _txtPubChatName = MakeTextBox("配信者");
    private readonly TextBox _txtChatInput = MakeTextBox();
    private readonly Button _btnSendChat = MakeButton("送信", true);

    private ClosePublisher? _publisher;
    private ObsRtmpIngestServer? _rtmpServer;
    private TimeSpan _lastCpuTime = Process.GetCurrentProcess().TotalProcessorTime;
    private DateTime _lastCpuAt = DateTime.UtcNow;
    private double _lastCpuPct;

    public MainForm()
    {
        _settings = AppSettingsStore.Load();
        _suppressSave = true;

        Text = "Closed";
        ClosedTheme.ApplyAppIcon(this);
        Size = new Size(1040, 620);
        MinimumSize = new Size(760, 500);
        BackColor = ClosedTheme.MainBg;
        ForeColor = ClosedTheme.Body;

        _ = WindowBoundsHelper.TryApplyBounds(this, _settings.MainBounds, MinimumSize.Width, MinimumSize.Height);

        // 視聴 / リレー設定の復元
        _txtTicket.Text = _settings.LastTicketUri;
        _cmbViewPrivacy.SelectedIndex = Math.Clamp(_settings.ViewPrivacyIndex, 0, _cmbViewPrivacy.Items.Count - 1);
        _numViewMaxChildren.Value = Math.Clamp(_settings.ViewMaxChildren, (int)_numViewMaxChildren.Minimum, (int)_numViewMaxChildren.Maximum);
        _txtViewRelayUrl.Text = _settings.ViewRelayUrl;
        _cmbHwdec.SelectedIndex = Math.Clamp(_settings.ViewHwdecMode, 0, _cmbHwdec.Items.Count - 1);
        _txtDefaultName.Text = _settings.DefaultChatName;
        var savedMpv = _settings.LibMpvPath;
        _txtLibMpvPath.Text = !string.IsNullOrWhiteSpace(savedMpv) && LibMpvLocator.IsSafeLibraryPath(savedMpv) && File.Exists(savedMpv)
            ? savedMpv
            : (LibMpvLocator.TryFindAvailableLibraryPath() ?? string.Empty);

        // 配信 (OBS) 設定の復元（ストリームキーは DPAPI 復号、なければ新規生成）
        _txtPubTitle.Text = _settings.PublishTitle;
        _cmbPubPrivacy.SelectedIndex = Math.Clamp(_settings.PublishPrivacyIndex, 0, _cmbPubPrivacy.Items.Count - 1);
        _numPubMaxChildren.Value = Math.Clamp(_settings.PublishMaxChildren, (int)_numPubMaxChildren.Minimum, (int)_numPubMaxChildren.Maximum);
        _numRtmpPort.Value = Math.Clamp(_settings.RtmpPort, (int)_numRtmpPort.Minimum, (int)_numRtmpPort.Maximum);
        _txtPubRelayUrl.Text = _settings.PublishRelayUrl;
        _txtPubChatName.Text = _settings.PublishChatName;
        _txtStreamKey.Text = WindowsSecretProtector.TryUnprotectFromBase64(_settings.ProtectedStreamKey)
            ?? ObsRtmpIngestServer.GenerateStreamKey();
        _txtStreamKey.UseSystemPasswordChar = true;
        _btnStopPub.Enabled = false;
        _btnWatchSelf.Enabled = false;

        var split = new DarkSplitContainer
        {
            Dock = DockStyle.Fill,
            FixedPanel = FixedPanel.Panel2,
            SplitterBackground = ClosedTheme.MainBg,
            IdleLineColor = ClosedTheme.Border,
            ActiveLineColor = ClosedTheme.Accent,
            BackColor = ClosedTheme.MainBg,
        };
        _mainSplit = split;
        Load += (_, _) =>
        {
            ClosedTheme.ApplyDarkTitleBar(Handle);
            ClosedTheme.ApplyDarkScrollBars(_txtPubLog.Handle);
            ClosedTheme.ApplyDarkScrollBars(_lstChatLog.Handle);
            ClosedTheme.ApplyDarkNumericUpDown(_numViewMaxChildren);
            ClosedTheme.ApplyDarkNumericUpDown(_numPubMaxChildren);
            ClosedTheme.ApplyDarkNumericUpDown(_numRtmpPort);
            var min1 = Math.Min(460, Math.Max(120, split.Width / 2));
            var min2 = Math.Min(230, Math.Max(120, split.Width / 4));
            if (split.Width > min1 + min2 + split.SplitterWidth)
            {
                split.Panel1MinSize = min1;
                split.Panel2MinSize = min2;
                split.SplitterDistance = Math.Clamp(split.Width - _settings.MainChatWidth, min1, split.Width - min2 - split.SplitterWidth);
            }
            _suppressSave = false;
        };

        var viewPanel = BuildViewPanel();
        var publishPanel = BuildPublishPanel();
        var navShell = BuildTabbedShell(viewPanel, publishPanel);
        split.Panel1.BackColor = ClosedTheme.MainBg;
        split.Panel1.Controls.Add(navShell);
        split.Panel2.BackColor = ClosedTheme.MainBg;
        split.Panel2.Controls.Add(BuildChatPanel());
        Controls.Add(split);

        WireEvents();
        UpdatePrivacyNotes();
        _saveTimer.Tick += (_, _) => SaveSettingsNow();
        _statsTimer.Tick += (_, _) => RefreshStats();
        _statsTimer.Start();
    }

    private Control BuildTabbedShell(Panel viewPanel, Panel publishPanel)
    {
        var shell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 2,
            ColumnCount = 1,
            Margin = Padding.Empty,
            BackColor = ClosedTheme.MainBg,
        };
        shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarPanel,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        var headerBottomLine = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 1,
            BackColor = ClosedTheme.Border,
        };
        var tabRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = ClosedTheme.BarPanel,
            Margin = Padding.Empty,
            Padding = new Padding(10, 0, 10, 0),
        };

        var (viewTab, viewBtn, viewBar) = CreateNavTab("視聴 / リレー");
        var (pubTab, pubBtn, pubBar) = CreateNavTab("配信 (OBS)");

        void SelectTab(bool showView)
        {
            _activeTabIndex = showView ? 0 : 1;
            viewPanel.Visible = showView;
            publishPanel.Visible = !showView;
            (showView ? viewPanel : publishPanel).BringToFront();
            SetTabActive(viewBtn, viewBar, showView);
            SetTabActive(pubBtn, pubBar, !showView);
            ScheduleSave();
        }

        viewBtn.Click += (_, _) => SelectTab(true);
        pubBtn.Click += (_, _) => SelectTab(false);

        tabRow.Controls.Add(viewTab);
        tabRow.Controls.Add(pubTab);
        header.Controls.Add(tabRow);
        header.Controls.Add(headerBottomLine);

        var contentHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.MainBg,
            Margin = Padding.Empty,
        };
        viewPanel.Dock = DockStyle.Fill;
        publishPanel.Dock = DockStyle.Fill;
        contentHost.Controls.Add(viewPanel);
        contentHost.Controls.Add(publishPanel);

        shell.Controls.Add(header, 0, 0);
        shell.Controls.Add(contentHost, 0, 1);

        SelectTab(_settings.ActiveTab != 1);
        return shell;
    }

    private (Panel Container, Button Button, Panel Indicator) CreateNavTab(string title)
    {
        var container = new Panel
        {
            Height = 37,
            Width = 128,
            BackColor = ClosedTheme.BarPanel,
            Margin = new Padding(0, 0, 4, 0),
        };
        var indicator = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 2,
            BackColor = Color.Transparent,
        };
        var btn = new Button
        {
            Text = title,
            Dock = DockStyle.Fill,
            FlatStyle = FlatStyle.Flat,
            BackColor = ClosedTheme.BarPanel,
            ForeColor = ClosedTheme.HeaderMeta,
            Cursor = Cursors.Hand,
            TextAlign = ContentAlignment.MiddleCenter,
            Margin = Padding.Empty,
        };
        btn.FlatAppearance.BorderSize = 0;
        btn.FlatAppearance.MouseOverBackColor = ClosedTheme.BarInput;
        btn.FlatAppearance.MouseDownBackColor = ClosedTheme.Hover;
        container.Controls.Add(btn);
        container.Controls.Add(indicator);
        return (container, btn, indicator);
    }

    private void SetTabActive(Button btn, Panel indicator, bool active)
    {
        btn.ForeColor = active ? ClosedTheme.Body : ClosedTheme.HeaderMeta;
        btn.Font = new Font(Font, active ? FontStyle.Bold : FontStyle.Regular);
        indicator.BackColor = active ? ClosedTheme.Accent : Color.Transparent;
    }

    private Panel BuildViewPanel()
    {
        var page = new Panel { BackColor = ClosedTheme.MainBg, ForeColor = ClosedTheme.Body, Padding = new Padding(14) };
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            BackColor = ClosedTheme.MainBg,
            Margin = Padding.Empty,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var form = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty,
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        void AddRow(int row, string label, Control ctrl, Control? extra = null)
        {
            form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            form.Controls.Add(MakeFieldLabel(label), 0, row);
            form.Controls.Add(ctrl, 1, row);
            if (extra is not null)
            {
                form.Controls.Add(extra, 2, row);
            }
            else
            {
                form.SetColumnSpan(ctrl, 2);
            }
        }

        _txtTicket.PlaceholderText = "close://v1/...";
        AddRow(0, "招待チケット:", _txtTicket);

        var opts = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(4, 2, 0, 2),
        };
        opts.Controls.Add(MakeOptionGroup(_cmbViewPrivacy));
        opts.Controls.Add(MakeOptionGroup(MakeGroupLabel("最大子数:"), _numViewMaxChildren));
        opts.Controls.Add(MakeOptionGroup(MakeGroupLabel("HWデコード:"), _cmbHwdec));
        AddRow(1, "接続・再生:", opts);

        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(_lblViewPrivacyNote, 1, 2);
        form.SetColumnSpan(_lblViewPrivacyNote, 2);

        _txtViewRelayUrl.PlaceholderText = "https://relay.example.com（空欄時は公開リレー）";
        _btnProbeViewRelay.Click += async (_, _) => await ProbeRelayAsync(_txtViewRelayUrl, _btnProbeViewRelay, _lblViewRelayStatus, logToPublisher: false);
        AddRow(3, "リレーURL(任意):", _txtViewRelayUrl, _btnProbeViewRelay);

        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(_lblViewRelayStatus, 1, 4);
        form.SetColumnSpan(_lblViewRelayStatus, 2);

        AddRow(5, "チャット表示名:", _txtDefaultName);

        var btnBrowse = MakeInlineButton("参照...", 58);
        btnBrowse.Click += (_, _) => BrowseLibMpv();
        _btnInstallMpv.Click += async (_, _) => await ProvisionLibMpvAsync();
        var mpvActions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        mpvActions.Controls.Add(btnBrowse);
        mpvActions.Controls.Add(_btnInstallMpv);
        AddRow(6, "libmpv-2.dll:", _txtLibMpvPath, mpvActions);

        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(_lblMpvStatus, 1, 7);
        form.SetColumnSpan(_lblMpvStatus, 2);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(0, 12, 0, 8),
            Margin = Padding.Empty,
        };
        actions.Controls.Add(_btnPopout);
        actions.Controls.Add(_lblViewCount);

        var hint = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ForeColor = ClosedTheme.HeaderMeta,
            Margin = new Padding(4, 10, 4, 8),
            Text = "使い方:\n"
                + "• 「接続してポップアウト再生」で PeerCast Nova 風の別ウィンドウが開きます（複数窓同時視聴 OK）。\n"
                + "• 右側サイドパネルが close ネイティブチャットになり、右クリックから枠なし / ミニプレイヤー / コメント OSD / HW デコード / 音量自動調整を切り替えられます。\n"
                + "• 映像上でホイール音量・ダブルクリック全画面・中クリック・右ドラッグジェスチャーが使え、F / Space / R / B / P / C / S 等のショートカット一覧は右クリックメニューから確認できます。",
        };

        void UpdateHintWidth()
        {
            var maxW = Math.Max(160, root.ClientSize.Width - 12);
            hint.MaximumSize = new Size(maxW, 0);
            var fieldNoteW = Math.Max(140, root.ClientSize.Width - 130);
            _lblViewPrivacyNote.MaximumSize = new Size(fieldNoteW, 0);
            _lblViewRelayStatus.MaximumSize = new Size(fieldNoteW, 0);
        }
        root.SizeChanged += (_, _) => UpdateHintWidth();
        page.SizeChanged += (_, _) => UpdateHintWidth();

        root.Controls.Add(form, 0, 0);
        root.Controls.Add(actions, 0, 1);
        root.Controls.Add(hint, 0, 2);
        page.Controls.Add(root);
        return page;
    }

    private Panel BuildPublishPanel()
    {
        var page = new Panel { BackColor = ClosedTheme.MainBg, ForeColor = ClosedTheme.Body, Padding = new Padding(14) };
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Margin = Padding.Empty };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var form = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty,
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        void AddRow(int row, string label, Control ctrl, Control? extra = null)
        {
            form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            form.Controls.Add(MakeFieldLabel(label), 0, row);
            form.Controls.Add(ctrl, 1, row);
            if (extra is not null)
            {
                form.Controls.Add(extra, 2, row);
            }
            else
            {
                form.SetColumnSpan(ctrl, 2);
            }
        }

        AddRow(0, "配信タイトル:", _txtPubTitle);
        var pubOpts = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(4, 2, 0, 2),
        };
        pubOpts.Controls.Add(MakeOptionGroup(_cmbPubPrivacy));
        pubOpts.Controls.Add(MakeOptionGroup(MakeGroupLabel("最大子数:"), _numPubMaxChildren));
        pubOpts.Controls.Add(MakeOptionGroup(MakeGroupLabel("RTMP ポート:"), _numRtmpPort));
        AddRow(1, "接続設定:", pubOpts);

        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(_lblPubPrivacyNote, 1, 2);
        form.SetColumnSpan(_lblPubPrivacyNote, 2);

        _txtPubRelayUrl.PlaceholderText = "https://relay.example.com（空欄時は公開リレー）";
        _btnProbePubRelay.Click += async (_, _) => await ProbeRelayAsync(_txtPubRelayUrl, _btnProbePubRelay, _lblPubRelayStatus, logToPublisher: true);
        AddRow(3, "リレーURL(任意):", _txtPubRelayUrl, _btnProbePubRelay);

        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(_lblPubRelayStatus, 1, 4);
        form.SetColumnSpan(_lblPubRelayStatus, 2);

        var btnCopyObs = MakeInlineButton("コピー", 58);
        btnCopyObs.Click += (_, _) => CopyText(_txtObsUrl.Text);
        AddRow(5, "OBS サーバー:", _txtObsUrl, btnCopyObs);

        var btnToggleKey = MakeInlineButton("表示", 58);
        btnToggleKey.Click += (_, _) =>
        {
            _txtStreamKey.UseSystemPasswordChar = !_txtStreamKey.UseSystemPasswordChar;
            btnToggleKey.Text = _txtStreamKey.UseSystemPasswordChar ? "表示" : "隠す";
        };
        var btnCopyKey = MakeInlineButton("コピー", 58);
        btnCopyKey.Click += (_, _) => CopyText(_txtStreamKey.Text);
        var keyActions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        keyActions.Controls.Add(btnToggleKey);
        keyActions.Controls.Add(btnCopyKey);
        AddRow(6, "ストリームキー:", _txtStreamKey, keyActions);

        var btnCopyTicket = MakeInlineButton("コピー", 58);
        btnCopyTicket.Click += (_, _) => CopyText(_txtShareTicket.Text);
        AddRow(7, "招待チケット:", _txtShareTicket, btnCopyTicket);

        void UpdatePubNoteWidth()
        {
            var fieldNoteW = Math.Max(140, root.ClientSize.Width - 130);
            _lblPubPrivacyNote.MaximumSize = new Size(fieldNoteW, 0);
            _lblPubRelayStatus.MaximumSize = new Size(fieldNoteW, 0);
        }
        root.SizeChanged += (_, _) => UpdatePubNoteWidth();
        page.SizeChanged += (_, _) => UpdatePubNoteWidth();

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(0, 8, 0, 8),
            Margin = Padding.Empty,
        };
        actions.Controls.Add(_btnStartPub);
        actions.Controls.Add(_btnStopPub);
        actions.Controls.Add(_btnWatchSelf);
        actions.Controls.Add(_lblPubStatus);

        root.Controls.Add(form, 0, 0);
        root.Controls.Add(actions, 0, 1);
        root.Controls.Add(_txtPubLog, 0, 2);
        page.Controls.Add(root);
        return page;
    }

    private Control BuildChatPanel()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 3,
            ColumnCount = 1,
            BackColor = ClosedTheme.MainBg,
            Margin = Padding.Empty,
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 左ペインのタブバー（38px）と高さ・下端 1px ボーダーを一直線に揃える
        var headerBar = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarPanel,
            Margin = Padding.Empty,
        };
        var headerBottomLine = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 1,
            BackColor = ClosedTheme.Border,
        };
        var headerInner = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            BackColor = ClosedTheme.BarPanel,
            Margin = Padding.Empty,
            Padding = new Padding(10, 0, 8, 0),
        };
        headerInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        headerInner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var header = new Label
        {
            Text = "配信者チャット",
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = ClosedTheme.HeaderName,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
        };
        var btnModeration = MakeButton("モデレーション", false);
        btnModeration.Padding = new Padding(6, 1, 6, 1);
        btnModeration.Margin = new Padding(4, 5, 0, 5);
        btnModeration.Click += (_, _) => OpenModerationDialog();
        headerInner.Controls.Add(header, 0, 0);
        headerInner.Controls.Add(btnModeration, 1, 0);
        headerBar.Controls.Add(headerInner);
        headerBar.Controls.Add(headerBottomLine);

        var logHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.MainBg,
            Padding = new Padding(10, 10, 10, 8),
            Margin = Padding.Empty,
        };
        ConfigureChatListBox();
        logHost.Controls.Add(_lstChatLog);

        var inputShell = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarPanel,
            Margin = Padding.Empty,
            AutoSize = true,
        };
        var inputTopLine = new Panel
        {
            Dock = DockStyle.Top,
            Height = 1,
            BackColor = ClosedTheme.Border,
        };
        var inputBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 3,
            AutoSize = true,
            BackColor = ClosedTheme.BarPanel,
            Padding = new Padding(8, 8, 8, 8),
            Margin = Padding.Empty,
        };
        inputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82));
        inputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inputBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _txtPubChatName.PlaceholderText = "配信者";
        _txtChatInput.PlaceholderText = "配信者として送信（Enter）";
        inputBar.Controls.Add(_txtPubChatName, 0, 0);
        inputBar.Controls.Add(_txtChatInput, 1, 0);
        inputBar.Controls.Add(_btnSendChat, 2, 0);
        inputShell.Controls.Add(inputBar);
        inputShell.Controls.Add(inputTopLine);

        root.Controls.Add(headerBar, 0, 0);
        root.Controls.Add(logHost, 0, 1);
        root.Controls.Add(inputShell, 0, 2);
        return root;
    }

    private void WireEvents()
    {
        _btnPopout.Click += (_, _) => OpenPopout(_txtTicket.Text.Trim(), _cmbViewPrivacy.SelectedIndex, (int)_numViewMaxChildren.Value, _txtViewRelayUrl.Text);
        _btnStartPub.Click += (_, _) => StartPublishing();
        _btnStopPub.Click += (_, _) => StopPublishing();
        _btnWatchSelf.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_txtShareTicket.Text))
            {
                OpenPopout(_txtShareTicket.Text.Trim(), _cmbPubPrivacy.SelectedIndex, 0, _txtPubRelayUrl.Text);
            }
        };
        _btnSendChat.Click += (_, _) => SendPublisherChat();
        _txtChatInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SendPublisherChat();
            }
        };
        FormClosing += (_, _) => CleanupAll();

        // 設定自動保存（500ms デバウンス）
        _txtTicket.TextChanged += (_, _) => ScheduleSave();
        _cmbViewPrivacy.SelectedIndexChanged += (_, _) =>
        {
            UpdatePrivacyNotes();
            ScheduleSave();
        };
        _numViewMaxChildren.ValueChanged += (_, _) => ScheduleSave();
        _txtViewRelayUrl.TextChanged += (_, _) => ScheduleSave();
        _cmbHwdec.SelectedIndexChanged += (_, _) => ScheduleSave();
        _txtDefaultName.TextChanged += (_, _) => ScheduleSave();
        _txtLibMpvPath.TextChanged += (_, _) => ScheduleSave();

        _txtPubTitle.TextChanged += (_, _) => ScheduleSave();
        _cmbPubPrivacy.SelectedIndexChanged += (_, _) =>
        {
            UpdatePrivacyNotes();
            ScheduleSave();
        };
        _numPubMaxChildren.ValueChanged += (_, _) => ScheduleSave();
        _numRtmpPort.ValueChanged += (_, _) => ScheduleSave();
        _txtPubRelayUrl.TextChanged += (_, _) => ScheduleSave();
        _txtPubChatName.TextChanged += (_, _) => ScheduleSave();
        _txtStreamKey.TextChanged += (_, _) => ScheduleSave();

        ResizeEnd += (_, _) => ScheduleSave();
        LocationChanged += (_, _) => ScheduleSave();
        _mainSplit.SplitterMoved += (_, _) => ScheduleSave();
    }

    private async void OpenPopout(string ticket, int privacyIndex, int maxChildren, string relayUrlText)
    {
        if (string.IsNullOrWhiteSpace(ticket))
        {
            MessageBox.Show(this, "招待チケット URI（close://v1/...）を入力してください。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var mpvPath = LibMpvLocator.TryFindAvailableLibraryPath(_txtLibMpvPath.Text.Trim());
        if (mpvPath is null)
        {
            var ask = MessageBox.Show(
                this,
                $"libmpv-2.dll が見つかりませんでした。\n公式 libmpv (LGPL {LibMpvRuntimeProvisioner.Version}) を今すぐ自動ダウンロードして再生しますか？\n\n（「いいえ」を選ぶと外部プレイヤー用 URL モードで開きます）",
                Text,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (ask == DialogResult.Yes)
            {
                await ProvisionLibMpvAsync();
                if (IsDisposed)
                {
                    return;
                }
            }
        }
        var opts = BuildNodeOptions("viewer", privacyIndex, maxChildren, relayUrlText);
        var hwdec = (LibMpvHwdecMode)Math.Clamp(_cmbHwdec.SelectedIndex, 0, 3);
        var initialPopout = _settings.Popout with { HwdecMode = (int)hwdec };
        var cascadeOffset = (_popouts.Count % 6) * 28;
        var form = new PopoutPlayerForm(
            _runtime,
            opts,
            ticket,
            _txtLibMpvPath.Text.Trim(),
            hwdec,
            _txtDefaultName.Text.Trim(),
            initialSettings: initialPopout,
            onSettingsChanged: updated =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                _settings = _settings with { Popout = updated };
                ScheduleSave();
            },
            cascadeOffset: cascadeOffset);
        form.FormClosed += (_, _) =>
        {
            _popouts.Remove(form);
            _lblViewCount.Text = $"起動中のプレイヤー: {_popouts.Count}";
        };
        _popouts.Add(form);
        _lblViewCount.Text = $"起動中のプレイヤー: {_popouts.Count}";
        form.Show();
    }

    private void BrowseLibMpv()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "libmpv-2.dll を選択",
            Filter = "libmpv DLL (libmpv*.dll)|libmpv*.dll|すべての DLL (*.dll)|*.dll",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _txtLibMpvPath.Text = dlg.FileName;
        }
    }

    private async Task ProvisionLibMpvAsync()
    {
        if (_mpvProvisionCts is not null)
        {
            _mpvProvisionCts.Cancel();
            return;
        }

        using var cts = new CancellationTokenSource();
        _mpvProvisionCts = cts;
        _btnInstallMpv.Text = "キャンセル";
        _lblMpvStatus.Visible = true;
        _lblMpvStatus.ForeColor = ClosedTheme.HeaderMeta;
        _lblMpvStatus.Text = $"公式 libmpv (LGPL {LibMpvRuntimeProvisioner.Version}) の導入を開始します…";

        try
        {
            var provisioner = new LibMpvRuntimeProvisioner();
            var targetDir = LibMpvRuntimeProvisioner.ResolveDefaultRuntimeDirectory();
            var progress = new Progress<LibMpvSetupProgress>(p =>
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    _lblMpvStatus.Text = p.FormatStatus();
                }
            });

            var result = await provisioner.ProvisionAsync(targetDir, progress, cts.Token);
            if (IsDisposed)
            {
                return;
            }

            if (result.Succeeded && !string.IsNullOrWhiteSpace(result.LibraryPath))
            {
                _txtLibMpvPath.Text = result.LibraryPath;
                _lblMpvStatus.ForeColor = ClosedTheme.HeaderName;
                _lblMpvStatus.Text = result.AlreadyPresent
                    ? $"導入済みの libmpv-2.dll を適用しました: {result.LibraryPath}"
                    : $"公式 libmpv ({LibMpvRuntimeProvisioner.Version}) の導入が完了しました。";
                ScheduleSave();
            }
            else
            {
                _lblMpvStatus.ForeColor = ClosedTheme.PublisherBadge;
                _lblMpvStatus.Text = result.ErrorMessage ?? "libmpv の自動導入に失敗しました。";
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                _lblMpvStatus.ForeColor = ClosedTheme.PublisherBadge;
                _lblMpvStatus.Text = $"導入エラー: {ex.Message}";
            }
        }
        finally
        {
            if (_mpvProvisionCts == cts)
            {
                _mpvProvisionCts = null;
            }
            if (!IsDisposed)
            {
                _btnInstallMpv.Text = "公式 libmpv 導入";
            }
        }
    }

    private void StartPublishing()
    {
        StopPublishing();
        try
        {
            var opts = BuildNodeOptions(
                title: string.IsNullOrWhiteSpace(_txtPubTitle.Text) ? "closed-stream" : _txtPubTitle.Text.Trim(),
                privacyIndex: _cmbPubPrivacy.SelectedIndex,
                maxChildren: (int)_numPubMaxChildren.Value,
                relayUrlText: _txtPubRelayUrl.Text);

            var pub = ClosePublisher.Start(_runtime, opts);
            _publisher = pub;
            ApplySavedModerationToPublisher();
            pub.EventReceived += ev =>
            {
                if (ev is CloseNodeEvent.Chat ch)
                {
                    PostToUi(() =>
                    {
                        if (ReferenceEquals(_publisher, pub))
                        {
                            AppendChatEntry(new ChatLogEntry(DateTime.Now, ch.Message, null));
                        }
                    });
                }
            };

            var info = pub.GetInfo();
            _txtShareTicket.Text = info.TicketUri;

            var server = new ObsRtmpIngestServer((int)_numRtmpPort.Value, _txtStreamKey.Text.Trim());
            _rtmpServer = server;
            server.DiagnosticMessage += msg => PostToUi(() => AppendPubLog(msg));
            server.ConfigsUpdated += configs =>
            {
                if (!ReferenceEquals(_publisher, pub) || !ReferenceEquals(_rtmpServer, server))
                {
                    return;
                }
                try
                {
                    pub.SetConfigs(configs);
                    PostToUi(() => AppendPubLog($"コーデック情報更新: {string.Join(", ", configs.Select(c => c.CodecId))}"));
                }
                catch (Exception ex)
                {
                    if (ReferenceEquals(_publisher, pub))
                    {
                        PostToUi(() => AppendPubLog($"コーデック通知エラー: {ex.Message}"));
                    }
                }
            };
            server.FrameReceived += frame =>
            {
                if (!ReferenceEquals(_publisher, pub) || !ReferenceEquals(_rtmpServer, server))
                {
                    return;
                }
                try
                {
                    pub.PushObject(
                        frame.TrackId,
                        frame.Kind,
                        frame.ConfigVersion,
                        frame.IsGroupStart,
                        frame.PtsUs,
                        frame.DtsUs,
                        frame.Flags,
                        frame.TagBody);
                }
                catch (Exception ex)
                {
                    if (ReferenceEquals(_publisher, pub))
                    {
                        PostToUi(() => AppendPubLog($"フレーム送出エラー: {ex.Message}"));
                    }
                }
            };
            server.Start();

            _txtObsUrl.Text = server.ServerUrl;
            _btnStartPub.Enabled = false;
            _btnStopPub.Enabled = true;
            _btnWatchSelf.Enabled = true;
            _lblPubStatus.Text = $"配信待機中 (IP広告={info.AdvertisedIp})";
            var relayText = RelayServerProbe.TryValidateUrl(_txtPubRelayUrl.Text, out var relayUri, out _) && relayUri is not null
                ? $"自前 ({relayUri.Host})"
                : "公開リレー (n0)";
            AppendPubLog($"招待チケット発行完了 (advertised_ip={info.AdvertisedIp}, リレー: {relayText})");
        }
        catch (Exception ex)
        {
            StopPublishing();
            MessageBox.Show(this, $"配信開始に失敗しました: {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void PostToUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }
        try
        {
            BeginInvoke(action);
        }
        catch { }
    }

    private void StopPublishing()
    {
        var rtmp = _rtmpServer;
        _rtmpServer = null;
        var pub = _publisher;
        _publisher = null;
        var wasRunning = rtmp is not null || pub is not null;

        if (rtmp is not null)
        {
            // OBS との TCP 接続およびポート 1935 リスナーを同期的に即時切断する。
            rtmp.Stop();
            _ = Task.Run(async () =>
            {
                try { await rtmp.DisposeAsync().ConfigureAwait(false); } catch { }
            });
        }
        pub?.Dispose();

        _txtObsUrl.Text = string.Empty;
        _btnStartPub.Enabled = true;
        _btnStopPub.Enabled = false;
        _btnWatchSelf.Enabled = false;
        _lblPubStatus.Text = "停止中";
        if (wasRunning && !IsDisposed && IsHandleCreated)
        {
            AppendPubLog("配信を停止しました（OBS 接続を切断しました）。");
        }
    }

    private void SendPublisherChat()
    {
        var text = _txtChatInput.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        if (_publisher is null)
        {
            AppendSystemChat("[SYSTEM] 配信開始後に送信できます。視聴時は各ポップアウト窓のチャット欄をご利用ください。");
            return;
        }
        try
        {
            var name = string.IsNullOrWhiteSpace(_txtPubChatName.Text) ? "配信者" : _txtPubChatName.Text.Trim();
            _publisher.PostChat(name, text);
            _txtChatInput.Clear();
        }
        catch (Exception ex)
        {
            AppendSystemChat($"[ERROR] {ex.Message}");
        }
    }

    private void ConfigureChatListBox()
    {
        _lstChatLog.MeasureItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= _chatEntries.Count)
            {
                return;
            }
            var entry = _chatEntries[e.Index];
            var availW = Math.Max(80, _lstChatLog.ClientSize.Width - 16);
            if (entry.Message is null)
            {
                var s = TextRenderer.MeasureText(entry.SystemText ?? "", _lstChatLog.Font, new Size(availW, int.MaxValue), TextFormatFlags.WordBreak);
                e.ItemHeight = Math.Max(20, s.Height + 6);
            }
            else
            {
                var body = TextRenderer.MeasureText(entry.Message.Text, _lstChatLog.Font, new Size(availW, int.MaxValue), TextFormatFlags.WordBreak);
                e.ItemHeight = Math.Max(34, 18 + body.Height + 8);
            }
        };

        _lstChatLog.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= _chatEntries.Count)
            {
                return;
            }
            var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using var bg = new SolidBrush(selected ? ClosedTheme.Hover : ClosedTheme.ChatBg);
            e.Graphics.FillRectangle(bg, e.Bounds);

            var entry = _chatEntries[e.Index];
            var padX = e.Bounds.Left + 6;
            var maxW = Math.Max(60, e.Bounds.Width - 12);
            if (entry.Message is null)
            {
                TextRenderer.DrawText(
                    e.Graphics,
                    entry.SystemText ?? "",
                    _lstChatLog.Font,
                    new Rectangle(padX, e.Bounds.Top + 3, maxW, e.Bounds.Height - 4),
                    ClosedTheme.HeaderMeta,
                    TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
            }
            else
            {
                var m = entry.Message;
                using var boldFont = new Font(_lstChatLog.Font, FontStyle.Bold);
                string hdrText;
                if (m.IsPublisher)
                {
                    hdrText = $"{entry.Time:HH:mm:ss}  #{m.ChatSeq} [配信者] {m.SenderName}";
                }
                else if (_settings.ShowChatShortPeerId && !string.IsNullOrWhiteSpace(m.Sender))
                {
                    var shortId = m.Sender.Length > 6 ? m.Sender[..6] : m.Sender;
                    hdrText = $"{entry.Time:HH:mm:ss}  #{m.ChatSeq} {m.SenderName} ({shortId})";
                }
                else
                {
                    hdrText = $"{entry.Time:HH:mm:ss}  #{m.ChatSeq} {m.SenderName}";
                }
                var hdrColor = m.IsPublisher ? ClosedTheme.PublisherBadge : ClosedTheme.HeaderName;
                TextRenderer.DrawText(
                    e.Graphics,
                    hdrText,
                    boldFont,
                    new Rectangle(padX, e.Bounds.Top + 3, maxW, 18),
                    hdrColor,
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
                TextRenderer.DrawText(
                    e.Graphics,
                    m.Text,
                    _lstChatLog.Font,
                    new Rectangle(padX, e.Bounds.Top + 21, maxW, Math.Max(16, e.Bounds.Height - 23)),
                    ClosedTheme.Body,
                    TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
            }

            using var sep = new Pen(ClosedTheme.Separator, 1f);
            e.Graphics.DrawLine(sep, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        };

        _lstChatLog.SizeChanged += (_, _) =>
        {
            if (_chatEntries.Count == 0)
            {
                return;
            }
            _lstChatLog.BeginUpdate();
            _lstChatLog.Items.Clear();
            foreach (var entry in _chatEntries)
            {
                _lstChatLog.Items.Add(entry);
            }
            _lstChatLog.EndUpdate();
        };

        _lstChatLog.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right)
            {
                return;
            }
            var idx = _lstChatLog.IndexFromPoint(e.Location);
            if (idx >= 0 && idx < _chatEntries.Count)
            {
                _lstChatLog.SelectedIndex = idx;
                ShowChatContextMenu(_chatEntries[idx], _lstChatLog.PointToScreen(e.Location));
            }
        };
    }

    private void ShowChatContextMenu(ChatLogEntry entry, Point screenPos)
    {
        _chatMenu.Items.Clear();
        var msg = entry.Message;
        var canModerate = msg is not null && !msg.IsPublisher && !string.IsNullOrWhiteSpace(msg.Sender);

        void AddModItem(string label, bool enabled, Action action)
        {
            var item = new ToolStripMenuItem(label) { Enabled = enabled };
            item.Click += (_, _) =>
            {
                try { action(); }
                catch (Exception ex) { AppendSystemChat($"[MOD ERROR] {ex.Message}"); }
            };
            _chatMenu.Items.Add(item);
        }

        AddModItem("タイムアウト（1 分）", canModerate && _publisher is not null, () =>
        {
            TimeoutPeerId(msg!.Sender, 60);
            AppendSystemChat($"[MOD] {msg.SenderName} を 1 分タイムアウトしました。");
        });
        AddModItem("タイムアウト（5 分）", canModerate && _publisher is not null, () =>
        {
            TimeoutPeerId(msg!.Sender, 300);
            AppendSystemChat($"[MOD] {msg.SenderName} を 5 分タイムアウトしました。");
        });
        AddModItem("タイムアウト（30 分）", canModerate && _publisher is not null, () =>
        {
            TimeoutPeerId(msg!.Sender, 1800);
            AppendSystemChat($"[MOD] {msg.SenderName} を 30 分タイムアウトしました。");
        });
        _chatMenu.Items.Add(new ToolStripSeparator());
        AddModItem("BAN（永久禁止・切断）", canModerate, () =>
        {
            BanPeerId(msg!.Sender);
            AppendSystemChat($"[MOD] {msg.SenderName} を BAN しました。");
        });
        AddModItem("このメッセージを NG ワードへ追加", msg is not null && !string.IsNullOrWhiteSpace(msg.Text), () =>
        {
            AddNgWord(msg!.Text);
            AppendSystemChat($"[MOD] NG ワード追加: {msg.Text}");
        });
        _chatMenu.Items.Add(new ToolStripSeparator());
        AddModItem("PeerId をコピー", msg is not null && !string.IsNullOrWhiteSpace(msg.Sender), () =>
        {
            CopyText(msg!.Sender);
        });
        var miShowShort = new ToolStripMenuItem("短縮 PeerId を表示")
        {
            Checked = _settings.ShowChatShortPeerId,
            CheckOnClick = true,
        };
        miShowShort.CheckedChanged += (_, _) => SetShowChatShortPeerId(miShowShort.Checked);
        _chatMenu.Items.Add(miShowShort);
        AddModItem("モデレーション管理を開く…", true, OpenModerationDialog);

        _chatMenu.Show(screenPos);
    }

    private void AppendChatEntry(ChatLogEntry entry)
    {
        var atBottom = _lstChatLog.Items.Count == 0 ||
            _lstChatLog.TopIndex + Math.Max(1, _lstChatLog.ClientSize.Height / 34) >= _lstChatLog.Items.Count - 1;

        _chatEntries.Add(entry);
        _lstChatLog.Items.Add(entry);
        while (_chatEntries.Count > MaxChatItems)
        {
            _chatEntries.RemoveAt(0);
            _lstChatLog.Items.RemoveAt(0);
        }
        if (atBottom && _lstChatLog.Items.Count > 0)
        {
            _lstChatLog.TopIndex = _lstChatLog.Items.Count - 1;
        }
    }

    private void AppendSystemChat(string text) =>
        AppendChatEntry(new ChatLogEntry(DateTime.Now, null, $"{DateTime.Now:HH:mm:ss} {text}"));

    private void OpenModerationDialog()
    {
        using var dlg = new ModerationDialog(
            getNgWords: () => _settings.NgWords,
            getBannedPeers: () => _settings.BannedPeers,
            getLiveSnapshot: () =>
            {
                try { return _publisher?.GetModerationSnapshot(); } catch { return null; }
            },
            addNgWord: AddNgWord,
            removeNgWord: RemoveNgWord,
            timeoutPeer: TimeoutPeerId,
            banPeer: BanPeerId,
            unbanPeer: UnbanPeerId,
            initialShowShortPeerId: _settings.ShowChatShortPeerId,
            onShowShortPeerIdChanged: SetShowChatShortPeerId);
        dlg.ShowDialog(this);
    }

    private void SetShowChatShortPeerId(bool enabled)
    {
        _settings = _settings with { ShowChatShortPeerId = enabled };
        _lstChatLog.Invalidate();
        ScheduleSave();
    }

    private void ApplySavedModerationToPublisher()
    {
        if (_publisher is null)
        {
            return;
        }
        try
        {
            _publisher.SetNgWords(_settings.NgWords);
            foreach (var peer in _settings.BannedPeers)
            {
                try { _publisher.BanPeer(peer); } catch { }
            }
            if (_settings.NgWords.Count > 0 || _settings.BannedPeers.Count > 0)
            {
                AppendPubLog($"モデレーション設定を適用しました (NG={_settings.NgWords.Count}, BAN={_settings.BannedPeers.Count})");
            }
        }
        catch (Exception ex)
        {
            AppendPubLog($"モデレーション適用エラー: {ex.Message}");
        }
    }

    private void AddNgWord(string word)
    {
        var updated = _settings.NgWords.Append(word).ToList();
        _settings = (_settings with { NgWords = updated }).Normalize();
        try { _publisher?.SetNgWords(_settings.NgWords); } catch { }
        ScheduleSave();
    }

    private void RemoveNgWord(string word)
    {
        var updated = _settings.NgWords.Where(w => !string.Equals(w, word, StringComparison.OrdinalIgnoreCase)).ToList();
        _settings = (_settings with { NgWords = updated }).Normalize();
        try { _publisher?.SetNgWords(_settings.NgWords); } catch { }
        ScheduleSave();
    }

    private void TimeoutPeerId(string peerId, ulong durationSeconds)
    {
        if (_publisher is null)
        {
            throw new InvalidOperationException("タイムアウトは配信中のみ適用できます。");
        }
        _publisher.TimeoutPeer(peerId, durationSeconds);
    }

    private void BanPeerId(string peerId)
    {
        var updated = _settings.BannedPeers.Append(peerId).ToList();
        _settings = (_settings with { BannedPeers = updated }).Normalize();
        try { _publisher?.BanPeer(peerId); } catch { }
        ScheduleSave();
    }

    private void UnbanPeerId(string peerId)
    {
        var updated = _settings.BannedPeers.Where(p => !string.Equals(p, peerId, StringComparison.Ordinal)).ToList();
        _settings = (_settings with { BannedPeers = updated }).Normalize();
        try { _publisher?.UnbanPeer(peerId); } catch { }
        ScheduleSave();
    }

    private void RefreshStats()
    {
        var now = DateTime.UtcNow;
        var cpuNow = Process.GetCurrentProcess().TotalProcessorTime;
        var wallSec = (now - _lastCpuAt).TotalSeconds;
        if (wallSec >= 0.25)
        {
            _lastCpuPct = Math.Max(0.0, ((cpuNow - _lastCpuTime).TotalSeconds / wallSec / Math.Max(1, Environment.ProcessorCount)) * 100.0);
            _lastCpuTime = cpuNow;
            _lastCpuAt = now;
        }

        if (_publisher is not null)
        {
            try
            {
                var st = _publisher.GetStats();
                _lblPubStatus.Text = $"配信中 | CPU={_lastCpuPct:F2}% | 子={st.ChildCount} GOP={st.GroupsPublishedOrReceived} drop={st.GroupsDroppedBackpressure} reset={st.GroupsResetExpired} chat={st.ChatsDelivered}";
            }
            catch { }
        }
    }

    private const int MaxLogChars = 32_000;

    private void AppendPubLog(string line) =>
        AppendBoundedText(_txtPubLog, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");

    private static void AppendBoundedText(TextBox box, string line)
    {
        box.AppendText(line);
        if (box.TextLength <= MaxLogChars)
        {
            return;
        }
        var cut = box.Text.IndexOf('\n', MaxLogChars / 2);
        var removeLen = cut >= 0 ? cut + 1 : MaxLogChars / 2;
        box.Text = box.Text[Math.Min(removeLen, box.Text.Length)..];
        box.SelectionStart = box.TextLength;
        box.ScrollToCaret();
    }

    private static CloseNodeOptions BuildNodeOptions(string title, int privacyIndex, int maxChildren, string relayUrlText)
    {
        var relayUrl = string.IsNullOrWhiteSpace(relayUrlText) ? null : relayUrlText.Trim();
        return new CloseNodeOptions
        {
            Title = title,
            Privacy = privacyIndex == 1 ? ClosePrivacyMode.RelayOnly : ClosePrivacyMode.Standard,
            Relay = relayUrl is null ? CloseRelayMode.DefaultN0 : CloseRelayMode.Custom,
            RelayUrl = relayUrl,
            MaxChildren = maxChildren,
        };
    }

    private static void CopyText(string text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
        }
    }

    private void ScheduleSave()
    {
        if (_suppressSave || IsDisposed)
        {
            return;
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveSettingsNow()
    {
        _saveTimer.Stop();
        if (_suppressSave || IsDisposed)
        {
            return;
        }
        try
        {
            var chatWidth = _mainSplit.Width > 0 && !_mainSplit.Panel2Collapsed
                ? Math.Clamp(_mainSplit.Width - _mainSplit.SplitterDistance, 220, 700)
                : _settings.MainChatWidth;
            var protectedKey = WindowsSecretProtector.ProtectToBase64(_txtStreamKey.Text.Trim())
                ?? _settings.ProtectedStreamKey;

            _settings = (_settings with
            {
                MainBounds = WindowBoundsHelper.CaptureBounds(this),
                MainChatWidth = chatWidth,
                ActiveTab = _activeTabIndex,
                LastTicketUri = _txtTicket.Text.Trim(),
                ViewPrivacyIndex = Math.Clamp(_cmbViewPrivacy.SelectedIndex, 0, 1),
                ViewMaxChildren = (int)_numViewMaxChildren.Value,
                ViewRelayUrl = _txtViewRelayUrl.Text.Trim(),
                ViewHwdecMode = Math.Clamp(_cmbHwdec.SelectedIndex, 0, 3),
                DefaultChatName = _txtDefaultName.Text.Trim(),
                LibMpvPath = _txtLibMpvPath.Text.Trim(),
                PublishTitle = _txtPubTitle.Text.Trim(),
                PublishPrivacyIndex = Math.Clamp(_cmbPubPrivacy.SelectedIndex, 0, 1),
                PublishMaxChildren = (int)_numPubMaxChildren.Value,
                RtmpPort = (int)_numRtmpPort.Value,
                PublishRelayUrl = _txtPubRelayUrl.Text.Trim(),
                PublishChatName = _txtPubChatName.Text.Trim(),
                ProtectedStreamKey = protectedKey,
            }).Normalize();

            AppSettingsStore.Save(_settings);
        }
        catch { }
    }

    private void CleanupAll()
    {
        _statsTimer.Stop();
        try { _mpvProvisionCts?.Cancel(); } catch { }
        foreach (var p in _popouts.ToList())
        {
            try { p.Close(); } catch { }
        }
        SaveSettingsNow();
        _saveTimer.Dispose();
        StopPublishing();
        _runtime.Dispose();
    }

    private static TextBox MakeTextBox(string text = "") => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        BackColor = ClosedTheme.BarInput,
        ForeColor = ClosedTheme.Body,
        BorderStyle = BorderStyle.FixedSingle,
        Margin = new Padding(4),
    };

    private static TextBox MakeReadOnlyTextBox() => new()
    {
        ReadOnly = true,
        Dock = DockStyle.Fill,
        BackColor = ClosedTheme.BarInput,
        ForeColor = ClosedTheme.ReadOnlyText,
        BorderStyle = BorderStyle.FixedSingle,
        Margin = new Padding(4),
    };

    private static Button MakeInlineButton(string text, int width)
    {
        var btn = new DarkButton
        {
            Text = text,
            AutoSize = false,
            Size = new Size(width, 23),
            FlatStyle = FlatStyle.Flat,
            BackColor = ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            Padding = Padding.Empty,
            Margin = new Padding(4, 4, 0, 4),
            Cursor = Cursors.Hand,
        };
        btn.FlatAppearance.BorderColor = ClosedTheme.Border;
        btn.FlatAppearance.MouseOverBackColor = ClosedTheme.Hover;
        btn.FlatAppearance.MouseDownBackColor = ClosedTheme.Border;
        return btn;
    }

    private static Button MakeButton(string text, bool primary)
    {
        var btn = new DarkButton
        {
            Text = text,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? ClosedTheme.Selected : ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(4),
            Cursor = Cursors.Hand,
        };
        btn.FlatAppearance.BorderColor = primary ? ClosedTheme.Accent : ClosedTheme.Border;
        btn.FlatAppearance.MouseOverBackColor = primary ? ClosedTheme.SelectedHover : ClosedTheme.Hover;
        btn.FlatAppearance.MouseDownBackColor = primary ? ClosedTheme.Selected : ClosedTheme.Border;
        return btn;
    }

    private static ComboBox MakeHwdecCombo()
    {
        var cmb = new DarkComboBox { Width = 155 };
        cmb.Items.AddRange(["D3D11VA（推奨）", "自動（auto-safe）", "自動（auto-copy）", "オフ（SW）"]);
        cmb.SelectedIndex = 0;
        return cmb;
    }

    private static ComboBox MakePrivacyCombo()
    {
        var cmb = new DarkComboBox { Width = 175 };
        cmb.Items.AddRange(["標準（直接P2P優先）", "IP秘匿（Relay-Only）"]);
        cmb.SelectedIndex = 0;
        return cmb;
    }

    private static NumericUpDown MakeNumeric(int min, int max, int value)
    {
        var num = new NumericUpDown
        {
            Minimum = min,
            Maximum = max,
            Value = value,
            Width = 68,
        };
        ClosedTheme.ApplyDarkNumericUpDown(num);
        return num;
    }

    private static FlowLayoutPanel MakeOptionGroup(params Control[] controls)
    {
        var grp = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0, 0, 10, 2),
            Padding = Padding.Empty,
        };
        foreach (var ctrl in controls)
        {
            if (ctrl is ComboBox or NumericUpDown)
            {
                ctrl.Margin = new Padding(0, 2, 0, 2);
            }
            grp.Controls.Add(ctrl);
        }
        return grp;
    }

    private static Label MakeGroupLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderMeta,
        TextAlign = ContentAlignment.MiddleLeft,
        Margin = new Padding(0, 5, 4, 0),
    };

    private static Label MakeFieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderMeta,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(2, 6, 4, 2),
    };

    private async Task ProbeRelayAsync(TextBox txtUrl, Button btnProbe, Label lblStatus, bool logToPublisher)
    {
        btnProbe.Enabled = false;
        lblStatus.Visible = true;
        lblStatus.ForeColor = ClosedTheme.HeaderMeta;
        lblStatus.Text = "リレーサーバーの疎通を確認しています…";
        try
        {
            var result = await RelayServerProbe.ProbeAsync(txtUrl.Text);
            if (IsDisposed)
            {
                return;
            }
            lblStatus.ForeColor = result.Succeeded ? ClosedTheme.HeaderName : ClosedTheme.PublisherBadge;
            lblStatus.Text = result.Message;
            if (logToPublisher)
            {
                AppendPubLog($"[リレー疎通確認] {result.Message}");
            }
        }
        finally
        {
            if (!IsDisposed)
            {
                btnProbe.Enabled = true;
            }
        }
    }

    private void UpdatePrivacyNotes()
    {
        static void Apply(Label label, int privacyIndex)
        {
            if (privacyIndex == 1)
            {
                label.Text = "※ 隣接ピアから IP を隠蔽します（高画質配信では自前リレー URL の指定を推奨）。";
                label.ForeColor = ClosedTheme.HeaderMeta;
            }
            else
            {
                label.Text = "※ 標準モードでは直接 P2P 接続した相手ピアに IP アドレスが見えます（秘匿する場合は IP 秘匿を選択）。";
                label.ForeColor = ClosedTheme.Body;
            }
        }

        Apply(_lblViewPrivacyNote, _cmbViewPrivacy.SelectedIndex);
        Apply(_lblPubPrivacyNote, _cmbPubPrivacy.SelectedIndex);
    }

    private static Label MakeStatusLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = ClosedTheme.Body,
        Padding = new Padding(4, 6, 4, 2),
    };
}
