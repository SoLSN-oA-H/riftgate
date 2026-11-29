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
        public const int InfoVersion = 11;   // 11：IP を変えたときの引っ越し先（move.json）。3：サーバーだけで通信量を数え、上限で止める係（usage.py）を追加。4：友達ごとの上限。5：ゲームの動画用の ID。6：友達が自分で出口を変える。7：家の出口の順番待ち。8：出口の切り替えの残り回数。9：お願いだけを読む軽い確認（requests）。10：家から出すサイトとアプリの一覧
        public const string InfoDir = "/var/lib/riftgate-info";
        public const int InfoPort = 10086;
        public const string InfoUser = "riftgate-info";   // お知らせ係だけのユーザー（Xray の設定や鍵は読めない）

        public const string InfoScript =
@"import http.client, json, os, re, shutil, socketserver, threading, time
from http.server import HTTPServer, BaseHTTPRequestHandler
http.client._MAXHEADERS = 20
http.client._MAXLINE = 4096
D = '/var/lib/riftgate-info'
SLOTS = threading.BoundedSemaphore(16)
class S(socketserver.ThreadingMixIn, HTTPServer):
    daemon_threads = True
    request_queue_size = 16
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
         '/client/RiftgateClient.exe': ('client/RiftgateClient.exe', 'application/octet-stream')}
class H(BaseHTTPRequestHandler):
    server_version = 'riftgate'
    sys_version = ''
    timeout = 15
    def log_message(self, *a):
        pass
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
        m = X.match(self.path.split('?', 1)[0])
        if not m or known(m.group(1)) is None:
            return self.small(404, b'{}')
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
@"import datetime, fcntl, json, os, re, shutil, stat, subprocess, sys
os.umask(0o077)
D = '/usr/local/etc/riftgate'
C = D + '/config.json'
L = D + '/limits.json'
ST = D + '/usage-state.json'
I = '/var/lib/riftgate-info'
XRAY = '/opt/riftgate/xray'
UUID = re.compile(r'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')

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
    if group:
        shutil.chown(tmp, 'root', group)
        os.chmod(tmp, mode)
    os.replace(tmp, p)

def num(v):
    try:
        return max(0, int(v))
    except Exception:
        return 0

def read_stats():
    try:
        r = subprocess.run([XRAY, 'api', 'statsquery', '--server=127.0.0.1:10085', '-pattern', 'user', '-reset'],
                           capture_output=True, text=True, timeout=20)
        o = json.loads(r.stdout[r.stdout.index('{'):]) if r.returncode == 0 else None
    except Exception:
        o = None
    out = {}
    for s in (o or {}).get('stat') or []:
        p = str(s.get('name', '')).split('>>>')
        if len(p) >= 4 and p[0] == 'user' and p[2] == 'traffic':
            u = owner(p[1])
            out[u] = out.get(u, 0) + num(s.get('value', 0))
    return out

def owner(email):  # ゲームの動画用の ID（'v:' + 友達の ID）は、その友達の分として数える
    return email[2:] if email.startswith('v:') else email

