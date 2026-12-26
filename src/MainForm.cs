using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Riftgate
{
    class MainForm : Form
    {
        readonly Relay relay;
        Settings S => relay.S;
        bool busy;
        string lastTest; // "ok" / "ng" / null
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 5 * 60 * 1000 };
        // 2 分ごとに通信量を読む（「使用中」の表示と、上限での自動停止）
        public const int PollMinutes = 2;
        readonly System.Windows.Forms.Timer usageTimer = new System.Windows.Forms.Timer { Interval = PollMinutes * 60 * 1000 };
        readonly NotifyIcon tray = new NotifyIcon();
        bool exiting, trayHintShown;
        bool polling;
        readonly bool startMinimized;

        readonly Label lblStatus = new Label(), lblDetail = new Label();
        readonly GroupBox grpServer = new GroupBox(), grpFriends = new GroupBox();
        readonly Panel pnlKey = new Panel(), pnlSrv = new Panel();
        readonly Label lblKeyHelp = new Label(), lblSrv = new Label();
        readonly LinkLabel lnkVultr = new LinkLabel(), lnkChangeKey = new LinkLabel(), lnkManual = new LinkLabel(), lnkManual2 = new LinkLabel(), lnkPlan = new LinkLabel(), lnkCap = new LinkLabel(), lnkDefCap = new LinkLabel(), lnkShowIp = new LinkLabel();
        bool showIp;   // サーバーの IP を見せるか（起動するたびに隠した状態に戻る）
        readonly TextBox txtKey = new TextBox();
        readonly Button btnSaveKey = new Button(), btnCreate = new Button(), btnRotate = new Button(), btnDelete = new Button();
        readonly ListView lvFriends = new ListView();
        readonly ComboBox cboPlace = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        bool placesLoading, placesLoaded;
        readonly Label lblCap = new Label();
        readonly Button btnAdd = new Button(), btnQr = new Button(), btnRemove = new Button(), btnExit = new Button();
        readonly System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer { Interval = 30 * 1000 }; // 「あと何分」の表示用
        readonly CheckBox chkAuto = new CheckBox();
        readonly Button btnTest = new Button(), btnLog = new Button(), btnUpdate = new Button();
        readonly LinkLabel lnkHome = new LinkLabel();   // 家から出すサイトとアプリを決める
        AppUpdate.Release newer;   // GitHub にある、この版より新しい版（無ければ null）
        readonly Button btnSupport = new Button();   // 作者への支援のリンク
        // 画面を分ける：友達ごとの操作は「管理…」の画面、サーバーの操作は「サーバーの管理」、アプリ全体の設定は「設定」にまとめる
        readonly Button btnManage = new Button(), btnSrvMenu = new Button();
        Button btnTheme;                       // 画面の明るさ（1 回押すだけなので、下の段にそのまま出す）
        FriendManageForm manage;   // 開いている「友達の管理」の画面
        const string SupportKofi = "https://ko-fi.com/SoL5noAH";
        const string SupportAfdian = "https://afdian.com/a/SoL5noAH";

        static Font UiFont => new Font(L.FontName, 10f);
        readonly ComboBox cboLang = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };   // 画面の言語

        public MainForm(bool minimized)
        {
            startMinimized = minimized;
            Paths.Ensure();
            XrayBin.Ensure();
            XrayBin.KillStale();
            relay = new Relay(Settings.Load()); // 読めなければ Program 側で止める
            L.Lang = S.Lang ?? L.DefaultLang();

            Text = "Riftgate " + typeof(MainForm).Assembly.GetName().Version.ToString(3) + " beta"; // まだ試験中
            Font = UiFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(806, 694);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Theme.SetMode(S.ThemeMode);
            Theme.Use(this, RefreshUi);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Build();
            BuildTray();
            ApplyTexts();
            RefreshUi();

            timer.Tick += (s, e) => { if (!busy && S.Current != null) RunTest(false); };
            timer.Start();
            clock.Tick += (s, e) => { if (!busy && S.Friends.Any(f => f.HomeUntil != null)) RefreshUi(); };
            clock.Start();
            usageTimer.Tick += (s, e) => PollUsage();
            usageTimer.Start();
            requestTimer.Tick += (s, e) =>
            {
                if (limitsAgain && !busy && !polling && S.Current != null) { limitsAgain = false; PollUsage(); }
                // 起動したとき、答えていないお願いが残っていたら、1 回だけ知らせる（画面を開いたときに聞く）
                if (!moreToldAtStart) { moreToldAtStart = true; foreach (var f in S.Friends.Where(x => x.MoreSt == "wait").ToList()) OnMoreAsked(f); }
                CheckRequests();
            };
            requestTimer.Start();
            relay.MoreAsked += f => { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => OnMoreAsked(f))); } catch (InvalidOperationException) { } };
            Activated += (s, e) => { if (moreAsk.Count > 0) BeginInvoke((Action)AskMoreNext); };
            // 今の速さ：画面を開いている間（デバイスの一覧を開いている間も）だけ、サーバーの数字を 2 秒ごとに受け取る
            relay.LiveUpdated += () => { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)UpdateSpeeds); } catch (InvalidOperationException) { } };
            liveTimer.Tick += (s, e) => relay.Live(S.Current != null && ((Visible && WindowState != FormWindowState.Minimized) || devicesOpen));
            liveTimer.Start();
        }

        readonly System.Windows.Forms.Timer liveTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        bool devicesOpen;

        // 速さの欄だけ書き換える（一覧を作り直さないので、選んだ行やスクロールはそのまま）
        void UpdateSpeeds()
        {
            if (IsDisposed || lvFriends.Items.Count != S.Friends.Count) return;
            for (int i = 0; i < S.Friends.Count; i++)
            {
                var it = lvFriends.Items[i];
                var text = SpeedText(S.Friends[i]);
                if (it.SubItems.Count > 3 && it.SubItems[3].Text != text) it.SubItems[3].Text = text;
            }
        }

        // 友達ごとの通信量を読む（上限を超えた友達はここで自動的に止まる）
        // 友達の「出口を変えて」のお願いを 20 秒ごとに見る（友達の待ち時間を短くするため）
        readonly System.Windows.Forms.Timer requestTimer = new System.Windows.Forms.Timer { Interval = 20 * 1000 };
        bool checkingRequests;
        DateTime lastRequestError = DateTime.MinValue;   // 2 分ごとの確認（polling）とは別の印にする（重なっても 2 分ごとの確認が飛ばされないように。順番は relay の中で守る）
        void CheckRequests()
        {
            if (busy || polling || checkingRequests || S.Current == null) return;
            checkingRequests = true;
            Task.Run(() =>
            {
                bool changed = false;
                try { changed = relay.CheckRequests(); }
                catch (Exception ex)
                {
                    // つながらないときに 20 秒ごとにログが増えないよう、書くのは 10 分に 1 回まで
                    if (DateTime.UtcNow - lastRequestError > TimeSpan.FromMinutes(10)) { lastRequestError = DateTime.UtcNow; Log.Write(L.T("申請の確認に失敗: ") + ex.Message); }
                }
                BeginInvoke((Action)(() => { checkingRequests = false; if (changed) RefreshUi(); }));
            });
        }

        void PollUsage()
        {
            if (busy || polling || S.Current == null) return;
            polling = true;
            RefreshButtons();
            Task.Run(() =>
            {
                try { relay.PollUsage(); } catch (Exception ex) { Log.Write(L.T("通信量の確認に失敗: ") + ex.Message); }
                BeginInvoke((Action)(() => { polling = false; RefreshUi(); }));
            });
        }

        void Build()
        {
            lblStatus.SetBounds(20, 16, 288, 32);
            lblDetail.SetBounds(22, 50, 766, 40);
            lblDetail.ForeColor = Color.DimGray;
            lblDetail.UseCompatibleTextRendering = true; // スペースの無い日本語・中国語も折り返す
            // 右上：支援のリンク（押すとメニュー。決まったページをブラウザで開くだけ）
            btnSupport.SetBounds(640, 16, 150, 30);
            btnSupport.Click += (s, e) => SupportMenu().Show(btnSupport, new Point(0, btnSupport.Height));
            // 右上：言語（変えるとアプリを起動し直す。友達の接続はサーバーだけで動くので、そのまま）
            cboLang.SetBounds(538, 18, 96, 28);
            cboLang.Font = new Font("Segoe UI", 9.5f);
            cboLang.Items.AddRange(L.LangNames);
            cboLang.SelectedIndex = Math.Max(0, Array.IndexOf(L.Langs, L.Lang));
            cboLang.SelectedIndexChanged += (s, e) => ChangeLang(L.Langs[Math.Max(0, cboLang.SelectedIndex)]);
            Controls.AddRange(new Control[] { lblStatus, lblDetail, cboLang, btnSupport });

            // サーバー
            grpServer.SetBounds(16, 96, 774, 160);
            Controls.Add(grpServer);

            pnlKey.SetBounds(10, 24, 754, 128);
            lblKeyHelp.SetBounds(0, 0, 754, 44);
            lblKeyHelp.UseCompatibleTextRendering = true;
            lnkVultr.SetBounds(0, 46, 468, 22);
            lnkVultr.LinkClicked += (s, e) => Open("https://my.vultr.com/settings/#settingsapi");
            txtKey.SetBounds(0, 76, 360, 28);
            txtKey.UseSystemPasswordChar = true;
            btnSaveKey.SetBounds(368, 74, 100, 32);
            btnSaveKey.Click += (s, e) => SaveKey();
            lnkManual.SetBounds(0, 108, 754, 22);
            lnkManual.Click += (s, e) => { if (S.RecoveryPending) RecoverManual(); else UseManual(); };
            pnlKey.Controls.AddRange(new Control[] { lblKeyHelp, lnkVultr, txtKey, btnSaveKey, lnkManual });

            pnlSrv.SetBounds(10, 24, 754, 128);
            lblSrv.SetBounds(0, 0, 754, 48);
            // よく使う：IP を表示（スクショに写さないため、ふだんは隠す）・IP を変える（Vultr）。たまに使う：サーバーの管理のメニュー
            lnkShowIp.SetBounds(0, 58, 200, 22);
            btnSrvMenu.Click += (s, e) => ServerMenu().Show(btnSrvMenu, new Point(0, btnSrvMenu.Height));
            lnkShowIp.LinkClicked += (s, e) => { showIp = !showIp; RefreshUi(); };
            lblSrv.UseCompatibleTextRendering = true;
            cboPlace.SetBounds(0, 60, 250, 30);
            cboPlace.SelectedIndexChanged += (s, e) =>
            {
                if (cboPlace.SelectedItem is Vultr.Place p && S.Region != p.Id) { S.Region = p.Id; S.RegionName = p.Name; S.Save(); }
            };
            btnCreate.SetBounds(262, 54, 206, 40);
            btnCreate.Click += (s, e) => CreateServer();
            btnRotate.SetBounds(0, 54, 150, 36);
            btnRotate.Click += (s, e) => RotateServer();
            btnDelete.SetBounds(158, 54, 150, 36);
            btnDelete.Click += (s, e) => DeleteServer();
            lnkChangeKey.SetBounds(0, 102, 200, 22);
            lnkChangeKey.LinkClicked += (s, e) => ChangeKey();
            lnkManual2.SetBounds(446, 102, 308, 22);
            lnkManual2.TextAlign = ContentAlignment.TopRight;
            lnkManual2.LinkClicked += (s, e) => UseManual();
            lnkPlan.SetBounds(446, 102, 308, 22);
            lnkPlan.TextAlign = ContentAlignment.TopRight;
            lnkPlan.LinkClicked += (s, e) => ChangePlan();
            pnlSrv.Controls.AddRange(new Control[] { lblSrv, lnkShowIp, btnRotate, btnSrvMenu, cboPlace, btnCreate, lnkChangeKey, lnkManual2 });
            grpServer.Controls.AddRange(new Control[] { pnlKey, pnlSrv });

            // 友達
            grpFriends.SetBounds(16, 266, 774, 364);
            Controls.Add(grpFriends);
            lvFriends.SetBounds(12, 26, 750, 150);
            lvFriends.View = View.Details;
            lvFriends.FullRowSelect = true;
            lvFriends.MultiSelect = true;   // 上限と削除は、選んだ全員にまとめて
            lvFriends.HideSelection = false;
            lvFriends.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            // 幅は、出る文の一番長いもの（「11/28 使用」「動画:家 24時間」「1350 GB / 1350 GB*」など）が切れないように測って決めた
            lvFriends.Columns.Add(L.T("名前"), 84);
            lvFriends.Columns.Add(L.T("状態"), 94);
            lvFriends.Columns.Add(L.T("国"), 124);   // 友達のデバイスが知らせた国の判定（デバイスの一覧と同じもの）
            lvFriends.Columns.Add(L.T("今の速さ"), 100);   // 画面を開いている間は 2 秒ごと（閉じていれば前回の確認からの平均）
            lvFriends.Columns.Add(L.T("出口"), 116);
            lvFriends.Columns.Add(L.T("今日"), 72, HorizontalAlignment.Right);
            lvFriends.Columns.Add(L.T("今月 / 上限"), 150, HorizontalAlignment.Right);
            lvFriends.DoubleClick += (s, e) => OpenManage();
            lvFriends.SelectedIndexChanged += (s, e) => RefreshButtons();
            // Ctrl + A で全員を選ぶ（Ctrl・Shift を押しながらクリックでも複数選べる）
            lvFriends.KeyDown += (s, e) => { if (e.Control && e.KeyCode == Keys.A) { foreach (ListViewItem it in lvFriends.Items) it.Selected = true; e.SuppressKeyPress = true; } };
            btnAdd.SetBounds(12, 184, 160, 36);
            btnAdd.Click += (s, e) => AddFriend();
            // 選んだ友達の管理（名前・リンクと QR・上限・出口・デバイス・削除）。何人か選んでも開ける。ダブルクリックでも開く
            btnManage.SetBounds(180, 184, 160, 36);
            btnManage.Click += (s, e) => OpenManage();
            btnQr.SetBounds(144, 184, 127, 36);
            btnExit.SetBounds(276, 184, 127, 36);
            btnExit.Click += (s, e) => ExitMenu().Show(btnExit, new Point(0, btnExit.Height));
            btnQr.Click += (s, e) => ShowFriend();
            btnRemove.SetBounds(634, 184, 128, 36);
            btnRemove.Click += (s, e) => RemoveFriend();
            // 友達全員に効く設定：1 人あたりの容量・家から出すサイトとアプリ（並べる場所は LayoutMain で文の長さに合わせる）
            lnkDefCap.AutoSize = true;
            lnkHome.AutoSize = true;
            lnkHome.LinkClicked += (s, e) => EditHomeLists();
            lnkCap.LinkClicked += (s, e) => ChangeCap();
            // 手で上限を決めていない友達の、1 人あたりの容量（決めなければ枠を人数で割る）
            lnkDefCap.LinkClicked += (s, e) => ChangeDefaultCap();

            lblCap.SetBounds(12, 228, 752, 88);   // 枠を超えたときの警告も入るように 5 行分
            lblCap.ForeColor = Color.DimGray;
            lblCap.UseCompatibleTextRendering = true;
            grpFriends.Controls.AddRange(new Control[] { lvFriends, btnAdd, btnManage, lblCap });

            // 下
            chkAuto.SetBounds(20, 646, 236, 28);
            // フォルダを移した・名前を変えたときも自動で起動するよう、登録してある場所を今の場所に書き直す
            // （Riftgate.exe として動いているときだけ。ほかのプログラムから読み込まれたときに、その場所を登録しないように）
            if (AutoStart && System.Reflection.Assembly.GetEntryAssembly() == typeof(MainForm).Assembly) { try { AutoStart = true; } catch { } }
            chkAuto.Checked = AutoStart;
            chkAuto.CheckedChanged += (s, e) => AutoStart = chkAuto.Checked;
            btnTest.SetBounds(360, 642, 110, 34);
            btnTest.Click += (s, e) => RunTest(true);
            // 画面の明るさ（左クリック：明るい ↔ 暗い、右クリック：Windows に合わせる）
            btnTheme = Theme.ToggleButton(L.T, m => { S.ThemeMode = m; S.Save(); });
            Controls.Add(btnTheme);
            btnLog.Click += (s, e) => Open(Paths.LogFile);
            // アップデート：GitHub の Releases で新しい版を確かめる（新しい版があれば太字）
            btnUpdate.Click += (s, e) => CheckUpdate(true);
            Controls.AddRange(new Control[] { chkAuto, btnUpdate, btnTest, btnLog });
        }

        // 画面の文と字体を、今の言語で入れる（言語を変えたときも、起動し直さずにここで全部入れ直す）
        void ApplyTexts()
        {
            Font = UiFont;
            lblStatus.Font = new Font(L.FontName, 15f, FontStyle.Bold);
            btnSupport.Text = L.T("♥ 開発者を支援");
            grpServer.Text = L.T("サーバー（VPS）");
            lblKeyHelp.Text = L.T("Vultr（VPS の会社）でアカウントを作り、API キーを作って下に貼り付けてください。");
            lnkVultr.Text = L.T("Vultr の API キーの画面を開く");
            btnSaveKey.Text = L.T("保存");
            btnCreate.Text = L.T("サーバーを作る");
            btnCreate.Font = new Font(L.FontName, 11f, FontStyle.Bold);
            btnRotate.Text = L.T("IP を変える");
            btnDelete.Text = L.T("サーバーを消す");
            lnkChangeKey.Text = L.T("API キーを変える");
            lnkManual2.Text = L.T("自分で用意したサーバーを使う");
            lnkPlan.Text = L.T("月の通信量の枠を変える");
            grpFriends.Text = L.T("利用者");
            btnAdd.Text = L.T("利用者を追加");
            btnExit.Text = L.T("出口を変える");
            btnQr.Text = L.T("QR コード");
            btnRemove.Text = L.T("削除");
            lnkHome.Text = L.T("家から出すサイトとアプリ…");
            lnkCap.Text = L.T("選んだ利用者の上限を変える");
            lnkDefCap.Text = L.T("1 人あたりの容量を変える…");
            lblCap.Font = new Font(L.FontName, 9f);
            chkAuto.Text = L.T("Windows と一緒に起動");
            btnTest.Text = L.T("接続テスト");
            btnLog.Text = L.T("ログ");
            btnUpdate.Text = L.T("アップデート");
            btnManage.Text = L.T("管理…");
            btnSrvMenu.Text = L.T("サーバーの管理") + " ▾";
            btnUpdate.Font = new Font(L.FontName, 10f, newer != null ? FontStyle.Bold : FontStyle.Regular);
            string[] cols = { "名前", "状態", "国", "今の速さ", "出口", "今日", "今月 / 上限" };
            for (int i = 0; i < cols.Length && i < lvFriends.Columns.Count; i++) lvFriends.Columns[i].Text = L.T(cols[i]);
            // 友達を右クリックしたときのメニュー
            var menu = new ContextMenuStrip();
            var miManage = menu.Items.Add(L.T("管理…"), null, (s, e) => OpenManage());
            menu.Items.Add(new ToolStripSeparator());
            var miQr = menu.Items.Add(L.T("QR コード"), null, (s, e) => ShowFriend());
            menu.Items.Add(L.T("上限を変える…"), null, (s, e) => ChangeCap());
            var miRename = menu.Items.Add(L.T("名前を変える…"), null, (s, e) => RenameFriend());
            var miDevices = menu.Items.Add("", null, (s, e) => ManageDevices());
            menu.Items.Add(L.T("削除"), null, (s, e) => RemoveFriend());
            menu.Opening += (s, e) =>
            {
                if (SelIndex < 0 || busy || polling) { e.Cancel = true; return; }
                // QR コードと名前は 1 人ずつ
                miQr.Enabled = SelCount == 1 && S.Current != null;
                miManage.Enabled = SelCount >= 1;
                miRename.Enabled = SelCount == 1;
                // デバイス（登録した数 / 使える数）。1 人ずつ
                miDevices.Enabled = SelCount == 1;
                var f0 = SelIndex >= 0 && SelIndex < S.Friends.Count ? S.Friends[SelIndex] : null;
                int mx = f0 == null ? Settings.DefaultMaxDevices : Settings.MaxDevicesOf(f0);
                miDevices.Text = f0 == null ? L.T("デバイス…") : mx == 0 ? L.T("デバイス（制限なし）…") : L.F("デバイス（{0} / {1} 台）…", Settings.DevicesOf(f0).Count(), mx);
            };
            var oldMenu = lvFriends.ContextMenuStrip; lvFriends.ContextMenuStrip = menu; oldMenu?.Dispose();
            // 右下のアイコンのメニュー
            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add(L.T("開く"), null, (s, e) => ShowFromTray());
            trayMenu.Items.Add(L.T("終了"), null, (s, e) => ExitApp());
            var oldTray = tray.ContextMenuStrip; tray.ContextMenuStrip = trayMenu; oldTray?.Dispose();
        }

        ContextMenuStrip SupportMenu()
        {
            var support = new ContextMenuStrip { Font = UiFont };
            support.Items.Add(L.T("Ko-fi（クレジットカード・PayPal）"), null, (s, e) => OpenUrl(SupportKofi));
            support.Items.Add(L.T("爱发电（支付宝・微信支付）"), null, (s, e) => OpenUrl(SupportAfdian));
            support.Closed += (s, e) => BeginInvoke((Action)support.Dispose);
            return support;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (startMinimized) BeginInvoke((Action)Hide); // 自動起動のときは最初からトレイに
            if (S.Current != null)
            {
                relay.UpdateHome();
                RunTest(false);
            }
            if (S.Retiring.Count > 0)
                Task.Run(() => { try { relay.DeleteRetiring(); } catch { } });
            CheckUpdate(false);   // 起動したら、裏で新しい版を確かめておく（あればボタンを太字に）
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // × は「隠す」。サーバーがあるときは右下のアイコンで動き続ける
            if (!exiting && e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing)
            {
                if (S.Current != null || busy)
                {
                    e.Cancel = true;
                    Hide();
                    if (!trayHintShown)
                    {
                        trayHintShown = true;
                        tray.ShowBalloonTip(5000, "Riftgate", L.T("右下のアイコンで動き続けています。終了するときはアイコンを右クリック →「終了」。"), ToolTipIcon.Info);
                    }
                    return;
                }
            }
            tray.Visible = false;
            tray.Dispose();
            relay.Dispose();
            base.OnFormClosing(e);
        }

        // ---------- 表示 ----------

        void RefreshUi()
        {
            btnSupport.ForeColor = Theme.Heart;   // 明るさを切り替えたあとも、ピンクのままにする
            bool hasKey = S.HasApiKey && !S.RecoveryPending;
            bool manual = S.Current != null && S.Current.Manual;
            lblKeyHelp.Text = S.RecoveryPending
                ? L.T("設定を復元します。\nVultr の API キーを下に貼り付けて「保存」を押してください。")
                : L.T("Vultr（VPS の会社）でアカウントを作り、\nAPI キーを作って下に貼り付けてください。");
            lnkManual.Text = S.RecoveryPending ? L.T("自分で用意したサーバーから戻す") : L.T("Vultr を使わず、自分で用意したサーバー（Oracle の無料枠など）を使う");
            bool showSrv = !S.RecoveryPending && (hasKey || manual);
            pnlKey.Visible = !showSrv;
            pnlSrv.Visible = showSrv;
            btnCreate.Visible = cboPlace.Visible = S.Current == null;
            lnkManual2.Visible = S.Current == null;
            lnkPlan.Visible = false;   // サーバーの管理のメニューへ
            lnkChangeKey.Visible = hasKey && S.Current == null;   // サーバーがあるときは、サーバーの管理のメニューへ
            btnSrvMenu.Visible = S.Current != null;
            if (hasKey && S.Current == null) LoadPlaces();
            btnDelete.Visible = false;   // サーバーの管理のメニューへ
            btnRotate.Visible = S.Current != null && !manual;   // 自分で用意したサーバーは、アプリでは IP を変えられない
            btnDelete.Text = manual ? L.T("サーバーを外す") : L.T("サーバーを消す");
            btnDelete.Left = manual ? 0 : 158;

            // IP はふだん伏せる（画面のスクリーンショットを送ったときに、サーバーの IP が写らないように）
            string ipText = S.Current == null ? "" : showIp ? S.Current.Ip : L.T("非表示");   // 短くする（長いと折り返して、下の行が欄からはみ出す）
            lnkShowIp.Visible = S.Current != null;
            lnkShowIp.Text = showIp ? L.T("IP を隠す") : L.T("IP を表示");
            if (manual)
                lblSrv.Text = L.F("自分で用意したサーバー　IP：{0}（{1}）\n月の通信量の枠：{2} / {3} GB", ipText, S.Current.SshUser ?? "root", UsedGb(S.Friends.Sum(f => f.UsedBytes)), S.PlanBandwidthGb);
            else if (S.Current == null)
                lblSrv.Text = L.T("まだサーバーがありません。場所を選んで「サーバーを作る」を押してください。\n利用者とこの PC の両方に近い場所がおすすめです。");
            else
                lblSrv.Text = L.F("場所：{0}　IP：{1}\n作った日時：{2}　月の通信量の枠：{3} / {4} GB", S.Current.RegionName ?? S.Current.Region ?? "－", ipText, S.Current.CreatedAt, UsedGb(S.Friends.Sum(f => f.UsedBytes)), S.PlanBandwidthGb);

            var sel = lvFriends.SelectedIndices.Cast<int>().ToList();
            lvFriends.BeginUpdate();
            lvFriends.Items.Clear();
            foreach (var f in S.Friends)
            {
                var state = FriendState(f, out var color);
                // 手で決めた上限には「*」を付ける
                // 「1400 / 675 GB」の形（どちらも GB のときは単位を 1 つにして、列の幅に収める）
                var it = new ListViewItem(new[] { f.Name, state, CountryText(f), SpeedText(f), ExitText(f), FmtSize(f.TodayBytes), UsedGb(f.UsedBytes) + " / " + Gb(S.CapBytes(f)) + " GB" + (f.CapGb.HasValue ? "*" : "") });
                it.UseItemStyleForSubItems = false;
                it.SubItems[1].ForeColor = Theme.Fix(color);
                lvFriends.Items.Add(it);
            }
            sel = sel.Where(x => x < lvFriends.Items.Count).ToList();
            if (sel.Count > 0) foreach (var x in sel) lvFriends.Items[x].Selected = true;
            else if (lvFriends.Items.Count > 0) lvFriends.Items[0].Selected = true;
            lvFriends.EndUpdate();
            int autoCount = S.Friends.Count(f => !f.CapGb.HasValue);
            bool anyFixed = autoCount < S.Friends.Count;
            string capRule = S.Friends.Count == 0 ? "" :
                S.DefaultCapGb is int dcap
                    ? (anyFixed ? L.T("「*」は個別に設定した上限です。") : "") + L.F("ほかの人は 1 人 {0} GB まで（決めた容量）。", dcap)
                    : !anyFixed
                        ? L.F("1 人あたり今月 {0} GB まで（{1} GB × 0.95 ÷ {2} 人）。", Gb(S.AutoCapBytes()), S.PlanBandwidthGb, S.Friends.Count)
                        : L.F("「*」は個別に設定した上限です。残りの {0} GB は、上限を個別に設定していない {1} 人で均等に分けます。", Gb(Math.Max(0, S.PoolBytes() - S.FixedBytes())), autoCount);
            // 上限の合計が枠を超えているときは、赤で出して、どうすればよいかも書く
            string over = S.Friends.Count > 0 && S.OverPool
                ? L.F("上限の合計 {0} GB が、枠の 95%（{1} GB）を超えています。", Gb(S.PlannedBytes()), Gb(S.PoolBytes())) +
                  (S.Current != null && S.Current.Manual ? L.T("月の通信量の枠を増やすか、容量を減らしてください。") : L.T("容量を減らしてください。"))
                : "";
            lblCap.Text = S.Friends.Count == 0 ? L.T("「利用者を追加」で、利用者に渡す QR コードを作れます。") :
                capRule + over + L.F("上限を超えると、PC がオフでも利用者の接続が自動で停止されます。使用量は毎月 1 日 {0} にリセットされます。", new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToLocalTime().ToString("H:mm")) +
                (S.UsageEstimated ? L.T("（今月の数字は、復元したときの推定を含みます）") : "");
            lblCap.ForeColor = Theme.Fix(over.Length > 0 ? Color.Firebrick : Color.DimGray);

            if (!busy)
            {
                if (S.RecoveryPending) SetStatus(L.T("● 設定の復元が必要です"), Color.DarkOrange, L.T("下の欄に Vultr の API キーを貼ると、サーバーの控えから戻します。"));
                else if (!hasKey && S.Current == null) SetStatus(L.T("● はじめに設定してください"), Color.DimGray, "");
                else if (S.Current == null) SetStatus(L.T("● サーバーがありません"), Color.DimGray, "");
                else if (lastTest == "ok") SetStatus(L.T("● 動いています"), Color.SeaGreen, L.T("利用者がつなげる状態です。× で閉じても右下で動き続けます。"));
                else if (lastTest == "ng") SetStatus(L.T("● つながりません"), Color.Firebrick, L.T("サーバー経由でインターネットに接続できませんでした。「接続テスト」を再実行するか、ログを確認してください。"));
                else SetStatus(L.T("● 確認中…"), Color.DimGray, "");
            }
            LayoutMain();
            RefreshButtons();
            if (manage != null && !manage.IsDisposed)
            {
                if (manageFriends.All(S.Friends.Contains)) manage.UpdateView(); else manage.Close();   // 削除した友達の画面は閉じる
            }
        }

        // サーバーの欄の高さに合わせて、友達の欄と下のボタンを並べ直す（サーバーがあるときは、サーバーの欄を小さくする）
        void LayoutMain()
        {
            // サーバーの欄：サーバーがあるときは小さく（要約・IP を表示・IP を変える・サーバーの管理）
            bool compact = pnlSrv.Visible && S.Current != null;
            grpServer.Height = compact ? 120 : 160;
            pnlSrv.Height = compact ? 90 : 128;
            if (compact)
            {
                // 文（2 行）の下の段：左に「IP を表示」、右に「IP を変える」（Vultr）と「サーバーの管理」
                btnSrvMenu.SetBounds(586, 52, 168, 34);
                btnRotate.SetBounds(410, 52, 168, 34);
            }
            grpFriends.Top = grpServer.Bottom + 10;
            // 友達の欄は、下の説明（上限の決まり・枠を超えたときの警告）の長さに合わせる
            lblCap.Height = Math.Max(22, lblCap.GetPreferredSize(new Size(lblCap.Width, 0)).Height);
            // 一覧は人数に合わせて伸ばす（rest：窓の中の、一覧のほかの高さ。下の並べ方と合わせること）
            int rest = grpFriends.Top + lvFriends.Top + 8 + btnAdd.Height + 8 + lblCap.Height + 12 + 12 + 34 + 14;
            FitFriendList(WorkArea().Height - (Height - ClientSize.Height) - rest);
            btnAdd.Top = btnManage.Top = lvFriends.Bottom + 8;
            lblCap.Top = btnAdd.Bottom + 8;
            grpFriends.Height = lblCap.Bottom + 12;
            // 下の段：Windows と一緒に起動・アップデート・接続テスト・ログ・明るさ（どれも 1 回押すだけなので、そのまま出す）
            int y = grpFriends.Bottom + 12;
            // ボタンは文字の長さに合わせて、右から並べる（どの言語でも切れないように）
            int W(Button bt, int min) => Math.Max(min, TextRenderer.MeasureText(bt.Text, bt.Font).Width + 20);
            int x = 790;
            btnTheme.SetBounds(x -= 34, y, 34, 34);
            int wl = W(btnLog, 48); btnLog.SetBounds(x -= wl + 4, y, wl, 34);
            int wt = W(btnTest, 72); btnTest.SetBounds(x -= wt + 6, y, wt, 34);
            int wu = W(btnUpdate, 72); btnUpdate.SetBounds(x -= wu + 6, y, wu, 34);
            chkAuto.SetBounds(20, y + 3, Math.Max(120, x - 26), 28);
            var size = new Size(806, y + 34 + 14);
            if (ClientSize != size) { ClientSize = size; keepOnScreen = true; }
            KeepOnScreen();
        }

        const int MinListHeight = 150, MaxRows = 12;   // 一覧の高さ：少ないときは今までと同じ、多いときは 12 人分まで（それより多ければスクロール）
        bool keepOnScreen;   // 窓の高さを変えたあと、まだ画面に収まる位置に直していない

        Rectangle WorkArea() => Screen.FromRectangle(WindowState == FormWindowState.Normal ? Bounds : RestoreBounds).WorkingArea;

        // 一覧の高さを人数に合わせる（max：画面に収まる高さ）。行の高さは文字の大きさで変わるので、実際の行を測る（測れるのは画面ができてから）
        void FitFriendList(int max)
        {
            int n = lvFriends.Items.Count, h = MinListHeight;
            if (n > 0 && lvFriends.IsHandleCreated)
            {
                int head = lvFriends.GetItemRect(lvFriends.TopItem?.Index ?? 0).Top;   // 一番上に見えている行の上の端 = 見出しの高さ
                h = head + lvFriends.GetItemRect(0).Height * Math.Min(n, MaxRows) + SystemInformation.Border3DSize.Height * 2 + 2;
            }
            h = Math.Max(MinListHeight, Math.Min(h, max));
            if (lvFriends.Height != h) lvFriends.Height = h;
            // 最後の列を一覧の右端まで広げる（見出しの右に、列の無い黒い所が残らないように。縦のスクロールバーが出たらその分狭める）
            int others = 0;
            for (int c = 0; c < lvFriends.Columns.Count - 1; c++) others += lvFriends.Columns[c].Width;
            var lastCol = lvFriends.Columns[lvFriends.Columns.Count - 1];
            int fill = lvFriends.ClientSize.Width - others;
            if (fill >= 60 && lastCol.Width != fill) lastCol.Width = fill;
        }

        // 伸ばした窓の下の端が画面からはみ出したら、上へずらす（隠しているとき・最小化しているときは、次に開いたときに直す）
        void KeepOnScreen()
        {
            if (!keepOnScreen || !Visible || WindowState != FormWindowState.Normal) return;
            keepOnScreen = false;
            var wa = WorkArea();
            if (Bottom > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            LayoutMain();        // ここで初めて行の高さを測れる
            CenterToScreen();    // 伸びた分も入れて真ん中に
        }

        // 隠している間に並べ直すと、サーバーの欄の高さを取り違える（中の部品が「見えない」と答えるため）。開いたときに並べ直す
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible && IsHandleCreated) LayoutMain(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); if (keepOnScreen && IsHandleCreated) BeginInvoke((Action)KeepOnScreen); }   // 最小化から戻る途中は、まだ位置が決まっていない

        List<Friend> manageFriends = new List<Friend>();

        // 選んだ友達の管理の画面を開く（1 人でも、何人かでも）
        void OpenManage()
        {
            var fs = SelFriends();
            if (fs.Count == 0) return;
            manageFriends = fs;
            var a = new FriendManageForm.Actions
            {
                Rename = RenameFriend, ShowQr = ShowFriend, ChangeCap = ChangeCap, Devices = ManageDevices, MaxDevicesMany = SetMaxDevicesMany, Remove = RemoveFriend,
                ExitMenu = c => ExitMenu().Show(c, new Point(0, c.Height)),
                HomeMenu = c => HomeAllowMenu(fs).Show(c, new Point(0, c.Height)),
                RegionMenu = c => FriendRegionMenu(fs).Show(c, new Point(0, c.Height)),
                MoreMenu = c => MoreAllowMenu(fs).Show(c, new Point(0, c.Height)),
                HomeText = HomeAllowText, RegionText = FriendRegionText, MoreText = MoreAllowText,
                Usage = f => FmtSize(f.UsedBytes) + " / " + Gb(S.CapBytes(f)) + " GB" + (f.CapGb.HasValue ? "*" : ""),
                Exit = ExitText,
                Names = Names,
                CanAct = () => !busy && !polling,
                HasServer = () => S.Current != null,
            };
            using (manage = new FriendManageForm(fs, a)) manage.ShowDialog(this);
            manage = null;
            RefreshUi();
        }

        // 選んだ何人かの、1 つのリンクで使えるデバイスの数をまとめて変える（登録したデバイスが新しい数より多い友達がいれば、先に外してもらう）
        void SetMaxDevicesMany()
        {
            var fs = SelFriends();
            if (fs.Count == 0 || polling || busy) return;
            int first = Settings.MaxDevicesOf(fs[0]);
            var t = InputForm.Ask(this, L.T("デバイスの数を変える"),
                L.F("選んだ {0} 人（{1}）が、1 つのリンクで使えるデバイスの数（0 = 制限なし、10 まで）：", fs.Count, Names(fs)),
                fs.All(x => Settings.MaxDevicesOf(x) == first) ? first.ToString() : "");
            if (t == null) return;
            if (!int.TryParse(t.Trim(), out var mx) || mx < 0 || mx > 10)
            {
                MessageBox.Show(this, L.T("0 〜 10 の数字で入れてください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var over = fs.FirstOrDefault(x => mx > 0 && Settings.DevicesOf(x).Count() > mx);
            if (over != null)
            {
                MessageBox.Show(this, L.F("「{0}」は登録したデバイスが {1} 台あります。先に「デバイス…」で外してから減らしてください。", over.Name, Settings.DevicesOf(over).Count()), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (polling || busy || fs.Any(x => !S.Friends.Contains(x)) || fs.All(x => Settings.MaxDevicesOf(x) == mx)) return;
            foreach (var x in fs)
            {
                x.MaxDevices = mx == Settings.DefaultMaxDevices ? (int?)null : mx;
                Log.Write(L.F("「{0}」のデバイスの数を {1} にしました", x.Name, mx == 0 ? L.T("制限なし") : mx.ToString()));
            }
            S.Save();
            RefreshUi();
            if (S.Current != null) Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p));
        }

        // サーバーの管理：サーバー全体の決まりと、たまにしか使わないもの
        // （通信量の枠と 1 人あたりの容量・友達がいる国・家から出すサイトとアプリ・API キー・サーバーを消す／外す）
        ContextMenuStrip ServerMenu()
        {
            var m = new ContextMenuStrip { Font = UiFont };
            bool manual = S.Current != null && S.Current.Manual;
            bool idle = !busy && !polling;
            // 通信量：サーバーの枠と、それを友達で分ける 1 人あたりの容量
            if (manual) m.Items.Add(L.T("月の通信量の枠を変える"), null, (s, e) => ChangePlan()).Enabled = idle;
            m.Items.Add(L.T("1 人あたりの容量を変える…"), null, (s, e) => ChangeDefaultCap()).Enabled = idle && S.Friends.Count > 0;
            m.Items.Add(new ToolStripSeparator());
            // 中継の決まり
            var region = new ToolStripMenuItem(L.F("利用者がいる国：{0}", RegionName(S.RegionCode))) { Enabled = idle };
            foreach (var it in PlaceItems(S.RegionCode, code => SetRegion(code), L.T("利用者がいる国（全員）")))
                region.DropDownItems.Add(it);
            region.DropDownItems.Add(new ToolStripSeparator());
            region.DropDownItems.Add(L.T("人ごとの設定は、利用者の「管理…」で変えられます")).Enabled = false;
            m.Items.Add(region);
            var homeOk = new ToolStripMenuItem(L.T("利用者が管理者の家の回線を選べるようにする")) { Checked = !S.HomeForbidden, Enabled = idle };
            homeOk.Click += (s, e) => SetHomeAllowedAll(S.HomeForbidden);
            m.Items.Add(homeOk);
            var moreOk = new ToolStripMenuItem(L.T("利用者による台数の引き上げ申請を許可する")) { Checked = S.MoreAllowedAll, Enabled = idle };
            moreOk.Click += (s, e) => SetMoreAllowedAll(!S.MoreAllowedAll);
            m.Items.Add(moreOk);
            m.Items.Add(L.T("家から出すサイトとアプリ…"), null, (s, e) => EditHomeLists()).Enabled = idle;
            m.Items.Add(new ToolStripSeparator());
            if (S.HasApiKey)
            {
                m.Items.Add(L.T("API キーを変える"), null, (s, e) => ChangeKey()).Enabled = idle;
                m.Items.Add(new ToolStripSeparator());
            }
            var del = m.Items.Add(manual ? L.T("サーバーを外す") : L.T("サーバーを消す"), null, (s, e) => DeleteServer());
            del.Enabled = idle;
            del.ForeColor = Theme.Fix(Color.Firebrick);
            m.Closed += (s, e) => BeginInvoke((Action)m.Dispose);
            return m;
        }

        void RefreshButtons()
        {
            bool idle = !busy && !polling;
            foreach (var b in new Control[] { btnSaveKey, btnCreate, btnRotate, btnDelete, btnAdd, btnRemove, btnTest, lnkChangeKey, lnkPlan, cboPlace })
                b.Enabled = idle;
            btnQr.Enabled = idle && SelCount == 1 && S.Current != null;   // QR コードと出口は 1 人ずつ
            btnRemove.Enabled = idle && SelIndex >= 0;
            btnExit.Enabled = idle && SelCount == 1 && S.Current != null;
            lnkCap.Enabled = idle && SelIndex >= 0;
            lnkCap.Visible = S.Friends.Count > 0;
            lnkDefCap.Enabled = idle;
            lnkDefCap.Visible = S.Friends.Count > 0;
            btnTest.Enabled = idle && S.Current != null;
            btnManage.Enabled = SelCount >= 1;
            btnSrvMenu.Enabled = true;
        }

        void SetStatus(string title, Color c, string detail)
        {
            lblStatus.Text = title;
            // 長い状態の文（英語など）は、欄に収まるまで字を小さくする（切れないように）
            for (float size = 15f; ; size -= 1f)
            {
                lblStatus.Font = new Font(L.FontName, size, FontStyle.Bold);
                if (size <= 10f || TextRenderer.MeasureText(title, lblStatus.Font).Width <= lblStatus.Width) break;
            }
            lblStatus.ForeColor = Theme.Fix(c);
            lblDetail.Text = detail;
            var tip = "Riftgate - " + title.TrimStart('●', ' ');
            // 画面を開かなくても、カーソルを合わせれば今月の合計が分かるように。全部で 63 文字までなので、長ければ状態の文のほうを切る
            var use = S.Current == null ? "" : "\n" + L.F("今月：{0} / {1} GB", UsedGb(S.Friends.Sum(f => f.UsedBytes)), S.PlanBandwidthGb);
            tray.Text = (tip.Length > 63 - use.Length ? tip.Substring(0, 63 - use.Length) : tip) + use;
        }

        int SelIndex => lvFriends.SelectedIndices.Count > 0 ? lvFriends.SelectedIndices[0] : -1;
        int SelCount => lvFriends.SelectedIndices.Count;
        // 選んでいる友達（一覧の順）
        List<Friend> SelFriends() => lvFriends.SelectedIndices.Cast<int>().Where(i => i < S.Friends.Count).Select(i => S.Friends[i]).ToList();
        static string Names(List<Friend> fs) => fs.Count == 1 ? fs[0].Name : string.Join(L.T("、"), fs.Take(5).Select(f => f.Name)) + (fs.Count > 5 ? L.F(" ほか {0} 人", fs.Count - 5) : "");

        string FriendState(Friend f, out Color color)
        {
            color = Color.DimGray;
            if (S.IsOver(f)) { color = Color.Firebrick; return L.T("上限で停止"); }
            if (S.Current == null) return "－";
            if (DateTime.TryParse(f.LastActive, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t))
            {
                var ago = DateTime.Now - t;
                if (ago.TotalMinutes <= PollMinutes * 2 + 1) { color = Color.SeaGreen; return L.T("● 使用中"); }
                if (t.Date == DateTime.Today) return L.F("{0} 使用", t.ToString("HH:mm"));
                if (ago.TotalDays < 7) return L.F("{0} 使用", t.ToString("M/d"));
            }
            return "－";
        }

        // ---------- タスクトレイ ----------

        void BuildTray()
        {
            tray.Icon = Icon ?? SystemIcons.Application;
            tray.Text = "Riftgate";
            tray.DoubleClick += (s, e) => ShowFromTray();
            tray.Visible = true;
        }

        void ShowFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void ExitApp()
        {
            if (busy)
            {
                ShowFromTray();
                MessageBox.Show(this, L.T("作業中です。終わるまで待ってください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (S.Current != null)
            {
                ShowFromTray();
                if (MessageBox.Show(this, L.T("終了しても、利用者は VPS 経由でそのまま使えます（サーバーは残るので、料金はかかり続けます）。\n") +
                        L.T("ただし終了中は、「ゲームの動画を家から出す」の利用者は、ゲームの中の動画が見られなくなります（ほかはそのまま使えます）。\n\n終了しますか？"), Text,
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            exiting = true;
            Close();
        }

        // ---------- 作業（バックグラウンドで実行） ----------

        void Work(string title, Action<Action<string>, CancellationToken> job, Action done = null)
        {
            busy = true;
            SetStatus("● " + title, Color.DarkOrange, "");
            RefreshUi();
            Action<string> progress = m => BeginInvoke((Action)(() => lblDetail.Text = m));
            Task.Run(() =>
            {
                Exception err = null;
                try { job(progress, CancellationToken.None); }
                catch (Exception ex) { err = ex; Log.Write(L.T("エラー: ") + ex); }
                BeginInvoke((Action)(() =>
                {
                    busy = false;
                    RefreshUi();
                    if (err != null)
                        MessageBox.Show(this, err.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    done?.Invoke();
                }));
            });
        }

        void SaveKey()
        {
            var key = txtKey.Text.Trim();
            if (key.Length == 0) return;
            string recovered = null;
            Work(S.RecoveryPending ? L.T("復元しています") : L.T("API キーを確認しています"), (p, ct) =>
            {
                new Vultr(key).CheckKey();
                S.ApiKey = key;
                S.Save();
                if (S.RecoveryPending) recovered = relay.Recover(p);
            }, () =>
            {
                txtKey.Text = "";
                if (recovered != null)
                {
                    lastTest = null;
                    RefreshUi();
                    MessageBox.Show(this, recovered, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    RunTest(false);
                }
            });
        }

        // サーバーを作れる場所の一覧を Vultr から読む（この PC の国に近い順）
        void LoadPlaces()
        {
            if (placesLoading || placesLoaded) return;
            placesLoading = true;
            cboPlace.Items.Clear();
            cboPlace.Items.Add(L.T("場所を読み込んでいます…"));
            cboPlace.SelectedIndex = 0;
            var key = S.ApiKey;
            Task.Run(() =>
            {
                List<Vultr.Place> list = null;
                try { list = new Vultr(key).Places(System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName); }
                catch (Exception ex) { Log.Write(L.T("場所の一覧が読めません: ") + ex.Message); }
                BeginInvoke((Action)(() =>
                {
                    placesLoading = false;
                    cboPlace.Items.Clear();
                    if (list == null || list.Count == 0) { cboPlace.Items.Add(L.T("場所が読めません（ログを確認）")); cboPlace.SelectedIndex = 0; return; }
                    placesLoaded = true;
                    foreach (var p in list) cboPlace.Items.Add(p);
                    var pick = list.FindIndex(p => p.Id == S.Region);
                    cboPlace.SelectedIndex = pick >= 0 ? pick : 0;
                }));
            });
        }

        void CreateServer()
        {
            var place = cboPlace.SelectedItem as Vultr.Place;
            if (place == null) { MessageBox.Show(this, L.T("サーバーを作る場所を選んでください。"), Text); return; }
            if (MessageBox.Show(this,
                L.F("{0} に VPS を 1 台作ります。\n料金は Vultr から請求されます（月 {1} ドルほど。使った時間の分だけ）。\n\n作りますか？", place.Name, place.MonthlyCost.ToString("0.##")),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Work(L.T("サーバーを作っています（5 分ほど）"), (p, ct) => relay.CreateOrRotate(p, ct), AfterServerChange);
        }

        // 今のキーをこの PC から消して、キーを入れる欄に戻す（キーを控えていないと Vultr で作り直すことになるので、先に確かめる）
        void ChangeKey()
        {
            if (busy) return;
            if (MessageBox.Show(this,
                L.T("今の API キーをこの PC から消して、新しいキーを入れる画面に戻ります。\nサーバーは消えずに動き続けます（料金もかかり続けます）。\n今のキーを控えていなければ、Vultr の画面で新しいキーを作って貼り付けてください。\n\n続けますか？"),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            S.ApiKey = null; S.Save(); RefreshUi();
        }

        void RotateServer()
        {
            if (MessageBox.Show(this,
                L.T("新しいサーバーを作って、今のサーバーを消します（5 分ほど）。\nそのときつないでいる利用者のアプリは、自動で新しいサーバーに移ります。つないでいない利用者には、もう一度 QR コードを送る必要があります。\n\nIP を変えますか？"),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Work(L.T("IP を変えています（5 分ほど）"), (p, ct) => relay.CreateOrRotate(p, ct), AfterServerChange);
        }

        void AfterServerChange()
        {
            if (S.Current != null) { lastTest = "ok"; RefreshUi(); }
            if (S.Current != null && S.Friends.Count > 0)
                MessageBox.Show(this, relay.LastHandOff
                    ? L.T("できました。つないでいた利用者のアプリは、自動で新しいサーバーに移っています。\nつないでいなかった利用者や、つながらなくなった利用者には、新しい QR コード（またはリンク）を送ってください。")
                    : L.T("できました。IP が変わったので、利用者に新しい QR コード（またはリンク）を送ってください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void UseManual()
        {
            if (busy || polling) return;
            string pub;
            try { pub = Ssh.EnsureKey(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            using (var f = new ManualServerForm(pub, false))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string ip = f.Ip, user = f.User; int gb = f.Gb;
                Work(L.T("サーバーを設定しています（5 分ほど）"), (p, ct) => relay.SetupManual(ip, user, gb, p, ct), () =>
                {
                    if (S.Current != null) { lastTest = "ok"; RefreshUi(); }
                });
            }
        }

        void RecoverManual()
        {
            if (busy || polling) return;
            using (var f = new ManualServerForm(null, true))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string ip = f.Ip, user = f.User, recovered = null;
                Work(L.T("復元しています"), (p, ct) => { recovered = relay.RecoverManual(ip, user, p); S.RecoveryPending = false; S.Save(); }, () =>
                {
                    if (recovered == null) return;
                    lastTest = null;
                    RefreshUi();
                    MessageBox.Show(this, recovered, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    RunTest(false);
                });
            }
        }

        void DeleteServer()
        {
            if (S.Current != null && S.Current.Manual)
            {
                if (MessageBox.Show(this,
                        L.T("このサーバーをアプリから外し、サーバーの中の中継を止めます。利用者はつながらなくなります。\nサーバー自体は残るので、要らなければサーバーの会社の画面で消してください。\n\n外しますか？"),
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                Work(L.T("サーバーを外しています"), (p, ct) => relay.DeleteCurrent(p), () => { lastTest = null; RefreshUi(); });
                return;
            }
            if (MessageBox.Show(this,
                L.T("サーバーを消します。利用者はつながらなくなります。\n消したサーバーは元に戻せません（料金はそこで止まります）。\n\n消しますか？"),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            Work(L.T("サーバーを消しています"), (p, ct) => relay.DeleteCurrent(p), () => { lastTest = null; RefreshUi(); });
        }

        void RunTest(bool showResult)
        {
            if (S.Current == null) return;
            var ip = S.Current.Ip;
            Work(L.T("接続を確かめています"), (p, ct) =>
            {
                lastTest = relay.SelfTest(ip, 3) ? "ok" : "ng";
            }, () =>
            {
                RefreshUi();
                PollUsage();
                if (showResult && lastTest == "ok")
                    MessageBox.Show(this, L.T("つながりました（この PC → サーバー → この PC → ネット）。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }

        void AddFriend()
        {
            string name; bool otherApp;
            using (var dlg = new AddFriendForm(n => S.Friends.Any(f => f.Name == n)))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                name = dlg.FriendName; otherApp = dlg.OtherApp;
            }
            if (name.Length == 0) return;
            if (polling || busy) { MessageBox.Show(this, L.T("いま通信量を読んでいます。数秒たってから、もう一度押してください。"), Text); return; }
            if (S.Friends.Any(f => f.Name == name)) { MessageBox.Show(this, L.T("同じ名前の利用者がいます。"), Text); return; }
            // ほかのアプリはデバイスの登録ができないので、デバイスの数は制限なし（0）
            var friend = new Friend { Name = name, Uuid = Guid.NewGuid().ToString(), VideoUuid = Guid.NewGuid().ToString(), StrictInvite = true,
                                      MaxDevices = otherApp ? 0 : (int?)null };
            S.Friends.Add(friend);
            // 1 人あたりの容量を決めているときは、1 人増えるごとに合計が増える（人数で割るときは増えない）
            if (S.DefaultCapGb.HasValue && S.OverPool && !ConfirmOver())
            {
                S.Friends.Remove(friend);
                return;
            }
            S.Save();
            RefreshUi();
            lvFriends.Items[S.Friends.Count - 1].Selected = true;
            if (S.Current == null) return;
            Work(L.T("利用者を追加しています"), (p, ct) => relay.PushFriends(p), () =>
            {
                if (lastTest != "ng") ShowFriend();
            });
        }

        // 自分で用意したサーバーの月の通信量の枠を変える（1 人あたりの上限も変わるので、サーバーにも反映する）
        void ChangePlan()
        {
            if (polling || busy || S.Current == null || !S.Current.Manual) return;
            var t = InputForm.Ask(this, L.T("月の通信量の枠"), L.T("月の通信量の枠（GB、100〜100000）："), S.PlanBandwidthGb.ToString());
            if (t == null) return;
            if (!int.TryParse(t.Trim(), out var gb) || gb < 100 || gb > 100_000)
            {
                MessageBox.Show(this, L.T("100 〜 100000 の数字で入れてください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (polling || busy || gb == S.PlanBandwidthGb) return;
            int beforePlan = S.PlanBandwidthGb;
            S.PlanBandwidthGb = gb;
            if (S.OverPool && !ConfirmOver()) { S.PlanBandwidthGb = beforePlan; return; }
            S.Save();
            Log.Write(L.F("月の通信量の枠を {0} GB にしました", gb));
            RefreshUi();
            Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p));
        }

        // 手で上限を決めていない友達の、1 人あたりの容量を決める（空欄なら、枠を人数で割る）。友達を追加したときも、この容量になる
        void ChangeDefaultCap()
        {
            if (polling || busy) return;
            var t = InputForm.Ask(this, L.T("1 人あたりの容量"),
                L.F("上限を個別に設定していない利用者の、1 人あたりの今月の通信量上限（GB）。空欄の場合は、枠（{0} GB × 0.95）を人数で均等に分けます：", S.PlanBandwidthGb),
                S.DefaultCapGb?.ToString() ?? "");
            if (t == null) return;
            int? cap = null;
            t = t.Trim();
            if (t.Length > 0)
            {
                if (!int.TryParse(t, out var gb) || gb < 1 || gb > Settings.MaxCapGb)
                {
                    MessageBox.Show(this, L.F("1 〜 {0} の数字で入れてください（空欄なら自動）。", Settings.MaxCapGb), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                cap = gb;
            }
            if (polling || busy || cap == S.DefaultCapGb) return;
            var before = S.DefaultCapGb;
            S.DefaultCapGb = cap;
            if (S.OverPool && !ConfirmOver()) { S.DefaultCapGb = before; return; }
            S.Save();
            Log.Write(L.F("1 人あたりの容量を {0} にしました", cap.HasValue ? cap + " GB" : L.T("自動（枠 ÷ 人数）")));
            RefreshUi();
            if (S.Current != null) Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p));
        }

        // 上限の合計が枠の 95% を超えるとき：どうすればよいかを出して、このまま決めるかを聞く（今の S で計算する）
        bool ConfirmOver()
        {
            var msg = L.F("上限の合計（{0} GB）が、全体の枠の 95%（{1} GB）を超えます。\n", Gb(S.PlannedBytes()), Gb(S.PoolBytes())) +
                      L.T("すべての利用者が上限まで使うと、サーバー事業者の通信量の枠を超えて、料金がかかるおそれがあります。\n") +
                      (S.Current != null && S.Current.Manual ? L.T("「月の通信量の枠を変える」で枠を増やすか、容量を減らしてください。\n\n") : L.T("容量を減らしてください。\n\n")) +
                      L.T("このまま決めますか？");
            return MessageBox.Show(this, msg, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        // 選んだ友達の今月の上限を、手で決める（空欄なら自動に戻す）。サーバーにもすぐ伝える（PC がオフでもその上限で止まる）
        // 友達の名前を変える（この PC での呼び名だけ。サーバーでは ID で見分けるので、友達のリンクや設定は変わらない）
        // 友達のデバイス：使える数を変える・登録したデバイスを外す。サーバーにもすぐ伝える
        void ManageDevices()
        {
            int i = SelIndex;
            if (i < 0 || SelCount != 1 || polling || busy) return;
            var f = S.Friends[i];
            devicesOpen = true;
            using (var dlg = new DevicesForm(f))
            {
                dlg.FormClosed += (s, e) => devicesOpen = false;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (polling || busy || i >= S.Friends.Count || S.Friends[i] != f) return;
                int before = Settings.MaxDevicesOf(f);
                bool changed = dlg.Removed.Count > 0 || dlg.MaxDevices != before;
                if (!changed) return;
                f.MaxDevices = dlg.MaxDevices == Settings.DefaultMaxDevices ? (int?)null : dlg.MaxDevices;
                foreach (var id in dlg.Removed)
                {
                    f.Devices.RemoveAll(d => d.Id == id);
                    if (!S.RemovedDevices.Contains(id)) S.RemovedDevices.Add(id);
                }
                S.Save();
                if (dlg.MaxDevices != before) Log.Write(L.F("「{0}」のデバイスの数を {1} にしました", f.Name, dlg.MaxDevices == 0 ? L.T("制限なし") : dlg.MaxDevices.ToString()));
                if (dlg.Removed.Count > 0) Log.Write(L.F("「{0}」のデバイスを {1} 台外しました", f.Name, dlg.Removed.Count));
                RefreshUi();
                if (S.Current != null) Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p));
            }
        }

        void RenameFriend()
        {
            int i = SelIndex;
            if (i < 0 || SelCount != 1 || polling || busy) return;
            var f = S.Friends[i];
            var t = InputForm.Ask(this, L.T("名前を変える"), L.F("「{0}」の新しい表示名（30 文字まで）：", f.Name), f.Name);
            if (t == null) return;
            t = t.Trim();
            if (t.Length == 0 || t == f.Name) return;
            if (t.Length > 30) { MessageBox.Show(this, L.T("30 文字までにしてください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (S.Friends.Any(x => x != f && x.Name == t)) { MessageBox.Show(this, L.T("同じ名前の利用者がいます。"), Text); return; }
            if (polling || busy || i >= S.Friends.Count || S.Friends[i] != f) return;
            var old = f.Name;
            f.Name = t;
            S.Save();   // サーバーの控えには、次の確認（2 分ごと）で入る
            Log.Write(L.F("「{0}」の名前を「{1}」に変えました", old, t));
            RefreshUi();
        }

        void ChangeCap()
        {
            var fs = SelFriends();
            if (fs.Count == 0 || polling || busy) return;
            // 全員が同じ上限なら、それを最初に入れておく
            var first = fs[0].CapGb;
            var t = InputForm.Ask(this, L.T("上限を変える"),
                fs.Count == 1 ? L.F("「{0}」の今月の上限（GB）。空欄で自動：", fs[0].Name)
                              : L.F("選んだ {0} 人（{1}）の今月の上限（1 人あたり GB）。空欄で自動：", fs.Count, Names(fs)),
                fs.All(x => x.CapGb == first) ? first?.ToString() ?? "" : "");
            if (t == null) return;
            int? cap = null;
            t = t.Trim();
            if (t.Length > 0)
            {
                if (!int.TryParse(t, out var gb) || gb < 1 || gb > Settings.MaxCapGb)
                {
                    MessageBox.Show(this, L.F("1 〜 {0} の数字で入れてください（空欄なら自動）。", Settings.MaxCapGb), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                cap = gb;
            }
            if (polling || busy || fs.Any(x => !S.Friends.Contains(x)) || fs.All(x => x.CapGb == cap)) return;
            var before = fs.ToDictionary(x => x, x => x.CapGb);
            foreach (var x in fs) x.CapGb = cap;
            // 上限の合計が枠の 95% を超えると、サーバーの会社の枠を超えるおそれがある
            if (S.OverPool && !ConfirmOver())
            {
                foreach (var kv in before) kv.Key.CapGb = kv.Value;
                return;
            }
            S.Save();
            foreach (var x in fs) Log.Write(L.F("「{0}」の上限を {1} にしました", x.Name, cap.HasValue ? cap + " GB" : L.T("自動")));
            RefreshUi();
            if (S.Current != null) Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p));
        }

        void RemoveFriend()
        {
            var fs = SelFriends();
            if (fs.Count == 0 || polling || busy) return;
            var msg = fs.Count == 1 ? L.F("利用者「{0}」を削除します。この利用者は接続できなくなります。\n\n削除しますか？", fs[0].Name)
                                    : L.F("選んだ {0} 人（{1}）を削除します。対象の利用者は接続できなくなります。\n\n削除しますか？", fs.Count, Names(fs));
            if (MessageBox.Show(this, msg, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (polling || busy) return;
            foreach (var x in fs) if (S.Friends.Remove(x)) Log.Write(L.F("「{0}」を削除しました", x.Name));
            S.Save();
            RefreshUi();
            if (S.Current != null) Work(L.T("利用者を削除しています"), (p, ct) => relay.PushFriends(p));
        }

        string ExitText(Friend f)
        {
            if (!S.IsHome(f)) return S.QueuePos(f) > 0 ? L.F("VPS・待ち{0}番", S.QueuePos(f)) : "VPS";
            var left = Settings.HomeUntilUtc(f).Value - DateTime.UtcNow;
            return left.TotalMinutes >= 90 ? L.F("動画:家 {0}時間", Math.Round(left.TotalHours)) : L.F("動画:家 {0}分", Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)));
        }

        // 出口を変えるメニュー。家から出すのは時間を決めて、過ぎたら自動で VPS に戻る
        ContextMenuStrip ExitMenu()
        {
            var m = new ContextMenuStrip();
            int i = SelIndex;
            if (i < 0 || SelCount != 1) return m;
            var f = S.Friends[i];
            foreach (var (label, min) in new[] { (L.T("ゲームの動画（yt-dlp）を家から出す：30 分"), 30), (L.T("ゲームの動画（yt-dlp）を家から出す：1 時間"), 60), (L.T("ゲームの動画（yt-dlp）を家から出す：3 時間"), 180), (L.T("ゲームの動画（yt-dlp）を家から出す：24 時間"), 1440) })
                m.Items.Add(label, null, (s, e) => SetExit(f, min));
            m.Items.Add(new ToolStripSeparator());
            var back = m.Items.Add(L.T("VPS から出す（通常）"), null, (s, e) => SetExit(f, 0));
            back.Enabled = S.IsHome(f) || f.QueuedAt != null;
            return m;
        }

        void SetExit(Friend f, int minutes)
        {
            if (minutes > 0 && MessageBox.Show(this,
                    L.F("「{0}」のゲーム（VRChat）の中の動画（YouTube）の通信だけを、{1}この PC（家の回線）から出します。\n", f.Name, minutes >= 60 ? L.F("{0} 時間", minutes / 60) : L.F("{0} 分", minutes)) +
                    L.T("ブラウザの YouTube やログイン、ゲームの通信などは、これまでどおり VPS から出ます（利用者のアカウントと家の IP を結び付けないため）。\n利用者のアプリは全局モードで、1.8 以降である必要があります。\n") +
                    L.T("時間が来ると自動で VPS に戻ります。（この PC が動いていないと、ゲームの中の動画は見られません）\n\n") +
                    (!S.IsHome(f) && S.HomeCount() >= Settings.MaxHome ? L.F("今 {0} 人が家から出しています（上限 {1} 人）。ここで選ぶと、上限を超えて追加します。\n\n", S.HomeCount(), Settings.MaxHome) : "") +
                    L.T("変えますか？"),
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            bool ok = true;
            Work(minutes > 0 ? L.T("出口を家に変えています") : L.T("出口を VPS に戻しています"), (p, ct) =>
            {
                ok = relay.SetHomeExit(f, minutes, p);
                if (!ok) relay.SetHomeExit(f, 0, p); // 家を通る道が使えなければ VPS のままにする
            }, () =>
            {
                if (!ok) MessageBox.Show(this, L.T("家の回線を通る道が使えなかったので、出口は VPS のままにしました。「接続テスト」やログを確認してください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });
        }

        void ShowFriend()
        {
            int i = SelIndex;
            if (i < 0 || SelCount != 1 || S.Current == null) return;
            var f = S.Friends[i];
            if (S.EnsureUpdateKey()) S.Save();   // リンクに更新の署名の公開鍵を入れるため
            using (var dlg = new FriendForm(f.Name, XrayConfig.ShareLink(S, f, S.Current.Ip), Settings.MaxDevicesOf(f) == 0))
                dlg.ShowDialog(this);
        }

        // 1 GB 未満も GB で出す（「947 MB / 1000 GB*」だと列に収まらないため）。少しでも使っていれば 0 にはしない
        static string UsedGb(long b) => b >= 1e9 ? Gb(b) : b <= 0 ? "0" : (b / 1e9).ToString(b < 10_000_000 ? "0.000" : "0.00");
        static string Gb(long bytes) => (bytes / 1e9).ToString(bytes < 10e9 ? "0.0" : "0");

        // 1 GB 未満は MB で出す（「0.0 GB」だと使ったのか分からないため）
        static string FmtSize(long bytes) => bytes < 1e9 ? (bytes / 1e6).ToString("0") + " MB" : Gb(bytes) + " GB";

        // 友達のデバイスが知らせた国の判定（デバイスによって違えば「両方」。まだ届いていなければ「－」）
        static string CountryText(Friend f)
        {
            // アプリが知らせた判定。まだ無いデバイスは、サーバーが送り元の IP で決めた国
            // 国の名前は、IP の国と判定が食い違わないときだけ（日本など）。食い違えば「中国」「中国以外」
            var rs = Settings.DevicesOf(f).Select(Device.PlaceName).Where(n => n != null).Distinct().ToList();
            return rs.Count == 0 ? "－" : string.Join(CountryNames.Separator, rs);
        }

        // 前回の確認からの平均の速さ（5 分より古い数字・ほとんど使っていないときは「－」）
        static string SpeedText(Friend f)
        {
            long rate = f.Rate;
            // まだ 2 回読んでいない（起動した直後など）ときは、サーバーが 1 分ごとに数えたデバイスごとの速さの合計
            if (DateTime.UtcNow - f.RateAt > TimeSpan.FromMinutes(5))
                rate = Settings.DevicesOf(f).Where(d => DateTime.TryParse(d.Seen, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
                                                        && DateTime.UtcNow - t <= TimeSpan.FromMinutes(3)).Sum(d => d.Rate);
            double bits = rate * 8.0;
            return bits >= 1e6 ? (bits / 1e6).ToString("0.0") + " Mbps" : bits >= 1e3 ? (bits / 1e3).ToString("0") + " kbps" : "－";
        }

        // 友達がいる国の設定の名前（自動・全部中継・国の名前）
        static string RegionName(string code)
        {
            code = Settings.NormRegion(code);
            return code == "none" ? L.T("全部中継") : CountryNames.IsCode(code) ? CountryNames.Name(code) : L.T("自動");
        }

        // 友達がいる国のメニューの項目：自動・（決めた国）・国を選ぶ…・全部中継。current：今の設定（null は「全体の設定に従う」）
        List<ToolStripItem> PlaceItems(string current, Action<string> set, string pickTitle)
        {
            current = current == null ? null : Settings.NormRegion(current);
            var items = new List<ToolStripItem>();
            bool idle = !busy && !polling;
            ToolStripMenuItem Item(string text, string code, Action click)
            {
                var it = new ToolStripMenuItem(text) { Checked = current == code, Enabled = idle };
                it.Click += (s, e) => click();
                items.Add(it);
                return it;
            }
            Item(L.T("自動（利用者のデバイスごとに決める。おすすめ）"), "auto", () => set("auto"));
            if (CountryNames.IsCode(current)) Item(L.F("{0}（その国のサイトは中継を通さない）", CountryNames.Name(current)), current, () => { });
            Item(L.T("国を選ぶ…（その国のサイトは中継を通さない）"), "\u0001", () =>
            {
                using (var f = new CountryPickForm(pickTitle, CountryNames.IsCode(current) ? current : null))
                    if (f.ShowDialog(this) == DialogResult.OK && f.Code != null) set(f.Code);
            });
            Item(L.T("全部中継（家の中だけ直接）"), "none", () => set("none"));
            return items;
        }

        // 友達がいる国を変える。友達のアプリは、使用量を読んだとき（つないでいる間は数分以内）に受け取って、つなぎ直す
        void SetRegion(string code)
        {
            if (busy || polling || S.RegionCode == code || !Settings.ValidRegion(code)) return;
            S.FriendRegion = code == "auto" ? null : Settings.NormRegion(code);
            S.Save();
            Log.Write(L.F("利用者がいる国を「{0}」にしました", RegionName(code)));
            RefreshUi();
            if (S.Current != null)
                Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p), () =>
                    MessageBox.Show(this, L.T("利用者のアプリは、次に使用量を読んだとき（数分以内）に受け取って、つなぎ直します。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information));
        }

        static string AllowName(bool allow) => allow ? L.T("許可する") : L.T("許可しない");

        // 友達が自分のアプリから「家から出す」を頼めるか（何人か選んだときは、同じならその文）
        string HomeAllowText(List<Friend> fs)
        {
            var t = fs.Select(f => f.HomeAllowed is bool b ? AllowName(b) : L.F("全体の設定（{0}）", AllowName(!S.HomeForbidden))).Distinct().ToList();
            return t.Count == 1 ? t[0] : L.T("人によって違う");
        }

        string FriendRegionText(List<Friend> fs)
        {
            var t = fs.Select(f => Settings.ValidRegion(f.Region) ? RegionName(f.Region) : L.F("全体の設定（{0}）", RegionName(S.RegionCode))).Distinct().ToList();
            return t.Count == 1 ? t[0] : L.T("人によって違う");
        }

        ContextMenuStrip HomeAllowMenu(List<Friend> fs)
        {
            var m = new ContextMenuStrip { Font = UiFont };
            bool idle = !busy && !polling;
            void Add(string text, bool? v)
            {
                var it = new ToolStripMenuItem(text) { Checked = fs.All(f => f.HomeAllowed == v), Enabled = idle };
                it.Click += (s, e) => SetHomeAllowed(fs, v);
                m.Items.Add(it);
            }
            Add(L.F("全体の設定に従う（{0}）", AllowName(!S.HomeForbidden)), null);
            Add(L.T("許可する"), true);
            Add(L.T("許可しない"), false);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(L.T("許可しないと、利用者のアプリで「管理者の家の回線を使う」を選べなくなります（この PC の「出口を変える」からは使えます）")).Enabled = false;
            m.Closed += (s, e) => BeginInvoke((Action)m.Dispose);
            return m;
        }

        ContextMenuStrip FriendRegionMenu(List<Friend> fs)
        {
            var m = new ContextMenuStrip { Font = UiFont };
            bool idle = !busy && !polling;
            var mine = fs.Select(f => Settings.ValidRegion(f.Region) ? Settings.NormRegion(f.Region) : null).Distinct().ToList();
            string current = mine.Count == 1 ? mine[0] : "\0";   // 人によって違うときは、どれにも印を付けない
            var follow = new ToolStripMenuItem(L.F("全体の設定に従う（{0}）", RegionName(S.RegionCode))) { Checked = mine.Count == 1 && mine[0] == null, Enabled = idle };
            follow.Click += (s, e) => SetFriendRegion(fs, null);
            m.Items.Add(follow);
            foreach (var it in PlaceItems(current, code => SetFriendRegion(fs, code), L.F("{0} がいる国", Names(fs))))
                m.Items.Add(it);
            m.Closed += (s, e) => BeginInvoke((Action)m.Dispose);
            return m;
        }

        // 選んだ友達の「家から出す」の許可を変える（null は全体の設定に従う）
        void SetHomeAllowed(List<Friend> fs, bool? v)
        {
            if (busy || polling || fs.Any(x => !S.Friends.Contains(x)) || fs.All(f => f.HomeAllowed == v)) return;
            foreach (var f in fs) f.HomeAllowed = v;
            Log.Write(L.F("{0} の「家から出す」を「{1}」にしました", Names(fs), v is bool b ? AllowName(b) : L.T("全体の設定に従う")));
            StopDisallowedHome();
        }

        // 全員共通の「友達が自分で家から出すのを許可する」
        void SetHomeAllowedAll(bool allow)
        {
            if (busy || polling || S.HomeForbidden == !allow) return;
            S.HomeForbidden = !allow;
            Log.Write(L.F("利用者が管理者の家の回線を選べるかどうかを「{0}」に設定しました（利用者ごとの設定がある場合はそちらが優先されます）", AllowName(allow)));
            StopDisallowedHome();
        }

        // ---------- 友達の「デバイスの数を増やして」のお願い ----------

        string MoreAllowText(List<Friend> fs)
        {
            var t = fs.Select(f => f.MoreAllowed is bool b ? AllowName(b) : L.F("全体の設定（{0}）", AllowName(S.MoreAllowedAll))).Distinct().ToList();
            return t.Count == 1 ? t[0] : L.T("人によって違う");
        }

        ContextMenuStrip MoreAllowMenu(List<Friend> fs)
        {
            var m = new ContextMenuStrip { Font = UiFont };
            bool idle = !busy && !polling;
            void Add(string text, bool? v)
            {
                var it = new ToolStripMenuItem(text) { Checked = fs.All(f => f.MoreAllowed == v), Enabled = idle };
                it.Click += (s, e) => SetMoreAllowed(fs, v);
                m.Items.Add(it);
            }
            Add(L.F("全体の設定に従う（{0}）", AllowName(S.MoreAllowedAll)), null);
            Add(L.T("許可する"), true);
            Add(L.T("許可しない"), false);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(L.T("許可すると、利用者のアプリに「台数の引き上げを申請」が表示されます。申請ごとに、この PC で承認または拒否できます。")).Enabled = false;
            m.Closed += (s, e) => BeginInvoke((Action)m.Dispose);
            return m;
        }

        void SetMoreAllowed(List<Friend> fs, bool? v)
        {
            if (busy || polling || fs.Any(x => !S.Friends.Contains(x)) || fs.All(f => f.MoreAllowed == v)) return;
            foreach (var f in fs) f.MoreAllowed = v;
            Log.Write(L.F("{0} の「台数の引き上げ申請」を「{1}」に設定しました", Names(fs), v is bool b ? AllowName(b) : L.T("全体の設定に従う")));
            MoreAllowChanged();
        }

        void SetMoreAllowedAll(bool allow)
        {
            if (busy || polling || S.MoreAllowedAll == allow) return;
            S.MoreAllowedAll = allow;
            Log.Write(L.F("利用者による台数の引き上げ申請を「{0}」に設定しました（利用者ごとの設定がある場合はそちらが優先されます）", AllowName(allow)));
            MoreAllowChanged();
        }

        // 許可しなくなった友達の、まだ答えていないお願いは断る。サーバーの表（友達のアプリのボタン）は次の確認で書き直す（中継は入れ直さない）
        void MoreAllowChanged()
        {
            foreach (var f in S.Friends.Where(x => !S.MoreAllowedFor(x) && x.MoreSt == "wait"))
                relay.AnswerMore(f, f.MoreN, f.MoreT, false, hold: false);   // 許可し直したら、すぐまた頼めるように
            S.Save();
            RefreshUi();
            SendLimitsSoon();
        }

        // お願いは 1 人ずつ画面で聞く。画面を閉じてトレイにいるときは知らせだけ出し、開いたときに聞く
        readonly List<Friend> moreAsk = new List<Friend>();
        bool moreAsking, limitsAgain, moreToldAtStart;
        readonly Dictionary<string, DateTime> moreToldAt = new Dictionary<string, DateTime>();   // 知らせは 1 人 10 分に 1 回まで（頼み直しが続いても増えないように）

        void OnMoreAsked(Friend f)
        {
            if (!moreAsk.Contains(f)) moreAsk.Add(f);
            if (Visible && WindowState != FormWindowState.Minimized) { AskMoreNext(); return; }
            if (moreToldAt.TryGetValue(f.Uuid, out var told) && DateTime.UtcNow - told < TimeSpan.FromMinutes(10)) return;
            moreToldAt[f.Uuid] = DateTime.UtcNow;
            tray.ShowBalloonTip(10000, "Riftgate", L.F("「{0}」から台数の引き上げ申請が届きました。アイコンをダブルクリックして回答してください。", f.Name), ToolTipIcon.Info);
        }

        void AskMoreNext()
        {
            if (moreAsking || IsDisposed || !Visible || WindowState == FormWindowState.Minimized) return;
            // ほかの画面（デバイス・友達の管理など）を開いている間は聞かない（その画面の OK で台数が元に戻らないように）。閉じて本線の画面に戻ったときに聞く
            foreach (Form o in Application.OpenForms)
                if (o != this && o.Visible && o.Modal) return;
            while (moreAsk.Count > 0)
            {
                var f = moreAsk[0];
                moreAsk.RemoveAt(0);
                if (!S.Friends.Contains(f) || f.MoreSt != "wait") continue;
                int n = f.MoreN, cur = Settings.MaxDevicesOf(f);
                long t = f.MoreT;
                bool yes = true;
                if (cur > 0 && n > cur)
                {
                    string when = "";
                    try { when = DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime.ToString("M/d HH:mm"); } catch (ArgumentOutOfRangeException) { }
                    moreAsking = true;
                    try
                    {
                        yes = MessageBox.Show(this, L.F("「{0}」から、デバイス数の上限を {1} 台から {2} 台に引き上げる申請が届きました（{3}）。", f.Name, cur, n, when) + "\n\n" +
                            L.T("台数の上限を引き上げますか？「いいえ」を選ぶと申請を拒否し、以後 1 時間は同じ利用者からの申請を自動で拒否します。"),
                            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                    }
                    finally { moreAsking = false; }
                }
                relay.AnswerMore(f, n, t, yes);
                if (f.MoreSt == "wait" && !moreAsk.Contains(f)) moreAsk.Add(f);   // 聞いている間に、もっと多い台数のお願いが来た
                S.Save();
                RefreshUi();
                SendLimitsSoon();
            }
        }

        // 返事と許可をサーバーの表に載せる（確認中・作業中なら、終わってから）
        void SendLimitsSoon()
        {
            limitsAgain = true;
            if (busy || polling || S.Current == null) return;
            limitsAgain = false;
            PollUsage();
        }

        // 許可しない友達の順番待ちと、今の「家から出す」を止めてから、サーバーに送る
        void StopDisallowedHome()
        {
            foreach (var f in S.Friends.Where(x => !S.HomeAllowedFor(x) && (S.IsHome(x) || x.QueuedAt != null)))
            {
                f.HomeUntil = null; f.QueuedAt = null; f.QueueMinutes = 0;
                Log.Write(L.F("「{0}」の「家から出す」を止めました（許可しないにしたため）", f.Name));
            }
            S.Save();
            RefreshUi();
            if (S.Current != null) Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p));
        }

        // 選んだ友達がいる国を変える（null は全体の設定に従う）。友達のアプリは、使用量を読んだときに受け取って、つなぎ直す
        void SetFriendRegion(List<Friend> fs, string code)
        {
            if (code != null && !Settings.ValidRegion(code)) return;
            code = code == null ? null : Settings.NormRegion(code);
            if (busy || polling || fs.Any(x => !S.Friends.Contains(x)) || fs.All(f => (Settings.ValidRegion(f.Region) ? Settings.NormRegion(f.Region) : null) == code)) return;
            foreach (var f in fs) f.Region = code;
            S.Save();
            Log.Write(L.F("{0} がいる国を「{1}」にしました", Names(fs), code == null ? L.F("全体の設定（{0}）", RegionName(S.RegionCode)) : RegionName(code)));
            RefreshUi();
            if (S.Current != null)
                Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p), () =>
                    MessageBox.Show(this, L.T("利用者のアプリは、次に使用量を読んだとき（数分以内）に受け取って、つなぎ直します。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information));
        }

        // 「家から出す」で家から出すサイトとアプリを決める（最初は YouTube と VRChat・yt-dlp）
        void EditHomeLists()
        {
            if (busy || polling) return;
            using (var f = new HomeListsForm(S.HomeSiteList, S.HomeAppList))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                if (busy || polling) return;
                bool isDefault = f.Sites.SequenceEqual(Settings.DefaultHomeSites) && f.Apps.SequenceEqual(Settings.DefaultHomeApps);
                if (f.Sites.SequenceEqual(S.HomeSiteList) && f.Apps.SequenceEqual(S.HomeAppList)) return;
                S.HomeSites = isDefault ? null : f.Sites;
                S.HomeApps = isDefault ? null : f.Apps;
                S.Save();
                Log.Write(L.F("家から出すサイトとアプリを変えました（サイト {0} 個・アプリ {1} 個）", S.HomeSiteList.Count, S.HomeAppList.Count));
                if (S.Current != null)
                    Work(L.T("サーバーの設定を書き換えています"), (p, ct) => relay.PushFriends(p), () =>
                        MessageBox.Show(this, L.T("利用者のアプリには、次につなぎ直したときから使われます。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information));
            }
        }

        // ---------- アップデート ----------

        bool checkingUpdate;
        void CheckUpdate(bool ask)
        {
            if (checkingUpdate) return;
            checkingUpdate = true;
            if (ask) btnUpdate.Enabled = false;
            Task.Run(() =>
            {
                AppUpdate.Release latest = null; Exception err = null;
                try { latest = AppUpdate.Latest(); } catch (Exception ex) { err = ex; Log.Write(L.T("新しい版の確認に失敗: ") + ex.Message); }
                BeginInvoke((Action)(() =>
                {
                    checkingUpdate = false;
                    btnUpdate.Enabled = true;
                    newer = latest != null && latest.Version > AppUpdate.Current ? latest : null;
                    btnUpdate.Font = new Font(L.FontName, 10f, newer != null ? FontStyle.Bold : FontStyle.Regular);
                    if (!ask) return;
                    if (err != null || latest == null)
                        MessageBox.Show(this, L.T("新しい版を確認できませんでした。インターネットにつながっているか確かめてください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else if (newer == null)
                        MessageBox.Show(this, L.F("最新版です（{0}）。", AppUpdate.Current.ToString(3)), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    else if (newer.AssetUrl == null)
                    {
                        // 確かめられる exe が付いていないリリースは、ページを開くだけにする
                        if (MessageBox.Show(this, L.F("新しい版（{0}）があります。今の版は {1} です。\nダウンロードのページを開きますか？\n\n（ダウンロードした Riftgate.exe を、今のものと置き換えてください。利用者用アプリは、新しい版を起動すると自動で利用者に配られます）", latest.Tag, AppUpdate.Current.ToString(3)),
                                            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                            OpenUrl(latest.Url);
                    }
                    else if (MessageBox.Show(this, L.F("新しい版（{0}）があります。今の版は {1} です。\n更新しますか？\n\nGitHub からダウンロードして確かめてから入れ替え、起動し直します（数十秒）。利用者はその間もそのまま使えます。利用者用アプリは、新しい版を起動すると自動で利用者に配られます。", latest.Tag, AppUpdate.Current.ToString(3)),
                                             Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        SelfUpdate(newer);
                }));
            });
        }

        // 新しい版をダウンロードして入れ替え、起動し直す。入れ替えられないとき（書き込めない場所など）は、ページを開く
        void SelfUpdate(AppUpdate.Release r)
        {
            if (busy) return;
            bool ok = false;
            Work(L.T("新しい版に更新しています"), (p, ct) => { AppUpdate.Download(r, p); ok = true; }, () =>
            {
                if (!ok) return;
                try
                {
                    AppUpdate.Swap();
                    Log.Write(L.F("{0} に更新しました。起動し直します", r.Tag));
                    Process.Start(new ProcessStartInfo(AppUpdate.ExePath, "--restarted" + (Visible ? "" : " --minimized")) { UseShellExecute = false });
                }
                catch (Exception ex)
                {
                    Log.Write(L.T("更新の入れ替えに失敗: ") + ex.Message);
                    AppUpdate.CleanUp();
                    if (MessageBox.Show(this, L.T("新しい版に入れ替えられませんでした（exe のある場所に書き込めないなど）。\nダウンロードのページを開きますか？\n\n") + ex.Message,
                            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                        OpenUrl(r.Url);
                    return;
                }
                exiting = true;
                Close();
            });
        }

        // ---------- その他 ----------

        // 言語を変える：設定に残して、画面の文をその場で入れ直す（起動し直さない）
        void ChangeLang(string lang)
        {
            if (lang == L.Lang) return;
            if (busy)
            {
                MessageBox.Show(this, L.T("作業中です。終わるまで待ってください。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                cboLang.SelectedIndex = Math.Max(0, Array.IndexOf(L.Langs, L.Lang));
                return;
            }
            L.Lang = lang;
            S.Lang = lang;
            S.Save();
            SuspendLayout();
            ApplyTexts();
            RefreshUi();
            ResumeLayout();
        }

        void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, L.T("ブラウザを開けませんでした：\n") + url + "\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        static void Open(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static bool AutoStart
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k?.GetValue("Riftgate") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("Riftgate", "\"" + Application.ExecutablePath + "\" --minimized");
                    else k.DeleteValue("Riftgate", false);
                }
            }
        }
    }

    class InputForm : Form
    {
        readonly TextBox txt = new TextBox();

        InputForm(string title, string prompt)
        {
            Text = title;
            Font = new Font(L.FontName, 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;
            Theme.Use(this);
            const int w = 400;
            var lbl = new Label { Text = prompt };
            int h = Math.Max(24, TextRenderer.MeasureText(prompt, Font, new Size(w, 0), TextFormatFlags.WordBreak).Height + 4);
            lbl.SetBounds(16, 14, w, h);
            int y = 14 + h + 4;
            txt.SetBounds(16, y, w, 28);
            txt.MaxLength = 30;
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
            ok.SetBounds(16 + w - 188, y + 42, 90, 32);
            var cancel = new Button { Text = L.T("キャンセル"), DialogResult = DialogResult.Cancel };
            cancel.SetBounds(16 + w - 90, y + 42, 90, 32);
            ClientSize = new Size(w + 32, y + 42 + 32 + 14);
            Controls.AddRange(new Control[] { lbl, txt, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
        }

        public static string Ask(IWin32Window owner, string title, string prompt, string initial = null)
        {
            using (var f = new InputForm(title, prompt))
            {
                if (initial != null) f.txt.Text = initial;
                return f.ShowDialog(owner) == DialogResult.OK ? f.txt.Text : null;
            }
        }
    }
}
