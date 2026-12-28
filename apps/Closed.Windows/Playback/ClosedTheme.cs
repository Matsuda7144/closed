using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Closed.Windows.Playback;

/// <summary>
/// GitHub Dark Default 準拠のスレートグレーカラーパレットと Win32 外観・ダーク UI ヘルパー。
/// </summary>
internal static class ClosedTheme
{
    // GitHub Dark Default 配色
    public static readonly Color MainBg = Color.FromArgb(0x0D, 0x11, 0x17);         // #0D1117
    public static readonly Color ChatBg = Color.FromArgb(0x0D, 0x11, 0x17);         // #0D1117
    public static readonly Color BarPanel = Color.FromArgb(0x16, 0x1B, 0x22);       // #161B22
    public static readonly Color BarInput = Color.FromArgb(0x21, 0x26, 0x2D);       // #21262D
    public static readonly Color Hover = Color.FromArgb(0x30, 0x36, 0x3D);          // #30363D
    public static readonly Color Border = Color.FromArgb(0x30, 0x36, 0x3D);         // #30363D
    public static readonly Color Separator = Color.FromArgb(0x21, 0x26, 0x2D);      // #21262D
    public static readonly Color Body = Color.FromArgb(0xE6, 0xED, 0xF3);           // #E6EDF3
    public static readonly Color ReadOnlyText = Color.FromArgb(0xC9, 0xD1, 0xD9);   // #C9D1D9
    public static readonly Color HeaderMeta = Color.FromArgb(0x8B, 0x94, 0x9E);     // #8B949E
    public static readonly Color HeaderName = Color.FromArgb(0x58, 0xA6, 0xFF);     // #58A6FF
    public static readonly Color Accent = Color.FromArgb(0x58, 0xA6, 0xFF);         // #58A6FF
    public static readonly Color Selected = Color.FromArgb(0x1F, 0x6F, 0xEB);       // #1F6FEB
    public static readonly Color SelectedHover = Color.FromArgb(0x38, 0x8B, 0xFD);  // #388BFD
    public static readonly Color PublisherBadge = Color.FromArgb(0xF2, 0xCC, 0x60); // #F2CC60

    // 無効（グレーアウト）コントロール配色：ダーク背景でも文字がはっきり読める明度を確保
    public static readonly Color DisabledBg = Color.FromArgb(0x16, 0x1B, 0x22);     // #161B22
    public static readonly Color DisabledBorder = Color.FromArgb(0x28, 0x2E, 0x36); // #282E36
    public static readonly Color DisabledText = Color.FromArgb(0x8B, 0x94, 0x9E);   // #8B949E

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    public const int WmNclButtonDown = 0x00A1;
    public const int HtCaption = 0x0002;
    public const int HtLeft = 10;
    public const int HtRight = 11;
    public const int HtTop = 12;
    public const int HtTopLeft = 13;
    public const int HtTopRight = 14;
    public const int HtBottom = 15;
    public const int HtBottomLeft = 16;
    public const int HtBottomRight = 17;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(nint hwnd, string? pszSubAppName, string? pszSubIdList);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsChild(nint hWndParent, nint hWnd);

