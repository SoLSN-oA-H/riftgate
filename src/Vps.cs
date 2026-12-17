using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;

namespace Riftgate
{
    // Vultr API（https://api.vultr.com/v2）
    class Vultr
    {
        // テスト用に接続先を変えられる（RIFTGATE_VULTR_API）
        static readonly string Base =
            Environment.GetEnvironmentVariable("RIFTGATE_VULTR_API") is string b &&
            (b.StartsWith("https://") || b.StartsWith("http://127.0.0.1:")) ? b.TrimEnd('/') : "https://api.vultr.com/v2";
        readonly HttpClient http;

        public Vultr(string apiKey)
        {
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        Dictionary<string, object> Send(HttpMethod m, string path, object body = null)
        {
            var req = new HttpRequestMessage(m, Base + path);
            if (body != null) req.Content = new StringContent(Json.Write(body), Encoding.UTF8, "application/json");
            var res = http.SendAsync(req).GetAwaiter().GetResult();
            var text = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!res.IsSuccessStatusCode)
            {
                string msg = text;
                try { var o = Json.Obj(text); if (o.ContainsKey("error")) msg = o["error"].ToString(); } catch { }
                if ((int)res.StatusCode == 401)
                    throw new Exception(L.T("API キーが正しくないか、この PC の IP からの API 利用が許可されていません（Vultr の API 設定の Access Control を確認）。"));
                throw new Exception("Vultr: " + (int)res.StatusCode + " " + msg);
            }
            return string.IsNullOrWhiteSpace(text) ? new Dictionary<string, object>() : Json.Obj(text);
        }

        public void CheckKey() => Send(HttpMethod.Get, "/account");

        public class InstanceInfo { public string Id, Ip, Created, Status, FirewallGroupId; }

        // このアプリが作ったサーバー（label = riftgate）の一覧
        public List<InstanceInfo> ListInstances()
        {
            var r = Send(HttpMethod.Get, "/instances?label=riftgate&per_page=100");
            var list = new List<InstanceInfo>();
            if (!r.ContainsKey("instances") || !(r["instances"] is ArrayList)) return list;
            foreach (Dictionary<string, object> i in (ArrayList)r["instances"])
            {
                if ((i["label"] as string) != "riftgate") continue;
                list.Add(new InstanceInfo
                {
                    Id = i["id"] as string,
                    Ip = i["main_ip"] as string,
                    Created = i.ContainsKey("date_created") ? i["date_created"] as string : "",
                    Status = i["status"] as string,
                    FirewallGroupId = i.ContainsKey("firewall_group_id") ? i["firewall_group_id"] as string : null,
                });
            }
            return list;
        }

