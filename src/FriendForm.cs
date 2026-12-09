using System;
using System.Drawing;
using System.Windows.Forms;
using QRCoder;

namespace Riftgate
{
    // 友達に渡す QR コードとリンク
    class FriendForm : Form
    {
        // otherApps：ほかのアプリ（iPhone など）用のリンクも出すか。デバイスの数を制限している友達は、
        // リンクの ID（招待の鍵）では中継を使えない（Riftgate のアプリがデバイスを登録してつなぐ）ので出さない
        public FriendForm(string name, string link, bool otherApps)
        {
            Text = L.F("「{0}」に送る", name);
            Font = new Font(L.FontName, 10f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 762);
            BackColor = Color.White;
            Theme.Use(this);

            // Riftgate のアプリ（Windows・Android）用は暗号化リンク（riftgate://…。vless:// もサーバーの IP も見えない）。
            // ほかのスマホのアプリ（iPhone など）はこの形を読めないので、そちらには今までのリンク・QR コードを使う
            var secret = LinkCrypt.Encode(link);

            var help = new Label
            {
                Text = otherApps
                    ? L.T("Riftgate のアプリ（Windows・Android）を使う利用者には、暗号化リンクか、Riftgate 用 QR コードを送ってください（IP が見えません）。\nほかのアプリ（iPhone など）を使う利用者には、IP 入りの QR コードかリンクを送ります。")
                    : L.T("Riftgate のアプリ（Windows・Android）用の暗号化リンクか QR コードを送ってください（IP が見えません）。\nデバイスの数を制限しているので、ほかのアプリ（iPhone など）では使えません（「デバイス…」で制限なしにすると使えます）。"),
            };
            help.UseCompatibleTextRendering = true;
            help.SetBounds(16, 12, 488, 100);   // 英語・韓国語では折り返すので 4 行分

            // QR コードは、スクリーンショットに写らないよう、押したときだけ出す。
            // Riftgate 用は暗号化リンク（IP が見えない）、ほかのアプリ用は IP が入ったリンク
            var pic = new PictureBox { SizeMode = PictureBoxSizeMode.CenterImage, BackColor = Color.White, Visible = false };
            pic.SetBounds(98, 104, 324, 324);   // 1 点 4 ピクセルで、暗号化リンクの QR がちょうど収まる大きさ
            var showQr = new Button { Text = L.T("Riftgate 用 QR コードを表示（IP なし）") };
            showQr.SetBounds(90, 214, 340, 44);
            showQr.Font = new Font(L.FontName, 10f, FontStyle.Bold);
            var showQrOther = new Button { Text = L.T("ほかのアプリ用 QR コード（IP が入っています）") };
            showQrOther.SetBounds(90, 266, 340, 36);
            showQr.Click += (s, e) => { pic.Image = MakeQr(QrLink.Encode(link) ?? secret, 324); pic.Visible = true; showQr.Visible = showQrOther.Visible = false; };
            if (!otherApps) showQr.Top = 240;   // ボタンが 1 つだけのときは、QR の場所の真ん中に
            showQrOther.Click += (s, e) => { pic.Image = MakeQr(link, 324); pic.Visible = true; showQr.Visible = showQrOther.Visible = false; };

            var txt = new TextBox { Text = secret, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.WhiteSmoke };
            txt.SetBounds(16, 428, 488, 76);

            // 説明文は、友達の言語で（友達用アプリのボタンの名前と同じ言葉で書いてある）
            var cboGuide = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Segoe UI", 9.5f) };
            cboGuide.Items.AddRange(GuideLangNames);
            cboGuide.SelectedIndex = Math.Max(0, Array.IndexOf(GuideLangs, lastGuideLang));
            cboGuide.SetBounds(374, 517, 130, 28);
            cboGuide.SelectedIndexChanged += (s, e) => lastGuideLang = GuideLangs[Math.Max(0, cboGuide.SelectedIndex)];

            var copyCn = new Button { Text = L.T("説明文と暗号化リンクをコピー") };
            copyCn.SetBounds(16, 512, 350, 38);
            copyCn.Font = new Font(L.FontName, 10f, FontStyle.Bold);
            copyCn.Click += (s, e) => { Clipboard.SetText(Guide(GuideLangs[Math.Max(0, cboGuide.SelectedIndex)], name, secret)); Done(copyCn); };

            var copy = new Button { Text = L.T("暗号化リンクだけ") };
            copy.SetBounds(16, 558, 488, 34);
            copy.Click += (s, e) => { Clipboard.SetText(secret); Done(copy); };

            var copyPhone = new Button { Text = L.T("ほかのアプリ用リンクをコピー（IP が入っています）") };
            copyPhone.SetBounds(16, 598, 488, 34);
            copyPhone.Click += (s, e) => { Clipboard.SetText(link); Done(copyPhone); };

            showQrOther.Visible = copyPhone.Visible = otherApps;
            var note = new Label
            {
                Text = L.T("どのリンクも、持っていれば誰でもつなげます。本人にだけ送ってください。\n暗号化リンクと Riftgate 用 QR コードは、Riftgate のアプリ（Windows 1.2 以降・Android）で使えます。"),
                ForeColor = Color.Firebrick,
                Font = new Font(L.FontName, 9f),
            };
            note.UseCompatibleTextRendering = true;
            int gap = otherApps ? 0 : 42;   // ほかのアプリ用のボタンを出さないときは詰める
            note.SetBounds(16, 640 - gap, 488, 70);

            var close = new Button { Text = L.T("閉じる"), DialogResult = DialogResult.OK };
            close.SetBounds(414, 718 - gap, 90, 32);
            ClientSize = new Size(520, 762 - gap);
            Controls.AddRange(new Control[] { help, showQr, showQrOther, pic, txt, copyCn, cboGuide, copy, copyPhone, note, close });
            AcceptButton = close;
            Shown += (s, e) => { close.Focus(); txt.SelectionLength = 0; };
            CancelButton = close;
        }