    [DllImport("user32.dll")]
    public static extern nint SetCapture(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern nint SendMessage(nint hWnd, int msg, nint wParam, nint lParam);

    /// <summary>Windows 10/11 のタイトルバーをダークモードおよびテーマ色へ切り替える。</summary>
    public static void ApplyDarkTitleBar(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }
        try
        {
            var enabled = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref enabled, sizeof(int));
            }
            var captionColor = ToColorRef(BarPanel);
            var textColor = ToColorRef(Body);
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
        }
        catch { }
    }

    /// <summary>スクロールバー等を Windows ダークテーマへ切り替える。</summary>
    public static void ApplyDarkScrollBars(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }
        try
        {
            _ = SetWindowTheme(hwnd, "DarkMode_Explorer", null);
        }
        catch { }
    }

    /// <summary>
    /// <see cref="SplitContainer"/> の境界を背景と同色にし、中央へ 1px の控えめな細線のみ描画する。
    /// ドラッグしやすい 5px の掴み幅を保ったまま、太い帯が浮いて見える現象を防ぐ。
    /// </summary>
    public static void ApplySubtleSplitter(SplitContainer split, Color background)
    {
        split.SplitterWidth = 5;
        split.BackColor = background;
        split.Resize += (_, _) => split.Invalidate();
        split.SplitterMoved += (_, _) => split.Invalidate();
        split.Panel1.Resize += (_, _) => split.Invalidate();
        split.Panel2.Resize += (_, _) => split.Invalidate();
        split.Paint += (_, e) =>
        {
            var r = split.SplitterRectangle;
            if (r.Width <= 0 || r.Height <= 0)
            {
                return;
            }
            using var bgBrush = new SolidBrush(background);
            e.Graphics.FillRectangle(bgBrush, r);
            using var linePen = new Pen(Border, 1f);
            if (split.Orientation == Orientation.Vertical)
            {
                var x = r.Left + r.Width / 2;
                e.Graphics.DrawLine(linePen, x, r.Top, x, r.Bottom);
            }
            else
            {
                var y = r.Top + r.Height / 2;
                e.Graphics.DrawLine(linePen, r.Left, y, r.Right, y);
            }
        };
    }

    /// <summary>
    /// <see cref="NumericUpDown"/> のスピンボタン（▲▼）へダークテーマと自前ダーク描画を適用し、白浮きを防ぐ。
    /// </summary>
    public static void ApplyDarkNumericUpDown(NumericUpDown num)
    {
        num.BackColor = BarInput;
        num.ForeColor = Body;
        num.BorderStyle = BorderStyle.FixedSingle;

        void Attach()
        {
            if (num.IsHandleCreated)
            {
                ApplyDarkScrollBars(num.Handle);
            }
            if (num.Controls.Count > 0)
            {
                var spin = num.Controls[0];
                if (spin.IsHandleCreated)
                {
                    ApplyDarkScrollBars(spin.Handle);
                }
                if (spin.Tag is not DarkSpinPainter)
                {
                    spin.Tag = new DarkSpinPainter(spin);
                }
            }
        }

        num.HandleCreated += (_, _) => Attach();
        if (num.IsHandleCreated)
        {
            Attach();
        }
    }

    /// <summary>枠なしウィンドウまたはミニプレイヤーを左ドラッグで移動させる。</summary>
    public static void BeginDragWindow(nint formHwnd)
    {
        _ = ReleaseCapture();
        _ = SendMessage(formHwnd, WmNclButtonDown, HtCaption, 0);
    }

    /// <summary>枠なしウィンドウまたはミニプレイヤーの外縁を判定し、該当する Win32 HT* コードを返す。</summary>
    public static int HitTestBorderlessEdge(Rectangle windowBounds, Point screenPoint, int edgeThickness = 6)
    {
        var edge = Math.Max(2, edgeThickness);
        var onLeft = screenPoint.X >= windowBounds.Left && screenPoint.X < windowBounds.Left + edge;
        var onRight = screenPoint.X <= windowBounds.Right && screenPoint.X > windowBounds.Right - edge;
        var onTop = screenPoint.Y >= windowBounds.Top && screenPoint.Y < windowBounds.Top + edge;
        var onBottom = screenPoint.Y <= windowBounds.Bottom && screenPoint.Y > windowBounds.Bottom - edge;

        if (onTop && onLeft) return HtTopLeft;
        if (onTop && onRight) return HtTopRight;
        if (onBottom && onLeft) return HtBottomLeft;
        if (onBottom && onRight) return HtBottomRight;
        if (onLeft) return HtLeft;
        if (onRight) return HtRight;
        if (onTop) return HtTop;
        if (onBottom) return HtBottom;
        return 0;
    }

    /// <summary>指定した HT* ヒットテストコードでウィンドウの端ドラッグリサイズを開始する。</summary>
    public static void BeginResizeWindow(nint formHwnd, int hitTestCode)
    {
        _ = ReleaseCapture();
        _ = SendMessage(formHwnd, WmNclButtonDown, hitTestCode, 0);
    }

    /// <summary>HT* ヒットテストコードに対応するリサイズカーソルを返す。</summary>
    public static Cursor? GetResizeCursor(int hitTestCode) => hitTestCode switch
    {
        HtLeft or HtRight => Cursors.SizeWE,
        HtTop or HtBottom => Cursors.SizeNS,
        HtTopLeft or HtBottomRight => Cursors.SizeNWSE,
        HtTopRight or HtBottomLeft => Cursors.SizeNESW,
        _ => null,
    };

    /// <summary>右クリックメニュー・サブメニュー用の GitHub Dark レンダラーを生成する。</summary>
    public static ToolStripRenderer CreateMenuRenderer() => new DarkMenuRenderer();

    private static readonly Lazy<Icon?> AppIconLazy = new(LoadAppIcon);

    private static Icon? LoadAppIcon()
    {
        try
        {
            using var stream = typeof(ClosedTheme).Assembly.GetManifestResourceStream("Closed.Windows.Assets.closed.ico");
            if (stream is not null)
            {
                return new Icon(stream);
            }
        }
        catch { }

        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                return Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            }
        }
        catch { }

        return null;
    }

    /// <summary>埋め込みのアプリアイコンをウィンドウへ適用する。</summary>
    public static void ApplyAppIcon(Form form)
    {
        if (AppIconLazy.Value is { } icon)
        {
            form.Icon = icon;
        }
    }

    private static int ToColorRef(Color c) => (c.B << 16) | (c.G << 8) | c.R;

    private sealed class DarkSpinPainter : NativeWindow
    {
        private const int WmPaint = 0x000F;
        private readonly Control _spin;

        public DarkSpinPainter(Control spin)
        {
            _spin = spin;
            spin.HandleCreated += (_, _) => AssignIfReady();
            spin.HandleDestroyed += (_, _) => ReleaseHandle();
            spin.Disposed += (_, _) => ReleaseHandle();
            AssignIfReady();
        }

        private void AssignIfReady()
        {
            if (_spin.IsHandleCreated && Handle != _spin.Handle)
            {
                AssignHandle(_spin.Handle);
            }
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != WmPaint || _spin.Width <= 0 || _spin.Height <= 0)
            {
                return;
            }
            using var g = Graphics.FromHwnd(_spin.Handle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, _spin.Width, _spin.Height);
            using var bg = new SolidBrush(_spin.Enabled ? BarInput : DisabledBg);
            g.FillRectangle(bg, rect);

            var midY = _spin.Height / 2;
            using var pen = new Pen(Border, 1f);
            g.DrawLine(pen, 0, 0, 0, _spin.Height - 1);
            g.DrawLine(pen, 0, midY, _spin.Width - 1, midY);

            var arrowColor = _spin.Enabled ? HeaderMeta : DisabledBorder;
            using var arrowBrush = new SolidBrush(arrowColor);
            var cx = _spin.Width / 2f;
            var upCy = midY / 2f;
            var dnCy = midY + (_spin.Height - midY) / 2f;
            g.FillPolygon(arrowBrush, [new PointF(cx - 3.5f, upCy + 1.5f), new PointF(cx + 3.5f, upCy + 1.5f), new PointF(cx, upCy - 2.5f)]);
            g.FillPolygon(arrowBrush, [new PointF(cx - 3.5f, dnCy - 1.5f), new PointF(cx + 3.5f, dnCy - 1.5f), new PointF(cx, dnCy + 2.5f)]);
        }
    }

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Body : HeaderMeta;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item is not null && e.Item.Enabled ? HeaderMeta : DisabledBorder;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using var bg = new SolidBrush(BarInput);
            using var border = new Pen(Accent, 1f);
            var box = new Rectangle(r.Left + 1, r.Top + 1, Math.Max(10, r.Width - 2), Math.Max(10, r.Height - 2));
            g.FillRectangle(bg, box);
            g.DrawRectangle(border, box);

            using var checkPen = new Pen(Body, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            var x1 = box.Left + box.Width * 0.22f;
            var y1 = box.Top + box.Height * 0.52f;
            var x2 = box.Left + box.Width * 0.43f;
            var y2 = box.Top + box.Height * 0.74f;
            var x3 = box.Left + box.Width * 0.78f;
            var y3 = box.Top + box.Height * 0.28f;
            g.DrawLines(checkPen, [new PointF(x1, y1), new PointF(x2, y2), new PointF(x3, y3)]);
        }
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder => Border;
        public override Color ToolStripDropDownBackground => BarPanel;
        public override Color ImageMarginGradientBegin => BarPanel;
        public override Color ImageMarginGradientMiddle => BarPanel;
        public override Color ImageMarginGradientEnd => BarPanel;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemBorder => Border;
        public override Color SeparatorDark => Separator;
        public override Color SeparatorLight => Separator;
        public override Color CheckBackground => BarInput;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Selected;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
    }
}

