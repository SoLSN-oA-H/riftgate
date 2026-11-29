using System;
using System.Drawing;
using System.Windows.Forms;
using QRCoder;

namespace Riftgate
{
    // 友達に渡す QR コードとリンク
    class FriendForm : Form
    {
        public FriendForm(string name, string link)
        {
            Text = "「" + name + "」に送る";
            Font = new Font("Yu Gothic UI", 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 620);
            BackColor = Color.White;

            // Windows 用は暗号化リンク（riftgate://…。vless:// もサーバーの IP も見えない）。
            // スマホのアプリはこの形を読めないので、スマホ用には今までのリンク・QR コードを使う
            var secret = LinkCrypt.Encode(link);

            var help = new Label
            {
                Text = "Windows の友達には、下の暗号化リンクを送ってください（IP が見えません）。\nスマホの友達には、QR コードかスマホ用リンクを送ります（IP が入っています）。",
            };
            help.UseCompatibleTextRendering = true;
            help.SetBounds(16, 12, 410, 44);

            // QR コードにはサーバーの IP が入っている。スクリーンショットに写らないよう、押したときだけ出す
            var pic = new PictureBox { SizeMode = PictureBoxSizeMode.Zoom, Visible = false };
            pic.SetBounds(70, 62, 300, 300);
            var showQr = new Button { Text = "スマホ用 QR コードを表示（IP が入っています）" };
            showQr.SetBounds(50, 190, 340, 44);
            showQr.Click += (s, e) => { pic.Image = MakeQr(link); pic.Visible = true; showQr.Visible = false; };

            var txt = new TextBox { Text = secret, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.WhiteSmoke };
            txt.SetBounds(16, 372, 408, 76);

            var copyCn = new Button { Text = "説明文（中文）と暗号化リンクをコピー" };
            copyCn.SetBounds(16, 458, 280, 38);
            copyCn.Font = new Font("Yu Gothic UI", 10f, FontStyle.Bold);
            copyCn.Click += (s, e) => { Clipboard.SetText(ChineseGuide(name, secret)); Done(copyCn); };

            var copy = new Button { Text = "暗号化リンクだけ" };
            copy.SetBounds(304, 458, 120, 38);
            copy.Click += (s, e) => { Clipboard.SetText(secret); Done(copy); };

            var copyPhone = new Button { Text = "スマホ用リンクをコピー（IP が入っています）" };
            copyPhone.SetBounds(16, 504, 408, 34);
            copyPhone.Click += (s, e) => { Clipboard.SetText(link); Done(copyPhone); };

            var note = new Label
            {
                Text = "どのリンクも、持っていれば誰でもつなげます。本人にだけ送ってください。\n暗号化リンクは友達用アプリ（1.2 以降）で使えます。",
                ForeColor = Color.Firebrick,
                Font = new Font("Yu Gothic UI", 9f),
            };
            note.UseCompatibleTextRendering = true;
            note.SetBounds(16, 546, 410, 36);

            var close = new Button { Text = "閉じる", DialogResult = DialogResult.OK };
            close.SetBounds(334, 582, 90, 32);
            Controls.AddRange(new Control[] { help, showQr, pic, txt, copyCn, copy, copyPhone, note, close });
            AcceptButton = close;
            Shown += (s, e) => { close.Focus(); txt.SelectionLength = 0; };
            CancelButton = close;
        }

        static void Done(Button b)
        {
            var old = b.Text;
            b.Text = "コピーしました";
            var t = new Timer { Interval = 1500 };
            t.Tick += (s, e) => { b.Text = old; t.Dispose(); };
            t.Start();
        }

        static Image MakeQr(string text)
        {
            using (var gen = new QRCodeGenerator())
            using (var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M))
            using (var qr = new QRCode(data))
                return qr.GetGraphic(8, Color.Black, Color.White, true);
        }

        // QQ や WeChat で送る文章なので、目的が分かる言葉（サイト名・アプリ名・中継など）は書かない。
        // 使い方の細かいことは、友達用アプリの画面に出る
        static string ChineseGuide(string name, string link) =>
            name + "，软件的设置方法：\r\n" +
            "1. 打开我发给你的「RiftgateClient.exe」\r\n" +
            "   （电脑提示「Windows 已保护你的电脑」时，点「更多信息」→「仍要运行」）\r\n" +
            "2. 把下面这一串粘贴进去，点「保存」\r\n" +
            "3. 点「连接」\r\n" +
            "这一串只给你一个人用。有不懂的再问我。\r\n" +
            "\r\n" +
            link + "\r\n";
    }
}
