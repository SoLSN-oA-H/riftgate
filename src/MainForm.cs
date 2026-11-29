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
        readonly LinkLabel lnkVultr = new LinkLabel(), lnkChangeKey = new LinkLabel(), lnkManual = new LinkLabel(), lnkManual2 = new LinkLabel(), lnkPlan = new LinkLabel(), lnkCap = new LinkLabel(), lnkShowIp = new LinkLabel();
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
        readonly Button btnTest = new Button(), btnLog = new Button();
        readonly Button btnSupport = new Button();   // 作者への支援のリンク
        const string SupportKofi = "https://ko-fi.com/SoL5noAH";
        const string SupportAfdian = "https://afdian.com/a/SoL5noAH";

        static readonly Font UiFont = new Font("Yu Gothic UI", 10f);

        public MainForm(bool minimized)
        {
            startMinimized = minimized;
            Paths.Ensure();
            XrayBin.Ensure();
            XrayBin.KillStale();
            relay = new Relay(Settings.Load()); // 読めなければ Program 側で止める

            Text = "Riftgate " + typeof(MainForm).Assembly.GetName().Version.ToString(3) + " beta"; // まだ試験中
            Font = UiFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(580, 636);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Build();
            BuildTray();
            RefreshUi();

            timer.Tick += (s, e) => { if (!busy && S.Current != null) RunTest(false); };
            timer.Start();
            clock.Tick += (s, e) => { if (!busy && S.Friends.Any(f => f.HomeUntil != null)) RefreshUi(); };
            clock.Start();
            usageTimer.Tick += (s, e) => PollUsage();
            usageTimer.Start();
        }

        // 友達ごとの通信量を読む（上限を超えた友達はここで自動的に止まる）
        void PollUsage()
        {
            if (busy || polling || S.Current == null) return;
            polling = true;
            RefreshButtons();
            Task.Run(() =>
            {
                try { relay.PollUsage(); } catch (Exception ex) { Log.Write("通信量の確認に失敗: " + ex.Message); }
                BeginInvoke((Action)(() => { polling = false; RefreshUi(); }));
            });
        }

        void Build()
        {
            lblStatus.SetBounds(20, 16, 404, 32);
            lblStatus.Font = new Font("Yu Gothic UI", 15f, FontStyle.Bold);
            lblDetail.SetBounds(22, 50, 540, 40);
            lblDetail.ForeColor = Color.DimGray;
            lblDetail.UseCompatibleTextRendering = true; // スペースの無い日本語・中国語も折り返す
            // 右上：支援のリンク（押すとメニュー。決まったページをブラウザで開くだけ）
            btnSupport.SetBounds(432, 16, 132, 30);
            btnSupport.Text = "♥ 開発者を支援";
            var support = new ContextMenuStrip { Font = UiFont };
            support.Items.Add("Ko-fi（クレジットカード・PayPal）", null, (s, e) => OpenUrl(SupportKofi));
            support.Items.Add("爱发电（支付宝・微信支付）", null, (s, e) => OpenUrl(SupportAfdian));
            btnSupport.Click += (s, e) => support.Show(btnSupport, new Point(0, btnSupport.Height));
            Controls.AddRange(new Control[] { lblStatus, lblDetail, btnSupport });

            // サーバー
            grpServer.Text = "サーバー（VPS）";
            grpServer.SetBounds(16, 96, 548, 160);
            Controls.Add(grpServer);

            pnlKey.SetBounds(10, 24, 528, 128);
            lblKeyHelp.SetBounds(0, 0, 528, 44);
            lblKeyHelp.UseCompatibleTextRendering = true;
            lblKeyHelp.Text = "Vultr（VPS の会社）でアカウントを作り、API キーを作って下に貼り付けてください。";
            lnkVultr.SetBounds(0, 46, 468, 22);
            lnkVultr.Text = "Vultr の API キーの画面を開く";
            lnkVultr.LinkClicked += (s, e) => Open("https://my.vultr.com/settings/#settingsapi");
            txtKey.SetBounds(0, 76, 360, 28);
            txtKey.UseSystemPasswordChar = true;
            btnSaveKey.SetBounds(368, 74, 100, 32);
            btnSaveKey.Text = "保存";
            btnSaveKey.Click += (s, e) => SaveKey();
            lnkManual.SetBounds(0, 108, 528, 22);
            lnkManual.Click += (s, e) => { if (S.RecoveryPending) RecoverManual(); else UseManual(); };
            pnlKey.Controls.AddRange(new Control[] { lblKeyHelp, lnkVultr, txtKey, btnSaveKey, lnkManual });

            pnlSrv.SetBounds(10, 24, 528, 128);
            lblSrv.SetBounds(0, 0, 440, 48);
            lnkShowIp.SetBounds(440, 0, 88, 22);
            lnkShowIp.TextAlign = ContentAlignment.TopRight;
            lnkShowIp.LinkClicked += (s, e) => { showIp = !showIp; RefreshUi(); };
            lblSrv.UseCompatibleTextRendering = true;
            cboPlace.SetBounds(0, 60, 250, 30);
            cboPlace.SelectedIndexChanged += (s, e) =>
            {
                if (cboPlace.SelectedItem is Vultr.Place p && S.Region != p.Id) { S.Region = p.Id; S.RegionName = p.Name; S.Save(); }
            };
            btnCreate.SetBounds(262, 54, 206, 40);
            btnCreate.Text = "サーバーを作る";
            btnCreate.Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold);
            btnCreate.Click += (s, e) => CreateServer();
            btnRotate.SetBounds(0, 54, 150, 36);
            btnRotate.Text = "IP を変える";
            btnRotate.Click += (s, e) => RotateServer();
            btnDelete.SetBounds(158, 54, 150, 36);
            btnDelete.Text = "サーバーを消す";
            btnDelete.Click += (s, e) => DeleteServer();
            lnkChangeKey.SetBounds(0, 102, 200, 22);
            lnkChangeKey.Text = "API キーを変える";
            lnkChangeKey.LinkClicked += (s, e) => { S.ApiKey = null; S.Save(); RefreshUi(); };
            lnkManual2.SetBounds(220, 102, 308, 22);
            lnkManual2.TextAlign = ContentAlignment.TopRight;
            lnkManual2.Text = "自分で用意したサーバーを使う";
            lnkManual2.LinkClicked += (s, e) => UseManual();
            lnkPlan.SetBounds(220, 102, 308, 22);
            lnkPlan.TextAlign = ContentAlignment.TopRight;
            lnkPlan.Text = "月の通信量の枠を変える";
            lnkPlan.LinkClicked += (s, e) => ChangePlan();
            pnlSrv.Controls.AddRange(new Control[] { lblSrv, lnkShowIp, cboPlace, btnCreate, btnRotate, btnDelete, lnkChangeKey, lnkManual2, lnkPlan });
            grpServer.Controls.AddRange(new Control[] { pnlKey, pnlSrv });

            // 友達
            grpFriends.Text = "友達";
            grpFriends.SetBounds(16, 266, 548, 306);
            Controls.Add(grpFriends);
            lvFriends.SetBounds(12, 26, 524, 150);
            lvFriends.View = View.Details;
            lvFriends.FullRowSelect = true;
            lvFriends.MultiSelect = false;
            lvFriends.HideSelection = false;
            lvFriends.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            // 幅は、出る文の一番長いもの（「11/28 使用」「動画:家 24時間」「1350 GB / 1350 GB*」など）が切れないように測って決めた
            lvFriends.Columns.Add("名前", 70);
            lvFriends.Columns.Add("状態", 94);
            lvFriends.Columns.Add("出口", 116);
            lvFriends.Columns.Add("今日", 72, HorizontalAlignment.Right);
            lvFriends.Columns.Add("今月 / 上限", 150, HorizontalAlignment.Right);
            lvFriends.DoubleClick += (s, e) => ShowFriend();
            lvFriends.SelectedIndexChanged += (s, e) => RefreshButtons();
            btnAdd.SetBounds(12, 184, 127, 36);
            btnAdd.Text = "友達を追加";
            btnAdd.Click += (s, e) => AddFriend();
            btnQr.SetBounds(144, 184, 127, 36);
            btnExit.SetBounds(276, 184, 127, 36);
            btnExit.Text = "出口を変える";
            btnExit.Click += (s, e) => ExitMenu().Show(btnExit, new Point(0, btnExit.Height));
            btnQr.Text = "QR コード";
            btnQr.Click += (s, e) => ShowFriend();
            btnRemove.SetBounds(408, 184, 128, 36);
            btnRemove.Text = "削除";
            btnRemove.Click += (s, e) => RemoveFriend();
            lnkCap.SetBounds(12, 224, 300, 22);
            lnkCap.Text = "選んだ友達の上限を変える";
            lnkCap.LinkClicked += (s, e) => ChangeCap();
            var menu = new ContextMenuStrip();
            menu.Items.Add("QR コード", null, (s, e) => ShowFriend());
            menu.Items.Add("上限を変える…", null, (s, e) => ChangeCap());
            menu.Items.Add("名前を変える…", null, (s, e) => RenameFriend());
            menu.Items.Add("削除", null, (s, e) => RemoveFriend());
            menu.Opening += (s, e) => { if (SelIndex < 0 || busy || polling) e.Cancel = true; };
            lvFriends.ContextMenuStrip = menu;
            lblCap.SetBounds(12, 248, 526, 52);
            lblCap.ForeColor = Color.DimGray;
            lblCap.UseCompatibleTextRendering = true;
            lblCap.Font = new Font("Yu Gothic UI", 9f);
            grpFriends.Controls.AddRange(new Control[] { lvFriends, btnAdd, btnQr, btnExit, btnRemove, lnkCap, lblCap });

            // 下
            chkAuto.SetBounds(20, 588, 280, 28);
            chkAuto.Text = "Windows の起動時に自動で起動";
            chkAuto.Checked = AutoStart;
            chkAuto.CheckedChanged += (s, e) => AutoStart = chkAuto.Checked;
            btnTest.SetBounds(360, 584, 110, 34);
            btnTest.Text = "接続テスト";
            btnTest.Click += (s, e) => RunTest(true);
            btnLog.SetBounds(478, 584, 86, 34);
            btnLog.Text = "ログ";
            btnLog.Click += (s, e) => Open(Paths.LogFile);
            Controls.AddRange(new Control[] { chkAuto, btnTest, btnLog });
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
                        tray.ShowBalloonTip(5000, "Riftgate", "右下のアイコンで動き続けています。終了するときはアイコンを右クリック →「終了」。", ToolTipIcon.Info);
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
            bool hasKey = S.HasApiKey && !S.RecoveryPending;
            bool manual = S.Current != null && S.Current.Manual;
            lblKeyHelp.Text = S.RecoveryPending
                ? "設定を復元します。\nVultr の API キーを下に貼り付けて「保存」を押してください。"
                : "Vultr（VPS の会社）でアカウントを作り、\nAPI キーを作って下に貼り付けてください。";
            lnkManual.Text = S.RecoveryPending ? "自分で用意したサーバーから戻す" : "Vultr を使わず、自分で用意したサーバー（Oracle の無料枠など）を使う";
            bool showSrv = !S.RecoveryPending && (hasKey || manual);
            pnlKey.Visible = !showSrv;
            pnlSrv.Visible = showSrv;
            btnCreate.Visible = cboPlace.Visible = S.Current == null;
            lnkManual2.Visible = S.Current == null;
            lnkPlan.Visible = manual;   // Vultr はプランで決まるので、自分で用意したサーバーのときだけ変えられる
            lnkChangeKey.Visible = hasKey;
            if (hasKey && S.Current == null) LoadPlaces();
            btnDelete.Visible = S.Current != null;
            btnRotate.Visible = S.Current != null && !manual;           // 自分で用意したサーバーは、アプリでは IP を変えられない
            btnDelete.Text = manual ? "サーバーを外す" : "サーバーを消す";
            btnDelete.Left = manual ? 0 : 158;

            // IP はふだん伏せる（画面のスクリーンショットを送ったときに、サーバーの IP が写らないように）
            string ipText = S.Current == null ? "" : showIp ? S.Current.Ip : "非表示";   // 短くする（長いと折り返して、下の行が欄からはみ出す）
            lnkShowIp.Visible = S.Current != null;
            lnkShowIp.Text = showIp ? "IP を隠す" : "IP を表示";
            if (manual)
                lblSrv.Text = "自分で用意したサーバー　IP：" + ipText + "（" + (S.Current.SshUser ?? "root") + "）\n月の通信量の枠：" + S.PlanBandwidthGb + " GB";
            else if (S.Current == null)
                lblSrv.Text = "まだサーバーがありません。場所を選んで「サーバーを作る」を押してください。\n友達とこの PC の両方に近い場所がおすすめです。";
            else
                lblSrv.Text = "場所：" + (S.Current.RegionName ?? S.Current.Region ?? "－") + "　IP：" + ipText + "\n作った日時：" + S.Current.CreatedAt;

            var sel = SelIndex;
            lvFriends.BeginUpdate();
            lvFriends.Items.Clear();
            foreach (var f in S.Friends)
            {
                var state = FriendState(f, out var color);
                // 手で決めた上限には「*」を付ける
                var it = new ListViewItem(new[] { f.Name, state, ExitText(f), FmtSize(f.TodayBytes), FmtSize(f.UsedBytes) + " / " + Gb(S.CapBytes(f)) + " GB" + (f.CapGb.HasValue ? "*" : "") });
                it.UseItemStyleForSubItems = false;
                it.SubItems[1].ForeColor = color;
                lvFriends.Items.Add(it);
            }
            if (sel >= 0 && sel < lvFriends.Items.Count) lvFriends.Items[sel].Selected = true;
            else if (lvFriends.Items.Count > 0) lvFriends.Items[0].Selected = true;
            lvFriends.EndUpdate();
            int autoCount = S.Friends.Count(f => !f.CapGb.HasValue);
            string capRule = S.Friends.Count == 0 ? "" :
                autoCount == S.Friends.Count
                    ? "1 人あたり今月 " + Gb(S.AutoCapBytes()) + " GB まで（" + S.PlanBandwidthGb + " GB × 0.9 ÷ " + S.Friends.Count + " 人）。"
                    : "「*」は手で決めた上限。ほかの人は残り " + Gb(Math.Max(0, S.PoolBytes() - S.FixedBytes())) + " GB を " + autoCount + " 人で分けます。" +
                      (S.FixedBytes() > S.PoolBytes() ? "手で決めた合計が枠の 9 割を超えています。" : "");
            lblCap.Text = S.Friends.Count == 0 ? "「友達を追加」で、友達に渡す QR コードを作れます。" :
                capRule + "超えた友達は自動で止まり（PC がオフでも）、毎月 1 日 9:00 に 0 に戻ります。" +
                (S.UsageEstimated ? "（今月の数字は、復元したときの推定を含みます）" : "");

            if (!busy)
            {
                if (S.RecoveryPending) SetStatus("● 設定の復元が必要です", Color.DarkOrange, "下の欄に Vultr の API キーを貼ると、サーバーの控えから戻します。");
                else if (!hasKey && S.Current == null) SetStatus("● はじめに設定してください", Color.DimGray, "");
                else if (S.Current == null) SetStatus("● サーバーがありません", Color.DimGray, "");
                else if (lastTest == "ok") SetStatus("● 動いています", Color.SeaGreen, "友達がつなげる状態です。× で閉じても右下で動き続けます。");
                else if (lastTest == "ng") SetStatus("● つながりません", Color.Firebrick, "サーバーを通してネットに出られませんでした。「接続テスト」でもう一度試すか、ログを見てください。");
                else SetStatus("● 確認中…", Color.DimGray, "");
            }
            RefreshButtons();
        }

        void RefreshButtons()
        {
            bool idle = !busy && !polling;
            foreach (var b in new Control[] { btnSaveKey, btnCreate, btnRotate, btnDelete, btnAdd, btnRemove, btnTest, lnkChangeKey, lnkPlan, cboPlace })
                b.Enabled = idle;
            btnQr.Enabled = idle && SelIndex >= 0 && S.Current != null;
            btnRemove.Enabled = idle && SelIndex >= 0;
            btnExit.Enabled = idle && SelIndex >= 0 && S.Current != null;
            lnkCap.Enabled = idle && SelIndex >= 0;
            lnkCap.Visible = S.Friends.Count > 0;
            btnTest.Enabled = idle && S.Current != null;
        }

        void SetStatus(string title, Color c, string detail)
        {
            lblStatus.Text = title;
            lblStatus.ForeColor = c;
            lblDetail.Text = detail;
            var tip = "Riftgate - " + title.TrimStart('●', ' ');
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        int SelIndex => lvFriends.SelectedIndices.Count > 0 ? lvFriends.SelectedIndices[0] : -1;

        string FriendState(Friend f, out Color color)
        {
            color = Color.DimGray;
            if (S.IsOver(f)) { color = Color.Firebrick; return "上限で停止"; }
            if (S.Current == null) return "－";
            if (DateTime.TryParse(f.LastActive, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t))
            {
                var ago = DateTime.Now - t;
                if (ago.TotalMinutes <= PollMinutes * 2 + 1) { color = Color.SeaGreen; return "● 使用中"; }
                if (t.Date == DateTime.Today) return t.ToString("HH:mm") + " 使用";
                if (ago.TotalDays < 7) return t.ToString("M/d") + " 使用";
            }
            return "－";
        }

        // ---------- タスクトレイ ----------

        void BuildTray()
        {
            tray.Icon = Icon ?? SystemIcons.Application;
            tray.Text = "Riftgate";
            var menu = new ContextMenuStrip();
            menu.Items.Add("開く", null, (s, e) => ShowFromTray());
            menu.Items.Add("終了", null, (s, e) => ExitApp());
            tray.ContextMenuStrip = menu;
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
                MessageBox.Show(this, "作業中です。終わるまで待ってください。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (S.Current != null)
            {
                ShowFromTray();
                if (MessageBox.Show(this, "終了しても、友達は VPS 経由でそのまま使えます（サーバーは残るので、料金はかかり続けます）。\n" +
                        "ただし終了中は、「ゲームの動画を家から出す」の友達は、ゲームの中の動画が見られなくなります（ほかはそのまま使えます）。\n\n終了しますか？", Text,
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
                catch (Exception ex) { err = ex; Log.Write("エラー: " + ex); }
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
            Work(S.RecoveryPending ? "復元しています" : "API キーを確認しています", (p, ct) =>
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
            cboPlace.Items.Add("場所を読み込んでいます…");
            cboPlace.SelectedIndex = 0;
            var key = S.ApiKey;
            Task.Run(() =>
            {
                List<Vultr.Place> list = null;
                try { list = new Vultr(key).Places(System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName); }
                catch (Exception ex) { Log.Write("場所の一覧が読めません: " + ex.Message); }
                BeginInvoke((Action)(() =>
                {
                    placesLoading = false;
                    cboPlace.Items.Clear();
                    if (list == null || list.Count == 0) { cboPlace.Items.Add("場所が読めません（ログを確認）"); cboPlace.SelectedIndex = 0; return; }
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
            if (place == null) { MessageBox.Show(this, "サーバーを作る場所を選んでください。", Text); return; }
            if (MessageBox.Show(this,
                place.Name + " に VPS を 1 台作ります。\n料金は Vultr から請求されます（月 " + place.MonthlyCost.ToString("0.##") + " ドルほど。使った時間の分だけ）。\n\n作りますか？",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Work("サーバーを作っています（5 分ほど）", (p, ct) => relay.CreateOrRotate(p, ct), AfterServerChange);
        }

        void RotateServer()
        {
            if (MessageBox.Show(this,
                "新しいサーバーを作って、今のサーバーを消します（5 分ほど）。\nIP が変わるので、友達にはもう一度 QR コードを送る必要があります。\n\nIP を変えますか？",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Work("IP を変えています（5 分ほど）", (p, ct) => relay.CreateOrRotate(p, ct), AfterServerChange);
        }

        void AfterServerChange()
        {
            if (S.Current != null) { lastTest = "ok"; RefreshUi(); }
            if (S.Current != null && S.Friends.Count > 0)
                MessageBox.Show(this, "できました。IP が変わったので、友達に新しい QR コード（またはリンク）を送ってください。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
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
                Work("サーバーを設定しています（5 分ほど）", (p, ct) => relay.SetupManual(ip, user, gb, p, ct), () =>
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
                Work("復元しています", (p, ct) => { recovered = relay.RecoverManual(ip, user, p); S.RecoveryPending = false; S.Save(); }, () =>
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
                        "このサーバーをアプリから外し、サーバーの中の中継を止めます。友達はつながらなくなります。\nサーバー自体は残るので、要らなければサーバーの会社の画面で消してください。\n\n外しますか？",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                Work("サーバーを外しています", (p, ct) => relay.DeleteCurrent(p), () => { lastTest = null; RefreshUi(); });
                return;
            }
            if (MessageBox.Show(this,
                "サーバーを消します。友達はつながらなくなります。\n消したサーバーは元に戻せません（料金はそこで止まります）。\n\n消しますか？",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            Work("サーバーを消しています", (p, ct) => relay.DeleteCurrent(p), () => { lastTest = null; RefreshUi(); });
        }

        void RunTest(bool showResult)
        {
            if (S.Current == null) return;
            var ip = S.Current.Ip;
            Work("接続を確かめています", (p, ct) =>
            {
                lastTest = relay.SelfTest(ip, 3) ? "ok" : "ng";
            }, () =>
            {
                RefreshUi();
                PollUsage();
                if (showResult && lastTest == "ok")
                    MessageBox.Show(this, "つながりました（この PC → サーバー → この PC → ネット）。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }

        void AddFriend()
        {
            var name = InputForm.Ask(this, "友達を追加", "友達の名前（自分がわかればよい）：");
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (polling || busy) { MessageBox.Show(this, "いま通信量を読んでいます。数秒たってから、もう一度押してください。", Text); return; }
            if (S.Friends.Any(f => f.Name == name)) { MessageBox.Show(this, "同じ名前の友達がいます。", Text); return; }
            var friend = new Friend { Name = name, Uuid = Guid.NewGuid().ToString(), VideoUuid = Guid.NewGuid().ToString() };
            S.Friends.Add(friend);
            S.Save();
            RefreshUi();
            lvFriends.Items[S.Friends.Count - 1].Selected = true;
            if (S.Current == null) return;
            Work("友達を追加しています", (p, ct) => relay.PushFriends(p), () =>
            {
                if (lastTest != "ng") ShowFriend();
            });
        }

        // 自分で用意したサーバーの月の通信量の枠を変える（1 人あたりの上限も変わるので、サーバーにも反映する）
        void ChangePlan()
        {
            if (polling || busy || S.Current == null || !S.Current.Manual) return;
            var t = InputForm.Ask(this, "月の通信量の枠", "月の通信量の枠（GB、100〜100000）：", S.PlanBandwidthGb.ToString());
            if (t == null) return;
            if (!int.TryParse(t.Trim(), out var gb) || gb < 100 || gb > 100_000)
            {
                MessageBox.Show(this, "100 〜 100000 の数字で入れてください。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (polling || busy || gb == S.PlanBandwidthGb) return;
            S.PlanBandwidthGb = gb;
            S.Save();
            Log.Write("月の通信量の枠を " + gb + " GB にしました");
            RefreshUi();
            Work("サーバーの設定を書き換えています", (p, ct) => relay.PushFriends(p));
        }

        // 選んだ友達の今月の上限を、手で決める（空欄なら自動に戻す）。サーバーにもすぐ伝える（PC がオフでもその上限で止まる）
        // 友達の名前を変える（この PC での呼び名だけ。サーバーでは ID で見分けるので、友達のリンクや設定は変わらない）
        void RenameFriend()
        {
            int i = SelIndex;
            if (i < 0 || polling || busy) return;
            var f = S.Friends[i];
            var t = InputForm.Ask(this, "名前を変える", "「" + f.Name + "」の新しい名前（自分がわかればよい。30 文字まで）：", f.Name);
            if (t == null) return;
            t = t.Trim();
            if (t.Length == 0 || t == f.Name) return;
            if (t.Length > 30) { MessageBox.Show(this, "30 文字までにしてください。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (S.Friends.Any(x => x != f && x.Name == t)) { MessageBox.Show(this, "同じ名前の友達がいます。", Text); return; }
            if (polling || busy || i >= S.Friends.Count || S.Friends[i] != f) return;
            var old = f.Name;
            f.Name = t;
            S.Save();   // サーバーの控えには、次の確認（2 分ごと）で入る
            Log.Write("「" + old + "」の名前を「" + t + "」に変えました");
            RefreshUi();
        }

        void ChangeCap()
        {
            int i = SelIndex;
            if (i < 0 || polling || busy) return;
            var f = S.Friends[i];
            var t = InputForm.Ask(this, "上限を変える", "「" + f.Name + "」の今月の上限（GB）。空欄で自動：", f.CapGb?.ToString() ?? "");
            if (t == null) return;
            int? cap = null;
            t = t.Trim();
            if (t.Length > 0)
            {
                if (!int.TryParse(t, out var gb) || gb < 1 || gb > Settings.MaxCapGb)
                {
                    MessageBox.Show(this, "1 〜 " + Settings.MaxCapGb + " の数字で入れてください（空欄なら自動）。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                cap = gb;
            }
            if (polling || busy || i >= S.Friends.Count || S.Friends[i] != f || f.CapGb == cap) return;
            var before = f.CapGb;
            f.CapGb = cap;
            // 手で決めた合計が枠の 9 割を超えると、自動の人の分が無くなる（その人たちは止まる）
            if (S.FixedBytes() > S.PoolBytes() &&
                MessageBox.Show(this, "手で決めた上限の合計（" + Gb(S.FixedBytes()) + " GB）が、全体の枠の 9 割（" + Gb(S.PoolBytes()) + " GB）を超えます。\n" +
                    "サーバーの通信量の枠を超えるおそれがあります。このまま決めますか？", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                f.CapGb = before;
                return;
            }
            S.Save();
            Log.Write("「" + f.Name + "」の上限を " + (cap.HasValue ? cap + " GB" : "自動") + " にしました");
            RefreshUi();
            if (S.Current != null) Work("サーバーの設定を書き換えています", (p, ct) => relay.PushFriends(p));
        }

        void RemoveFriend()
        {
            int i = SelIndex;
            if (i < 0 || polling || busy) return;
            var f = S.Friends[i];
            if (MessageBox.Show(this, "「" + f.Name + "」を削除します。この友達はつながらなくなります。\n\n削除しますか？", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (polling || busy || i >= S.Friends.Count || S.Friends[i] != f) return;
            S.Friends.RemoveAt(i);
            S.Save();
            RefreshUi();
            if (S.Current != null) Work("友達を削除しています", (p, ct) => relay.PushFriends(p));
        }

        string ExitText(Friend f)
        {
            if (!S.IsHome(f)) return S.QueuePos(f) > 0 ? "VPS・待ち " + S.QueuePos(f) + " 番" : "VPS";
            var left = Settings.HomeUntilUtc(f).Value - DateTime.UtcNow;
            return left.TotalMinutes >= 90 ? "動画:家 " + Math.Round(left.TotalHours) + "時間" : "動画:家 " + Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)) + "分";
        }

        // 出口を変えるメニュー。家から出すのは時間を決めて、過ぎたら自動で VPS に戻る
        ContextMenuStrip ExitMenu()
        {
            var m = new ContextMenuStrip();
            int i = SelIndex;
            if (i < 0) return m;
            var f = S.Friends[i];
            foreach (var (label, min) in new[] { ("ゲームの動画（yt-dlp）を家から出す：30 分", 30), ("ゲームの動画（yt-dlp）を家から出す：1 時間", 60), ("ゲームの動画（yt-dlp）を家から出す：3 時間", 180), ("ゲームの動画（yt-dlp）を家から出す：24 時間", 1440) })
                m.Items.Add(label, null, (s, e) => SetExit(f, min));
            m.Items.Add(new ToolStripSeparator());
            var back = m.Items.Add("VPS から出す（ふつう）", null, (s, e) => SetExit(f, 0));
            back.Enabled = S.IsHome(f) || f.QueuedAt != null;
            return m;
        }

        void SetExit(Friend f, int minutes)
        {
            if (minutes > 0 && MessageBox.Show(this,
                    "「" + f.Name + "」のゲーム（VRChat）の中の動画（YouTube）の通信だけを、" + (minutes >= 60 ? (minutes / 60) + " 時間" : minutes + " 分") + "この PC（家の回線）から出します。\n" +
                    "ブラウザの YouTube やログイン、ゲームの通信などは、これまでどおり VPS から出ます（友達のアカウントと家の IP を結び付けないため）。\n友達のアプリは全局モードで、1.8 以降である必要があります。\n" +
                    "時間が来ると自動で VPS に戻ります。（この PC が動いていないと、ゲームの中の動画は見られません）\n\n" +
                    (!S.IsHome(f) && S.HomeCount() >= Settings.MaxHome ? "今 " + S.HomeCount() + " 人が家から出しています（上限 " + Settings.MaxHome + " 人）。ここで選ぶと、上限を超えて追加します。\n\n" : "") +
                    "変えますか？",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            bool ok = true;
            Work(minutes > 0 ? "出口を家に変えています" : "出口を VPS に戻しています", (p, ct) =>
            {
                ok = relay.SetHomeExit(f, minutes, p);
                if (!ok) relay.SetHomeExit(f, 0, p); // 家を通る道が使えなければ VPS のままにする
            }, () =>
            {
                if (!ok) MessageBox.Show(this, "家の回線を通る道が使えなかったので、出口は VPS のままにしました。「接続テスト」やログを確認してください。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });
        }

        void ShowFriend()
        {
            int i = SelIndex;
            if (i < 0 || S.Current == null) return;
            var f = S.Friends[i];
            if (S.EnsureUpdateKey()) S.Save();   // リンクに更新の署名の公開鍵を入れるため
            using (var dlg = new FriendForm(f.Name, XrayConfig.ShareLink(S, f, S.Current.Ip)))
                dlg.ShowDialog(this);
        }

        static string Gb(long bytes) => (bytes / 1e9).ToString(bytes < 10e9 ? "0.0" : "0");

        // 1 GB 未満は MB で出す（「0.0 GB」だと使ったのか分からないため）
        static string FmtSize(long bytes) => bytes < 1e9 ? (bytes / 1e6).ToString("0") + " MB" : Gb(bytes) + " GB";

        // ---------- その他 ----------

        void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, "ブラウザを開けませんでした：\n" + url + "\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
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
            Font = new Font("Yu Gothic UI", 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(360, 130);
            BackColor = Color.White;
            var lbl = new Label { Text = prompt };
            lbl.SetBounds(16, 14, 330, 24);
            txt.SetBounds(16, 42, 328, 28);
            txt.MaxLength = 30;
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
            ok.SetBounds(156, 84, 90, 32);
            var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(254, 84, 90, 32);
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