        // 説明文の言語（友達の言語。最初は中文。この PC を閉じるまで、最後に選んだものを覚えておく）
        static readonly string[] GuideLangs = { "zh", "en", "ko", "ja" };
        static readonly string[] GuideLangNames = { "中文", "English", "한국어", "日本語" };
        static string lastGuideLang = "zh";

        // QQ / WeChat などで送る文。怪しまれる言葉（VPN・翻墙など）は使わない。ボタンの名前は友達用アプリのその言語のものに合わせる
        static string Guide(string lang, string name, string link)
        {
            switch (lang)
            {
                case "en":
                    return name + ", here's how to set up the app:\r\n" +
                           "1. Open the \"RiftgateClient.exe\" I sent you\r\n" +
                           "   (if Windows says \"Windows protected your PC\", click \"More info\" → \"Run anyway\")\r\n" +
                           "2. Paste the text below and click \"Save\"\r\n" +
                           "3. Click \"Connect\"\r\n" +
                           "This text is just for you. Ask me if anything is unclear.\r\n\r\n" + link;
                case "ko":
                    return name + ", 앱 설정 방법:\r\n" +
                           "1. 내가 보낸 \"RiftgateClient.exe\"를 열어\r\n" +
                           "   (\"Windows의 PC 보호\"가 나오면 \"추가 정보\" → \"실행\")\r\n" +
                           "2. 아래 문자열을 붙여 넣고 \"저장\"을 눌러\r\n" +
                           "3. \"연결\"을 눌러\r\n" +
                           "이 문자열은 너만 쓰는 거야. 모르는 게 있으면 물어봐.\r\n\r\n" + link;
                case "ja":
                    return name + "、アプリの設定方法：\r\n" +
                           "1. 送った「RiftgateClient.exe」を開く\r\n" +
                           "   （「Windows によって PC が保護されました」と出たら「詳細情報」→「実行」）\r\n" +
                           "2. 下の文字列を貼り付けて「保存」を押す\r\n" +
                           "3. 「接続」を押す\r\n" +
                           "この文字列はあなた専用です。わからないことがあったら聞いてね。\r\n\r\n" + link;
                default:
                    return ChineseGuide(name, link);
            }
        }

        static void Done(Button b)
        {
            var old = b.Text;
            b.Text = L.T("コピーしました");
            var t = new Timer { Interval = 1500 };
            t.Tick += (s, e) => { b.Text = old; t.Dispose(); };
            t.Start();
        }

        // QR コードを、size ピクセル四方に収まる一番大きい大きさで作る（引き伸ばさないので、ふちがぼやけない）。
        // 誤り訂正は M（約 15% 欠けても読める）。WeChat・QQ で画像として送ると圧縮でにじむことがあるため。
        // Riftgate 用は中身が短い（RG1）ので、M でも点は粗い
        // まわりの白い余白は 2 点分（決まりは 4 点分だが、画面のまわりも白いので読める。そのぶん点を大きくできる）
        static Image MakeQr(string text, int size)
        {
            using (var gen = new QRCodeGenerator())
            using (var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M))
            using (var qr = new QRCode(data))
            {
                int n = data.ModuleMatrix.Count - 8;   // QRCoder の行列には、4 点分の余白が入っている
                int ppm = Math.Max(2, size / (n + 4));
                using (var code = qr.GetGraphic(ppm, Color.Black, Color.White, false))
                {
                    int side = (n + 4) * ppm;
                    var bmp = new Bitmap(side, side);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.White);
                        g.DrawImageUnscaled(code, 2 * ppm, 2 * ppm);
                    }
                    return bmp;
                }
            }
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
