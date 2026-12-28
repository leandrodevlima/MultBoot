using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace GravadorSD.App
{
    /// <summary>Paleta e utilitários do tema escuro.</summary>
    internal static class Theme
    {
        private static Icon _appIcon;
        private static bool _appIconTried;

        /// <summary>Ícone do programa (o mesmo gravado no .exe), lido do recurso embutido.</summary>
        public static Icon AppIcon
        {
            get
            {
                if (!_appIconTried)
                {
                    _appIconTried = true;
                    try
                    {
                        using (var s = typeof(Theme).Assembly.GetManifestResourceStream("GravadorSD.MultBootWindow.ico"))
                            if (s != null) _appIcon = new Icon(s);
                    }
                    catch { _appIcon = null; }
                }
                return _appIcon;
            }
        }

        /// <summary>Põe o ícone do programa na janela (barra de título, barra de tarefas e Alt+Tab).</summary>
        public static void ApplyIcon(Form f)
        {
            var ic = AppIcon;
            if (ic != null) f.Icon = ic;
        }

        public static readonly Color Bg = Hex(0x15171C);
        public static readonly Color Surface = Hex(0x1F2229);
        public static readonly Color Surface2 = Hex(0x2A2E37);
        public static readonly Color SurfaceHover = Hex(0x343945);
        public static readonly Color Border = Hex(0x363B47);
        public static readonly Color Text = Hex(0xE9EBEF);
        public static readonly Color Dim = Hex(0x9BA1AD);
        public static readonly Color Faint = Hex(0x6B7280);
        public static readonly Color Accent = Hex(0x4C8DFF);
        public static readonly Color AccentHover = Hex(0x6AA1FF);
        public static readonly Color AccentPressed = Hex(0x3A78E8);
        public static readonly Color Success = Hex(0x22C55E);
        public static readonly Color Danger = Hex(0xEF4444);
        public static readonly Color Warning = Hex(0xF5A524);
        public static readonly Color LogBg = Hex(0x111318);

        public const string FontName = "Segoe UI";
        public static readonly string GlyphFont;

        static Theme()
        {
            try
            {
                using (var fams = new InstalledFontCollection())
                {
                    var names = new HashSet<string>(fams.Families.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
                    if (names.Contains("Segoe Fluent Icons")) GlyphFont = "Segoe Fluent Icons";
                    else if (names.Contains("Segoe MDL2 Assets")) GlyphFont = "Segoe MDL2 Assets";
                }
            }
            catch { GlyphFont = null; }
        }

        public static Font F(float size, FontStyle style = FontStyle.Regular) { return new Font(FontName, size, style); }

        public static Color Hex(int rgb) { return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        public static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 1) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Color c, RectangleF r, float rad)
        {
            using (var p = Round(r, rad)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        public static void DrawRound(Graphics g, Color c, RectangleF r, float rad, float w = 1f)
        {
            using (var p = Round(r, rad)) using (var pen = new Pen(c, w)) g.DrawPath(pen, p);
        }

        public static void Glyph(Graphics g, string glyph, float size, Color c, Rectangle r)
        {
            if (GlyphFont == null || string.IsNullOrEmpty(glyph)) return;
            using (var f = new Font(GlyphFont, size))
                TextRenderer.DrawText(g, glyph, f, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        public static void Text1(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags extra = 0)
        {
            TextRenderer.DrawText(g, s, f, r, c, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | extra);
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        /// <summary>Barra de título escura no Windows 10 (1809+) e 11.</summary>
        public static void DarkTitleBar(Form f)
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref on, 4);
                int caption = 0x1C1715; // COLORREF (BGR) de Theme.Bg
                DwmSetWindowAttribute(f.Handle, 35, ref caption, 4);
            }
            catch { }
        }

        private static float _scale = -1;

        /// <summary>Fator de escala do DPI do sistema (1,0 = 96 DPI).</summary>
        public static float Scale(Control c)
        {
            if (_scale < 0)
            {
                try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) _scale = g.DpiX / 96f; }
                catch { _scale = 1f; }
                if (_scale <= 0) _scale = 1f;
            }
            return _scale;
        }
    }

    internal static class Glyphs
    {
        public const string Play = "", Stop = "", Refresh = "", Folder = "", Sd = "",
            Compare = "", Log = "", Chevron = "", Check = "", Error = "", File = "",
            Apply = "", Save = "", Close = "";
    }

    /// <summary>Controle base com pintura dupla e fundo herdado.</summary>
    internal class SmoothControl : Control
    {
        public SmoothControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
        }

        protected Color ParentBack { get { return Parent != null ? Parent.BackColor : Theme.Bg; } }

        protected Graphics Prep(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(ParentBack);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            return g;
        }
    }

    /// <summary>Painel arredondado (cartão).</summary>
    internal class Card : Panel
    {
        public Color Fill = Theme.Surface;
        public Color Stroke = Theme.Border;
        public int Radius = 10;

        public Card()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Theme.Surface;
            Padding = new Padding(14);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Theme.FillRound(g, Fill, r, Radius * Theme.Scale(this));
            if (Stroke != Color.Empty) Theme.DrawRound(g, Stroke, r, Radius * Theme.Scale(this));
        }
    }

    internal enum ButtonKind { Primary, Secondary, Danger, Ghost }

    /// <summary>Botão plano arredondado com ícone opcional.</summary>
    internal sealed class FlatButton : SmoothControl
    {
        private bool _hover, _down;
        public ButtonKind Kind;
        public string Glyph;

        public FlatButton(string text, ButtonKind kind, string glyph = null, float fontSize = 9.5f)
        {
            Text = text;
            Kind = kind;
            Glyph = glyph;
            Font = Theme.F(fontSize, kind == ButtonKind.Primary ? FontStyle.Bold : FontStyle.Regular);
            SetStyle(ControlStyles.Selectable, true);
            Cursor = Cursors.Hand;
            TabStop = true;
            int w = TextRenderer.MeasureText(text, Font).Width + 32 + (glyph != null && Theme.GlyphFont != null ? 24 : 0);
            Size = new Size(w, 36);
            Margin = new Padding(0, 0, 8, 0);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Focus(); Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) OnClick(EventArgs.Empty); base.OnKeyUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            Color fill, text, stroke = Color.Empty;
            switch (Kind)
            {
                case ButtonKind.Primary:
                    fill = _down ? Theme.AccentPressed : _hover ? Theme.AccentHover : Theme.Accent; text = Color.White; break;
                case ButtonKind.Danger:
                    fill = _down ? Theme.Mix(Theme.Surface2, Theme.Danger, 0.45f) : _hover ? Theme.Mix(Theme.Surface2, Theme.Danger, 0.3f) : Theme.Surface2;
                    text = Theme.Mix(Theme.Danger, Color.White, 0.35f); stroke = Theme.Mix(Theme.Surface2, Theme.Danger, 0.55f); break;
                case ButtonKind.Ghost:
                    fill = _down ? Theme.SurfaceHover : _hover ? Theme.Surface2 : ParentBack; text = Theme.Text; break;
                default:
                    fill = _down ? Theme.Border : _hover ? Theme.SurfaceHover : Theme.Surface2; text = Theme.Text; stroke = Theme.Border; break;
            }
            if (!Enabled)
            {
                fill = Kind == ButtonKind.Primary ? Theme.Mix(ParentBack, Theme.Accent, 0.28f) : Theme.Mix(ParentBack, fill, 0.6f);
                text = Kind == ButtonKind.Primary ? Theme.Mix(Theme.Accent, Color.White, 0.25f) : Theme.Faint;
                stroke = Color.Empty;
            }
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            float rad = 8 * Theme.Scale(this);
            Theme.FillRound(g, fill, r, rad);
            if (stroke != Color.Empty) Theme.DrawRound(g, stroke, r, rad);
            if (Focused && ShowFocusCues) Theme.DrawRound(g, Theme.AccentHover, new RectangleF(2, 2, Width - 5, Height - 5), rad - 1);

            int textW = TextRenderer.MeasureText(Text, Font).Width;
            bool glyph = Glyph != null && Theme.GlyphFont != null;
            int gw = glyph ? (int)(22 * Theme.Scale(this)) : 0;
            int x = (Width - textW - gw) / 2;
            if (glyph) Theme.Glyph(g, Glyph, 10f, text, new Rectangle(x, 0, gw - 6, Height));
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x + gw, 0, textW + 2, Height), text, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Chave liga/desliga com texto.</summary>
    internal sealed class Toggle : SmoothControl
    {
        private bool _checked, _hover;
        public event EventHandler CheckedChanged;

        public Toggle(string text, bool on)
        {
            Text = text;
            _checked = on;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
            Size = new Size(TextRenderer.MeasureText(text, Font).Width + 58, 32);
            Margin = new Padding(0, 0, 22, 0);
        }

        public bool Checked
        {
            get { return _checked; }
            set { if (_checked == value) return; _checked = value; Invalidate(); if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty); }
        }

        /// <summary>Troca o texto e a largura (já na escala atual da tela).</summary>
        public void SetLabel(string text)
        {
            if (Text == text) return;
            Text = text;
            Width = TextRenderer.MeasureText(text, Font).Width + (int)Math.Round(58 * Theme.Scale(this));
            Invalidate();
        }

        protected override void OnClick(EventArgs e) { if (Enabled) Checked = !Checked; base.OnClick(e); }
        protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode == Keys.Space) Checked = !Checked; base.OnKeyUp(e); }
        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            float s = Theme.Scale(this);
            float w = 40 * s, h = 22 * s, y = (Height - h) / 2;
            var track = new RectangleF(1, y, w, h);
            Color on = Enabled ? (_hover ? Theme.AccentHover : Theme.Accent) : Theme.Mix(ParentBack, Theme.Accent, 0.35f);
            Color off = Enabled ? (_hover ? Theme.SurfaceHover : Theme.Surface2) : Theme.Mix(ParentBack, Theme.Surface2, 0.6f);
            Theme.FillRound(g, _checked ? on : off, track, h / 2);
            if (!_checked) Theme.DrawRound(g, Theme.Border, track, h / 2);
            float k = h - 8 * s;
            float kx = _checked ? track.Right - k - 4 * s : track.X + 4 * s;
            using (var b = new SolidBrush(_checked ? Color.White : (Enabled ? Theme.Dim : Theme.Faint)))
                g.FillEllipse(b, kx, y + 4 * s, k, k);
            if (Focused && ShowFocusCues) Theme.DrawRound(g, Theme.AccentHover, new RectangleF(track.X - 1, track.Y - 1, track.Width + 2, track.Height + 2), h / 2 + 1);
            Theme.Text1(g, Text, Font, Enabled ? Theme.Text : Theme.Faint, new Rectangle((int)(w + 10 * s), 0, Width - (int)(w + 10 * s), Height));
        }
    }

    /// <summary>Campo clicável de duas linhas (cartão / imagem) com ícone e seta.</summary>
    internal sealed class Picker : SmoothControl
    {
        private bool _hover;
        public string Title = "", Subtitle = "", Placeholder = "", Glyph, RightGlyph = Glyphs.Chevron;
        public bool Empty = true;

        public Picker()
        {
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
            Height = 46;
            Margin = new Padding(0, 0, 10, 0);
        }

        public void Set(string title, string subtitle, bool empty)
        {
            Title = title ?? ""; Subtitle = subtitle ?? ""; Empty = empty; Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter || e.KeyCode == Keys.F4) OnClick(EventArgs.Empty); base.OnKeyUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            float s = Theme.Scale(this);
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            Color fill = !Enabled ? Theme.Mix(ParentBack, Theme.Surface2, 0.5f) : _hover ? Theme.SurfaceHover : Theme.Surface2;
            Theme.FillRound(g, fill, r, 8 * s);
            Theme.DrawRound(g, Focused && ShowFocusCues ? Theme.Accent : Theme.Border, r, 8 * s);

            int x = (int)(12 * s);
            bool glyph = Glyph != null && Theme.GlyphFont != null;
            Color main = !Enabled ? Theme.Faint : Empty ? Theme.Dim : Theme.Text;
            if (glyph)
            {
                Theme.Glyph(g, Glyph, 13f, Enabled ? (Empty ? Theme.Faint : Theme.Accent) : Theme.Faint, new Rectangle(x - 2, 0, (int)(24 * s), Height));
                x += (int)(30 * s);
            }
            int right = (int)(30 * s);
            if (RightGlyph != null && Theme.GlyphFont != null)
                Theme.Glyph(g, RightGlyph, 8f, Enabled ? Theme.Dim : Theme.Faint, new Rectangle(Width - right, 0, (int)(22 * s), Height));
            int tw = Width - x - right;
            if (Empty || string.IsNullOrEmpty(Subtitle))
            {
                Theme.Text1(g, Empty ? Placeholder : Title, Font, main, new Rectangle(x, 0, tw, Height));
            }
            else
            {
                using (var bold = Theme.F(9.5f, FontStyle.Bold))
                    Theme.Text1(g, Title, bold, main, new Rectangle(x, (int)(5 * s), tw, Height / 2 - (int)(3 * s)));
                using (var small = Theme.F(8.25f))
                    Theme.Text1(g, Subtitle, small, Enabled ? Theme.Dim : Theme.Faint, new Rectangle(x, Height / 2, tw, Height / 2 - (int)(5 * s)));
            }
        }
    }

    /// <summary>Indicador circular do slot (número, ✓ ou !).</summary>
    internal sealed class Badge : SmoothControl
    {
        public string Number = "1";
        public int State; // 0 ocioso, 1 trabalhando, 2 ok, 3 erro
        public bool HasDisk;
        private float _phase;

        public Badge() { Size = new Size(40, 40); Margin = new Padding(0, 0, 14, 0); Font = Theme.F(11f, FontStyle.Bold); }

        public void Tick() { if (State == 1) { _phase = (_phase + 0.08f) % 1f; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            float d = Math.Min(Width, Height) - 2;
            var r = new RectangleF((Width - d) / 2, (Height - d) / 2, d, d);
            Color fill = State == 2 ? Theme.Success : State == 3 ? Theme.Danger : State == 1 ? Theme.Mix(Theme.Surface2, Theme.Accent, 0.35f) : Theme.Surface2;
            using (var b = new SolidBrush(fill)) g.FillEllipse(b, r);
            if (State == 1)
            {
                using (var p = new Pen(Theme.Accent, 3f * Theme.Scale(this)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(p, r.X + 2, r.Y + 2, r.Width - 4, r.Height - 4, _phase * 360f, 100f);
            }
            else if (State == 0)
            {
                using (var p = new Pen(HasDisk ? Theme.Accent : Theme.Border, 1.5f)) g.DrawEllipse(p, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
            }
            string t = Number;
            bool glyph = Theme.GlyphFont != null;
            if (State == 2) t = glyph ? Glyphs.Check : "✓";
            if (State == 3) t = glyph ? "" : "!";
            var rr = Rectangle.Round(r);
            Color fc = State >= 2 ? Color.White : HasDisk || State == 1 ? Theme.Text : Theme.Faint;
            if (State >= 2 && glyph) Theme.Glyph(g, t, 12f, fc, rr);
            else TextRenderer.DrawText(g, t, Font, rr, fc, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    /// <summary>Círculo com ícone (diálogos).</summary>
    internal sealed class IconCircle : SmoothControl
    {
        public Color Accent = Theme.Accent;
        public string Glyph;

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            using (var b = new SolidBrush(Theme.Mix(ParentBack, Accent, 0.22f))) g.FillEllipse(b, 1, 1, Width - 3, Height - 3);
            if (Theme.GlyphFont != null && Glyph != null) Theme.Glyph(g, Glyph, 14f, Accent, ClientRectangle);
            else using (var f = Theme.F(13f, FontStyle.Bold))
                TextRenderer.DrawText(g, "!", f, ClientRectangle, Accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    /// <summary>Texto de situação com barra de progresso fina abaixo.</summary>
    internal sealed class SlotStatus : SmoothControl
    {
        public string Status = "—";
        public int Percent;   // 0..1000
        public int State;

        public SlotStatus() { Height = 46; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            float s = Theme.Scale(this);
            Color c = State == 2 ? Theme.Success : State == 3 ? Theme.Mix(Theme.Danger, Color.White, 0.2f) : State == 1 ? Theme.Text : Theme.Dim;
            using (var f = Theme.F(9.25f, State >= 2 ? FontStyle.Bold : FontStyle.Regular))
                Theme.Text1(g, Status, f, c, new Rectangle(0, 0, Width, (int)(28 * s)));
            float bh = 6 * s, by = 31 * s;
            var track = new RectangleF(0, by, Width - 1, bh);
            Theme.FillRound(g, Theme.Surface2, track, bh / 2);
            float p = Math.Max(0, Math.Min(1000, Percent)) / 1000f;
            if (p > 0)
            {
                Color bar = State == 2 ? Theme.Success : State == 3 ? Theme.Danger : Theme.Accent;
                var fill = new RectangleF(0, by, Math.Max(bh, (Width - 1) * p), bh);
                Theme.FillRound(g, bar, fill, bh / 2);
            }
        }
    }

    /// <summary>Campo de texto com moldura arredondada.</summary>
    internal sealed class TextField : Card
    {
        public readonly TextBox Box;

        public TextField(int width)
        {
            Fill = Theme.Surface2;
            BackColor = Theme.Surface2;
            Radius = 8;
            Padding = new Padding(10, 8, 10, 4);
            Size = new Size(width, 36);
            Box = new TextBox { BorderStyle = BorderStyle.None, BackColor = Theme.Surface2, ForeColor = Theme.Text, Dock = DockStyle.Fill, Font = Theme.F(10f) };
            Controls.Add(Box);
            Box.GotFocus += (s, e) => { Stroke = Theme.Accent; Invalidate(); };
            Box.LostFocus += (s, e) => { Stroke = Theme.Border; Invalidate(); };
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Fill = Enabled ? Theme.Surface2 : Theme.Mix(Theme.Surface, Theme.Surface2, 0.5f);
            Box.BackColor = BackColor = Fill;
            Box.ForeColor = Enabled ? Theme.Text : Theme.Faint;
            Invalidate();
            base.OnEnabledChanged(e);
        }
    }

    /// <summary>Renderizador escuro para menus suspensos.</summary>
    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Faint;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, r.X + r.Width / 2 - 4, r.Y + r.Height / 2 - 4, 8, 8);
        }

        private sealed class DarkColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Theme.Surface2; } }
            public override Color ImageMarginGradientBegin { get { return Theme.Surface2; } }
            public override Color ImageMarginGradientMiddle { get { return Theme.Surface2; } }
            public override Color ImageMarginGradientEnd { get { return Theme.Surface2; } }
            public override Color MenuBorder { get { return Theme.Border; } }
            public override Color MenuItemBorder { get { return Theme.SurfaceHover; } }
            public override Color MenuItemSelected { get { return Theme.SurfaceHover; } }
            public override Color MenuItemSelectedGradientBegin { get { return Theme.SurfaceHover; } }
            public override Color MenuItemSelectedGradientEnd { get { return Theme.SurfaceHover; } }
            public override Color SeparatorDark { get { return Theme.Border; } }
            public override Color SeparatorLight { get { return Theme.Border; } }
            public override Color CheckBackground { get { return Theme.Surface2; } }
            public override Color CheckSelectedBackground { get { return Theme.SurfaceHover; } }
            public override Color CheckPressedBackground { get { return Theme.SurfaceHover; } }
        }
    }

    /// <summary>Caixa de texto simples no tema do programa (ex.: renomear slot).</summary>
    internal sealed class InputDialog : Form
    {
        private readonly TextField _field;
        private bool _ok;

        private InputDialog(string title, string prompt, string value, int maxLength)
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = title;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            Theme.ApplyIcon(this);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 190);
            Controls.Add(new Label { Text = title, Font = Theme.F(12.5f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = true, Location = new Point(24, 18), BackColor = Theme.Bg });
            Controls.Add(new Label { Text = prompt, ForeColor = Theme.Dim, AutoSize = true, Location = new Point(26, 50), BackColor = Theme.Bg });
            _field = new TextField(390) { Location = new Point(24, 76) };
            _field.Box.Text = value;
            _field.Box.MaxLength = maxLength;
            Controls.Add(_field);
            var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 60, Padding = new Padding(16, 12, 16, 12), BackColor = Theme.Surface };
            var cancel = new FlatButton("Cancelar", ButtonKind.Secondary) { Margin = new Padding(8, 0, 0, 0) };
            var ok = new FlatButton("Salvar", ButtonKind.Primary) { Margin = new Padding(8, 0, 0, 0) };
            if (ok.Width < 96) ok.Width = 96;
            if (cancel.Width < 96) cancel.Width = 96;
            cancel.Click += (s, e) => Close();
            ok.Click += (s, e) => { _ok = true; Close(); };
            bar.Controls.Add(cancel);
            bar.Controls.Add(ok);
            Controls.Add(bar);
            KeyPreview = true;
            KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape) Close();
                else if (e.KeyCode == Keys.Enter) { _ok = true; e.SuppressKeyPress = true; Close(); }
            };
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkTitleBar(this); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); _field.Box.Focus(); _field.Box.SelectAll(); }

        /// <summary>Retorna o texto digitado, ou null se cancelado.</summary>
        public static string Ask(IWin32Window owner, string title, string prompt, string value, int maxLength)
        {
            using (var d = new InputDialog(title, prompt, value, maxLength))
            {
                d.ShowDialog(owner);
                return d._ok ? d._field.Box.Text.Trim() : null;
            }
        }
    }

    /// <summary>Caixa de diálogo no tema do programa.</summary>
    internal sealed class ModernDialog : Form
    {
        private int _result = -1;
        private Control _safe;

        private ModernDialog(string title, string message, string[] buttons, int primary, Color accent, string glyph)
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = title;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            Theme.ApplyIcon(this);
            StartPosition = FormStartPosition.CenterParent;

            int width = 520;
            var msgFont = Theme.F(10f);
            int textH = TextRenderer.MeasureText(message, msgFont, new Size(width - 96, 2000), TextFormatFlags.WordBreak).Height;
            ClientSize = new Size(width, Math.Min(620, textH + 150));

            var icon = new IconCircle { Accent = accent, Glyph = glyph, Location = new Point(24, 26), Size = new Size(40, 40) };
            Controls.Add(icon);
            Controls.Add(new Label { Text = title, Font = Theme.F(12.5f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = false, Location = new Point(78, 24), Size = new Size(width - 100, 28), BackColor = Theme.Bg });
            var body = new Label { Text = message, Font = msgFont, ForeColor = Theme.Dim, Location = new Point(78, 58), Size = new Size(width - 96, Math.Min(470, textH + 6)), BackColor = Theme.Bg };
            Controls.Add(body);

            var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 64, Padding = new Padding(16, 14, 16, 14), BackColor = Theme.Surface };
            for (int i = buttons.Length - 1; i >= 0; i--)
            {
                int idx = i;
                var kind = i == primary ? (accent == Theme.Danger || accent == Theme.Warning ? ButtonKind.Danger : ButtonKind.Primary) : ButtonKind.Secondary;
                var b = new FlatButton(buttons[i], kind) { Margin = new Padding(8, 0, 0, 0) };
                if (b.Width < 96) b.Width = 96;
                b.Click += (s, e) => { _result = idx; Close(); };
                bar.Controls.Add(b);
                if (i == buttons.Length - 1) _safe = b;   // foco inicial no último botão (o seguro)
            }
            Controls.Add(bar);
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { _result = -1; Close(); } };
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkTitleBar(this); }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_safe != null) _safe.Focus();
        }

        /// <summary>Mostra a caixa; retorna o índice do botão (-1 se fechada).</summary>
        public static int Show(IWin32Window owner, string title, string message, string[] buttons, int primary, Color accent, string glyph)
        {
            using (var d = new ModernDialog(title, message, buttons, primary, accent, glyph))
            {
                d.ShowDialog(owner);
                return d._result;
            }
        }

        public static void Info(IWin32Window owner, string title, string message)
        {
            Show(owner, title, message, new[] { "OK" }, 0, Theme.Accent, Glyphs.Check);
        }

        public static void Warn(IWin32Window owner, string title, string message)
        {
            Show(owner, title, message, new[] { "OK" }, -1, Theme.Warning, "");
        }
    }
}
