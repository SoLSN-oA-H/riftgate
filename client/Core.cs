using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace RiftgateClient
{
    static class Paths
    {
        public static readonly string Data =
            Environment.GetEnvironmentVariable("RIFTGATE_CLIENT_DATA") is string d && d.Length > 0
                ? d
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RiftgateClient");
        public static string Bin => Path.Combine(Data, "bin");
        // 管理者として動くとき（全局モード）は、普通のユーザーが書き換えられない Program Files に xray.exe などを置く
        // （ユーザーのフォルダの exe を管理者として起動すると、すり替えられたときに乗っ取られるため）
        public static string SecureBin => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RiftgateClient");
        public static string SettingsFile => Path.Combine(Data, "settings.json");
        // 管理者として動くときは、ログを管理者だけのフォルダに書く（ユーザーのフォルダを管理者で消したり書いたりしない）
        public static string LogFile => Admin.IsElevated ? Path.Combine(SecureBin, "run", "app.log") : Path.Combine(Data, "app.log");
        public static void Ensure()
        {
            // 前の名前（HomeRelayClient）の保存場所があれば引き継ぐ
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRelayClient");
            if (!(Environment.GetEnvironmentVariable("RIFTGATE_CLIENT_DATA") is string d && d.Length > 0) && !Directory.Exists(Data) && Directory.Exists(old))
                try { Directory.Move(old, Data); } catch { }
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Bin);
        }
    }

    static class Json
    {
        static JavaScriptSerializer S() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        public static string Write(object o) => S().Serialize(o);
        public static T Read<T>(string s) => S().Deserialize<T>(s);
    }

    public class ProxyBackup
    {
        public int Enable { get; set; }
        public string Server { get; set; }
        public string Override { get; set; }
        public string AutoConfigUrl { get; set; }  // 自動構成スクリプト（PAC）。つないでいる間は外す
    }

    public class Settings
    {
        public string LinkProtected { get; set; }  // 友達からもらったリンク（DPAPI で暗号化。中に鍵が入っているため）
        public string Lang { get; set; }           // "zh" / "ja"
        public bool AutoConnect { get; set; }
        public bool Tun { get; set; }              // 全局モード：PC の全部のアプリの通信を中継に通す（管理者権限が必要）
        public string SkipSha { get; set; }        // 「前の版に戻す」で戻した版（自動ではもう入れない）
        public bool GameDirect { get; set; } = true; // ゲーム（VRChat）は中継を通さず直接つなぐ（加速器を使うとき）
        public int TunLeakLevel { get; set; } = 1;   // 全局モードで、前にうまくいった漏れ止めの段階（1 = DNS のポートを止める）
        public string VideoProtected { get; set; }   // ゲーム（VRChat）の動画用の ID（DPAPI で暗号化）。サーバーのお知らせ係から受け取る

        [ScriptIgnore]
        public string VideoUuid
        {
            get
            {
                if (string.IsNullOrEmpty(VideoProtected)) return null;
                try { var v = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(VideoProtected), null, DataProtectionScope.CurrentUser)); return Guid.TryParse(v, out _) ? v : null; }
                catch { return null; }
            }
            set
            {
                VideoProtected = string.IsNullOrEmpty(value) ? null
                    : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
            }
        }
        public int Port { get; set; }             // Windows のプロキシ設定に入れたポート（落ちたあとに戻すため）
        public ProxyBackup Backup { get; set; }    // つなぐ前の Windows のプロキシ設定

        [ScriptIgnore]
        public string Link
        {
            get
            {
                if (string.IsNullOrEmpty(LinkProtected)) return null;
                try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(LinkProtected), null, DataProtectionScope.CurrentUser)); }
                catch { return null; }
            }
            set
            {
                LinkProtected = string.IsNullOrEmpty(value) ? null
                    : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
            }
        }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(Paths.SettingsFile))
                    return Json.Read<Settings>(File.ReadAllText(Paths.SettingsFile, Encoding.UTF8)) ?? new Settings();
            }
            catch (Exception ex) { Log.Write("settings: " + ex.Message); }
            return new Settings();
        }

        public void Save()
        {
            var tmp = Paths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, Json.Write(this), new UTF8Encoding(false));
            if (File.Exists(Paths.SettingsFile)) File.Replace(tmp, Paths.SettingsFile, Paths.SettingsFile + ".bak");
            else File.Move(tmp, Paths.SettingsFile);
        }
    }

    static class Log
    {
        static readonly object Lock = new object();
        static bool cleaned;
        public static void Write(string msg)
        {
            lock (Lock)
            {
                try
                {
                    var fi = new FileInfo(Paths.LogFile);
                    if (fi.Exists && fi.Length > 1_000_000) File.Delete(Paths.LogFile);
                    else if (!cleaned && fi.Exists)
                    {
                        // 前の版が書いたログには IP がそのまま入っていることがあるので、最初の 1 回だけ伏せ直す
                        var old = File.ReadAllText(Paths.LogFile, Encoding.UTF8);
                        var masked = Mask(old);
                        if (masked != old) File.WriteAllText(Paths.LogFile, masked, Encoding.UTF8);
                    }
                    cleaned = true;
                    File.AppendAllText(Paths.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + Mask(msg) + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
        }

        // ログや画面に出す文から、IP アドレスを伏せる（友達がログやスクショを QQ / WeChat で送っても、サーバーの IP が流れないように）。
        // IPv4 は最後の数字だけ残す（例：*.*.*.68）。127.x と 0.0.0.0（この PC の中）と、版の数字（"updated to 1.9.6.0" など）はそのまま
        static readonly Regex V4 = new Regex(@"(?<!(update |updated to |version |[\d.]))\b(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\b(?!\.\d)", RegexOptions.Compiled);
        static readonly Regex V6 = new Regex(@"\[[0-9A-Fa-f:]*:[0-9A-Fa-f:]*\]", RegexOptions.Compiled);   // Xray が書く [IPv6]:ポート の形
        public static string Mask(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            s = V4.Replace(s, m => m.Groups[2].Value == "127" || m.Value == "0.0.0.0" ? m.Value : "*.*.*." + m.Groups[5].Value);
            return V6.Replace(s, "[IPv6]");
        }
    }

    // ---------- 言語（日本語の文をキーにした表） ----------
    static class L
    {
        public static string Lang = "zh";

        static readonly Dictionary<string, string> Zh = new Dictionary<string, string>
        {
            ["Riftgate"] = "Riftgate",   // 中国語でも名前は Riftgate のまま
            ["● 未接続"] = "● 未连接",
            ["● 接続中…"] = "● 正在连接…",
            ["● 接続しています"] = "● 已连接",
            ["● つながりません"] = "● 连接失败",
            ["友達からもらったリンクを貼り付けてください："] = "请粘贴朋友发给你的链接：",
            ["保存"] = "保存",
            ["リンクを変える"] = "更换链接",
            ["接続"] = "连接",
            ["切断"] = "断开",
            ["Windows の起動時に自動で接続"] = "开机自动连接",
            ["ログ"] = "日志",
            ["ゲーム動画（yt-dlp）：ふつう"] = "游戏视频（yt-dlp）：普通",
            ["ゲーム動画（yt-dlp）：友達の家、あと {0}"] = "游戏视频（yt-dlp）：朋友家，剩 {0}",
            ["ゲーム動画（yt-dlp）：送っています…"] = "游戏视频（yt-dlp）：正在发送…",
            ["ゲーム動画（yt-dlp）：順番待ち {0} 番、10 分以内"] = "游戏视频（yt-dlp）：排队第 {0} 位，10 分钟内",
            ["ゲーム動画（yt-dlp）：友達の家、あと {0}・待ちあり"] = "游戏视频（yt-dlp）：朋友家，剩 {0}·有人排队",
            ["ゲーム動画（yt-dlp）：切替中 {0}（最大 3 分）"] = "游戏视频（yt-dlp）：切换中 {0}（最多 3 分钟）",
            ["ゲーム動画（yt-dlp）：友達の PC が切れています"] = "游戏视频（yt-dlp）：朋友电脑没开，不能切换",
            ["{0} 時間"] = "{0} 小时",
            ["{0} 分"] = "{0} 分钟",
            ["友達の家の回線を使う：{0}"] = "走朋友家网络：{0}",
            ["ふつうに戻す"] = "恢复普通",
            ["この 1 時間に、あと {0} 回切り替えられます"] = "这一小时内还能切换 {0} 次",
            ["切り替えの回数を使い切りました（{0}後にまた使えます）"] = "切换次数已用完（{0}后可以再用）",
            ["切り替え中です。終わるまでお待ちください"] = "正在切换，请稍等",
            ["全局モードのときだけ効きます（VRChat の中の動画・yt-dlp）"] = "只在全局模式下有效（VRChat 里的视频 / yt-dlp）",
            ["切り替えられませんでした。少したってから、もう一度試してください。"] = "切换失败。请过一会儿再试。",
            ["開く"] = "打开",
            ["終了"] = "退出",
            ["ブラウザで YouTube などが見られます。"] = "已经可以正常使用了。",
            ["中国のサイトは中継を通さず、そのままつながります。"] = "关闭窗口后也会在右下角继续运行。",
            ["ボタンを押すとつながります。"] = "点击按钮即可连接。",
            ["サーバーにつながりませんでした。友達に、中継が動いているか聞いてください。"] = "连接失败。请联系朋友确认一下。",
            ["リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"] = "链接不正确（请粘贴以 riftgate:// 或 vless:// 开头的链接）。",
            ["中継先："] = "连接：",
            ["速さ："] = "延迟：",
            ["右下のアイコンで動き続けています。終了するときはアイコンを右クリック →「終了」。"] = "程序在右下角继续运行。要退出请右键点击图标 →「退出」。",
            ["切断して終了しますか？"] = "断开连接并退出吗？",
            ["前回、正しく終了しなかったので、Windows のプロキシ設定を元に戻しました。"] = "上次没有正常退出，已把网络设置恢复原样。",
            ["Riftgate はもう起動しています。"] = "Riftgate 已经在运行了。",
            ["自動起動の設定に失敗しました。"] = "设置开机自动启动失败。",
            ["速度テスト"] = "速度测试",
            ["測っています…（20 秒ほど）"] = "正在测试…（约 20 秒）",
            ["VPS まで"] = "到服务器",
            ["YouTube まで"] = "到网站",
            ["下り"] = "下载",
            ["測れませんでした"] = "测试失败",
            ["結果をコピー"] = "复制结果",
            ["コピーしました"] = "已复制",
            ["全部のアプリを通す（Discord・ゲーム。要管理者）"] = "全局模式（所有程序，需要管理员权限）",
            ["PC の全部のアプリ（Discord など）が中継を通ります。"] = "电脑上的所有程序都已连接。",
            ["管理者の許可がなかったので、全部のアプリを通すモードでは接続できませんでした。"] = "没有获得管理员权限，无法以全局模式连接。",
            ["全部のアプリを通すモードを始められませんでした。ログを見てください。"] = "无法启动全局模式。请查看日志。",
            ["このリンクはアップデートに対応していません。友達に新しいリンクをもらってください。"] = "这个链接不支持更新。请向朋友要一个新的链接。",
            ["管理者として起動したアカウントが違うので、全部のアプリを通すモードは使えません。自分のアカウントが管理者のときだけ使えます。"] = "以管理员身份启动的账户不是你自己的账户，所以无法使用全局模式。只有你的账户本身是管理员时才能使用。",
            ["● 更新を確認しています…"] = "● 正在检查更新…",
            ["● 新しい版に更新しています…"] = "● 正在更新…",
            ["少し時間がかかります。"] = "需要一点时间。",
            ["● 更新が必要です"] = "● 需要更新",
            ["新しい版があります。更新しないと使えません。"] = "有新版本，更新后才能使用。",
            ["更新"] = "更新",
            ["ゲームは直接つなぐ（加速器を使うとき）"] = "游戏直连（用加速器时勾选）",
            ["ゲームは直接つなぐ（全局モードの間は効きません）"] = "游戏直连（全局模式时无效）",
            ["今月の使用量："] = "本月已用：",
            ["時点"] = "更新",
            ["アップデート"] = "检查更新",
            ["アップデート（新しい版あり）"] = "更新（有新版本）",
            ["確認しています…"] = "正在检查…",
            ["最新版です"] = "已经是最新版本",
            ["新しい版を確認できませんでした。サーバーにつながるか確かめてください。"] = "无法检查新版本。请确认能连上服务器。",
            ["新しい版をダウンロードできませんでした。"] = "新版本下载失败。",
            ["新しい版に更新します。いったん切断して、自動でつなぎ直します。"] = "将更新到新版本。会先断开，然后自动重新连接。",
            ["新しい版に更新します。"] = "将更新到新版本。",
            ["更新に失敗しました。"] = "更新失败。",
            ["前の版に戻す"] = "恢复到旧版本",
            ["前の版に戻します。"] = "将恢复到旧版本。",
            ["今の版："] = "当前版本：",
            ["新しい版："] = "新版本：",
        };

        public static string T(string ja) => Lang == "zh" && Zh.TryGetValue(ja, out var s) ? s : ja;

        public static string DefaultLang() =>
            CultureInfo.CurrentUICulture.Name.StartsWith("ja", StringComparison.OrdinalIgnoreCase) ? "ja" : "zh";

        public static string FontName => Lang == "zh" ? "Microsoft YaHei UI" : "Yu Gothic UI";
    }

    // ---------- 暗号化リンク（riftgate://…）を元の vless:// に戻す ----------
    // ホストの Riftgate が作る。WeChat などの自動チェックに vless:// や IP が見えないようにするためのもの（難読化）
    static class LinkCrypt
    {
        public const string Scheme = "riftgate://";
        static readonly byte[] EncKey = { 0x1F, 0x4D, 0xD7, 0xD9, 0x87, 0xB7, 0x4D, 0x87, 0xE9, 0xED, 0xFA, 0x66, 0xC7, 0xA8, 0x1D, 0xD0, 0xA3, 0x66, 0x24, 0x0C, 0x24, 0xF7, 0x90, 0xFA, 0xCC, 0x03, 0x40, 0x6F, 0x5F, 0x72, 0xB7, 0xCC };
        static readonly byte[] MacKey = { 0x2D, 0x8A, 0x8B, 0x30, 0x11, 0x1F, 0x1F, 0x39, 0xFD, 0x23, 0xE9, 0x30, 0xDC, 0x63, 0x8A, 0x13, 0xD9, 0x13, 0x83, 0x2C, 0x10, 0x2A, 0x11, 0x15, 0x28, 0x4F, 0x28, 0xF0, 0xA3, 0xEB, 0x88, 0x82 };

        // 文章の中から riftgate://… を探して元のリンクに戻す。無い・壊れているときは null
        public static string Decode(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(text, @"riftgate://([A-Za-z0-9_-]{40,4000})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            try
            {
                var s = m.Groups[1].Value.Replace('-', '+').Replace('_', '/');
                var all = Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
                if (all.Length < 1 + 16 + 16 + 16 || all[0] != 1) return null;
                int bodyLen = all.Length - 16;
                byte[] mac;
                using (var h = new HMACSHA256(MacKey)) mac = h.ComputeHash(all, 0, bodyLen);
                int diff = 0;
                for (int i = 0; i < 16; i++) diff |= mac[i] ^ all[bodyLen + i];
                if (diff != 0) return null;
                var iv = new byte[16];
                Buffer.BlockCopy(all, 1, iv, 0, 16);
                byte[] plain;
                using (var aes = Aes.Create())
                {
                    aes.Key = EncKey; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                    using (var dec = aes.CreateDecryptor()) plain = dec.TransformFinalBlock(all, 17, bodyLen - 17);
                }
                using (var z = new System.IO.Compression.DeflateStream(new MemoryStream(plain), System.IO.Compression.CompressionMode.Decompress))
                using (var r = new StreamReader(z, Encoding.UTF8))
                {
                    var buf = new char[8192];
                    int n = r.ReadBlock(buf, 0, buf.Length);
                    var link = new string(buf, 0, n);
                    return link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ? link : null;
                }
            }
            catch { return null; }
        }
    }

    // ---------- 友達からもらうリンク ----------
    class VlessLink
    {
        public string Id, Host, Flow, Sni, Fp, Pbk, Sid, Name, Security, Type;
        public string Rk;   // 更新の署名を確かめる公開鍵（無ければ、アップデートは使えない）
        public int Port;
        static readonly string[] Fingerprints = { "chrome", "firefox", "safari", "edge", "ios", "android", "random", "randomized", "360", "qq" };

        // 中継サーバーを IP に置き換えた写し（全局モードでは、つなぐ前に名前解決しておく。TUN の DNS を通って輪にならないように）
        public VlessLink WithHost(string ip) { var c = (VlessLink)MemberwiseClone(); c.Host = ip; return c; }

        public static VlessLink Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text.Trim();
            // 暗号化リンクなら、元のリンクに戻してから読む
            if (text.IndexOf(LinkCrypt.Scheme, StringComparison.OrdinalIgnoreCase) >= 0) text = LinkCrypt.Decode(text);
            if (text == null) return null;
            int start = text.IndexOf("vless://", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;
            text = text.Substring(start).Split(new[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
            try
            {
                var u = new Uri("http://" + text.Substring("vless://".Length));
                var q = new Dictionary<string, string>();
                foreach (var kv in u.Query.TrimStart('?').Split('&'))
                {
                    var p = kv.Split(new[] { '=' }, 2);
                    if (p.Length == 2) q[p[0]] = Uri.UnescapeDataString(p[1]);
                }
                var l = new VlessLink
                {
                    Id = Uri.UnescapeDataString(u.UserInfo),
                    Host = u.Host.Trim('[', ']'),
                    Port = u.Port,
                    Flow = q.TryGetValue("flow", out var f) ? f : "",
                    Security = q.TryGetValue("security", out var sec) ? sec : "",
                    Sni = q.TryGetValue("sni", out var sni) ? sni : "",
                    Fp = q.TryGetValue("fp", out var fp) ? fp : "chrome",
                    Pbk = q.TryGetValue("pbk", out var pbk) ? pbk : "",
                    Sid = q.TryGetValue("sid", out var sid) ? sid : "",
                    Type = q.TryGetValue("type", out var ty) ? ty : "tcp",
                    Rk = q.TryGetValue("rk", out var rk) && System.Text.RegularExpressions.Regex.IsMatch(rk, "^[A-Za-z0-9_-]{90,100}$") ? rk : null,
                    Name = Uri.UnescapeDataString(u.Fragment.TrimStart('#')),
                };
                // 想定どおりの形のリンクだけ受け付ける（おかしな値を Xray に渡さない）
                bool hasPort = System.Text.RegularExpressions.Regex.IsMatch(text, @"@[^/?#]*:\d+");
                if (!hasPort || !Guid.TryParse(l.Id, out _) || l.Security != "reality" || l.Type != "tcp") return null;
                if (l.Flow != "" && l.Flow != "xtls-rprx-vision") return null;
                if (Array.IndexOf(Fingerprints, l.Fp) < 0) return null;
                if (!System.Text.RegularExpressions.Regex.IsMatch(l.Sni, @"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$")) return null;
                if (!System.Text.RegularExpressions.Regex.IsMatch(l.Pbk, @"^[A-Za-z0-9_-]{43}$")) return null;
                if (!System.Text.RegularExpressions.Regex.IsMatch(l.Sid, @"^[0-9a-fA-F]{0,16}$")) return null;
                if (l.Port < 1 || l.Port > 65535 || l.Host.Length == 0) return null;
                if (l.Name.Length > 64) l.Name = l.Name.Substring(0, 64);
                return l;
            }
            catch { return null; }
        }
    }

    // ---------- Xray ----------
    static class Admin
    {
        public static readonly bool IsElevated = Check();
        static bool Check()
        {
            try { using (var id = System.Security.Principal.WindowsIdentity.GetCurrent()) return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }

    static class Xray
    {
        // 管理者のときは Program Files（普通のユーザーは書き換えられない）、そうでなければ自分のフォルダ
        public static string Dir => Admin.IsElevated ? Paths.SecureBin : Paths.Bin;
        public static string Exe => Path.Combine(Dir, "xray.exe");
        public const int PreferredHttpPort = 10870;  // Windows のプロキシ設定に入れる（空いていなければ別の空きポート）
        const string TunName = "Riftgate";
        const string TunGateway = "198.18.0.1/30";    // 仮想ネットワークカードのアドレス（家の LAN とぶつかりにくい範囲）
        const string TunDns = "198.18.0.2";           // Windows の DNS をここに向け、Xray が中継の先で名前解決する
        const string TunGateway6 = "fdfe:dcba:9876::1/126";   // IPv6 も TUN に入れて止めるためのアドレス

        // 埋め込んだ xray.exe・地図データ（管理者のときは wintun.dll も）を展開する（中身が違えば上書き）
        public static void Ensure()
        {
            Directory.CreateDirectory(Dir);
            var names = new List<string> { "xray.exe", "geoip.dat", "geosite.dat" };
            if (Admin.IsElevated) names.Add("wintun.dll");
            foreach (var name in names)
            {
                using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("bin." + name))
                {
                    var bytes = new byte[st.Length];
                    int read = 0;
                    while (read < bytes.Length) read += st.Read(bytes, read, bytes.Length - read);
                    var path = Path.Combine(Dir, name);
                    if (File.Exists(path) && Sha(File.ReadAllBytes(path)) == Sha(bytes)) continue;
                    KillStale();
                    File.WriteAllBytes(path, bytes);
                }
            }
        }

        static string Sha(byte[] b) { using (var s = SHA256.Create()) return Convert.ToBase64String(s.ComputeHash(b)); }

        public static void KillStale()
        {
            foreach (var p in Process.GetProcessesByName("xray"))
            {
                try { if (string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); } }
                catch { }
            }
        }

        static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        static object Proxy(VlessLink l, string tag = "proxy", string id = null) => D("tag", tag, "protocol", "vless",
            "settings", D("address", l.Host, "port", l.Port, "id", id ?? l.Id, "flow", l.Flow, "encryption", "none"),
            "streamSettings", D("network", l.Type, "security", "reality",
                "realitySettings", D("serverName", l.Sni, "fingerprint", l.Fp, "password", l.Pbk, "shortId", l.Sid)));

        // ゲーム（VRChat）の中の動画：VRChat 本体と yt-dlp からの YouTube の通信だけを「動画用の ID」で送る。
        // サーバーは、この ID の YouTube だけを（「ゲームの動画を家から出す」のとき）ホストの家から出す。
        // 本人のブラウザの YouTube（Google にログインしていることがある）は、これまでどおり普通の ID で送る
        static readonly string[] VideoApps = { "VRChat.exe", "yt-dlp.exe" };
        static readonly string[] YouTubeDomains = { "domain:youtube.com", "domain:youtu.be", "domain:youtube-nocookie.com", "domain:googlevideo.com", "domain:ytimg.com", "domain:ggpht.com", "domain:youtubei.googleapis.com", "domain:youtube.googleapis.com" };

        static List<object> VideoOutbound(VlessLink l, string videoUuid) =>
            Guid.TryParse(videoUuid, out var g) && g.ToString() != l.Id ? new List<object> { Proxy(l, "proxy-video", g.ToString()) } : new List<object>();

        static List<object> VideoRule(string videoUuid) =>
            Guid.TryParse(videoUuid, out _) ? new List<object> { D("process", VideoApps, "domain", YouTubeDomains, "outboundTag", "proxy-video") } : new List<object>();

        static object HttpIn(int httpPort) => D("tag", "http", "listen", "127.0.0.1", "port", httpPort, "protocol", "http",
            "sniffing", D("enabled", true, "destOverride", new[] { "http", "tls" }, "routeOnly", true));

        // 中国のサイトと家の中の通信は中継を通さない（速いし、中継の通信量も減らない）
        // ゲーム（VRChat）の通信先。中継を通さず直接つなぐ（本人の加速器が効くように。中継の通信量も減らない）
        static readonly string[] GameDomains = { "vrchat.com", "vrchat.cloud", "vrchat.net", "vrcdn.cloud", "vrcdn.live", "vrcdn.video", "exitgames.com", "photonengine.io", "photonengine.com" };
        // Windows のプロキシ設定の「プロキシを使わない宛先」用（末尾は ;）
        public static string GameBypassHosts => string.Concat(GameDomains.Select(d => d + ";*." + d + ";"));

        // QQ・WeChat などは、必ず本人の本当の IP から出す（日本の IP から見えると、いつもと違う場所からのログインとして怪しまれるため）。
        // exe の名前は大文字・小文字を区別するので、よくある書き方を並べる
        static readonly string[] RealIpApps =
        {
            "QQ.exe", "qq.exe", "QQProtect.exe", "TIM.exe", "QQNT.exe",
            "WeChat.exe", "Weixin.exe", "WeChatAppEx.exe", "WeChatOCR.exe", "WeChatPlayer.exe", "WXWork.exe", "wechat.exe", "weixin.exe",
        };

        static readonly object[] CnDirect =
        {
            D("process", RealIpApps, "outboundTag", "direct"),
            D("domain", new[] { "geosite:tencent" }, "outboundTag", "direct"),
            D("domain", new[] { "geosite:cn", "geosite:private" }, "outboundTag", "direct"),
            D("ip", new[] { "geoip:cn", "geoip:private" }, "outboundTag", "direct"),
            // ゲームの通信先は、ここでは直接つながない（Riftgate が直接つなぐと加速器が効かず、中国からは止まることがある）。
            // Windows の「プロキシを使わない宛先」でゲーム本体に直接つながせ、それでも来たものは中継を通す
        };

        // ふつうのモード：Windows のプロキシ設定に従うアプリ（ブラウザなど）だけ
        public static string Config(VlessLink l, int httpPort, int socksPort, string videoUuid = null)
        {
            var outbounds = new List<object> { Proxy(l), D("tag", "direct", "protocol", "freedom"), D("tag", "block", "protocol", "blackhole") };
            outbounds.AddRange(VideoOutbound(l, videoUuid));
            var rules = VideoRule(videoUuid);
            rules.AddRange(CnDirect);
            return Json.Write(D(
                "log", D("loglevel", "error", "access", "none"),
                "inbounds", new[]
                {
                    HttpIn(httpPort),
                    D("tag", "socks", "listen", "127.0.0.1", "port", socksPort, "protocol", "socks", "settings", D("udp", true),
                      "sniffing", D("enabled", true, "destOverride", new[] { "http", "tls", "quic" }, "routeOnly", true)),
                },
                "outbounds", outbounds,
                // サイト名をこの PC で名前解決しない（AsIs）：見ようとしているサイト名が、地元の DNS に漏れないように
                "routing", D("domainStrategy", "AsIs", "rules", rules)));
        }

        // 全局モード：仮想ネットワークカード（TUN）を作り、PC の全部の通信（UDP も）を中継に通す。管理者権限が必要。
        // ・Xray 自身の通信は本物のネットワークカードから出す（autoOutboundsInterface。中継へのつなぎ直しで輪にならない）
        // ・Windows の DNS は TUN の中の 198.18.0.2 に向け、Xray が中継の先（1.1.1.1 など）で名前解決する。
        //   中国のサイト名だけは中国の DNS（223.5.5.5）で直接
        // ・TUN を通らない DNS と IPv6 は、Windows のファイアウォール機能（WFP）で止める（漏れ防止）。
        //   この止め方は Xray が終われば（落ちても）Windows が自動で外す
        // leakLevel：0 = DNS 全部（53・853・Windows の DNS クライアント）と IPv6 を WFP で止める、
        //            1 = DNS のポート（53・853）だけを止める、2 = WFP を使わない。
        // ほかのソフト（加速器・セキュリティソフトなど）の WFP とぶつかって始められないとき、順に弱めてやり直す。
        // 弱めても漏れにくいよう、サイト名は中継の先で引き直す（routeOnly にしない。地元の DNS の嘘の答えに引っぱられない）
        public static readonly string[][] LeakLevels = { new[] { "dns", "misconfigtun" }, new[] { "53", "853", "misconfigtun" }, null };

        public static string TunConfig(VlessLink l, int httpPort, int leakLevel = 0, string videoUuid = null)
        {
            bool hostIsIp = IPAddress.TryParse(l.Host, out _);
            var rules = new List<object>
            {
                D("inboundTag", new[] { "tun" }, "port", "53", "outboundTag", "dns-out"),
                D("inboundTag", new[] { "dns-internal" }, "ip", new[] { "223.5.5.5" }, "outboundTag", "direct"),
                D("inboundTag", new[] { "dns-internal" }, "outboundTag", "proxy"),
                // IPv6 も TUN に入れて、ここで止める（中継は IPv4 だけ。TUN の外の IPv6 で直接つながって中国の検閲に見えないように）。
                // 止めるとアプリはすぐ IPv4 でつなぎ直す
                D("inboundTag", new[] { "tun" }, "ip", new[] { "::/0" }, "outboundTag", "block"),
                // 中継サーバーそのものへの通信（速度テストの往復時間など）は直接
                hostIsIp ? D("ip", new[] { l.Host }, "outboundTag", "direct") : D("domain", new[] { "full:" + l.Host }, "outboundTag", "direct"),
            };
            rules.AddRange(VideoRule(videoUuid));
            rules.AddRange(CnDirect);
            var outbounds = new List<object> { Proxy(l), D("tag", "direct", "protocol", "freedom", "settings", D("domainStrategy", "UseIPv4")),
                                               D("tag", "block", "protocol", "blackhole"), D("tag", "dns-out", "protocol", "dns") };
            outbounds.AddRange(VideoOutbound(l, videoUuid));
            var tunSettings = D("name", TunName, "desc", TunName, "MTU", 1500,
                                "gateway", new[] { TunGateway, TunGateway6 }, "DNS", new[] { TunDns },
                                "autoSystemRoutingTable", new[] { "0.0.0.0/0", "::/0" },
                                "autoOutboundsInterface", "auto");
            var leak = LeakLevels[Math.Max(0, Math.Min(LeakLevels.Length - 1, leakLevel))];
            if (leak != null) tunSettings["autoSystemWfpBlockLeak"] = leak;
            return Json.Write(D(
                "log", D("loglevel", "error", "access", "none"),
                "dns", D("tag", "dns-internal", "queryStrategy", "UseIPv4", "servers", new object[]
                {
                    D("address", "223.5.5.5", "domains", new[] { "geosite:cn" }, "skipFallback", true),
                    "1.1.1.1",
                    "8.8.8.8",
                }),
                "inbounds", new object[]
                {
                    HttpIn(httpPort),   // 接続の確認と速度テスト用（この PC の中だけ）
                    D("tag", "tun", "protocol", "tun", "settings", tunSettings,
                      "sniffing", D("enabled", true, "destOverride", new[] { "http", "tls", "quic" }, "routeOnly", false)),
                },
                // 直接つなぐときの名前解決は Xray の DNS（中国のサイトは 223.5.5.5）で行う
                "outbounds", outbounds,
                "routing", D("domainStrategy", "AsIs", "rules", rules)));
        }
    }

    // アプリが落ちても xray を道連れにする（Job オブジェクト）、xray を行儀よく止める（Ctrl+C を送る）
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimit
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct IoCounters { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimit
        {
            public BasicLimit Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr attr, string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtendedLimit info, int len);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GenerateConsoleCtrlEvent(uint ev, uint group);

        static IntPtr job = IntPtr.Zero;
        static readonly object Lock = new object();

        // Ctrl+C を送っている最中に起動すると「Ctrl+C を無視する」設定を引き継いでしまうので、順番にする
        public static void Start(Process p) { lock (Lock) p.Start(); }

        // このアプリが終わる（落ちる・強制終了される）と、中の xray も Windows が必ず終わらせる
        public static void KillWithUs(Process p)
        {
            lock (Lock)
            {
                try
                {
                    if (job == IntPtr.Zero)
                    {
                        var j = CreateJobObject(IntPtr.Zero, null);
                        if (j == IntPtr.Zero) return;
                        var info = new ExtendedLimit();
                        info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        if (!SetInformationJobObject(j, 9, ref info, Marshal.SizeOf(typeof(ExtendedLimit)))) return;
                        job = j;
                    }
                    if (!AssignProcessToJobObject(job, p.Handle)) Log.Write("job: " + Marshal.GetLastWin32Error());
                }
                catch (Exception ex) { Log.Write("job: " + ex.Message); }
            }
        }

        // xray に Ctrl+C を送って、自分で後片付け（ルート・DNS・仮想ネットワークカード）をしてから終わってもらう
        public static bool StopGracefully(Process p, int waitMs)
        {
            lock (Lock)
            {
                bool attached = false;
                try
                {
                    FreeConsole();
                    if (!AttachConsole((uint)p.Id)) return false;
                    attached = true;
                    // 自分は Ctrl+C を無視する（できなければ送らない。送ると自分も終わってしまう）
                    if (!SetConsoleCtrlHandler(IntPtr.Zero, true)) return false;
                    if (!GenerateConsoleCtrlEvent(0, 0)) return false;
                    return p.WaitForExit(waitMs);
                }
                catch { return false; }
                finally
                {
                    if (attached) FreeConsole();
                    SetConsoleCtrlHandler(IntPtr.Zero, false);  // 戻さないと、次に起動する xray も Ctrl+C を無視してしまう
                }
            }
        }
    }

    class XrayProcess : IDisposable
    {
        Process proc;
        public bool Running => proc != null && !proc.HasExited;
        public volatile string LastError;   // 最後に Xray が出したエラー（全局モードのやり直しの判断に使う）

        // 設定ファイル（鍵入り）は、本人だけ（管理者のときは管理者だけ）が読める場所に書き、Xray が読んだら消す。
        // 標準入力で渡さないのは、.NET Framework が環境によって先頭に BOM を付けてしまい、Xray が読めないため
        public static string ConfigFile => Path.Combine(Admin.IsElevated ? Path.Combine(Paths.SecureBin, "run") : Paths.Data, "config.json");

        public static void DeleteConfig() { try { File.Delete(ConfigFile); } catch { } }

        public static void PrepareConfigDir()
        {
            if (!Admin.IsElevated) return;
            // Program Files の中に、SYSTEM と管理者だけが読み書きできるフォルダを作る（普通のユーザーには読めない・すり替えられない）
            var dir = Path.GetDirectoryName(ConfigFile);
            var sec = new System.Security.AccessControl.DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
                sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(sid, null),
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            if (Directory.Exists(dir)) Directory.SetAccessControl(dir, sec);
            else Directory.CreateDirectory(dir, sec);
        }

        public void Start(string json)
        {
            Stop();
            PrepareConfigDir();
            File.WriteAllText(ConfigFile, json, new UTF8Encoding(false));
            var psi = new ProcessStartInfo(Xray.Exe, "run -c \"" + ConfigFile + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Xray.Dir,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["XRAY_LOCATION_ASSET"] = Xray.Dir;
            proc = new Process { StartInfo = psi };
            // ログにはエラーだけ（見たサイトなどを残さない。TUN の「外への通信を止めた」行には行き先が入るので残さない）
            DataReceivedEventHandler h = (s, e) =>
            {
                if (e.Data == null || e.Data.Contains("blocked") || e.Data.Contains("accepted")) return;
                if (e.Data.Contains("[Error]") || e.Data.StartsWith("Failed") || e.Data.StartsWith("panic")) { LastError = e.Data; Log.Write("[xray] " + e.Data); }
            };
            LastError = null;
            proc.OutputDataReceived += h;
            proc.ErrorDataReceived += h;
            Native.Start(proc);
            Native.KillWithUs(proc);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            // Xray は起動してすぐに設定を読む。読み終わるのを少し待ってから消す
            System.Threading.Thread.Sleep(1000);
            DeleteConfig();
        }

        public void Stop()
        {
            if (proc == null) return;
            try
            {
                if (!proc.HasExited)
                {
                    if (Native.StopGracefully(proc, 5000)) Log.Write("xray stopped");
                    else { proc.Kill(); proc.WaitForExit(3000); Log.Write("xray killed"); }
                }
            }
            catch { }
            proc.Dispose();
            proc = null;
        }

        public void Dispose() => Stop();
    }

    // ---------- Windows のプロキシ設定 ----------
    static class SysProxy
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        public static string Addr(int port) => "127.0.0.1:" + port;
        // テスト用：Windows の設定を変えない
        public static bool Disabled => Environment.GetEnvironmentVariable("RIFTGATE_CLIENT_NO_SYSPROXY") == "1";
        // 中継を通さない宛先。家の中のアドレスと、gameDirect のときはゲーム（VRChat）の通信先も：
        // 加速器を使うときは、ゲーム本体が直接つなぐ方が速く、中継の通信量も減らない。
        // ただしゲームの中の動画（YouTube など）は見られなくなることがあるので、本人が切り替えられるようにする
        static string Bypass(bool gameDirect) => "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;169.254.*;" +
                              (gameDirect ? Xray.GameBypassHosts : "") + "<local>";

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr h, int option, IntPtr buf, int len);

        static void Notify()
        {
            InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // SETTINGS_CHANGED
            InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // REFRESH
        }

        public static ProxyBackup Read()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(Key))
                return new ProxyBackup
                {
                    Enable = Convert.ToInt32(k?.GetValue("ProxyEnable") ?? 0),
                    Server = k?.GetValue("ProxyServer") as string,
                    Override = k?.GetValue("ProxyOverride") as string,
                    AutoConfigUrl = k?.GetValue("AutoConfigURL") as string,
                };
        }

        // 今の Windows の設定が、このアプリが入れたものか
        public static bool IsOurs(int port)
        {
            if (port <= 0) return false;
            var cur = Read();
            return cur.Enable == 1 && cur.Server == Addr(port);
        }

        public static void Enable(int port, bool gameDirect)
        {
            if (Disabled) return;
            using (var k = Registry.CurrentUser.CreateSubKey(Key))
            {
                k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                k.SetValue("ProxyServer", Addr(port), RegistryValueKind.String);
                k.SetValue("ProxyOverride", Bypass(gameDirect), RegistryValueKind.String);
                k.DeleteValue("AutoConfigURL", false); // PAC があるとそちらが優先されて中継を通らないため、つないでいる間だけ外す
            }
            Notify();
        }

        // 元に戻す。ただし、つないでいる間にほかのアプリや本人が設定を変えていたら、そのままにする
        public static void Restore(ProxyBackup b, int port)
        {
            if (Disabled || !IsOurs(port)) return;
            using (var k = Registry.CurrentUser.CreateSubKey(Key))
            {
                if (b == null || b.Server == Addr(port))
                {
                    k.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                    if (b?.AutoConfigUrl != null) k.SetValue("AutoConfigURL", b.AutoConfigUrl, RegistryValueKind.String);
                }
                else
                {
                    k.SetValue("ProxyEnable", b.Enable, RegistryValueKind.DWord);
                    if (b.Server != null) k.SetValue("ProxyServer", b.Server, RegistryValueKind.String); else k.DeleteValue("ProxyServer", false);
                    if (b.Override != null) k.SetValue("ProxyOverride", b.Override, RegistryValueKind.String); else k.DeleteValue("ProxyOverride", false);
                    if (b.AutoConfigUrl != null) k.SetValue("AutoConfigURL", b.AutoConfigUrl, RegistryValueKind.String);
                }
            }
            Notify();
        }
    }

    // つないでいる間だけ「次の Windows 起動時にプロキシ設定を戻す」予約を入れておく（アプリが落ちても、再起動で必ず直るように）
    static class RestoreAtLogon
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
        const string Name = "RiftgateClientRestore";
        public static void Set(string exe)
        {
            if (SysProxy.Disabled) return;
            using (var k = Registry.CurrentUser.CreateSubKey(Key)) k.SetValue(Name, "\"" + exe + "\" --restore-only");
        }
        public static void Clear()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(Key)) k.DeleteValue(Name, false);
        }
    }

    // ---------- お知らせ係（サーバーの中。中継を通してだけ届く）：使用量と新しい版 ----------
    class UsageInfo
    {
        public long Used, Cap; public DateTime? Updated; public string Video;
        public DateTime? Home, Host, Now;
        public long Queue, Waiting;   // Queue：自分が順番待ちの何番目か（0 = 待っていない）、Waiting：順番待ちの人数
        public long Left = -1;        // この 1 時間に、あと何回出口を切り替えられるか（-1 = わからない）
        public DateTime? Reset;       // 使い切ったとき、また使える時刻（UTC）   // すべて UTC。Home：ゲームの動画を家から出す期限、Host：ホストの PC が最後に動いていた時刻、Now：サーバーの時刻
        public readonly DateTime Fetched = DateTime.UtcNow;
        // 今のサーバーの時刻（読んだときのサーバーの時刻 + それからたった時間。PC の時計がずれていても残り時間が合うように）
        public DateTime? ServerNow => Now is DateTime n ? n + (DateTime.UtcNow - Fetched) : (DateTime?)null;
        public bool HomeActive => Home is DateTime h && ServerNow is DateTime n && h > n;
        public bool HostOn => Host is DateTime h && Now is DateTime n && n - h < TimeSpan.FromMinutes(6);
    }
    class UpdateInfo { public Version Version; public string Sha; public long Size; }

    static class Info
    {
        const string Host = "http://info.riftgate";
        const long MaxSize = 300_000_000;

        public static Version Current => Assembly.GetExecutingAssembly().GetName().Version;
        // ウィンドウのタイトル。まだ試験中なので beta と版を出す（友達から送られたスクショで版がわかるように）
        public static string Title => L.T("Riftgate") + " " + Current.ToString(3) + " beta";
        public static string UpdateFile => Path.Combine(Path.GetDirectoryName(ClientForm.InstalledExe), "RiftgateClient.new.exe");
        public static string PrevFile => Path.Combine(Path.GetDirectoryName(ClientForm.InstalledExe), "RiftgateClient.prev.exe");
        public static string BadFile => Path.Combine(Path.GetDirectoryName(ClientForm.InstalledExe), "RiftgateClient.bad.exe");

        static HttpWebRequest Req(int port, string path, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(Host + path);
            req.Proxy = new WebProxy("127.0.0.1", port);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            return req;
        }

        static Dictionary<string, object> GetJson(int port, string path)
        {
            try
            {
                using (var res = (HttpWebResponse)Req(port, path, 15000).GetResponse())
                using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    var buf = new char[8192];
                    int n = r.ReadBlock(buf, 0, buf.Length);   // 小さい表だけ（大きすぎるものは読まない）
                    return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(new string(buf, 0, n));
                }
            }
            catch (Exception ex) { Log.Write("info " + path.Split('/')[1] + ": " + ex.Message); return null; }
        }

        static long Num(Dictionary<string, object> o, string k) =>
            o != null && o.TryGetValue(k, out var v) && v != null && long.TryParse(v.ToString(), out var n) && n >= 0 ? n : -1;

        public static UsageInfo Usage(int port, string uuid)
        {
            if (!Guid.TryParse(uuid, out var g)) return null;
            var o = GetJson(port, "/u/" + g.ToString());
            long used = Num(o, "used"), cap = Num(o, "cap");
            if (used < 0 || cap <= 0) return null;
            DateTime? upd = null;
            if (o.TryGetValue("updated", out var u) && DateTime.TryParse(u as string, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                upd = t.ToLocalTime();
            var video = o.TryGetValue("video", out var vv) && Guid.TryParse(vv as string, out var vg) && vg != g ? vg.ToString() : null;
            return new UsageInfo { Used = used, Cap = cap, Updated = upd, Video = video, Home = Utc(o, "home"), Host = Utc(o, "host"), Now = Utc(o, "now"), Queue = Math.Max(0, Num(o, "queue")), Waiting = Math.Max(0, Num(o, "waiting")),
                                   Left = o.ContainsKey("left") ? Num(o, "left") : -1, Reset = Utc(o, "reset") };
        }

        static DateTime? Utc(Dictionary<string, object> o, string k) =>
            o.TryGetValue(k, out var v) && v is string s && s.Length > 0 &&
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTime?)null;

        // 自分の出口を変えてもらう（minutes = 0 でふつうに戻す）。サーバーはお願いを置くだけで、実際に変えるのはホストの PC
        public static bool SetExit(int port, string uuid, int minutes)
        {
            if (!Guid.TryParse(uuid, out var g) || Array.IndexOf(new[] { 0, 30, 60, 180, 1440 }, minutes) < 0) return false;
            try
            {
                var req = Req(port, "/u/" + g.ToString() + "/exit/" + minutes, 15000);
                req.Method = "POST";
                req.ContentLength = 0;
                using (var res = (HttpWebResponse)req.GetResponse()) return res.StatusCode == HttpStatusCode.OK;
            }
            catch (Exception ex) { Log.Write("info exit: " + ex.Message); return false; }
        }

        // 版の数字は 4 つにそろえて比べる（1.2 と 1.2.0.0 を同じものとして扱う）
        public static Version Norm(Version v) => new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

        static byte[] FromB64Url(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
        }

        // 新しい版の情報。署名（友達のリンクに入っている、ホストの PC の公開鍵 rk）を確かめたものだけを返す。
        // サーバーが乗っ取られても、ホストの PC の鍵が無ければ偽の更新は作れない
        public static UpdateInfo Latest(int port, string rk)
        {
            if (rk == null) return null;
            var o = GetJson(port, "/client/version.json");
            if (o == null || !(o.TryGetValue("version", out var v) && Version.TryParse(v as string, out var ver))) return null;
            var sha = o.TryGetValue("sha256", out var s) ? s as string : null;
            var sig = o.TryGetValue("sig", out var g) ? g as string : null;
            long size = Num(o, "size");
            if (sha == null || !System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") || size <= 0 || size > MaxSize) return null;
            if (sig == null || !System.Text.RegularExpressions.Regex.IsMatch(sig, "^[A-Za-z0-9_-]{40,200}$")) { Log.Write("update: not signed"); return null; }
            try
            {
                var msg = Encoding.UTF8.GetBytes("riftgate-client-update\n" + v + "\n" + sha + "\n" + size);
                using (var key = CngKey.Import(FromB64Url(rk), CngKeyBlobFormat.EccPublicBlob))
                using (var ec = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 })
                    if (!ec.VerifyData(msg, FromB64Url(sig))) { Log.Write("update: bad signature"); return null; }
            }
            catch (Exception ex) { Log.Write("update: signature check failed: " + ex.Message); return null; }
            return new UpdateInfo { Version = Norm(ver), Sha = sha, Size = size };
        }

        public static bool IsNewer(UpdateInfo u) => u != null && u.Version > Norm(Current);

        static readonly object DownloadLock = new object();
        static readonly HashSet<string> Rejected = new HashSet<string>();   // 確かめに失敗したもの（同じものを何度もダウンロードしない）

        public static string FileSha(string path)
        {
            using (var h = SHA256.Create())
            using (var f = File.OpenRead(path))
                return BitConverter.ToString(h.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        }

        // ダウンロード済みの新しい版が、この情報どおりのものか
        public static bool Ready(UpdateInfo u)
        {
            try { return u != null && File.Exists(UpdateFile) && new FileInfo(UpdateFile).Length == u.Size && FileSha(UpdateFile) == u.Sha; }
            catch { return false; }
        }

        // 新しい版をダウンロードして、大きさ・SHA-256・中身（このアプリか）を確かめてから置く
        public static bool Download(int port, UpdateInfo u)
        {
            lock (DownloadLock) return DownloadCore(port, u);
        }

        static bool DownloadCore(int port, UpdateInfo u)
        {
            if (Ready(u)) return true;
            lock (Rejected) if (Rejected.Contains(u.Sha)) return false;
            var tmp = UpdateFile + ".part";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UpdateFile));
                using (var res = Req(port, "/client/RiftgateClient.exe", 30000).GetResponse())
                using (var st = res.GetResponseStream())
                using (var f = File.Create(tmp))
                {
                    var buf = new byte[65536];
                    long total = 0;
                    int n;
                    while ((n = st.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += n;
                        if (total > u.Size) throw new Exception("too large");
                        f.Write(buf, 0, n);
                    }
                }
                if (new FileInfo(tmp).Length != u.Size || FileSha(tmp) != u.Sha) throw new Exception("checksum mismatch");
                var name = AssemblyName.GetAssemblyName(tmp);
                if (name.Name != "RiftgateClient" || Norm(name.Version) != u.Version)
                {
                    lock (Rejected) Rejected.Add(u.Sha);
                    throw new Exception("not this app");
                }
                if (File.Exists(UpdateFile)) File.Delete(UpdateFile);
                File.Move(tmp, UpdateFile);
                Log.Write("downloaded update " + u.Version);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("update download: " + ex.Message);
                try { File.Delete(tmp); } catch { }
                return false;
            }
        }
    }

    static class Net
    {
        // 中継を通って YouTube に届くか。届けば往復の時間（ミリ秒）、だめなら -1
        public static int Test(int port)
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    int first;
                    try { first = Get204(port, "a"); }
                    catch (Exception ex)
                    {
                        // YouTube だけが通らない（サーバーの YouTube 用の出口の不調など）ときも、ほかが通れば「つながった」とする
                        Log.Write("test: youtube: " + ex.Message);
                        first = Get204(port, "g", "https://www.google.com/generate_204");
                    }
                    if (first < 0) continue;
                    // 1 回目は Xray が「どのアプリの通信か」を調べる準備で数秒かかることがあるので、
                    // つながったら、新しい接続でもう一度測った値を「延迟」にする（測れなければ 1 回目の値）
                    int second;
                    try { second = Get204(port, Guid.NewGuid().ToString()); } catch { second = -1; }
                    return second > 0 ? second : first;
                }
                catch (Exception ex) { Log.Write("test: " + ex.Message); System.Threading.Thread.Sleep(1500); }
            }
            return -1;
        }

        // group：.NET が接続を使い回さないように、測るたびに別の名前にする
        static int Get204(int port, string group, string url = "https://www.youtube.com/generate_204")
        {
            var sw = Stopwatch.StartNew();
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = new WebProxy("127.0.0.1", port);
            req.Timeout = 10000;
            req.ConnectionGroupName = group;
            req.KeepAlive = false;
            using (var res = (HttpWebResponse)req.GetResponse())
                return (int)res.StatusCode == 204 ? Math.Max(1, (int)sw.ElapsedMilliseconds) : -1;
        }

        // VPS までの往復時間（中継を通さず、VPS の 443 番に TCP でつなぐ時間）。3 回のうち一番速いもの
        [DllImport("iphlpapi.dll")] static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

        // 全局モードの準備ができたか：インターネット（8.8.8.8）への道が、仮想ネットワークカード（Riftgate）を通るようになったか
        public static bool WaitTunReady(Func<bool> running, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            System.Threading.Thread.Sleep(1500);
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (!running()) return false;
                try
                {
                    var tun = System.Linq.Enumerable.FirstOrDefault(System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces(),
                        n => n.Name == "Riftgate" || n.Description.StartsWith("Riftgate"));
                    if (tun != null && tun.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                        GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse("8.8.8.8").GetAddressBytes(), 0), out var idx) == 0 &&
                        idx == tun.GetIPProperties().GetIPv4Properties().Index)
                        return true;
                }
                catch { }
                System.Threading.Thread.Sleep(500);
            }
            return false;
        }

        // 全局モードでは、TUN の中の通信は Xray がすぐ返事をしてしまうので、本物のネットワークカードを指定して測る
        static int PhysicalIfIndex()
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback || ni.Name == "Riftgate" || ni.Description.StartsWith("Riftgate")) continue;
                var p = ni.GetIPProperties();
                if (!System.Linq.Enumerable.Any(p.GatewayAddresses, g =>g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
                try { return p.GetIPv4Properties().Index; } catch { }
            }
            return -1;
        }

        public static int TcpRtt(string host, int port, bool bypassTun = false)
        {
            int best = -1;
            int ifIndex = bypassTun ? PhysicalIfIndex() : -1;
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    using (var c = new TcpClient(AddressFamily.InterNetwork))
                    {
                        // IP_UNICAST_IF（31）：このネットワークカードから出す（値はネットワークのバイト順）
                        if (ifIndex > 0) c.Client.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(ifIndex));
                        var sw = Stopwatch.StartNew();
                        var t = c.ConnectAsync(host, port);
                        if (!t.Wait(5000) || !c.Connected) continue;
                        int ms = (int)sw.ElapsedMilliseconds;
                        if (best < 0 || ms < best) best = ms;
                    }
                }
                catch (Exception ex) { Log.Write("rtt: " + ex.GetBaseException().Message); }
            }
            return best;
        }

        // 中継を通って YouTube まで届く往復時間。最初の 1 回（接続の準備）を除いた 3 回のうち一番速いもの
        public static int RelayRtt(int port)
        {
            int best = -1;
            for (int i = 0; i < 4; i++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create("https://www.youtube.com/generate_204");
                    req.Proxy = new WebProxy("127.0.0.1", port);
                    req.Timeout = 10000;
                    var sw = Stopwatch.StartNew();
                    using (var res = (HttpWebResponse)req.GetResponse())
                    {
                        int ms = (int)sw.ElapsedMilliseconds;
                        if (i > 0 && (int)res.StatusCode == 204 && (best < 0 || ms < best)) best = ms;
                    }
                }
                catch (Exception ex) { Log.Write("relay rtt: " + ex.Message); }
            }
            return best;
        }

        // 中継を通したダウンロードの速さ（Mbps）。最大 bytes まで、最大 seconds 秒
        public static double DownloadMbps(int port, int bytes, int seconds)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("https://speed.cloudflare.com/__down?bytes=" + bytes);
                req.Proxy = new WebProxy("127.0.0.1", port);
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                using (var res = req.GetResponse())
                using (var st = res.GetResponseStream())
                {
                    var buf = new byte[65536];
                    long total = 0;
                    var sw = Stopwatch.StartNew();
                    int n;
                    while ((n = st.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += n;
                        if (sw.Elapsed.TotalSeconds > seconds) break;
                    }
                    double sec = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                    return total * 8 / sec / 1e6;
                }
            }
            catch (Exception ex) { Log.Write("speed: " + ex.Message); return -1; }
        }

        public static bool PortFree(int port)
        {
            try { var l = new TcpListener(IPAddress.Loopback, port); l.Start(); l.Stop(); return true; }
            catch { return false; }
        }

        public static int AnyFreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }
    }
}
