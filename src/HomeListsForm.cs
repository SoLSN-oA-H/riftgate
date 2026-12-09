using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Riftgate
{
    // 「家から出す」で家から出すサイトとアプリを決める画面（1 行に 1 つ）
    class HomeListsForm : Form
    {
        readonly TextBox txtSites = new TextBox(), txtApps = new TextBox();
        public List<string> Sites { get; private set; }
        public List<string> Apps { get; private set; }

        public HomeListsForm(IEnumerable<string> sites, IEnumerable<string> apps)
        {
            Text = L.T("家から出すサイトとアプリ");
            Font = new Font(L.FontName, 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;
            Theme.Use(this);
            ClientSize = new Size(560, 520);

            var help = new Label
            {
                Text = L.T("「家から出す」を設定した利用者が、下に記載のアプリで下に記載のサイトを開くときだけ、管理者の家の回線を使います。\n項目を追加するほど、利用者の通信やアカウントが管理者の家の IP と結び付きやすくなります。必要な項目だけを登録してください。"),
                UseCompatibleTextRendering = true,
            };
            help.SetBounds(16, 12, 528, 110);
            var lblSites = new Label { Text = L.T("サイト（1 行に 1 つ。例：abema.tv）"), UseCompatibleTextRendering = true };
            lblSites.SetBounds(16, 126, 260, 66);
            txtSites.SetBounds(16, 194, 260, 262);
            var lblApps = new Label { Text = L.T("アプリ（1 行に 1 つ。例：VRChat.exe。大文字・小文字も同じに）"), UseCompatibleTextRendering = true };
            lblApps.SetBounds(284, 126, 260, 66);
            txtApps.SetBounds(284, 194, 260, 262);
            foreach (var t in new[] { txtSites, txtApps })
            {
                t.Multiline = true; t.ScrollBars = ScrollBars.Vertical; t.AcceptsReturn = true; t.WordWrap = false;
                t.Font = new Font("Consolas", 10f);
            }
            txtSites.Text = string.Join("\r\n", sites);
            txtApps.Text = string.Join("\r\n", apps);

            var reset = new Button { Text = L.T("元に戻す") };
            reset.SetBounds(16, 470, 140, 34);
            reset.Click += (s, e) => { txtSites.Text = string.Join("\r\n", Settings.DefaultHomeSites); txtApps.Text = string.Join("\r\n", Settings.DefaultHomeApps); };
            var ok = new Button { Text = L.T("保存"), DialogResult = DialogResult.OK };
            ok.SetBounds(334, 470, 100, 34);
            var cancel = new Button { Text = L.T("キャンセル"), DialogResult = DialogResult.Cancel };
            cancel.SetBounds(444, 470, 100, 34);
            Controls.AddRange(new Control[] { help, lblSites, txtSites, lblApps, txtApps, reset, ok, cancel });
            CancelButton = cancel;

            FormClosing += (s, e) =>
            {
                if (DialogResult != DialogResult.OK) return;
                var site = Lines(txtSites.Text).Select(NormalizeSite).Distinct().ToList();
                var app = Lines(txtApps.Text).Distinct().ToList();
                var badSite = site.FirstOrDefault(x => !Settings.ValidSite(x));
                var badApp = app.FirstOrDefault(x => !Settings.ValidApp(x));
                string err = null;
                if (site.Count == 0 || app.Count == 0) err = L.T("サイトとアプリを、それぞれ 1 つ以上入れてください。");
                else if (badSite != null) err = L.F("このサイトは使えません（形が正しくないか、だれでも下の名前を作れるドメインです）：{0}", badSite);
                else if (badApp != null) err = L.F("アプリの形が正しくありません（〜.exe）：{0}", badApp);
                else if (site.Count > Settings.MaxHomeSites || app.Count > Settings.MaxHomeApps) err = L.F("サイトは {0} 個まで、アプリは {1} 個までです。", Settings.MaxHomeSites, Settings.MaxHomeApps);
                if (err != null) { MessageBox.Show(this, err, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); e.Cancel = true; return; }
                Sites = site; Apps = app;
            };
        }

        static IEnumerable<string> Lines(string t) => t.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0);

        // 「https://www.abema.tv/xxx」のように貼っても、名前（abema.tv）だけにする
        static string NormalizeSite(string s)
        {
            s = s.Trim().ToLowerInvariant();
            int i = s.IndexOf("://", StringComparison.Ordinal); if (i >= 0) s = s.Substring(i + 3);
            int j = s.IndexOfAny(new[] { '/', ':', '?', '#' }); if (j >= 0) s = s.Substring(0, j);
            if (s.StartsWith("*.")) s = s.Substring(2);
            if (s.StartsWith("www.")) s = s.Substring(4);
            return s.TrimEnd('.');
        }
    }
}