/// <summary>
/// 無効（グレーアウト）時でも背景に沈まず文字がくっきり読めるダークボタン。
/// </summary>
internal sealed class DarkButton : Button
{
    protected override void OnPaint(PaintEventArgs pevent)
    {
        if (Enabled)
        {
            base.OnPaint(pevent);
            return;
        }

        var g = pevent.Graphics;
        using var bg = new SolidBrush(ClosedTheme.DisabledBg);
        g.FillRectangle(bg, ClientRectangle);
        using var pen = new Pen(ClosedTheme.DisabledBorder, 1f);
        g.DrawRectangle(pen, 0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
        TextRenderer.DrawText(
            g,
            Text,
            Font,
            ClientRectangle,
            ClosedTheme.DisabledText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>
/// WinForms 標準の白い枠・背景を排除した GitHub Dark 仕様のドロップダウンコンボボックス。
/// </summary>
internal sealed class DarkComboBox : ComboBox
{
    private const int WmPaint = 0x000F;

    public DarkComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        BackColor = ClosedTheme.BarInput;
        ForeColor = ClosedTheme.Body;
        ItemHeight = 20;
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0)
        {
            return;
        }
        var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        using var bg = new SolidBrush(selected ? ClosedTheme.Selected : ClosedTheme.BarPanel);
        e.Graphics.FillRectangle(bg, e.Bounds);

        var text = Items[e.Index]?.ToString() ?? string.Empty;
        var textRect = new Rectangle(e.Bounds.Left + 6, e.Bounds.Top, Math.Max(0, e.Bounds.Width - 10), e.Bounds.Height);
        TextRenderer.DrawText(
            e.Graphics,
            text,
            e.Font ?? Font,
            textRect,
            ClosedTheme.Body,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Invalidate();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WmPaint || Width <= 0 || Height <= 0)
        {
            return;
        }

        using var g = CreateGraphics();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width, Height);
        using var bg = new SolidBrush(Enabled ? ClosedTheme.BarInput : ClosedTheme.DisabledBg);
        g.FillRectangle(bg, rect);

        var borderColor = Focused ? ClosedTheme.Accent : (Enabled ? ClosedTheme.Border : ClosedTheme.DisabledBorder);
        using var pen = new Pen(borderColor, 1f);
        g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        var text = SelectedIndex >= 0 && SelectedIndex < Items.Count ? Items[SelectedIndex]?.ToString() ?? string.Empty : string.Empty;
        var textRect = new Rectangle(7, 1, Math.Max(0, Width - 28), Math.Max(0, Height - 2));
        TextRenderer.DrawText(
            g,
            text,
            Font,
            textRect,
            Enabled ? ClosedTheme.Body : ClosedTheme.DisabledText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        // 右端の下向き矢印
        var cx = Width - 13f;
        var cy = Height / 2f;
        using var arrowBrush = new SolidBrush(Enabled ? ClosedTheme.HeaderMeta : ClosedTheme.DisabledBorder);
        g.FillPolygon(arrowBrush, [new PointF(cx - 4f, cy - 2f), new PointF(cx + 4f, cy - 2f), new PointF(cx, cy + 2.5f)]);
    }
}

/// <summary>
/// フォーカス時の標準点線枠を描画せず、必要なときだけ控えめな 1px 細線を描く <see cref="SplitContainer"/>。
/// </summary>
internal sealed class DarkSplitContainer : SplitContainer
{
    private bool _splitterHot;
    private bool _splitterDragging;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color SplitterBackground { get; set; } = ClosedTheme.MainBg;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color? IdleLineColor { get; set; } = ClosedTheme.Border;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color ActiveLineColor { get; set; } = ClosedTheme.Border;

    protected override bool ShowFocusCues => false;

    public DarkSplitContainer()
    {
        TabStop = false;
        DoubleBuffered = true;
        SplitterWidth = 5;
        BackColor = ClosedTheme.MainBg;
        SplitterMoving += (_, _) =>
        {
            if (!_splitterDragging)
            {
                _splitterDragging = true;
                Invalidate(SplitterRectangle);
            }
        };
        SplitterMoved += (_, _) =>
        {
            _splitterDragging = false;
            Invalidate();
        };
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hot = SplitterRectangle.Contains(e.Location);
        if (hot != _splitterHot)
        {
            _splitterHot = hot;
            Invalidate(SplitterRectangle);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_splitterHot)
        {
            _splitterHot = false;
            Invalidate(SplitterRectangle);
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // base.OnPaint はフォーカス時に点線枠を描画するため呼ばず、背景と 1px 線のみ描く。
        var r = SplitterRectangle;
        if (r.Width <= 0 || r.Height <= 0)
        {
            return;
        }

        using var bgBrush = new SolidBrush(SplitterBackground);
        e.Graphics.FillRectangle(bgBrush, r);

        var lineColor = (_splitterHot || _splitterDragging) ? ActiveLineColor : IdleLineColor;
        if (lineColor is { } color)
        {
            using var linePen = new Pen(color, 1f);
            if (Orientation == Orientation.Vertical)
            {
                var x = r.Left + r.Width / 2;
                e.Graphics.DrawLine(linePen, x, r.Top, x, r.Bottom);
            }
            else
            {
                var y = r.Top + r.Height / 2;
                e.Graphics.DrawLine(linePen, r.Left, y, r.Right, y);
            }
        }
    }
}
