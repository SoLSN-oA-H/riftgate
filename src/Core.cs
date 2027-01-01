using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Riftgate
{
    static class Paths
    {
        // テスト用に保存先を変えられる（RIFTGATE_DATA）
        public static readonly string Data =
            Environment.GetEnvironmentVariable("RIFTGATE_DATA") is string d && d.Length > 0
                ? d
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Riftgate");

        public static string Bin => Path.Combine(Data, "bin");
        public static string SshDir => Path.Combine(Data, "ssh");
        public static string SettingsFile => Path.Combine(Data, "settings.json");
        public static string LogFile => Path.Combine(Data, "app.log");

        public static string InstanceKey
        {
            get
            {
                using (var sha = SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Data.ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
            }
        }

        public static void Ensure()
        {
            MigrateOldName();
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Bin);
            Directory.CreateDirectory(SshDir);
        }

        // 前の名前（HomeRelay）の保存場所があれば、そのまま引き継ぐ（SSH の鍵・友達・設定が変わらないように）
        static void MigrateOldName()
        {
            if (Environment.GetEnvironmentVariable("RIFTGATE_DATA") is string d && d.Length > 0) return;
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRelay");
            if (Directory.Exists(Data) || !Directory.Exists(old)) return;
            try { Directory.Move(old, Data); }
            catch (Exception ex) { try { File.AppendAllText(Path.Combine(old, "app.log"), DateTime.Now + "  名前の変更による引き継ぎに失敗: " + ex.Message + Environment.NewLine); } catch { } }
        }
    }

    static class Json
    {
        static JavaScriptSerializer S() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        public static string Write(object o) => S().Serialize(o);
        public static T Read<T>(string s)
        {
            try { return S().Deserialize<T>(s); }
            // 元のエラーの文には読もうとした中身（秘密鍵など）が丸ごと入り、ログに残るので、種類だけを伝える
            catch (Exception ex) { throw new FormatException("JSON: " + ex.GetType().Name); }
        }
        public static Dictionary<string, object> Obj(string s) => Read<Dictionary<string, object>>(s);
    }

    public class Friend
    {
        public string Name { get; set; }
        public string Uuid { get; set; }
        public long UsedBytes { get; set; }   // 今月（UTC）の通信量
        public long TodayBytes { get; set; }  // 今日（PC の日付）の通信量
        public string LastActive { get; set; } // 最後に通信があった時刻（ISO 8601）
        public string HomeUntil { get; set; }  // この時刻（UTC, ISO 8601）まで家から出す。過ぎたら VPS から出す
        public int? CapGb { get; set; }        // この友達だけの今月の上限（GB）。null なら自動（残りを均等に分ける）
        // ゲーム（VRChat）の動画用の ID。友達のアプリは VRChat と yt-dlp からの YouTube の通信だけをこの ID で送り、
        // 「動画を家から出す」のときはこの ID の YouTube だけを家から出す（友達のブラウザの Google アカウントと家の IP を結び付けないため）
        public string VideoUuid { get; set; }
        public const string VideoPrefix = "v:";   // サーバーでの動画用 ID の名前（"v:" + 友達の ID）。通信量は友達の分として数える
        // 「ゲームの動画を家から出す」の順番待ち（同時に家から出せる人数を超えたとき）。QueuedAt は UTC の ISO 8601
        public string QueuedAt { get; set; }
        public int QueueMinutes { get; set; }
        public string HomeSince { get; set; }   // 今の「家から出す」を始めた時刻（UTC）。待っている人がいるとき、長く使っている人から交代する
        // 1 つのリンクで使えるデバイスの数（null は Settings.DefaultMaxDevices、0 は制限なし）。
        // リンクの ID は「招待の鍵」で、友達のアプリが初めてつないだとき、このデバイス専用の ID をサーバーからもらう
        public int? MaxDevices { get; set; }
        public List<Device> Devices { get; set; } = new List<Device>();   // 登録したデバイス（サーバーが決めたものの控え）
        // true：はじめから招待の鍵（リンクの ID）では出られない（1.3.0 から追加した友達）。
        // false：前からいる友達。今つないでいる古いアプリを切らないよう、デバイスを 1 台登録するまでは招待の鍵のままで使える
        public bool StrictInvite { get; set; }
        // 人ごとの設定（null は全体の設定に従う）
        public bool? HomeAllowed { get; set; }   // 友達が自分のアプリから「家から出す」を頼めるか
        public bool? MoreAllowed { get; set; }   // 友達が自分のアプリから「デバイスの数を増やして」と頼めるか
        // 友達の「デバイスの数を MoreN 台に増やして」のお願いと、その返事（wait / yes / no）。MoreT はお願いの時刻（サーバーの時刻、Unix 秒）。
        // 友達のアプリは、この返事を使用量の表で見る。MoreNoAt は最後に断った時刻（UTC）。断ってから 1 時間は、同じ友達のお願いを自動で断る
        public int MoreN { get; set; }
        public string MoreSt { get; set; }
        public long MoreT { get; set; }
        public string MoreNoAt { get; set; }
        public string Region { get; set; }       // この友達がいる国（auto / none / JP などの国のコード。前の版の cn / other も読む）
        // 前回の確認からの平均の速さ（バイト/秒）と、その時刻。画面に出すだけなので保存しない
        [ScriptIgnore] public long Rate { get; set; }
        [ScriptIgnore] public DateTime RateAt { get; set; }
    }

    // 友達の登録したデバイス（サーバーの devices.json の控え）
    public class Device
    {
        public string Id { get; set; }      // このデバイス専用の ID（サーバーでの名前は "d:" + Id + ":" + 友達の ID）
        public string Video { get; set; }   // このデバイスの動画用の ID（"v:" + Id + ":" + 友達の ID）
        public string Key { get; set; }     // デバイスが登録のときに出した印（同じデバイスが頼み直したら、同じ ID を返すため）
        public string Kind { get; set; }    // win / android
        public string Added { get; set; }   // 登録した時刻（UTC）
        public string Seen { get; set; }    // 最後に通信があった時刻（UTC）
        // 以下はホストの「デバイス」一覧に見せるだけ（つなぐことには使わない）
        public string Region { get; set; }      // デバイスが知らせた国の判定（国のコード / none = 全部中継。前の版のアプリは cn / other。まだなら空）
        public string RegionWhy { get; set; }   // その決め手（host / tz / region / lang / net / sim / keep / probe）
        public string RegionAt { get; set; }    // 知らせた時刻（UTC）
        public long UsedBytes { get; set; }     // UsedMonth の月の通信量
        public string UsedMonth { get; set; }   // yyyy-MM（UTC）
        public long Rate { get; set; }          // サーバーが前回読んだときからの速さ（バイト/秒）
        public string IpCountry { get; set; }   // サーバーが送り元の IP で決めた国（cn / other。まだなら空）
        public string IpCountryCode { get; set; }   // 同じ IP の国・地域のコード（JP など。IP の登録機関の一覧から。まだ・わからなければ空）

        // 一覧に出す国の名前。アプリが決めた国（その国のサイトを直接つなぐ国）があればその名前。
        // 全部中継・前の版のアプリの「中国以外」・まだ知らせていないときは、サーバーが送り元の IP で決めた国。判定が何も無ければ null
        public static string PlaceName(Device d)
        {
            var r = d.Region == "cn" ? "CN" : d.Region;
            if (CountryNames.IsCode(r)) return CountryNames.Name(r);
            // 登録機関の一覧の CN は、中国かどうかの判定（Xray の一覧）と合うときだけ（中国の会社の海外の IP のことがあるため）
            if (CountryNames.IsCode(d.IpCountryCode) && (d.IpCountryCode == "CN") == (d.IpCountry == "cn")) return CountryNames.Name(d.IpCountryCode);
            if (string.IsNullOrEmpty(r) && d.IpCountry == "cn") return L.T("中国");
            if (r == "other" || (string.IsNullOrEmpty(r) && d.IpCountry == "other")) return L.T("中国以外");
            if (r == "none") return L.T("全部中継");
            return null;
        }

        public static bool IsValid(Device d) =>
            d != null && Guid.TryParse(d.Id, out var a) && a.ToString() == d.Id && Guid.TryParse(d.Video, out var b) && b.ToString() == d.Video &&
            d.Key != null && System.Text.RegularExpressions.Regex.IsMatch(d.Key, "^[0-9a-f]{16}$") && (d.Kind == "win" || d.Kind == "android" || d.Kind == "vr");
        // 画面とログに出す種類の名前（vr は Android の VR ヘッドセット）
        public static string KindName(string kind) => kind == "android" ? "Android" : kind == "vr" ? "VR" : "Windows";
        public string Email(string friend) => "d:" + Id + ":" + friend;
        public string VideoEmail(string friend) => Friend.VideoPrefix + Id + ":" + friend;
    }

    public class Server
    {
        public string InstanceId { get; set; }
        public string Ip { get; set; }
        public string CreatedAt { get; set; }
        public string Region { get; set; }      // Vultr の場所の ID（nrt など）
        public string HostKey { get; set; }     // このサーバーの SSH ホスト鍵（公開鍵。PC はこれだけを信用する）
        public bool Manual { get; set; }        // 自分で用意したサーバー（Vultr 以外。作る・消す・IP 変更はアプリではできない）
        public string SshUser { get; set; }     // SSH のユーザー名（null なら root）
        public string RegionName { get; set; }  // 表示用（Tokyo (JP) など）
        public int InfoVersion { get; set; }    // このサーバーに入れた「お知らせ係」（使用量・友達用アプリの配布）の版
        public string ClientSha { get; set; }   // このサーバーに置いた友達用アプリの SHA-256
        public string AndroidSha { get; set; }  // このサーバーに置いた Android の友達用アプリの SHA-256
    }

    public class Settings
    {
        public string ApiKeyProtected { get; set; }   // DPAPI で暗号化した Vultr API キー
        public string SshKeyId { get; set; }          // Vultr に登録した SSH 公開鍵の ID
        public string RealityPrivateKey { get; set; }
        public string RealityPublicKey { get; set; }
        public string ShortId { get; set; }
        public string Sni { get; set; }          // 偽装先。最初のサーバーを作るときに、場所に合わせて選ぶ
        public string Region { get; set; }       // 次にサーバーを作る場所（Vultr の ID）
        public string RegionName { get; set; }
        public string BridgeUuid { get; set; }
        public string SelfTestUuid { get; set; }      // 接続テスト（VPS から出る道）
        public string SelfTestHomeUuid { get; set; }  // 接続テスト（家から出る道）
        public Server Current { get; set; }
        public List<Server> Retiring { get; set; } = new List<Server>(); // 削除待ちの古いサーバー
        public List<Friend> Friends { get; set; } = new List<Friend>();
        public List<string> RemovedDevices { get; set; } = new List<string>();   // この PC で外したデバイスの ID（サーバーが消したと確かめるまで送り続ける）
        public const int DefaultMaxDevices = 2;
        public static int MaxDevicesOf(Friend f) => f.MaxDevices ?? DefaultMaxDevices;
        // 招待の鍵（リンクの ID）では、お知らせ係（登録・使用量・更新）にしか届かない友達
        public static bool InviteBlocked(Friend f) => MaxDevicesOf(f) > 0 && (f.StrictInvite || DevicesOf(f).Any());
        public static IEnumerable<Device> DevicesOf(Friend f) => (f.Devices ?? new List<Device>()).Where(Device.IsValid);
        // 「家から出す」のときに家から出すサイトとアプリ（null なら最初の決まり：YouTube と VRChat・yt-dlp）
        public List<string> HomeSites { get; set; }
        public List<string> HomeApps { get; set; }
        public static readonly string[] DefaultHomeSites = { "youtube.com", "youtu.be", "youtube-nocookie.com", "googlevideo.com", "ytimg.com", "ggpht.com", "youtubei.googleapis.com", "youtube.googleapis.com" };
        public static readonly string[] DefaultHomeApps = { "VRChat.exe", "yt-dlp.exe" };
        public const int MaxHomeSites = 50, MaxHomeApps = 30;
        public IReadOnlyList<string> HomeSiteList => HomeSites != null && HomeSites.Count > 0 && HomeSites.All(ValidSite) ? (IReadOnlyList<string>)HomeSites : DefaultHomeSites;
        public IReadOnlyList<string> HomeAppList => HomeApps != null && HomeApps.Count > 0 && HomeApps.All(ValidApp) ? (IReadOnlyList<string>)HomeApps : DefaultHomeApps;
        // サイトは名前だけ（例：abema.tv）。アプリは exe の名前だけ（例：VRChat.exe）。形を厳しく決める（Xray の設定にそのまま入るため）
        public static bool ValidSite(string s) => s != null && s.Length <= 253 &&
            System.Text.RegularExpressions.Regex.IsMatch(s, @"^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$") && !SharedSuffix(s);

        // だれでも下の名前（xxx.github.io など）を作れるドメインは、家から出すサイトにしない
        // （友達が自分のサーバーを指す名前を作り、家の回線を何にでも使えてしまうため）
        static readonly string[] SharedSuffixes =
        {
            "github.io", "gitlab.io", "pages.dev", "workers.dev", "netlify.app", "vercel.app", "web.app", "firebaseapp.com", "appspot.com",
            "herokuapp.com", "onrender.com", "fly.dev", "glitch.me", "repl.co", "replit.dev", "azurewebsites.net", "cloudfront.net",
            "amazonaws.com", "blogspot.com", "wordpress.com", "ngrok.io", "ngrok-free.app", "ngrok.app", "trycloudflare.com",
            "duckdns.org", "no-ip.org", "ddns.net", "dynu.net", "nip.io", "sslip.io", "xip.io", "localtest.me", "lvh.me",
            "googleusercontent.com", "storage.googleapis.com", "s3.amazonaws.com", "r2.dev", "surge.sh", "deno.dev",
        };
        static bool SharedSuffix(string s)
        {
            foreach (var x in SharedSuffixes) if (s == x || s.EndsWith("." + x)) return true;
            // co.jp・com.cn のような、国の下の共有の区切り（だれでもその下を登録できる）だけのもの
            var p = s.Split('.');
            return p.Length == 2 && Array.IndexOf(new[] { "co", "com", "net", "org", "ac", "go", "or", "ne", "gov", "edu", "gr", "ed", "lg" }, p[0]) >= 0;
        }
        public static bool ValidApp(string s) => s != null && s.Length <= 64 &&
            System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-Za-z0-9][A-Za-z0-9 _.()+-]{0,59}\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        public int PlanBandwidthGb { get; set; } = 1024;                      // VPS のプランの月の通信量
        public string UsageMonth { get; set; }                                // 通信量を数えている月（UTC, yyyy-MM）
        public string UsageDay { get; set; }                                  // 「今日」の日付（PC の時刻, yyyy-MM-dd）
        public bool UsageEstimated { get; set; }   // 今月の数字に、復元時の推定（Vultr の合計 ÷ 人数）が入っている
        public string Lang { get; set; }           // 画面の言語（ja / zh / en / ko）。null なら Windows の言語に合わせる
        public string ThemeMode { get; set; }      // 画面の明るさ（light / dark）。null なら Windows の設定に合わせる
        public int? DefaultCapGb { get; set; }     // 手で上限を決めていない友達の、1 人あたりの容量（GB）。null なら枠を人数で割る
        // 友達がいる国（null = 自動、"none" = 全部中継、"JP" などの国のコード = その国のサイトは中継を通さない）。友達のアプリはサーバーから受け取る。
        // 銀行・役所・買い物などのサイトが、いつもの国の IP から見えるようにするため。中国はさらに QQ・WeChat・支払いのアプリなども直接。
        // 自動：友達のアプリが、サーバーが送り元の IP で決めた国と、デバイスの設定（時間帯・地域・SIM）と、Google に直接つながるかで決める。
        // 前の版の "cn"（中国）・"other"（中国以外 = 全部中継）も読む
        public string FriendRegion { get; set; }
        public static string NormRegion(string r) => r == "cn" ? "CN" : r == "other" ? "none" : r;
        public static bool ValidRegion(string r) { r = NormRegion(r); return r == "auto" || r == "none" || CountryNames.IsCode(r); }
        public string RegionCode => ValidRegion(FriendRegion) ? NormRegion(FriendRegion) : "auto";
        public string RegionOf(Friend f) => ValidRegion(f.Region) ? NormRegion(f.Region) : RegionCode;   // 人ごとの設定が無ければ全体の設定
        // 前の版の友達のアプリ用（auto / cn / other。国を決めた友達は、前の版では全部中継）
        public static string LegacyRegion(string place) => place == "auto" ? "auto" : place == "CN" ? "cn" : "other";
        // true：友達が自分のアプリから「家から出す」を頼めない（全体の設定。人ごとの設定があればそちら）。
        // ホストがこの PC で選ぶ「家から出す」は、許可していない友達にも使える
        public bool HomeForbidden { get; set; }
        public bool HomeAllowedFor(Friend f) => f.HomeAllowed ?? !HomeForbidden;
        // true：友達が自分のアプリから「デバイスの数を増やして」と頼める（全体の設定。最初は頼めない。人ごとの設定があればそちら）
        public bool MoreAllowedAll { get; set; }
        public bool MoreAllowedFor(Friend f) => f.MoreAllowed ?? MoreAllowedAll;
        public const int MaxMoreDevices = 10;   // 頼める台数の上限（ホストが決められる数と同じ）
        // 今このお願いを出せるか（許可されていて、制限なしでも上限でもない）
        public bool CanAskMore(Friend f) => MoreAllowedFor(f) && MaxDevicesOf(f) > 0 && MaxDevicesOf(f) < MaxMoreDevices;
        public bool RecoveryPending { get; set; }  // 設定が壊れたので、API キーを入れたら VPS から復元する
        public string FirewallGroupId { get; set; } // Vultr のファイアウォール（22 番は家の IP からだけ）
        public bool PushPending { get; set; }       // VPS への設定の反映に失敗したので、あとでやり直す
        public List<string> ExcludedOnServer { get; set; } = new List<string>(); // 上限でサーバーから外している友達
        public string UpdateKeyProtected { get; set; } // 友達用アプリの更新に署名する鍵（DPAPI で暗号化。この PC でしか使えない）
        public string UpdatePublicKey { get; set; }    // その公開鍵（友達のリンクに入れる。友達のアプリはこれで署名を確かめる）
        public int ServerConfigVersion { get; set; }   // サーバーに入れた設定の作り方の版（XrayConfig.ServerConfigVersion と違えば入れ直す）
        // Cloudflare WARP（無料）。YouTube の通信だけをここから出す（YouTube はデータセンターの IP を拒否することがあるため）
        public string WarpPrivateKey { get; set; }
        public string WarpPeerPublicKey { get; set; }
        public string WarpEndpoint { get; set; }
        public string WarpAddress { get; set; }        // WARP の中でのこちらの IPv4（172.16.0.2 など）
        public string WarpAddress6 { get; set; }       // WARP の中でのこちらの IPv6（YouTube は IPv6 で出す。IPv4 よりボット扱いされにくいことがあるため）
        public string WarpV6LastTry { get; set; }      // IPv6 付きの登録に作り直すのを試した時刻
        public List<int> WarpReserved { get; set; }   // WARP の利用者を見分ける 3 バイト
        public string WarpLastTry { get; set; }        // 登録に失敗したとき、すぐにやり直さないための時刻

        [ScriptIgnore]
        public bool HasWarp => !string.IsNullOrEmpty(WarpPrivateKey) && !string.IsNullOrEmpty(WarpPeerPublicKey) &&
                               !string.IsNullOrEmpty(WarpEndpoint) && !string.IsNullOrEmpty(WarpAddress) && WarpReserved?.Count == 3;

        public const double SafetyRatio = 0.95;   // 残りの 5% は、数えていない分（通信の包み・サーバー自身の通信）のため
        public static string ThisMonth => DateTime.UtcNow.ToString("yyyy-MM");

        public const int MaxCapGb = 100_000;

        // 全員で使える今月の枠 = プランの枠 × 0.95
        public long PoolBytes() => (long)(PlanBandwidthGb * 1e9 * SafetyRatio);
        // 手で上限を決めた友達の合計
        public long FixedBytes() => Friends.Where(f => f.CapGb.HasValue).Sum(f => (long)f.CapGb.Value * 1_000_000_000L);
        // 自動の友達 1 人あたりの上限：1 人あたりの容量を決めていればそれ。決めていなければ（全体の枠 − 手で決めた分）÷ 自動の人数
        public long AutoCapBytes()
        {
            if (DefaultCapGb is int d) return d * 1_000_000_000L;
            int auto = Friends.Count(f => !f.CapGb.HasValue);
            return Math.Max(0, PoolBytes() - FixedBytes()) / Math.Max(1, auto);
        }
        // 全員の上限の合計（人数で割るときは、手で決めた分だけ。割った分は枠に必ず収まるため）
        public long PlannedBytes() => FixedBytes() + (DefaultCapGb is int d ? Friends.Count(f => !f.CapGb.HasValue) * (long)d * 1_000_000_000L : 0);
        // 上限の合計が、全体の枠（プランの枠 × 0.95）を超えている
        public bool OverPool => PlannedBytes() > PoolBytes();
        public long CapBytes(Friend f) => f.CapGb.HasValue ? (long)f.CapGb.Value * 1_000_000_000L : AutoCapBytes();
        public bool IsOver(Friend f) => f.UsedBytes >= CapBytes(f);

        // 今、家から出している友達か（時間が過ぎたら VPS から出す）
        public static DateTime? HomeUntilUtc(Friend f) =>
            DateTime.TryParse(f.HomeUntil, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : (DateTime?)null;
        public bool IsHome(Friend f) => HomeUntilUtc(f) is DateTime t && t > DateTime.UtcNow;

        // 同時に家から出せる人数（家の回線を守るため）。待っている人がいるときは、だれかの時間を短くして 10 分以内に空ける
        public const int MaxHome = 3;
        public const int QueueCutMinutes = 8;   // 待ち始めてからこの時間で空ける（PC の確認が 2 分ごとなので、入れるのは 10 分以内）
        public int HomeCount() => Friends.Count(f => IsHome(f));
        public static DateTime? QueuedUtc(Friend f) =>
            DateTime.TryParse(f.QueuedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : (DateTime?)null;
        public List<Friend> HomeQueue() => Friends.Where(f => QueuedUtc(f) != null).OrderBy(f => QueuedUtc(f).Value).ToList();
        public int QueuePos(Friend f) { int i = HomeQueue().IndexOf(f); return i < 0 ? 0 : i + 1; }
        public static DateTime HomeSinceUtc(Friend f) =>
            DateTime.TryParse(f.HomeSince, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : DateTime.MinValue;
        // 家から出し始める（もう出している人は始めた時刻を変えない）
        public void StartHome(Friend f, int minutes)
        {
            if (!IsHome(f)) f.HomeSince = DateTime.UtcNow.ToString("o");
            f.HomeUntil = DateTime.UtcNow.AddMinutes(minutes).ToString("o");
            f.QueuedAt = null; f.QueueMinutes = 0;
        }
        [ScriptIgnore]
        public bool AnyHome => Friends.Any(f => IsHome(f) && !IsOver(f));

        // 設定ファイルが読めないときは、黙って作り直さない（鍵が変わると友達のリンクが全部使えなくなり、
        // 動いている VPS も見失って料金がかかり続けるため）。予備（.bak）も読めなければ例外にする
        public static Settings Load()
        {
            if (!File.Exists(Paths.SettingsFile) && !File.Exists(BackupFile)) return new Settings();
            Exception first = null;
            foreach (var path in new[] { Paths.SettingsFile, BackupFile })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var s = Json.Read<Settings>(File.ReadAllText(path, Encoding.UTF8));
                    if (s == null) throw new Exception(L.T("中身が空です"));
                    if (s.Retiring == null) s.Retiring = new List<Server>();
                    if (s.Friends == null) s.Friends = new List<Friend>();
                    if (s.ExcludedOnServer == null) s.ExcludedOnServer = new List<string>();
                    if (s.PlanBandwidthGb <= 0) s.PlanBandwidthGb = 1024;
                    // 動画用の ID が無い友達（前の版で作った友達）には作って、すぐ保存する（起動のたびに変わらないように）
                    bool added = false;
                    foreach (var f in s.Friends)
                        if (!Guid.TryParse(f.VideoUuid, out _) || f.VideoUuid == f.Uuid) { f.VideoUuid = Guid.NewGuid().ToString(); added = true; }
                    if (added && path != BackupFile) try { s.Save(); } catch (Exception ex) { Log.Write(L.T("動画用の ID の保存に失敗: ") + ex.Message); }
                    if (path == BackupFile) Log.Write(L.T("設定ファイルが読めなかったので、予備（settings.json.bak）から読みました"));
                    return s;
                }
                catch (Exception ex)
                {
                    Log.Write(L.F("設定の読み込みに失敗（{0}）: {1}", Path.GetFileName(path), ex.Message));
                    if (first == null) first = ex;
                }
            }
            throw new SettingsBrokenException(first);
        }

        static string BackupFile => Paths.SettingsFile + ".bak";

        // 起動の最初（設定を読む前）に、選んである言語だけを読む（読めなければ null）
        public static string PeekLang()
        {
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Paths.SettingsFile), "\"Lang\"\\s*:\\s*\"(ja|zh|en|ko)\"");
                return m.Success ? m.Groups[1].Value : null;
            }
            catch { return null; }
        }

        // 壊れた設定ファイル（または予備）から、更新の署名の鍵だけを拾う。
        // この鍵は VPS の控えに入れていないので、ここで拾えないと復元後に新しい鍵になり、
        // 友達の今のリンク（古い公開鍵）では更新や IP 変更の署名を確かめられなくなる。
        // 同じファイルから読んだ秘密鍵と公開鍵が組になっているときだけ返す
        public static Tuple<string, string> SalvageUpdateKey()
        {
            foreach (var path in new[] { Paths.SettingsFile, BackupFile })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var text = File.ReadAllText(path);
                    var mp = System.Text.RegularExpressions.Regex.Match(text, "\"UpdateKeyProtected\"\\s*:\\s*\"([A-Za-z0-9+/=]{16,})\"");
                    var mk = System.Text.RegularExpressions.Regex.Match(text, "\"UpdatePublicKey\"\\s*:\\s*\"([A-Za-z0-9_-]{40,200})\"");
                    if (!mp.Success || !mk.Success) continue;
                    var priv = Secret.Unprotect(mp.Groups[1].Value);
                    if (priv == null) continue;
                    using (var key = CngKey.Import(Convert.FromBase64String(priv), CngKeyBlobFormat.EccPrivateBlob))
                        if (UpdateSign.B64Url(key.Export(CngKeyBlobFormat.EccPublicBlob)) != mk.Groups[1].Value) continue;
                    return Tuple.Create(mp.Groups[1].Value, mk.Groups[1].Value);
                }
                catch (Exception ex) { Log.Write(L.T("署名鍵を復元できませんでした: ") + ex.Message); }
            }
            return null;
        }

        // 壊れた設定ファイルを別名にして残す（消さない）
        public static void QuarantineBroken()
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            foreach (var path in new[] { Paths.SettingsFile, BackupFile })
                if (File.Exists(path))
                    File.Move(path, Path.Combine(Paths.Data, Path.GetFileName(path).Replace("settings.json", "settings.broken-" + stamp + ".json")));
        }

        // VPS に控えとして置く内容（API キーは入れない）
        public string ToServerBackup()
        {
            var copy = Json.Read<Settings>(Json.Write(this));
            copy.ApiKeyProtected = null;
            copy.UpdateKeyProtected = null;   // 署名の鍵は VPS に置かない（VPS が乗っ取られても偽の更新を作れないように）
            copy.RecoveryPending = false;
            copy.PushPending = false;
            return Json.Write(copy);
        }

        static readonly object SaveLock = new object();

        public void Save()
        {
            lock (SaveLock) SaveCore();
        }

        void SaveCore()
        {
            var tmp = Paths.SettingsFile + ".tmp";
            File.WriteAllText(tmp, Json.Write(this), new UTF8Encoding(false));
            if (File.Exists(Paths.SettingsFile)) File.Replace(tmp, Paths.SettingsFile, BackupFile);
            else File.Move(tmp, Paths.SettingsFile);
        }

        [ScriptIgnore]
        public string ApiKey
        {
            get => Secret.Unprotect(ApiKeyProtected);
            set => ApiKeyProtected = Secret.Protect(value);
        }

        [ScriptIgnore]
        public bool HasApiKey => !string.IsNullOrEmpty(ApiKey);

        // 初回だけ鍵や ID を作る
        public void EnsureIdentity()
        {
            if (string.IsNullOrEmpty(RealityPrivateKey))
            {
                var kp = XrayBin.GenerateX25519();
                RealityPrivateKey = kp.Item1;
                RealityPublicKey = kp.Item2;
            }
            if (string.IsNullOrEmpty(ShortId)) ShortId = RandomHex(8);
            if (string.IsNullOrEmpty(BridgeUuid)) BridgeUuid = Guid.NewGuid().ToString();
            if (string.IsNullOrEmpty(SelfTestUuid)) SelfTestUuid = Guid.NewGuid().ToString();
            if (string.IsNullOrEmpty(SelfTestHomeUuid)) SelfTestHomeUuid = Guid.NewGuid().ToString();
        }

        // 更新の署名用の鍵（ECDSA P-256）を初回だけ作る。作ったら true
        public bool EnsureUpdateKey()
        {
            if (!string.IsNullOrEmpty(UpdatePublicKey) && Secret.Unprotect(UpdateKeyProtected) != null) return false;
            using (var key = CngKey.Create(CngAlgorithm.ECDsaP256, null, new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.AllowPlaintextExport }))
            {
                UpdateKeyProtected = Secret.Protect(Convert.ToBase64String(key.Export(CngKeyBlobFormat.EccPrivateBlob)));
                UpdatePublicKey = UpdateSign.B64Url(key.Export(CngKeyBlobFormat.EccPublicBlob));
            }
            return true;
        }

        public void EnsureIdentityIds()
        {
            if (string.IsNullOrEmpty(SelfTestUuid)) SelfTestUuid = Guid.NewGuid().ToString();
            if (string.IsNullOrEmpty(SelfTestHomeUuid)) SelfTestHomeUuid = Guid.NewGuid().ToString();
        }

        public static string RandomHex(int chars)
        {
            var b = new byte[chars / 2];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }
    }

    // 友達に送る「暗号化リンク」（riftgate://…）。中に vless:// もサーバーの IP も見えないようにして、
    // WeChat や QQ の自動チェックに引っかかりにくくする。鍵は友達用アプリにも入っているので、強い秘密ではない（難読化）。
    // 形：riftgate:// + base64url( 1 | IV(16) | AES-256-CBC(deflate(リンク)) | HMAC-SHA256 の先頭 16 バイト )
    static class LinkCrypt
    {
        public const string Scheme = "riftgate://";
        internal static readonly byte[] EncKey = { 0x1F, 0x4D, 0xD7, 0xD9, 0x87, 0xB7, 0x4D, 0x87, 0xE9, 0xED, 0xFA, 0x66, 0xC7, 0xA8, 0x1D, 0xD0, 0xA3, 0x66, 0x24, 0x0C, 0x24, 0xF7, 0x90, 0xFA, 0xCC, 0x03, 0x40, 0x6F, 0x5F, 0x72, 0xB7, 0xCC };
        internal static readonly byte[] MacKey = { 0x2D, 0x8A, 0x8B, 0x30, 0x11, 0x1F, 0x1F, 0x39, 0xFD, 0x23, 0xE9, 0x30, 0xDC, 0x63, 0x8A, 0x13, 0xD9, 0x13, 0x83, 0x2C, 0x10, 0x2A, 0x11, 0x15, 0x28, 0x4F, 0x28, 0xF0, 0xA3, 0xEB, 0x88, 0x82 };

        public static string Encode(string link)
        {
            byte[] plain;
            using (var ms = new MemoryStream())
            {
                using (var z = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
                {
                    var b = Encoding.UTF8.GetBytes(link);
                    z.Write(b, 0, b.Length);
                }
                plain = ms.ToArray();
            }
            using (var aes = Aes.Create())
            {
                aes.Key = EncKey; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                aes.GenerateIV();
                byte[] ct;
                using (var enc = aes.CreateEncryptor()) ct = enc.TransformFinalBlock(plain, 0, plain.Length);
                var body = new byte[1 + 16 + ct.Length];
                body[0] = 1;
                Buffer.BlockCopy(aes.IV, 0, body, 1, 16);
                Buffer.BlockCopy(ct, 0, body, 17, ct.Length);
                byte[] mac;
                using (var h = new HMACSHA256(MacKey)) mac = h.ComputeHash(body);
                var all = new byte[body.Length + 16];
                Buffer.BlockCopy(body, 0, all, 0, body.Length);
                Buffer.BlockCopy(mac, 0, all, body.Length, 16);
                return Scheme + UpdateSign.B64Url(all);
            }
        }
    }

    // 友達用アプリの更新の署名。サーバーが乗っ取られても、この PC の鍵が無ければ友達のアプリは更新を受け付けない
    static class UpdateSign
    {
        public static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static byte[] Message(string version, string sha, long size) =>
            Encoding.UTF8.GetBytes("riftgate-client-update\n" + version + "\n" + sha + "\n" + size);

        public static string Sign(Settings s, string version, string sha, long size) => SignBytes(s, Message(version, sha, size));

        // Android の友達用アプリ（code は versionCode。Android の側でも、今より大きいものだけを入れる）
        public static string SignAndroid(Settings s, int code, string name, string sha, long size) =>
            SignBytes(s, Encoding.UTF8.GetBytes("riftgate-android-update\n" + code + "\n" + name + "\n" + sha + "\n" + size));

        // IP を変えたときに古いサーバーに置く「新しいリンク」の署名（友達のアプリは、同じ鍵 rk で確かめてから切り替える）
        public static string SignMove(Settings s, string uuid, string link) =>
            SignBytes(s, Encoding.UTF8.GetBytes("riftgate-move\n" + uuid + "\n" + link));

        static string SignBytes(Settings s, byte[] msg)
        {
            var priv = Secret.Unprotect(s.UpdateKeyProtected) ?? throw new Exception(L.T("署名の鍵がありません"));
            using (var key = CngKey.Import(Convert.FromBase64String(priv), CngKeyBlobFormat.EccPrivateBlob))
            using (var ec = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 })
                return B64Url(ec.SignData(msg));
        }
    }

    // この exe に埋め込んだ友達用アプリ（サーバーに置いて、友達のアプリの「アップデート」で配る）
    static class ClientPackage
    {
        const string Name = "Riftgate.client.exe";
        static bool loaded;
        static string sha, version;

        public static byte[] Bytes()
        {
            using (var st = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(Name))
            {
                if (st == null) return null;
                var b = new byte[st.Length];
                int read = 0;
                while (read < b.Length) { int n = st.Read(b, read, b.Length - read); if (n <= 0) return null; read += n; }
                return b;
            }
        }

        static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                var b = Bytes();
                if (b == null) return;
                using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(b)).Replace("-", "").ToLowerInvariant();
                // 版は一時ファイルから読む（ReflectionOnlyLoad だと、大きな exe がずっとメモリに残るため）
                var tmp = Path.Combine(Path.GetTempPath(), "riftgate-client-" + Guid.NewGuid().ToString("N") + ".exe");
                try { File.WriteAllBytes(tmp, b); version = System.Reflection.AssemblyName.GetAssemblyName(tmp).Version.ToString(); }
                finally { try { File.Delete(tmp); } catch { } }
            }
            catch (Exception ex) { Log.Write(L.T("利用者用アプリの読み込みに失敗: ") + ex.Message); sha = null; }
        }

        public static string Sha { get { Load(); return sha; } }
        public static string Version { get { Load(); return version; } }
    }

    // この exe に埋め込んだ Android の友達用アプリ（android\build.ps1 -Release が署名したもの。版は「versionCode versionName」）
    static class AndroidPackage
    {
        static bool loaded;
        static string sha, name;
        static int code;

        static Stream Open(string n) => System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(n);

        public static byte[] Bytes()
        {
            using (var st = Open("Riftgate.android.apk"))
            {
                if (st == null) return null;
                var b = new byte[st.Length];
                int read = 0;
                while (read < b.Length) { int n = st.Read(b, read, b.Length - read); if (n <= 0) return null; read += n; }
                return b;
            }
        }

        static void Load()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                string v;
                using (var st = Open("Riftgate.android.version"))
                {
                    if (st == null) return;
                    using (var r = new StreamReader(st)) v = r.ReadToEnd().Trim();
                }
                var m = System.Text.RegularExpressions.Regex.Match(v, @"^(\d{1,9}) (\d{1,5}(\.\d{1,5}){1,3})$");
                var b = Bytes();
                if (!m.Success || b == null) { Log.Write(L.T("利用者用アプリの読み込みに失敗: ") + "Android (version.txt: " + v + ")"); return; }
                code = int.Parse(m.Groups[1].Value);
                name = m.Groups[2].Value;
                using (var h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(b)).Replace("-", "").ToLowerInvariant();   // 最後に（sha があれば版もある）
            }
            catch (Exception ex) { Log.Write(L.T("利用者用アプリの読み込みに失敗: ") + "Android: " + ex.Message); sha = null; }
        }

        public static string Sha { get { Load(); return sha; } }
        public static int Code { get { Load(); return code; } }
        public static string Name { get { Load(); return name; } }
    }

    class SettingsBrokenException : Exception
    {
        public SettingsBrokenException(Exception inner) : base(L.T("設定ファイルが読めません"), inner) { }
    }

    static class Secret
    {
        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return null;
            var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(data);
        }

        public static string Unprotect(string prot)
        {
            if (string.IsNullOrEmpty(prot)) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(prot), null, DataProtectionScope.CurrentUser)); }
            catch { return null; }
        }
    }

    static class Log
    {
        static readonly object Lock = new object();
        public static event Action<string> Line;

        // 利用者の ID と登録の印は、知っていればその利用者としてつなげるので、ログに書かない（失敗したとき、サーバーの返事が丸ごとエラーの文に入ることがある）
        static readonly Regex Reply = new Regex(@"\{""(stat|req)"":.*", RegexOptions.Compiled);   // 通信量係の返事（1 行）
        static readonly Regex BadJson = new Regex(@"\(\d+\): ?[\{\[].*", RegexOptions.Compiled);   // 前の版が書いた、JSON を読めなかったときのエラー（中身が丸ごと入っている）
        static readonly Regex Uuid = new Regex(@"\b([0-9a-f]{8})-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex Key = new Regex(@"\b[0-9a-f]{16}\b", RegexOptions.Compiled);
        public static string Mask(string s) => string.IsNullOrEmpty(s) ? s : Key.Replace(Uuid.Replace(Reply.Replace(BadJson.Replace(s, "{…}"), "{…}"), "$1-****"), "****");

        // 前の版が書いた分を伏せ直す（起動したときに 1 回）。途中で止まっても元のログが消えないよう、別のファイルに書いてから入れ替える
        public static void Clean()
        {
            lock (Lock)
            {
                try
                {
                    if (!File.Exists(Paths.LogFile)) return;
                    var old = File.ReadAllText(Paths.LogFile, Encoding.UTF8);
                    var masked = Mask(old);
                    if (masked == old) return;
                    File.WriteAllText(Paths.LogFile + ".tmp", masked, Encoding.UTF8);
                    File.Replace(Paths.LogFile + ".tmp", Paths.LogFile, null);
                }
                catch { }
            }
        }

        public static void Write(string msg)
        {
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + Mask(msg);
            lock (Lock)
            {
                try
                {
                    var fi = new FileInfo(Paths.LogFile);
                    if (fi.Exists && fi.Length > 2_000_000) File.Delete(Paths.LogFile);
                    File.AppendAllText(Paths.LogFile, line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
            Line?.Invoke(line);
        }
    }
}
