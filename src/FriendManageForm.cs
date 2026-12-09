using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Riftgate
{
    // 友達の管理：選んだ友達について変えられることを、1 つの画面にまとめる
    // （名前・友達に送るもの・上限・出口・家から出す許可・友達がいる国・デバイス・台数のお願いの許可・削除）。
    // 何人か選んだときは、まとめてできるもの（上限・家から出す許可・友達がいる国・デバイスの数・台数のお願いの許可・削除）だけ押せる。
    // 操作そのものはメインの画面のものを呼ぶ（メインの画面の一覧で選んだままにしておく）
    class FriendManageForm : Form
    {
        public class Actions
        {
            public Action Rename, ShowQr, ChangeCap, Devices, MaxDevicesMany, Remove;
            public Action<Control> ExitMenu;          // 出口を変えるメニューを、このボタンの下に出す
            public Action<Control> HomeMenu, RegionMenu, MoreMenu;          // 家から出す許可・友達がいる国・台数のお願いの許可を変えるメニュー（選んだ友達全員に）
            public Func<List<Friend>, string> HomeText, RegionText, MoreText;
            public Func<Friend, string> Usage, Exit;  // 今月の使用量 / 上限、出口の文
            public Func<List<Friend>, string> Names;  // 「时雨、饱包 ほか 3 人」
            public Func<bool> CanAct;                 // 作業中・確認中でなければ true
            public Func<bool> HasServer;
        }

        readonly List<Friend> fs;
        readonly Actions a;
        bool Many => fs.Count > 1;
        readonly Label vName = new Label(), vSend = new Label(), vUsage = new Label(), vExit = new Label(), vHome = new Label(), vRegion = new Label(), vDev = new Label(), vMore = new Label(), note = new Label();
        readonly Button bRename = new Button(), bQr = new Button(), bCap = new Button(), bExit = new Button(), bHome = new Button(), bRegion = new Button(), bDev = new Button(), bMore = new Button(), bRemove = new Button(), bClose = new Button();

        public FriendManageForm(List<Friend> friends, Actions a)
        {
            fs = friends; this.a = a;
            Font = new Font(L.FontName, 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;

            int y = 16;
            void Row(string name, Label value, Button b, Action click)
            {
                var n = new Label { Text = name, ForeColor = Color.DimGray, TextAlign = ContentAlignment.MiddleLeft };
                n.SetBounds(16, y, 132, 32);
                value.SetBounds(150, y, 230, 32);
                value.TextAlign = ContentAlignment.MiddleLeft;
                value.AutoEllipsis = true;
                b.SetBounds(386, y, 178, 32);
                b.Click += (s, e) => { click(); UpdateView(); };
                Controls.AddRange(new Control[] { n, value, b });
                y += 42;
            }
            Row(L.T("名前"), vName, bRename, () => a.Rename());
            Row(L.T("利用者に送る"), vSend, bQr, () => a.ShowQr());
            Row(L.T("今月 / 上限"), vUsage, bCap, () => a.ChangeCap());
            Row(L.T("出口"), vExit, bExit, () => a.ExitMenu(bExit));
            Row(L.T("家から出す"), vHome, bHome, () => a.HomeMenu(bHome));
            Row(L.T("利用者がいる国"), vRegion, bRegion, () => a.RegionMenu(bRegion));
            Row(L.T("デバイス"), vDev, bDev, () => { if (Many) a.MaxDevicesMany(); else a.Devices(); });
            Row(L.T("台数の引き上げ申請"), vMore, bMore, () => a.MoreMenu(bMore));
            bRename.Text = L.T("名前を変える…");
            bQr.Text = L.T("表示する…");
            bCap.Text = L.T("上限を変える…");
            bExit.Text = L.T("出口を変える") + " ▾";
            bHome.Text = L.T("許可を変える") + " ▾";
            bRegion.Text = L.T("国を変える") + " ▾";
            bMore.Text = L.T("許可を変える") + " ▾";
            bDev.Text = Many ? L.T("デバイスの数を変える…") : L.T("デバイス…");
            vSend.Text = L.T("リンクと QR コード");
            // 何人か選んだとき：1 人ずつしか変えられないものを書いておく
            note.Text = L.T("名前・リンクと QR・出口は、1 人ずつ変えます。");
            note.ForeColor = Color.DimGray;
            note.Font = new Font(L.FontName, 9f);
            note.SetBounds(16, y, 548, 22);
            note.Visible = Many;
            if (Many) y += 26;

            bRemove.Text = Many ? L.T("選んだ利用者を削除…") : L.T("この利用者を削除…");
            bRemove.SetBounds(16, y + 10, 200, 34);
            bRemove.Click += (s, e) => { a.Remove(); UpdateView(); };   // 削除したら、メインの画面がこの画面を閉じる
            bClose.Text = L.T("閉じる");
            bClose.DialogResult = DialogResult.Cancel;
            bClose.SetBounds(464, y + 10, 100, 34);
            Controls.AddRange(new Control[] { note, bRemove, bClose });
            CancelButton = bClose;
            ClientSize = new Size(580, y + 10 + 34 + 16);
            Theme.Use(this, UpdateView);
            UpdateView();
        }

        // 今の値を入れ直す（メインの画面が書き換わったときにも呼ばれる）
        public void UpdateView()
        {
            if (IsDisposed) return;
            Text = Many ? L.F("{0} 人の管理", fs.Count) : L.F("「{0}」の管理", fs[0].Name);
            vName.Text = Many ? a.Names(fs) : fs[0].Name;
            vUsage.Text = Many ? L.F("{0} 人", fs.Count) : a.Usage(fs[0]);
            vExit.Text = Many ? "－" : a.Exit(fs[0]);
            vHome.Text = a.HomeText(fs);
            vRegion.Text = a.RegionText(fs);
            vMore.Text = a.MoreText(fs);
            if (Many)
            {
                var ms = fs.Select(Settings.MaxDevicesOf).Distinct().ToList();
                vDev.Text = ms.Count > 1 ? L.T("人によって違う") : ms[0] == 0 ? L.T("制限なし") : L.F("{0} 台まで", ms[0]);
            }
            else
            {
                int mx = Settings.MaxDevicesOf(fs[0]);
                vDev.Text = mx == 0 ? L.T("制限なし") : L.F("{0} / {1} 台", Settings.DevicesOf(fs[0]).Count(), mx);
            }
            bool ok = a.CanAct();
            bRename.Enabled = ok && !Many;
            bQr.Enabled = ok && !Many && a.HasServer();
            bExit.Enabled = ok && !Many && a.HasServer();
            bCap.Enabled = bHome.Enabled = bRegion.Enabled = bDev.Enabled = bMore.Enabled = bRemove.Enabled = ok;
            bRemove.ForeColor = Theme.Fix(Color.Firebrick);
        }
    }
}
