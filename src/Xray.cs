using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Riftgate
{
    static class XrayBin
    {
        public static string ExePath => Path.Combine(Paths.Bin, "xray.exe");

        // exe に埋め込んだ xray.exe を展開する（中身が違えば上書き）
        public static void Ensure()
        {
            using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("Riftgate.xray.exe"))
            {
                var bytes = new byte[st.Length];
                int read = 0;
                while (read < bytes.Length) { int n = st.Read(bytes, read, bytes.Length - read); if (n <= 0) throw new Exception(L.T("xray.exe の展開に失敗しました")); read += n; }
                var want = Sha256(bytes);
                if (File.Exists(ExePath) && Sha256(File.ReadAllBytes(ExePath)) == want) return;
                KillStale();
                File.WriteAllBytes(ExePath, bytes);
                if (Sha256(File.ReadAllBytes(ExePath)) != want) throw new Exception(L.T("xray.exe の展開に失敗しました"));
            }
        }

        static string Sha256(byte[] b)
        {
            using (var s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(b)).Replace("-", "");
        }

        // 前回の異常終了で残った xray を止める（このアプリの xray だけ）
        public static void KillStale()
        {
            foreach (var p in Process.GetProcessesByName("xray"))
            {
                try
                {
                    if (string.Equals(p.MainModule.FileName, ExePath, StringComparison.OrdinalIgnoreCase))
                    { p.Kill(); p.WaitForExit(3000); }
                }
                catch { }
            }
        }

        public static string RunCapture(string args)
        {
            var psi = new ProcessStartInfo(ExePath, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using (var p = Process.Start(psi))
            {
                // エラー出力は別に読む（順番に読むと、エラー出力がいっぱいになったときに xray と互いに待ち合って止まるため）
                var err = System.Threading.Tasks.Task.Run(() => p.StandardError.ReadToEnd());
                var o = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return o + err.Result;
            }
        }

        // WireGuard（WARP）用の鍵。形は普通の base64（44 文字）
        public static Tuple<string, string> GenerateWg()
        {
            var kp = GenerateKeyPair("wg");
            if (!IsWgKey(kp.Item1) || !IsWgKey(kp.Item2)) throw new Exception(L.T("WireGuard の鍵の作成に失敗しました"));
            return kp;
        }

        public static bool IsWgKey(string k) => k != null && System.Text.RegularExpressions.Regex.IsMatch(k, @"^[A-Za-z0-9+/]{43}=$");

        public static Tuple<string, string> GenerateX25519() => GenerateKeyPair("x25519");

        static Tuple<string, string> GenerateKeyPair(string cmd)
        {
            var o = RunCapture(cmd);
            string priv = null, pub = null;
            foreach (var raw in o.Split('\n'))
            {
                var l = raw.Trim();
                int i = l.IndexOf(':');
                if (i < 0) continue;
                var k = l.Substring(0, i).Trim(); var v = l.Substring(i + 1).Trim();
                if (k == "PrivateKey" || k == "Private key") priv = v;
                else if (k.StartsWith("Password") || k == "Public key") pub = v;
            }
            if (priv == null || pub == null) throw new Exception(L.T("鍵の作成に失敗しました（xray の出力の形が想定と違います）"));
            return Tuple.Create(priv, pub);
        }

        public static bool IsKey(string k) => k != null && System.Text.RegularExpressions.Regex.IsMatch(k, @"^[A-Za-z0-9_-]{43}$");

        public static string PublicKeyFrom(string privateKey)
        {
            if (!IsKey(privateKey)) throw new Exception(L.T("鍵の形が正しくありません"));
            var o = RunCapture("x25519 -i " + privateKey);
            foreach (var raw in o.Split('\n'))
            {
                var l = raw.Trim();
                int i = l.IndexOf(':');
                if (i > 0 && (l.StartsWith("Password") || l.StartsWith("Public key"))) return l.Substring(i + 1).Trim();
            }
            throw new Exception(L.T("公開鍵を作れませんでした: ") + o);
        }

        // 偽装先（REALITY の相手）を選ぶ。VPS の場所に近い大きなサイトの候補を、毎回ばらばらの順で試し、
        // VPS から TLS 1.3 でつながるものを使う（Xray が「止められやすい」と警告するサイトは入れていない）。
        // みんなが同じ相手を使うと見分けられやすいので、候補は多めにしてある
        public static string PickSni(string country, string continent, Func<string, bool> works)
        {
            string[] local;
            if (country == "JP") local = new[] { "www.nintendo.co.jp", "www.sony.jp", "www.yahoo.co.jp", "www.toyota.co.jp", "www.uniqlo.com", "www.muji.com", "www.nikon.co.jp", "www.canon.jp" };
            else if (country == "KR") local = new[] { "www.samsung.com", "www.lg.com", "www.hyundai.com", "www.kia.com" };
            else if (continent == "Europe") local = new[] { "www.bosch.com", "www.siemens.com", "www.ikea.com", "www.philips.com", "www.bmw.com", "www.adidas.com" };
            else if (continent == "North America" || continent == "South America") local = new[] { "www.nintendo.com", "www.amd.com", "www.nvidia.com", "www.intel.com", "www.dell.com", "www.hp.com" };
            else local = new[] { "www.samsung.com", "www.lg.com", "www.asus.com", "www.acer.com" };
            var rnd = new Random();
            var list = local.OrderBy(_ => rnd.Next()).Concat(new[] { "www.samsung.com", "www.nintendo.com", "www.amd.com" }.OrderBy(_ => rnd.Next())).Distinct();
            foreach (var host in list)
            {
                try
                {
                    if (works(host)) return host;
                    Log.Write(L.F("偽装先の候補 {0} は使えませんでした", host));
                }
                catch (Exception ex) { Log.Write(L.F("偽装先の確認に失敗（{0}）: {1}", host, ex.Message)); }
            }
            throw new Exception(L.T("偽装先に使えるサイトが見つかりませんでした。別の場所を選んでください。"));
        }

        public static string TestConfig(string json)
        {
            var f = Path.Combine(Paths.Data, "test-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(f, json, new UTF8Encoding(false));
            try
            {
                var o = RunCapture("run -test -c \"" + f + "\"");
                return o.Contains("Configuration OK") ? null : o;
            }
            finally { try { File.Delete(f); } catch { } }
        }

        public static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }
    }

    // xray を 1 つ動かす
    class XrayProcess : IDisposable
    {
        Process proc;
        readonly string name;
        public event Action<string> Output;
        public XrayProcess(string name) { this.name = name; }

        public bool Running => proc != null && !proc.HasExited;

        public void Start(string json)
        {
            Stop();
            var cfg = Path.Combine(Paths.Data, name + ".json");
            File.WriteAllText(cfg, json, new UTF8Encoding(false));
            var psi = new ProcessStartInfo(XrayBin.ExePath, "run -c \"" + cfg + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Paths.Bin,
            };
            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) Output?.Invoke(e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Output?.Invoke(e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }

        public void Stop()
        {
            if (proc == null) return;
            try { if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(3000); } } catch { }
            proc.Dispose();
            proc = null;
        }

        public void Dispose() => Stop();
    }

    static class XrayConfig
    {
        public const int Port = 443;
        public const int ApiPort = 10085;
        const string ReverseTag = "home";
        const string HomeInTag = "from-vps";

        static readonly string[] PrivateNets =
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
            "172.16.0.0/12", "192.0.0.0/24", "192.168.0.0/16", "198.18.0.0/15", "224.0.0.0/3",
            "::/128", "::1/128", "64:ff9b::/96", "2002::/16", "fc00::/7", "fe80::/10", "ff00::/8",
        };

        static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        static object RealityServer(Settings s) => D(
            "network", "tcp",
            "security", "reality",
            "realitySettings", D(
                "target", s.Sni + ":443",
                "serverNames", new[] { s.Sni },
                "privateKey", s.RealityPrivateKey,
                "shortIds", new[] { s.ShortId }));

        static object RealityClient(Settings s) => D(
            "network", "tcp",
            "security", "reality",
            "realitySettings", D(
                "serverName", s.Sni,
                "fingerprint", "chrome",
                "password", s.RealityPublicKey,
                "shortId", s.ShortId));

        // VPS 側：友達の接続を全部、家の PCへ流す
        public static string Server(Settings s, Server target)
        {
            var clients = new List<object>
            {
                D("id", s.BridgeUuid, "flow", "xtls-rprx-vision", "email", "bridge", "reverse", D("tag", ReverseTag)),
                D("id", s.SelfTestUuid, "flow", "xtls-rprx-vision", "email", "selftest"),
                D("id", s.SelfTestHomeUuid, "flow", "xtls-rprx-vision", "email", "selftest-home"),
            };
            // 今月の上限を超えた友達は入れない（＝つながらなくなる）
            foreach (var f in s.Friends.Where(f => !s.IsOver(f)))
            {
                clients.Add(D("id", f.Uuid, "flow", "xtls-rprx-vision", "email", f.Uuid));
                // ゲームの動画用の ID（通信量は友達の分として数える）
                if (Guid.TryParse(f.VideoUuid, out _) && f.VideoUuid != f.Uuid)
                    clients.Add(D("id", f.VideoUuid, "flow", "xtls-rprx-vision", "email", Friend.VideoPrefix + f.Uuid));
                // 登録したデバイスごとの ID（通信量は友達の分として数える）
                foreach (var d in Settings.DevicesOf(f))
                {
                    clients.Add(D("id", d.Id, "flow", "xtls-rprx-vision", "email", d.Email(f.Uuid)));
                    clients.Add(D("id", d.Video, "flow", "xtls-rprx-vision", "email", d.VideoEmail(f.Uuid)));
                }
            }

            return Json.Write(D(
                "log", D("loglevel", "error", "access", "none"),
                // 友達ごとの通信量を数える（VPS の中だけで読める）
                "stats", D(),
                "api", D("tag", "api", "listen", "127.0.0.1:" + ApiPort, "services", new[] { "StatsService", "HandlerService", "RoutingService" }),
                "policy", D("levels", D("0", D("statsUserUplink", true, "statsUserDownlink", true, "statsUserOnline", true)),   // Online：今つないでいる送り元の IP（国を決めるため）
                            // 出口（VPS／家）ごとの通信量も数える（どちらから出たか確かめるため）
                            "system", D("statsOutboundUplink", true, "statsOutboundDownlink", true)),
                "inbounds", new[] { D(
                    "tag", "in", "listen", "0.0.0.0", "port", Port, "protocol", "vless",
                    "settings", D("decryption", "none", "clients", clients),
                    "streamSettings", RealityServer(s),
                    // BitTorrent を見分けるため（宛先は変えない）
                    "sniffing", D("enabled", true, "destOverride", new[] { "http", "tls", "quic" }, "routeOnly", true)) },
                "outbounds", ServerOutbounds(s, target),
                "routing", D("rules", ServerRules(s, target?.Ip, target != null && target.InfoVersion >= CloudInit.DevicesInfoVersion))));
        }

        static List<object> ServerOutbounds(Settings s, Server target)
        {
            var list = new List<object>
            {
                D("tag", "block", "protocol", "blackhole"),
                // VPS から直接ネットへ。VPS の中や Vultr の管理用アドレス（169.254.169.254）には出さない
                D("tag", "direct", "protocol", "freedom",
                  "settings", D("finalRules", new object[] { D("action", "block", "ip", SelfAndPrivate(target?.Ip)), D("action", "allow") })),
                // info.riftgate への通信は、行き先のポートに関係なく、サーバーの中のお知らせ係（127.0.0.1）だけへ回す
                // （Xray は何も書かないと 127.0.0.1 宛てを止めるので、お知らせ係のポートだけをはっきり許し、ほかは止める）
                D("tag", "info", "protocol", "freedom",
                  "settings", D("redirect", "127.0.0.1:" + CloudInit.InfoPort,
                                "finalRules", new object[]
                                {
                                    D("action", "allow", "ip", new[] { "127.0.0.1/32" }, "port", CloudInit.InfoPort.ToString()),
                                    D("action", "block"),
                                })),
            };
            // Cloudflare WARP（YouTube の通信だけ。YouTube がデータセンターの IP を拒否することがあるため）
            if (s.HasWarp)
            {
                // VPS（Oracle など）は IPv6 が無いことが多い。WARP の入口は必ず IPv4 のアドレスで指定し、中も IPv4 で出す
                // （ForceIPv6v4 にすると入口の名前が IPv6 に引かれ、「network is unreachable」で YouTube が全部止まった）
                bool v6 = !string.IsNullOrEmpty(s.WarpAddress6);
                var addr = v6 ? new[] { s.WarpAddress + "/32", s.WarpAddress6 + "/128" } : new[] { s.WarpAddress + "/32" };
                list.Add(D("tag", WarpTag, "protocol", "wireguard",
                    "settings", D("secretKey", s.WarpPrivateKey, "address", addr,
                                  "peers", new[] { D("publicKey", s.WarpPeerPublicKey, "endpoint", WarpEndpointV4(s.WarpEndpoint)) },
                                  "reserved", s.WarpReserved.ToArray(), "mtu", 1280, "domainStrategy", "ForceIPv4")));
            }
            return list;
        }

        const string WarpTag = "warp";
        const string WarpFallbackV4 = "162.159.192.1";   // engage.cloudflareclient.com の IPv4（名前が引けないとき用）

        // WARP の入口を「IPv4 のアドレス:ポート」にする（名前なら IPv4 で引く。IPv6 の入口は使わない）
        static string WarpEndpointV4(string endpoint)
        {
            string host = endpoint ?? "", port = "2408";
            int c = host.LastIndexOf(':');
            if (c > 0 && !host.EndsWith("]") && int.TryParse(host.Substring(c + 1), out var p) && p > 0 && p < 65536) { port = p.ToString(); host = host.Substring(0, c); }
            host = host.Trim('[', ']');
            if (System.Net.IPAddress.TryParse(host, out var ip))
                return (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? ip.ToString() : WarpFallbackV4) + ":" + port;
            try
            {
                var v4 = System.Net.Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                if (v4 != null) return v4 + ":" + port;
            }
            catch (Exception ex) { Log.Write(L.T("WARP の入口の名前が引けません: ") + ex.Message); }
            return WarpFallbackV4 + ":" + port;
        }

        static List<string> SelfAndPrivate(string selfIp)
        {
            var l = new List<string>(PrivateNets);
            if (Ssh.ValidIp(selfIp)) l.Add(selfIp + "/32");
            return l;
        }

        // 出口の決まり：危ない通信は止める → 家から出す友達は家へ → ほかは VPS から
        public const string InfoHost = "info.riftgate";
        // サーバー用の設定の作り方の版。上げると、PC は次の読み取りのときにサーバーの設定を入れ直す
        public const int ServerConfigVersion = 10;   // 10：再起動せず設定を反映するための Xray API を有効にする。9：今つないでいる送り元の IP を数える（statsUserOnline）。8：前からいる友達は、デバイスを登録するまで招待の鍵のままで使える。7：上限のある友達の招待の鍵は、お知らせ係にしか届かない。 2：家から出すのは Web だけ、ほかは VPS から。3：家から出すのは YouTube だけ。4：YouTube は WARP から。5：家から出すのはゲームの動画用の ID だけ。6：WARP の入口を IPv4 に（IPv6 の無い VPS で止まらないように）

        // 「家から出す」で家から出す宛先（YouTube と、その動画・画像・API）
        static readonly string[] HomeDomains = { "youtube.com", "youtu.be", "youtube-nocookie.com", "googlevideo.com", "ytimg.com", "ggpht.com", "youtubei.googleapis.com", "youtube.googleapis.com" };

        static List<object> ServerRules(Settings s, string selfIp, bool devices)
        {
            var rules = new List<object>
            {
                // 友達のアプリが使用量と新しい版を読みに来る（家から出している友達も、ここだけはサーバーで答える）
                D("inboundTag", new[] { "in" }, "domain", new[] { "full:" + InfoHost }, "outboundTag", "info"),
            };
            // 上限のある友達の招待の鍵（リンクの ID）は、お知らせ係（登録・使用量・更新）にしか届かないようにする。
            // 1.3.0 から追加した友達ははじめから（リンクを回されても台数より多くは使えない）。前からいる友達は、デバイスを 1 台登録してから
            // （今つないでいる古いアプリを切らないため。古いアプリは起動したときに自動で新しい版になり、登録する）。
            // サーバーの通信量係（usage.py）も同じ決まりを作る（新しく登録されたデバイスは、PC より先にサーバーが入れるため）
            var invites = s.Friends.Where(Settings.InviteBlocked)
                                   .SelectMany(f => new[] { f.Uuid, Friend.VideoPrefix + f.Uuid }).OrderBy(u => u, StringComparer.Ordinal).ToList();
            // 登録の受付（お知らせ係 12 以降）が入っていないサーバーでは止めない（止めると、だれも登録できず、つなげなくなる）
            if (devices && invites.Count > 0) rules.Add(D("ruleTag", "invite-block", "inboundTag", new[] { "in" }, "user", invites, "outboundTag", "block"));
            rules.AddRange(new object[]
            {
                D("inboundTag", new[] { "in" }, "protocol", new[] { "bittorrent" }, "outboundTag", "block"),
                D("inboundTag", new[] { "in" }, "port", "25,465,587,2525", "outboundTag", "block"),   // メール送信（スパム対策）
                D("inboundTag", new[] { "in" }, "ip", PrivateNets, "outboundTag", "block"),
            });
            // VPS 自身の IP（外からは閉じているサービスに、中から回り込まれないように）
            if (Ssh.ValidIp(selfIp))
                rules.Add(D("inboundTag", new[] { "in" }, "ip", new[] { selfIp + "/32" }, "outboundTag", "block"));
            var home = new List<string> { "selftest-home" };
            // 家から出すのは、友達の「ゲームの動画用の ID」の YouTube の Web（TCP 80/443・UDP 443）だけ。それ以外は全部 VPS から出す。
            // ・ゲームの中の動画（YouTube は、データセンターの IP を拒否する）のためだけに家の IP を使う
            // ・友達のブラウザ（Google にログインしていることがある）の YouTube は家から出さない（友達のアカウントと家の IP を結び付けない）
            // ・ログインやアカウントを使う通信（VRChat など）も家の IP に出さない
            // ・家の回線に流れる量も、ゲームの動画の分だけにする
            foreach (var f in s.Friends.Where(f => s.IsHome(f) && !s.IsOver(f)))
            {
                home.Add(Friend.VideoPrefix + f.Uuid);
                home.AddRange(Settings.DevicesOf(f).Select(d => d.VideoEmail(f.Uuid)));   // 登録したデバイスの動画用 ID も
            }
            var yt = HomeDomains.Select(d => "domain:" + d).ToArray();
            var sites = s.HomeSiteList.Select(d => "domain:" + d).ToArray();   // 家へ回すサイト（あなたが決めたもの。最初は YouTube）
            // 家から出すのは TCP だけ（UDP は 1 つの通信の中で宛先を変えられ、家の回線を YouTube 以外に使われうるため。YouTube は TCP に切り替わる）
            rules.Add(D("inboundTag", new[] { "in" }, "user", home, "domain", sites, "network", "tcp", "port", "80,443", "outboundTag", ReverseTag));
            // ほかの友達の YouTube は Cloudflare WARP から出す（データセンターの IP で拒否されないように。PC がオフでも効く）
            // サイト名だけ YouTube に見せかけたほかの通信（BitTorrent など）を WARP に流させないよう、Web のポートだけ
            if (s.HasWarp) rules.Add(D("inboundTag", new[] { "in" }, "domain", yt, "port", "80,443", "outboundTag", WarpTag));
            rules.Add(D("inboundTag", new[] { "in" }, "outboundTag", "direct"));
            return rules;
        }

        // VPS 側で時間が来たら家から VPS に戻すための表（UUID → 期限）
        public static string HomeUntilJson(Settings s) => Json.Write(
            s.Friends.Where(f => s.IsHome(f)).ToDictionary(f => f.Uuid, f => Settings.HomeUntilUtc(f).Value.ToString("yyyy-MM-ddTHH:mm:ssZ")));

        // 家の PC側：VPS へつなぎに行き、届いた通信をネットへ出す。家の LAN には出さない
        public static string Home(Settings s, IEnumerable<string> serverIps, IEnumerable<string> ownAddresses)
        {
            var deny = new List<string>(PrivateNets) { "::/0" };   // 家から出すときは IPv6 を使わない（家の機器には IPv6 で直接届いてしまうため）
            foreach (var a in ownAddresses.Concat(serverIps)) if (System.Net.IPAddress.TryParse(a, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) deny.Add(a + "/32");
            var outbounds = new List<object>
            {
                D("tag", "block", "protocol", "blackhole"),
                D("tag", "direct", "protocol", "freedom",
                  "settings", D("finalRules", new object[]
                  {
                      D("action", "block", "ip", deny),
                      // 家から出すのは Web だけ（BitTorrent などで家の回線に警告が来ないように）
                      D("action", "allow", "network", "tcp", "port", "80,443"),   // TCP だけ（UDP は家から出さない）
                      D("action", "block"),
                  }),
                  "streamSettings", D("sockopt", D("domainStrategy", "UseIPv4"))),
            };
            int i = 0;
            foreach (var ip in serverIps)
            {
                outbounds.Add(D(
                    "tag", "tunnel" + (i++), "protocol", "vless",
                    "settings", D("address", ip, "port", Port, "id", s.BridgeUuid, "flow", "xtls-rprx-vision",
                                  "encryption", "none", "reverse", D("tag", HomeInTag)),
                    "streamSettings", RealityClient(s)));
            }
            // 家から出すのは、家から出すサイト（最初は YouTube）を宛先にした通信だけ。
            // VPS はサイト名（TLS の SNI など）を見て家へ回すが、宛先そのものは変えない。サイト名だけ YouTube に見せかけて、
            // ほかの宛先（自分のサーバーなど）へ家の回線で出ようとする通信は、ここで止める（宛先がサイトの名前でないもの・IP も止める）
            var sites = s.HomeSiteList.Select(d => "domain:" + d).ToArray();
            return Json.Write(D(
                "log", D("loglevel", "error", "access", "none"),
                "outbounds", outbounds,
                "routing", D("domainStrategy", "AsIs", "rules", new object[]
                {
                    D("inboundTag", new[] { HomeInTag }, "domain", sites, "outboundTag", "direct"),
                    D("inboundTag", new[] { HomeInTag }, "outboundTag", "block"),
                })));
        }

        // 接続テスト用：自分の PC の中に HTTP プロキシを立て、VPS → 家 → ネット の順に通るか確かめる
        public static string SelfTest(Settings s, string ip, int localPort, string user, string pass, bool viaHome = false) => Json.Write(D(
            "log", D("loglevel", "error", "access", "none"),
            "inbounds", new[] { D("listen", "127.0.0.1", "port", localPort, "protocol", "http",
                                  "settings", D("accounts", new[] { D("user", user, "pass", pass) })) },
            "outbounds", new[] { D(
                "protocol", "vless",
                "settings", D("address", ip, "port", Port, "id", viaHome ? s.SelfTestHomeUuid : s.SelfTestUuid, "flow", "xtls-rprx-vision", "encryption", "none"),
                "streamSettings", RealityClient(s)) }));

        public static string ShareLink(Settings s, Friend f, string ip)
        {
            return "vless://" + f.Uuid + "@" + ip + ":" + Port +
                   "?encryption=none&flow=xtls-rprx-vision&security=reality" +
                   "&sni=" + Uri.EscapeDataString(s.Sni) +
                   "&fp=chrome&pbk=" + Uri.EscapeDataString(s.RealityPublicKey) +
                   "&sid=" + s.ShortId + "&type=tcp" +
                   // rk：友達用アプリの更新の署名を確かめる公開鍵（ほかのアプリは知らない項目として無視する）
                   (string.IsNullOrEmpty(s.UpdatePublicKey) ? "" : "&rk=" + s.UpdatePublicKey) +
                   "#" + Uri.EscapeDataString("Riftgate-" + f.Name);
        }
    }
}
