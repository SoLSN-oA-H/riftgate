using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RiftgateClient
{
    // 「デバイスを管理」：このリンクを使っているデバイスの一覧と、登録を外す操作。
    // ・このデバイス：いつでも外せる（この機械だけが持つ鍵で頼む）
    // ・ほかのデバイス：最後に使ってから 1 日たったものだけ外せる（なくしたデバイスなど。いつも使っているデバイスは、リンクを回されても追い出せない）
    // サーバーとは、つないでいればその中継で、つないでいなければ一時的に中継を通して話す（招待の鍵でもお知らせ係には届く）
    class DevicesDialog : Form
    {
        readonly Settings S;
        readonly VlessLink link;
        readonly Func<int> livePort;      // つないでいれば、その中継の入口のポート（つないでいなければ 0）
        readonly Action selfRemoved;      // このデバイスの登録を外せたとき（呼び出し側で切断・控えを消す）
        readonly Label head = new Label(), note = new Label(), moreNote = new Label();
        readonly ListBox list = new ListBox { IntegralHeight = false };
        readonly Button remove = new Button(), more = new Button(), close = new Button { DialogResult = DialogResult.Cancel };
        List<DevInfo> devs = new List<DevInfo>();
        DateTime now = DateTime.UtcNow;
        XrayProcess temp;
        int port;
        bool working;
        UsageInfo last;   // 最後に読んだ使用量（台数のお願いのボタンに使う）

        public DevicesDialog(Settings s, VlessLink link, Func<int> livePort, Action selfRemoved)
        {
            S = s; this.link = link; this.livePort = livePort; this.selfRemoved = selfRemoved;
            Text = L.T("デバイスを管理");
            Font = new Font(L.FontName, 10f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            ClientSize = new Size(480, 360);
            head.SetBounds(14, 12, 452, 24);
            head.Text = L.T("読み込んでいます…");
            list.SetBounds(14, 40, 452, 150);
            note.UseCompatibleTextRendering = true;
            note.ForeColor = Color.DimGray;
            note.Font = new Font(L.FontName, 9f);
            note.Text = L.T("このデバイスはいつでも外せます。ほかのデバイスは、最後に使ってから 1 日たったものだけ外せます（なくしたデバイスなど）。");
            note.SetBounds(14, 196, 452, 50);
            // 台数を増やしてもらう（ホストが許可したときだけ出す。決めるのはホスト）
            more.Text = L.T("台数の引き上げを申請…");
            more.SetBounds(14, 252, 230, 32);
            more.Visible = false;
            moreNote.UseCompatibleTextRendering = true;
            moreNote.ForeColor = Color.DimGray;
            moreNote.Font = new Font(L.FontName, 9f);
            moreNote.SetBounds(252, 248, 214, 42);
            remove.Text = L.T("選んだデバイスの登録を外す");
            remove.SetBounds(14, 310, 300, 34);
            remove.Enabled = false;
            close.Text = L.T("閉じる");
            close.SetBounds(366, 310, 100, 34);
            Controls.AddRange(new Control[] { head, list, note, more, moreNote, remove, close });
            CancelButton = close;
            Theme.Use(this);
            list.SelectedIndexChanged += (o, e) => UpdateButtons();
            remove.Click += (o, e) => RemoveSelected();
            more.Click += (o, e) => AskMore();
            Shown += (o, e) => Reload(null);
            FormClosed += (o, e) => { closed = true; try { temp?.Stop(); } catch { } };
        }

        string Mine
        {
            get
            {
                var d = S.DeviceFor(link.Id);
                if (d == null) return null;
                using (var h = System.Security.Cryptography.SHA256.Create())
                    return BitConverter.ToString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(d.Id))).Replace("-", "").ToLowerInvariant().Substring(0, 12);
            }
        }

        bool CanRemove(DevInfo d) => d.H == Mine || d.Idle;

        void UpdateButtons()
        {
            remove.Enabled = !working && list.SelectedIndex >= 0 && list.SelectedIndex < devs.Count && CanRemove(devs[list.SelectedIndex]);
            more.Enabled = !working;   // 返事を待っている間も頼み直せる（お願いが届かずに消えたときに、待ち続けないように）
        }

        // サーバーと話すための入口：つないでいればその中継、無ければ一時的に中継を動かす
        int Port()
        {
            int live = livePort();
            if (live > 0) return live;
            if (temp != null && temp.Running && port > 0) return port;
            port = Net.AnyFreePort();
            temp = new XrayProcess();
            temp.Start(Xray.Config(link, port, Net.AnyFreePort()), port);
            return temp.Running && !Net.PortFree(port) ? port : 0;
        }

        volatile bool closed;
        // 別のスレッドの仕事の終わり：画面をもう閉じていれば、その間に動かした一時的な中継を止めて true
        bool Gone()
        {
            if (!closed && !IsDisposed) return false;
            try { temp?.Stop(); } catch { }
            return true;
        }

        // 一覧を読み直す（message があれば、読んだあとに出す）
        void Reload(string message)
        {
            working = true; UpdateButtons();
            Task.Run(() =>
            {
                UsageInfo u = null;
                try { int p = Port(); if (p > 0) u = Info.Usage(p, link.Id); }
                catch (Exception ex) { Log.Write("devices: " + ex.Message); }
                if (Gone()) return;
                BeginInvoke((Action)(() =>
                {
                    working = false;
                    Fill(u);
                    if (message != null) MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }));
            });
        }

        void Fill(UsageInfo u)
        {
            last = u;
            FillMore(u);
            list.BeginUpdate();
            list.Items.Clear();
            if (u?.Devices == null)
            {
                devs = new List<DevInfo>();
                head.Text = L.T("一覧を読めませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。");
            }
            else
            {
                devs = u.Devices;
                now = u.ServerNow ?? DateTime.UtcNow;
                head.Text = u.Max > 0 ? string.Format(L.T("このリンクで使っているデバイス（上限 {0} 台）"), u.Max) : L.T("このリンクで使っているデバイス（制限なし）");
                var mine = Mine;
                foreach (var d in devs)
                    list.Items.Add(d.KindName + (d.H == mine ? L.T("（このデバイス）") : "") + "　" +
                                   string.Format(L.T("最後に使った：{0}"), Ago(d.Seen ?? d.Added)) + (CanRemove(d) ? "" : "　" + L.T("（外せません）")));
                if (devs.Count == 0) list.Items.Add(L.T("（まだありません）"));
            }
            list.EndUpdate();
            UpdateButtons();
        }

        // 台数のお願い：ボタン（許可されていて、上限が 10 台未満のときだけ）と、送ったお願いの返事
        void FillMore(UsageInfo u)
        {
            more.Visible = u != null && u.MoreOk && u.Max > 0 && u.Max < 10;
            var ans = Info.MoreAnswer(S, link.Id, u);
            int n = S.MoreAskN;
            if (ans == "yes" || ans == "no" || ans == "gone") { lock (S) { S.ClearMoreAsk(); S.Save(); } }   // 返事を見せたら消す（同じ知らせを 2 回出さない）
            moreNote.Text = ans == "yes" ? Info.MoreYesText(n, u)
                          : ans == "no" ? L.T("台数の引き上げ申請は承認されませんでした。")
                          : ans == "wait" ? string.Format(L.T("上限を {0} 台に引き上げる申請を送信しました。回答待ちです。"), n)
                          : "";
            moreNote.Visible = moreNote.Text.Length > 0;
        }

        void AskMore()
        {
            if (last == null || last.Max <= 0 || last.Max >= 10) return;
            int n = AskCount(this, last.Max);
            if (n <= 0) return;
            working = true; UpdateButtons();
            Task.Run(() =>
            {
                long t = 0;
                try { int p = Port(); if (p > 0) t = Info.AskMore(p, link.Id, n); }
                catch (Exception ex) { Log.Write("devices: " + ex.Message); }
                if (t > 0) lock (S) { S.SetMoreAsk(link.Id, n, t); S.Save(); }
                if (Gone()) return;
                BeginInvoke((Action)(() =>
                {
                    working = false;
                    Reload(t > 0 ? L.T("申請を送信しました。管理者の回答は、この画面と通知に表示されます。") :
                           t < 0 ? L.T("管理者が許可していないため、台数の引き上げを申請できません。") :
                                   L.T("申請を送信できませんでした。サーバーに接続できない可能性があります。しばらくしてからもう一度お試しください。"));
                }));
            });
        }

        // 何台にしてほしいかを選んでもらう（今より多く、10 台まで）。選ばなければ 0
        public static int AskCount(IWin32Window owner, int cur)
        {
            using (var f = new Form())
            {
                f.Text = L.T("台数の引き上げを申請");
                f.Font = new Font(L.FontName, 10f);
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.AutoScaleDimensions = new SizeF(96f, 96f);
                f.ClientSize = new Size(400, 196);
                var msg = new Label { Text = string.Format(L.T("希望するデバイス数の上限を選んでください。\n現在の上限：{0} 台\n引き上げるかどうかは管理者が決めます。"), cur), UseCompatibleTextRendering = true };
                msg.SetBounds(14, 12, 372, 66);
                var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
                box.SetBounds(14, 86, 120, 28);
                for (int i = cur + 1; i <= 10; i++) box.Items.Add(string.Format(L.T("{0} 台"), i));
                if (box.Items.Count == 0) return 0;
                box.SelectedIndex = 0;
                var ok = new Button { Text = L.T("申請する"), DialogResult = DialogResult.OK };
                ok.SetBounds(166, 146, 110, 34);
                var cancel = new Button { Text = L.T("キャンセル"), DialogResult = DialogResult.Cancel };
                cancel.SetBounds(286, 146, 100, 34);
                f.Controls.AddRange(new Control[] { msg, box, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                Theme.Use(f);
                return f.ShowDialog(owner) == DialogResult.OK && box.SelectedIndex >= 0 ? cur + 1 + box.SelectedIndex : 0;
            }
        }

        string Ago(DateTime? t)
        {
            if (t == null) return L.T("まだ使っていない");
            var d = now - t.Value;
            if (d.TotalHours < 1) return string.Format(L.T("{0} 分前"), Math.Max(1, (int)d.TotalMinutes));
            if (d.TotalDays < 1) return string.Format(L.T("{0} 時間前"), (int)d.TotalHours);
            return string.Format(L.T("{0} 日前"), (int)d.TotalDays);
        }

        void RemoveSelected()
        {
            int i = list.SelectedIndex;
            if (i < 0 || i >= devs.Count || !CanRemove(devs[i])) return;
            var d = devs[i];
            bool self = d.H == Mine;
            var ask = self ? L.T("このデバイスの登録を外しますか？\n\n外すと、このデバイスではつながらなくなり、空いた分をほかのデバイスで使えます（このデバイスでまた「接続」を押すと、空きがあれば登録し直します）。")
                           : L.T("選んだデバイスの登録を外しますか？\n\n外したデバイスはつながらなくなり、空いた分をほかのデバイスで使えます。");
            if (MessageBox.Show(this, ask, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            var dev = S.DeviceFor(link.Id);
            string key;
            lock (S) { key = S.DeviceKey(); S.Save(); }
            working = true; UpdateButtons();
            Task.Run(() =>
            {
                string result = null;   // "ok" / "recent" / "busy" / null
                try
                {
                    int p = Port();
                    if (p > 0)
                        result = self ? Info.Deactivate(p, link.Id, dev.Key) : Info.Kick(p, link.Id, key, d.H);
                }
                catch (Exception ex) { Log.Write("devices: " + ex.Message); }
                if (Gone()) return;
                BeginInvoke((Action)(() =>
                {
                    working = false;
                    if (result == "ok" && self)
                    {
                        selfRemoved();   // 切断して、このデバイスの登録の控えを消す（このあとは一時的な中継で話す）
                        Log.Write("this device is unregistered");
                    }
                    else if (result == "ok") Log.Write("removed another device of this link");
                    var msg = result == "ok" ? (self ? L.T("このデバイスの登録を外しました。ほかのデバイスで、同じリンクを使えます。") : L.T("選んだデバイスの登録を外しました。"))
                            : result == "recent" ? L.T("そのデバイスは 1 日以内に使われているので外せませんでした。")
                            : result == "busy" ? L.T("デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度試してください。")
                            : L.T("登録を外せませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。少したってからもう一度試してください。");
                    Reload(msg);
                }));
            });
        }
    }
}
