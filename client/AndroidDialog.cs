using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RiftgateClient
{
    // 「Android で使う」：Android の友達用アプリを、この PC からスマホに渡す。
    // ① アプリを入れる：サーバーに置いてある Android 版を中継を通して受け取り（ホストの PC の署名と SHA-256 を確かめる）、
    //    ・同じ Wi-Fi のスマホのカメラで読み取る QR コード（この PC の LAN の中だけで、APK を 1 つだけ配る小さな窓口。この画面を閉じると止まる）
    //    ・PC に保存（QQ や USB でスマホに送る）
    // ② 自分のリンクを読み取る：ボタンを押したときだけ、自分のリンクの QR コード（RG1）を出す（ほかの人に見せないよう注意を書く）
    class AndroidDialog : Form
    {
        readonly Settings S;
        readonly VlessLink link;
        readonly Func<int> livePort;      // つないでいれば、その中継の入口のポート（つないでいなければ 0）
        readonly Label intro = new Label(), h1 = new Label(), info = new Label(), saveNote = new Label(), h2 = new Label(), note2 = new Label();
        readonly PictureBox pic = new PictureBox { SizeMode = PictureBoxSizeMode.CenterImage };
        readonly TextBox url = new TextBox { ReadOnly = true, BorderStyle = BorderStyle.FixedSingle };
        readonly Button save = new Button(), showLink = new Button(), close = new Button { DialogResult = DialogResult.Cancel };
        XrayProcess temp;
        int port;
        string apk;          // 確かめた APK の置き場所（受け取るまでは null）
        AndroidInfo latest;
        ApkShare share;
        volatile bool closing;

        public AndroidDialog(Settings s, VlessLink link, Func<int> livePort)
        {
            S = s; this.link = link; this.livePort = livePort;
            Text = L.T("Android で使う");
            Font = new Font(L.FontName, 10f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            ClientSize = new Size(540, 560);
            var small = new Font(L.FontName, 9f);
            var bold = new Font(L.FontName, 10f, FontStyle.Bold);
            foreach (var l in new[] { intro, info, saveNote, note2 }) l.UseCompatibleTextRendering = true;   // スペースの無い日本語・中国語も折り返す
            intro.Text = L.T("Android のスマホやタブレットでも使えます。① アプリを入れてから、② 自分のリンクをアプリで読み取ってください。");
            intro.SetBounds(16, 12, 508, 44);
            h1.Text = L.T("① アプリを入れる");
            h1.Font = bold;
            h1.SetBounds(16, 62, 508, 22);
            pic.SetBounds(16, 90, 210, 210);
            info.Font = small;
            info.SetBounds(236, 90, 288, 210);
            info.Text = L.T("Android 版を受け取っています…");
            url.Font = small;
            url.SetBounds(16, 308, 508, 22);
            url.Visible = false;
            save.Text = L.T("PC に保存…");
            save.SetBounds(16, 340, 170, 32);
            save.Enabled = false;
            saveNote.Font = small;
            saveNote.ForeColor = Color.DimGray;
            saveNote.Text = L.T("保存した APK を USB ケーブルや QQ などでスマホに送り、開いて入れることもできます。");
            saveNote.SetBounds(196, 336, 328, 40);
            h2.Text = L.T("② 自分のリンクを読み取る");
            h2.Font = bold;
            h2.SetBounds(16, 392, 508, 22);
            note2.Font = small;
            note2.Text = L.T("アプリを開いて「QR コードを読み取る」を押し、この PC に出した QR コードを読み取ります。");
            note2.SetBounds(16, 418, 508, 40);
            showLink.Text = L.T("自分のリンクの QR コードを表示…");
            showLink.SetBounds(16, 462, 300, 32);
            close.Text = L.T("閉じる");
            close.SetBounds(424, 514, 100, 32);
            Controls.AddRange(new Control[] { intro, h1, pic, info, url, save, saveNote, h2, note2, showLink, close });
            CancelButton = close;
            Theme.Use(this);
            save.Click += (o, e) => SaveApk();
            showLink.Click += (o, e) => ShowLinkQr(this, S.Link);
            Shown += (o, e) => Prepare();
            FormClosed += (o, e) =>
            {
                closing = true;
                try { share?.Dispose(); } catch { }
                try { temp?.Stop(); } catch { }
                pic.Image?.Dispose();
            };
        }

        // サーバーと話すための入口：つないでいればその中継、無ければ一時的に中継を動かす（「デバイスを管理」と同じ）
        int Port()
        {
            int live = livePort();
            if (live > 0) return live;
            if (temp != null && temp.Running && port > 0) return port;
            port = Net.AnyFreePort();
            temp = new XrayProcess();
            temp.Start(Xray.Config(link, port, Net.AnyFreePort()));
            Thread.Sleep(800);
            return temp.Running && !Net.PortFree(port) ? port : 0;
        }

        // Android 版を受け取り、確かめてから、LAN の中の窓口と QR コードを用意する
        void Prepare()
        {
            Task.Run(() =>
            {
                string path = null; AndroidInfo a = null;
                try
                {
                    int p = Port();
                    if (p > 0) a = Info.AndroidLatest(p, link.Rk);
                    if (a != null)
                    {
                        long last = 0;
                        path = Info.DownloadApk(p, a, got =>
                        {
                            if (got - last < 512 * 1024 && got != a.Size) return;   // 画面の書き換えは 0.5 MB ごと
                            last = got;
                            try { BeginInvoke((Action)(() => info.Text = string.Format(L.T("Android 版を受け取っています… {0} / {1} MB"), (got / 1048576.0).ToString("0.0"), (a.Size / 1048576.0).ToString("0.0")))); } catch (InvalidOperationException) { }
                        }, () => closing);
                    }
                }
                catch (Exception ex) { Log.Write("android: " + ex.Message); }
                try { temp?.Stop(); } catch { }   // 受け取ったら、一時的な中継は止める（リンクの QR は中継を使わない）
                if (closing || IsDisposed) return;
                try { BeginInvoke((Action)(() => Ready(a, path))); } catch (InvalidOperationException) { }
            });
        }

        void Ready(AndroidInfo a, string path)
        {
            if (IsDisposed) return;
            if (path == null)
            {
                info.Text = L.T("Android 版を受け取れませんでした。サーバーにつながらないか、友達の Riftgate の版が古いのかもしれません。少したってからもう一度開いてください。");
                return;
            }
            latest = a; apk = path;
            save.Enabled = true;
            Log.Write("android: ready " + a.Name);
            var planted = QrLink.Planted();
            var ip = ApkShare.LanIp();
            if (ip == null)
            {
                info.Text = L.T("Wi-Fi や有線のネットワークが見つからないので、QR コードでは渡せません。「PC に保存」を使ってください。");
                return;
            }
            try { share = new ApkShare(ip, path, "Riftgate-android-" + a.Name + ".apk"); }
            catch (Exception ex)
            {
                Log.Write("android share: " + ex.Message);
                info.Text = L.T("スマホに渡す窓口を開けませんでした。「PC に保存」を使ってください。");
                return;
            }
            url.Text = share.Url;
            url.Visible = true;
            info.Text = L.T("同じ Wi-Fi につないだスマホのカメラで、この QR コードを読み取ってください。ブラウザでダウンロードが終わったら、開いて入れます。") + "\n\n" +
                        L.T("WeChat や QQ のスキャンでは開けません。スマホのカメラかブラウザで読み取ってください（下のアドレスをブラウザに打ち込んでも同じです）。") + "\n\n" +
                        L.T("Windows のファイアウォールの確認が出たら「アクセスを許可する」を押してください。この画面を閉じると、スマホからは受け取れなくなります。");
            if (planted != null) { info.Text = string.Format(L.T("exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。下のアドレスをスマホのブラウザに打ち込んでください。"), planted); return; }
            pic.Image = QrLink.Image(share.Url, 200);
        }

        void SaveApk()
        {
            if (apk == null || latest == null) return;
            using (var d = new SaveFileDialog())
            {
                d.FileName = "Riftgate-android-" + latest.Name + ".apk";
                d.Filter = "APK (*.apk)|*.apk";
                var dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (Directory.Exists(dl)) d.InitialDirectory = dl;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    File.Copy(apk, d.FileName, true);
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + d.FileName + "\"");
                }
                catch (Exception ex) { MessageBox.Show(this, L.T("保存できませんでした：") + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        // 自分のリンクの QR コード（Android のアプリで読み取る）。ボタンを押したときだけ出す
        public static void ShowLinkQr(IWin32Window owner, string saved)
        {
            var planted = QrLink.Planted();
            if (planted != null)
            {
                MessageBox.Show(owner, string.Format(L.T("exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。"), planted), L.T("Riftgate"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var code = QrLink.FromSaved(saved);
            if (code == null)
            {
                MessageBox.Show(owner, L.T("リンクが正しくないので、QR コードを作れません。"), L.T("Riftgate"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using (var f = new Form())
            {
                f.Text = L.T("自分のリンクの QR コード");
                f.Font = new Font(L.FontName, 10f);
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.AutoScaleDimensions = new SizeF(96f, 96f);
                f.ClientSize = new Size(380, 520);
                var pic = new PictureBox { SizeMode = PictureBoxSizeMode.CenterImage, BackColor = Color.White };
                pic.SetBounds(20, 16, 340, 340);
                pic.Image = QrLink.Image(code, 330);
                var warn = new Label { Text = L.T("このコードはあなた専用です。ほかの人に見せたり、写真を撮らせたりしないでください。"), UseCompatibleTextRendering = true, ForeColor = Color.Firebrick, Font = new Font(L.FontName, 10f, FontStyle.Bold) };
                warn.SetBounds(20, 364, 340, 48);
                var how = new Label { Text = L.T("Android のアプリを開いて「QR コードを読み取る」を押し、この QR コードを読み取ってください。"), UseCompatibleTextRendering = true, Font = new Font(L.FontName, 9f) };
                how.SetBounds(20, 416, 340, 44);
                var ok = new Button { Text = L.T("閉じる"), DialogResult = DialogResult.Cancel };
                ok.SetBounds(260, 472, 100, 32);
                f.Controls.AddRange(new Control[] { pic, warn, how, ok });
                f.CancelButton = ok;
                Theme.Use(f);
                warn.ForeColor = Theme.Fix(Color.Firebrick);
                pic.BackColor = Color.White;   // ダークモードでも QR のまわりは白（読み取れるように）
                f.FormClosed += (o, e) => pic.Image?.Dispose();
                f.ShowDialog(owner);
            }
        }
    }

    // この PC の LAN の中だけで、APK を 1 つだけ配る小さな窓口（HTTP）。
    // ・LAN の IPv4（Wi-Fi・有線の、プライベートなアドレス）だけで待ち受ける（0.0.0.0 や中継の網卡では待たない）
    // ・アドレスに推測できない印（8 バイト＝64 ビットの乱数。手で打ち込めるよう短め。30 分・同時 4 つまでなので当てられない）を入れ、ちょうどその GET / HEAD だけに答える（ほかは 404）
    // ・頼みの頭は 4 KB・5 秒まで、同時に 4 つまで（同じ送り元からは 2 つまで）、開いてから 30 分たつか画面を閉じたら止める
    sealed class ApkShare : IDisposable
    {
        readonly TcpListener listener;
        readonly string file, path, fileName;
        readonly long size;
        public readonly string Url;
        int active;                                                      // 今の接続の数（perIp の鍵で守る）
        readonly Dictionary<IPAddress, int> perIp = new Dictionary<IPAddress, int>();   // 送り元ごとの接続の数
        volatile bool stopped;
        readonly System.Threading.Timer limit;

        public ApkShare(IPAddress ip, string file, string fileName)
        {
            this.file = file; this.fileName = fileName;
            size = new FileInfo(file).Length;
            var b = new byte[8];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            path = "/" + BitConverter.ToString(b).Replace("-", "").ToLowerInvariant() + "/" + fileName;
            listener = new TcpListener(ip, 0);
            listener.ExclusiveAddressUse = true;
            listener.Start(8);
            Url = "http://" + ip + ":" + ((IPEndPoint)listener.LocalEndpoint).Port + path;
            new Thread(Loop) { IsBackground = true, Name = "apk share" }.Start();
            limit = new System.Threading.Timer(_ => Dispose(), null, TimeSpan.FromMinutes(30), Timeout.InfiniteTimeSpan);
        }

        // スマホから届く LAN の IPv4。Wi-Fi を先に、次に有線。中継の網卡（全局モード）・ゲートウェイの無いもの（仮想の網卡など）は使わない
        public static IPAddress LanIp()
        {
            IPAddress best = null;
            int bestScore = int.MinValue;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (ni.Name == Xray.TunName || ni.Description.IndexOf("wintun", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var p = ni.GetIPProperties();
                    if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                    int score = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 2 : ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 1 : 0;
                    // 仮想の網卡や、ほかの VPN の網卡（ゲートウェイがあっても、スマホからは届かない）は後回し
                    if (new[] { "virtual", "hyper-v", "vpn", "tap-", "tap adapter", "wireguard", "tunnel", "zerotier", "tailscale", "vmware", "virtualbox" }
                            .Any(w => ni.Description.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 || ni.Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) score -= 10;
                    foreach (var ua in p.UnicastAddresses)
                    {
                        var a = ua.Address;
                        if (a.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(a)) continue;
                        if (score > bestScore) { best = a; bestScore = score; }
                    }
                }
                catch { }
            }
            return best;
        }

        static bool IsPrivate(IPAddress a)
        {
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
        }

        void Loop()
        {
            while (!stopped)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { if (stopped) return; Thread.Sleep(200); continue; }
                IPAddress from = null;
                try { from = ((IPEndPoint)c.Client.RemoteEndPoint).Address; } catch { }
                // 同時に 4 つまで、同じ送り元からは 2 つまで（同じ Wi-Fi の 1 台が、何も送らない接続で窓口をふさげないように）
                bool ok;
                lock (perIp)
                {
                    perIp.TryGetValue(from ?? IPAddress.None, out int k);
                    ok = active < 4 && k < 2;
                    if (ok) { active++; perIp[from ?? IPAddress.None] = k + 1; }
                }
                if (!ok) { try { c.Close(); } catch { } continue; }
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { Serve(c); }
                    catch { }
                    finally
                    {
                        try { c.Close(); } catch { }
                        lock (perIp)
                        {
                            active--;
                            var key = from ?? IPAddress.None;
                            if (perIp.TryGetValue(key, out int k) && k > 1) perIp[key] = k - 1; else perIp.Remove(key);
                        }
                    }
                });
            }
        }

        void Serve(TcpClient c)
        {
            c.SendTimeout = 30000;
            var s = c.GetStream();
            var buf = new byte[4096];
            int n = 0, end = -1;
            var deadline = DateTime.UtcNow.AddSeconds(5);   // 頼みの頭は 5 秒以内に（少しずつ送って居座れないよう、残り時間を待ち時間にする）
            while (n < buf.Length && end < 0)
            {
                int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return;
                c.ReceiveTimeout = left;
                int k = s.Read(buf, n, buf.Length - n);
                if (k <= 0) return;
                n += k;
                end = Find(buf, n);
                if (DateTime.UtcNow > deadline) return;
            }
            if (end < 0) { Reply(s, "400 Bad Request"); return; }
            var line = Encoding.ASCII.GetString(buf, 0, Math.Min(end, n)).Split(new[] { "\r\n" }, StringSplitOptions.None)[0].Split(' ');
            if (line.Length != 3 || (line[0] != "GET" && line[0] != "HEAD") || !line[2].StartsWith("HTTP/1.")) { Reply(s, "400 Bad Request"); return; }
            if (!Same(line[1], path)) { Reply(s, "404 Not Found"); return; }
            var head = "HTTP/1.1 200 OK\r\nContent-Type: application/vnd.android.package-archive\r\nContent-Length: " + size +
                       "\r\nContent-Disposition: attachment; filename=\"" + fileName + "\"\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            s.Write(hb, 0, hb.Length);
            if (line[0] == "HEAD") return;
            using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var fb = new byte[65536];
                int r;
                while (!stopped && (r = f.Read(fb, 0, fb.Length)) > 0) s.Write(fb, 0, r);
            }
            Log.Write("android share: sent the APK on the LAN");
        }

        static int Find(byte[] b, int n)
        {
            for (int i = 3; i < n; i++)
                if (b[i - 3] == '\r' && b[i - 2] == '\n' && b[i - 1] == '\r' && b[i] == '\n') return i - 3;
            return -1;
        }

        static bool Same(string a, string b)
        {
            if (a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        static void Reply(Stream s, string status)
        {
            var b = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            try { s.Write(b, 0, b.Length); } catch { }
        }

        public void Dispose()
        {
            if (stopped) return;
            stopped = true;
            try { listener.Stop(); } catch { }
            try { limit?.Dispose(); } catch { }
        }
    }
}
