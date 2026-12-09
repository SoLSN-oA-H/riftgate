using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace Riftgate
{
    // 友達がいる国を選ぶ。選んだ国のサイト（銀行・役所・買い物など）は中継を通さない
    class CountryPickForm : Form
    {
        readonly ComboBox box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, MaxDropDownItems = 20 };
        readonly List<string> codes = new List<string>();
        public string Code => box.SelectedIndex >= 0 && box.SelectedIndex < codes.Count ? codes[box.SelectedIndex] : null;

        // 規制のある国（その国の一覧も使う）を先に、ほかは名前の順
        static readonly string[] First = { "CN", "RU", "IR" };

        public CountryPickForm(string title, string current)
        {
            Text = title;
            Font = new Font(L.FontName, 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 246);
            BackColor = Color.White;
            Theme.Use(this);

            var help = new Label
            {
                Text = L.T("選んだ国のサイト（銀行・役所・買い物など）は中継を通さず、利用者のいつもの IP から見えます。中国・ロシア・イランは、その国のサイトの一覧も使います（中国はさらに QQ・WeChat・支払いのアプリも直接）。"),
            };
            help.UseCompatibleTextRendering = true;
            help.SetBounds(16, 12, 488, 100);
            box.SetBounds(16, 124, 488, 30);

            var all = new HashSet<string>();
            foreach (var c in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
            {
                try { var r = new RegionInfo(c.Name).TwoLetterISORegionName; if (CountryNames.IsCode(r)) all.Add(r); } catch { }
            }
            foreach (var c in First) all.Add(c);
            if (CountryNames.IsCode(current)) all.Add(current);
            codes.AddRange(First);
            codes.AddRange(all.Except(First).OrderBy(c => CountryNames.Name(c), StringComparer.CurrentCulture));
            foreach (var c in codes) box.Items.Add(CountryNames.Name(c) + " (" + c + ")");
            box.SelectedIndex = Math.Max(0, codes.IndexOf(CountryNames.IsCode(current) ? current : "CN"));

            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
            ok.SetBounds(316, 200, 90, 32);
            var cancel = new Button { Text = L.T("キャンセル"), DialogResult = DialogResult.Cancel };
            cancel.SetBounds(414, 200, 90, 32);
            Controls.AddRange(new Control[] { help, box, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
        }
    }
}
