using Closed.Core.Interop;
using Closed.Windows.Playback;

namespace Closed.Windows;

/// <summary>
/// 配信者向けモデレーション管理ダイアログ（NG ワード / タイムアウト / BAN）。
/// </summary>
public sealed class ModerationDialog : Form
{
    private readonly Func<IReadOnlyList<string>> _getNgWords;
    private readonly Func<IReadOnlyList<string>> _getBannedPeers;
    private readonly Func<CloseModerationSnapshot?> _getLiveSnapshot;
    private readonly Action<string> _addNgWord;
    private readonly Action<string> _removeNgWord;
    private readonly Action<string, ulong> _timeoutPeer;
    private readonly Action<string> _banPeer;
    private readonly Action<string> _unbanPeer;

    private readonly ListBox _lstNgWords;
    private readonly TextBox _txtNgWord;
    private readonly ListBox _lstRestrictions;
    private readonly TextBox _txtPeerId;
    private readonly Label _lblStatus;
    private readonly List<RestrictionItem> _items = [];

    private sealed record RestrictionItem(string PeerId, bool IsBanned, ulong RemainingSecs)
    {
        public override string ToString() => IsBanned
            ? $"[BAN] {PeerId}"
            : $"[TO 残り {RemainingSecs} 秒] {PeerId}";
    }