        // 今月の通信量の合計（バイト）。Vultr の返事の形は本物で確認できていないので、2 通り試す
        public long MonthTotalBytes(string instanceId)
        {
            try
            {
                var r = Send(HttpMethod.Get, "/account/bandwidth");
                var cur = (Dictionary<string, object>)((Dictionary<string, object>)r["bandwidth"])["current_month_to_date"];
                double gb = Convert.ToDouble(cur["gb_in"].ToString(), System.Globalization.CultureInfo.InvariantCulture)
                          + Convert.ToDouble(cur["gb_out"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
                return (long)(gb * 1e9);
            }
            catch (Exception ex) { Log.Write(L.T("アカウントの通信量が読めませんでした（サーバーの分で代わりに計算）: ") + ex.Message); }

            var ri = Send(HttpMethod.Get, "/instances/" + instanceId + "/bandwidth");
            long sum = 0;
            var month = DateTime.UtcNow.ToString("yyyy-MM");
            foreach (var kv in (Dictionary<string, object>)ri["bandwidth"])
            {
                if (!kv.Key.StartsWith(month)) continue;
                var d = (Dictionary<string, object>)kv.Value;
                sum += Convert.ToInt64(d["incoming_bytes"].ToString()) + Convert.ToInt64(d["outgoing_bytes"].ToString());
            }
            return sum;
        }

        public string AddSshKey(string name, string publicKey)
        {
            var r = Send(HttpMethod.Post, "/ssh-keys", new Dictionary<string, object> { { "name", name }, { "ssh_key", publicKey } });
            return (string)((Dictionary<string, object>)r["ssh_key"])["id"];
        }

        public bool SshKeyExists(string id)
        {
            try { Send(HttpMethod.Get, "/ssh-keys/" + id); return true; }
            catch { return false; }
        }

        int FindUbuntu()
        {
            var r = Send(HttpMethod.Get, "/os?per_page=500");
            var list = ((ArrayList)r["os"]).Cast<Dictionary<string, object>>();
            var u = list.Where(o => (o["name"] as string ?? "").StartsWith("Ubuntu 24.04") && (o["arch"] as string) == "x64").FirstOrDefault()
                 ?? list.Where(o => (o["name"] as string ?? "").StartsWith("Ubuntu 22.04") && (o["arch"] as string) == "x64").FirstOrDefault();
            if (u == null) throw new Exception(L.T("Ubuntu のイメージが見つかりません"));
            return Convert.ToInt32(u["id"]);
        }

        public class Place
        {
            public string Id, City, Country, Continent;
            public double MonthlyCost;
            public string Name => City + " (" + Country + ")";
            public override string ToString() => L.F("{0}　月 {1} ドル", Name, MonthlyCost.ToString("0.##"));
        }

        List<Dictionary<string, object>> SmallPlans()
        {
            var r = Send(HttpMethod.Get, "/plans?type=vc2&per_page=500");
            return ((ArrayList)r["plans"]).Cast<Dictionary<string, object>>()
                .Where(p => p.ContainsKey("locations") && Convert.ToInt32(p["ram"]) >= 1024)
                .OrderBy(p => Convert.ToDouble(p["monthly_cost"]))
                .ToList();
        }

        // サーバーを作れる場所の一覧。この PC の国 → 同じ大陸 → そのほか の順に並べる
        public List<Place> Places(string homeCountry)
        {
            var plans = SmallPlans();
            var r = Send(HttpMethod.Get, "/regions?per_page=500");
            var list = new List<Place>();
            foreach (Dictionary<string, object> g in (ArrayList)r["regions"])
            {
                var id = (string)g["id"];
                var plan = plans.FirstOrDefault(p => ((ArrayList)p["locations"]).Contains(id));
                if (plan == null) continue;
                list.Add(new Place { Id = id, City = (string)g["city"], Country = (string)g["country"], Continent = (string)g["continent"], MonthlyCost = Convert.ToDouble(plan["monthly_cost"]) });
            }
            var homeContinent = list.Where(p => p.Country == homeCountry).Select(p => p.Continent).FirstOrDefault();
            return list.OrderBy(p => p.Country == homeCountry ? 0 : p.Continent == homeContinent ? 1 : 2)
                       .ThenBy(p => p.MonthlyCost).ThenBy(p => p.City).ToList();
        }

        // その場所で使える、メモリ 1GB 以上で一番安いプラン
        Dictionary<string, object> FindPlan(string region)
        {
            var plan = SmallPlans().FirstOrDefault(p => ((ArrayList)p["locations"]).Contains(region));
            if (plan == null) throw new Exception(L.F("この場所（{0}）で使えるプランが見つかりません。別の場所を選んでください。", region));
            return plan;
        }

        public string CreateInstance(string region, string userData, string sshKeyId, string firewallGroupId, out int bandwidthGb)
        {
            var plan = FindPlan(region);
            bandwidthGb = plan.ContainsKey("bandwidth") ? Convert.ToInt32(plan["bandwidth"]) : 1024;
            var body = new Dictionary<string, object>
            {
                { "region", region },
                { "plan", (string)plan["id"] },
                { "os_id", FindUbuntu() },
                { "label", "riftgate" },
                { "hostname", "riftgate" },
                { "sshkey_id", new[] { sshKeyId } },
                { "user_data", Convert.ToBase64String(Encoding.UTF8.GetBytes(userData)) },
                { "backups", "disabled" },
                { "enable_ipv6", false },
            };
            if (!string.IsNullOrEmpty(firewallGroupId)) body["firewall_group_id"] = firewallGroupId;
            var r = Send(HttpMethod.Post, "/instances", body);
            return (string)((Dictionary<string, object>)r["instance"])["id"];
        }

        // Vultr のファイアウォール：443 は誰でも（友達用）、22（SSH）はこの家の IP からだけ。
        // 22 番を世界に見せないので、検閲側に「SSH と 443 だけのサーバー」と見分けられにくく、パスワード総当たりもされない
        public string EnsureFirewall(string groupId, string homeIp)
        {
            if (!System.Net.IPAddress.TryParse(homeIp, out var hip) || hip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                throw new Exception(L.T("家の IP が分かりません"));
            if (string.IsNullOrEmpty(groupId) || !Exists("/firewalls/" + groupId))
            {
                var g = Send(HttpMethod.Post, "/firewalls", new Dictionary<string, object> { { "description", "riftgate" } });
                groupId = (string)((Dictionary<string, object>)g["firewall_group"])["id"];
            }
            var want = new List<Tuple<string, string, int>> { Tuple.Create("443", "0.0.0.0", 0), Tuple.Create("22", homeIp, 32) };
            var r = Send(HttpMethod.Get, "/firewalls/" + groupId + "/rules?per_page=500");
            var have = r.ContainsKey("firewall_rules") && r["firewall_rules"] is ArrayList a ? a.Cast<Dictionary<string, object>>().ToList() : new List<Dictionary<string, object>>();
            foreach (var rule in have)
            {
                var key = Tuple.Create(Convert.ToString(rule["port"]), Convert.ToString(rule["subnet"]), Convert.ToInt32(rule["subnet_size"]));
                bool ok = Convert.ToString(rule["ip_type"]) == "v4" && Convert.ToString(rule["protocol"]) == "tcp" && want.Contains(key);
                if (ok) want.Remove(key);
                else Send(HttpMethod.Delete, "/firewalls/" + groupId + "/rules/" + Convert.ToString(rule["id"]));
            }
            foreach (var w in want)
                Send(HttpMethod.Post, "/firewalls/" + groupId + "/rules", new Dictionary<string, object>
                {
                    { "ip_type", "v4" }, { "protocol", "tcp" }, { "port", w.Item1 }, { "subnet", w.Item2 }, { "subnet_size", w.Item3 }, { "notes", "riftgate" },
                });
            return groupId;
        }

        public string InstanceFirewall(string instanceId)
        {
            var inst = (Dictionary<string, object>)Send(HttpMethod.Get, "/instances/" + instanceId)["instance"];
            return inst.ContainsKey("firewall_group_id") ? inst["firewall_group_id"] as string : null;
        }

        public void AttachFirewall(string instanceId, string groupId) =>
            Send(new HttpMethod("PATCH"), "/instances/" + instanceId, new Dictionary<string, object> { { "firewall_group_id", groupId } });

        // Vultr に預けた初期設定（SSH のホスト鍵を含む）を、使い終わったら中身の無いものに置き換える
        public void ClearUserData(string instanceId) =>
            Send(new HttpMethod("PATCH"), "/instances/" + instanceId, new Dictionary<string, object> { { "user_data", Convert.ToBase64String(Encoding.UTF8.GetBytes("#!/bin/true\n")) } });

        bool Exists(string path)
        {
            try { Send(HttpMethod.Get, path); return true; }
            catch (Exception ex) when (ex.Message.Contains("404")) { return false; }
        }

        // 起動して IP がつくまで待つ
        public string WaitActive(string id, Action<string> progress, CancellationToken ct)
        {
            var until = DateTime.Now.AddMinutes(10);
            while (DateTime.Now < until)
            {
                ct.ThrowIfCancellationRequested();
                var inst = (Dictionary<string, object>)Send(HttpMethod.Get, "/instances/" + id)["instance"];
                var ip = inst["main_ip"] as string;
                var status = inst["status"] as string;
                var power = inst["power_status"] as string;
                progress?.Invoke(L.F("サーバーを起動中…（{0}）", status));
                if (status == "active" && power == "running" && Ssh.ValidIp(ip) && ip != "0.0.0.0")
                    return ip;
                Thread.Sleep(5000);
            }
            throw new Exception(L.T("サーバーの起動が 10 分たっても終わりません"));
        }

        public void DeleteInstance(string id)
        {
            try { Send(HttpMethod.Delete, "/instances/" + id); }
            catch (Exception ex) when (ex.Message.Contains("404")) { } // もう無い
        }

        // この PC から見たインターネット上の IP（ファイアウォールの許可に使う）。Cloudflare の公開ページで調べる
        public static string HomePublicIp()
        {
            foreach (var url in new[] { "https://1.1.1.1/cdn-cgi/trace", "https://www.cloudflare.com/cdn-cgi/trace" })
            {
                try
                {
                    using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
                    {
                        var t = http.GetStringAsync(url).GetAwaiter().GetResult();
                        foreach (var line in t.Split('\n'))
                            if (line.StartsWith("ip=") && System.Net.IPAddress.TryParse(line.Substring(3).Trim(), out var ip) &&
                                ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                                return ip.ToString();
                    }
                }
                catch (Exception ex) { Log.Write(L.T("IP の確認に失敗: ") + ex.Message); }
            }
            return null;
        }
    }

    // VPS の初期設定スクリプト（cloud-init の user_data として渡す）。
    // 秘密（REALITY の鍵や友達の ID）はここに入れない：user_data は VPS の中から誰でも読めるため。設定は起動後に SSH で送る
    static class CloudInit
    {
        // Xray の Linux 版（build.ps1 と同じ版）
        public const string XrayVersion = "v26.11.9";
        public const string XrayLinuxSha256 = "b651f7e1d9966ee2c1b1ee1bf8b52c72771824d3065dce96bbc8bcc19ed95f82";       // Xray-linux-64.zip
        public const string XrayLinuxArm64Sha256 = "64ed6858982a7f5eb85d88b811089063bd4f17561f4c8f44e0f1dc8e6f6430be";  // Xray-linux-arm64-v8a.zip
        public const string Dir = "/usr/local/etc/riftgate";
        public const string Lock = "/run/riftgate.lock";

        // 「お知らせ係」：友達のアプリに、その人の今月の使用量と、新しい友達用アプリを渡す。
        // サーバーの中（127.0.0.1）でだけ待ち受け、外からは直接つながらない。友達は中継を通して、
        // info.riftgate という名前で届く（Xray がここへ回す）。使用量は自分の ID（UUID）を知っている人にしか見えない
        public const int DevicesInfoVersion = 12;   // デバイスの登録を受け付けるお知らせ係の版（これより前のサーバーには、招待の鍵の制限を入れない）
        public const int InfoVersion = 29;   // 29：出口の決まりと利用者の追加を、中継を再起動せずに反映する。28：友達がデバイスの数を増やすよう頼む（more。PC の持ち主が許可した友達だけ。決めるのも PC の持ち主）。27：デバイスの種類に VR（vr）。同じデバイスが種類を知らせ直したら、種類だけ直す。26：Android の友達用アプリの配布（/client/android.json・/client/Riftgate.apk）。25：安全のための見直し（設定が変わる頼みは 1 時間に 6 回まで・再起動の前に通信量を控えに足す・再起動は 5 秒に 1 回まで・知らせは 1 分に 20 回まで・遅い接続を切る・geo.txt を安全に開く・広すぎる範囲を捨てる・Xray の管理用の窓口を守る）。24：国の判定の知らせですぐ動く係（where）を 2 秒に 1 回までにする（連打で重くならないように）。23：友達がいる国を国のコードで（place：auto / none / JP など。その国のサイトは中継を通さない）。国ごとの IP の範囲を配る（/cc/JP）。22：友達のアプリが国の判定を知らせたら、すぐ送り元の IP で国を決める（where。1 分待たない）。21：送り元の IP の国名（ipcc：JP など。表示だけ）。IP の登録機関の公開一覧から geo.py が 7 日ごとに作る。20：デバイスの送り元の IP で中国かを決め（ipc。IP は保存しない）、友達のアプリとホストに渡す。中国の IP の範囲（cn-ip.txt）は PC が置く。19：友達ごとの国（clients[].region）と、友達が自分で家から出すのを許可するか（home_ok。許可していなければ頼みを受けない）。18：友達のアプリが、そのデバイスの国の判定を知らせる（report）。デバイスごとの今月の通信量と速さも数える。17：使用量の返事に、友達がいる国（region：auto / cn / other。中国のときだけ中国のサイトなどを直接つなぐ）。16：使用量の返事に、このリンクのデバイスの一覧（友達のアプリの「デバイスを管理」）。15：台数がいっぱいのとき、新しいデバイスから、1 日使っていないデバイスを外せる（kick）。14：友達が自分のデバイスの登録を外せる（deactivate）。13：前からいる友達は、デバイスを登録するまで招待の鍵のままで使える（strict）。12：デバイスの登録（1 つのリンクで使えるデバイスの数）。11：IP を変えたときの引っ越し先（move.json）。3：サーバーだけで通信量を数え、上限で止める係（usage.py）を追加。4：友達ごとの上限。5：ゲームの動画用の ID。6：友達が自分で出口を変える。7：家の出口の順番待ち。8：出口の切り替えの残り回数。9：お願いだけを読む軽い確認（requests）。10：家から出すサイトとアプリの一覧
        public const string InfoDir = "/var/lib/riftgate-info";
        public const int InfoPort = 10086;
        public const string InfoUser = "riftgate-info";   // お知らせ係だけのユーザー（Xray の設定や鍵は読めない）

        public const string InfoScript =
@"import http.client, json, os, re, shutil, socket, socketserver, threading, time
from http.server import HTTPServer, BaseHTTPRequestHandler
http.client._MAXHEADERS = 20
http.client._MAXLINE = 4096
D = '/var/lib/riftgate-info'
SLOTS = threading.BoundedSemaphore(48)
# 国の判定の知らせは、1 人の友達につき 1 分に 20 回まで（連打で、すぐ動く係を休みなく動かせないように）
REPS = {}
REPS_LOCK = threading.Lock()
def rep_ok(inv):
    now = time.time()
    with REPS_LOCK:
        for k in [k for k, v in REPS.items() if now - v[0] > 60]:
            del REPS[k]
        v = REPS.get(inv)
        if v is None:
            REPS[inv] = [now, 1]
            return True
        v[1] += 1
        return v[1] <= 20
# 台数のお願いは、1 人の友達につき 30 秒に 1 回まで（連打で PC の持ち主のログや確認を増やせないように）
MORES = {}
def more_rate_ok(u):
    now = time.time()
    with REPS_LOCK:
        for k in [k for k, v in MORES.items() if now - v > 30]:
            del MORES[k]
        if u in MORES:
            return False
        MORES[u] = now
        return True
class S(socketserver.ThreadingMixIn, HTTPServer):
    daemon_threads = True
    request_queue_size = 48
    def process_request(self, request, client_address):
        if not SLOTS.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, client_address)
        except Exception:
            SLOTS.release()
            raise
    def process_request_thread(self, request, client_address):
        try:
            super().process_request_thread(request, client_address)
        finally:
            SLOTS.release()
U = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$')
# 友達が自分で出口を変える（0 = ふつうに戻す）。ここではお願いを置くだけで、変えるのは PC（PC が動いていないと家からは出られないため）
X = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/exit/(0|30|60|180|1440)$')
# デバイスの登録（友達のアプリが初めてつないだとき）：頼む（POST）と、返事を読む（GET）。決めるのは root の通信量係（usage.py activate）
AP = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/activate/(win|android|vr)/([0-9a-f]{16})$')
AG = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/activate/([0-9a-f]{16})$')
# 友達が自分のデバイスの登録を外す（ライセンスの「この PC の認証を外す」と同じ）。そのデバイスだけが持つ鍵で頼むので、ほかの人は外せない。返事は AG で読む
DP = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/deactivate/([0-9a-f]{16})$')
# 台数がいっぱいの新しいデバイスが、使っていないデバイス（最後に使ってから 1 日たったもの）を外す。外すデバイスは一覧の印（h）で選ぶ。返事は AG で読む
KP = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/kick/([0-9a-f]{16})/([0-9a-f]{12})$')
# 友達のアプリが、このデバイスで決めた国（中国 / 中国以外）とその決め手を知らせる（ホストの「デバイス」一覧に出すだけ）。
# そのデバイスだけが持つ鍵で知らせるので、ほかの人はほかのデバイスの分を書けない。読むのは root の通信量係
RP = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/report/([0-9a-f]{16})/(cn|other|none|[A-Z]{2})/(host|tz|region|lang|net|sim|keep|probe|ip)$')
# 国ごとの IP の範囲（友達のアプリが、その国のサイトを中継に通さないのに使う。root の通信量係が geo.txt から作って置く）
CC = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/cc/([A-Z]{2})$')
# 友達が「デバイスの数を n 台に増やして」と頼む。ここではお願いを置くだけで、決めるのは PC の持ち主（毎回 PC の画面で聞く）。
# 1 人の友達のお願いは 1 つだけ（頼み直したら書き直す）。返事は使用量の表（more）に載る。PC の持ち主が許可した友達だけ（more_ok）
MO = re.compile(r'^/u/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/more/([2-9]|10)$')
def known(u):
    try:
        with open(D + '/usage.json') as f:
            e = json.load(f).get(u)
    except Exception:
        e = None
    return e if isinstance(e, dict) else None
# IP を変えたとき、PC が古いサーバーに置いていく新しいリンク（PC の鍵で署名済み。友達のアプリが確かめる）
def move(u):
    try:
        with open(D + '/move.json', encoding='utf-8-sig') as f:
            m = json.load(f).get(u)
    except Exception:
        return None
    if isinstance(m, dict) and isinstance(m.get('link'), str) and isinstance(m.get('sig'), str) and len(m['link']) <= 2000 and len(m['sig']) <= 200:
        return {'link': m['link'], 'sig': m['sig']}
    return None
FILES = {'/client/version.json': ('client/version.json', 'application/json'),
         '/client/RiftgateClient.exe': ('client/RiftgateClient.exe', 'application/octet-stream'),
         '/client/android.json': ('client/android.json', 'application/json'),
         '/client/Riftgate.apk': ('client/Riftgate.apk', 'application/octet-stream')}
class H(BaseHTTPRequestHandler):
    server_version = 'riftgate'
    sys_version = ''
    timeout = 15
    def log_message(self, *a):
        pass
    # 頼みの頭（1 行目と見出し）は 10 秒以内に届かなければ切る（少しずつ送って、つなぐ枠を占め続けられないように）
    def handle(self):
        self._t = threading.Timer(10, self._cut)
        self._t.daemon = True
        self._t.start()
        try:
            super().handle()
        finally:
            self._t.cancel()
    def _cut(self):
        try:
            self.connection.shutdown(socket.SHUT_RDWR)
        except Exception:
            pass
    def parse_request(self):
        ok = super().parse_request()
        self._t.cancel()
        return ok
    def head(self, code, ctype, size):
        self.send_response(code)
        self.send_header('Content-Type', ctype)
        self.send_header('Content-Length', str(size))
        self.send_header('Cache-Control', 'no-store')
        self.end_headers()
    def small(self, code, body):
        self.head(code, 'application/json', len(body))
        self.wfile.write(body)
    def do_GET(self):
        p = self.path.split('?', 1)[0]
        m = U.match(p)
        if m:
            e = known(m.group(1))
            if e is None:
                return self.small(404, b'{}')
            e['now'] = time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())
            mv = move(m.group(1))
            if mv:
                e['move'] = mv
            return self.small(200, json.dumps(e).encode())
        m = AG.match(p)
        if m:
            # まだ決めていない頼みがあれば「まだ」（前の返事が残っていても、それを読ませない）
            if os.path.lexists(D + '/act-req/' + m.group(1) + '.' + m.group(2)):
                return self.small(404, b'{}')
            try:
                with open(D + '/act/' + m.group(1) + '.' + m.group(2) + '.json') as f:
                    body = f.read(4096).encode()
            except OSError:
                return self.small(404, b'{}')   # まだ決まっていない
            return self.small(200, body)
        m = CC.match(p)
        if m:
            if known(m.group(1)) is None:
                return self.small(404, b'{}')
            try:
                fh = open(D + '/cc/' + m.group(2) + '.txt', 'rb')
            except OSError:
                return self.small(404, b'{}')
            with fh:
                self.head(200, 'text/plain', os.fstat(fh.fileno()).st_size)
                shutil.copyfileobj(fh, self.wfile, 65536)
            return
        if p in FILES:
            name, ctype = FILES[p]
            try:
                fh = open(D + '/' + name, 'rb')
            except OSError:
                return self.small(404, b'{}')
            with fh:
                self.head(200, ctype, os.fstat(fh.fileno()).st_size)
                shutil.copyfileobj(fh, self.wfile, 65536)
            return
        self.small(404, b'{}')
    def do_POST(self):
        self.close_connection = True   # 本文は読まない
        p = self.path.split('?', 1)[0]
        a = AP.match(p)
        dm = None if a else DP.match(p)
        km = None if a or dm else KP.match(p)
        if a or dm or km:
            hh = ''
            if a:
                inv, kind, key = a.group(1), a.group(2), a.group(3)
            elif dm:
                inv, kind, key = dm.group(1), 'remove', dm.group(2)
            else:
                inv, kind, key, hh = km.group(1), 'kick', km.group(2), km.group(3)
            if known(inv) is None:
                return self.small(404, b'{}')
            try:
                # 頼みすぎ（決める側が追いつくまで待ってもらう）。返事は 1 日残るので、返事が多すぎるときも受けない（ファイルで埋まらないように）。
                # 1 人の友達が連打しても、ほかの友達の登録を止められないよう、1 人あたりの数も決める
                # （前に返事をもらったデバイスの聞き直しは、同じファイルを書き直すだけなので数えない）
                q = os.listdir(D + '/act-req')
                done = os.listdir(D + '/act')
                me = inv + '.'
                again = me + key + '.json' in done
                if len(q) > 50 or len(done) > 5000 or sum(n.startswith(me) for n in q) >= 3 \
                        or (not again and sum(n.startswith(me) for n in done) >= 20):
                    return self.small(503, b'{}')
                tmp = D + '/act-req/' + inv + '.' + key + '.tmp'
                with open(tmp, 'w') as f:
                    json.dump({'k': kind, 'h': hh, 't': int(time.time())}, f)
                os.replace(tmp, D + '/act-req/' + inv + '.' + key)
            except Exception:
                return self.small(500, b'{}')
            return self.small(202, b'{}')
        r = RP.match(p)
        if r:
            inv, key = r.group(1), r.group(2)
            if known(inv) is None:
                return self.small(404, b'{}')
            if not rep_ok(inv):
                return self.small(503, b'{}')
            try:
                # 多すぎるときは受けない（通信量係が 1 分ごとに読んで消す）。1 人の友達の分は、デバイスの数の上限（10）より少し多くまで
                q = os.listdir(D + '/rep')
                name = inv + '.' + key
                if len(q) > 200 or (name not in q and sum(n.startswith(inv + '.') for n in q) >= 12):
                    return self.small(503, b'{}')
                tmp = D + '/rep/' + name + '.tmp'
                with open(tmp, 'w') as f:
                    json.dump({'r': r.group(3), 'w': r.group(4), 't': int(time.time())}, f)
                os.replace(tmp, D + '/rep/' + name)
            except Exception:
                return self.small(500, b'{}')
            return self.small(202, b'{}')
        mo = MO.match(p)
        if mo:
            e = known(mo.group(1))
            if e is None:
                return self.small(404, b'{}')
            n, mx = int(mo.group(2)), e.get('max')
            # 許可されていない・制限なし・今の数より多くない頼みは受けない
            if e.get('more_ok') is not True or not isinstance(mx, int) or mx <= 0 or n <= mx:
                return self.small(403, b'{}')
            if not more_rate_ok(mo.group(1)):
                return self.small(429, b'{}')
            t = int(time.time())
            try:
                tmp = D + '/req/' + mo.group(1) + '.more.tmp'
                with open(tmp, 'w') as f:
                    json.dump({'n': n, 't': t}, f)
                os.replace(tmp, D + '/req/' + mo.group(1) + '.more')
            except Exception:
                return self.small(500, b'{}')
            return self.small(202, json.dumps({'t': t}).encode())
        m = X.match(p)
        e = known(m.group(1)) if m else None
        if e is None:
            return self.small(404, b'{}')
        if m.group(2) != '0' and e.get('home_ok') is False:   # 家から出すのを許可されていない（ふつうに戻す頼みは受ける）
            return self.small(403, b'{}')
        u = m.group(1)
        try:
            tmp = D + '/req/' + u + '.tmp'
            with open(tmp, 'w') as f:
                json.dump({'m': int(m.group(2)), 't': int(time.time())}, f)
            os.replace(tmp, D + '/req/' + u)
        except Exception:
            return self.small(500, b'{}')
        self.small(200, b'{}')
S(('127.0.0.1', 10086), H).serve_forever()
";

        // サーバーで 1 分ごとに動く「通信量係」。PC がオフでも：
        //  ・友達ごとの通信量を数える（Xray の数字を読むのはこの係だけ。PC は「前回からの増えた分」をこの係から受け取る）
        //  ・今月の上限（PC が limits.json で渡す）を超えた友達を、Xray の設定から外す
        //  ・月が替わったら（UTC）数字を 0 に戻し、外していた友達を戻す
        //  ・友達のアプリに見せる使用量の表（usage.json）を作る
        public const string UsageScript =
@"import datetime, hashlib, json, os, re, shutil, stat, subprocess, sys, tempfile, uuid
os.umask(0o077)
R = os.environ.get('RIFTGATE_TEST_ROOT', '')   # 手元で試すときだけ（ふつうは空）
D = R + '/usr/local/etc/riftgate'
C = D + '/config.json'
DIRTY = D + '/config.pending'   # ディスクと動いている設定が揃ったことを確かめるまで残す
L = D + '/limits.json'
ST = D + '/usage-state.json'
DV = D + '/devices.json'   # 友達ごとの登録したデバイス（サーバーが決める。PC は控えを持つ）
REG = D + '/registered.json'   # 一度でもデバイスを登録した友達（全部外しても、招待の鍵だけでは出られないままにする）
I = R + '/var/lib/riftgate-info'
XRAY = os.environ.get('RIFTGATE_TEST_XRAY', '/opt/riftgate/xray')
API = '127.0.0.1:' + (os.environ.get('RIFTGATE_TEST_API_PORT', '10085') if R else '10085')
UUID = re.compile(r'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
UTAIL = re.compile(r'([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$')
KEY = re.compile(r'^[0-9a-f]{16}$')
KINDS = ('win', 'android', 'vr')   # vr：Android の VR ヘッドセット（Meta Quest・PICO など）
WHY = ('host', 'tz', 'region', 'lang', 'net', 'sim', 'keep', 'probe', 'ip')   # 国の決め手（ホストの指定・時間帯・地域の設定・言語・携帯の電波・SIM・前回のまま・接続の試し・IP）
CNL = D + '/cn-ip.txt'   # 中国の IP の範囲（PC が Xray の geoip.dat から作って置く）
PLACE = re.compile(r'^(auto|none|[A-Z]{2})$')   # 友達がいる国の設定（自動・全部中継・国のコード）
RVAL = re.compile(r'^(cn|other|none|[A-Z]{2})$')   # デバイスが知らせた判定（cn / other は前の版のアプリ）
GEO = R + '/var/lib/riftgate-geo/geo.txt'   # IP の国の一覧（geo.py が IP の登録機関の公開一覧から作る。国名の表示と、友達の国の IP の範囲（直接つなぐ所）に使う）
CCODE = re.compile(r'^[A-Z]{2}$')

def geo_open():  # geo.txt を開く。geo.txt は IP の国の係（root ではない）が書くので、リンク・特殊なファイル・大きすぎるものは開かない
    try:
        fd = os.open(GEO, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    except OSError:
        return None
    f = os.fdopen(fd)
    s = os.fstat(fd)
    if not stat.S_ISREG(s.st_mode) or s.st_size > 64 << 20:
        f.close()
        return None
    return f

def load_geo():  # IP の国の一覧を、版（4 / 6）ごとの（始めの並び, 終わりの並び, 国の並び）にする。無ければ None
    r = {4: ([], [], []), 6: ([], [], [])}
    f = geo_open()
    if f is None:
        return None
    try:
        with f:
            for line in f:
                p = line.split()
                if len(p) != 4 or p[0] not in ('4', '6') or not CCODE.match(p[3]):
                    continue
                try:
                    a, b = int(p[1], 16), int(p[2], 16)
                except ValueError:
                    continue
                s, e, c = r[int(p[0])]
                s.append(a); e.append(b); c.append(sys.intern(p[3]))
    except OSError:
        return None
    return r if r[4][0] else None

def geo_cc(g, ip):  # IP の国（JP など。わからない・自分のネットワークの中の IP なら空）
    import bisect, ipaddress
    try:
        a = ipaddress.ip_address(str(ip).strip('[]'))
    except ValueError:
        return ''
    if a.version == 6 and a.ipv4_mapped:
        a = a.ipv4_mapped
    if a.is_private or a.is_loopback or a.is_link_local:
        return ''
    s, e, c = g[a.version]
    x = int(a)
    i = bisect.bisect_right(s, x) - 1
    return c[i] if i >= 0 and e[i] >= x else ''

def load_cn():  # 中国の IP の範囲を、（始め, 終わり）の並びにする（IPv4 と IPv6 は別）。無ければ None
    import ipaddress
    r = {4: [], 6: []}
    try:
        with open(CNL) as f:
            for line in f:
                try:
                    n = ipaddress.ip_network(line.strip(), strict=False)
                except ValueError:
                    continue
                r[n.version].append((int(n.network_address), int(n.broadcast_address)))
    except OSError:
        return None
    for v in r:
        r[v].sort()
    return r if r[4] else None

def in_cn(cn, ip):  # 中国の IP か（わからない・自分のネットワークの中の IP なら None）
    import bisect, ipaddress
    try:
        a = ipaddress.ip_address(str(ip).strip('[]'))
    except ValueError:
        return None
    if a.version == 6 and a.ipv4_mapped:
        a = a.ipv4_mapped
    if a.is_private or a.is_loopback or a.is_link_local:
        return None
    rs = cn[a.version]
    x = int(a)
    i = bisect.bisect_right(rs, (x, 1 << 130)) - 1
    return i >= 0 and rs[i][0] <= x <= rs[i][1]

def set_ipc(d, es, online, cn, geo, stamp):  # 送り元の IP で国を決める（IP そのものは残さない）
    ip = next((online[e] for e in es if e in online), None)
    c = in_cn(cn, ip) if ip and cn else None
    if c is None:
        return
    d['ipc'], d['ipt'] = ('cn' if c else 'other'), stamp
    if geo:
        d['ipcc'] = geo_cc(geo, ip)
    elif (d.get('ipcc') == 'CN') != c:   # 一覧がまだ無い：中国かどうかが変わったら、前の国は消す
        d['ipcc'] = ''

def read_online():  # 今つないでいる名前ごとの、一番最近の送り元の IP（国を決めるのに使うだけで、保存しない）
    try:
        r = subprocess.run([XRAY, 'api', 'statsonlineiplist', '--server=127.0.0.1:10085', '-all'], capture_output=True, text=True, timeout=20)
        o = json.loads(r.stdout[r.stdout.index('{'):]) if r.returncode == 0 else None
    except Exception:
        o = None
    out = {}
    for u in (o or {}).get('users') or []:
        if not isinstance(u, dict):
            continue
        e = str(u.get('email') or '')
        if not e:
            p = str(u.get('name') or '').split('>>>')
            e = p[1] if len(p) >= 2 else ''
        ips = u.get('ips')
        items = []
        if isinstance(ips, list):
            items = [(str(x.get('ip') or ''), num(x.get('lastSeen', x.get('last_seen', 0)))) for x in ips if isinstance(x, dict)]
        elif isinstance(ips, dict):
            items = [(str(k), num(v)) for k, v in ips.items()]
        items = [x for x in items if x[0]]
        if e and items:
            out[e] = max(items, key=lambda x: x[1])[0]
    return out

def load(p, default):
    try:
        with open(p) as f:
            return json.load(f)
    except Exception:
        return default

def save(p, obj, mode=0o600, group=None):
    tmp = p + '.new'
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, mode)
    with os.fdopen(fd, 'w') as f:
        json.dump(obj, f)
    if group and not R:
        shutil.chown(tmp, 'root', group)
        os.chmod(tmp, mode)
    os.replace(tmp, p)

def num(v):
    try:
        return max(0, int(v))
    except Exception:
        return 0

def bank():  # Xray のメモリの中の通信量を読んで（読むと 0 に戻る）、控え（pending）に足す。再起動で数字が消えて上限を逃れられないように
    got, _, _ = read_stats()
    if not got:
        return
    st = load(ST, {})
    p = {k: num(v) for k, v in (st.get('pending') or {}).items()}
    for u, b in got.items():
        p[u] = p.get(u, 0) + b
    st['pending'] = p
    save(ST, st)

def restart():
    if R:
        return
    try:
        bank()
    except Exception as e:
        print('bank error:', e, file=sys.stderr)
    # 続けて頼まれても 5 秒に 1 回まで（全員の接続が切れ続けないように。systemd の起動回数の制限にもかからないように）
    import time
    RS = '/run/riftgate-restart.stamp'
    try:
        gap = time.time() - os.path.getmtime(RS)
        if 0 <= gap < 5:
            time.sleep(5 - gap)
    except OSError:
        pass
    with open(RS, 'a'):
        pass
    os.utime(RS)
    return subprocess.run(['systemctl', 'restart', 'riftgate']).returncode == 0 \
        and subprocess.run(['systemctl', 'is-active', '--quiet', 'riftgate']).returncode == 0

def owner(email):  # 'v:'+友達、'd:'+デバイス+':'+友達、'v:'+デバイス+':'+友達 は、その友達の分として数える
    m = UTAIL.search(email)
    return m.group(1) if m else email

def read_stats():  # 友達ごとの合計と、通信があった名前（デバイスごとの最後に使った時刻のため）と、名前ごとの数字（デバイスごとの通信量のため）
    try:
        r = subprocess.run([XRAY, 'api', 'statsquery', '--server=127.0.0.1:10085', '-pattern', 'user', '-reset'],
                           capture_output=True, text=True, timeout=20)
        o = json.loads(r.stdout[r.stdout.index('{'):]) if r.returncode == 0 else None
    except Exception:
        o = None
    out = {}
    active = set()
    per = {}
    for s in (o or {}).get('stat') or []:
        p = str(s.get('name', '')).split('>>>')
        if len(p) >= 4 and p[0] == 'user' and p[2] == 'traffic':
            v = num(s.get('value', 0))
            u = owner(p[1])
            out[u] = out.get(u, 0) + v
            per[p[1]] = per.get(p[1], 0) + v
            if v > 0:
                active.add(p[1])
    return out, active, per

def take_requests():  # 友達が自分で出した「出口を変えて」のお願い（お知らせ係が置いたもの）を読んで消す
    reqs = {}
    Q = I + '/req'
    for n in (os.listdir(Q) if os.path.isdir(Q) else []):
        if not UUID.match(n):
            continue
        try:
            fd = os.open(Q + '/' + n, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
            with os.fdopen(fd) as f:
                if stat.S_ISREG(os.fstat(f.fileno()).st_mode):
                    o = json.loads(f.read(256))
                    if int(o['m']) in (0, 30, 60, 180, 1440):
                        reqs[n] = {'m': int(o['m']), 't': int(o['t'])}
        except Exception:
            pass
        try:
            os.unlink(Q + '/' + n)
        except Exception:
            pass
    return reqs

MORE = re.compile(r'^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.more$')
def take_more():  # 友達の「デバイスの数を増やして」のお願い（お知らせ係が置いたもの）を読んで消す。決めるのは PC の持ち主
    out = {}
    Q = I + '/req'
    for n in (os.listdir(Q) if os.path.isdir(Q) else []):
        m = MORE.match(n)
        if not m:
            continue
        # 先に別の名前に移してから読む（読んでから消すまでに届いた新しいお願いを、読まずに消さないように）
        try:
            os.rename(Q + '/' + n, Q + '/' + n + '.take')
        except Exception:
            continue
        n += '.take'
        try:
            fd = os.open(Q + '/' + n, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
            with os.fdopen(fd) as f:
                if stat.S_ISREG(os.fstat(f.fileno()).st_mode):
                    o = json.loads(f.read(256))
                    k = int(o['n'])
                    if 2 <= k <= 10:
                        out[m.group(1)] = {'n': k, 't': int(o['t'])}
        except Exception:
            pass
        try:
            os.unlink(Q + '/' + n)
        except Exception:
            pass
    return out

def more_of(c):  # PC の持ち主の返事（友達のアプリに見せる）：n 台のお願いに wait / yes / no、t はお願いの時刻
    m = c.get('more')
    if isinstance(m, dict) and m.get('st') in ('wait', 'yes', 'no'):
        try:
            return {'n': max(0, min(10, int(m['n']))), 'st': m['st'], 't': max(0, int(m['t']))}
        except Exception:
            pass
    return None

def make_cc():  # 国ごとの IP の範囲（1 行 1 つの CIDR）を、友達のアプリが読める所に置く（geo.txt が新しくなったときだけ作り直す）
    import ipaddress
    out = I + '/cc'
    try:
        gm = os.path.getmtime(GEO)
    except OSError:
        return
    try:
        if os.path.getmtime(out + '/.made') >= gm:
            return
    except OSError:
        pass
    by = {}
    f = geo_open()
    if f is None:
        return
    with f:
        for line in f:
            p = line.split()
            if len(p) != 4 or p[0] not in ('4', '6') or not CCODE.match(p[3]):
                continue
            A = ipaddress.IPv4Address if p[0] == '4' else ipaddress.IPv6Address
            low = 8 if p[0] == '4' else 16   # これより広い範囲は分けて書く（友達のアプリは、広すぎる範囲を受け取らない）
            try:
                a, b = A(int(p[1], 16)), A(int(p[2], 16))
                if int(b) < int(a):
                    continue
                for n in ipaddress.summarize_address_range(a, b):
                    by.setdefault(p[3], []).extend(str(x) for x in (n.subnets(new_prefix=low) if n.prefixlen < low else [n]))
            except (ValueError, ipaddress.AddressValueError):
                continue
    if len(by) < 50:   # 一覧がおかしい：前のまま
        return
    os.makedirs(out, exist_ok=True)
    if not R:
        shutil.chown(out, 'root', 'riftgate-info')
        os.chmod(out, 0o750)
    for c, l in by.items():
        tmp = out + '/' + c + '.new'
        fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o640)
        with os.fdopen(fd, 'w') as f:
            f.write('\n'.join(l) + '\n')
        if not R:
            shutil.chown(tmp, 'root', 'riftgate-info')
            os.chmod(tmp, 0o640)
        os.replace(tmp, out + '/' + c + '.txt')
    for n in os.listdir(out):   # もう無い国の分は消す
        if n.endswith('.txt') and n[:-4] not in by:
            os.unlink(out + '/' + n)
    with open(out + '/.made', 'w'):
        pass
    os.utime(out + '/.made', (gm, gm))

def take_reports(dv, stamp):  # 友達のアプリが知らせた、デバイスごとの国の判定（お知らせ係が置いたもの）を読んで消す
    Q = I + '/rep'
    for n in (os.listdir(Q) if os.path.isdir(Q) else []):
        if n.endswith('.tmp'):   # お知らせ係が書いている途中（残ったものは 1 分たってから消す）
            try:
                if datetime.datetime.now().timestamp() - os.lstat(Q + '/' + n).st_mtime > 60:
                    os.unlink(Q + '/' + n)
            except Exception:
                pass
            continue
        m = re.match(r'^([0-9a-f-]{36})\.([0-9a-f]{16})$', n)
        o = None
        try:
            fd = os.open(Q + '/' + n, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
            with os.fdopen(fd) as f:
                if stat.S_ISREG(os.fstat(f.fileno()).st_mode):
                    o = json.loads(f.read(256))
        except Exception:
            pass
        try:
            os.unlink(Q + '/' + n)
        except Exception:
            pass
        if not m or not UUID.match(m.group(1)) or not isinstance(o, dict) or not RVAL.match(str(o.get('r') or '')) or o.get('w') not in WHY:
            continue
        for d in dv.get(m.group(1), []):
            if d['key'] == m.group(2):
                d['r'], d['rw'], d['rt'] = o['r'], o['w'], stamp

# ---------- デバイスの登録（ライセンスキーのように、1 つのリンクで使えるデバイスの数を決める） ----------
# 友達のリンクの ID は「招待の鍵」。友達のアプリが初めてつないだとき、このデバイス専用の ID（と動画用の ID）をもらう。
# 上限のある友達の招待の鍵は、お知らせ係（登録・使用量・更新）にしか届かない（ルールの名前 invite-block）。
# strict（PC が決める。1.3.0 から追加した友達）ははじめから、そうでない前からいる友達は、デバイスを 1 台登録してから
# 台数の上限 0 は制限なし（招待の鍵のままで使える。iPhone などほかのアプリ用）
# 一覧でデバイスを指す印（デバイスの ID そのものは、つなぐための鍵なので見せない）
def handle(d):
    return hashlib.sha256(d['id'].encode()).hexdigest()[:12]

# 使っていないデバイス：最後に使ってから（使っていなければ登録してから）1 日たった。時刻が読めなければ、使っていないとみなす
def idle(d, now):
    for k in ('seen', 'added'):
        try:
            t = datetime.datetime.strptime(d.get(k) or '', '%Y-%m-%dT%H:%M:%SZ').replace(tzinfo=datetime.timezone.utc)
            return (now - t).total_seconds() >= 86400
        except Exception:
            continue
    return True

# 友達のアプリに見せる、このリンクのデバイスの一覧（印・種類・登録した時刻・最後に使った時刻・外せるか）
def dev_list(ds, now):
    return [{'h': handle(d), 'kind': d['kind'], 'added': d['added'], 'seen': d['seen'], 'idle': idle(d, now), 'ipc': d.get('ipc') or '', 'ipcc': d.get('ipcc') or ''} for d in ds[:10]]

def maxd(c):
    return num(c.get('max', 2)) if isinstance(c, dict) else 2

def valid_dev(d):
    return isinstance(d, dict) and UUID.match(str(d.get('id', ''))) and UUID.match(str(d.get('video', ''))) \
        and KEY.match(str(d.get('key', ''))) and d.get('kind') in KINDS

def clean_dev(d):
    return {'id': d['id'], 'video': d['video'], 'key': d['key'], 'kind': d['kind'],
            'added': str(d.get('added') or '')[:32], 'seen': str(d.get('seen') or '')[:32],
            # 国の判定（デバイスが知らせたもの）と決め手と、知らせた時刻。今月の通信量（um の月の分）と、前回読んだときからの速さ（バイト/秒）
            'r': d.get('r') if RVAL.match(str(d.get('r') or '')) else '', 'rw': d.get('rw') if d.get('rw') in WHY else '',
            'rt': str(d.get('rt') or '')[:32], 'used': num(d.get('used')), 'um': str(d.get('um') or '')[:7], 'rate': num(d.get('rate')),
            # 送り元の IP で決めた国（cn / other。IP そのものは残さない）と、決めた時刻。ipcc は同じ IP の国（JP など。表示だけに使う）
            'ipc': d.get('ipc') if d.get('ipc') in ('cn', 'other') else '', 'ipt': str(d.get('ipt') or '')[:32],
            'ipcc': d.get('ipcc') if CCODE.match(str(d.get('ipcc') or '')) else ''}

# 招待の鍵では出られない友達：PC が strict にした友達と、一度でもデバイスを登録した友達
def strict_set(clients, dv):
    reg = load(REG, [])
    reg = {f for f in (reg if isinstance(reg, list) else []) if isinstance(f, str) and UUID.match(f)}
    ids = {c['id'] for c in clients}
    now = (reg | set(dv)) & ids   # 削除された友達は忘れる
    if now != reg:
        save(REG, sorted(now))
    return now | {c['id'] for c in clients if c.get('strict') is True}

def load_devices(lim, clients):
    dv = load(DV, None)
    if not isinstance(dv, dict):   # はじめて（新しいサーバー）：PC の控えから始める
        dv = {}
        for c in clients:
            ds = [clean_dev(d) for d in (c.get('devices') or []) if valid_dev(d)]
            if ds:
                dv[c['id']] = ds
    dv = {f: [clean_dev(d) for d in ds if valid_dev(d)] for f, ds in dv.items() if UUID.match(f) and isinstance(ds, list)}
    # PC で外したデバイスを消す
    gone = {str(x) for x in (lim.get('remove_devices') or [])}
    if gone:
        dv = {f: [d for d in ds if d['id'] not in gone] for f, ds in dv.items()}
    # 削除された友達のデバイスも消す
    ids = {c['id'] for c in clients}
    return {f: ds for f, ds in dv.items() if f in ids and ds}

def dev_emails(d, f):
    return ('d:' + d['id'] + ':' + f, 'v:' + d['id'] + ':' + f)

# Xray の設定に、デバイスごとの ID・招待の鍵の制限・家から出す決まりを入れる。変わったら True
def apply_devices(cfg, dv, mx, over, strict):
    changed = False
    clients = cfg['inbounds'][0]['settings']['clients']
    want = {}
    for f, ds in dv.items():
        if f in over:
            continue
        for d in ds:
            e, ve = dev_emails(d, f)
            want[e] = d['id']
            want[ve] = d['video']
    keep = []
    for c in clients:
        e = str(c.get('email', ''))
        is_dev = e.startswith('d:') or (e.startswith('v:') and e.count(':') == 2)
        if is_dev and (e not in want or want[e] != c.get('id')):
            changed = True
            continue
        keep.append(c)
    have = {str(c.get('email', '')) for c in keep}
    for e, i in want.items():
        if e not in have:
            keep.append({'id': i, 'flow': 'xtls-rprx-vision', 'email': e})
            changed = True
    cfg['inbounds'][0]['settings']['clients'] = keep
    rules = cfg.get('routing', {}).get('rules', [])
    invites = []
    for f in sorted(mx):
        if mx[f] > 0 and (dv.get(f) or f in strict):
            invites += [f, 'v:' + f]
    old = [r for r in rules if r.get('ruleTag') == 'invite-block']
    new_rules = [r for r in rules if r.get('ruleTag') != 'invite-block']
    if invites:
        at = next((i + 1 for i, r in enumerate(new_rules) if r.get('outboundTag') == 'info'), 0)
        new_rules.insert(at, {'ruleTag': 'invite-block', 'inboundTag': ['in'], 'user': sorted(invites), 'outboundTag': 'block'})
    # 家から出している友達：その友達の動画用 ID が決まりに入っていれば、デバイスごとの動画用 ID も入れる
    for r in new_rules:
        if r.get('outboundTag') == 'home' and isinstance(r.get('user'), list):
            us = [u for u in r['user'] if not (u.startswith('v:') and u.count(':') == 2)]
            homef = {u[2:] for u in us if u.startswith('v:') and UUID.match(u[2:])}
            for f in sorted(homef):
                for d in dv.get(f, []):
                    us.append(dev_emails(d, f)[1])
            if us != r['user']:
                r['user'] = us
                changed = True
    if [r.get('user') for r in old] != [r.get('user') for r in new_rules if r.get('ruleTag') == 'invite-block']:
        changed = True
    cfg['routing']['rules'] = new_rules
    return changed

def canonical(obj):
    return json.dumps(obj, sort_keys=True, separators=(',', ':'), allow_nan=False)

def config_parts(cfg):
    cfg = dict(cfg)
    routing = dict(cfg['routing'])
    rules = routing.pop('rules', [])
    cfg['routing'] = routing
    inbounds = []
    client_sets = []
    for item in cfg['inbounds']:
        item = dict(item)
        clients = None
        if isinstance(item.get('settings'), dict) and 'clients' in item['settings']:
            settings = dict(item['settings'])
            entries = settings.pop('clients')
            clients = {u['email']: u for u in entries}
            if len(clients) != len(entries) or any(not isinstance(e, str) or not e for e in clients):
                raise ValueError('ambiguous clients')
            item['settings'] = settings
        inbounds.append(item)
        client_sets.append(clients)
    cfg['inbounds'] = inbounds
    return canonical(cfg), rules, client_sets

def xray_api(cmd, *args):
    result = subprocess.run([XRAY, 'api', cmd, '--server=' + API, '-timeout=3', *args],
                            capture_output=True, encoding='utf-8', timeout=8, check=True)
    return result.stdout

def rule_summary(rules):  # lsrules は条件ではなく、ルール名と出口名だけを返す
    return [{k: r[src] for k, src in (('ruleTag', 'ruleTag'), ('tag', 'outboundTag')) if r.get(src)} for r in rules]

def tagged_rules(rules):
    # タグがないルールも、タグを変えずに条件だけ変えたルールも、順番と内容に対応した名前で確かめる。
    # config.json のルール名は変えない（usage.py は invite-block を目印にする）。
    return [dict(r, ruleTag='riftgate-' + str(i) + '-' + hashlib.sha256(canonical(r).encode()).hexdigest())
            for i, r in enumerate(rules)]

def apply_live(old, cfg):  # 鍵は呼ぶ側が持つ。False ならディスク上の新しい設定で再起動する。
    try:
        before, old_rules, old_sets = config_parts(old)
        after, rules, client_sets = config_parts(cfg)
        if before != after:
            return False
        adds = []
        for inbound, have, want in zip(cfg['inbounds'], old_sets, client_sets):
            if (have is None) != (want is None):
                return False
            if have is None:
                continue
            if any(e not in want or canonical(want[e]) != canonical(u) for e, u in have.items()):
                return False
            added = [u for e, u in want.items() if e not in have]
            if not added:
                continue
            if inbound['protocol'] != 'vless' or not inbound.get('tag'):
                return False
            # API の読み戻しで確かめられる形だけを追加する（Riftgate の利用者とデバイスの形）。
            if any(set(u) - {'email', 'id', 'flow'} or not UUID.fullmatch(u['id']) for u in added):
                return False
            if len({e.lower() for e in want}) != len(want) or len({u['id'].lower() for u in want.values()}) != len(want):
                return False
            adds.append((inbound, want, added))
        def blocked(rs):
            return {u for r in rs if r.get('ruleTag') == 'invite-block' for u in (r.get('user') or [])}
        if blocked(rules) - blocked(old_rules):
            return False   # 招待の鍵を止める変更は、今つながっている分も切るため再起動する
        live = json.loads(xray_api('lsrules')).get('rules', [])
        if live not in (rule_summary(old_rules), rule_summary(tagged_rules(old_rules))):
            return False
        # 動いている利用者が、古い設定の利用者と同じか確かめる（前の更新が途中で止まり、消したはずの利用者が残っている、などを見逃さない）
        for inbound, have in zip(old['inbounds'], old_sets):
            if have is None:
                continue
            if inbound.get('protocol') != 'vless' or not inbound.get('tag'):
                return False
            users = json.loads(xray_api('inbounduser', '-tag=' + inbound['tag'])).get('users') or []
            now_live = {u.get('email'): (u.get('account') or {}).get('id') for u in users}
            if len(now_live) != len(users) or now_live != {e: u.get('id') for e, u in have.items()}:
                return False
        with tempfile.TemporaryDirectory(dir=D) as tmp:
            path = tmp + '/api.json'
            if canonical(old_rules) != canonical(rules):
                tagged = tagged_rules(rules)
                # 置き換えは負荷分散の定義も作り直す。rules だけでなく routing 全体を渡す。
                # 先に出口の制限を入れ、そのあと利用者を追加する。
                save(path, {'routing': dict(cfg['routing'], rules=tagged)})
                if json.loads(xray_api('adrules', path)) != {}:
                    return False
                if json.loads(xray_api('lsrules')).get('rules', []) != rule_summary(tagged):
                    return False
            if adds:
                save(path, {'inbounds': [dict(i, settings=dict(i['settings'], clients=added)) for i, _, added in adds]})
                count = sum(len(added) for _, _, added in adds)
                # adu は一部の追加が失敗しても終了コード 0 を返す。件数と API の実データで確かめる。
                if 'Added ' + str(count) + ' user(s) in total.' not in xray_api('adu', path).splitlines():
                    return False
                for inbound, want, added in adds:
                    users = json.loads(xray_api('inbounduser', '-tag=' + inbound['tag']))['users']
                    accounts = {u['email']: u['account'] for u in users}
                    if len(accounts) != len(users) or accounts.keys() != want.keys():
                        return False
                    if any(accounts[u['email']].get('id') != u['id'] or
                           accounts[u['email']].get('flow', '') != u.get('flow', '') for u in added):
                        return False
        return True
    except (OSError, ValueError, KeyError, TypeError, AttributeError, subprocess.SubprocessError):
        return False

def write_config(cfg):
    tmp = D + '/usage.new.json'
    save(tmp, cfg)
    if subprocess.run([XRAY, 'run', '-test', '-c', tmp], capture_output=True).returncode != 0:
        os.remove(tmp)
        return False
    old = None if os.path.exists(DIRTY) else load(C, None)
    if not R:
        shutil.chown(tmp, 'root', 'nogroup')
        os.chmod(tmp, 0o640)
    with open(DIRTY, 'a'):
        pass
    os.replace(tmp, C)
    if apply_live(old, cfg) or restart():
        os.unlink(DIRTY)
        return True
    return False

mode = sys.argv[1] if len(sys.argv) > 1 else 'tick'
if mode == 'apply':   # PC が古い設定の控えを渡す。呼ぶ側が鍵を持ち、失敗時は再起動する。
    sys.exit(0 if len(sys.argv) == 3 and apply_live(load(sys.argv[2], None), load(C, None)) else 1)
if mode == 'bank':   # 再起動の前に通信量を控えに足す（呼ぶ側が鍵を持っているときだけ使う。ここでは鍵を取らない）
    try:
        bank()
    except Exception as e:
        print('bank error:', e, file=sys.stderr)
    sys.exit(0)
if mode == 'where':   # 続けて知らせが来ても 2 秒に 1 回まで（友達が知らせを連打しても、サーバーが重くならないように。待つ間は鍵を持たない）
    import time
    WS = R + '/run/riftgate-where.stamp'
    try:
        gap = time.time() - os.path.getmtime(WS)
        if 0 <= gap < 2:
            time.sleep(2 - gap)
    except OSError:
        pass
    with open(WS, 'a'):
        pass
    os.utime(WS)
import fcntl
lock = open(R + '/run/riftgate.lock', 'a')
fcntl.flock(lock, fcntl.LOCK_EX)  # PC からの書き換え・期限切れ処理と重ならないように
if mode in ('tick', 'collect') and os.path.isfile(DIRTY) and os.path.isfile(C) and restart():
    os.unlink(DIRTY)  # 前回の更新が中断された場合、ディスクにある設定で揃える
if mode == 'requests':  # PC が 20 秒ごとに呼ぶ軽い確認：お願いだけを渡す（通信量には触らない）
    print(json.dumps({'req': take_requests(), 'more': take_more()}))
    sys.exit(0)
now = datetime.datetime.now(datetime.timezone.utc)
stamp = now.strftime('%Y-%m-%dT%H:%M:%SZ')
month = now.strftime('%Y-%m')

if mode == 'expire':  # 期限を過ぎた利用者を「家から出す」の決まりから外す
    path = D + '/home-until.json'
    until, cfg = load(path, {}), load(C, None)
    if not isinstance(until, dict) or not isinstance(cfg, dict):
        sys.exit(0)
    def due(t):
        try:
            return datetime.datetime.fromisoformat(t.replace('Z', '+00:00')) <= now
        except Exception:
            return True
    expired = {u for u, t in until.items() if due(t)}
    if not expired:
        sys.exit(0)
    old_rules = cfg['routing']['rules']
    rules = []
    for r in old_rules:
        if r.get('outboundTag') == 'home' and 'user' in r:
            users = [x for x in r['user'] if x not in expired and x[-36:] not in expired]
            if not users:
                continue  # 空の決まりは全員に当たるので消す
            r = dict(r, user=users)
        rules.append(r)
    cfg['routing']['rules'] = rules
    if (rules != old_rules or os.path.isfile(DIRTY)) and not write_config(cfg):
        sys.exit(1)
    save(path, {u: t for u, t in until.items() if u not in expired})
    print('returned to VPS:', len(expired))
    sys.exit(0)

if mode == 'activate':  # 友達のアプリからの「このデバイスを登録して」（お知らせ係が置く。届いたらすぐ動く）
    lim = load(L, None)
    lim = lim if isinstance(lim, dict) else {}
    clients = [c for c in (lim.get('clients') or []) if isinstance(c, dict) and UUID.match(str(c.get('id', '')))]
    cl = {c['id']: c for c in clients}
    dv = load_devices(lim, clients)
    AQ = I + '/act-req'
    AO = I + '/act'
    added = False
    # 設定が変わる頼み（登録・外す・kick）の回数。1 時間に 6 回まで（登録と外すを繰り返して、全員の接続を切り続けられないように）
    RL = D + '/act-rate.json'
    rate = load(RL, {})
    rate = {f: [x for x in v if isinstance(x, (int, float)) and now.timestamp() - x < 3600] for f, v in (rate if isinstance(rate, dict) else {}).items() if UUID.match(str(f)) and isinstance(v, list)}
    rate = {f: v for f, v in rate.items() if v}
    def busy(f):
        return len(rate.get(f, [])) >= 6
    def count(f):
        rate.setdefault(f, []).append(now.timestamp())
    for n in (os.listdir(AQ) if os.path.isdir(AQ) else []):
        m = re.match(r'^([0-9a-f-]{36})\.([0-9a-f]{16})$', n)
        kind = None
        hh = ''
        try:
            fd = os.open(AQ + '/' + n, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
            with os.fdopen(fd) as f:
                if stat.S_ISREG(os.fstat(f.fileno()).st_mode):
                    o = json.loads(f.read(256))
                    kind = o.get('k')
                    hh = str(o.get('h') or '')
        except Exception:
            pass
        def drop():   # 頼みを消す（返事を書いてから。消してから書くと、そのあいだに前の返事を読まれるため）
            try:
                os.unlink(AQ + '/' + n)
            except Exception:
                pass
        if not m or not UUID.match(m.group(1)) or (kind not in KINDS and kind not in ('remove', 'kick')):
            drop()
            continue
        f, key = m.group(1), m.group(2)
        if f not in cl:
            res = {'error': 'unknown'}
        elif kind in ('kick', 'remove') and busy(f) or kind in KINDS and busy(f) and not any(d['key'] == key for d in dv.get(f, [])):
            res = {'error': 'busy'}   # 少し時間をおいてから（1 時間に 6 回まで）
        elif kind == 'kick':   # 台数がいっぱいの新しいデバイスが、使っていないデバイスを外す（いつも使っているデバイスは外せない）
            ds = dv.get(f, [])
            t = [d for d in ds if re.match(r'^[0-9a-f]{12}$', hh) and handle(d) == hh]
            if not t:
                res = {'error': 'gone'}
            elif not idle(t[0], now):
                res = {'error': 'recent'}
            else:
                dv[f] = [d for d in ds if d is not t[0]]
                added = True   # 設定を書き直す
                count(f)
                res = {'kicked': True}
        elif kind == 'remove':   # 友達が自分で外す：その鍵のデバイスだけを外す（無ければ何もしない）
            ds = dv.get(f, [])
            left = [d for d in ds if d['key'] != key]
            if len(left) != len(ds):
                dv[f] = left
                added = True   # 設定を書き直す
                count(f)
            res = {'removed': True}
        else:
            mx = maxd(cl[f])
            ds = dv.setdefault(f, [])
            same = [d for d in ds if d['key'] == key]
            if same:
                # 同じデバイスが種類を知らせ直した（VR を見分けられない前の版で、android として登録した VR）。種類だけ直す。
                # 直すのは android → vr の一方向だけ（行ったり来たりの頼みで、一覧の書き直しを何度もさせないように）
                if same[0].get('kind') == 'android' and kind == 'vr':
                    same[0]['kind'] = kind
                    added = True   # 一覧を書き直す（中継の設定は種類を使わないので、中継は入れ直さない）
                res = {'id': same[0]['id'], 'video': same[0]['video']}
            elif mx == 0:
                res = {'unlimited': True}
            elif len(ds) >= mx:
                # どのデバイスで使われているか（外せるのは、1 日使っていないデバイスだけ）
                res = {'error': 'full', 'max': mx, 'now': stamp,
                       'devices': dev_list(ds, now), 'more_ok': cl[f].get('more_ok') is True}
            else:
                d = {'id': str(uuid.uuid4()), 'video': str(uuid.uuid4()), 'key': key, 'kind': kind, 'added': stamp, 'seen': ''}
                ds.append(d)
                added = True
                count(f)
                res = {'id': d['id'], 'video': d['video']}
        if not dv.get(f):
            dv.pop(f, None)
        res['max'] = maxd(cl.get(f))
        if os.path.isdir(AO):
            save(AO + '/' + n + '.json', res, 0o640, 'riftgate-info')
        drop()
    save(RL, rate)
    if added:
        save(DV, dv)
        cfg = load(C, None)
        if isinstance(cfg, dict):
            try:
                inside = {owner(str(c.get('email', ''))) for c in cfg['inbounds'][0]['settings']['clients']}
                over = {f for f in cl if f not in inside}   # 上限を超えて外されている友達
                if apply_devices(cfg, dv, {f: maxd(c) for f, c in cl.items()}, over, strict_set(clients, dv)):
                    write_config(cfg)
            except Exception as e:
                print('device error:', e, file=sys.stderr)
        # 友達のアプリの「デバイスを管理」の一覧を、すぐ新しくする（使用量の表は 1 分ごとにも書き直す）
        try:
            tb = load(I + '/usage.json', None)
            if isinstance(tb, dict):
                for f in cl:
                    if isinstance(tb.get(f), dict):
                        tb[f]['list'] = dev_list(dv.get(f, []), now)
                        tb[f]['devices'] = len(dv.get(f, []))
                        tb[f]['max'] = maxd(cl[f])
                save(I + '/usage.json', tb, 0o640, 'riftgate-info')
        except Exception as e:
            print('usage table error:', e, file=sys.stderr)
    sys.exit(0)

if mode == 'where':  # 友達のアプリが国の判定を知らせた（つないだ直後）：すぐに送り元の IP で国を決め、友達のアプリの一覧に載せる（1 分待たない）
    lim = load(L, None)
    if not isinstance(lim, dict) or not isinstance(lim.get('clients'), list):   # 上限の表が無い・壊れている：デバイスの表を書き換えない
        sys.exit(0)
    clients = [c for c in (lim.get('clients') or []) if isinstance(c, dict) and UUID.match(str(c.get('id', '')))]
    dv = load_devices(lim, clients)
    take_reports(dv, stamp)
    cn = load_cn()
    online = read_online() if cn else {}
    geo = load_geo() if online else None
    for f, ds in dv.items():
        for d in ds:
            set_ipc(d, dev_emails(d, f), online, cn, geo, stamp)
    save(DV, dv)
    try:
        tb = load(I + '/usage.json', None)
        if isinstance(tb, dict):
            for f in dv:
                if isinstance(tb.get(f), dict):
                    tb[f]['list'] = dev_list(dv.get(f, []), now)
            save(I + '/usage.json', tb, 0o640, 'riftgate-info')
    except Exception as e:
        print('usage table error:', e, file=sys.stderr)
    # 書きかけ（.tmp）だけが残っているときは、続けて起こされすぎないよう少し待つ（書きかけは 1 分たつと消す）
    if os.path.isdir(I + '/rep') and os.listdir(I + '/rep'):
        lock.close()   # 待つ間は鍵を放す（ほかの係を待たせない）
        import time
        time.sleep(2)
    sys.exit(0)

st = load(ST, {})
pending = {k: num(v) for k, v in (st.get('pending') or {}).items()}
got, active, per = read_stats()
last_read = st.get('read')
dt = now.timestamp() - last_read if isinstance(last_read, (int, float)) else 0
dt = dt if 1 <= dt <= 600 else 60   # 前回読んだときからの秒数（わからなければ、ふつうの 1 分）
st['read'] = now.timestamp()
for u, b in got.items():
    pending[u] = pending.get(u, 0) + b

lim = load(L, None)
dv = {}
if isinstance(lim, dict):
    used = {k: num(v) for k, v in (lim.get('used') or {}).items()}
    rolled = lim.get('month') != month
    if rolled:  # 月が替わった（PC がオフでも）
        used = {}
        pending = {}
        lim['month'] = month
    caps = lim.get('caps') if isinstance(lim.get('caps'), dict) else {}
    friends = [c for c in (lim.get('clients') or []) if isinstance(c, dict) and UUID.match(str(c.get('id', '')))]
    fids = [c['id'] for c in friends]
    mx = {c['id']: maxd(c) for c in friends}
    dv = load_devices(lim, friends)
    take_reports(dv, stamp)
    try:
        make_cc()
    except Exception as e:
        print('cc error:', e, file=sys.stderr)
    cn = load_cn()
    online = read_online() if cn else {}
    geo = load_geo() if online else None
    # デバイスごとの最後に使った時刻・今月の通信量・速さ・送り元の IP の国
    for f, ds in dv.items():
        for d in ds:
            es = dev_emails(d, f)
            if any(e in active for e in es):
                d['seen'] = stamp
            b = sum(per.get(e, 0) for e in es)
            if d.get('um') != month:
                d['used'], d['um'] = 0, month
            d['used'] = num(d.get('used')) + b
            d['rate'] = int(b / dt)
            set_ipc(d, es, online, cn, geo, stamp)
    save(DV, dv)
    # 友達ごとの上限（PC が決める。無ければ全員共通の cap。どちらも無ければ止めない）
    capu = {u: num(caps[u]) if u in caps else (num(lim['cap']) if 'cap' in lim else None) for u in fids}
    est = {u: used.get(u, 0) + pending.get(u, 0) for u in fids}
    over = {u for u in fids if capu[u] is not None and est[u] >= capu[u]}
    cfg = load(C, None)
    if isinstance(cfg, dict):
        try:
            clients = cfg['inbounds'][0]['settings']['clients']
            keep = [c for c in clients if not (owner(str(c.get('email', ''))) in over and owner(str(c.get('email', ''))) in fids)]
            if rolled:
                have = {c.get('id') for c in keep}
                for c in friends:
                    if c['id'] in over:
                        continue
                    if c['id'] not in have:
                        keep.append({'id': c['id'], 'flow': 'xtls-rprx-vision', 'email': c['id']})
                    v = str(c.get('video') or '')
                    if UUID.match(v) and v != c['id'] and v not in have:
                        keep.append({'id': v, 'flow': 'xtls-rprx-vision', 'email': 'v:' + c['id']})
            changed = keep != clients
            cfg['inbounds'][0]['settings']['clients'] = keep
            if apply_devices(cfg, dv, mx, over, strict_set(friends, dv)):
                changed = True
            if changed and write_config(cfg):
                print('limits applied', file=sys.stderr)
        except Exception as e:
            print('limit error:', e, file=sys.stderr)
    if os.path.isdir(I):
        video = {c['id']: str(c.get('video') or '') for c in friends}
        home = {c['id']: str(c.get('home') or '')[:32] for c in friends}   # 「家から出す」の期限（PC が決めたもの）
        seen = str(lim.get('seen') or '')[:32]                             # PC が最後に表を送ってきた時刻（PC が動いているか）
        queue = {c['id']: num(c.get('queue', 0)) for c in friends}         # 「家から出す」の順番待ちの何番目か（0 = 待っていない）
        left = {c['id']: num(c['changes_left']) if 'changes_left' in c else -1 for c in friends}   # 出口の切り替えの残り回数（-1 = わからない）
        reset = {c['id']: str(c.get('changes_reset') or '')[:32] for c in friends}                # 使い切ったとき、また使える時刻
        # 家から出すサイトとアプリ（PC が決めたもの。形と数を確かめてから渡す）
        region = lim.get('region') if lim.get('region') in ('cn', 'other') else 'auto'   # 友達がいる国（PC が決める。無ければ自動）
        regions = {c['id']: c['region'] if c.get('region') in ('auto', 'cn', 'other') else region for c in friends}   # 人ごとの設定があればそちら
        # 友達がいる国（自動・全部中継・国のコード）。region は前の版のアプリ用（cn / other / auto）
        old = {'cn': 'CN', 'other': 'none', 'auto': 'auto'}
        place = lim.get('place') if PLACE.match(str(lim.get('place') or '')) else old.get(region, 'auto')
        places = {c['id']: c['place'] if PLACE.match(str(c.get('place') or '')) else old.get(c.get('region')) or place for c in friends}
        home_ok = {c['id']: c.get('home_ok') is not False for c in friends}   # 友達が自分で家から出すのを頼めるか（無ければ許可）
        more_ok = {c['id']: c.get('more_ok') is True for c in friends}       # 友達がデバイスの数を増やすよう頼めるか（無ければ頼めない）
        mores = {c['id']: more_of(c) for c in friends}
        hsites = [x for x in (lim.get('home_sites') or []) if isinstance(x, str) and re.match(r'^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$', x) and len(x) <= 253][:50]
        happs = [x for x in (lim.get('home_apps') or []) if isinstance(x, str) and re.match(r'^[A-Za-z0-9][A-Za-z0-9 _.()+-]{0,59}\.exe$', x, re.I)][:30]
        table = {u: {'used': est[u], 'cap': capu[u] or 0, 'month': month, 'updated': stamp,
                     'video': video[u] if UUID.match(video[u]) else '', 'home': home[u], 'host': seen,
                     'queue': queue[u], 'waiting': num(lim.get('waiting', 0)),
                     'left': left[u], 'reset': reset[u], 'sites': hsites, 'apps': happs,
                     'devices': len(dv.get(u, [])), 'max': mx[u], 'list': dev_list(dv.get(u, []), now), 'region': regions[u], 'place': places[u], 'home_ok': home_ok[u],
                     'more_ok': more_ok[u], 'more': mores[u]} for u in fids}
        try:
            save(I + '/usage.json', table, 0o640, 'riftgate-info')
        except Exception as e:
            print('usage table error:', e, file=sys.stderr)
        # 登録の返事は 1 日で消す
        AO = I + '/act'
        for n in (os.listdir(AO) if os.path.isdir(AO) else []):
            try:
                if now.timestamp() - os.path.getmtime(AO + '/' + n) > 86400:
                    os.unlink(AO + '/' + n)
            except Exception:
                pass
    if mode == 'collect':  # PC が受け取った分は、こちらの合計にも入れておく
        for u, b in pending.items():
            used[u] = used.get(u, 0) + b
    lim['used'] = used
    save(L, lim)

if mode == 'collect':
    reqs = take_requests()   # 友達のお願いも一緒に PC に渡す
    print(json.dumps({'stat': [{'name': 'user>>>%s>>>traffic>>>downlink' % u, 'value': b} for u, b in pending.items()], 'req': reqs, 'more': take_more(), 'devices': dv}))
    pending = {}
st['pending'] = pending
save(ST, st)
";

        // IP の国の一覧を作る係（7 日に 1 回。友達の IP は外に出さず、IP の登録機関 5 つの公開一覧をまとめて取るだけ）
        // 一覧の形：「版 始め 終わり 国」（始めと終わりは 16 進）。重なり・つながる同じ国の範囲はまとめる。
        // 国名の表示と、友達の国の IP の範囲（その国のサイトは中継しない）に使う
        public const string GeoScript =
@"import ipaddress, os, re, sys, time, urllib.error, urllib.request
R = os.environ.get('RIFTGATE_TEST_ROOT', '')   # 手元で試すときだけ（ふつうは空）
G = R + '/var/lib/riftgate-geo'
OUT = G + '/geo.txt'
SRC = ('https://ftp.apnic.net/stats/apnic/delegated-apnic-latest',
       'https://ftp.arin.net/pub/stats/arin/delegated-arin-extended-latest',
       'https://ftp.ripe.net/pub/stats/ripencc/delegated-ripencc-latest',
       'https://ftp.lacnic.net/pub/stats/lacnic/delegated-lacnic-latest',
       'https://ftp.afrinic.net/pub/stats/afrinic/delegated-afrinic-latest')
TEST = os.environ.get('RIFTGATE_TEST_GEO_DIR', '')   # 手元で試すときだけ：取りに行かず、このフォルダのファイルを読む
CC = re.compile(r'^[A-Z]{2}$')
MAXB = 64 << 20   # 1 つの一覧の大きさの上限

try:
    if time.time() - os.path.getmtime(OUT) < 7 * 86400 and '--force' not in sys.argv:
        sys.exit(0)
except OSError:
    pass

class HttpsOnly(urllib.request.HTTPRedirectHandler):   # 転送先も https だけ
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if not newurl.startswith('https://'):
            raise urllib.error.HTTPError(newurl, code, 'redirect to non-https', headers, fp)
        return super().redirect_request(req, fp, code, msg, headers, newurl)

opener = urllib.request.build_opener(HttpsOnly)

def lines(u):
    if TEST:
        with open(os.path.join(TEST, u.rsplit('/', 1)[1]), 'rb') as f:
            yield from f
        return
    req = urllib.request.Request(u, headers={'User-Agent': 'riftgate-geo'})
    n = 0
    with opener.open(req, timeout=60) as r:
        while True:
            b = r.readline(4096)
            if not b:
                return
            n += len(b)
            if n > MAXB:
                raise ValueError('too large')
            yield b

rows = []
for u in SRC:
    got = 0
    for raw in lines(u):
        p = raw.decode('ascii', 'replace').strip().split('|')
        if len(p) < 7 or p[2] not in ('ipv4', 'ipv6') or p[6] not in ('allocated', 'assigned') or not CC.match(p[1]):
            continue
        try:
            if p[2] == 'ipv4':
                a = int(ipaddress.IPv4Address(p[3]))
                n = int(p[4])
                if n <= 0 or n > 1 << 24 or a + n > 1 << 32:   # 1 行で /8 より広い範囲は無い（あれば一覧がおかしい）
                    continue
                rows.append((4, a, a + n - 1, p[1]))
            else:
                if int(p[4]) < 16:   # /16 より広い範囲は無い（あれば一覧がおかしい）
                    continue
                net = ipaddress.IPv6Network(p[3] + '/' + p[4])
                rows.append((6, int(net.network_address), int(net.broadcast_address), p[1]))
            got += 1
        except ValueError:
            continue
    if got < 1000:   # 途中で切れた・形が違う一覧では、前の一覧のまま
        sys.exit('few rows: ' + u)
rows.sort()
merged = []
for r in rows:
    m = merged[-1] if merged else None
    if m and m[0] == r[0] and m[3] == r[3] and r[1] <= m[2] + 1:
        if r[2] > m[2]:
            merged[-1] = (m[0], m[1], r[2], m[3])
    else:
        merged.append(r)
os.makedirs(G, exist_ok=True)
with open(OUT + '.new', 'w') as f:
    for v, a, b, c in merged:
        f.write('%d %x %x %s\n' % (v, a, b, c))
os.chmod(OUT + '.new', 0o644)
os.replace(OUT + '.new', OUT)
print('rows', len(rows), 'ranges', len(merged))
";

        // お知らせ係を入れる（何度実行しても同じ結果になる）
        public static string InfoInstallScript()
        {
            var sb = new StringBuilder();
            sb.Append("set -eu\n");
            sb.Append("id -u " + InfoUser + " >/dev/null 2>&1 || useradd --system --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin " + InfoUser + "\n");
            sb.Append("mkdir -p " + InfoDir + "/client\n");
            sb.Append("chown -R root:" + InfoUser + " " + InfoDir + "\n");
            sb.Append("chmod 750 " + InfoDir + " " + InfoDir + "/client\n");
            // 友達のアプリ（お知らせ係）が書ける所の中は触らない（差し替えられたリンクの先の権限を変えないように）
            sb.Append("find " + InfoDir + " \\( -path " + InfoDir + "/req -o -path " + InfoDir + "/act-req -o -path " + InfoDir + "/rep \\) -prune -o -type f -exec chmod 640 {} +\n");
            // 友達の「出口を変えて」のお願いを置く所（お知らせ係だけが書ける。読んで消すのは root の通信量係）
            sb.Append("mkdir -p " + InfoDir + "/req && chown " + InfoUser + ":" + InfoUser + " " + InfoDir + "/req && chmod 700 " + InfoDir + "/req\n");
            // デバイスの登録：頼む所（お知らせ係だけが書ける）と、返事を置く所（root が書き、お知らせ係は読むだけ）
            sb.Append("mkdir -p " + InfoDir + "/act-req && chown " + InfoUser + ":" + InfoUser + " " + InfoDir + "/act-req && chmod 700 " + InfoDir + "/act-req\n");
            sb.Append("mkdir -p " + InfoDir + "/act && chown root:" + InfoUser + " " + InfoDir + "/act && chmod 750 " + InfoDir + "/act\n");
            // デバイスの国の判定の知らせを置く所（お知らせ係だけが書ける。読んで消すのは root の通信量係）
            sb.Append("mkdir -p " + InfoDir + "/rep && chown " + InfoUser + ":" + InfoUser + " " + InfoDir + "/rep && chmod 700 " + InfoDir + "/rep\n");
            // 国ごとの IP の範囲を置く所（root が書き、お知らせ係は読むだけ）
            sb.Append("mkdir -p " + InfoDir + "/cc && chown root:" + InfoUser + " " + InfoDir + "/cc && chmod 750 " + InfoDir + "/cc\n");
            sb.Append("mkdir -p /opt/riftgate\n");
            sb.Append("cat > /opt/riftgate/info.py <<'RIFTGATE_EOF'\n").Append(InfoScript.Replace("\r\n", "\n")).Append("RIFTGATE_EOF\n");
            sb.Append("chmod 644 /opt/riftgate/info.py\n");
            sb.Append("cat > /etc/systemd/system/riftgate-info.service <<'RIFTGATE_EOF'\n");
            sb.Append(Unit(@"[Unit]
Description=Riftgate info (usage and client updates, local only)
After=network.target

[Service]
User=riftgate-info
Group=riftgate-info
ExecStart=/usr/bin/python3 /opt/riftgate/info.py
Restart=always
RestartSec=3
NoNewPrivileges=true
CapabilityBoundingSet=
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
ProtectProc=invisible
ProtectClock=yes
ProtectKernelLogs=yes
ProtectHostname=yes
RestrictSUIDSGID=yes
RestrictRealtime=yes
SystemCallArchitectures=native
InaccessiblePaths=/usr/local/etc/riftgate
ReadWritePaths=/var/lib/riftgate-info/req /var/lib/riftgate-info/act-req /var/lib/riftgate-info/rep
RestrictNamespaces=yes
LockPersonality=yes
SystemCallFilter=@system-service
RestrictAddressFamilies=AF_INET
IPAddressDeny=any
IPAddressAllow=localhost
MemoryMax=96M
TasksMax=64

[Install]
WantedBy=multi-user.target
"));
            sb.Append("RIFTGATE_EOF\n");
            // 通信量係（root で動く：Xray の設定を反映するため。PC がオフでも上限で止める）
            sb.Append("cat > /opt/riftgate/usage.py <<'RIFTGATE_EOF'\n").Append(UsageScript.Replace("\r\n", "\n")).Append("RIFTGATE_EOF\n");
            sb.Append("chmod 644 /opt/riftgate/usage.py\n");
            // 初期設定時の期限切れ処理を、通信量係と共通の更新処理に切り替える。
            sb.Append("cat > /opt/riftgate/expire.py <<'RIFTGATE_EOF'\nimport os, sys\nos.execv(sys.executable, [sys.executable, '/opt/riftgate/usage.py', 'expire'])\nRIFTGATE_EOF\n");
            sb.Append("cat > /etc/systemd/system/riftgate-usage.service <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: count usage and apply monthly limits\n\n[Service]\nType=oneshot\nUMask=0077\nTimeoutStartSec=10min\nMemoryMax=512M\nExecStart=/usr/bin/python3 /opt/riftgate/usage.py tick\nRIFTGATE_EOF\n");
            sb.Append("cat > /etc/systemd/system/riftgate-usage.timer <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate usage check\n\n[Timer]\nOnBootSec=1min\nOnUnitActiveSec=1min\nAccuracySec=10s\n\n[Install]\nWantedBy=timers.target\nRIFTGATE_EOF\n");
            sb.Append("systemctl daemon-reload\n");
            sb.Append("systemctl enable --now riftgate-usage.timer\n");
            // 登録の頼みが届いたら、すぐ決める（1 分待たない）
            sb.Append("cat > /etc/systemd/system/riftgate-activate.service <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: register friend devices\n# 続けて頼まれても止めない（起動の回数の制限にかかると、見張り役ごと止まってしまうため）\nStartLimitIntervalSec=0\n\n[Service]\nType=oneshot\nUMask=0077\nTimeoutStartSec=5min\nMemoryMax=512M\nExecStart=/usr/bin/python3 /opt/riftgate/usage.py activate\nRIFTGATE_EOF\n");
            sb.Append("cat > /etc/systemd/system/riftgate-activate.path <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: watch device registration requests\n\n[Path]\nDirectoryNotEmpty=/var/lib/riftgate-info/act-req\n\n[Install]\nWantedBy=paths.target\nRIFTGATE_EOF\n");
            sb.Append("systemctl daemon-reload\n");
            sb.Append("systemctl enable --now riftgate-activate.path\n");
            // 国の判定の知らせが届いたら（友達のアプリがつないだ直後）、すぐ送り元の IP で国を決める（1 分待たない）
            sb.Append("cat > /etc/systemd/system/riftgate-where.service <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: decide the country of newly connected devices from their source IP\n# 続けて頼まれても止めない（起動の回数の制限にかかると、見張り役ごと止まってしまうため）\nStartLimitIntervalSec=0\n\n[Service]\nType=oneshot\nUMask=0077\nTimeoutStartSec=5min\nMemoryMax=512M\nExecStart=/usr/bin/python3 /opt/riftgate/usage.py where\nRIFTGATE_EOF\n");
            sb.Append("cat > /etc/systemd/system/riftgate-where.path <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: watch country reports\n\n[Path]\nDirectoryNotEmpty=/var/lib/riftgate-info/rep\n\n[Install]\nWantedBy=paths.target\nRIFTGATE_EOF\n");
            sb.Append("systemctl daemon-reload\n");
            sb.Append("systemctl enable --now riftgate-where.path\n");
            // 中継が続けて再起動しても、systemd に止められないようにする（止まると、PC が直すまで全員つながらない。間隔は usage.py が 5 秒あける）
            sb.Append("mkdir -p /etc/systemd/system/riftgate.service.d\n");
            sb.Append("printf '[Unit]\\nStartLimitIntervalSec=0\\n' > /etc/systemd/system/riftgate.service.d/limit.conf\n");
            // Xray の管理用の窓口（127.0.0.1:" + XrayConfig.ApiPort + "）には、root と sudo のできる利用者（SSH の利用者）だけをつながせる。
            // 窓口からは利用者の ID の読み出し・利用者の追加・出口の決まりの書き換えもできるため。
            // ・まず、お知らせ係・nobody・システム用の利用者（uid 1〜999）を、簡単な書き方で止める（どの iptables でも効く）
            // ・そのうえで、root と sudo の仲間以外を止める鎖（riftgate-api）を作る。作れなかったら鎖は空にして、上の止め方だけ残す（root まで止めないように）
            string P = XrayConfig.ApiPort.ToString();
            sb.Append("cat > /opt/riftgate/fw.sh <<'RIFTGATE_EOF'\n#!/bin/sh\ncommand -v iptables >/dev/null 2>&1 || { echo 'iptables not found' >&2; exit 1; }\nrc=0\n" +
                      "for u in riftgate-info nobody; do\n  id -u \"$u\" >/dev/null 2>&1 || continue\n  iptables -C OUTPUT -o lo -p tcp --dport " + P + " -m owner --uid-owner \"$u\" -j REJECT 2>/dev/null || iptables -I OUTPUT -o lo -p tcp --dport " + P + " -m owner --uid-owner \"$u\" -j REJECT || rc=1\ndone\n" +
                      "iptables -C OUTPUT -o lo -p tcp --dport " + P + " -m owner --uid-owner 1-999 -j REJECT 2>/dev/null || iptables -I OUTPUT -o lo -p tcp --dport " + P + " -m owner --uid-owner 1-999 -j REJECT || rc=1\n" +
                      "iptables -N riftgate-api 2>/dev/null || iptables -F riftgate-api || exit 1\n" +
                      "if iptables -A riftgate-api -m owner --uid-owner 0 -j RETURN && iptables -A riftgate-api -m owner --gid-owner sudo --suppl-groups -j RETURN && iptables -A riftgate-api -j REJECT; then\n" +
                      "  iptables -C OUTPUT -o lo -p tcp --dport " + P + " -j riftgate-api 2>/dev/null || iptables -I OUTPUT -o lo -p tcp --dport " + P + " -j riftgate-api || rc=1\n" +
                      "else\n  iptables -F riftgate-api; echo 'riftgate-api chain not supported; only system users are blocked' >&2; rc=1\nfi\nexit $rc\nRIFTGATE_EOF\n");
            sb.Append("chmod 755 /opt/riftgate/fw.sh\n");
            sb.Append("cat > /etc/systemd/system/riftgate-fw.service <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: keep the Xray API port away from service users\nAfter=network.target\n\n[Service]\nType=oneshot\nRemainAfterExit=yes\nExecStart=/bin/sh /opt/riftgate/fw.sh\n\n[Install]\nWantedBy=multi-user.target\nRIFTGATE_EOF\n");
            sb.Append("systemctl daemon-reload\n");
            sb.Append("systemctl enable riftgate-fw.service\n");
            sb.Append("systemctl restart riftgate-fw.service || true\n");
            // IP の国の一覧を作る係（外へ取りに行くので、root ではなくその場だけの利用者で、書ける所を自分のフォルダだけにして動かす）
            sb.Append("cat > /opt/riftgate/geo.py <<'RIFTGATE_EOF'\n").Append(GeoScript.Replace("\r\n", "\n")).Append("RIFTGATE_EOF\n");
            sb.Append("chmod 644 /opt/riftgate/geo.py\n");
            sb.Append("cat > /etc/systemd/system/riftgate-geo.service <<'RIFTGATE_EOF'\n");
            sb.Append(Unit(@"[Unit]
Description=Riftgate: IP country list from the IP registries (display only)
After=network-online.target
Wants=network-online.target

[Service]
Type=oneshot
DynamicUser=yes
StateDirectory=riftgate-geo
StateDirectoryMode=0755
ExecStart=/usr/bin/python3 /opt/riftgate/geo.py
Nice=10
TimeoutStartSec=15min
NoNewPrivileges=true
CapabilityBoundingSet=
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
ProtectProc=invisible
ProtectClock=yes
ProtectKernelLogs=yes
ProtectHostname=yes
RestrictSUIDSGID=yes
RestrictRealtime=yes
SystemCallArchitectures=native
InaccessiblePaths=/usr/local/etc/riftgate /var/lib/riftgate-info
RestrictNamespaces=yes
LockPersonality=yes
SystemCallFilter=@system-service
RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK
# サーバーの中（127.0.0.1 の Xray の管理用の窓口など）には届かせない。名前を引く窓口（127.0.0.53・127.0.0.54）だけ通す
IPAddressDeny=localhost 169.254.0.0/16 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 100.64.0.0/10 fc00::/7 fe80::/10
IPAddressAllow=127.0.0.53/32 127.0.0.54/32
MemoryMax=256M
"));
            sb.Append("RIFTGATE_EOF\n");
            // 6 時間ごとに起こす（一覧が 7 日より新しければ、何もせずに終わる。失敗したら 6 時間後にもう一度）
            sb.Append("cat > /etc/systemd/system/riftgate-geo.timer <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate IP country list check\n\n[Timer]\nOnBootSec=5min\nOnUnitActiveSec=6h\nRandomizedDelaySec=30min\n\n[Install]\nWantedBy=timers.target\nRIFTGATE_EOF\n");
            sb.Append("systemctl daemon-reload\n");
            sb.Append("systemctl enable --now riftgate-geo.timer\n");
            sb.Append("systemctl start --no-block riftgate-geo.service\n");
            sb.Append("systemctl enable riftgate-info\n");
            sb.Append("systemctl restart riftgate-info\n");
            sb.Append("sleep 1\n");
            sb.Append("systemctl is-active riftgate-info\n");
            return sb.ToString();
        }

        // 初期設定で入れる期限切れ処理。通信量係を入れたあとは usage.py expire に切り替える。
        public const string ExpireScript =
@"import datetime, fcntl, json, os, shutil, subprocess, sys
os.umask(0o077)
D = '/usr/local/etc/riftgate'
U = D + '/home-until.json'
C = D + '/config.json'
lock = open('/run/riftgate.lock', 'a')
fcntl.flock(lock, fcntl.LOCK_EX)  # PC から設定を書き換えている最中に重ならないように
try:
    until = json.load(open(U))
    cfg = json.load(open(C))
except Exception:
    sys.exit(0)
now = datetime.datetime.now(datetime.timezone.utc)
def due(t):
    try:
        return datetime.datetime.fromisoformat(t.replace('Z', '+00:00')) <= now
    except Exception:
        return True
expired = [u for u, t in until.items() if due(t)]
if not expired:
    sys.exit(0)
rules = []
for r in cfg['routing']['rules']:
    if r.get('outboundTag') == 'home' and 'user' in r:
        r['user'] = [x for x in r['user'] if x not in expired and x[-36:] not in expired]
        if not r['user']:
            continue  # 空の決まりは全員に当たってしまうので消す
    rules.append(r)
cfg['routing']['rules'] = rules
tmp = D + '/expire.new.json'
fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, 'w') as f:
    json.dump(cfg, f)
if subprocess.run(['/opt/riftgate/xray', 'run', '-test', '-c', tmp], capture_output=True).returncode != 0:
    os.remove(tmp)
    sys.exit(1)
shutil.chown(tmp, 'root', 'nogroup')
os.chmod(tmp, 0o640)
os.replace(tmp, C)
for u in expired:
    until.pop(u, None)
json.dump(until, open(U, 'w'))
# 再起動で Xray のメモリの中の通信量が消えないよう、先に控えに足す（この係は鍵を持っているので、bank は鍵を取らない）
if os.path.isfile('/opt/riftgate/usage.py'):
    subprocess.run(['/usr/bin/python3', '/opt/riftgate/usage.py', 'bank'], capture_output=True, timeout=60)
subprocess.run(['systemctl', 'restart', 'riftgate'])
print('returned to VPS:', len(expired))
";

        static string Unit(string body) => body.Replace("\r\n", "\n");

        public static string Script(string hostPrivateKey, string hostPublicKey)
        {
            var sb = new StringBuilder();
            sb.Append("#!/bin/bash\n");
            sb.Append("set -eu\n");
            sb.Append("exec > /var/log/riftgate-setup.log 2>&1\n");
            sb.Append("export DEBIAN_FRONTEND=noninteractive\n");

            // SSH：パスワードでは入れない、root は鍵だけ、転送は使わない。ホスト鍵は PC で作ったもの（PC はこの鍵だけを信用する）
            sb.Append("mkdir -p /etc/ssh/sshd_config.d\n");
            sb.Append("printf 'PasswordAuthentication no\\nKbdInteractiveAuthentication no\\nPermitRootLogin prohibit-password\\nX11Forwarding no\\nAllowTcpForwarding no\\nAllowAgentForwarding no\\nPermitTunnel no\\n' > /etc/ssh/sshd_config.d/00-riftgate.conf\n");
            sb.Append("umask 077\n");
            sb.Append("cat > /etc/ssh/ssh_host_ed25519_key <<'RIFTGATE_EOF'\n").Append(hostPrivateKey.Replace("\r\n", "\n").Trim()).Append("\nRIFTGATE_EOF\n");
            sb.Append("umask 022\n");
            sb.Append("echo '").Append(hostPublicKey.Trim()).Append("' > /etc/ssh/ssh_host_ed25519_key.pub\n");
            sb.Append("chmod 600 /etc/ssh/ssh_host_ed25519_key\n");
            sb.Append("systemctl restart ssh || systemctl restart sshd || true\n");

            // ログはメモリだけに置く（再起動で消える。友達の通信の記録を残さない）
            sb.Append("mkdir -p /etc/systemd/journald.conf.d\n");
            sb.Append("printf '[Journal]\\nStorage=volatile\\nForwardToSyslog=no\\n' > /etc/systemd/journald.conf.d/00-riftgate.conf\n");
            sb.Append("systemctl restart systemd-journald || true\n");

            // 足りない道具を入れる（Vultr 以外の、最小構成の Ubuntu / Debian 用）
            sb.Append("if ! command -v curl >/dev/null 2>&1 || ! command -v python3 >/dev/null 2>&1; then apt-get update -qq && apt-get install -y -qq curl python3; fi\n");

            // Xray（公式のリリースを SHA-256 で確かめてから入れる）
            sb.Append("mkdir -p /opt/riftgate " + Dir + "\n");
            sb.Append("chown root:nogroup " + Dir + "\nchmod 750 " + Dir + "\n");
            sb.Append("cd /opt/riftgate\n");
            sb.Append("case \"$(uname -m)\" in\n");
            sb.Append("  x86_64) XZ=Xray-linux-64.zip; XH=" + XrayLinuxSha256 + " ;;\n");
            sb.Append("  aarch64|arm64) XZ=Xray-linux-arm64-v8a.zip; XH=" + XrayLinuxArm64Sha256 + " ;;\n");
            sb.Append("  *) echo \"unsupported CPU: $(uname -m)\"; exit 1 ;;\n");
            sb.Append("esac\n");
            sb.Append("for i in 1 2 3 4 5 6; do curl -fsSL -o xray.zip https://github.com/XTLS/Xray-core/releases/download/" + XrayVersion + "/$XZ && break; sleep 10; done\n");
            sb.Append("echo \"$XH  xray.zip\" | sha256sum -c -\n");
            sb.Append("python3 -c \"import zipfile;zipfile.ZipFile('xray.zip').extract('xray','/opt/riftgate')\"\n");
            sb.Append("chmod 755 /opt/riftgate/xray\n");
            sb.Append("rm -f xray.zip\n");

            // Xray のサービス。設定（config.json）は起動後に SSH で送るので、それまでは起動しない
            sb.Append("cat > /etc/systemd/system/riftgate.service <<'RIFTGATE_EOF'\n");
            sb.Append(Unit(@"[Unit]
Description=Riftgate
After=network-online.target
Wants=network-online.target
ConditionPathExists=/usr/local/etc/riftgate/config.json

[Service]
User=nobody
Group=nogroup
AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=CAP_NET_BIND_SERVICE
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK
# Xray の決まりとは別に、OS でも VPS の内側・Vultr の管理用アドレスへは出させない
IPAddressDeny=169.254.0.0/16 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 100.64.0.0/10 fc00::/7 fe80::/10
ExecStart=/opt/riftgate/xray run -c /usr/local/etc/riftgate/config.json
Restart=always
RestartSec=3
LimitNOFILE=65535

[Install]
WantedBy=multi-user.target
"));
            sb.Append("RIFTGATE_EOF\n");

            // 中国からの遅い回線で速度が落ちにくくする（BBR）
            sb.Append("printf 'net.core.default_qdisc=fq\\nnet.ipv4.tcp_congestion_control=bbr\\n' > /etc/sysctl.d/90-riftgate.conf\n");
            sb.Append("sysctl --system || true\n");
            sb.Append("if command -v ufw >/dev/null 2>&1; then ufw allow 443/tcp || true; fi\n");
            sb.Append("if command -v iptables >/dev/null 2>&1 && iptables -S INPUT 2>/dev/null | grep -q -- '-j REJECT'; then\n");
            sb.Append("  iptables -C INPUT -p tcp --dport 443 -j ACCEPT 2>/dev/null || iptables -I INPUT 1 -p tcp --dport 443 -j ACCEPT\n");
            sb.Append("  if command -v netfilter-persistent >/dev/null 2>&1; then netfilter-persistent save || true; fi\n");
            sb.Append("fi\n");

            // 「家から出す」の期限が来たら、PC が切れていても VPS から出すように戻す（1 分ごと）
            sb.Append("umask 077\n");
            sb.Append("echo '{}' > " + Dir + "/home-until.json\n");
            sb.Append("umask 022\n");
            sb.Append("cat > /opt/riftgate/expire.py <<'RIFTGATE_EOF'\n").Append(ExpireScript.Replace("\r\n", "\n")).Append("RIFTGATE_EOF\n");
            sb.Append("cat > /etc/systemd/system/riftgate-expire.service <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: return expired home exits to the VPS\n\n[Service]\nType=oneshot\nUMask=0077\nExecStart=/usr/bin/python3 /opt/riftgate/expire.py\nRIFTGATE_EOF\n");
            sb.Append("cat > /etc/systemd/system/riftgate-expire.timer <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate expire check\n\n[Timer]\nOnBootSec=1min\nOnUnitActiveSec=1min\nAccuracySec=10s\n\n[Install]\nWantedBy=timers.target\nRIFTGATE_EOF\n");
            sb.Append("systemctl daemon-reload\n");
            sb.Append("systemctl enable riftgate\n");
            sb.Append("systemctl enable --now riftgate-expire.timer\n");
            sb.Append("rm -f /var/lib/cloud/instance/user-data.txt /var/lib/cloud/instance/user-data.txt.i /var/lib/cloud/instances/*/user-data.txt* /var/lib/cloud/instance/scripts/part-* || true\n");
            sb.Append("touch /var/lib/riftgate-ready\n");
            return sb.ToString();
        }
    }

    // Windows 標準の OpenSSH で VPS の設定を書き換える
    static class Ssh
    {
        static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH");
        static string SshExe => Path.Combine(Dir, "ssh.exe");
        static string KeygenExe => Path.Combine(Dir, "ssh-keygen.exe");
        public static string KeyFile => Path.Combine(Paths.SshDir, "id_ed25519");
        static string KnownHosts => Path.Combine(Paths.SshDir, "known_hosts");

        public static bool Available => File.Exists(SshExe) && File.Exists(KeygenExe);

        public static bool ValidIp(string ip) =>
            !string.IsNullOrEmpty(ip) && System.Net.IPAddress.TryParse(ip, out var a) &&
            a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && a.ToString() == ip;

        public static string EnsureKey()
        {
            if (!File.Exists(KeyFile))
            {
                var o = Run(KeygenExe, "-q -t ed25519 -N \"\" -C riftgate -f \"" + KeyFile + "\"", null, 30);
                if (!File.Exists(KeyFile)) throw new Exception(L.T("SSH 鍵の作成に失敗しました: ") + o.Item2);
            }
            return File.ReadAllText(KeyFile + ".pub").Trim();
        }

        // 新しいサーバー用のホスト鍵を PC で作る（秘密鍵は初期設定で VPS に渡したら PC には残さない）
        public static Tuple<string, string> NewHostKey()
        {
            var f = Path.Combine(Paths.SshDir, "hostkey-" + Guid.NewGuid().ToString("N"));
            try
            {
                var o = Run(KeygenExe, "-q -t ed25519 -N \"\" -C riftgate-host -f \"" + f + "\"", null, 30);
                if (!File.Exists(f)) throw new Exception(L.T("ホスト鍵の作成に失敗しました: ") + o.Item2);
                var pub = File.ReadAllText(f + ".pub").Trim().Split(' ');
                return Tuple.Create(File.ReadAllText(f), pub[0] + " " + pub[1]);
            }
            finally { try { File.Delete(f); File.Delete(f + ".pub"); } catch { } }
        }

        // known_hosts を、今使っているサーバーの IP と鍵だけにする（ほかの鍵は信用しない）
        public static bool ValidHostKey(string k) =>
            k != null && System.Text.RegularExpressions.Regex.IsMatch(k, @"^ssh-ed25519 [A-Za-z0-9+/]{68}$");

        // 今 known_hosts に入っている、この IP の鍵（復元のとき、VPS の控えではなくこちらを信用する）
        public static string PinnedKey(string ip)
        {
            if (!ValidIp(ip) || !File.Exists(KnownHosts)) return null;
            foreach (var line in File.ReadAllLines(KnownHosts))
            {
                var p = line.Trim().Split(' ');
                if (p.Length >= 3 && p[0] == ip && ValidHostKey(p[1] + " " + p[2])) return p[1] + " " + p[2];
            }
            return null;
        }

        public static void PinHosts(IEnumerable<Server> servers)
        {
            var lines = servers.Where(s => s != null && ValidIp(s.Ip) && ValidHostKey(s.HostKey))
                               .Select(s => s.Ip + " " + s.HostKey).Distinct();
            File.WriteAllText(KnownHosts, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        }

        // IP → SSH のユーザー名（Vultr は root、Oracle の Ubuntu などは ubuntu）。Relay が設定する
        public static Func<string, string> UserOf = ip => "root";
        public static bool ValidUser(string u) => u != null && System.Text.RegularExpressions.Regex.IsMatch(u, "^[a-z_][a-z0-9_-]{0,31}$");

        // ユーザーの ~/.ssh/config は読まない（エージェント転送などを勝手に使わないように）。相手は登録したホスト鍵の時だけ信用する
        static string Common(string ip) => Common(ip, UserOf(ip) ?? "root", false);

        static string FirstKnownHosts => Path.Combine(Paths.SshDir, "first_known_hosts");

        // firstContact：自分で用意したサーバーに初めてつなぐときだけ、相手の鍵をその場で覚える（一時的なファイルに）
        static string Common(string ip, string user, bool firstContact)
        {
            if (!ValidIp(ip)) throw new Exception(L.T("サーバーの IP が正しくありません"));
            if (!ValidUser(user)) throw new Exception(L.T("ユーザー名が正しくありません"));
            // ssh は UserKnownHostsFile の値をスペースで区切るので、パスを ' で囲む（' や % を含むパスは使えない）
            if (KnownHosts.IndexOfAny(new[] { '\'', '%', '"' }) >= 0 || KeyFile.IndexOf('"') >= 0)
                throw new Exception(L.T("保存場所のパスに使えない文字（' % \"）が入っています: ") + Paths.Data);
            return "-F none -i " + Quote(KeyFile) + " -o IdentitiesOnly=yes -o ForwardAgent=no -o ForwardX11=no -o ClearAllForwardings=yes " +
                   "-o BatchMode=yes -o ConnectTimeout=15 " +
                   (firstContact ? "-o StrictHostKeyChecking=accept-new " : "-o StrictHostKeyChecking=yes -o HostKeyAlgorithms=ssh-ed25519 ") +
                   "-o " + Quote("UserKnownHostsFile='" + (firstContact ? FirstKnownHosts : KnownHosts) + "'") + " -o GlobalKnownHostsFile=NUL " + user + "@" + ip + " ";
        }

        // Windows のコマンドライン 1 引数としての正しいくくり方（バックスラッシュと " の決まりに従う）
        static string Quote(string arg)
        {
            var sb = new StringBuilder("\"");
            int bs = 0;
            foreach (var ch in arg)
            {
                if (ch == '\\') { bs++; continue; }
                if (ch == '"') { sb.Append('\\', bs * 2 + 1); sb.Append('"'); }
                else { sb.Append('\\', bs); sb.Append(ch); }
                bs = 0;
            }
            sb.Append('\\', bs * 2);
            sb.Append('"');
            return sb.ToString();
        }

        // command はこのアプリの中で組み立てた決まった文字列だけ（利用者の入力は stdin で渡す）
        public static Tuple<int, string> Exec(string ip, string command, string stdin = null, int timeoutSec = 60, bool asRoot = true)
        {
            var user = UserOf(ip) ?? "root";
            return Run(SshExe, Common(ip) + Quote(asRoot && user != "root" ? SudoWrap(command) : command), stdin, timeoutSec);
        }

        // root 以外のユーザーでは、パスワード無しの sudo で root として動かす
        static string SudoWrap(string command) => "sudo -n bash -c '" + command.Replace("'", "'\\''") + "'";

        // 自分で用意したサーバーに初めてつなぐ（相手の鍵をその場で覚える。初期設定で、こちらが作った鍵に入れ替える）
        public static Tuple<int, string> ExecFirst(string ip, string user, string command, string stdin = null, int timeoutSec = 60)
            => Run(SshExe, Common(ip, user, true) + Quote(user != "root" ? SudoWrap(command) : command), stdin, timeoutSec);

        public static void ForgetFirst() { try { File.Delete(FirstKnownHosts); } catch { } }

        // 初期設定が終わるまで待つ（ホスト鍵が入れ替わるまでは接続を信用しないので、それまでは失敗が続く）
        public static void WaitReady(string ip, Action<string> progress, CancellationToken ct)
        {
            var until = DateTime.Now.AddMinutes(10);
            string last = "";
            while (DateTime.Now < until)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(L.T("サーバーの初期設定を待っています…"));
                var r = Exec(ip, "test -f /var/lib/riftgate-ready && echo ready", null, 30);
                if (r.Item1 == 0 && r.Item2.Contains("ready")) return;
                last = r.Item2;
                if (r.Item1 == 1)
                {
                    var log = Exec(ip, "tail -n 3 /var/log/riftgate-setup.log 2>/dev/null; systemctl is-failed cloud-final 2>/dev/null", null, 30);
                    if (log.Item2.Contains("FAILED") || log.Item2.Contains("sha256sum: WARNING"))
                        throw new Exception(L.T("サーバーの初期設定に失敗しました:\n") + log.Item2);
                }
                Thread.Sleep(8000);
            }
            throw new Exception(L.T("サーバーの初期設定が 10 分たっても終わりません: ") + last);
        }

        // 偽装先が VPS から TLS 1.3 で見えるか（VPS の場所から確かめる）
        public static bool TlsOk(string ip, string host)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(host, @"^[a-z0-9.-]+$")) return false;
            var r = Exec(ip, "timeout 20 /opt/riftgate/xray tls ping " + host + " 2>&1 | head -n 40", null, 40);
            int first = r.Item2.IndexOf("Handshake succeeded", StringComparison.Ordinal);
            return first >= 0 && r.Item2.IndexOf("TLS 1.3", first, StringComparison.Ordinal) > 0;
        }

        // VPS から見たこの家の IP（SSH でつないできた相手の IP）
        public static string ClientIp(string ip)
        {
            var r = Exec(ip, "echo $SSH_CLIENT", null, 20, asRoot: false);
            if (r.Item1 != 0) return null;
            var first = r.Item2.Trim().Split(' ')[0];
            return ValidIp(first) ? first : null;
        }

        // VPS の設定を入れ替える。出口の決まりと利用者の追加は、動いている Xray に反映できれば再起動しない。
        // 1 行目に Xray の設定、2 行目に「家から出す」の期限の表を送る。VPS の期限切れ処理とはロックで順番にする
        // 3 行目は今月の上限の表（limits.json）。Xray の設定と同じロックの中で書き換え、サーバーの通信量係が古い上限で止めないようにする
        public static void PushConfig(string ip, string json, string homeUntilJson, string limitsJson)
        {
            if (json.Contains("\n") || homeUntilJson.Contains("\n") || limitsJson.Contains("\n")) throw new Exception(L.T("設定の形が正しくありません"));
            string D = CloudInit.Dir;
            string cmd =
                "umask 077; exec 9>" + CloudInit.Lock + "; flock 9 || exit 1; " +
                "IFS= read -r c; IFS= read -r h; IFS= read -r l; " +
                @"printf '%s\n' ""$l"" > " + D + "/limits.new && mv " + D + "/limits.new " + D + "/limits.json; " +
                // Windows から送ると先頭に BOM が付くことがあるので取り除く
                @"printf '%s\n' ""$c"" | sed '1s/^\xEF\xBB\xBF//' > " + D + "/new.json; " +
                @"printf '%s\n' ""$h"" > " + D + "/home-until.new; " +
                "out=$(/opt/riftgate/xray run -test -c " + D + "/new.json 2>&1) || { echo \"$out\" | tail -n 3; rm -f " + D + "/new.json " + D + "/home-until.new; exit 1; }; " +
                "pending=" + D + "/config.pending; prev=; trap 'if [ -n \"$prev\" ]; then rm -f -- \"$prev\"; fi' EXIT; " +
                "if [ ! -e \"$pending\" ] && [ -f " + D + "/config.json ]; then " +
                "prev=$(mktemp " + D + "/config.prev.XXXXXX) && cp " + D + "/config.json \"$prev\" || exit 1; fi; " +
                "chown root:nogroup " + D + "/new.json && chmod 640 " + D + "/new.json && " +
                // 期限の表を先に入れる（途中で止まっても、家から出す決まりだけ残って期限切れで外れない、ということがないように）
                "mv " + D + "/home-until.new " + D + "/home-until.json && " +
                ": > \"$pending\" && mv " + D + "/new.json " + D + "/config.json && " +
                "{ if [ -n \"$prev\" ] && grep -q \"mode == 'apply'\" /opt/riftgate/usage.py 2>/dev/null && " +
                "/usr/bin/python3 /opt/riftgate/usage.py apply \"$prev\" && systemctl is-active --quiet riftgate; then true; else " +
                "if grep -q \"mode == 'bank'\" /opt/riftgate/usage.py 2>/dev/null; then /usr/bin/python3 /opt/riftgate/usage.py bank >/dev/null 2>&1; fi; " +
                "systemctl restart riftgate; fi; } && systemctl is-active riftgate && rm -f -- \"$pending\" && " +
                "{ exec 9>&-; if [ -f /opt/riftgate/usage.py ]; then /usr/bin/python3 /opt/riftgate/usage.py tick >/dev/null 2>&1; fi; true; }";
            var r = Exec(ip, cmd, json + "\n" + homeUntilJson + "\n" + limitsJson + "\n", 90);
            if (r.Item1 != 0) throw new Exception(L.T("サーバーの設定の書き換えに失敗しました: ") + r.Item2);
        }

        public const string BackupPath = CloudInit.Dir + "/backup.json";

        // 友達ごとの「前回からの通信量」を受け取る。同時に、設定の控えを VPS に置き（PC のデータが消えたときの復元用）、
        // 今月の上限と友達の一覧（limits.json）をサーバーの通信量係に渡す（PC がオフの間も、サーバーだけで上限で止めるため）。
        // 通信量係がまだ無いサーバーでは、前と同じく Xray の数字を直接読む
        // requests：友達が自分で出した「出口を変えて」のお願い（友達の ID → (分, サーバーの時刻)）
        public static Dictionary<string, long> QueryUsage(string ip, string backupJson, string limitsJson, out Dictionary<string, Tuple<int, long>> requests, out Dictionary<string, Tuple<int, long>> more, out Dictionary<string, List<Device>> devices)
        {
            requests = new Dictionary<string, Tuple<int, long>>();
            more = new Dictionary<string, Tuple<int, long>>();
            devices = null;
            if (backupJson.Contains("\n") || limitsJson.Contains("\n")) throw new Exception(L.T("控えの形が正しくありません"));
            string D = CloudInit.Dir;
            var cmd = "umask 077 && IFS= read -r b && IFS= read -r l && " +
                      @"printf '%s\n' ""$b"" > " + BackupPath + ".new && mv " + BackupPath + ".new " + BackupPath + " && " +
                      "if [ -f /opt/riftgate/usage.py ]; then " +
                      "( exec 9>" + CloudInit.Lock + "; flock 9; " + @"printf '%s\n' ""$l"" > " + D + "/limits.new && mv " + D + "/limits.new " + D + "/limits.json ) && " +
                      "/usr/bin/python3 /opt/riftgate/usage.py collect; " +
                      "else /opt/riftgate/xray api statsquery --server=127.0.0.1:" + XrayConfig.ApiPort + " -pattern user -reset; fi";
            var r = Exec(ip, cmd, backupJson + "\n" + limitsJson + "\n", 60);
            if (r.Item1 != 0) throw new Exception(L.T("通信量の読み取りに失敗しました: ") + r.Item2);
            requests = ParseRequests(r.Item2);
            more = ParseMore(r.Item2);
            devices = ParseDevices(r.Item2);
            return ParseUsage(r.Item2);
        }

        // Cloudflare WARP（無料）に、サーバーから登録する（家の IP は使わない）。
        // 送るのは WireGuard の公開鍵だけ。返ってきた値は形を厳しく確かめてから使う
        public static Dictionary<string, object> RegisterWarp(string ip, string publicKey)
        {
            if (!XrayBin.IsWgKey(publicKey)) throw new Exception(L.T("WARP の鍵の形が正しくありません"));
            var py =
"import datetime, json, urllib.request\n" +
"body = json.dumps({'key': '" + publicKey + "', 'install_id': '', 'fcm_token': '', 'tos': datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%S.000Z'), 'model': 'PC', 'serial_number': '', 'locale': 'en_US'}).encode()\n" +
"last = None\n" +
"for ver, cv in (('v0a2158', 'a-6.10-2158'), ('v0a1922', 'a-6.3-1922')):\n" +
"    try:\n" +
"        req = urllib.request.Request('https://api.cloudflareclient.com/' + ver + '/reg', data=body, method='POST',\n" +
"                                     headers={'Content-Type': 'application/json; charset=UTF-8', 'User-Agent': 'okhttp/3.12.1', 'CF-Client-Version': cv})\n" +
"        c = json.load(urllib.request.urlopen(req, timeout=30))['config']\n" +
"        p = c['peers'][0]\n" +
"        a = c['interface']['addresses']\n" +
"        print('WARP ' + json.dumps({'peer': p['public_key'], 'endpoint': p['endpoint']['host'], 'v4': a['v4'], 'v6': a.get('v6'), 'client_id': c['client_id']}))\n" +
"        break\n" +
"    except Exception as e:\n" +
"        last = e\n" +
"else:\n" +
"    print('WARP-ERROR', last)\n";
            var r = Exec(ip, "python3 -", py, 90, asRoot: false);
            var line = r.Item2.Replace("\r", "").Split('\n').FirstOrDefault(l => l.StartsWith("WARP {"));
            if (line == null) throw new Exception(L.T("WARP の登録に失敗しました: ") + r.Item2);
            return Json.Obj(line.Substring(5));
        }

        // お知らせ係を入れる（版が上がったときも、これで入れ直す）
        public static void InstallInfo(string ip)
        {
            // 先頭は空行（BOM が付いても、その行が無視されるだけで済むように）
            var r = Exec(ip, "bash -s", "\n" + CloudInit.InfoInstallScript(), 120);
            // 最後の「systemctl is-active」が active を返したか（ほかの行は、標準出力とエラー出力の順番が入れ替わることがある）
            bool active = r.Item2.Replace("\r", "").Split('\n').Any(l => l.Trim() == "active");
            if (r.Item1 != 0 || !active) throw new Exception(L.T("お知らせ係の設定に失敗しました: ") + r.Item2);
        }

        // 友達用アプリをサーバーに置く。友達のアプリは中継を通して取りに来て、署名（この PC の鍵）と SHA-256 を確かめてから入れ替える
        public static void UploadClient(string ip, byte[] exe, string sha, string version, string sig)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") ||
                !System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d{1,5}(\.\d{1,5}){1,3}$") ||
                !System.Text.RegularExpressions.Regex.IsMatch(sig, "^[A-Za-z0-9_-]{40,200}$"))
                throw new Exception(L.T("利用者用アプリの情報の形式が正しくありません"));
            var vjson = "{\"version\":\"" + version + "\",\"sha256\":\"" + sha + "\",\"size\":" + exe.Length + ",\"sig\":\"" + sig + "\"}";
            PlaceFile(ip, exe, sha, "RiftgateClient.exe", "version", vjson);
        }

        // Android の友達用アプリをサーバーに置く。Android のアプリも、署名（この PC の鍵）と SHA-256 を確かめてから入れる
        // （そのうえ Android 自身が、同じ鍵で署名した新しい版でなければ入れない）
        public static void UploadAndroid(string ip, byte[] apk, string sha, int code, string name, string sig)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") || code <= 0 ||
                !System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{1,5}(\.\d{1,5}){1,3}$") ||
                !System.Text.RegularExpressions.Regex.IsMatch(sig, "^[A-Za-z0-9_-]{40,200}$"))
                throw new Exception(L.T("利用者用アプリの情報の形式が正しくありません"));
            var vjson = "{\"code\":" + code + ",\"name\":\"" + name + "\",\"sha256\":\"" + sha + "\",\"size\":" + apk.Length + ",\"sig\":\"" + sig + "\"}";
            PlaceFile(ip, apk, sha, "Riftgate.apk", "android", vjson);
        }

        // 中身（file）を置いてから、版の情報（json.json）を置く（友達のアプリが、古い中身に新しい情報を読まないように）
        static void PlaceFile(string ip, byte[] data, string sha, string file, string json, string vjson)
        {
            string C = CloudInit.InfoDir + "/client";
            string G = CloudInit.InfoUser;
            string F = C + "/" + file;
            var cmd = "set -e; umask 027; test -d " + C + "; trap 'rm -f " + C + "/*.new " + C + "/*.tmp' EXIT; " +
                      "cat > " + F + ".new; " +
                      // Windows から送ると先頭に BOM（EF BB BF）が付く環境がある。exe は MZ・apk は PK で始まるので、付いていたら取る
                      "if [ \"$(head -c 3 " + F + ".new | od -An -tx1 | tr -d ' \\n')\" = efbbbf ]; then tail -c +4 " + F + ".new > " + F + ".tmp; mv " + F + ".tmp " + F + ".new; fi; " +
                      "echo '" + sha + "  " + F + ".new' | sha256sum -c - >/dev/null; " +
                      "chown root:" + G + " " + F + ".new; chmod 640 " + F + ".new; " +
                      "mv " + F + ".new " + F + "; " +
                      "printf '%s\\n' '" + vjson + "' > " + C + "/" + json + ".new; " +
                      "chown root:" + G + " " + C + "/" + json + ".new; chmod 640 " + C + "/" + json + ".new; " +
                      "mv " + C + "/" + json + ".new " + C + "/" + json + ".json; echo uploaded";
            var r = RunBytes(SshExe, Common(ip) + Quote((UserOf(ip) ?? "root") != "root" ? SudoWrap(cmd) : cmd), data, 900);
            if (r.Item1 != 0 || !r.Item2.Contains("uploaded")) throw new Exception(L.T("利用者用アプリをアップロードできませんでした: ") + r.Item2);
        }

        // 中国の IP の範囲（1 行 1 つの CIDR）を置く。通信量係が、デバイスの送り元の IP が中国かを決めるのに使う
        public static void PlaceCnList(string ip, string list)
        {
            var cmd = "set -e; umask 077; head -c 4000000 > " + CloudInit.Dir + "/cn-ip.new; mv " + CloudInit.Dir + "/cn-ip.new " + CloudInit.Dir + "/cn-ip.txt; echo placed";
            var r = Exec(ip, cmd, list, 120);
            if (r.Item1 != 0 || !r.Item2.Contains("placed")) throw new Exception(r.Item2);
        }

        // IP を変えたとき：友達ごとの新しいリンクと署名を、古いサーバーのお知らせ係に置く（お知らせ係は読むだけ）
        public static void PlaceMove(string ip, string json)
        {
            string D = CloudInit.InfoDir, G = CloudInit.InfoUser;
            var cmd = "set -e; umask 027; test -d " + D + "; trap 'rm -f " + D + "/move.new' EXIT; " +
                      "head -c 200000 > " + D + "/move.new; " +
                      "chown root:" + G + " " + D + "/move.new; chmod 640 " + D + "/move.new; " +
                      "mv " + D + "/move.new " + D + "/move.json; echo placed";
            var r = Exec(ip, cmd, json + "\n", 60);
            if (r.Item1 != 0 || !r.Item2.Contains("placed")) throw new Exception(r.Item2);
        }

        // 友達の「出口を変えて」のお願いを読む。分は決まった値だけ受け取る
        // 友達のお願いだけを読む（20 秒ごと）。通信量係が古い（お願いを読めない）ときは空
        // more：友達の「デバイスの数を増やして」のお願い（友達の ID → (台数, サーバーの時刻)）
        public static Dictionary<string, Tuple<int, long>> QueryRequests(string ip, out Dictionary<string, Tuple<int, long>> more)
        {
            more = new Dictionary<string, Tuple<int, long>>();
            var r = Exec(ip, "if grep -q \"mode == 'requests'\" /opt/riftgate/usage.py 2>/dev/null; then /usr/bin/python3 /opt/riftgate/usage.py requests; fi", null, 30);
            if (r.Item1 != 0) throw new Exception(L.T("申請の確認に失敗しました: ") + r.Item2);
            more = ParseMore(r.Item2);
            return ParseRequests(r.Item2);
        }

        // 友達の「デバイスの数を n 台に増やして」のお願い。台数は 2〜10 だけ受け取る
        public static Dictionary<string, Tuple<int, long>> ParseMore(string text)
        {
            var result = new Dictionary<string, Tuple<int, long>>();
            int i = text.IndexOf('{'), j = text.LastIndexOf('}');
            if (i < 0 || j < i) return result;
            Dictionary<string, object> o;
            try { o = Json.Obj(text.Substring(i, j - i + 1)); } catch { return result; }
            if (!o.TryGetValue("more", out var mo) || !(mo is Dictionary<string, object> all)) return result;
            foreach (var kv in all)
            {
                if (!Guid.TryParse(kv.Key, out var g) || g.ToString() != kv.Key || !(kv.Value is Dictionary<string, object> e)) continue;
                if (!e.TryGetValue("n", out var nv) || !int.TryParse(nv?.ToString(), out var n) || n < 2 || n > 10) continue;
                if (!e.TryGetValue("t", out var tv) || !long.TryParse(tv?.ToString(), out var t)) continue;
                result[kv.Key] = Tuple.Create(n, t);
            }
            return result;
        }

        public static Dictionary<string, Tuple<int, long>> ParseRequests(string text)
        {
            var result = new Dictionary<string, Tuple<int, long>>();
            int i = text.IndexOf('{'), j = text.LastIndexOf('}');
            if (i < 0 || j < i) return result;
            Dictionary<string, object> o;
            try { o = Json.Obj(text.Substring(i, j - i + 1)); } catch { return result; }
            if (!o.TryGetValue("req", out var rq) || !(rq is Dictionary<string, object> reqs)) return result;
            foreach (var kv in reqs)
            {
                if (!Guid.TryParse(kv.Key, out var g) || g.ToString() != kv.Key || !(kv.Value is Dictionary<string, object> e)) continue;
                if (!e.TryGetValue("m", out var mv) || !int.TryParse(mv?.ToString(), out var m) || Array.IndexOf(FriendExitMinutes, m) < 0) continue;
                if (!e.TryGetValue("t", out var tv) || !long.TryParse(tv?.ToString(), out var t)) continue;
                result[kv.Key] = Tuple.Create(m, t);
            }
            return result;
        }

        public static readonly int[] FriendExitMinutes = { 0, 30, 60, 180, 1440 };

        // サーバーが決めたデバイスの一覧（古いサーバーなら null）。形の正しいものだけ
        public static Dictionary<string, List<Device>> ParseDevices(string text)
        {
            int i = text.IndexOf('{'), j = text.LastIndexOf('}');
            if (i < 0 || j < i) return null;
            Dictionary<string, object> o;
            try { o = Json.Obj(text.Substring(i, j - i + 1)); } catch { return null; }
            if (!o.TryGetValue("devices", out var dv) || !(dv is Dictionary<string, object> all)) return null;
            var result = new Dictionary<string, List<Device>>();
            foreach (var kv in all)
            {
                if (!Guid.TryParse(kv.Key, out var g) || g.ToString() != kv.Key || !(kv.Value is ArrayList list)) continue;
                var ds = new List<Device>();
                foreach (var e in list)
                {
                    if (!(e is Dictionary<string, object> d)) continue;
                    string S(string k) => d.TryGetValue(k, out var x) ? x as string : null;
                    // 日時は決まった形（UTC の yyyy-MM-ddTHH:mm:ssZ）だけ受け取る（おかしな長い文字を設定に溜めない）
                    string When(string k) { var x = S(k); return x != null && System.Text.RegularExpressions.Regex.IsMatch(x, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$") ? x : ""; }
                    long N(string k) => d.TryGetValue(k, out var x) && long.TryParse(x?.ToString(), out var v) && v >= 0 ? v : 0;
                    string R = S("r"), W = S("rw"), M = S("um");
                    var dev = new Device
                    {
                        Id = S("id"), Video = S("video"), Key = S("key"), Kind = S("kind"), Added = When("added"), Seen = When("seen"),
                        Region = R != null && System.Text.RegularExpressions.Regex.IsMatch(R, "^(cn|other|none|[A-Z]{2})$") ? R : "",
                        RegionWhy = Array.IndexOf(new[] { "host", "tz", "region", "lang", "net", "sim", "keep", "probe", "ip" }, W) >= 0 ? W : "",
                        RegionAt = When("rt"),
                        UsedBytes = N("used"), Rate = N("rate"),
                        UsedMonth = M != null && System.Text.RegularExpressions.Regex.IsMatch(M, @"^\d{4}-\d{2}$") ? M : null,
                        IpCountry = S("ipc") == "cn" || S("ipc") == "other" ? S("ipc") : "",
                        IpCountryCode = CountryNames.IsCode(S("ipcc")) ? S("ipcc") : "",
                    };
                    if (Device.IsValid(dev) && ds.Count < 10) ds.Add(dev);
                }
                result[kv.Key] = ds;
            }
            return result;
        }

        public static Dictionary<string, long> ParseUsage(string text)
        {
            var result = new Dictionary<string, long>();
            // JSON の部分だけを読む（サーバーの係のメッセージが前後に混ざっても読めるように）
            int i = text.IndexOf('{'), j = text.LastIndexOf('}');
            if (i < 0 || j < i) return result;
            var o = Json.Obj(text.Substring(i, j - i + 1));
            if (!o.ContainsKey("stat") || !(o["stat"] is ArrayList)) return result;
            foreach (Dictionary<string, object> st in (ArrayList)o["stat"])
            {
                var parts = (st["name"] as string ?? "").Split(new[] { ">>>" }, StringSplitOptions.None);
                if (parts.Length < 4 || parts[0] != "user" || parts[2] != "traffic") continue;
                long v = st.ContainsKey("value") ? Convert.ToInt64(st["value"].ToString()) : 0;
                // 動画用の ID（"v:" + 友達）・デバイスごとの ID（"d:" + デバイス + ":" + 友達）の分は、その友達の分として数える
                var owner = parts[1].Length > 36 && Guid.TryParse(parts[1].Substring(parts[1].Length - 36), out _) ? parts[1].Substring(parts[1].Length - 36) : parts[1];
                result[owner] = (result.TryGetValue(owner, out var cur) ? cur : 0) + v;
            }
            return result;
        }

        static Tuple<int, string> Run(string exe, string args, string stdin, int timeoutSec) =>
            RunBytes(exe, args, stdin == null ? null : new UTF8Encoding(false).GetBytes(stdin.Replace("\r\n", "\n")), timeoutSec);

        // サーバーの返事は大きくても数百 KB。乗っ取られたサーバーが大きな返事でこの PC のメモリを使い切れないよう、8 MB で打ち切る（失敗として扱う）
        const int MaxOutputChars = 8 * 1024 * 1024;
        static string ReadCapped(System.IO.StreamReader r, Process p)
        {
            var sb = new StringBuilder();
            var buf = new char[16384];
            int n;
            while ((n = r.Read(buf, 0, buf.Length)) > 0)
            {
                if (sb.Length + n > MaxOutputChars) { try { p.Kill(); } catch { } break; }
                sb.Append(buf, 0, n);
            }
            return sb.ToString();
        }

        // 今の速さ：サーバーの中継（Xray）の通信量の数字を、2 秒ごとに 1 行（JSON）で出し続ける。
        // 数字は読むだけで 0 に戻さない（月の通信量は、今までどおり通信量係が数える）。root ではなく SSH のユーザーで動かす。
        // 接続が切れたら（書けなくなったら）止まる。念のため 30 分で必ず止まる（PC がつなぎ直す）
        public static readonly string LiveScript =
            "import json, subprocess, time\n" +
            "end = time.time() + 1800\n" +
            "while time.time() < end:\n" +
            "    s = {}\n" +
            "    try:\n" +
            "        r = subprocess.run(['/opt/riftgate/xray', 'api', 'statsquery', '--server=127.0.0.1:" + XrayConfig.ApiPort + "', '-pattern', 'user'], capture_output=True, text=True, timeout=10)\n" +
            "        o = json.loads(r.stdout[r.stdout.index('{'):]) if r.returncode == 0 else {}\n" +
            "        for x in o.get('stat') or []:\n" +
            "            p = str(x.get('name', '')).split('>>>')\n" +
            "            if len(p) >= 4 and p[0] == 'user' and p[2] == 'traffic':\n" +
            "                s[p[1]] = s.get(p[1], 0) + int(x.get('value', 0) or 0)\n" +
            "    except Exception:\n" +
            "        s = None\n" +
            "    if s is not None:\n" +
            "        try:\n" +
            "            print(json.dumps({'t': time.time(), 's': s}, separators=(',', ':')), flush=True)\n" +
            "        except Exception:\n" +
            "            break\n" +
            "    time.sleep(2)\n";

        // 長く動くコマンドの出力を 1 行ずつ受け取る（今の速さ用）。started で ssh のプロセスを渡す（止めるときは Kill する）。
        // 1 行は 256 KB まで（それより長い行は捨てる。乗っ取られたサーバーに、この PC のメモリを使い切られないように）
        public static void Stream(string ip, string command, string stdin, Action<Process> started, Action<string> line)
        {
            var psi = new ProcessStartInfo(SshExe, Common(ip) + Quote(command))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            };
            using (var p = Process.Start(psi))
            {
                started(p);
                var err = System.Threading.Tasks.Task.Run(() => ReadCapped(p.StandardError, p));   // 読み捨てる（詰まらないように）
                if (stdin != null) { var b = new UTF8Encoding(false).GetBytes(stdin.Replace("\r\n", "\n")); p.StandardInput.BaseStream.Write(b, 0, b.Length); }
                p.StandardInput.Close();
                var r = p.StandardOutput;
                var sb = new StringBuilder();
                bool drop = false;
                int c;
                while ((c = r.Read()) >= 0)
                {
                    if (c == '\n') { if (!drop && sb.Length > 0) line(sb.ToString()); sb.Clear(); drop = false; }
                    else if (drop) continue;
                    else if (sb.Length < 256 * 1024) sb.Append((char)c);
                    else { sb.Clear(); drop = true; }
                }
                p.WaitForExit(5000);
            }
        }

        static Tuple<int, string> RunBytes(string exe, string args, byte[] stdin, int timeoutSec)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                // VPS からの返事は UTF-8（友達の名前などの漢字が化けないように）
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            };
            using (var p = Process.Start(psi))
            {
                var outTask = System.Threading.Tasks.Task.Run(() => ReadCapped(p.StandardOutput, p));
                var errTask = System.Threading.Tasks.Task.Run(() => ReadCapped(p.StandardError, p));
                if (stdin != null) p.StandardInput.BaseStream.Write(stdin, 0, stdin.Length);
                p.StandardInput.Close();
                if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(); } catch { } return Tuple.Create(-1, L.T("タイムアウト")); }
                return Tuple.Create(p.ExitCode, (outTask.Result + errTask.Result).Trim());
            }
        }
    }
}
