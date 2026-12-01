using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Riftgate
{
    // 友達のデバイス：1 つのリンクで使えるデバイスの数と、登録したデバイスの一覧（国の判定・今の速さ・今月の通信量。外せる）
    class DevicesForm : Form
    {
        readonly NumericUpDown max = new NumericUpDown { Minimum = 0, Maximum = 10 };
        readonly ListView list = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable };
        readonly List<Device> devices;
        readonly Friend friend;
        readonly Timer refresh = new Timer { Interval = 2000 };
        public int MaxDevices => (int)max.Value;
        public List<string> Removed { get; } = new List<string>();

        public DevicesForm(Friend f)
        {
            friend = f;
            Text = L.F("「{0}」のデバイス", f.Name);
            Font = new Font(L.FontName, 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1060, 500);
            BackColor = Color.White;
            Theme.Use(this);
            devices = Settings.DevicesOf(f).ToList();

            var help = new Label
            {
                Text = L.T("友達のアプリは、初めてつないだときに、そのデバイスをサーバーに登録します。登録できる数を超えると、ほかのデバイスではつながりません（リンクを人に渡しても使えません）。"),
            };
            help.UseCompatibleTextRendering = true;
            help.SetBounds(16, 12, 1028, 44);
            var lblMax = new Label { Text = L.T("このリンクで使えるデバイスの数：") };
            lblMax.SetBounds(16, 64, 300, 26);
            lblMax.TextAlign = ContentAlignment.MiddleLeft;
            max.SetBounds(320, 64, 70, 28);
            max.Value = Math.Max(0, Math.Min(10, Settings.MaxDevicesOf(f)));
            var lblZero = new Label { Text = L.T("0 は制限なし（iPhone などほかのアプリで使う友達は 0 にします）"), ForeColor = Color.DimGray, Font = new Font(L.FontName, 9f) };
            lblZero.UseCompatibleTextRendering = true;
            lblZero.SetBounds(16, 96, 1028, 22);

            list.SetBounds(16, 124, 1028, 180);
            list.Columns.Add(L.T("デバイス"), 90);
            list.Columns.Add(L.T("国の判定"), 260);
            list.Columns.Add(L.T("IP の国"), 120);
            list.Columns.Add(L.T("今の速さ"), 100);
            list.Columns.Add(L.T("今月"), 100);
            list.Columns.Add(L.T("最後に使った"), 165);
            list.Columns.Add(L.T("登録した日時"), 165);
            Fill();
            var info = new Label
            {
                Text = L.T("速さは 2 秒ごと、国の判定・IP の国・今月の通信量は 2 分ごとにサーバーから届きます。「－」はまだ届いていないものです（前の版のアプリなど）。"),
                ForeColor = Color.DimGray, Font = new Font(L.FontName, 9f),
            };
            info.UseCompatibleTextRendering = true;
            info.SetBounds(16, 308, 1028, 40);
            var remove = new Button { Text = L.T("選んだデバイスを外す") };
            remove.SetBounds(16, 352, 240, 34);
            remove.Click += (s, e) =>
            {
                var sel = list.SelectedIndices.Cast<int>().Where(i => i < devices.Count).Select(i => devices[i]).ToList();
                if (sel.Count == 0) return;
                foreach (var d in sel) { devices.Remove(d); Removed.Add(d.Id); }
                Fill();
            };
            var note = new Label { Text = L.T("外したデバイスはつながらなくなります（そのデバイスからまたつなぐと、空いた分に登録し直されます）。友達も、自分のアプリの「このデバイスの登録を外す」で外せます。"), ForeColor = Color.DimGray, Font = new Font(L.FontName, 9f) };
            note.UseCompatibleTextRendering = true;
            note.SetBounds(16, 392, 1028, 44);

            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
            ok.SetBounds(856, 454, 90, 32);
            var cancel = new Button { Text = L.T("キャンセル"), DialogResult = DialogResult.Cancel };
            cancel.SetBounds(954, 454, 90, 32);
            Controls.AddRange(new Control[] { help, lblMax, max, lblZero, list, info, remove, note, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
            // 使える数を、登録した数より少なくしたときは、どれを外すか先に選んでもらう（数を減らしただけでは、もう登録したデバイスは止まらないため）
            FormClosing += (s, e) =>
            {
                if (DialogResult != DialogResult.OK || MaxDevices == 0 || devices.Count <= MaxDevices) return;
                MessageBox.Show(this, L.F("登録したデバイスが {0} 台あります。使える数（{1} 台）になるまで、使っていないデバイスを選んで外してから OK を押してください。", devices.Count, MaxDevices), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                e.Cancel = true;
            };
            // 開いている間も、新しく届いた数字に書き換える（2 秒ごと。行は消さないので、選んだデバイスはそのまま）
            refresh.Tick += (s, e) => UpdateRows();
            refresh.Start();
            FormClosed += (s, e) => refresh.Dispose();
        }

        void Fill()
        {
            list.BeginUpdate();
            list.Items.Clear();
            foreach (var d in devices)
                list.Items.Add(new ListViewItem(Row(d)));
            if (devices.Count == 0) list.Items.Add(new ListViewItem(new[] { L.T("（まだありません）"), "", "", "", "", "", "" }) { ForeColor = Color.Gray });
            list.EndUpdate();
        }

        void UpdateRows()
        {
            for (int i = 0; i < devices.Count && i < list.Items.Count; i++)
            {
                var row = Row(devices[i]);
                var it = list.Items[i];
                for (int c = 1; c < row.Length && c < it.SubItems.Count; c++)
                    if (it.SubItems[c].Text != row[c]) it.SubItems[c].Text = row[c];
            }
        }

        // 一覧の 1 行。数字は、サーバーから届いた最新の控え（同じ ID のもの）から読む
        string[] Row(Device d)
        {
            var now = (friend.Devices ?? new List<Device>()).FirstOrDefault(x => x.Id == d.Id) ?? d;
            return new[] { d.Kind == "android" ? "Android" : "Windows", RegionText(now), CountryNames.IsCode(now.IpCountryCode) ? CountryNames.Name(now.IpCountryCode) : "－", RateText(now), UsedText(now), When(now.Seen), When(now.Added) };
        }

        static string RegionText(Device d)
        {
            // アプリがまだ知らせていない（前の版など）ときは、サーバーが送り元の IP で決めた国
            if (string.IsNullOrEmpty(d.Region))
                return d.IpCountry == "cn" || d.IpCountry == "other" ? L.F("{0}（{1}）", Device.PlaceName(d), "IP") : "－";
            string why;
            switch (d.RegionWhy)
            {
                case "host": why = L.T("ホストの指定"); break;
                case "tz": why = L.T("時間帯"); break;
                case "region": why = L.T("地域の設定"); break;
                case "lang": why = L.T("言語"); break;
                case "net": why = L.T("携帯の電波"); break;
                case "sim": why = "SIM"; break;
                case "keep": why = L.T("前回のまま"); break;
                case "probe": why = L.T("接続の試し"); break;
                case "ip": why = "IP"; break;
                default: why = null; break;
            }
            // アプリが決めた国（その国のサイトは中継を通さない）。前の版のアプリは「中国」「中国以外」
            var place = d.Region == "cn" ? L.T("中国") : d.Region == "other" ? L.T("中国以外") : d.Region == "none" ? L.T("全部中継") : CountryNames.Name(d.Region);
            return why == null ? place : L.F("{0}（{1}）", place, why);
        }

        // 最後に使ったのが 3 分以内なら、今使っているとみなして速さを出す（サーバーは 1 分ごと、この PC は 2 分ごとに読むため）
        static string RateText(Device d)
        {
            if (!DateTime.TryParse(d.Seen, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
                || DateTime.UtcNow - t > TimeSpan.FromMinutes(3)) return "－";
            double mbps = d.Rate * 8 / 1e6;
            return mbps >= 1 ? mbps.ToString("0.0") + " Mbps" : (d.Rate * 8 / 1e3).ToString("0") + " kbps";
        }

        static string UsedText(Device d)
        {
            if (d.UsedMonth != DateTime.UtcNow.ToString("yyyy-MM")) return string.IsNullOrEmpty(d.UsedMonth) ? "－" : "0 MB";
            long b = d.UsedBytes;
            return b >= 1_000_000_000 ? (b / 1e9).ToString("0.0") + " GB" : (b / 1e6).ToString("0") + " MB";
        }

        static string When(string utc) =>
            DateTime.TryParse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
                ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "－";
    }
}
