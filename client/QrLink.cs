using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RiftgateClient
{
    // Riftgate 用 QR コードの中身（RG1:…）。Android の友達用アプリの「QR コードを読み取る」で読める。
    // 作り方はホストの PC（src/QrLink.cs）と同じ（直すときは、ホスト・この PC・Android の 3 つとも直す）。
    // リンクの値だけを詰めて暗号化し、QR がいちばん効率よく入れられる英数字（Base45）にする（点が粗くなり、カメラで読みやすい）。
    // 暗号の鍵は暗号化リンク（riftgate://）と同じ（見ただけで IP がわからないようにするためのもの。アプリを持っていれば戻せる）
    static class QrLink
    {
        public const string Prefix = "RG1:";
        const byte Format = 2;   // riftgate://（1）と区別する
        const string B45 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";
        static readonly string[] Fps = { "chrome", "firefox", "safari", "edge", "ios", "android", "random", "randomized", "360", "qq" };

        static byte[] FromB64Url(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
        }

        static byte[] Hex(string h)
        {
            var b = new byte[h.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(h.Substring(i * 2, 2), 16);
            return b;
        }

        static void Bytes(Stream s, byte[] b) { if (b.Length > 255) throw new Exception("too long"); s.WriteByte((byte)b.Length); s.Write(b, 0, b.Length); }

        // 友達からもらったリンク（riftgate:// または vless://）から作る。形がおかしければ null（そのときは QR を出さない）
        public static string FromSaved(string saved)
        {
            if (string.IsNullOrWhiteSpace(saved)) return null;
            var text = saved.Trim();
            if (text.IndexOf(LinkCrypt.Scheme, StringComparison.OrdinalIgnoreCase) >= 0) text = LinkCrypt.Decode(text);
            if (text == null) return null;
            int start = text.IndexOf("vless://", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;
            text = text.Substring(start).Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
            return VlessLink.Parse(text) == null ? null : Encode(text);   // つなげる形のリンクだけ
        }

        // vless://… のリンクから作る。形がおかしければ null
        public static string Encode(string vlessLink)
        {
            try
            {
                if (!vlessLink.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)) return null;
                var u = new Uri("http://" + vlessLink.Substring(8));
                var q = new System.Collections.Generic.Dictionary<string, string>();
                foreach (var kv in u.Query.TrimStart('?').Split('&'))
                {
                    var p = kv.Split(new[] { '=' }, 2);
                    if (p.Length == 2) q[p[0]] = Uri.UnescapeDataString(p[1]);
                }
                var id = Guid.Parse(Uri.UnescapeDataString(u.UserInfo)).ToString("N");
                var body = new MemoryStream();
                body.Write(Hex(id), 0, 16);
                var host = u.Host.Trim('[', ']');
                if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    body.WriteByte(4);
                    body.Write(ip.GetAddressBytes(), 0, 4);
                }
                else { body.WriteByte(0); Bytes(body, Encoding.ASCII.GetBytes(host)); }
                body.WriteByte((byte)(u.Port >> 8)); body.WriteByte((byte)u.Port);
                var pbk = FromB64Url(q["pbk"]);
                if (pbk.Length != 32) return null;
                body.Write(pbk, 0, 32);
                var sid = q.TryGetValue("sid", out var sd) ? sd : "";
                if (sid.Length % 2 != 0) return null;
                Bytes(body, Hex(sid));
                Bytes(body, Encoding.ASCII.GetBytes(q["sni"]));
                int fp = Array.IndexOf(Fps, q.TryGetValue("fp", out var f) ? f : "chrome");
                if (fp < 0) return null;
                bool vision = q.TryGetValue("flow", out var fl) && fl == "xtls-rprx-vision";
                body.WriteByte((byte)((vision ? 1 : 0) | (fp << 4)));
                // rk（更新の署名を確かめる公開鍵）：Windows の鍵の形（頭の 8 バイト + X + Y）のうち、X と Y だけ
                byte[] rk = q.TryGetValue("rk", out var r) ? FromB64Url(r) : null;
                if (rk != null && rk.Length == 72 && rk[0] == 0x45 && rk[1] == 0x43 && rk[2] == 0x53 && rk[3] == 0x31 && rk[4] == 32)
                {
                    var xy = new byte[64]; Buffer.BlockCopy(rk, 8, xy, 0, 64); Bytes(body, xy);
                }
                else body.WriteByte(0);
                // 名前（中継先として出す）。長すぎれば、文字の途中で切らないように縮める
                var name = Uri.UnescapeDataString(u.Fragment.TrimStart('#'));
                while (Encoding.UTF8.GetByteCount(name) > 48) name = name.Substring(0, name.Length - 1);
                Bytes(body, Encoding.UTF8.GetBytes(name));

                var plain = body.ToArray();
                var nonce = new byte[8];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
                var ct = Ctr(LinkCrypt.EncKey, nonce, plain);
                var all = new byte[1 + 8 + ct.Length + 8];
                all[0] = Format;
                Buffer.BlockCopy(nonce, 0, all, 1, 8);
                Buffer.BlockCopy(ct, 0, all, 9, ct.Length);
                byte[] mac;
                using (var h = new HMACSHA256(LinkCrypt.MacKey)) mac = h.ComputeHash(all, 0, 9 + ct.Length);
                Buffer.BlockCopy(mac, 0, all, 9 + ct.Length, 8);
                return Prefix + Base45(all);
            }
            catch { return null; }
        }

        // AES の CTR（数え上げの番号を暗号化して重ねる）。番号は nonce（8 バイト）+ 0 から数える 8 バイト
        static byte[] Ctr(byte[] key, byte[] nonce, byte[] data)
        {
            int blocks = (data.Length + 15) / 16;
            var ctr = new byte[blocks * 16];
            for (int n = 0; n < blocks; n++)
            {
                Buffer.BlockCopy(nonce, 0, ctr, n * 16, 8);
                for (int i = 0; i < 8; i++) ctr[n * 16 + 15 - i] = (byte)((long)n >> (8 * i));   // long で（int を 32 以上ずらすと、ずらす数が 0 に戻るため）
            }
            byte[] ks;
            using (var aes = Aes.Create())
            {
                aes.Key = key; aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None;
                using (var enc = aes.CreateEncryptor()) ks = enc.TransformFinalBlock(ctr, 0, ctr.Length);
            }
            var outp = new byte[data.Length];
            for (int i = 0; i < data.Length; i++) outp[i] = (byte)(data[i] ^ ks[i]);
            return outp;
        }

        // Base45（RFC 9285）：2 バイトを 3 文字に。QR の英数字モード（1 文字 5.5 ビット）にそのまま入る
        static string Base45(byte[] b)
        {
            var sb = new StringBuilder();
            for (int i = 0; i + 1 < b.Length; i += 2)
            {
                int n = b[i] * 256 + b[i + 1];
                sb.Append(B45[n % 45]).Append(B45[n / 45 % 45]).Append(B45[n / 2025]);
            }
            if (b.Length % 2 == 1) { int n = b[b.Length - 1]; sb.Append(B45[n % 45]).Append(B45[n / 45]); }
            return sb.ToString();
        }

        // exe と同じフォルダに、だれかが置いた QRCoder があるか（あれば Windows がそれを読んで動かしてしまうので、QR コードは作らない）
        public static string Planted()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var p in new[] { "QRCoder.dll", "QRCoder.exe", Path.Combine("QRCoder", "QRCoder.dll"), Path.Combine("QRCoder", "QRCoder.exe") })
                if (File.Exists(Path.Combine(dir, p))) return p;
            return null;
        }

        // QR コードの画像を、size ピクセル四方に収まる一番大きい大きさで作る（ホストと同じ。誤り訂正は M、余白は 2 点分）。
        // 先に Planted() で確かめてから呼ぶ（このメソッドを呼んだときに、はじめて QRCoder を読む）
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static Image Image(string text, int size)
        {
            using (var gen = new QRCoder.QRCodeGenerator())
            using (var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M))
            using (var qr = new QRCoder.QRCode(data))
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
    }
}