def take_requests():  # 友達が自分で出した「出口を変えて」のお願い（お知らせ係が置いたもの）を読んで消す
    reqs = {}
    R = I + '/req'
    for n in (os.listdir(R) if os.path.isdir(R) else []):
        if not UUID.match(n):
            continue
        try:
            fd = os.open(R + '/' + n, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
            with os.fdopen(fd) as f:
                if stat.S_ISREG(os.fstat(f.fileno()).st_mode):
                    o = json.loads(f.read(256))
                    if int(o['m']) in (0, 30, 60, 180, 1440):
                        reqs[n] = {'m': int(o['m']), 't': int(o['t'])}
        except Exception:
            pass
        try:
            os.unlink(R + '/' + n)
        except Exception:
            pass
    return reqs

mode = sys.argv[1] if len(sys.argv) > 1 else 'tick'
lock = open('/run/riftgate.lock', 'a')
fcntl.flock(lock, fcntl.LOCK_EX)  # PC からの書き換え・期限切れ処理と重ならないように
if mode == 'requests':  # PC が 20 秒ごとに呼ぶ軽い確認：お願いだけを渡す（通信量には触らない）
    print(json.dumps({'req': take_requests()}))
    sys.exit(0)
now = datetime.datetime.now(datetime.timezone.utc)
month = now.strftime('%Y-%m')
st = load(ST, {})
pending = {k: num(v) for k, v in (st.get('pending') or {}).items()}
for u, b in read_stats().items():
    pending[u] = pending.get(u, 0) + b

lim = load(L, None)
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
            if keep != clients:
                cfg['inbounds'][0]['settings']['clients'] = keep
                tmp = D + '/usage.new.json'
                save(tmp, cfg)
                if subprocess.run([XRAY, 'run', '-test', '-c', tmp], capture_output=True).returncode == 0:
                    shutil.chown(tmp, 'root', 'nogroup')
                    os.chmod(tmp, 0o640)
                    os.replace(tmp, C)
                    subprocess.run(['systemctl', 'restart', 'riftgate'])
                    print('limits applied, off:', len([c for c in clients if c not in keep]), file=sys.stderr)
                else:
                    os.remove(tmp)
        except Exception as e:
            print('limit error:', e, file=sys.stderr)
    if os.path.isdir(I):
        stamp = now.strftime('%Y-%m-%dT%H:%M:%SZ')
        video = {c['id']: str(c.get('video') or '') for c in friends}
        home = {c['id']: str(c.get('home') or '')[:32] for c in friends}   # 「家から出す」の期限（PC が決めたもの）
        seen = str(lim.get('seen') or '')[:32]                             # PC が最後に表を送ってきた時刻（PC が動いているか）
        queue = {c['id']: num(c.get('queue', 0)) for c in friends}         # 「家から出す」の順番待ちの何番目か（0 = 待っていない）
        left = {c['id']: num(c['changes_left']) if 'changes_left' in c else -1 for c in friends}   # 出口の切り替えの残り回数（-1 = わからない）
        reset = {c['id']: str(c.get('changes_reset') or '')[:32] for c in friends}                # 使い切ったとき、また使える時刻
        # 家から出すサイトとアプリ（PC が決めたもの。形と数を確かめてから渡す）
        hsites = [x for x in (lim.get('home_sites') or []) if isinstance(x, str) and re.match(r'^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$', x) and len(x) <= 253][:50]
        happs = [x for x in (lim.get('home_apps') or []) if isinstance(x, str) and re.match(r'^[A-Za-z0-9][A-Za-z0-9 _.()+-]{0,59}\.exe$', x, re.I)][:30]
        table = {u: {'used': est[u], 'cap': capu[u] or 0, 'month': month, 'updated': stamp,
                     'video': video[u] if UUID.match(video[u]) else '', 'home': home[u], 'host': seen,
                     'queue': queue[u], 'waiting': num(lim.get('waiting', 0)),
                     'left': left[u], 'reset': reset[u], 'sites': hsites, 'apps': happs} for u in fids}
        try:
            save(I + '/usage.json', table, 0o640, 'riftgate-info')
        except Exception as e:
            print('usage table error:', e, file=sys.stderr)
    if mode == 'collect':  # PC が受け取った分は、こちらの合計にも入れておく
        for u, b in pending.items():
            used[u] = used.get(u, 0) + b
    lim['used'] = used
    save(L, lim)

if mode == 'collect':
    reqs = take_requests()   # 友達のお願いも一緒に PC に渡す
    print(json.dumps({'stat': [{'name': 'user>>>%s>>>traffic>>>downlink' % u, 'value': b} for u, b in pending.items()], 'req': reqs}))
    pending = {}
st['pending'] = pending
save(ST, st)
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
            sb.Append("find " + InfoDir + " -type f -exec chmod 640 {} +\n");
            // 友達の「出口を変えて」のお願いを置く所（お知らせ係だけが書ける。読んで消すのは root の通信量係）
            sb.Append("mkdir -p " + InfoDir + "/req && chown " + InfoUser + ":" + InfoUser + " " + InfoDir + "/req && chmod 700 " + InfoDir + "/req\n");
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
InaccessiblePaths=/usr/local/etc/riftgate
ReadWritePaths=/var/lib/riftgate-info/req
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
            // 期限切れ処理も最新にする（ゲームの動画用の ID にも対応した版）
            sb.Append("cat > /opt/riftgate/expire.py <<'RIFTGATE_EOF'\n").Append(ExpireScript.Replace("\r\n", "\n")).Append("RIFTGATE_EOF\n");
            // 通信量係（root で動く：Xray の設定を書き換えて再起動するため。PC がオフでも上限で止める）
            sb.Append("cat > /opt/riftgate/usage.py <<'RIFTGATE_EOF'\n").Append(UsageScript.Replace("\r\n", "\n")).Append("RIFTGATE_EOF\n");
            sb.Append("chmod 644 /opt/riftgate/usage.py\n");
            sb.Append("cat > /etc/systemd/system/riftgate-usage.service <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate: count usage and apply monthly limits\n\n[Service]\nType=oneshot\nUMask=0077\nExecStart=/usr/bin/python3 /opt/riftgate/usage.py tick\nRIFTGATE_EOF\n");
            sb.Append("cat > /etc/systemd/system/riftgate-usage.timer <<'RIFTGATE_EOF'\n[Unit]\nDescription=Riftgate usage check\n\n[Timer]\nOnBootSec=1min\nOnUnitActiveSec=1min\nAccuracySec=10s\n\n[Install]\nWantedBy=timers.target\nRIFTGATE_EOF\n");
            sb.Append("systemctl daemon-reload\n");
            sb.Append("systemctl enable --now riftgate-usage.timer\n");
            sb.Append("systemctl enable riftgate-info\n");
            sb.Append("systemctl restart riftgate-info\n");
            sb.Append("sleep 1\n");
            sb.Append("systemctl is-active riftgate-info\n");
            return sb.ToString();
        }

        // VPS で 1 分ごとに動く：期限が過ぎた友達を「家から出す」の決まりから外す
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
        r['user'] = [x for x in r['user'] if x not in expired and not (x.startswith('v:') and x[2:] in expired)]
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

        // 友達の追加・削除のあと、VPS の設定を入れ替えて再起動する。
        // 1 行目に Xray の設定、2 行目に「家から出す」の期限の表を送る。VPS の期限切れ処理とはロックで順番にする
        // 3 行目は今月の上限の表（limits.json）。Xray の設定と同じロックの中で書き換え、サーバーの通信量係が古い上限で止めないようにする
        public static void PushConfig(string ip, string json, string homeUntilJson, string limitsJson)
        {
            if (json.Contains("\n") || homeUntilJson.Contains("\n") || limitsJson.Contains("\n")) throw new Exception(L.T("設定の形が正しくありません"));
            string D = CloudInit.Dir;
            string cmd =
                "umask 077; exec 9>" + CloudInit.Lock + "; flock 9; " +
                "IFS= read -r c; IFS= read -r h; IFS= read -r l; " +
                @"printf '%s\n' ""$l"" > " + D + "/limits.new && mv " + D + "/limits.new " + D + "/limits.json; " +
                // Windows から送ると先頭に BOM が付くことがあるので取り除く
                @"printf '%s\n' ""$c"" | sed '1s/^\xEF\xBB\xBF//' > " + D + "/new.json; " +
                @"printf '%s\n' ""$h"" > " + D + "/home-until.new; " +
                "out=$(/opt/riftgate/xray run -test -c " + D + "/new.json 2>&1) || { echo \"$out\" | tail -n 3; rm -f " + D + "/new.json " + D + "/home-until.new; exit 1; }; " +
                "install -m 640 -o root -g nogroup " + D + "/new.json " + D + "/config.json && rm -f " + D + "/new.json && " +
                "mv " + D + "/home-until.new " + D + "/home-until.json && " +
                "systemctl restart riftgate && systemctl is-active riftgate && " +
                "{ exec 9>&-; if [ -f /opt/riftgate/usage.py ]; then /usr/bin/python3 /opt/riftgate/usage.py tick >/dev/null 2>&1; fi; true; }";
            var r = Exec(ip, cmd, json + "\n" + homeUntilJson + "\n" + limitsJson + "\n", 90);
            if (r.Item1 != 0) throw new Exception(L.T("サーバーの設定の書き換えに失敗しました: ") + r.Item2);
        }

        public const string BackupPath = CloudInit.Dir + "/backup.json";

        // 友達ごとの「前回からの通信量」を受け取る。同時に、設定の控えを VPS に置き（PC のデータが消えたときの復元用）、
        // 今月の上限と友達の一覧（limits.json）をサーバーの通信量係に渡す（PC がオフの間も、サーバーだけで上限で止めるため）。
        // 通信量係がまだ無いサーバーでは、前と同じく Xray の数字を直接読む
        // requests：友達が自分で出した「出口を変えて」のお願い（友達の ID → (分, サーバーの時刻)）
        public static Dictionary<string, long> QueryUsage(string ip, string backupJson, string limitsJson, out Dictionary<string, Tuple<int, long>> requests)
        {
            requests = new Dictionary<string, Tuple<int, long>>();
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
                throw new Exception(L.T("友達用アプリの情報の形が正しくありません"));
            string C = CloudInit.InfoDir + "/client";
            string G = CloudInit.InfoUser;
            var vjson = "{\"version\":\"" + version + "\",\"sha256\":\"" + sha + "\",\"size\":" + exe.Length + ",\"sig\":\"" + sig + "\"}";
            var cmd = "set -e; umask 027; test -d " + C + "; trap 'rm -f " + C + "/*.new " + C + "/*.tmp' EXIT; " +
                      "cat > " + C + "/RiftgateClient.exe.new; " +
                      // Windows から送ると先頭に BOM（EF BB BF）が付く環境がある。exe は MZ で始まるので、付いていたら取る
                      "if [ \"$(head -c 3 " + C + "/RiftgateClient.exe.new | od -An -tx1 | tr -d ' \\n')\" = efbbbf ]; then tail -c +4 " + C + "/RiftgateClient.exe.new > " + C + "/RiftgateClient.exe.tmp; mv " + C + "/RiftgateClient.exe.tmp " + C + "/RiftgateClient.exe.new; fi; " +
                      "echo '" + sha + "  " + C + "/RiftgateClient.exe.new' | sha256sum -c - >/dev/null; " +
                      "chown root:" + G + " " + C + "/RiftgateClient.exe.new; chmod 640 " + C + "/RiftgateClient.exe.new; " +
                      "mv " + C + "/RiftgateClient.exe.new " + C + "/RiftgateClient.exe; " +
                      "printf '%s\\n' '" + vjson + "' > " + C + "/version.new; " +
                      "chown root:" + G + " " + C + "/version.new; chmod 640 " + C + "/version.new; " +
                      "mv " + C + "/version.new " + C + "/version.json; echo uploaded";
            var r = RunBytes(SshExe, Common(ip) + Quote((UserOf(ip) ?? "root") != "root" ? SudoWrap(cmd) : cmd), exe, 900);
            if (r.Item1 != 0 || !r.Item2.Contains("uploaded")) throw new Exception(L.T("友達用アプリを置けませんでした: ") + r.Item2);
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
        public static Dictionary<string, Tuple<int, long>> QueryRequests(string ip)
        {
            var r = Exec(ip, "if grep -q \"mode == 'requests'\" /opt/riftgate/usage.py 2>/dev/null; then /usr/bin/python3 /opt/riftgate/usage.py requests; fi", null, 30);
            if (r.Item1 != 0) throw new Exception(L.T("お願いの確認に失敗しました: ") + r.Item2);
            return ParseRequests(r.Item2);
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
                // ゲームの動画用の ID（"v:" + 友達の ID）の分は、その友達の分として数える
                var owner = parts[1].StartsWith(Friend.VideoPrefix) ? parts[1].Substring(Friend.VideoPrefix.Length) : parts[1];
                result[owner] = (result.TryGetValue(owner, out var cur) ? cur : 0) + v;
            }
            return result;
        }

        static Tuple<int, string> Run(string exe, string args, string stdin, int timeoutSec) =>
            RunBytes(exe, args, stdin == null ? null : new UTF8Encoding(false).GetBytes(stdin.Replace("\r\n", "\n")), timeoutSec);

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
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                if (stdin != null) p.StandardInput.BaseStream.Write(stdin, 0, stdin.Length);
                p.StandardInput.Close();
                if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(); } catch { } return Tuple.Create(-1, "タイムアウト"); }
                return Tuple.Create(p.ExitCode, (outTask.Result + errTask.Result).Trim());
            }
        }
    }
}
