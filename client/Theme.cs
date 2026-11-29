using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace RiftgateClient
{
    // 画面の明るさ：ふつうは Windows の「アプリのモード」（ライト / ダーク）に合わせる（途中で変えても、すぐ切り替える）。
    // アプリのボタンで「明るい」「暗い」を決めたら、そちらを使う
    // （ホストのアプリにも同じものがある。直すときは両方とも直す）
    static class Theme
    {
        public static bool Dark { get; private set; } = Detect();
        public static string Mode { get; private set; }   // null = Windows に合わせる、"light" / "dark" = 自分で決めた

        static bool Detect()
        {
            if (Mode == "dark") return true;
            if (Mode == "light") return false;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }

        public static Color Back => Dark ? Color.FromArgb(32, 32, 32) : Color.White;
        // 文字の色。真っ白・真っ黒にはしない（差が大きすぎてまぶしくならないように。それでも読みやすさの目安 WCAG の基準は十分に超える）
        public static Color Fore => Dark ? Color.FromArgb(225, 225, 225) : Color.FromArgb(26, 26, 26);
        static readonly Color Field = Color.FromArgb(43, 43, 43);       // 入力欄・一覧
        static readonly Color Soft = Color.FromArgb(38, 38, 38);        // 読むだけの欄
        public static Color ButtonBack => Dark ? Color.FromArgb(55, 55, 55) : Color.WhiteSmoke;
        public static Color DisabledBack => Dark ? Color.FromArgb(48, 48, 48) : Color.Gainsboro;
        public static Color DisabledFore => Dark ? Color.FromArgb(120, 120, 120) : Color.Gray;
        static readonly Color Border = Color.FromArgb(90, 90, 90);
        // 「開発者を支援」のピンク（VRC Stream Server と同じ色。どちらの背景でも明るさの比 4.5 以上）
        public static Color Heart => Dark ? Color.FromArgb(255, 120, 150) : Color.FromArgb(180, 35, 80);
        static readonly Color Link = Color.FromArgb(110, 170, 255);

        // 状態の色を、背景に合わせて読みやすい色にする（どれも文字と背景の明るさの比が 4.5 以上）
        public static Color Fix(Color c)
        {
            if (!Dark)
            {
                if (c == Color.DarkOrange) return Color.FromArgb(184, 86, 0);   // 白地に DarkOrange は薄すぎる（比 2.3）
                if (c == Color.SeaGreen) return Color.FromArgb(30, 122, 72);
                if (c == Color.Black || c == SystemColors.ControlText) return Fore;
                return c;
            }
            if (c == Color.DimGray || c == Color.Gray) return Color.FromArgb(160, 160, 160);
            if (c == Color.Firebrick) return Color.FromArgb(255, 115, 115);
            if (c == Color.SeaGreen) return Color.FromArgb(90, 205, 140);
            if (c == Color.DarkOrange) return Color.FromArgb(255, 175, 70);
            if (c == Color.Black || c == SystemColors.ControlText) return Fore;
            return c;
        }

        // 最初に見たときの色（＝ライトの色）。ライトに戻すときはこれに戻す
        class Orig { public Color Fore, Back; public FlatStyle Flat; public bool VisualBack; public BorderStyle Border; }
        static readonly Dictionary<Control, Orig> origs = new Dictionary<Control, Orig>();

        static event Action Changed;   // 明るさが変わった（切り替えボタンの絵を変える）
        static readonly List<Tuple<Form, Action>> forms = new List<Tuple<Form, Action>>();
        static bool watching;

        // 明るさを決める（null = Windows に合わせる）。開いている画面も、その場で入れ直す
        public static void SetMode(string mode)
        {
            Mode = mode == "dark" || mode == "light" ? mode : null;
            Update();
        }

        static void Update()
        {
            bool dark = Detect();
            if (dark == Dark) return;
            Dark = dark;
            Changed?.Invoke();
            foreach (var t in forms.ToArray())
            {
                var f = t.Item1;
                if (f.IsDisposed || !f.IsHandleCreated) continue;
                f.BeginInvoke((Action)(() =>
                {
                    if (f.IsDisposed) return;
                    f.SuspendLayout();
                    Apply(f);
                    TitleBar(f);
                    t.Item2?.Invoke();
                    f.ResumeLayout();
                    f.Invalidate(true);
                }));
            }
        }

        // フォームを登録する：表示する前に色を入れ、明るさが変わったら入れ直して refresh を呼ぶ
        public static void Use(Form f, Action refresh = null)
        {
            f.Load += (s, e) => { Apply(f); refresh?.Invoke(); };
            f.HandleCreated += (s, e) => TitleBar(f);
            var t = Tuple.Create(f, refresh);
            lock (forms) forms.Add(t);
            f.FormClosed += (s, e) => { lock (forms) forms.Remove(t); };
            if (!watching)
            {
                watching = true;
                // Windows の設定が変わったとき（自分で決めているときは無視）
                SystemEvents.UserPreferenceChanged += (s, e) =>
                {
                    if (Mode == null && (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color))
                    {
                        var f0 = forms.Count > 0 ? forms[0].Item1 : null;
                        if (f0 != null && f0.IsHandleCreated && !f0.IsDisposed) f0.BeginInvoke((Action)Update);
                    }
                };
            }
        }

        // 明るさを切り替えるボタン（左クリック：明るい ↔ 暗い、右クリック：Windows に合わせる）。
        // save には、決めた明るさ（null = Windows に合わせる）を設定に残す処理を渡す
        public static Button ToggleButton(Func<string, string> t, Action<string> save)
        {
            var b = new Button { Font = new Font("Segoe UI Symbol", 11f), TabStop = false };
            var tip = new ToolTip();
            void Label()
            {
                b.Text = Dark ? "☀" : "☾";   // 暗いときは太陽（明るくする）、明るいときは月（暗くする）
                tip.SetToolTip(b, (Dark ? t("明るい画面にする") : t("暗い画面にする")) + Environment.NewLine + t("右クリック：Windows の設定に合わせる"));
            }
            void Set(string mode) { save(mode); SetMode(mode); Label(); }
            b.Click += (s, e) => Set(Dark ? "light" : "dark");
            b.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var m = new ContextMenuStrip();
                ((ToolStripMenuItem)m.Items.Add(t("Windows の設定に合わせる"), null, (o, a) => Set(null))).Checked = Mode == null;
                ((ToolStripMenuItem)m.Items.Add(t("明るい画面"), null, (o, a) => Set("light"))).Checked = Mode == "light";
                ((ToolStripMenuItem)m.Items.Add(t("暗い画面"), null, (o, a) => Set("dark"))).Checked = Mode == "dark";
                m.Closed += (o, a) => b.BeginInvoke((Action)m.Dispose);
                m.Show(b, e.Location);
            };
            b.HandleCreated += (s, e) => Label();
            Action changed = () => { if (!b.IsDisposed) Label(); };
            Changed += changed;
            b.Disposed += (s, e) => Changed -= changed;
            Label();
            return b;
        }

        public static void Apply(Control root)
        {
            ToolStripManager.Renderer = Dark ? new DarkRenderer() : new ToolStripProfessionalRenderer();
            Record(root);   // 色を変える前に、全部の元の色を覚える（親の色を変えると、子の「受け継いだ色」も変わって見えるため）
            Walk(root);
        }

        static void Record(Control c)
        {
            if (!origs.ContainsKey(c))
            {
                var o = new Orig();
                o.Fore = c.ForeColor; o.Back = c.BackColor;
                if (c is ButtonBase b) { o.Flat = b.FlatStyle; o.VisualBack = b.UseVisualStyleBackColor; }
                if (c is TextBox t) o.Border = t.BorderStyle;
                origs[c] = o;
                c.Disposed += (s, e) => origs.Remove(c);
                if (c is CheckBox || c is Button || c is Label) c.Paint += PaintDark;
                if (c is ComboBox cb0) cb0.DrawItem += DrawCombo;
                if (c is ListView lv0)
                {
                    lv0.DrawColumnHeader += DrawHeader;
                    lv0.DrawItem += (s, e) => { };   // 行は列ごとに描く（DrawSubItem）
                    lv0.DrawSubItem += DrawRow;
                }
            }
            foreach (Control child in c.Controls) Record(child);
        }

        static void Walk(Control c)
        {
            var o = origs.TryGetValue(c, out var x) ? x : null;
            if (o == null) { Record(c); o = origs[c]; }
            switch (c)
            {
                case Form _:
                    c.BackColor = Dark ? Back : o.Back;
                    c.ForeColor = Dark ? Fore : Fix(o.Fore);
                    break;
                case TextBox t:
                    t.BackColor = Dark ? (t.ReadOnly ? Soft : Field) : o.Back;
                    t.ForeColor = Dark ? Fore : o.Fore;
                    t.BorderStyle = Dark ? BorderStyle.FixedSingle : o.Border;
                    WindowTheme(t, Dark ? "DarkMode_Explorer" : null);
                    break;
                case ComboBox cb:
                    cb.BackColor = Dark ? Field : o.Back;
                    cb.ForeColor = Dark ? Fore : o.Fore;
                    cb.FlatStyle = FlatStyle.Standard;   // 暗いときは DarkMode_CFD で、矢印の所も暗い灰色になる（Flat だと黒くなる）
                    // 暗いときは自分で描く（選んでいる間に白地・黒字になるのを防ぐ）
                    cb.DrawMode = Dark ? DrawMode.OwnerDrawFixed : DrawMode.Normal;
                    WindowTheme(cb, Dark ? "DarkMode_CFD" : null);
                    break;
                case ListView lv:
                    lv.BackColor = Dark ? Field : o.Back;
                    lv.ForeColor = Dark ? Fore : o.Fore;
                    lv.OwnerDraw = Dark;   // 暗いときは行を自分で描く（選んだ行が白い帯になって、まぶしくならないように）
                    // 一覧そのものには Windows のダーク用の描き方を当てない（余白が変わって、列の文が切れるため）。見出しだけ暗くする
                    if (lv.IsHandleCreated) { var hdr = SendMessage(lv.Handle, 0x101F, IntPtr.Zero, IntPtr.Zero); if (hdr != IntPtr.Zero) SetWindowTheme(hdr, Dark ? "DarkMode_ItemsView" : null, null); }
                    break;
                case LinkLabel l:
                    l.LinkColor = Dark ? Link : Color.FromArgb(0, 0, 255);
                    l.ActiveLinkColor = Dark ? Color.FromArgb(160, 200, 255) : Color.Red;
                    l.VisitedLinkColor = Dark ? Link : Color.FromArgb(128, 0, 128);
                    l.DisabledLinkColor = Dark ? DisabledFore : Color.FromArgb(133, 133, 133);
                    l.ForeColor = Fix(o.Fore);
                    break;
                case CheckBox ch:
                    ch.ForeColor = Dark ? Fore : Fix(o.Fore);
                    ch.FlatStyle = Dark ? FlatStyle.Flat : o.Flat;
                    if (Dark) { ch.FlatAppearance.BorderColor = Border; ch.FlatAppearance.CheckedBackColor = Field; }
                    break;
                case Button b when !"keep".Equals(b.Tag):
                    b.FlatStyle = Dark ? FlatStyle.Flat : o.Flat;
                    if (Dark) { b.BackColor = ButtonBack; b.ForeColor = Fore; b.FlatAppearance.BorderColor = Border; }
                    else { b.BackColor = o.Back; b.ForeColor = o.Fore; b.UseVisualStyleBackColor = o.VisualBack; }
                    break;
                case Label _:
                case GroupBox _:
                    c.ForeColor = Fix(o.Fore);
                    break;
            }
            foreach (Control child in c.Controls) Walk(child);
        }

        static readonly Color Accent = Color.FromArgb(76, 160, 255);

        // 暗いときの描き直し。Windows の「押せない」ときの文字は背景を暗くしたぶん真っ黒になるので、読める灰色で描き直す。
        // チェックボックスは、枠と印がはっきり見えるように全部描く
        static void PaintDark(object sender, PaintEventArgs e)
        {
            if (!Dark) return;
            var c = (Control)sender;
            var g = e.Graphics;
            var r = c.ClientRectangle;
            float k = c.DeviceDpi / 96f;
            if (c is CheckBox ch)
            {
                using (var bg = new SolidBrush(c.BackColor)) g.FillRectangle(bg, r);
                int size = (int)Math.Round(14 * k);
                var box = new Rectangle((int)Math.Round(1 * k), (r.Height - size) / 2, size, size);
                bool on = ch.Checked;
                var edge = !c.Enabled ? Color.FromArgb(95, 95, 95) : on ? Accent : Color.FromArgb(170, 170, 170);
                using (var fill = new SolidBrush(on ? (c.Enabled ? Accent : Color.FromArgb(80, 80, 80)) : Field)) g.FillRectangle(fill, box);
                using (var pen = new Pen(edge, Math.Max(1f, k))) g.DrawRectangle(pen, box);
                if (on)
                {
                    var old = g.SmoothingMode;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var pen = new Pen(c.Enabled ? Color.FromArgb(20, 20, 20) : Color.FromArgb(150, 150, 150), 2f * k))
                        g.DrawLines(pen, new[] { new PointF(box.X + size * 0.22f, box.Y + size * 0.52f), new PointF(box.X + size * 0.42f, box.Y + size * 0.72f), new PointF(box.X + size * 0.78f, box.Y + size * 0.30f) });
                    g.SmoothingMode = old;
                }
                int x = box.Right + (int)Math.Round(4 * k);
                TextRenderer.DrawText(g, c.Text, c.Font, new Rectangle(x, 0, r.Width - x, r.Height), c.Enabled ? Fore : DisabledFore,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                return;
            }
            if (c.Enabled) return;
            if (c is Button)
            {
                using (var bg = new SolidBrush(DisabledBack)) g.FillRectangle(bg, r);
                using (var pen = new Pen(Color.FromArgb(70, 70, 70))) g.DrawRectangle(pen, 0, 0, r.Width - 1, r.Height - 1);
                TextRenderer.DrawText(g, c.Text, c.Font, r, DisabledFore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                return;
            }
            if (c is Label l)
            {
                using (var bg = new SolidBrush(c.BackColor)) g.FillRectangle(bg, r);
                TextRenderer.DrawText(g, c.Text, c.Font, r, DisabledFore, Align(l.TextAlign) | TextFormatFlags.WordBreak);
            }
        }

        static TextFormatFlags Align(ContentAlignment a)
        {
            var f = TextFormatFlags.Default;
            if ((a & (ContentAlignment.TopCenter | ContentAlignment.MiddleCenter | ContentAlignment.BottomCenter)) != 0) f |= TextFormatFlags.HorizontalCenter;
            if ((a & (ContentAlignment.TopRight | ContentAlignment.MiddleRight | ContentAlignment.BottomRight)) != 0) f |= TextFormatFlags.Right;
            if ((a & (ContentAlignment.MiddleLeft | ContentAlignment.MiddleCenter | ContentAlignment.MiddleRight)) != 0) f |= TextFormatFlags.VerticalCenter;
            if ((a & (ContentAlignment.BottomLeft | ContentAlignment.BottomCenter | ContentAlignment.BottomRight)) != 0) f |= TextFormatFlags.Bottom;
            return f;
        }

        // 一覧の見出し（暗いときだけ）。Windows のダーク用の見出しは黒地に暗い灰色の字で読みにくいので、自分で描く
        static void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            var lv = (ListView)sender;
            using (var bg = new SolidBrush(Color.FromArgb(52, 52, 52))) e.Graphics.FillRectangle(bg, e.Bounds);
            using (var pen = new Pen(Color.FromArgb(80, 80, 80)))
            {
                e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + 3, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            }
            var col = lv.Columns[e.ColumnIndex];
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                        (col.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : col.TextAlign == HorizontalAlignment.Center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left);
            float k = lv.DeviceDpi / 96f;
            TextRenderer.DrawText(e.Graphics, col.Text, lv.Font, Rectangle.Inflate(e.Bounds, -(int)Math.Round(6 * k), 0), Color.FromArgb(200, 200, 200), flags);
        }

        // 一覧の 1 マス（暗いときだけ）。選んだ行は暗い青、文字はその列の色
        static void DrawRow(object sender, DrawListViewSubItemEventArgs e)
        {
            var lv = (ListView)sender;
            bool sel = e.Item.Selected;
            using (var bg = new SolidBrush(sel ? (lv.Focused ? Color.FromArgb(38, 79, 120) : Color.FromArgb(58, 58, 58)) : Field)) e.Graphics.FillRectangle(bg, e.Bounds);
            var col = lv.Columns[e.ColumnIndex];
            var color = e.Item.UseItemStyleForSubItems ? e.Item.ForeColor : e.SubItem.ForeColor;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                        (col.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : col.TextAlign == HorizontalAlignment.Center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left);
            float k = lv.DeviceDpi / 96f;   // 余白はふつうの一覧と同じくらい（左右 6）
            var r = Rectangle.Inflate(e.Bounds, -(int)Math.Round(6 * k), 0);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, lv.Font, r, color, flags);
        }

        // 言語の欄など（暗いときだけ自分で描く）
        static void DrawCombo(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            var cb = (ComboBox)sender;
            bool list = (e.State & DrawItemState.ComboBoxEdit) == 0;
            bool sel = list && (e.State & DrawItemState.Selected) != 0;
            using (var bg = new SolidBrush(sel ? Color.FromArgb(65, 65, 65) : Field)) e.Graphics.FillRectangle(bg, e.Bounds);
            TextRenderer.DrawText(e.Graphics, cb.GetItemText(cb.Items[e.Index]), e.Font, e.Bounds, cb.Enabled ? Fore : DisabledFore,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        static void WindowTheme(Control c, string name)
        {
            if (c.IsHandleCreated) SetWindowTheme(c.Handle, name, null);
            else
            {
                EventHandler h = null;
                h = (s, e) => { c.HandleCreated -= h; SetWindowTheme(c.Handle, Dark ? name : null, null); };
                c.HandleCreated += h;
            }
        }

        // タイトルバーも暗くする（Windows 10 20H1 以降は 20、それより前は 19）
        static void TitleBar(Form f)
        {
            if (!f.IsHandleCreated) return;
            int v = Dark ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(f.Handle, 20, ref v, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref v, 4);
                SetWindowPos(f.Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);   // 枠を描き直す（動かさない）
            }
            catch { }
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string idList);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        // メニュー（右クリック・右下のアイコン）を暗くする
        class DarkRenderer : ToolStripProfessionalRenderer
        {
            public DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Fore : DisabledFore;
                base.OnRenderItemText(e);
            }
            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Fore; base.OnRenderArrow(e); }
        }

        class DarkColors : ProfessionalColorTable
        {
            static readonly Color Bg = Color.FromArgb(43, 43, 43), Sel = Color.FromArgb(65, 65, 65), Line = Color.FromArgb(70, 70, 70);
            public override Color ToolStripDropDownBackground => Bg;
            public override Color ImageMarginGradientBegin => Bg;
            public override Color ImageMarginGradientMiddle => Bg;
            public override Color ImageMarginGradientEnd => Bg;
            public override Color MenuBorder => Line;
            public override Color MenuItemBorder => Sel;
            public override Color MenuItemSelected => Sel;
            public override Color MenuItemSelectedGradientBegin => Sel;
            public override Color MenuItemSelectedGradientEnd => Sel;
            public override Color MenuItemPressedGradientBegin => Sel;
            public override Color MenuItemPressedGradientEnd => Sel;
            public override Color SeparatorDark => Line;
            public override Color SeparatorLight => Line;
            public override Color CheckBackground => Sel;
            public override Color CheckSelectedBackground => Sel;
            public override Color CheckPressedBackground => Sel;
        }
    }
}