    public ModerationDialog(
        Func<IReadOnlyList<string>> getNgWords,
        Func<IReadOnlyList<string>> getBannedPeers,
        Func<CloseModerationSnapshot?> getLiveSnapshot,
        Action<string> addNgWord,
        Action<string> removeNgWord,
        Action<string, ulong> timeoutPeer,
        Action<string> banPeer,
        Action<string> unbanPeer,
        bool initialShowShortPeerId = false,
        Action<bool>? onShowShortPeerIdChanged = null)
    {
        _getNgWords = getNgWords;
        _getBannedPeers = getBannedPeers;
        _getLiveSnapshot = getLiveSnapshot;
        _addNgWord = addNgWord;
        _removeNgWord = removeNgWord;
        _timeoutPeer = timeoutPeer;
        _banPeer = banPeer;
        _unbanPeer = unbanPeer;

        Text = "モデレーション管理（NG / タイムアウト / BAN）";
        ClosedTheme.ApplyAppIcon(this);
        Size = new Size(620, 520);
        MinimumSize = new Size(500, 420);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = ClosedTheme.MainBg;
        ForeColor = ClosedTheme.Body;
        MinimizeBox = false;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            RowCount = 5,
            ColumnCount = 1,
            Padding = new Padding(14),
            BackColor = ClosedTheme.MainBg,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. NG ワード管理
        root.Controls.Add(MakeSectionLabel("NG ワード（大文字・小文字を区別せず部分一致で遮断・配信者自身は対象外）"), 0, 0);

        var ngPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Margin = new Padding(0, 4, 0, 10) };
        ngPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ngPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        ngPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lstNgWords = MakeDarkListBox();
        var ngInputBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
        ngInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ngInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ngInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _txtNgWord = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            BorderStyle = BorderStyle.FixedSingle,
            PlaceholderText = "NG ワードを入力…",
            Margin = new Padding(0, 4, 6, 4),
        };
        _txtNgWord.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                AddNgWordFromInput();
            }
        };
        var btnAddNg = MakeButton("追加", true);
        btnAddNg.Click += (_, _) => AddNgWordFromInput();
        var btnDelNg = MakeButton("選択を削除", false);
        btnDelNg.Click += (_, _) =>
        {
            if (_lstNgWords.SelectedItem is string w)
            {
                _removeNgWord(w);
                RefreshLists();
            }
        };

        ngInputBar.Controls.Add(_txtNgWord, 0, 0);
        ngInputBar.Controls.Add(btnAddNg, 1, 0);
        ngInputBar.Controls.Add(btnDelNg, 2, 0);
        ngPanel.Controls.Add(_lstNgWords, 0, 0);
        ngPanel.Controls.Add(ngInputBar, 0, 1);
        root.Controls.Add(ngPanel, 0, 1);

        // 2. タイムアウト / BAN 管理
        root.Controls.Add(MakeSectionLabel("タイムアウト / BAN 一覧"), 0, 2);

        var banPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Margin = new Padding(0, 4, 0, 8) };
        banPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        banPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        banPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        banPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lstRestrictions = MakeDarkListBox();

        var peerInputBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
        peerInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        peerInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        peerInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        peerInputBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _txtPeerId = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            BorderStyle = BorderStyle.FixedSingle,
            PlaceholderText = "PeerId（Base32）を入力…",
            Margin = new Padding(0, 4, 6, 4),
        };
        var btnTo1 = MakeButton("1分TO", false);
        btnTo1.Click += (_, _) => RunPeerAction(id => _timeoutPeer(id, 60), "1 分タイムアウトを適用しました。");
        var btnTo5 = MakeButton("5分TO", false);
        btnTo5.Click += (_, _) => RunPeerAction(id => _timeoutPeer(id, 300), "5 分タイムアウトを適用しました。");
        var btnBan = MakeButton("BAN", false);
        btnBan.Click += (_, _) => RunPeerAction(id => _banPeer(id), "BAN を適用しました。");

        peerInputBar.Controls.Add(_txtPeerId, 0, 0);
        peerInputBar.Controls.Add(btnTo1, 1, 0);
        peerInputBar.Controls.Add(btnTo5, 2, 0);
        peerInputBar.Controls.Add(btnBan, 3, 0);

        var bottomBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        var btnUnban = MakeButton("選択を解除（Unban）", false);
        btnUnban.Click += (_, _) =>
        {
            var idx = _lstRestrictions.SelectedIndex;
            if (idx >= 0 && idx < _items.Count)
            {
                _unbanPeer(_items[idx].PeerId);
                SetStatus("制限を解除しました。");
                RefreshLists();
            }
        };
        var btnRefresh = MakeButton("更新", false);
        btnRefresh.Click += (_, _) => RefreshLists();
        var chkShortId = new CheckBox
        {
            Text = "配信者チャット欄に短縮 PeerId を表示する",
            AutoSize = true,
            Checked = initialShowShortPeerId,
            ForeColor = ClosedTheme.Body,
            BackColor = ClosedTheme.MainBg,
            Margin = new Padding(12, 6, 4, 2),
        };
        chkShortId.CheckedChanged += (_, _) =>
        {
            onShowShortPeerIdChanged?.Invoke(chkShortId.Checked);
            SetStatus(chkShortId.Checked
                ? "配信者チャット欄に短縮 PeerId を表示します。"
                : "配信者チャット欄の短縮 PeerId を非表示にしました。");
        };
        bottomBar.Controls.Add(btnUnban);
        bottomBar.Controls.Add(btnRefresh);
        bottomBar.Controls.Add(chkShortId);

        banPanel.Controls.Add(_lstRestrictions, 0, 0);
        banPanel.Controls.Add(peerInputBar, 0, 1);
        banPanel.Controls.Add(bottomBar, 0, 2);
        root.Controls.Add(banPanel, 0, 3);

        // ステータス + 閉じる
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = ClosedTheme.HeaderMeta,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = "※設定変更は自動保存され、次回配信時にも適用されます。",
        };
        var btnClose = MakeButton("閉じる", true);
        btnClose.Click += (_, _) => Close();
        footer.Controls.Add(_lblStatus, 0, 0);
        footer.Controls.Add(btnClose, 1, 0);
        root.Controls.Add(footer, 0, 4);

        Controls.Add(root);

        Load += (_, _) =>
        {
            ClosedTheme.ApplyDarkTitleBar(Handle);
            ClosedTheme.ApplyDarkScrollBars(_lstNgWords.Handle);
            ClosedTheme.ApplyDarkScrollBars(_lstRestrictions.Handle);
            RefreshLists();
        };
    }

    private void AddNgWordFromInput()
    {
        var word = _txtNgWord.Text.Trim();
        if (string.IsNullOrEmpty(word))
        {
            return;
        }
        _addNgWord(word);
        _txtNgWord.Clear();
        SetStatus($"NG ワードを追加しました: {word}");
        RefreshLists();
    }

    private void RunPeerAction(Action<string> action, string okMessage)
    {
        var id = _txtPeerId.Text.Trim();
        if (string.IsNullOrEmpty(id))
        {
            SetStatus("PeerId を入力してください。");
            return;
        }
        try
        {
            action(id);
            _txtPeerId.Clear();
            SetStatus(okMessage);
            RefreshLists();
        }
        catch (Exception ex)
        {
            SetStatus($"エラー: {ex.Message}");
        }
    }

    private void RefreshLists()
    {
        _lstNgWords.BeginUpdate();
        _lstNgWords.Items.Clear();
        foreach (var w in _getNgWords())
        {
            _lstNgWords.Items.Add(w);
        }
        _lstNgWords.EndUpdate();

        _items.Clear();
        var live = _getLiveSnapshot();
        var bannedSet = new HashSet<string>(_getBannedPeers(), StringComparer.Ordinal);
        if (live is not null)
        {
            foreach (var b in live.BannedPeers)
            {
                bannedSet.Add(b);
            }
            foreach (var t in live.Timeouts)
            {
                if (!bannedSet.Contains(t.PeerId))
                {
                    _items.Add(new RestrictionItem(t.PeerId, IsBanned: false, t.RemainingSecs));
                }
            }
        }
        foreach (var b in bannedSet.OrderBy(x => x, StringComparer.Ordinal))
        {
            _items.Add(new RestrictionItem(b, IsBanned: true, 0));
        }

        _lstRestrictions.BeginUpdate();
        _lstRestrictions.Items.Clear();
        foreach (var item in _items)
        {
            _lstRestrictions.Items.Add(item);
        }
        _lstRestrictions.EndUpdate();
    }

    private void SetStatus(string text) => _lblStatus.Text = text;

    private static Label MakeSectionLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = ClosedTheme.HeaderName,
        Font = new Font(Control.DefaultFont, FontStyle.Bold),
        Margin = new Padding(0, 2, 0, 2),
    };

    private static ListBox MakeDarkListBox() => new()
    {
        Dock = DockStyle.Fill,
        BackColor = ClosedTheme.ChatBg,
        ForeColor = ClosedTheme.Body,
        BorderStyle = BorderStyle.FixedSingle,
        IntegralHeight = false,
    };

    private static Button MakeButton(string text, bool primary)
    {
        var btn = new DarkButton
        {
            Text = text,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? ClosedTheme.Selected : ClosedTheme.BarInput,
            ForeColor = ClosedTheme.Body,
            Padding = new Padding(10, 2, 10, 2),
            Margin = new Padding(3, 2, 3, 2),
            Cursor = Cursors.Hand,
        };
        btn.FlatAppearance.BorderColor = primary ? ClosedTheme.Accent : ClosedTheme.Border;
        btn.FlatAppearance.MouseOverBackColor = primary ? ClosedTheme.SelectedHover : ClosedTheme.Hover;
        btn.FlatAppearance.MouseDownBackColor = primary ? ClosedTheme.Selected : ClosedTheme.Border;
        return btn;
    }
}
