using System;
using System.Drawing;
using System.Windows.Forms;

namespace Riftgate
{
    // 友達を追加：名前と、友達が使うアプリ。
    // Riftgate のアプリはデバイスごとに登録するので、1 つのリンクで使えるデバイスの数を制限できる。
    // ほかのアプリ（iPhone など）は登録ができないので、制限なし（リンクの ID のままつなぐ）で始める
    class AddFriendForm : Form
    {
        readonly TextBox txt = new TextBox { MaxLength = 30 };
        readonly RadioButton rbRiftgate = new RadioButton { Checked = true };
        readonly RadioButton rbOther = new RadioButton();

        public string FriendName => txt.Text.Trim();
        public bool OtherApp => rbOther.Checked;

        // exists：同じ名前の友達がいるか（いれば閉じずに知らせる）
        public AddFriendForm(Func<string, bool> exists)
        {
            Text = L.T("友達を追加");
            Font = new Font(L.FontName, 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;
            Theme.Use(this);
            const int w = 440;
            int y = 14;
            var lblName = new Label { Text = L.T("友達の名前（自分がわかればよい）：") };
            lblName.SetBounds(16, y, w, 24); y += 26;
            txt.SetBounds(16, y, w, 28); y += 40;
            var lblApp = new Label { Text = L.T("友達が使うアプリ：") };
            lblApp.SetBounds(16, y, w, 24); y += 28;
            var small = new Font(L.FontName, 9f);
            y = Choice(rbRiftgate, L.T("Riftgate のアプリ（Windows・Android）"),
                       L.F("1 つのリンクで使えるデバイスの数を制限できます（最初は {0} 台）。", Settings.DefaultMaxDevices), small, y, w);
            y = Choice(rbOther, L.T("ほかのアプリ（iPhone など）"),
                       L.T("v2rayN・Shadowrocket など、VLESS（Reality）が使えるアプリ。デバイスの数は制限できません。"), small, y, w);
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
            ok.SetBounds(16 + w - 188, y + 8, 90, 32);
            var cancel = new Button { Text = L.T("キャンセル"), DialogResult = DialogResult.Cancel };
            cancel.SetBounds(16 + w - 90, y + 8, 90, 32);
            ClientSize = new Size(w + 32, y + 8 + 32 + 14);
            Controls.AddRange(new Control[] { lblName, txt, lblApp, rbRiftgate, rbOther, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
            FormClosing += (s, e) =>
            {
                if (DialogResult != DialogResult.OK) return;
                if (FriendName.Length == 0) { e.Cancel = true; txt.Focus(); return; }
                if (exists(FriendName)) { e.Cancel = true; MessageBox.Show(this, L.T("同じ名前の友達がいます。"), Text); txt.Focus(); }
            };
        }

        // 選ぶ欄と、その下の小さな説明（折り返す長さに合わせて高さを決める）
        int Choice(RadioButton rb, string text, string note, Font small, int y, int w)
        {
            rb.Text = text;
            rb.SetBounds(24, y, w - 8, 26);
            var n = new Label { Text = note, Font = small, ForeColor = Theme.Fix(Color.DimGray) };
            // ラベル自身に高さを測らせる（内側の余白も入れて。外で測ると、最後の行が切れることがある）
            int h = n.GetPreferredSize(new Size(w - 28, 0)).Height + 2;
            n.SetBounds(44, y + 26, w - 28, h);
            Controls.Add(n);
            return y + 26 + h + 8;
        }
    }
}
