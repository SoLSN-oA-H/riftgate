using System;
using System.Drawing;
using System.Windows.Forms;

namespace Riftgate
{
    // 自分で用意したサーバー（Oracle の無料枠など）を使うための入力画面
    class ManualServerForm : Form
    {
        readonly TextBox txtIp = new TextBox(), txtUser = new TextBox();
        readonly NumericUpDown numGb = new NumericUpDown();
        public string Ip => txtIp.Text.Trim();
        public string User => txtUser.Text.Trim();
        public int Gb => (int)numGb.Value;

        // recovery = true のときは、設定の復元用（IP とユーザー名だけ）
        public ManualServerForm(string publicKey, bool recovery)
        {
            Text = recovery ? "自分で用意したサーバーから戻す" : "自分で用意したサーバーを使う";
            Font = new Font("Yu Gothic UI", 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;
            ClientSize = new Size(620, recovery ? 220 : 540);

            int y = 14;
            if (!recovery)
            {
                var steps = new Label
                {
                    Text = "1. サーバー（Ubuntu）を用意します。作るときに、下の公開鍵を SSH 鍵として登録します。\n" +
                           "2. サーバーの会社の画面（Oracle なら Security List）で、TCP 443 番を開けます。\n" +
                           "    22 番（SSH）は、この家の IP からだけにするのがおすすめです。\n" +
                           "3. サーバーの IP とユーザー名を入れて「設定する」を押します（5 分ほど）。",
                    UseCompatibleTextRendering = true,
                };
                steps.SetBounds(16, y, 588, 92);
                Controls.Add(steps);
                y += 98;

                var lblKey = new Label { Text = "公開鍵（サーバーに登録するもの。秘密ではないので、コピーして貼って大丈夫です）" };
                lblKey.SetBounds(16, y, 588, 22);
                var txtKey = new TextBox { Text = publicKey, ReadOnly = true, Multiline = true, BackColor = Color.WhiteSmoke };
                txtKey.SetBounds(16, y + 24, 588, 52);
                var copy = new Button { Text = "公開鍵をコピー" };
                copy.SetBounds(16, y + 82, 150, 32);
                copy.Click += (s, e) => { Clipboard.SetText(publicKey); copy.Text = "コピーしました"; };
                Controls.AddRange(new Control[] { lblKey, txtKey, copy });
                y += 126;
            }

            var lblIp = new Label { Text = "サーバーの IP（例：123.45.67.89）" };
            lblIp.SetBounds(16, y, 290, 22);
            txtIp.SetBounds(16, y + 24, 290, 28);
            var lblUser = new Label { Text = "ユーザー名（Oracle なら ubuntu）" };
            lblUser.SetBounds(320, y, 284, 22);
            txtUser.SetBounds(320, y + 24, 284, 28);
            txtUser.Text = "ubuntu";
            Controls.AddRange(new Control[] { lblIp, txtIp, lblUser, txtUser });
            y += 64;

            if (!recovery)
            {
                var lblGb = new Label
                {
                    Text = "月の通信量の枠（GB）：友達ごとの上限の計算に使います。\nOracle の無料枠は月 10TB と言われています（未確認）。分からなければ 1000 のままで。",
                    UseCompatibleTextRendering = true,
                };
                lblGb.SetBounds(16, y, 588, 44);
                numGb.Minimum = 100; numGb.Maximum = 100000; numGb.Increment = 100; numGb.Value = 1000;
                numGb.SetBounds(16, y + 48, 140, 28);
                Controls.AddRange(new Control[] { lblGb, numGb });
                y += 86;

                var warn = new Label
                {
                    Text = "※ 初めてつなぐときだけ、相手のサーバーを確かめる手段がありません。IP は必ず自分の会社の画面からコピーしてください。",
                    ForeColor = Color.Firebrick,
                    Font = new Font("Yu Gothic UI", 9f),
                    UseCompatibleTextRendering = true,
                };
                warn.SetBounds(16, y, 588, 40);
                Controls.Add(warn);
                y += 44;
            }

            var ok = new Button { Text = recovery ? "戻す" : "設定する", DialogResult = DialogResult.OK };
            ok.SetBounds(394, y + 4, 100, 34);
            ok.Font = new Font("Yu Gothic UI", 10f, FontStyle.Bold);
            var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(504, y + 4, 100, 34);
            Controls.AddRange(new Control[] { ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
            Shown += (s, e) => txtIp.Focus();
            ClientSize = new Size(620, y + 52);

            FormClosing += (s, e) =>
            {
                if (DialogResult != DialogResult.OK) return;
                if (!Ssh.ValidIp(Ip)) { MessageBox.Show(this, "IP の形が正しくありません（例：123.45.67.89）。", Text); e.Cancel = true; return; }
                if (!Ssh.ValidUser(User)) { MessageBox.Show(this, "ユーザー名の形が正しくありません（例：ubuntu）。", Text); e.Cancel = true; }
            };
        }
    }
}
