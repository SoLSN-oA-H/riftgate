using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace RiftgateClient
{
    class ClientForm : Form
    {
        readonly Settings S;
        readonly XrayProcess xray = new XrayProcess();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly bool startHidden;
        bool connected, busy, exiting, hintShown;
        string state = "off"; // off / connecting / on / ng
        string notice;        // 前回の異常終了のお知らせ（未接続の行に出す。つないだら消す）
        int latency = -1;
        // 今の速さ（つないでいて画面が出ている間、2 秒ごとに Xray の通信量を読んで差から出す）と、1 分ごとの遅延の測り直し
        readonly Label lblLive = new Label();
        readonly Timer liveTimer = new Timer { Interval = 2000 };
        long[] liveLast;            // 前に読んだ通信量 {上り, 下り}
        DateTime liveLastAt;
        double rateUp = -1, rateDown = -1;   // バイト／秒（-1 = まだ）
        bool liveBusy, latencyBusy;
        int liveTicks;
        int liveGen;   // つなぐ・切るたびに増やす（前のつながりで読んだ値を使わない）
        string updFontKey;   // 「アップデート」の字の形（変わったときだけフォントを作り直す）

        readonly Label lblStatus = new Label(), lblDetail = new Label(), lblLinkHelp = new Label(), lblNode = new Label();
        readonly TextBox txtLink = new TextBox();
        readonly Button btnSaveLink = new Button(), btnConnect = new Button(), btnSpeed = new Button();
        readonly Label lblSpeed = new Label();
        readonly LinkLabel lnkCopy = new LinkLabel();
        string speedText;   // 最後の速度テストの結果（コピー用）
        bool testing;
        readonly LinkLabel lnkChange = new LinkLabel(), lnkLog = new LinkLabel(), lnkDevices = new LinkLabel(), lnkAndroid = new LinkLabel();
        readonly ComboBox cboLang = new ComboBox();   // 表示の言語（日本語・中文・English・한국어）
        readonly CheckBox chkAuto = new CheckBox(), chkTun = new CheckBox();
        readonly Timer watch = new Timer { Interval = 5000 };
        bool tunActive;   // 今のつながりが全局モードか
        string placeActive = "CN";   // 今のつながりの国（その国のサイトは直接。"" = 全部中継）
        bool chinaActive => placeActive == "CN";   // 今のつながりが中国の決まり（中国のサイト・QQ・WeChat などは直接）か
        volatile string seenIpcc;   // seenIpc と同じときの、その IP の国のコード
        string chinaCode;       // 今のつながりの国の決め手（ホストに知らせる短い名前）
        bool regionReported;    // 今のつながりの国の判定を、ホストに知らせたか
        bool regionStale;   // ホストが国の指定を変えたが、まだつなぎ直していない（忙しかったなど）
        volatile string seenIpc;   // 今のつながりの決まりを決めたときに使った（またはそのあと確かめた）、サーバーの IP の判定
        int quickLeft;   // つないだ直後、サーバーが IP で国を決めるのを待って、あと何回すぐに読み直すか
        readonly Timer quick = new Timer { Interval = 4000 };
        readonly Label lblUsage = new Label();
        readonly LinkLabel lnkUpdate = new LinkLabel();
        // ゲームの中の動画の出口（友達が自分で変える）。wantExit：送ったお願い（-1 = なし）
        readonly LinkLabel lnkExit = new LinkLabel();
        readonly Timer exitTimer = new Timer { Interval = 1000 };   // 待っている間は 1 秒ごとに表示を進める
        int exitTicks;
        bool exitSending;   // サーバーにお願いを送っている最中
        int wantExit = -1;
        DateTime wantAt;
        DateTime? wantPrevHome;
        readonly Timer infoTimer = new Timer { Interval = 60 * 1000 };   // 1 分ごと（サーバーの引っ越しに早く気づくため）
        DateTime movedAt = DateTime.MinValue;   // サーバーの引っ越しで、自動でつなぎ直した時刻
        int infoTicks;
        UsageInfo usage;          // 最後に読んだ今月の使用量
        UpdateInfo readyUpdate;   // ダウンロードして確かめ済みの新しい版
        UpdateInfo mustUpdate;    // 起動時に見つかった新しい版（入れ替えるまで、つなげない）
        bool updating;

        public ClientForm(Settings s, bool hidden, string notice, bool connectNow = false)
        {
            S = s;
            startHidden = hidden;
            Text = Info.Title;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(440, 460);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Theme.SetMode(S.ThemeMode);
            Theme.Use(this, RefreshUi);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Build();
            ApplyLang();
            RefreshUi();

            // xray が落ちたら気づく
            watch.Tick += (o, e) => { if (connected && !busy && !xray.Running) { Log.Write("xray stopped"); Disconnect(); state = "ng"; RefreshUi(); } };
            watch.Start();

            this.notice = notice;
            RefreshUi();
            Shown += (o, e) =>
            {
                if (startHidden) BeginInvoke((Action)Hide);
                // 起動したら、まず新しい版があるか確かめる（あれば入れ替えてから。古い版のままでは使えない）
                StartupUpdateCheck((connectNow || S.AutoConnect) && VlessLink.Parse(S.Link) != null);
            };
        }

        void Build()
        {
            lblStatus.SetBounds(20, 16, 400, 36);
            lblDetail.SetBounds(22, 54, 400, 44);
            lblDetail.ForeColor = Color.DimGray;
            lblDetail.UseCompatibleTextRendering = true; // スペースの無い日本語・中国語も折り返す

            lblLinkHelp.SetBounds(20, 108, 400, 24);
            txtLink.SetBounds(20, 134, 310, 28);
            btnSaveLink.SetBounds(338, 132, 82, 32);
            btnSaveLink.Click += (o, e) => SaveLink();

            lblNode.SetBounds(20, 108, 400, 24);
            lblNode.ForeColor = Color.DimGray;
            lblUsage.SetBounds(20, 132, 400, 24);
            lblUsage.ForeColor = Color.DimGray;
            lblLive.SetBounds(20, 156, 400, 24);
            lblLive.ForeColor = Color.DimGray;
            lnkChange.SetBounds(20, 180, 125, 24);
            // デバイスを管理（このリンクを使っているデバイスの一覧・登録を外す）
            lnkDevices.SetBounds(150, 180, 136, 24);
            lnkDevices.LinkClicked += (o, e) => ManageDevices();
            // Android で使う（Android 版をスマホに渡す・自分のリンクの QR コード）
            lnkAndroid.SetBounds(288, 180, 132, 24);   // 韓国語の「Android에서 사용」(119 px) に余裕を
            lnkAndroid.TextAlign = ContentAlignment.TopRight;
            lnkAndroid.LinkClicked += (o, e) => UseOnAndroid();
            lnkChange.LinkClicked += (o, e) =>
            {
                if (busy || updating || state == "checking" || state == "updating") return;
                if (connected) Disconnect();
                S.Link = null; S.Save(); state = "off"; mustUpdate = null;
                RefreshUi();
            };

            // 速度テスト（つないでいるときだけ）
            btnSpeed.SetBounds(20, 210, 120, 31);
            btnSpeed.Click += (o, e) => SpeedTest();
            lblSpeed.SetBounds(150, 208, 270, 44);
            lblSpeed.UseCompatibleTextRendering = true;
            lnkCopy.SetBounds(20, 243, 125, 18);   // 速度テストのボタンの下（右上は「Android で使う」）
            lnkCopy.LinkClicked += (o, e) =>
            {
                if (speedText == null) return;
                Clipboard.SetText(speedText);
                lnkCopy.Text = L.T("コピーしました");
            };

            btnConnect.SetBounds(20, 262, 400, 56);
            btnConnect.Click += (o, e) =>
            {
                if (connected) { Disconnect(); state = "off"; RefreshUi(); }
                else if (mustUpdate != null) CheckUpdate();   // 新しい版があるときは、このボタンが「更新」になる
                else Connect();
            };

            lnkExit.SetBounds(20, 330, 400, 24);
            lnkExit.LinkClicked += (o, e) => ExitMenu().Show(lnkExit, new Point(0, lnkExit.Height));
            exitTimer.Tick += (o, e) =>
            {
                exitTicks++;
                if (exitSending) { RefreshUi(); return; }
                if (ExitPending || (usage?.Queue ?? 0) > 0)
                {
                    if (exitTicks % 10 == 0 && connected && !busy) RefreshInfo(false);   // 10 秒ごとにサーバーに聞く
                    RefreshUi();   // 待っている秒数を進める
                    return;
                }
                if (!(usage?.HomeActive ?? false)) { exitTimer.Stop(); RefreshUi(); return; }
                if (exitTicks % 30 == 0) RefreshUi();   // 残り時間の表示を進める
            };

            chkTun.SetBounds(20, 356, 400, 28);
            chkTun.Checked = S.Tun;
            chkTun.CheckedChanged += (o, e) =>
            {
                if (S.Tun == chkTun.Checked) return;
                S.Tun = chkTun.Checked; S.Save();
                // つないでいる最中に切り替えたら、いったん切って新しいモードでつなぎ直す
                // （全局モードにするときで管理者でなければ、Connect が管理者として起動し直す）
                if (connected && !busy && tunActive != S.Tun)
                {
                    Disconnect();
                    state = "off";
                    RefreshUi();
                    Connect();
                }
            };

            chkAuto.SetBounds(20, 384, 400, 28);
            chkAuto.Checked = S.AutoConnect;
            chkAuto.CheckedChanged += (o, e) =>
            {
                S.AutoConnect = chkAuto.Checked; S.Save();
                var err = SetAutoStart(chkAuto.Checked);
                if (err != null) MessageBox.Show(this, err, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };

            cboLang.SetBounds(20, 423, 104, 26);
            cboLang.DropDownStyle = ComboBoxStyle.DropDownList;
            cboLang.Items.AddRange(L.LangNames);
            cboLang.SelectedIndex = Math.Max(0, Array.IndexOf(L.Langs, L.Lang));
            cboLang.SelectedIndexChanged += (o, e) =>
            {
                var lang = L.Langs[Math.Max(0, cboLang.SelectedIndex)];
                if (lang == L.Lang) return;
                L.Lang = lang; S.Lang = lang; S.Save();
                ApplyLang(); RefreshUi();
            };
            // 画面の明るさ（左クリック：明るい ↔ 暗い、右クリック：Windows に合わせる）
            var btnTheme = Theme.ToggleButton(L.T, m => { lock (S) { S.ThemeMode = m; S.Save(); } });
            btnTheme.SetBounds(130, 423, 28, 26);
            btnTheme.Font = new Font("Segoe UI Symbol", 10f);
            Controls.Add(btnTheme);
            lnkUpdate.SetBounds(160, 426, 216, 24);   // 「アップデート（新しい版あり）」の太字が収まる幅
            lnkUpdate.TextAlign = ContentAlignment.TopCenter;
            lnkUpdate.LinkClicked += (o, e) => CheckUpdate();
            lnkLog.SetBounds(376, 426, 44, 24);
            lnkLog.TextAlign = ContentAlignment.TopRight;
            // ログはメモ帳（Windows のもの）で開く。関連付けに任せない（管理者のときに、ほかのアプリを管理者で開かないように）
            lnkLog.LinkClicked += (o, e) =>
            {
                // 普通の権限のときは、管理者として動いたときのログ（本人も読める）の方が新しければ、そちらを開く
                var log = Paths.LogFile;
                try { if (!Admin.IsElevated && File.GetLastWriteTimeUtc(Paths.SecureLogFile) > File.GetLastWriteTimeUtc(log)) log = Paths.SecureLogFile; } catch { }
                try
                {
                    var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe"), "\"" + log + "\"") { UseShellExecute = false };
                    if (Admin.IsElevated)
                    {
                        // 管理者のメモ帳には、ユーザーの環境変数（PATH など）を渡さない
                        string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                        psi.EnvironmentVariables.Clear();
                        psi.EnvironmentVariables["SystemRoot"] = sysRoot; psi.EnvironmentVariables["windir"] = sysRoot;
                        psi.EnvironmentVariables["PATH"] = Environment.SystemDirectory + ";" + sysRoot;
                        psi.EnvironmentVariables["TEMP"] = psi.EnvironmentVariables["TMP"] = Paths.SecureRun;
                    }
                    Process.Start(psi);
                }
                catch { }
            };

            Controls.AddRange(new Control[] { lblStatus, lblDetail, lblLinkHelp, txtLink, btnSaveLink, lblNode, lblUsage, lblLive, lnkChange, lnkDevices, lnkAndroid, btnSpeed, lblSpeed, lnkCopy, btnConnect, lnkExit, chkTun, chkAuto, cboLang, lnkUpdate, lnkLog });

            // つないでいる間は 1 分ごとに使用量（とサーバーの引っ越し先）を読み、1 時間ごとに新しい版を確かめる
            infoTimer.Tick += (o, e) => { if (connected && !busy) RefreshInfo(++infoTicks % 60 == 0); };
            infoTimer.Start();
            liveTimer.Tick += (o, e) => LiveTick();
            liveTimer.Start();
            // 国の判定を知らせたあと（つないだ直後）：サーバーはすぐ送り元の IP で国を決めるので、4 秒後と 12 秒後に読み直して確かめる
            quick.Tick += (o, e) =>
            {
                quick.Interval = 8000;
                if (--quickLeft <= 0) quick.Stop();
                if (connected && !busy) RefreshInfo(false);
            };

            tray.Icon = Icon ?? SystemIcons.Application;
            tray.DoubleClick += (o, e) => ShowFromTray();
            tray.Visible = true;
        }

        // 言語を変えたときは、文字とフォントを全部作り直す（作り直さない文が残らないように）
        void ApplyLang()
        {
            Text = Info.Title;
            Font = new Font(L.FontName, 10f);
            lblStatus.Font = new Font(L.FontName, 16f, FontStyle.Bold);
            btnConnect.Font = new Font(L.FontName, 14f, FontStyle.Bold);
            lblLinkHelp.Text = L.T("管理者から受け取ったリンクを貼り付けてください：");
            btnSaveLink.Text = L.T("保存");
            lnkChange.Text = L.T("リンクを変える");
            lnkDevices.Text = L.T("デバイスを管理");
            lnkAndroid.Text = L.T("Android で使う");
            chkAuto.Text = L.T("Windows の起動時に自動で接続");
            chkTun.Text = L.T("全部のアプリを通す（ゲーム動画も。要管理者権限）");
            lnkLog.Text = L.T("ログ");
            btnSpeed.Text = L.T("速度テスト");
            lnkCopy.Text = L.T("結果をコピー");
            lblSpeed.Font = new Font(L.FontName, 9f);
            lnkCopy.Font = new Font(L.FontName, 9f);   // 速度テストのボタンの下の狭い所に収まるように
            lnkExit.Font = new Font(L.FontName, 9f);   // 長い状態の文も 1 行に収まるように
            cboLang.Font = new Font("Segoe UI", 9.5f);   // 言語の名前は、どの言語でも同じ字体で出す
            var menu = new ContextMenuStrip();
            menu.Items.Add(L.T("開く"), null, (o, e) => ShowFromTray());
            var back = menu.Items.Add(L.T("前の版に戻す"), null, (o, e) => Rollback());
            // デバイスを管理（このリンクを使っているデバイスの一覧・登録を外す）
            var devs = menu.Items.Add(L.T("デバイスを管理…"), null, (o, e) => ManageDevices());
            var droid = menu.Items.Add(L.T("Android で使う") + "…", null, (o, e) => UseOnAndroid());
            menu.Opening += (o, e) =>
            {
                back.Visible = !Admin.IsElevated && File.Exists(Info.PrevFile);
                devs.Visible = droid.Visible = VlessLink.Parse(S.Link) != null;
                devs.Enabled = droid.Enabled = !busy && state != "checking" && state != "updating" && !ModalOpen;   // 開いている画面を 2 つ目に開かない
            };
            menu.Items.Add(L.T("終了"), null, (o, e) => ExitApp());
            tray.ContextMenuStrip = menu;
        }

        void RefreshUi()
        {
            var link = VlessLink.Parse(S.Link);
            bool hasLink = link != null;
            lblLinkHelp.Visible = txtLink.Visible = btnSaveLink.Visible = !hasLink;
            lblNode.Visible = lnkChange.Visible = lnkDevices.Visible = lnkAndroid.Visible = hasLink;
            lnkDevices.Enabled = lnkAndroid.Enabled = !busy && state != "checking" && state != "updating";
            lblUsage.Visible = hasLink && usage != null;
            if (usage != null)
                lblUsage.Text = L.T("今月の使用量：") + FmtSize(usage.Used) + " / " + FmtSize(usage.Cap) +
                                (usage.Updated is DateTime u ? string.Format(L.T("（{0} 時点）"), u.ToString(u.Date == DateTime.Today ? "HH:mm" : "MM/dd HH:mm")) : "");   // 今日なら時刻だけ（幅に収まるように）
            // ゲームの中の動画の出口：新しいサーバー（時刻と動画用の ID を返す）のときだけ出す
            // 家の回線を使うのを許可されていなければ出さない（使っている最中・順番待ちのときは、状態と「ふつうに戻す」のために出す）
            lnkExit.Visible = hasLink && usage?.Video != null && usage.Now != null && (usage.HomeOk || usage.HomeActive || usage.Queue > 0);
            lnkExit.Enabled = connected && !busy && !exitSending;
            if (lnkExit.Visible) lnkExit.Text = ExitText();
            lnkUpdate.Visible = hasLink;
            lnkUpdate.Enabled = hasLink && !busy && !testing && !updating && state != "checking" && state != "updating";
            lnkUpdate.Text = updating ? L.T("確認しています…") : readyUpdate != null ? L.T("アップデート（新しい版あり）") : L.T("アップデート");
            // 字の形が変わるときだけ作り直す（RefreshUi は 2 秒ごとに呼ばれるので、毎回作るとフォントがたまる）
            var updStyle = readyUpdate != null ? FontStyle.Bold : FontStyle.Regular;
            string updKey = L.FontName + "|" + updStyle;
            if (updKey != updFontKey) { updFontKey = updKey; lnkUpdate.Font = new Font(L.FontName, 10f, updStyle); }
            if (hasLink) lblNode.Text = L.T("中継先：") + (string.IsNullOrEmpty(link.Name) ? Log.Mask(link.Host) : link.Name);
            // つないでいる間：遅延と今の速さ（↓ 下り・↑ 上り）
            lblLive.Visible = hasLink && state == "on";
            if (lblLive.Visible)
                lblLive.Text = (latency > 0 ? L.T("遅延：") + latency + " ms　　" : "") +
                               L.T("今の速さ：") + (rateDown >= 0 ? "↓ " + Rate(rateDown) + "　↑ " + Rate(rateUp) : "－");

            switch (state)
            {
                case "connecting": SetStatus(L.T("● 接続中…"), Color.DarkOrange, ""); break;
                case "checking": SetStatus(L.T("● 更新を確認しています…"), Color.DarkOrange, ""); break;
                case "updating": SetStatus(L.T("● 新しい版に更新しています…"), Color.DarkOrange, L.T("少し時間がかかります。")); break;
                case "mustupdate": SetStatus(L.T("● 更新が必要です"), Color.DarkOrange, L.T("新しい版があります。更新しないと使えません。")); break;
                case "on":
                    SetStatus(L.T("● 接続しています"), Color.SeaGreen,
                        (tunActive ? L.T("PC の全部のアプリ（Discord など）が中継を通ります。") : L.T("ブラウザだけが中継を通ります（YouTube など）。")) + "\n" +
                        (DateTime.UtcNow - movedAt < TimeSpan.FromMinutes(10) ? L.T("サーバーが新しくなったので、自動で切り替えました。") :
                         chinaActive ? L.T("中国のサイトは中継を通さず、そのままつながります。") : L.T("ウィンドウを閉じても、右下で動き続けます。")));
                    break;
                // 全局モードを始められなかったときは、その理由（notice）を出す
                case "ng": SetStatus(L.T("● つながりません"), Color.Firebrick, notice ?? L.T("サーバーに接続できませんでした。管理者に稼働状況の確認を依頼してください。")); break;
                default: SetStatus(L.T("● 未接続"), Color.DimGray, notice ?? (hasLink ? L.T("ボタンを押すとつながります。") : "")); break;
            }
            btnConnect.Text = connected ? L.T("切断") : mustUpdate != null ? L.T("更新") : L.T("接続");
            btnConnect.Enabled = hasLink && !busy && !testing && !updating && state != "checking" && state != "updating";
            chkTun.Enabled = !busy && state != "checking" && state != "updating";   // つないでいる最中に変えたら、つなぎ直す
            btnSpeed.Visible = connected;
            btnSpeed.Enabled = connected && !busy && !testing;
            lblSpeed.Visible = connected && (testing || speedText != null);
            lnkCopy.Visible = connected && speedText != null && !testing;
            if (testing) lblSpeed.Text = L.T("測っています…（20 秒ほど）");
            btnConnect.Tag = "keep";   // 色はここで決める（ダークモードの色付けでは変えない）
            btnConnect.BackColor = connected ? Theme.ButtonBack : Color.FromArgb(0x1E, 0x88, 0x5A);
            btnConnect.ForeColor = connected ? Theme.Fore : Color.White;
            btnConnect.FlatStyle = FlatStyle.Flat;
            btnConnect.FlatAppearance.BorderColor = Theme.Dark ? Color.FromArgb(90, 90, 90) : Color.Silver;
            if (!btnConnect.Enabled) { btnConnect.BackColor = Theme.DisabledBack; btnConnect.ForeColor = Theme.DisabledFore; }
        }

        // バイト／秒 → 「1.2 Mbps」「80 kbps」
        static string Rate(double bytesPerSec)
        {
            double bits = Math.Max(0, bytesPerSec) * 8;
            return bits >= 999.5e3 ? (bits / 1e6).ToString("0.0") + " Mbps" : (bits / 1e3).ToString("0") + " kbps";
        }

        void ResetLive() { liveLast = null; rateUp = rateDown = -1; liveTicks = 0; liveGen++; }

        // 2 秒ごと：Xray の通信量を読んで今の速さを出す。30 回に 1 回（1 分ごと）遅延も測り直す。
        // 画面が出ていないときは読まない（右下にしまっている間は何もしない）
        void LiveTick()
        {
            if (!Visible || WindowState == FormWindowState.Minimized) { liveLast = null; rateUp = rateDown = -1; return; }
            if (!connected || busy || exiting) return;
            int gen = liveGen;
            // 遅延（1 分ごと）：時間がかかることがある（最長 20 秒）ので、速さとは別に測る
            if (++liveTicks % 30 == 0 && !testing && !latencyBusy)
            {
                latencyBusy = true;
                int port = S.Port;
                Task.Run(() =>
                {
                    int ms = -1;
                    try { ms = Net.Latency(port); } catch { }
                    try { BeginInvoke((Action)(() => { latencyBusy = false; if (connected && gen == liveGen && ms > 0) { latency = ms; RefreshUi(); } })); }
                    catch { latencyBusy = false; }
                });
            }
            if (liveBusy) return;
            liveBusy = true;
            Task.Run(() =>
            {
                long[] t = null;
                try { t = xray.Traffic(); } catch { }
                var at = DateTime.UtcNow;
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        liveBusy = false;
                        if (!connected || gen != liveGen || t == null) return;
                        double sec = liveLast != null ? (at - liveLastAt).TotalSeconds : 0;
                        // 前の値より小さい（Xray が起動し直した・数が戻された）ときや、間が空きすぎたときは、次から数え直す
                        if (liveLast != null && sec > 0.5 && sec < 30 && t[0] >= liveLast[0] && t[1] >= liveLast[1])
                        {
                            rateUp = (t[0] - liveLast[0]) / sec;
                            rateDown = (t[1] - liveLast[1]) / sec;
                        }
                        liveLast = t; liveLastAt = at;
                        RefreshUi();
                    }));
                }
                catch { liveBusy = false; }
            });
        }

        void SetStatus(string title, Color c, string detail)
        {
            lblStatus.Text = title;
            lblStatus.ForeColor = Theme.Fix(c);
            lblDetail.Text = detail;
            var tip = L.T("Riftgate") + " - " + title.TrimStart('●', ' ');
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        void SaveLink()
        {
            var link = VlessLink.Parse(txtLink.Text);
            if (link == null)
            {
                MessageBox.Show(this, L.T("リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            S.Link = txtLink.Text.Trim();
            S.Save();
            txtLink.Text = "";
            RefreshUi();
            Connect();
        }

        void Connect()
        {
            var link = VlessLink.Parse(S.Link);
            if (link == null || busy || mustUpdate != null || state == "checking" || state == "updating") return;
            // 全局モードは管理者権限が要る。今が管理者でなければ、管理者として起動し直してからつなぐ
            if (S.Tun && !Admin.IsElevated) { RelaunchElevated(); return; }
            bool tun = S.Tun;
            busy = true;
            state = "connecting";
            RefreshUi();
            var invite = link;   // リンクの ID は招待の鍵（使用量などを聞くとき）。つなぐのは、このデバイス専用の ID
            Task.Run(() =>
            {
                int ms = -1, port = 0;
                bool tunReady = true;   // 全局モードで、通信が TUN を通る状態になったか（全局モードでなければ、いつも true）
                bool? reach = null;   // つながらなかったとき：サーバー（443 番）まで届いたか
                string actError = null;
                try { link = Register(invite, out actError); } catch (Exception ex) { Log.Write("register: " + ex.Message); }
                if (actError != null)
                {
                    BeginInvoke((Action)(() => { busy = false; state = "ng"; notice = actError; RefreshUi(); }));
                    return;
                }
                regionStale = false;
                seenIpc = S.LastIpc;
                seenIpcc = S.LastIpcc;
                string place = Place.Decide(S.Region, S.PlaceNow, seenIpc, seenIpcc, out var why);
                bool china = place == "CN";
                // その国の IP の範囲（この PC に置いてあれば。無ければ、つないだあとに受け取って、つなぎ直す）
                var countryIps = CountryIps.Needed(place) ? CountryIps.Load(place) : null;
                Log.Write("rules: " + (place == "" ? "all via relay" : place) + " (" + why + ")" + (countryIps != null ? ", " + countryIps.Count + " ranges" : ""));
                if (S.LastPlace != place || S.LastChina != china) lock (S) { S.LastPlace = place; S.LastChina = china; S.Save(); }
                try
                {
                    // ポートは使う直前に空きを確かめる（ほかのプログラムが先に使っていたら、そこに通信を流さない）
                    port = Net.PortFree(Xray.PreferredHttpPort) ? Xray.PreferredHttpPort : Net.AnyFreePort();
                    if (tun && !System.Net.IPAddress.TryParse(link.Host, out _))
                    {
                        var ip = Array.Find(System.Net.Dns.GetHostAddresses(link.Host), a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                        if (ip == null) throw new Exception("cannot resolve server");
                        link = link.WithHost(ip.ToString());
                    }
                    xray.ApiPort = Net.AnyFreePort();   // 今の速さを読む窓口（この PC の中だけ）
                    if (tun)
                    {
                        tunReady = false;
                        // 漏れ止めは「DNS のポート（53・853）を止める」段階から始める（一番強い段階の「Windows の DNS クライアント」は
                        // ほかのソフトの WFP とぶつかりやすい）。前にうまくいった段階を覚えておき、そこから始める。
                        // ぶつかって始められないときは、さらに弱めてやり直す
                        int start = Math.Max(1, Math.Min(Xray.LeakLevels.Length - 1, S.TunLeakLevel));
                        for (int level = start; level < Xray.LeakLevels.Length; level++)
                        {
                            if (level > start) System.Threading.Thread.Sleep(3000);   // 前の仮想ネットワークカードが消えるのを待つ
                            xray.Start(Xray.TunConfig(link, port, level, S.VideoUuid, S.HomeApps, S.HomeSites, place, countryIps, xray.ApiPort));
                            bool ready = Net.WaitTunReady(() => xray.Running, 15000);  // 通信が TUN を通る状態になるまで待つ
                            // 漏れ止め（WFP）の失敗は、TUN が通ったあと少し遅れて出て Xray が止まることがある。止まったら次の段階で試す
                            if (ready) { System.Threading.Thread.Sleep(1500); ready = xray.Running; }
                            var err = xray.LastError ?? "";
                            if (ready)
                            {
                                tunReady = true;
                                if (S.TunLeakLevel != level) { S.TunLeakLevel = level; S.Save(); }
                                break;
                            }
                            // 漏れ止め（WFP）と関係の無い理由で止まった（例：ポートをほかのプログラムに取られた）ときは、漏れ止めを弱めない
                            bool wfp = err.Contains("autoSystemWfpBlockLeak") || err.Contains("Fwpm");
                            if (!wfp && (xray.Running || err.Length > 0)) break;
                            Log.Write("tun: leak protection level " + level + " failed, retrying with level " + (level + 1));
                        }
                    }
                    else
                    {
                        xray.Start(Xray.Config(link, port, Net.AnyFreePort(), S.VideoUuid, S.HomeApps, S.HomeSites, place, countryIps, xray.ApiPort), port);
                    }
                    // 全局モードなのに通信が TUN を通らないなら、つながったことにしない（下の試しは HTTP の入口を使うので、TUN がだめでも通ってしまう）
                    if (!tunReady) Log.Write("tun: not ready, giving up");
                    // 自分の xray が動いていて、そのポートを使っていることを確かめてから試す
                    if (tunReady && xray.Running && !Net.PortFree(port)) ms = Net.Test(port);
                    // 登録した直後は、サーバーが中継を入れ直し終わるまで（登録から 15 秒まで）2 秒ごとに試し直す
                    while (ms <= 0 && tunReady && xray.Running && !exiting && System.Diagnostics.Stopwatch.GetTimestamp() < settleUntil)
                    {
                        System.Threading.Thread.Sleep(2000);
                        if (xray.Running && !exiting && !Net.PortFree(port)) ms = Net.Test(port);
                    }
                    settleUntil = 0;
                    if (!xray.Running) ms = -1;
                }
                catch (Exception ex) { Log.Write("connect: " + ex.Message); }
                // 終了するところなら、登録の控えは消さない（下の BeginInvoke で中継だけ止める）
                if (ms <= 0 && !exiting && tunReady && !(tun && !string.IsNullOrEmpty(xray.LastError)))
                {
                    // 届かない：サーバーが無い・止まっている・IP が変わった。届く：リンクが古い・削除された・上限
                    reach = Net.TcpRtt(link.Host, link.Port, tun, 2) >= 0;
                    Log.Write("connect failed: server " + (reach == true ? "reachable" : "unreachable"));
                    // 届くのに断られた：このデバイスが外された・台数の制限が付いたのかもしれない。登録し直して、1 回だけつなぎ直す
                    if (reach == true && !reRegistered && (S.DeviceFor(invite.Id) != null || S.UnlimitedFor(invite.Id)))
                    {
                        clearedId = S.DeviceFor(invite.Id)?.Id;   // 同じ ID が返ってきたら、サーバーは中継を入れ直さないので待たない
                        lock (S) { S.ClearDevice(); S.SetUnlimited(null); S.Save(); }
                        reRegistered = true;
                        Log.Write("connect refused: registering this device again");
                        BeginInvoke((Action)(() => { xray.Stop(); busy = false; state = "off"; Connect(); }));
                        return;
                    }
                }
                BeginInvoke((Action)(() =>
                {
                    busy = false;
                    if (exiting) { xray.Stop(); return; }
                    if (ms > 0) reRegistered = false;
                    if (ms > 0)
                    {
                        if (!tun)
                        {
                            // 元の設定を控えてから、Windows のプロキシを自分に向ける。
                            // 落ちても次の Windows 起動時に必ず戻るよう、戻す予約も入れる
                            if (!SysProxy.IsOurs(S.Port)) S.Backup = SysProxy.Read();
                            S.Port = port;
                            S.Save();
                            // 管理者のときは、ユーザーのフォルダを調べずに Program Files のコピーを書く（Windows 起動時は普通の権限で動く）
                            RestoreAtLogon.Set(Admin.IsElevated ? Paths.SecureExe : File.Exists(InstalledExe) ? InstalledExe : Application.ExecutablePath);
                            // 中国の決まりのときは、ゲーム（VRChat）のログインなども直接（加速器が効くように）
                            SysProxy.Enable(port, place == "CN");
                        }
                        else S.Port = port;   // 全局モードは Windows のプロキシ設定を使わない（速度テストのポートだけ覚える）
                        connected = true;
                        tunActive = tun;
                        placeActive = place;
                        placeIpsMissing = CountryIps.Needed(place) && countryIps == null;
                        chinaCode = Place.Code(why);
                        regionReported = false;
                        latency = ms;
                        ResetLive();
                        state = "on";
                        notice = null;
                        Log.Write("connected " + ms + " ms" + (tun ? " (tun)" : ""));
                        RefreshInfo(true);
                    }
                    else
                    {
                        xray.Stop();
                        state = "ng";
                        notice = !tunReady || tun && !string.IsNullOrEmpty(xray.LastError) ? L.T("全局モードを開始できませんでした。ログを確認してください。") : FailText(reach);
                    }
                    RefreshUi();
                }));
            });
        }

        bool reRegistered;   // 断られたので登録し直した（続けて何度もしない）
        long settleUntil;    // 登録した直後：この時（Stopwatch の目盛り。時計合わせでずれない）まではつながらなくても試し直す（サーバーの中継の入れ直し待ち）
        string clearedId;    // 断られて登録し直す前の、このデバイスの ID
        bool placeIpsMissing;   // 今のつながりの国の IP の範囲が、この PC にまだ無かった（受け取れたら、つなぎ直して使う）

        // サーバーの一覧でデバイスを指す印（デバイスの ID の SHA-256 の先頭 12 文字。サーバーの handle と同じ）
        static string DevHandle(string id)
        {
            using (var h = System.Security.Cryptography.SHA256.Create())
                return string.Concat(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(id)).Select(b => b.ToString("x2"))).Substring(0, 12);
        }

        // このデバイスの登録を確かめる。まだなら、招待の鍵（リンクの ID）でサーバーに頼み、このデバイス専用の ID をもらう。
        // 戻り値はつなぐときのリンク（デバイス専用の ID。制限なし・古いサーバーならリンクの ID のまま）。
        // 登録できない（台数がいっぱい）ときは error に理由を入れる
        VlessLink Register(VlessLink invite, out string error)
        {
            error = null;
            var dev = S.DeviceFor(invite.Id);
            if (dev != null) return invite.WithId(dev.Id);
            if (S.UnlimitedFor(invite.Id)) return invite;
            XrayProcess temp = null;
            try
            {
                int port = Net.AnyFreePort();
                temp = new XrayProcess();
                temp.Start(Xray.Config(invite, port, Net.AnyFreePort()), port);
                if (!temp.Running || Net.PortFree(port)) return invite;
                string key;
                lock (S) { key = S.DeviceKey(); S.Save(); }
                var r = Info.Activate(port, invite.Id, key);
                if (r == null) return invite;   // 古いサーバー・返事が無い：今までどおり
                if (r.Unlimited) { lock (S) { S.SetUnlimited(invite.Id); S.Save(); } return invite; }
                if (r.Full && r.Devices.Count > 0)
                {
                    // このリンクを使っているデバイスを見せ、使わなくなったデバイス（1 日使っていないもの）を選んで外してもらう
                    var full = r;
                    var pick = (string)Invoke((Func<string>)(() => PickDeviceToRemove(full)));
                    // 台数を増やしてもらう：何台にしてほしいかを選び、ホストに頼む（決めるのはホスト。返事は「デバイスを管理」とお知らせに出る）。
                    // 選ばなければ、ふつうの「台数がいっぱい」を出す
                    int n = pick == MorePick ? (int)Invoke((Func<int>)(() => DevicesDialog.AskCount(this, full.Max))) : 0;
                    if (n > 0)
                    {
                        long t = Info.AskMore(port, invite.Id, n);
                        if (t > 0)
                        {
                            lock (S) { S.SetMoreAsk(invite.Id, n, t); S.Save(); }
                            error = string.Format(L.T("デバイス数の上限を {0} 台に引き上げるよう管理者に申請しました。承認されたら、もう一度「接続」を押してください。"), n);
                        }
                        else error = t < 0 ? L.T("管理者が許可していないため、台数の引き上げを申請できません。")
                                           : L.T("申請を送信できませんでした。サーバーに接続できない可能性があります。しばらくしてからもう一度お試しください。");
                        Log.Write("register: asked for more devices (" + (t > 0 ? "sent" : t < 0 ? "forbidden" : "failed") + ")");
                        return invite;
                    }
                    if (pick != null && pick != MorePick)
                    {
                        var k = Info.Kick(port, invite.Id, key, pick);
                        if (k == "ok") { Log.Write("register: removed an unused device"); r = Info.Activate(port, invite.Id, key) ?? r; }
                        else if (k == "recent") { error = L.T("そのデバイスは 1 日以内に使われているので外せませんでした。"); return invite; }
                        else if (k == "busy") { error = L.T("デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度つないでください。"); Log.Write("register: busy"); return invite; }
                    }
                }
                // 登録や削除が続いた（1 時間に 6 回まで）：理由を出す（招待の鍵のままつなぐと、ただ断られて理由が分からないため）
                if (r.Busy)
                {
                    error = L.T("デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度つないでください。");
                    Log.Write("register: busy");
                    return invite;
                }
                if (r.Full)
                {
                    error = string.Format(L.T("このリンクで登録できるデバイスの上限（{0} 台）に達しました。使っていないデバイスのアプリで「このデバイスの登録を外す」を選ぶか、管理者に登録の解除を依頼してください。"), r.Max);
                    Log.Write("register: full");
                    return invite;
                }
                if (r.Id == null) return invite;
                lock (S) { S.SetDevice(invite.Id, new DeviceReg { Id = r.Id, Video = r.Video, Key = key }); S.VideoUuid = r.Video; S.Save(); }
                // サーバーは返事をしてから中継を入れ直す（直前にも入れ直していれば最大 5 秒待つ）。そのあいだにつなぐと断られるので、少しのあいだ試し直す
                // （断られて登録し直し、前と同じ ID が返ってきたときは、サーバーは何も変えていないので待たない）
                if (r.Id != clearedId) settleUntil = System.Diagnostics.Stopwatch.GetTimestamp() + 15 * System.Diagnostics.Stopwatch.Frequency;
                clearedId = null;
                Log.Write("this device is registered");
                return invite.WithId(r.Id);
            }
            finally { temp?.Stop(); }
        }

        // ほかの画面（デバイスを管理・Android で使う・台数を選ぶなど）を開いている途中か（トレイのメニューからは、そのあいだも押せるため）
        static bool ModalOpen => Application.OpenForms.Cast<Form>().Any(f => f.Visible && f.Modal);

        // デバイスを管理：このリンクを使っているデバイスの一覧を見せ、登録を外せる（このデバイスはいつでも、ほかは 1 日使っていないものだけ）
        void ManageDevices()
        {
            var link = VlessLink.Parse(S.Link);
            if (link == null || busy || ModalOpen) return;
            ShowFromTray();
            using (var d = new DevicesDialog(S, link, () => connected ? S.Port : 0, () =>
            {
                lock (S) { S.ClearDevice(); S.Save(); }
                if (connected) Disconnect();
                state = "off";
                RefreshUi();
            }))
                d.ShowDialog(this);
            RefreshUi();
        }

        // Android で使う：Android 版をスマホに渡す（同じ Wi-Fi の QR コード・PC に保存）と、自分のリンクの QR コード
        void UseOnAndroid()
        {
            var link = VlessLink.Parse(S.Link);
            if (link == null || busy || ModalOpen) return;
            ShowFromTray();
            using (var d = new AndroidDialog(S, link, () => connected ? S.Port : 0)) d.ShowDialog(this);
        }

        // 台数がいっぱいのとき：このリンクを使っているデバイスを見せ、外すデバイスを選んでもらう（外せるのは 1 日使っていないデバイスだけ）。選ばなければ null
        const string MorePick = "+more";   // 選んだのが「台数を増やしてもらう」（デバイスの印は 16 進の 12 文字なので重ならない）

        string PickDeviceToRemove(ActResult r)
        {
            ShowFromTray();
            var now = r.Now ?? DateTime.UtcNow;
            string Ago(DateTime? t)
            {
                if (t == null) return L.T("まだ使っていない");
                var d = now - t.Value;
                if (d.TotalHours < 1) return string.Format(L.T("{0} 分前"), Math.Max(1, (int)d.TotalMinutes));
                if (d.TotalDays < 1) return string.Format(L.T("{0} 時間前"), (int)d.TotalHours);
                return string.Format(L.T("{0} 日前"), (int)d.TotalDays);
            }
            using (var f = new Form())
            {
                f.Text = Text;
                f.Font = new Font(L.FontName, 10f);
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = f.MinimizeBox = false;
                f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.CenterParent;
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.AutoScaleDimensions = new SizeF(96f, 96f);
                f.ClientSize = new Size(460, 290);
                var msg = new Label { Text = string.Format(L.T("このリンクは、ほかのデバイスで使われています（上限 {0} 台）。使わなくなったデバイスを選んで外すと、このデバイスで使えます。\n最後に使ってから 1 日たっていないデバイスは外せません。"), r.Max) };
                msg.UseCompatibleTextRendering = true;
                msg.SetBounds(14, 12, 432, 96);
                var list = new ListBox { IntegralHeight = false };
                list.SetBounds(14, 112, 432, 120);
                foreach (var d in r.Devices)
                    list.Items.Add(d.KindName + "　" + string.Format(L.T("最後に使った：{0}"), Ago(d.Seen ?? d.Added)) +
                                   (d.Idle ? "" : "　" + L.T("（1 日以内に使っているので外せません）")));
                var ok = new Button { Text = L.T("外してこのデバイスで使う"), DialogResult = DialogResult.OK, Enabled = false };
                ok.SetBounds(14, 242, 260, 34);
                var cancel = new Button { Text = L.T("キャンセル"), DialogResult = DialogResult.Cancel };
                cancel.SetBounds(346, 242, 100, 34);
                list.SelectedIndexChanged += (o, e) => ok.Enabled = list.SelectedIndex >= 0 && r.Devices[list.SelectedIndex].Idle;
                var idle = r.Devices.FindIndex(d => d.Idle);
                if (idle >= 0) list.SelectedIndex = idle;
                f.Controls.AddRange(new Control[] { msg, list, ok, cancel });
                // ホストが許可していれば、外す代わりに台数を増やしてもらうよう頼める
                bool wantMore = false;
                if (r.MoreOk && r.Max > 0 && r.Max < 10)
                {
                    f.ClientSize = new Size(460, 334);
                    var more = new Button { Text = L.T("台数の引き上げを申請…") };
                    more.SetBounds(14, 286, 260, 34);
                    more.Click += (o, e) => { wantMore = true; f.DialogResult = DialogResult.Abort; };
                    f.Controls.Add(more);
                }
                f.AcceptButton = ok; f.CancelButton = cancel;
                Theme.Use(f);
                var res = f.ShowDialog(this);
                if (wantMore) return MorePick;
                return res == DialogResult.OK && list.SelectedIndex >= 0 && r.Devices[list.SelectedIndex].Idle ? r.Devices[list.SelectedIndex].H : null;
            }
        }

        string FailText(bool? reach)
        {
            if (reach == false) return L.T("サーバーに接続できません。サーバーが停止したか、IP アドレスが変わった可能性があります。管理者に確認してください。");
            if (reach == null) return null;
            bool overCap = S.LastMonth == DateTime.UtcNow.ToString("yyyy-MM") && S.LastCap > 0 && S.LastUsed >= S.LastCap;
            return overCap ? L.T("サーバーには届きましたが、断られました。今月の上限に達したのかもしれません（来月に戻ります）。")
                           : L.T("サーバーには到達しましたが、接続が拒否されました。リンクが古い可能性があります。管理者に新しいリンクを依頼してください。");
        }

        // 送ったお願いが、まだホストの PC で反映されていない（6 分たったらあきらめる）
        bool ExitPending =>
            wantExit >= 0 && DateTime.UtcNow - wantAt < TimeSpan.FromMinutes(6) && usage != null &&
            (wantExit > 0 ? !(usage.HomeActive && usage.Home != wantPrevHome) : usage.HomeActive);

        static string Span(TimeSpan t) =>
            t.TotalMinutes >= 90 ? string.Format(L.T("{0} 時間"), Math.Round(t.TotalHours)) : string.Format(L.T("{0} 分"), Math.Max(1, (int)Math.Ceiling(t.TotalMinutes)));

        string ExitText()
        {
            if (exitSending) return L.T("ゲーム動画（yt-dlp）：送っています…");
            if (usage.Queue > 0) return string.Format(L.T("ゲーム動画（yt-dlp）：順番待ち {0} 番、10 分以内"), usage.Queue);
            if (ExitPending)
            {
                if (!usage.HostOn) return L.T("ゲーム動画（yt-dlp）：管理者の PC がオフラインです");
                var w = DateTime.UtcNow - wantAt;   // 待っている時間（止まっていないことがわかるように、秒まで出す）
                return string.Format(L.T("ゲーム動画（yt-dlp）：切替中 {0}（1 分ほど）"), (int)w.TotalMinutes + ":" + w.Seconds.ToString("00"));
            }
            if (usage.HomeActive)
                return string.Format(L.T(usage.Waiting > 0 ? "ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}（順番待ちあり）" : "ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}"),
                                     Span(usage.Home.Value - usage.ServerNow.Value));
            return L.T("ゲーム動画（yt-dlp）：通常");
        }

        ContextMenuStrip ExitMenu()
        {
            var m = new ContextMenuStrip { Font = new Font(L.FontName, 10f) };
            // 連打で回数を無駄にしないように：送っている間・切り替え中・回数を使い切ったときは選べなくする
            long left = usage?.Left ?? -1;
            if (left >= 0 && wantExit >= 0 && ExitPending) left = Math.Max(0, left - 1);   // 送ったお願いの分（サーバーの表に出るまで）
            bool busyExit = exitSending || ExitPending;
            bool used = left == 0;
            if (busyExit) m.Items.Add(L.T("切り替え中です。終わるまでお待ちください")).Enabled = false;
            else if (used)
                m.Items.Add(string.Format(L.T("切り替えの回数を使い切りました（{0}後にまた使えます）"),
                    usage?.Reset is DateTime r && usage.ServerNow is DateTime n && r > n ? Span(r - n) : Span(TimeSpan.FromHours(1)))).Enabled = false;
            else if (left > 0) m.Items.Add(string.Format(L.T("この 1 時間に、あと {0} 回切り替えられます"), left)).Enabled = false;
            if (m.Items.Count > 0) m.Items.Add(new ToolStripSeparator());
            foreach (var min in new[] { 30, 60, 180, 1440 })
            {
                int mm = min;
                m.Items.Add(string.Format(L.T("管理者の家の回線を使う：{0}"), Span(TimeSpan.FromMinutes(mm))), null, (o, e) => RequestExit(mm)).Enabled = !busyExit && !used && (usage?.HomeOk ?? true);
            }
            var back = m.Items.Add(L.T("通常に戻す"), null, (o, e) => RequestExit(0));
            back.Enabled = !busyExit && !used && usage != null && (usage.HomeActive || usage.Queue > 0);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(L.T("「全部のアプリを通す」のときだけ効きます（VRChat の中の動画・yt-dlp）")).Enabled = false;
            return m;
        }

        void RequestExit(int minutes)
        {
            var link = VlessLink.Parse(S.Link);
            if (link == null || !connected) return;
            int port = S.Port;
            var prev = usage?.Home;
            exitSending = true;   // 押したらすぐ「送っています…」にする
            exitTicks = 0;
            exitTimer.Start();
            RefreshUi();
            Task.Run(() =>
            {
                bool ok = Info.SetExit(port, link.Id, minutes);
                BeginInvoke((Action)(() =>
                {
                    exitSending = false;
                    if (!ok) { RefreshUi(); MessageBox.Show(this, L.T("切り替えられませんでした。しばらくしてからもう一度お試しください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                    Log.Write("exit request: " + minutes);
                    wantExit = minutes; wantAt = DateTime.UtcNow; wantPrevHome = prev;
                    exitTicks = 0;
                    RefreshUi();
                }));
            });
        }

        // サーバーのお知らせ係から受け取った「ゲームの動画用の ID」を覚える（次につなぐときから使う）
        // 戻り値：ホストが「友達がいる国」を変えた（つないでいれば、つなぎ直して新しい決まりにする）
        bool LearnVideo(UsageInfo u)
        {
            if (u == null) return false;
            bool regionChanged = false;
            lock (S)
            {
                if (u.Region != null && u.Region != (S.Region ?? "auto"))
                {
                    // 国が決まり、今の決まりと同じなら、つなぎ直さない（全部の通信が一瞬切れるため）
                    regionChanged = u.Region == "auto" || (u.Region == "none" ? "" : u.Region) != placeActive;
                    S.Region = u.Region == "auto" ? null : u.Region; S.Save();
                    Log.Write("region updated: " + u.Region);
                }
                var link = VlessLink.Parse(S.Link);
                bool registered = link != null && S.DeviceFor(link.Id) != null;
                if (!registered && u.Video != null && u.Video != S.VideoUuid) { S.VideoUuid = u.Video; S.Save(); Log.Write("video id updated"); }
                // 家から出すサイトとアプリ（ホストが変えたら、次につなぐときから使う）
                if (u.Sites != null && u.Apps != null && !(Same(u.Sites, S.HomeSites) && Same(u.Apps, S.HomeApps)))
                {
                    S.HomeSites = u.Sites; S.HomeApps = u.Apps; S.Save();
                    Log.Write("home lists updated: " + u.Sites.Count + " sites, " + u.Apps.Count + " apps");
                }
            }
            return regionChanged;
        }

        static bool Same(System.Collections.Generic.List<string> a, System.Collections.Generic.List<string> b) => b != null && a.Count == b.Count && System.Linq.Enumerable.SequenceEqual(a, b);

        // 100 GB 以上は小数をつけない（使用量の行が画面の幅に収まるように）
        static string FmtSize(long b) => b >= 100_000_000_000 ? (b / 1e9).ToString("0") + " GB" : b >= 1_000_000_000 ? (b / 1e9).ToString("0.0") + " GB" : (b / 1e6).ToString("0") + " MB";

        // つないでいる間：今月の使用量を読む。checkUpdate なら新しい版も確かめ、あれば裏でダウンロードしておく
        void RefreshInfo(bool checkUpdate)
        {
            var link = VlessLink.Parse(S.Link);
            if (link == null || !connected) return;
            int port = S.Port;
            // 国の判定をまだ知らせていなければ、使用量を読むついでに知らせる（届かなければ次に読むときにもう一度）
            var reg = S.DeviceFor(link.Id);
            var dev = regionReported ? null : reg;
            string place = placeActive;
            string code = chinaCode;
            bool needIps = CountryIps.Needed(place) && (placeIpsMissing || CountryIps.Stale(place));
            bool ipsMissing = placeIpsMissing;
            bool tun = tunActive;
            string myHandle = reg == null ? null : DevHandle(reg.Id);
            Task.Run(() =>
            {
                var u = Info.Usage(port, link.Id);
                if (LearnVideo(u)) regionStale = true;
                bool reported = dev != null && Info.Report(port, link.Id, dev.Key, place, code);
                // その国の IP の範囲を受け取る（無かった・古い）。無かったのを受け取れたら、つなぎ直して使う
                if (needIps && Info.FetchCountryIps(port, link.Id, place))
                {
                    Log.Write("country list updated: " + place);
                    if (ipsMissing) { placeIpsMissing = false; regionStale = true; }
                }
                if (reported) regionReported = true;
                // サーバーが送り元の IP で国を決めた：今の決まりを決めたときと違えば、決め直して、違えばつなぎ直す（次につなぐときから IP を使う）
                var me = myHandle == null ? null : u?.Devices?.FirstOrDefault(x => x.H == myHandle);
                string ipc = me?.Ipc, ipcc = me?.Ipcc;
                if (ipc != null && (ipc != seenIpc || ipcc != seenIpcc))
                {
                    seenIpc = ipc; seenIpcc = ipcc;
                    if (ipc != S.LastIpc || ipcc != S.LastIpcc) lock (S) { S.LastIpc = ipc; S.LastIpcc = ipcc; S.Save(); }
                    // 全局モードの間は直接の試しができない（中継を通ってしまう）ので、IP が中国・強い印があるとき以外は今のまま（つなぎ直したときに試す）
                    string want = Place.Decide(S.Region, place, ipc, ipcc, out var why2);
                    Log.Write("ip country: " + ipc + (ipcc != null ? " " + ipcc : "") + " -> rules " + (want == "" ? "all via relay" : want) + " (" + why2 + ")");
                    if (want != place) regionStale = true;
                }
                var moveTo = u?.MoveLink != null ? Info.Move(link, u.MoveLink, u.MoveSig) : null;
                UpdateInfo ready = null;
                if (checkUpdate && !updating && !Admin.IsElevated)
                {
                    var latest = Info.Latest(port, link.Rk);
                    // 「前の版に戻す」で戻した版は、自動ではダウンロードしない（ボタンからは選べる）
                    if (Info.IsNewer(latest) && latest.Sha != S.SkipSha && Info.Download(port, latest)) ready = latest;
                }
                BeginInvoke((Action)(() =>
                {
                    if (u != null)
                    {
                        usage = u;
                        // 台数のお願いに返事があった：1 回だけ知らせる
                        var ans = Info.MoreAnswer(S, link.Id, u);
                        if (ans == "yes" || ans == "no")
                        {
                            int n = S.MoreAskN;
                            lock (S) { S.ClearMoreAsk(); S.Save(); }
                            tray.ShowBalloonTip(8000, "Riftgate", ans == "yes" ? Info.MoreYesText(n, u) : L.T("台数の引き上げ申請は承認されませんでした。"), ToolTipIcon.Info);
                            Log.Write("more devices: " + ans);
                        }
                        else if (ans == "gone") lock (S) { S.ClearMoreAsk(); S.Save(); }   // 別のデバイスの新しいお願いに置き換わった
                        var month = DateTime.UtcNow.ToString("yyyy-MM");
                        if (S.LastUsed != u.Used || S.LastCap != u.Cap || S.LastMonth != month)
                        {
                            lock (S) { S.LastUsed = u.Used; S.LastCap = u.Cap; S.LastMonth = month; S.Save(); }
                        }
                    }
                    if (moveTo != null && connected && !busy && VlessLink.Parse(S.Link)?.Host == link.Host) { MoveServer(u.MoveLink); return; }
                    if (regionStale && connected && !busy && !testing)
                    {
                        regionStale = false;
                        Log.Write("region changed: reconnecting");
                        Disconnect(); state = "off"; RefreshUi(); Connect();
                        return;
                    }
                    if (usage != null && (usage.HomeActive || usage.Queue > 0) && !exitTimer.Enabled) exitTimer.Start();
                    if (ready != null) readyUpdate = ready;
                    if (reported) { quickLeft = 2; quick.Interval = 4000; quick.Stop(); quick.Start(); }
                    RefreshUi();
                }));
            });
        }

        // ホストが IP を変えた：新しいリンクに入れ替えて、つなぎ直す（古いサーバーはこのあと消される）
        void MoveServer(string newLink)
        {
            Log.Write("server moved: reconnecting with the new link");
            Disconnect();
            S.Link = newLink;
            S.Save();
            usage = null;
            movedAt = DateTime.UtcNow;
            state = "off";
            Connect();
            RefreshUi();
        }

        // 「アップデート」：つないでいなくても、裏で一時的に中継を通して新しい版を確かめ、ダウンロードする（Windows の設定は変えない）
        void CheckUpdate()
        {
            var link = VlessLink.Parse(S.Link);
            if (link == null || busy || testing || updating) return;
            if (Admin.IsElevated)
            {
                // 管理者として動いている間は、exe を入れ替えない。普通に開き直すと、そちらで確かめて更新する
                MessageBox.Show(this, L.T("管理者として動いている間は更新できません。いったん終了して開き直すと、新しい版を確かめます。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (link.Rk == null)
            {
                MessageBox.Show(this, L.T("このリンクはアップデートに対応していません。管理者に新しいリンクを依頼してください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            updating = true;
            RefreshUi();
            bool wasConnected = connected;
            int port = S.Port;
            Task.Run(() =>
            {
                UpdateInfo latest = null;
                bool downloaded = false;
                XrayProcess temp = null;
                try
                {
                    if (!wasConnected)
                    {
                        port = Net.AnyFreePort();
                        temp = new XrayProcess();
                        temp.Start(Xray.Config(link, port, Net.AnyFreePort()), port);
                        // 自分の xray がそのポートで動いていることを確かめてから聞く（ほかのプログラムに ID を渡さない）
                        if (!temp.Running || Net.PortFree(port)) throw new Exception("temporary xray not running");
                    }
                    latest = Info.Latest(port, link.Rk);
                    if (Info.IsNewer(latest)) downloaded = Info.Download(port, latest);
                }
                catch (Exception ex) { Log.Write("update check: " + ex.Message); }
                finally { temp?.Stop(); }
                BeginInvoke((Action)(() =>
                {
                    updating = false;
                    RefreshUi();
                    if (latest == null)
                        MessageBox.Show(this, L.T("新しい版を確認できませんでした。サーバーにつながるか確かめてください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else if (!Info.IsNewer(latest))
                        MessageBox.Show(this, L.T("最新版です") + "（" + Info.Current + "）", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    else if (!downloaded)
                        MessageBox.Show(this, L.T("新しい版をダウンロードできませんでした。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else if (mustUpdate != null)
                        ApplyUpdate(latest);   // 更新しないと使えない状態なので、確認せずに入れ替える
                    else
                    {
                        readyUpdate = latest;
                        RefreshUi();
                        var msg = L.T("今の版：") + Info.Current + "\n" + L.T("新しい版：") + latest.Version + "\n\n" +
                                  (connected ? L.T("新しい版に更新します。いったん切断して、自動でつなぎ直します。") : L.T("新しい版に更新します。"));
                        if (MessageBox.Show(this, msg, Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                            ApplyUpdate(latest);
                    }
                }));
            });
        }

        // 起動時：新しい版があれば、ダウンロードして入れ替え、新しい版で起動し直す（古い版のままでは使えない）。
        // 確認そのものができないとき（サーバーにつながらない・リンクに鍵が無い）は、そのまま使えるようにする
        void StartupUpdateCheck(bool connectAfter)
        {
            var link = VlessLink.Parse(S.Link);
            // 管理者として動くときは更新しない（直前に普通の権限の方が確かめている。管理者のまま exe を入れ替えないため）
            if (link == null || link.Rk == null || Admin.IsElevated) { if (connectAfter) Connect(); return; }
            state = "checking";
            RefreshUi();
            Task.Run(() =>
            {
                UpdateInfo latest = null;
                bool ready = false;
                XrayProcess temp = null;
                try
                {
                    int port = Net.AnyFreePort();
                    temp = new XrayProcess();
                    temp.Start(Xray.Config(link, port, Net.AnyFreePort()), port);
                    // 自分の xray がそのポートで動いていることを確かめてから聞く
                    if (temp.Running && !Net.PortFree(port))
                    {
                        LearnVideo(Info.Usage(port, link.Id));   // ゲームの動画用の ID を、つなぐ前に受け取っておく
                        var l = Info.Latest(port, link.Rk);
                        if (Info.IsNewer(l) && l.Sha != S.SkipSha)
                        {
                            latest = l;
                            BeginInvoke((Action)(() => { state = "updating"; RefreshUi(); }));
                            ready = Info.Download(port, latest);
                        }
                    }
                }
                catch (Exception ex) { Log.Write("startup update check: " + ex.Message); }
                finally { temp?.Stop(); }
                BeginInvoke((Action)(() =>
                {
                    if (latest != null && ready && Info.Ready(latest) && SwapInstalled(Info.UpdateFile, keepPrev: true))
                    {
                        Log.Write("updated to " + latest.Version + " at startup");
                        S.SkipSha = null;
                        S.Save();
                        RestartInstalled(connectAfter);
                        return;
                    }
                    if (latest != null)
                    {
                        // 新しい版があるのに入れられなかった：「更新」だけできる状態にする
                        mustUpdate = latest;
                        state = "mustupdate";
                        ShowFromTray();
                        RefreshUi();
                        return;
                    }
                    state = "off";
                    RefreshUi();
                    if (connectAfter) Connect();
                }));
            });
        }

        // 確かめ済みの新しい版に入れ替える。今の版は RiftgateClient.prev.exe として残す（「前の版に戻す」用）
        void ApplyUpdate(UpdateInfo u)
        {
            if (!Info.Ready(u)) { MessageBox.Show(this, L.T("更新に失敗しました。"), Text); readyUpdate = null; RefreshUi(); return; }
            if (!SwapInstalled(Info.UpdateFile, keepPrev: true)) { MessageBox.Show(this, L.T("更新に失敗しました。"), Text); return; }
            Log.Write("updated to " + u.Version);
            S.SkipSha = null;
            S.Save();
            RestartInstalled();
        }

        void Rollback()
        {
            if (Admin.IsElevated || !File.Exists(Info.PrevFile) || busy) return;
            ShowFromTray();
            if (MessageBox.Show(this, L.T("前の版に戻します。"), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            string badSha = null;
            try { badSha = File.Exists(InstalledExe) ? Info.FileSha(InstalledExe) : null; } catch { }
            if (!SwapInstalled(Info.PrevFile, keepPrev: false)) { MessageBox.Show(this, L.T("更新に失敗しました。"), Text); return; }
            try { File.Delete(Info.PrevFile); } catch { }   // 戻したら、前の版の控えは使い終わり
            S.SkipSha = badSha;                              // 戻した版は、自動ではもう入れない
            S.Save();
            Log.Write("rolled back");
            RestartInstalled();
        }

        // 自分専用フォルダの exe を source で置き換える。動いている exe は消せないが名前は変えられるので、どかしてから置く
        static bool SwapInstalled(string source, bool keepPrev)
        {
            if (Admin.IsElevated) return false;   // 管理者のときは、ユーザーのフォルダの exe を入れ替えない
            var inst = InstalledExe;
            var running = Application.ExecutablePath;
            var aside = keepPrev ? Info.PrevFile : Info.BadFile;
            var tmp = inst + ".copy";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(inst));
                File.Copy(source, tmp, true);   // 先に写しを作る（source が prev のときに、どかすと消えるため）
                if (File.Exists(aside)) File.Delete(aside);
                if (File.Exists(inst)) File.Move(inst, aside);
                else if (keepPrev) File.Copy(running, aside, true);
                File.Move(tmp, inst);
                if (source == Info.UpdateFile) File.Delete(source);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("swap: " + ex.Message);
                try { if (!File.Exists(inst) && File.Exists(aside)) File.Move(aside, inst); } catch { }
                try { File.Delete(tmp); } catch { }
                return false;
            }
        }

        // 入れ替えた exe を起動して、自分は終わる（つないでいたら、新しい方でつなぎ直す）
        void RestartInstalled(bool? connectAfter = null)
        {
            if (Admin.IsElevated) return;   // ユーザーのフォルダの exe を、管理者のまま起動しない
            var args = "--updated" + ((connectAfter ?? connected) ? " --connect" : "") + (startHidden && !Visible ? " --hidden" : "");
            try { Process.Start(new ProcessStartInfo(InstalledExe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(InstalledExe) }); }
            catch (Exception ex) { Log.Write("restart: " + ex.Message); MessageBox.Show(this, L.T("更新に失敗しました。"), Text); return; }
            exiting = true;
            Close();
        }

        // 管理者として起動し直す（つないだ状態から始める）
        void RelaunchElevated()
        {
            // 管理者として起動するのは、Program Files のコピー（普通のユーザーには書き換えられない）。
            // まだ無い・今の版より古いときだけ、自分専用フォルダのコピーを起動し、それが自分を Program Files に写してから起動し直す
            // （ダウンロードフォルダなど、ほかのファイルが混ざる場所の exe は管理者で起動しない）
            string exe;
            try { exe = SecureInstall.Usable() ? Paths.SecureExe : EnsureInstalled(); }
            catch (Exception ex)
            {
                Log.Write("install: " + ex.Message);
                notice = L.T("全局モードを開始できませんでした。ログを確認してください。");
                state = "off";
                RefreshUi();
                return;
            }
            // 起動したユーザーを渡す（管理者の別アカウントで動くと、リンクや設定が見えないため、そのときは止める）
            string sid;
            using (var id = System.Security.Principal.WindowsIdentity.GetCurrent()) sid = id.User?.Value ?? "";
            var args = "--connect --user " + sid + (startHidden || !Visible ? " --hidden" : "");
            try
            {
                Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(exe) });
            }
            catch (Exception ex)
            {
                // 管理者の許可を断られた
                Log.Write("elevate: " + ex.Message);
                notice = L.T("Windows の管理者権限が許可されなかったため、全局モードでは接続できませんでした。");
                state = "off";
                ShowFromTray();
                RefreshUi();
                return;
            }
            Log.Write("relaunched as administrator");
            exiting = true;
            Close();
        }

        // 速さを測る：VPS までの往復、中継を通って YouTube までの往復、中継を通したダウンロードの速さ
        void SpeedTest()
        {
            var link = VlessLink.Parse(S.Link);
            if (!connected || testing || link == null) return;
            testing = true;
            speedText = null;
            RefreshUi();
            int port = S.Port;
            Task.Run(() =>
            {
                int vps = Net.TcpRtt(link.Host, link.Port, tunActive);
                int yt = Net.RelayRtt(port);
                double mbps = Net.DownloadMbps(port, 20_000_000, 15);
                BeginInvoke((Action)(() =>
                {
                    testing = false;
                    if (!connected) { RefreshUi(); return; }
                    string Ms(int v) => v > 0 ? v + " ms" : v == 0 ? "<1 ms" : L.T("測れませんでした");
                    if (yt > 0) latency = yt; // 上の「延迟」も、測った値に合わせる
                    string speed = mbps >= 0 ? mbps.ToString("0.0") + " Mbps" : L.T("測れませんでした");
                    lblSpeed.Text = L.T("VPS まで") + " " + Ms(vps) + "　" + L.T("YouTube まで") + " " + Ms(yt) + "\n" + L.T("下り") + " " + speed;
                    speedText = "Riftgate " + L.T("速度テスト") + "  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "\r\n" +
                                L.T("中継先：") + (string.IsNullOrEmpty(link.Name) ? "-" : link.Name) + "\r\n" +
                                L.T("VPS まで") + "：" + Ms(vps) + "\r\n" +
                                L.T("YouTube まで") + "：" + Ms(yt) + "\r\n" +
                                L.T("下り") + "：" + speed;
                    lnkCopy.Text = L.T("結果をコピー");
                    Log.Write("speed test: vps " + vps + " ms, youtube " + yt + " ms, " + speed);
                    RefreshUi();
                }));
            });
        }

        void Disconnect()
        {
            SysProxy.Restore(S.Backup, S.Port);   // このアプリが入れた設定のときだけ戻す（全局モードでは何もしない）
            RestoreAtLogon.Clear();
            xray.Stop();
            connected = false;
            tunActive = false;
            ResetLive();
            Log.Write("disconnected");
        }

        void ShowFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void ExitApp()
        {
            if (connected)
            {
                ShowFromTray();
                if (MessageBox.Show(this, L.T("切断して終了しますか？"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            exiting = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing)
            {
                e.Cancel = true;
                Hide();
                if (!hintShown)
                {
                    hintShown = true;
                    tray.ShowBalloonTip(5000, L.T("Riftgate"), L.T("右下のアイコンで動き続けています。終了するときはアイコンを右クリック →「終了」。"), ToolTipIcon.Info);
                }
                return;
            }
            // 終わるとき（シャットダウンを含む）は、必ず Windows のプロキシを元に戻す
            Disconnect();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosing(e);
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        // 自動起動は、ダウンロードフォルダなどではなく自分専用のフォルダに置いたコピーから起動する
        // （ほかのファイルが混ざりやすい場所から毎回起動すると、すり替えられた DLL を読み込む危険があるため）
        public static string InstalledExe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "RiftgateClient", "RiftgateClient.exe");

        public static Version InstalledVersion()
        {
            try { return File.Exists(InstalledExe) ? System.Reflection.AssemblyName.GetAssemblyName(InstalledExe).Version : null; }
            catch { return null; }
        }

        // 自分専用フォルダに今の exe をコピーして、そのパスを返す
        public static string EnsureInstalled()
        {
            if (string.Equals(Application.ExecutablePath, InstalledExe, StringComparison.OrdinalIgnoreCase)) return InstalledExe;
            if (InstalledVersion() is Version v && v > Info.Current) return InstalledExe;   // アップデートで入った新しい版を、古い版で上書きしない
            Directory.CreateDirectory(Path.GetDirectoryName(InstalledExe));
            File.Copy(Application.ExecutablePath, InstalledExe, true);
            return InstalledExe;
        }

        // 戻り値：失敗したときの説明（成功なら null）
        public static string SetAutoStart(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (!on) { k.DeleteValue("RiftgateClient", false); return null; }
                try
                {
                    // 管理者として動くときは、ユーザーのフォルダにコピーしない（あるものを使う。無ければ Program Files のコピー）
                    var exe = !Admin.IsElevated ? EnsureInstalled() : Paths.SecureExe;
                    k.SetValue("RiftgateClient", "\"" + exe + "\" --hidden");
                    return null;
                }
                catch (Exception ex)
                {
                    Log.Write("autostart: " + ex.Message);
                    return L.T("自動起動の設定に失敗しました。") + "\n" + ex.Message;
                }
            }
        }

        // 自動起動が入っているなら、自分専用フォルダのコピーを今の exe と同じにしておく（更新したときのため）
        public static void RefreshAutoStart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                if (k?.GetValue("RiftgateClient") == null) return;
            if (string.Equals(Application.ExecutablePath, InstalledExe, StringComparison.OrdinalIgnoreCase)) return;
            SetAutoStart(true);
        }
    }
}
