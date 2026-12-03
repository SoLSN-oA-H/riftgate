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
        readonly Label head = new Label(), note = new Label();
        readonly ListBox list = new ListBox { IntegralHeight = false };
        readonly Button remove = new Button(), close = new Button { DialogResult = DialogResult.Cancel };
        List<DevInfo> devs = new List<DevInfo>();
        DateTime now = DateTime.UtcNow;
        XrayProcess temp;
        int port;
        bool working;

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
            ClientSize = new Size(480, 330);
            head.SetBounds(14, 12, 452, 24);
            head.Text = L.T("読み込んでいます…");
            list.SetBounds(14, 40, 452, 150);
            note.UseCompatibleTextRendering = true;
            note.ForeColor = Color.DimGray;
            note.Font = new Font(L.FontName, 9f);
            note.Text = L.T("このデバイスはいつでも外せます。ほかのデバイスは、最後に使ってから 1 日たったものだけ外せます（なくしたデバイスなど）。");
            note.SetBounds(14, 196, 452, 60);
            remove.Text = L.T("選んだデバイスの登録を外す");
            remove.SetBounds(14, 280, 300, 34);
            remove.Enabled = false;
            close.Text = L.T("閉じる");
            close.SetBounds(366, 280, 100, 34);
            Controls.AddRange(new Control[] { head, list, note, remove, close });
            CancelButton = close;
            Theme.Use(this);
            list.SelectedIndexChanged += (o, e) => UpdateButtons();
            remove.Click += (o, e) => RemoveSelected();
            Shown += (o, e) => Reload(null);
            FormClosed += (o, e) => { try { temp?.Stop(); } catch { } };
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

        void UpdateButtons() =>
            remove.Enabled = !working && list.SelectedIndex >= 0 && list.SelectedIndex < devs.Count && CanRemove(devs[list.SelectedIndex]);

        // サーバーと話すための入口：つないでいればその中継、無ければ一時的に中継を動かす
        int Port()
        {
            int live = livePort();
            if (live > 0) return live;
            if (temp != null && temp.Running && port > 0) return port;
            port = Net.AnyFreePort();
            temp = new XrayProcess();
            temp.Start(Xray.Config(link, port, Net.AnyFreePort()));
            return temp.Running && !Net.PortFree(port) ? port : 0;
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
                if (IsDisposed) return;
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
                if (IsDisposed) return;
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
