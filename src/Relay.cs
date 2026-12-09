using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Threading;

namespace Riftgate
{
    // 家の PC 側の中継と、VPS の作成・入れ替え・削除をまとめて行う
    class Relay : IDisposable
    {
        public readonly Settings S;
        readonly XrayProcess home = new XrayProcess("home");
        readonly object gate = new object();
        readonly object sshGate = new object(); // VPS の設定の書き換えと通信量の読み取りを同時にしない
        // この家のインターネット上の IP（Cloudflare で調べたもの・VPS から見えたもの）。家から出す通信で、家に戻ってこないように止める
        readonly SortedSet<string> homeIps = new SortedSet<string>(StringComparer.Ordinal);
        void AddHomeIp(string ip) { if (Ssh.ValidIp(ip)) lock (homeIps) homeIps.Add(ip); }
        bool HomeIpKnown { get { lock (homeIps) return homeIps.Count > 0; } }
        string homeConfig;                       // 今動いている家側の設定（同じなら再起動しない）

        public Relay(Settings s)
        {
            S = s;
            home.Output += l => Log.Write("[xray] " + l);
            Ssh.UserOf = ip => (pendingServer != null && pendingServer.Ip == ip ? pendingServer : KnownServers().FirstOrDefault(x => x.Ip == ip))?.SshUser ?? "root";
        }

        Server pendingServer; // 設定中・復元中のサーバー（まだ S.Current に入っていないもの）

        // 家へのトンネルは、家から出す友達がいるとき（と、そのテスト中）だけ開く。
        // 開きっぱなしにすると、VPS を乗っ取られた場合にいつでも家の IP から出られてしまうため
        public void UpdateHome(bool forTest = false, params string[] extraIps)
        {
            lock (gate)
            {
                var ips = new List<string>();
                if (S.Current != null && Ssh.ValidIp(S.Current.Ip)) ips.Add(S.Current.Ip);
                ips.AddRange(extraIps.Where(i => Ssh.ValidIp(i) && !ips.Contains(i)));
                if (ips.Count == 0 || !(forTest || S.AnyHome) || !HomeIpKnown) { home.Stop(); homeConfig = null; return; }
                var json = XrayConfig.Home(S, ips, OwnAddresses());
                if (home.Running && json == homeConfig) return; // 同じ設定なら、つないだままにする（友達の通信を切らない）
                home.Start(json);
                homeConfig = json;
            }
        }

        public bool HomeRunning => home.Running;

        // この PC の IP と家のグローバル IP（家から出す友達が、これらに戻ってこないように）
        IEnumerable<string> OwnAddresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var a in ni.GetIPProperties().UnicastAddresses)
                        if (a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) list.Add(a.Address.ToString());
            }
            catch { }
            lock (homeIps) list.AddRange(homeIps);
            return list.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        }

        // 自分で VPS を通ってネットに出られるか確かめる。viaHome なら VPS → 家 → ネット
        public bool SelfTest(string ip, int tries = 1, bool viaHome = false)
        {
            if (viaHome && S.Current != null && !HomeIpKnown) AddHomeIp(Ssh.ClientIp(S.Current.Ip));
            if (viaHome && !HomeRunning) { UpdateHome(forTest: true); Thread.Sleep(3000); }
            try
            {
                for (int t = 0; t < tries; t++)
                {
                    if (t > 0) Thread.Sleep(4000);
                    int port = XrayBin.FreePort();
                    string user = Settings.RandomHex(16), pass = Settings.RandomHex(32); // ほかのプログラムに使われないように
                    using (var x = new XrayProcess("selftest"))
                    {
                        x.Start(XrayConfig.SelfTest(S, ip, port, user, pass, viaHome));
                        Thread.Sleep(1200);
                        try
                        {
                            // 家から出る道を試すときは、家から出すサイトを開く（VPS は家から出すサイトだけを家へ回すため。
                            // ほかのサイトでは VPS から直接出てしまい、家の道を試せない）。YouTube があれば確認用のページ、
                            // 無ければ一覧の最初のサイトの入口で、返事が来れば（中身や番号は問わない）通れたとする
                            bool ytHome = viaHome && S.HomeSiteList.Any(d => d == "youtube.com" || d == "www.youtube.com");
                            string anyHome = viaHome && !ytHome ? S.HomeSiteList.FirstOrDefault() : null;
                            var req = (HttpWebRequest)WebRequest.Create(ytHome ? "https://www.youtube.com/generate_204"
                                : anyHome != null ? "https://" + anyHome + "/" : "https://www.gstatic.com/generate_204");
                            req.Proxy = new WebProxy("127.0.0.1", port) { Credentials = new NetworkCredential(user, pass) };
                            req.Timeout = 15000;
                            req.ReadWriteTimeout = 15000;
                            req.AllowAutoRedirect = false;   // ほかのサイトへ飛ばされると、そこは VPS から出てしまう
                            try
                            {
                                using (var res = (HttpWebResponse)req.GetResponse())
                                    if ((int)res.StatusCode == 204 || anyHome != null) return true;
                            }
                            catch (WebException wex) when (anyHome != null && wex.Response != null) { wex.Response.Dispose(); return true; }
                        }
                        catch (Exception ex) { Log.Write(L.F("接続テスト失敗（{0} 回目）: {1}", t + 1, ex.Message)); }
                    }
                }
                return false;
            }
            finally { if (viaHome) UpdateHome(); }
        }

        void EnsureSshKey(Vultr v)
        {
            var pub = Ssh.EnsureKey();
            if (string.IsNullOrEmpty(S.SshKeyId) || !v.SshKeyExists(S.SshKeyId))
            {
                S.SshKeyId = v.AddSshKey("riftgate-" + Settings.RandomHex(6), pub);
                S.Save();
            }
        }

        // 22 番（SSH）をこの家の IP にだけ開ける。家の IP が変わっていたら直す
        void EnsureFirewall(Vultr v)
        {
            var ip = Vultr.HomePublicIp();
            if (ip == null) throw new Exception(L.T("この PC のインターネット上の IP が分かりませんでした（ネットにつながっているか確認してください）。"));
            // 今のサーバーに付いているファイアウォールがあれば、それを使う
            if (S.Current != null && string.IsNullOrEmpty(S.FirewallGroupId))
                try { S.FirewallGroupId = v.InstanceFirewall(S.Current.InstanceId); } catch { }
            S.FirewallGroupId = v.EnsureFirewall(S.FirewallGroupId, ip);
            if (S.Current != null)
            {
                try { if (v.InstanceFirewall(S.Current.InstanceId) != S.FirewallGroupId) v.AttachFirewall(S.Current.InstanceId, S.FirewallGroupId); }
                catch (Exception ex) { Log.Write(L.T("ファイアウォールをサーバーに付けられませんでした: ") + ex.Message); }
            }
            AddHomeIp(ip);
            S.Save();
        }

        IEnumerable<Server> KnownServers(params Server[] extra) =>
            new[] { S.Current }.Concat(S.Retiring).Concat(extra).Where(x => x != null);

        // 新しい VPS を作る。すでにあれば入れ替える（＝IP が変わる）
        public void CreateOrRotate(Action<string> progress, CancellationToken ct)
        {
            if (!Ssh.Available) throw new Exception(L.T("Windows の OpenSSH クライアントが見つかりません（設定 → システム → オプション機能 で「OpenSSH クライアント」を追加してください）。"));
            LastHandOff = false;
            var v = new Vultr(S.ApiKey);
            progress(L.T("準備中…"));
            v.CheckKey();
            S.EnsureIdentity();
            RollMonth();
            if (string.IsNullOrEmpty(S.Region)) throw new Exception(L.T("サーバーを作る場所を選んでください。"));
            S.Save();
            EnsureSshKey(v);
            EnsureFirewall(v);

            // サーバーごとに SSH のホスト鍵を作る。PC はこの鍵の相手だけを信用する（なりすましを防ぐ）
            var hostKey = Ssh.NewHostKey();
            progress(L.T("サーバーを注文しています…"));
            int bandwidthGb;
            var fresh = new Server
            {
                InstanceId = v.CreateInstance(S.Region, CloudInit.Script(hostKey.Item1, hostKey.Item2), S.SshKeyId, S.FirewallGroupId, out bandwidthGb),
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                Region = S.Region,
                RegionName = S.RegionName,
                HostKey = hostKey.Item2,
            };
            S.PlanBandwidthGb = bandwidthGb;
            // 途中で失敗・強制終了しても、次回起動時に消せるようにしておく
            S.Retiring.Add(fresh);
            S.Save();
            Log.Write(L.T("サーバー作成: ") + fresh.InstanceId);
            var old = S.Current;
            try
            {
                fresh.Ip = v.WaitActive(fresh.InstanceId, progress, ct);
                S.Save();
                Log.Write(L.T("サーバーの IP: ") + fresh.Ip);
                Ssh.PinHosts(KnownServers());
                Ssh.WaitReady(fresh.Ip, progress, ct);

                // 偽装先は、サーバーが無いとき（最初・消したあと）だけ場所に合わせて選び直す。VPS から確かめる。
                // IP を変えるときは同じものを使う（入れ替えの途中で古いサーバーにつながらなくなるのを防ぐ）
                if (S.Current == null || string.IsNullOrEmpty(S.Sni))
                {
                    progress(L.T("偽装先を選んでいます…"));
                    var place = v.Places(null).FirstOrDefault(p => p.Id == S.Region);
                    S.Sni = XrayBin.PickSni(place?.Country, place?.Continent, host => Ssh.TlsOk(fresh.Ip, host));
                    Log.Write(L.T("偽装先: ") + S.Sni);
                }

                // 秘密の入った設定は、ここで初めて SSH で送る
                progress(L.T("サーバーに設定を送っています…"));
                var json = XrayConfig.Server(S, fresh);
                var err = XrayBin.TestConfig(json);
                if (err != null) throw new Exception(L.T("設定の確認に失敗しました: ") + err);
                Ssh.PushConfig(fresh.Ip, json, XrayConfig.HomeUntilJson(S), LimitsJson());
                try { v.ClearUserData(fresh.InstanceId); } catch (Exception ex) { Log.Write(L.T("Vultr の初期設定を消せませんでした: ") + ex.Message); }
                Thread.Sleep(2000);

                progress(L.T("つながるか確かめています…"));
                if (!SelfTest(fresh.Ip, 5)) throw new Exception(L.T("新しいサーバーを通してネットにつながりませんでした。"));

                if (old != null) { progress(L.T("古いサーバーの通信量を読んでいます…")); TryPoll(old.Ip); }
                S.Retiring.Remove(fresh);
                S.Current = fresh;
                S.ExcludedOnServer = OverList();
                if (old != null) S.Retiring.Add(old);
                S.Save();
                UpdateHome();
            }
            catch
            {
                UpdateHome();
                try { v.DeleteInstance(fresh.InstanceId); S.Retiring.Remove(fresh); S.Save(); } catch { }
                throw;
            }
            if (old != null && !old.Manual) HandOff(old, fresh, progress, ct);
            progress(L.T("古いサーバーを消しています…"));
            DeleteRetiring(v);
            Ssh.PinHosts(KnownServers());
        }

        public const int HandOffSeconds = 90;
        public bool LastHandOff { get; private set; }   // 直前の IP の変更で、古いサーバーに友達用の新しいリンクを置けたか   // 友達のアプリは 1 分ごとにお知らせ係に聞くので、それより少し長く待つ

        // 今つないでいる友達のアプリを、新しいサーバーへ移す。古いサーバーに「新しいリンク + この PC の署名」を置いて、
        // 少し待ってから消す（Vultr は 1 時間単位の料金なので、待っても料金は増えない）。つないでいない友達には、リンクを送り直す
        void HandOff(Server old, Server fresh, Action<string> progress, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(S.UpdatePublicKey) || S.Friends.Count == 0 || string.IsNullOrEmpty(old.Ip)) return;
            try
            {
                progress(L.T("利用者のアプリに、新しいサーバーを知らせています…"));
                if (old.InfoVersion < CloudInit.InfoVersion) { Ssh.InstallInfo(old.Ip); old.InfoVersion = CloudInit.InfoVersion; S.Save(); }
                var map = new Dictionary<string, object>();
                foreach (var f in S.Friends)
                {
                    var link = XrayConfig.ShareLink(S, f, fresh.Ip);
                    map[f.Uuid] = new Dictionary<string, object> { ["link"] = link, ["sig"] = UpdateSign.SignMove(S, f.Uuid, link) };
                }
                Ssh.PlaceMove(old.Ip, Json.Write(map));
                LastHandOff = true;
                Log.Write(L.T("旧サーバーに利用者用アプリ向けの新しいリンクを保存しました"));
                progress(L.F("利用者のアプリが新しいサーバーに移るのを待っています（{0} 秒）…", HandOffSeconds));
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(HandOffSeconds));
                TryPoll(old.Ip);   // 待っている間に古いサーバーで使った分も数える
            }
            catch (Exception ex) { Log.Write(L.T("利用者のアプリに新しいサーバーを知らせられませんでした: ") + ex.Message); }
        }

        // 自分で用意したサーバー（Oracle の無料枠など）を、Vultr と同じ形に設定する。
        // 1) 初回だけ相手の鍵をその場で覚えてつなぐ → 2) 初期設定（こちらで作ったホスト鍵に入れ替え）→ 3) 以後はその鍵だけを信用
        public void SetupManual(string ip, string user, int bandwidthGb, Action<string> progress, CancellationToken ct)
        {
            if (!Ssh.Available) throw new Exception(L.T("Windows の OpenSSH クライアントが見つかりません（設定 → システム → オプション機能 で「OpenSSH クライアント」を追加してください）。"));
            if (S.Current != null) throw new Exception(L.T("今使っているサーバーを先に消す（外す）必要があります。"));
            if (!Ssh.ValidIp(ip)) throw new Exception(L.T("IP の形が正しくありません（例：123.45.67.89）。"));
            if (!Ssh.ValidUser(user)) throw new Exception(L.T("ユーザー名の形が正しくありません（例：ubuntu）。"));
            Ssh.EnsureKey();
            S.EnsureIdentity();
            RollMonth();
            S.PlanBandwidthGb = Math.Max(100, Math.Min(bandwidthGb, 100_000));
            S.Save();
            var fresh = new Server { Ip = ip, SshUser = user, Manual = true, CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), RegionName = "自分で用意したサーバー" };
            pendingServer = fresh;
            try
            {
                progress(L.T("サーバーにつないでいます…"));
                Ssh.ForgetFirst();
                var r = Ssh.ExecFirst(ip, user, "echo ok; uname -m; . /etc/os-release && echo $ID", null, 40);
                if (r.Item1 != 0 || !r.Item2.Contains("ok"))
                    throw new Exception(L.T("サーバーにつなげませんでした。IP・ユーザー名、サーバーに公開鍵を登録したか、22 番がこの家の IP から開いているかを確認してください。\n\n") + Tail(r.Item2));
                var os = r.Item2.ToLowerInvariant();
                if (!os.Contains("ubuntu") && !os.Contains("debian")) throw new Exception(L.T("Ubuntu か Debian のサーバーだけに対応しています。\n\n") + Tail(r.Item2));

                progress(L.T("サーバーを初期設定しています（数分かかります）…"));
                var hostKey = Ssh.NewHostKey();
                fresh.HostKey = hostKey.Item2;
                var setup = Ssh.ExecFirst(ip, user, "bash -s", CloudInit.Script(hostKey.Item1, hostKey.Item2), 900);
                Ssh.ForgetFirst();
                Ssh.PinHosts(KnownServers(fresh));
                if (setup.Item1 != 0)
                {
                    var log = Ssh.Exec(ip, "tail -n 5 /var/log/riftgate-setup.log", null, 30);
                    throw new Exception(L.T("サーバーの初期設定に失敗しました:\n") + Tail(log.Item2 + "\n" + setup.Item2));
                }
                Ssh.WaitReady(ip, progress, ct);   // ここからは、こちらで作ったホスト鍵の相手だけを信用する

                if (string.IsNullOrEmpty(S.Sni))
                {
                    progress(L.T("偽装先を選んでいます…"));
                    S.Sni = XrayBin.PickSni(null, null, host => Ssh.TlsOk(ip, host));
                    Log.Write(L.T("偽装先: ") + S.Sni);
                }
                progress(L.T("サーバーに設定を送っています…"));
                var json = XrayConfig.Server(S, fresh);
                var err = XrayBin.TestConfig(json);
                if (err != null) throw new Exception(L.T("設定の確認に失敗しました: ") + err);
                Ssh.PushConfig(ip, json, XrayConfig.HomeUntilJson(S), LimitsJson());
                Thread.Sleep(2000);

                progress(L.T("つながるか確かめています…"));
                if (!SelfTest(ip, 5))
                    throw new Exception(L.T("サーバーを通してネットにつながりませんでした。\nサーバーの会社の画面（Oracle なら Security List）で、TCP 443 番が外から入れるように開いているか確認してください。"));
                S.Current = fresh;
                S.ExcludedOnServer = OverList();
                S.Save();
                Log.Write(L.T("自分で用意したサーバーを設定しました: ") + ip);
            }
            finally
            {
                pendingServer = null;
                Ssh.ForgetFirst();
                Ssh.PinHosts(KnownServers());
                UpdateHome();
            }
        }

        static string Tail(string s)
        {
            s = (s ?? "").Trim();
            return s.Length > 600 ? s.Substring(s.Length - 600) : s;
        }

        public void DeleteCurrent(Action<string> progress)
        {
            if (S.Current == null) return;
            TryPoll(S.Current.Ip);
            if (S.Current.Manual)
            {
                progress(L.T("サーバーの中継を止めています…"));
                try { Ssh.Exec(S.Current.Ip, "systemctl disable --now riftgate riftgate-expire.timer; systemctl disable --now riftgate-info 2>/dev/null; true", null, 30); }
                catch (Exception ex) { Log.Write(L.T("中継を止められませんでした: ") + ex.Message); }
                S.Current = null;
                S.Save();
                UpdateHome();
                Ssh.PinHosts(KnownServers());
                return;
            }
            S.Retiring.Add(S.Current);
            S.Current = null;
            S.Save();
            UpdateHome();
            progress(L.T("サーバーを消しています…"));
            DeleteRetiring(new Vultr(S.ApiKey));
        }

        // 消し残したサーバーを消す（料金がかからないように）
        public void DeleteRetiring(Vultr v = null)
        {
            if (S.Retiring.Count == 0 || !S.HasApiKey) return;
            v = v ?? new Vultr(S.ApiKey);
            foreach (var old in S.Retiring.ToList())
            {
                try
                {
                    v.DeleteInstance(old.InstanceId);
                    S.Retiring.Remove(old);
                    S.Save();
                    Log.Write(L.T("サーバー削除: ") + old.InstanceId);
                }
                catch (Exception ex) { Log.Write(L.T("サーバー削除に失敗（あとでもう一度やります）: ") + ex.Message); }
            }
            Ssh.PinHosts(KnownServers());
        }

        // 友達の一覧を VPS に反映する（失敗したら、2 分ごとの読み取りのときにやり直す）
        public void PushFriends(Action<string> progress)
        {
            lock (sshGate)
            {
                if (S.Current == null) return;
                // 設定を書き換えると VPS の数字が 0 に戻るので、先に読んでおく
                TryPollCore(S.Current.Ip);
                progress(L.T("サーバーの設定を書き換えています…"));
                PushCore();
            }
        }

        void PushCore()
        {
            try
            {
                var json = XrayConfig.Server(S, S.Current);
                var err = XrayBin.TestConfig(json);
                if (err != null) throw new Exception(L.T("設定の確認に失敗しました: ") + err);
                var excluded = OverList();
                Ssh.PushConfig(S.Current.Ip, json, XrayConfig.HomeUntilJson(S), LimitsJson());
                S.ExcludedOnServer = excluded;
                S.PushPending = false;
                S.ServerConfigVersion = XrayConfig.ServerConfigVersion;
                S.Save();
                UpdateHome();
                Thread.Sleep(3000);
            }
            catch
            {
                S.PushPending = true;
                S.Save();
                throw;
            }
        }

        List<string> OverList() => S.Friends.Where(f => S.IsOver(f)).Select(f => f.Uuid).OrderBy(u => u).ToList();

        // 月が替わったら数字を 0 に戻す（Vultr の請求は月ごと）
        bool RollMonth()
        {
            if (S.UsageMonth == Settings.ThisMonth) return false;
            if (S.UsageMonth == null) { S.UsageMonth = Settings.ThisMonth; S.Save(); return false; } // 初回は数え始めるだけ
            S.UsageMonth = Settings.ThisMonth;
            S.UsageEstimated = false;
            foreach (var f in S.Friends) f.UsedBytes = 0;
            S.Save();
            Log.Write(L.T("月が替わったので通信量を 0 に戻しました"));
            return true;
        }

        // 前回の読み取りからこれ以上使っていれば「使用中」とみなす（接続を保つだけの小さな通信は除く）
        const long ActiveThresholdBytes = 200_000;

        void TryPoll(string ip) { lock (sshGate) TryPollCore(ip); }

        // ---------- 今の速さ（画面を開いている間だけ、サーバーの数字を 2 秒ごとに受け取る） ----------
        readonly object liveLock = new object();
        string liveIp;                       // 受け取っているサーバー（null = 止めている）
        System.Diagnostics.Process liveProc;
        Dictionary<string, long> livePrev;   // 前回の数字（名前 → バイト）
        double livePrevT;                    // 前回のサーバーの時刻（秒）
        DateTime lastLiveAt = DateTime.MinValue;
        DateTime lastLiveError = DateTime.MinValue;
        public event Action LiveUpdated;

        // on：受け取る（今のサーバーから）。何度呼んでもよい（同じなら何もしない）
        public void Live(bool on)
        {
            lock (liveLock)
            {
                string ip = on && S.Current != null && Ssh.ValidIp(S.Current.Ip) ? S.Current.Ip : null;
                if (ip == liveIp) return;
                liveIp = ip;
                try { liveProc?.Kill(); } catch { }
                liveProc = null;
                if (ip != null) new Thread(() => LiveLoop(ip)) { IsBackground = true }.Start();
            }
        }

        void LiveLoop(string ip)
        {
            int fails = 0;
            while (true)
            {
                lock (liveLock) if (liveIp != ip) return;
                var start = DateTime.UtcNow;
                livePrev = null;
                try
                {
                    Ssh.Stream(ip, "/usr/bin/python3 -u -", Ssh.LiveScript,
                        p => { lock (liveLock) { if (liveIp != ip) { try { p.Kill(); } catch { } } else liveProc = p; } },
                        l => { try { OnLive(l); } catch (Exception) { } });   // 1 行がおかしくても、受け取りは続ける
                }
                catch (Exception ex)
                {
                    if (DateTime.UtcNow - lastLiveError > TimeSpan.FromHours(1)) { lastLiveError = DateTime.UtcNow; Log.Write(L.T("今の速さの受け取りに失敗: ") + ex.Message); }
                }
                // すぐ切れたときは、だんだん間をあけてつなぎ直す（最大 1 分）
                fails = DateTime.UtcNow - start < TimeSpan.FromMinutes(1) ? Math.Min(fails + 1, 12) : 0;
                for (int i = 0; i < Math.Max(1, fails * 5) * 10; i++)
                {
                    lock (liveLock) if (liveIp != ip) return;
                    Thread.Sleep(100);
                }
            }
        }

        static readonly System.Text.RegularExpressions.Regex OwnerTail = new System.Text.RegularExpressions.Regex("([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$");
        static readonly System.Text.RegularExpressions.Regex DevName = new System.Text.RegularExpressions.Regex("^[dv]:([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}):[0-9a-f-]{36}$");

        // サーバーからの 1 行：{"t": サーバーの時刻, "s": {名前: そこまでのバイト数}}
        void OnLive(string line)
        {
            Dictionary<string, object> o;
            try { o = Json.Obj(line); } catch { return; }
            if (o == null || !o.TryGetValue("t", out var tv) || !double.TryParse(Convert.ToString(tv, System.Globalization.CultureInfo.InvariantCulture),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t)) return;
            if (!o.TryGetValue("s", out var sv) || !(sv is Dictionary<string, object> s) || s.Count > 5000) return;
            var cur = new Dictionary<string, long>();
            foreach (var kv in s)
                if (kv.Key.Length <= 100 && long.TryParse(Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture), out var v) && v >= 0) cur[kv.Key] = v;
            var prev = livePrev; double dt = t - livePrevT;
            livePrev = cur; livePrevT = t;
            if (prev == null || dt < 0.5 || dt > 30) return;
            // 数字が戻った（通信量係が 1 分ごとに読んで 0 に戻す）回は、速さを変えない（その回だけ少なく見えてしまうため）
            if (cur.Any(kv => prev.TryGetValue(kv.Key, out var pv) && kv.Value < pv)) return;
            var perFriend = new Dictionary<string, long>();
            var perDev = new Dictionary<string, long>();
            foreach (var kv in cur)
            {
                if (!prev.TryGetValue(kv.Key, out var pv)) continue;   // 初めて出た名前は、いつからの数字かわからないので数えない
                long d = kv.Value - pv;
                if (d <= 0) continue;
                var m = OwnerTail.Match(kv.Key);
                if (m.Success) perFriend[m.Groups[1].Value] = (perFriend.TryGetValue(m.Groups[1].Value, out var a) ? a : 0) + d;
                var dm = DevName.Match(kv.Key);
                if (dm.Success) perDev[dm.Groups[1].Value] = (perDev.TryGetValue(dm.Groups[1].Value, out var b) ? b : 0) + d;
            }
            var now = DateTime.UtcNow;
            var stamp = now.ToString("yyyy-MM-ddTHH:mm:ssZ");
            foreach (var f in S.Friends.ToList())
            {
                f.Rate = (long)((perFriend.TryGetValue(f.Uuid, out var fb) ? fb : 0) / dt);
                f.RateAt = now;
                foreach (var d in (f.Devices ?? new List<Device>()).ToList())
                {
                    long db = perDev.TryGetValue(d.Id, out var x) ? x : 0;
                    d.Rate = (long)(db / dt);
                    if (db > 0) d.Seen = stamp;
                }
            }
            lastLiveAt = now;
            LiveUpdated?.Invoke();
        }
        DateTime lastRead = DateTime.MinValue;   // 前回、通信量を読んだ時刻（UTC）

        // サーバーが決めたデバイスの一覧を、控えに写す（外したデバイスは、サーバーが消すまで出さない）
        void SyncDevices(Dictionary<string, List<Device>> devices)
        {
            // 友達の ID・動画用 ID・家へのトンネルなどと同じ ID、ほかのデバイスと重なる ID は受け取らない
            // （乗っ取られたサーバーが送ってきても、Xray の設定が壊れて書き換えられなくならないように）
            var taken = new HashSet<string>(S.Friends.SelectMany(x => new[] { x.Uuid, x.VideoUuid }).Concat(new[] { S.BridgeUuid, S.SelfTestUuid, S.SelfTestHomeUuid })
                                             .Where(x => !string.IsNullOrEmpty(x)), StringComparer.OrdinalIgnoreCase);
            foreach (var f in S.Friends)
            {
                var before = f.Devices ?? new List<Device>();
                // 使える数より多くは受け取らない（乗っ取られたサーバーが、架空のデバイスを登録して控えに残せないように）
                int max = Settings.MaxDevicesOf(f) > 0 ? Math.Max(Settings.MaxDevicesOf(f), before.Count) : 10;
                var now = (devices.TryGetValue(f.Uuid, out var l) ? l : new List<Device>())
                          .Where(d => !string.Equals(d.Id, d.Video, StringComparison.OrdinalIgnoreCase) && taken.Add(d.Id) && taken.Add(d.Video)).Take(Math.Min(max, 10)).ToList();
                var added = now.Where(d => !before.Any(o => o.Id == d.Id)).ToList();
                // 友達が自分のアプリから外したデバイス（この PC で外したものは除く）
                var gone = before.Where(o => !now.Any(d => d.Id == o.Id) && !S.RemovedDevices.Contains(o.Id)).ToList();
                f.Devices = now.Where(d => !S.RemovedDevices.Contains(d.Id)).ToList();
                foreach (var d in added.Where(d => !S.RemovedDevices.Contains(d.Id)))
                    Log.Write(L.F("「{0}」のデバイスが登録されました（{1}）", f.Name, Device.KindName(d.Kind)));
                foreach (var d in gone)
                    Log.Write(L.F("「{0}」が自分のデバイスの登録を外しました（{1}）", f.Name, Device.KindName(d.Kind)));
                // 一度でも登録した友達は、全部外しても招待の鍵だけでは出られないままにする（サーバーも同じ）
                if (f.Devices.Count > 0 && !f.StrictInvite) f.StrictInvite = true;
            }
            // サーバーから消えたデバイスは、もう送らなくてよい
            S.RemovedDevices = S.RemovedDevices.Where(id => devices.Values.Any(l => l.Any(d => d.Id == id))).ToList();
        }

        // サーバーの通信量係に渡す表：今月・1 人あたりの上限・友達ごとの今月の使用量・友達の一覧。
        // PC がオフの間は、サーバーがこれを元に数え続け、上限を超えた友達を止め、月が替わったら戻す
        // 友達が自分のアプリから「ゲームの動画を家から出す」を選んだもの。サーバーに置かれたお願いを、ここで実際の設定にする
        // （家から出すにはこの PC が動いている必要があるので、PC が受け取ったときだけ効く。古いお願いは使わない）
        void ApplyFriendRequests(Dictionary<string, Tuple<int, long>> requests)
        {
            foreach (var kv in requests)
            {
                var f = S.Friends.FirstOrDefault(x => x.Uuid == kv.Key);
                if (f == null) continue;
                int minutes = kv.Value.Item1;
                long age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - kv.Value.Item2;
                if (age > 15 * 60 || age < -15 * 60) { Log.Write(L.F("「{0}」からの出口の変更は古いので使いませんでした", f.Name)); continue; }
                // 家から出すのを許可していない友達（ふつうに戻すお願いは受ける）
                if (minutes > 0 && !S.HomeAllowedFor(f)) { Log.Write(L.F("「{0}」は家から出すのを許可していないので、出口の変更を使いませんでした", f.Name)); continue; }
                // 切り替えるたびにサーバーを入れ直す（ほかの友達も一瞬切れる）ので、1 人 1 時間に MaxFriendChangesPerHour 回まで
                var times = RecentChanges(f);
                if (times.Count >= MaxFriendChangesPerHour) { Log.Write(L.F("「{0}」の出口の変更が 1 時間に {1} 回を超えたので、使いませんでした", f.Name, MaxFriendChangesPerHour)); continue; }
                times.Add(DateTime.UtcNow);
                var len = minutes >= 60 ? L.F("{0} 時間", minutes / 60) : L.F("{0} 分", minutes);
                if (minutes > 0)
                {
                    // もう家から出している人は時間を変えるだけ。空きがあって、待っている人もいなければすぐ入れる。そうでなければ順番待ち
                    bool othersWaiting = S.Friends.Any(x => x != f && x.QueuedAt != null);
                    if (S.IsHome(f) || (S.HomeCount() < Settings.MaxHome && !othersWaiting))
                    {
                        S.StartHome(f, minutes);
                        Log.Write(L.F("「{0}」が自分で「ゲームの動画を家から出す」にしました（{1}）", f.Name, len));
                        S.PushPending = true;   // 次の確認（PollUsage）でサーバーに送る
                    }
                    else
                    {
                        if (f.QueuedAt == null) f.QueuedAt = DateTime.UtcNow.ToString("o");
                        f.QueueMinutes = minutes;
                        Log.Write(L.F("「{0}」が「ゲームの動画を家から出す」の順番待ちに入りました（{1}、{2} 番目。今 {3} 人が使用中）", f.Name, len, S.QueuePos(f), S.HomeCount()));
                        queueDirty = true;
                    }
                }
                else
                {
                    if (f.QueuedAt != null) { f.QueuedAt = null; f.QueueMinutes = 0; queueDirty = true; Log.Write(L.F("「{0}」が順番待ちをやめました", f.Name)); }
                    if (f.HomeUntil == null) continue;
                    f.HomeUntil = null;
                    Log.Write(L.F("「{0}」が自分で出口を VPS に戻しました", f.Name));
                    S.PushPending = true;
                }
            }
        }

        // ---------- 友達の「デバイスの数を増やして」のお願い ----------
        // 決めるのは PC の持ち主（毎回、画面で聞く）。ここではお願いを控え、画面に知らせるだけ。
        // 返事（wait / yes / no）は limits.json に載せ、サーバーが友達のアプリに見せる
        public event Action<Friend> MoreAsked;   // 別のスレッドから呼ぶ（画面の側で BeginInvoke する）
        public static readonly TimeSpan MoreNoHold = TimeSpan.FromHours(1);   // 断ってからこの間は、同じ友達のお願いを自動で断る

        static object MoreState(Friend f) => f.MoreT > 0 && (f.MoreSt == "wait" || f.MoreSt == "yes" || f.MoreSt == "no")
            ? (object)new Dictionary<string, object> { ["n"] = f.MoreN, ["st"] = f.MoreSt, ["t"] = f.MoreT }
            : new Dictionary<string, object>();

        readonly object moreGate = new object();   // 受け取る（確認のスレッド）と答える（画面のスレッド）が重ならないように

        void ApplyMoreRequests(Dictionary<string, Tuple<int, long>> more)
        {
            lock (moreGate)
            foreach (var kv in more)
            {
                var f = S.Friends.FirstOrDefault(x => x.Uuid == kv.Key);
                if (f == null) continue;
                int n = kv.Value.Item1, cur = Settings.MaxDevicesOf(f);
                long t = kv.Value.Item2;
                if (f.MoreT == t && f.MoreN == n) continue;   // もう受け取ったお願い
                bool held = DateTime.TryParse(f.MoreNoAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var no) && DateTime.UtcNow - no.ToUniversalTime() < MoreNoHold;
                bool again = f.MoreN == n && (f.MoreSt == "wait" || (f.MoreSt == "no" && held));   // 同じ台数の頼み直し
                f.MoreN = n; f.MoreT = t;
                queueDirty = true;   // 返事をサーバーの表に載せる（友達のアプリは、新しい時刻への返事を待つ）
                if (again && S.MoreAllowedFor(f) && cur > 0 && n > cur)
                    continue;   // 聞いている途中・断ったばかり：時刻だけ直し、ログも確認も増やさない
                if (!S.MoreAllowedFor(f))
                {
                    f.MoreSt = "no";
                    Log.Write(L.F("「{0}」からの、デバイス数の上限を {1} 台にする申請を拒否しました（申請を許可していないため）", f.Name, n));
                }
                else if (cur == 0 || n <= cur)
                    f.MoreSt = "yes";   // もうその数まで使える
                else if (held)
                {
                    f.MoreSt = "no";
                    Log.Write(L.F("「{0}」からの、デバイス数の上限を {1} 台にする申請を拒否しました（1 時間以内に拒否済みのため）", f.Name, n));
                }
                else
                {
                    f.MoreSt = "wait";
                    Log.Write(L.F("「{0}」から、デバイス数の上限を {1} 台から {2} 台に引き上げる申請が届きました", f.Name, cur, n));
                    MoreAsked?.Invoke(f);
                }
            }
        }

        // 画面で答えた（画面のスレッドから呼ぶ。保存とサーバーへの送信は呼ぶ側）。t は聞いたときのお願いの時刻。
        // 聞いている間に新しいお願いが来ていたら、許可はその台数まで増やし、新しいお願いはまた聞く
        // hold：断ったあと 1 時間、新しいお願いを自動で断る（許可を外して断るときは false）
        public void AnswerMore(Friend f, int n, long t, bool yes, bool hold = true)
        {
            lock (moreGate) AnswerMoreCore(f, n, t, yes, hold);
        }

        void AnswerMoreCore(Friend f, int n, long t, bool yes, bool hold)
        {
            if (!S.Friends.Contains(f)) return;
            bool same = f.MoreT == t && f.MoreSt == "wait";
            int cur = Settings.MaxDevicesOf(f);
            if (yes)
            {
                if (cur > 0 && n > cur && n <= Settings.MaxMoreDevices)
                {
                    f.MaxDevices = n == Settings.DefaultMaxDevices ? (int?)null : n;
                    Log.Write(L.F("「{0}」からの申請を承認し、デバイス数の上限を {1} 台に設定しました", f.Name, n));
                }
                if (same || (f.MoreSt == "wait" && f.MoreN <= Settings.MaxDevicesOf(f))) f.MoreSt = "yes";
            }
            else if (f.MoreSt == "wait" && f.MoreN <= n)
            {
                // 聞いている間に同じ台数以下で頼み直されていても断る（時刻で比べると、頼み直しが続く限り「いいえ」が効かないため）。
                // もっと多い台数の頼みは、まだ見せていないので断らず、また聞く
                f.MoreSt = "no";
                if (hold) f.MoreNoAt = DateTime.UtcNow.ToString("o");
                Log.Write(L.F("「{0}」からの、デバイス数の上限を {1} 台にする申請を拒否しました", f.Name, f.MoreN));
            }
        }

        bool queueDirty;   // 順番待ちだけが変わった（サーバーの表を書き直せばよく、Xray の入れ直しはいらない）
        const int MaxFriendChangesPerHour = 6;
        readonly Dictionary<string, List<DateTime>> recentChanges = new Dictionary<string, List<DateTime>>();   // 友達ごとの、最近の出口の変更の時刻

        // この 1 時間の変更の時刻（古いものは捨てる）
        List<DateTime> RecentChanges(Friend f)
        {
            if (!recentChanges.TryGetValue(f.Uuid, out var times)) recentChanges[f.Uuid] = times = new List<DateTime>();
            times.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromHours(1));
            return times;
        }

        // 順番待ちを進める：空いたら先頭の人を入れる。待っている人がいれば、終わるのが早い人から順に、
        // 待ち始めて QueueCutMinutes 分までに終わるよう短くする。変えたら true（サーバーに送る必要がある）
        bool BalanceHomeQueue()
        {
            bool changed = false;
            var now = DateTime.UtcNow;
            foreach (var q in S.HomeQueue())
            {
                if (S.HomeCount() >= Settings.MaxHome) break;
                int m = q.QueueMinutes > 0 ? q.QueueMinutes : 30;
                S.StartHome(q, m);
                Log.Write(L.F("順番が来たので「{0}」の「ゲームの動画を家から出す」を始めました（{1}）", q.Name, m >= 60 ? L.F("{0} 時間", m / 60) : L.F("{0} 分", m)));
                changed = true;
            }
            // 待っている人ひとりにつき、使っている人をひとり割り当てる（できるだけ平等に）：
            //  ・期限までに自然に終わる人がいれば、だれも短くしない
            //  ・いなければ、一番長く使っている人（一番早く始めた人）を短くする。入ったばかりの人は後回し
            var free = S.Friends.Where(f => S.IsHome(f)).ToList();
            foreach (var q in S.HomeQueue())
            {
                if (free.Count == 0) break;
                var deadline = Settings.QueuedUtc(q).Value.AddMinutes(Settings.QueueCutMinutes);
                if (deadline < now.AddMinutes(1)) deadline = now.AddMinutes(1);   // PC が止まっていて過ぎていたときは、すぐ（1 分後）
                var ends = free.Where(f => Settings.HomeUntilUtc(f).Value <= deadline).OrderBy(f => Settings.HomeUntilUtc(f).Value).FirstOrDefault();
                if (ends != null) { free.Remove(ends); continue; }
                var longest = free.OrderBy(f => Settings.HomeSinceUtc(f)).First();
                free.Remove(longest);
                longest.HomeUntil = deadline.ToString("o");
                Log.Write(L.F("「{0}」が待っているので、一番長く使っている「{1}」の「ゲームの動画を家から出す」を {2} までにしました", q.Name, longest.Name, deadline.ToLocalTime().ToString("HH:mm")));
                changed = true;
            }
            return changed;
        }

        public string LimitsJson() => Json.Write(new Dictionary<string, object>
        {
            ["seen"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),   // この PC が動いているか（友達のアプリに見せる）
            ["region"] = Settings.LegacyRegion(S.RegionCode),   // 前の版の友達のアプリ用（auto / cn / other）
            ["place"] = S.RegionCode,   // 友達がいる国（auto / none / 国のコード。友達のアプリが、その国のサイトなどを直接つなぐのに使う）
            ["waiting"] = S.HomeQueue().Count,   // 順番待ちの人数（家から出している友達のアプリに「待っている人がいる」と見せる）
            ["home_sites"] = S.HomeSiteList.ToList(),   // 友達のアプリが「どのアプリのどのサイトを動画用の ID で送るか」に使う
            ["home_apps"] = S.HomeAppList.ToList(),
            ["month"] = S.UsageMonth ?? Settings.ThisMonth,
            ["cap"] = S.AutoCapBytes(),
            ["caps"] = S.Friends.ToDictionary(f => f.Uuid, f => (object)S.CapBytes(f)),   // 友達ごとの上限（手で決めた人も、自動の人も）
            ["used"] = S.Friends.ToDictionary(f => f.Uuid, f => (object)f.UsedBytes),
            ["clients"] = S.Friends.Select(f => (object)new Dictionary<string, object>
            {
                ["id"] = f.Uuid, ["video"] = f.VideoUuid,
                ["home"] = S.IsHome(f) ? Settings.HomeUntilUtc(f).Value.ToString("yyyy-MM-ddTHH:mm:ssZ") : "",   // 友達のアプリに残り時間を見せる
                ["queue"] = S.QueuePos(f),   // 順番待ちの何番目か（0 = 待っていない）
                // 友達のアプリに「あと何回切り替えられるか」「使い切ったらいつまた使えるか」を見せる（連打しないように）
                ["changes_left"] = Math.Max(0, MaxFriendChangesPerHour - RecentChanges(f).Count),
                ["changes_reset"] = RecentChanges(f).Count >= MaxFriendChangesPerHour ? RecentChanges(f).Min().AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ") : "",
                ["max"] = Settings.MaxDevicesOf(f),   // 1 つのリンクで使えるデバイスの数（0 は制限なし）
                ["region"] = Settings.LegacyRegion(S.RegionOf(f)),   // 前の版の友達のアプリ用
                ["place"] = S.RegionOf(f),            // この友達がいる国（人ごとの設定が無ければ全体の設定）
                ["home_ok"] = S.HomeAllowedFor(f),    // 友達が自分で「家から出す」を頼めるか（友達のアプリはボタンを出さない）
                ["more_ok"] = S.CanAskMore(f),        // 友達がデバイスの数を増やすよう頼めるか（友達のアプリはボタンを出さない）
                ["more"] = MoreState(f),              // そのお願いへの返事（無ければ空）
                ["strict"] = f.StrictInvite,          // はじめから招待の鍵では出られない友達（false は、デバイスを登録してから）
                // 登録したデバイスの控え（新しいサーバーは、ここから始める）
                ["devices"] = Settings.DevicesOf(f).Select(d => (object)new Dictionary<string, object>
                {
                    ["id"] = d.Id, ["video"] = d.Video, ["key"] = d.Key, ["kind"] = d.Kind, ["added"] = d.Added ?? "", ["seen"] = d.Seen ?? "",
                    // 新しいサーバーに移っても、国の判定と今月の通信量を引き継ぐ
                    ["r"] = d.Region ?? "", ["rw"] = d.RegionWhy ?? "", ["rt"] = d.RegionAt ?? "", ["used"] = d.UsedBytes, ["um"] = d.UsedMonth ?? "",
                }).ToList(),
            }).ToList(),
            ["remove_devices"] = S.RemovedDevices.ToList(),   // この PC で外したデバイス（サーバーが消したと確かめるまで送り続ける）
        });

        // Cloudflare WARP に登録する（初回だけ。失敗したら 1 時間おいてやり直す）。登録できたらサーバーの設定を入れ直す
        void EnsureWarp(string ip)
        {
            if (S.HasWarp && !string.IsNullOrEmpty(S.WarpAddress6)) return;
            // 前の版の登録（IPv4 だけ）なら、IPv6 も入った登録に作り直す（失敗したら前の登録のまま使い続ける）
            bool upgrade = S.HasWarp;
            var mark = upgrade ? S.WarpV6LastTry : S.WarpLastTry;
            if (DateTime.TryParse(mark, null, System.Globalization.DateTimeStyles.RoundtripKind, out var last) && DateTime.UtcNow - last.ToUniversalTime() < TimeSpan.FromHours(1)) return;
            if (upgrade) S.WarpV6LastTry = DateTime.UtcNow.ToString("o"); else S.WarpLastTry = DateTime.UtcNow.ToString("o");
            S.Save();
            try
            {
                var kp = XrayBin.GenerateWg();
                var o = Ssh.RegisterWarp(ip, kp.Item2);
                var peer = o.TryGetValue("peer", out var p) ? p as string : null;
                var endpoint = o.TryGetValue("endpoint", out var e) ? e as string : null;
                var v4 = o.TryGetValue("v4", out var a) ? a as string : null;
                var cid = o.TryGetValue("client_id", out var c) ? c as string : null;
                var v6 = o.TryGetValue("v6", out var a6) ? a6 as string : null;
                if (v6 != null && !(System.Net.IPAddress.TryParse(v6, out var ip6) && ip6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)) v6 = null;
                if (!XrayBin.IsWgKey(peer)) throw new Exception(L.T("相手の鍵の形が正しくありません"));
                if (endpoint == null || !Regex.IsMatch(endpoint, @"^[A-Za-z0-9.-]{1,253}:\d{1,5}$")) throw new Exception(L.T("接続先の形が正しくありません"));
                if (!Ssh.ValidIp(v4)) throw new Exception(L.T("アドレスの形が正しくありません"));
                var reserved = Convert.FromBase64String(cid ?? "");
                if (reserved.Length != 3) throw new Exception(L.T("利用者の番号の形が正しくありません"));
                S.WarpPrivateKey = kp.Item1;
                S.WarpPeerPublicKey = peer;
                S.WarpEndpoint = endpoint;
                S.WarpAddress = v4;
                S.WarpAddress6 = v6;
                S.WarpReserved = reserved.Select(b => (int)b).ToList();
                S.PushPending = true;
                S.Save();
                Log.Write(L.T("Cloudflare WARP に登録しました（YouTube の通信をここから出します）"));
            }
            catch (Exception ex) { Log.Write(L.T("WARP の登録に失敗: ") + ex.Message); }
        }

        // サーバーにお知らせ係を入れ、友達用アプリの最新版を置く（どちらも、必要なときだけ。失敗したら次の読み取りでやり直す）
        void EnsureInfo(string ip)
        {
            var srv = S.Current;
            if (srv == null || srv.Ip != ip) return;
            try
            {
                if (srv.InfoVersion < CloudInit.InfoVersion)
                {
                    Ssh.InstallInfo(ip);
                    Ssh.PlaceCnList(ip, GeoCn.List());   // 送り元の IP が中国かを決めるための、中国の IP の範囲
                    srv.InfoVersion = CloudInit.InfoVersion;
                    srv.ClientSha = null;   // 入れ直したら、友達用アプリも置き直す
                    srv.AndroidSha = null;
                    S.PushPending = true;   // Xray の設定（info.riftgate をお知らせ係へ回す決まり）も入れ直す
                    S.Save();
                    Log.Write(L.T("サーバーにお知らせ係（使用量・アップデート配布）を入れました"));
                }
                EnsureWarp(ip);
                if (S.EnsureUpdateKey())
                {
                    srv.ClientSha = null;   // 新しい鍵で署名し直す
                    srv.AndroidSha = null;
                    S.Save();
                    Log.Write(L.T("利用者用アプリの更新に使う署名の鍵を作りました（利用者のリンクに入ります）"));
                }
                var sha = ClientPackage.Sha;
                // 署名した鍵が変わったら置き直す（記録は「SHA-256 + 公開鍵」で持つ）
                var mark = sha == null ? null : sha + ":" + S.UpdatePublicKey;
                if (mark != null && srv.ClientSha != mark)
                {
                    var bytes = ClientPackage.Bytes();
                    var sig = UpdateSign.Sign(S, ClientPackage.Version, sha, bytes.Length);
                    Log.Write(L.F("利用者用アプリ（{0}）をサーバーにアップロードしています…", ClientPackage.Version));
                    Ssh.UploadClient(ip, bytes, sha, ClientPackage.Version, sig);
                    srv.ClientSha = mark;
                    S.Save();
                    Log.Write(L.F("利用者用アプリ（{0}）をサーバーにアップロードしました", ClientPackage.Version));
                }
                var asha = AndroidPackage.Sha;
                var amark = asha == null ? null : asha + ":" + S.UpdatePublicKey;
                if (amark != null && srv.AndroidSha != amark)
                {
                    var bytes = AndroidPackage.Bytes();
                    var sig = UpdateSign.SignAndroid(S, AndroidPackage.Code, AndroidPackage.Name, asha, bytes.Length);
                    Log.Write(L.F("Android の利用者用アプリ（{0}）をサーバーにアップロードしています…", AndroidPackage.Name));
                    Ssh.UploadAndroid(ip, bytes, asha, AndroidPackage.Code, AndroidPackage.Name, sig);
                    srv.AndroidSha = amark;
                    S.Save();
                    Log.Write(L.F("Android の利用者用アプリ（{0}）をサーバーにアップロードしました", AndroidPackage.Name));
                }
            }
            catch (Exception ex) { Log.Write(L.T("お知らせ係の準備に失敗: ") + ex.Message); }
        }

        void TryPollCore(string ip)
        {
            try
            {
                RollMonth();
                var today = DateTime.Now.ToString("yyyy-MM-dd");
                if (S.UsageDay != today)
                {
                    S.UsageDay = today;
                    foreach (var f in S.Friends) f.TodayBytes = 0;
                }
                var usage = Ssh.QueryUsage(ip, S.ToServerBackup(), LimitsJson(), out var requests, out var more, out var devices);
                if (devices != null && S.Current?.Ip == ip) SyncDevices(devices);   // 引っ越し中の古いサーバーの一覧では書き換えない
                // 前回読んだときからの秒数（今の速さを出すため。間があきすぎたら出さない）
                var now = DateTime.UtcNow;
                double secs = (now - lastRead).TotalSeconds;
                lastRead = now;
                foreach (var f in S.Friends)
                {
                    long got = usage.TryGetValue(f.Uuid, out var gb) ? gb : 0;
                    if ((now - lastLiveAt).TotalSeconds > 10)   // 2 秒ごとの数字を受け取っている間は、そちらを使う
                    {
                        f.Rate = secs >= 10 && secs <= 600 ? (long)(got / secs) : 0;
                        f.RateAt = secs >= 10 && secs <= 600 ? now : DateTime.MinValue;
                    }
                    if (!usage.TryGetValue(f.Uuid, out var b)) continue;
                    f.UsedBytes += b;
                    f.TodayBytes += b;
                    if (b >= ActiveThresholdBytes) f.LastActive = DateTime.Now.ToString("o");
                }
                ApplyFriendRequests(requests);
                if (S.Current?.Ip == ip) ApplyMoreRequests(more);
                S.Save();
                EnsureInfo(ip);
            }
            catch (Exception ex)
            {
                Log.Write(L.T("通信量の読み取りに失敗: ") + ex.Message);
                // 家の IP が変わって SSH が閉じられているかもしれないので、ファイアウォールを直す
                if (S.HasApiKey && S.Current != null && !S.Current.Manual && (ex.Message.Contains("timed out") || ex.Message.Contains("タイムアウト") || ex.Message.Contains(L.T("タイムアウト"))))
                    try { EnsureFirewall(new Vultr(S.ApiKey)); } catch (Exception fe) { Log.Write(L.T("ファイアウォールの更新に失敗: ") + fe.Message); }
            }
        }

        // 定期的に呼ぶ：通信量を読み、上限を超えた友達を外す／月が替わったら戻す／失敗した反映をやり直す
        public void PollUsage()
        {
            lock (sshGate)
            {
                RollMonth();
                if (S.Current == null) return;
                var seen = Ssh.ClientIp(S.Current.Ip);
                AddHomeIp(seen);
                TryPollCore(S.Current.Ip);
                FinishPoll();
            }
        }

        // 友達の「出口を変えて」のお願いだけを、20 秒ごとに見に行く（通信量の読み取りは 2 分ごとのまま）。
        // お願いがあったときだけ、2 分ごとの確認と同じ後始末（順番待ち・サーバーへの送信）をする。変えたら true
        public bool CheckRequests()
        {
            lock (sshGate)
            {
                if (S.Current == null) return false;
                var reqs = Ssh.QueryRequests(S.Current.Ip, out var more);
                if (reqs.Count == 0 && more.Count == 0) return false;
                ApplyFriendRequests(reqs);
                ApplyMoreRequests(more);
                S.Save();
                FinishPoll();
                return true;
            }
        }

        // 2 分ごとの確認と、お願いを受け取ったあとの共通の後始末（sshGate の中で呼ぶ）
        void FinishPoll()
        {
            {
                // 期限が過ぎた「家から出す」を片付ける（VPS 側でも戻しているが、こちらの表示と表も合わせる）
                // サーバー用の設定の作り方が変わったとき（アプリの更新）も入れ直す
                bool changed = S.PushPending || S.ServerConfigVersion != XrayConfig.ServerConfigVersion;
                foreach (var f in S.Friends.Where(f => f.HomeUntil != null && !S.IsHome(f)))
                {
                    f.HomeUntil = null; changed = true;
                    Log.Write(L.F("「{0}」の出口を VPS に戻しました（時間切れ）", f.Name));
                }
                if (BalanceHomeQueue()) changed = true;
                // 順番待ちだけが変わったときは、サーバーの表（友達のアプリに見せる順番）だけを書き直す
                if (queueDirty && !changed) { queueDirty = false; S.Save(); TryPollCore(S.Current.Ip); }
                queueDirty = false;
                if (!OverList().SequenceEqual(S.ExcludedOnServer.OrderBy(u => u)))
                {
                    foreach (var f in S.Friends.Where(f => S.IsOver(f) && !S.ExcludedOnServer.Contains(f.Uuid)))
                        Log.Write(L.F("「{0}」が今月の上限に達したので止めます", f.Name));
                    changed = true;
                }
                if (changed) { S.Save(); PushCore(); }
                else UpdateHome();
            }
        }

        // ---------- 設定ファイルが壊れたときの復元 ----------

        static bool IsGuid(string s) => Guid.TryParse(s, out var g) && g.ToString() == s;

        // VPS から読んだ控えは、形を厳しく確かめてから使う（VPS が乗っ取られていても、おかしな値を持ち込まない）
        static Settings Validate(Settings b)
        {
            if (b == null) throw new Exception(L.T("控えが空です"));
            if (!XrayBin.IsKey(b.RealityPrivateKey)) throw new Exception(L.T("鍵の形が正しくありません"));
            if (b.RealityPublicKey != null && !XrayBin.IsKey(b.RealityPublicKey)) throw new Exception(L.T("鍵の形が正しくありません"));
            if (b.ShortId == null || !Regex.IsMatch(b.ShortId, "^[0-9a-f]{2,16}$")) throw new Exception(L.T("ID の形が正しくありません"));
            if (b.Sni == null || !Regex.IsMatch(b.Sni, @"^[a-z0-9]([a-z0-9.-]{0,251}[a-z0-9])?$")) throw new Exception(L.T("偽装先の形が正しくありません"));
            var friends = new List<Friend>();
            foreach (var f in b.Friends ?? new List<Friend>())
            {
                if (f == null || !IsGuid(f.Uuid) || friends.Any(x => x.Uuid == f.Uuid)) continue;
                var name = (f.Name ?? "").Trim();
                if (name.Length == 0) name = L.T("利用者") + (friends.Count + 1);
                if (name.Length > 30) name = name.Substring(0, 30);
                friends.Add(new Friend
                {
                    Name = name, Uuid = f.Uuid,
                    UsedBytes = Math.Max(0, Math.Min(f.UsedBytes, 100_000_000_000_000L)),
                    TodayBytes = Math.Max(0, Math.Min(f.TodayBytes, 100_000_000_000_000L)),
                    CapGb = f.CapGb is int c && c >= 1 && c <= Settings.MaxCapGb ? c : (int?)null,
                    VideoUuid = IsGuid(f.VideoUuid) && f.VideoUuid != f.Uuid ? f.VideoUuid : Guid.NewGuid().ToString(),
                    MaxDevices = f.MaxDevices is int md && md >= 0 && md <= 10 ? md : (int?)null,
                    Devices = (f.Devices ?? new List<Device>()).Where(Device.IsValid).Take(10).ToList(),
                    StrictInvite = f.StrictInvite,
                    HomeAllowed = f.HomeAllowed,
                    MoreAllowed = f.MoreAllowed,
                    Region = Settings.ValidRegion(f.Region) ? Settings.NormRegion(f.Region) : null,
                });
            }
            if (friends.Count > 200) friends = friends.Take(200).ToList();
            b.Friends = friends;
            if (b.PlanBandwidthGb < 100 || b.PlanBandwidthGb > 100_000) b.PlanBandwidthGb = 1024;
            if (b.DefaultCapGb is int d && (d < 1 || d > Settings.MaxCapGb)) b.DefaultCapGb = null;
            b.FriendRegion = Settings.ValidRegion(b.FriendRegion) && Settings.NormRegion(b.FriendRegion) != "auto" ? Settings.NormRegion(b.FriendRegion) : null;
            return b;
        }

        // 設定ファイルが壊れたとき：Vultr でサーバーを探し、VPS に置いた控え（または VPS の設定）から戻す。
        // 今月の使用量は、控えの数字に「Vultr の合計 − 控えの合計」を人数で割って足す（控えが無ければ合計 ÷ 人数）
        public string Recover(Action<string> progress)
        {
            var v = new Vultr(S.ApiKey);
            progress(L.T("Vultr でサーバーを探しています…"));
            v.CheckKey();
            var found = v.ListInstances().Where(i => i.Status == "active" && Ssh.ValidIp(i.Ip) && i.Ip != "0.0.0.0")
                         .OrderByDescending(i => i.Created).ToList();
            if (found.Count == 0)
            {
                S.RecoveryPending = false; S.Save();
                throw new Exception(L.T("Vultr に Riftgate のサーバーが見つかりませんでした。\n「サーバーを作る」で作り直してください（利用者には新しい QR コードを送る必要があります）。"));
            }
            if (!System.IO.File.Exists(Ssh.KeyFile))
            {
                S.RecoveryPending = false; S.Save();
                throw new Exception(L.T("サーバーに入るための鍵（ssh フォルダ）も消えているため、復元できません。\n") +
                                    L.T("Vultr の画面で古いサーバーを消してから、「サーバーを作る」で作り直してください（利用者には新しい QR コードを送る必要があります）。"));
            }
            var inst = found[0];
            if (!string.IsNullOrEmpty(inst.FirewallGroupId)) S.FirewallGroupId = inst.FirewallGroupId;
            if (found.Count > 1) Log.Write(L.F("Riftgate のサーバーが {0} 台ありました。一番新しいもの（{1}）から戻します", found.Count, inst.Ip));

            // 家の IP が変わっていたら SSH が閉じられているので、先にファイアウォールを直す（サーバーに付いているものを更新する）
            S.Current = new Server { InstanceId = inst.Id, Ip = inst.Ip };
            try { EnsureFirewall(v); } catch (Exception ex) { Log.Write(L.T("ファイアウォールの更新に失敗: ") + ex.Message); }
            S.Current = null;

            var target = new Server { InstanceId = inst.Id, Ip = inst.Ip, CreatedAt = FormatCreated(inst.Created) };
            return RestoreFrom(target, v, progress) +
                   (found.Count > 1 ? L.F("\n\n※ Vultr にこのアプリのサーバーが {0} 台ありました。一番新しいものを使います。古いものは料金がかかり続けるので、Vultr の画面で確認して消してください。", found.Count) : "");
        }

        // 自分で用意したサーバーから戻す（IP とユーザー名を入れてもらう）
        public string RecoverManual(string ip, string user, Action<string> progress)
        {
            if (!Ssh.ValidIp(ip)) throw new Exception(L.T("IP の形が正しくありません（例：123.45.67.89）。"));
            if (!Ssh.ValidUser(user)) throw new Exception(L.T("ユーザー名の形が正しくありません（例：ubuntu）。"));
            if (!System.IO.File.Exists(Ssh.KeyFile))
                throw new Exception(L.T("サーバーに入るための鍵（ssh フォルダ）も消えているため、復元できません。"));
            var key = Ssh.PinnedKey(ip);
            if (key == null)
                throw new Exception(L.T("このサーバーの鍵の記録（ssh フォルダの known_hosts）が見つからないため、なりすましでないことを確かめられません。復元できません。"));
            var target = new Server { Ip = ip, SshUser = user, Manual = true, HostKey = key, CreatedAt = "", RegionName = "自分で用意したサーバー" };
            return RestoreFrom(target, null, progress);
        }

        // 復元の本体。v が null なら（自分で用意したサーバー）、Vultr の通信量は使わない
        string RestoreFrom(Server target, Vultr v, Action<string> progress)
        {
            pendingServer = target;
            try { return RestoreCore(target, v, progress); }
            finally { pendingServer = null; }
        }

        string RestoreCore(Server inst, Vultr v, Action<string> progress)
        {
            progress(L.T("サーバーから設定を読んでいます…"));
            Settings b = null;
            var rb = Ssh.Exec(inst.Ip, "cat " + Ssh.BackupPath, null, 30);
            if (rb.Item1 == 0)
            {
                try { b = Validate(Json.Read<Settings>(rb.Item2.Substring(Math.Max(0, rb.Item2.IndexOf('{'))))); }
                catch (Exception ex) { Log.Write(L.T("サーバーの控えが使えません: ") + ex.Message); b = null; }
            }
            if (b == null) b = Validate(FromServerConfig(inst.Ip));

            var hostKey = Ssh.PinnedKey(inst.Ip); // VPS の控えの鍵は信用しない
            S.RealityPrivateKey = b.RealityPrivateKey;
            S.RealityPublicKey = XrayBin.PublicKeyFrom(b.RealityPrivateKey); // 控えの値は使わず、秘密鍵から計算し直す
            S.ShortId = b.ShortId;
            S.Sni = b.Sni;
            // トンネル用とテスト用の ID は作り直す（控えから持ち込まない）
            S.BridgeUuid = Guid.NewGuid().ToString();
            S.SelfTestUuid = Guid.NewGuid().ToString();
            S.SelfTestHomeUuid = Guid.NewGuid().ToString();
            S.PlanBandwidthGb = b.PlanBandwidthGb;
            // 友達全員の決まり（Validate で形を確かめたもの。家から出すサイトとアプリは、形がおかしければ最初の決まり）
            S.FriendRegion = b.FriendRegion;
            S.DefaultCapGb = b.DefaultCapGb;
            S.HomeForbidden = b.HomeForbidden;
            S.MoreAllowedAll = b.MoreAllowedAll;
            S.HomeSites = b.HomeSites != null && b.HomeSites.Count > 0 && b.HomeSites.Count <= Settings.MaxHomeSites && b.HomeSites.All(Settings.ValidSite) ? b.HomeSites : null;
            S.HomeApps = b.HomeApps != null && b.HomeApps.Count > 0 && b.HomeApps.Count <= Settings.MaxHomeApps && b.HomeApps.All(Settings.ValidApp) ? b.HomeApps : null;
            S.Friends = b.Friends;
            foreach (var f in S.Friends) f.HomeUntil = null; // 出口はすべて VPS に戻す
            S.ExcludedOnServer = new List<string>();
            S.UsageDay = b.UsageDay;
            S.UsageEstimated = b.UsageEstimated;
            inst.HostKey = hostKey;
            S.Current = inst;
            if (b.UsageMonth != Settings.ThisMonth)
            {
                foreach (var f in S.Friends) { f.UsedBytes = 0; f.TodayBytes = 0; }
                S.UsageEstimated = false;
            }
            S.UsageMonth = Settings.ThisMonth;

            // Vultr の合計で、控えより後に増えた分を人数で割って足す
            string note;
            try
            {
                if (v == null) throw new Exception(L.T("自分で用意したサーバーなので、会社の通信量は読みません"));
                progress(L.T("Vultr から今月の通信量を読んでいます…"));
                long total = v.MonthTotalBytes(inst.InstanceId);
                long known = S.Friends.Sum(f => f.UsedBytes);
                if (S.Friends.Count > 0 && total > known)
                {
                    long each = (total - known) / S.Friends.Count;
                    foreach (var f in S.Friends) f.UsedBytes += each;
                    S.UsageEstimated = true;
                    note = L.F("今月の使用量：Vultr の合計 {0} GB のうち、記録のない {1} GB を {2} 人の利用者に均等に加算しました。", (total / 1e9).ToString("0.0"), ((total - known) / 1e9).ToString("0.0"), S.Friends.Count);
                }
                else note = L.T("今月の使用量：記録どおりに戻しました。");
            }
            catch (Exception ex)
            {
                Log.Write(L.T("Vultr の通信量が読めませんでした: ") + ex.Message);
                note = v == null ? L.T("今月の使用量：サーバーの控えの数字のままです。") : L.T("今月の使用量：Vultr から読めなかったので、サーバーの控えの数字のままです。");
            }

            // 署名の鍵（壊れたファイルから拾えなかったとき）は新しくなるので、友達の古いリンクの公開鍵と合わなくなる
            bool keyLost = S.Friends.Count > 0 && !string.IsNullOrEmpty(b.UpdatePublicKey) &&
                           (b.UpdatePublicKey != S.UpdatePublicKey || Secret.Unprotect(S.UpdateKeyProtected) == null);
            S.RecoveryPending = false;
            S.Save();
            progress(L.T("サーバーの設定を新しい ID で書き直しています…"));
            lock (sshGate) PushCore();
            progress(L.T("つながるか確かめています…"));
            bool ok = SelfTest(S.Current.Ip, 4);
            Log.Write(L.F("復元しました: サーバー {0}、利用者 {1} 人。", inst.Ip, S.Friends.Count) + note);
            return L.F("復元しました。\n\nサーバー：{0}\n利用者：{1} 人（リンクはそのまま使えます）\n", inst.Ip, S.Friends.Count) + note +
                   (S.Friends.Count > 0 && S.Friends.All(f => f.Name.StartsWith(L.T("利用者"))) ? L.T("\n利用者の名前を復元できなかったため、「利用者1」などの仮の名前を付けました。") : "") +
                   L.T("\n\n利用者一覧に心当たりのない登録がないか確認してください。") +
                   (keyLost ? L.T("\n\n※ 更新の署名の鍵は戻せませんでした（この鍵はサーバーの控えに入れていません）。利用者のアプリの自動更新と、サーバーを替えたときの自動の切り替えは、利用者に新しいリンク（QR コード）を送り直すまで働きません。") : "") +
                   (ok ? "" : L.T("\n\n※ 接続テストには失敗しました。「接続テスト」でもう一度試してください。"));
        }

        // 控えが無いとき：VPS の Xray の設定から鍵と友達の ID を戻す（名前は戻らない）
        Settings FromServerConfig(string ip)
        {
            var r = Ssh.Exec(ip, "cat " + CloudInit.Dir + "/config.json", null, 30);
            if (r.Item1 != 0) throw new Exception(L.T("サーバーの設定が読めませんでした: ") + r.Item2);
            var o = Json.Obj(r.Item2.Substring(r.Item2.IndexOf('{')));
            var inb = (Dictionary<string, object>)((System.Collections.ArrayList)o["inbounds"])[0];
            var rs = (Dictionary<string, object>)((Dictionary<string, object>)inb["streamSettings"])["realitySettings"];
            var b = new Settings
            {
                RealityPrivateKey = rs["privateKey"] as string,
                ShortId = ((System.Collections.ArrayList)rs["shortIds"])[0] as string,
                Sni = ((System.Collections.ArrayList)rs["serverNames"])[0] as string,
            };
            int n = 0;
            foreach (Dictionary<string, object> c in (System.Collections.ArrayList)((Dictionary<string, object>)inb["settings"])["clients"])
            {
                var email = c.ContainsKey("email") ? c["email"] as string : "";
                if (c.ContainsKey("reverse") || email == "selftest" || email == "selftest-home") continue;
                b.Friends.Add(new Friend { Name = L.T("利用者") + (++n), Uuid = c["id"] as string });
            }
            Log.Write(L.T("サーバーに控えが無かったので、Xray の設定から戻しました（利用者の名前は戻せません。上限で止めていた利用者も戻せません）"));
            return b;
        }

        static string FormatCreated(string iso) =>
            DateTime.TryParse(iso, out var t) ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";

        // 友達の出口を変える。minutes = 0 なら VPS に戻す
        public bool SetHomeExit(Friend f, int minutes, Action<string> progress)
        {
            lock (sshGate)
            {
                if (S.Current == null) return true;
                TryPollCore(S.Current.Ip);
                if (!HomeIpKnown) AddHomeIp(Ssh.ClientIp(S.Current.Ip));
                if (minutes > 0) S.StartHome(f, minutes);   // あなたが選んだときは順番待ちから外す（人数の上限も超えてよい）
                else { f.HomeUntil = null; f.QueuedAt = null; f.QueueMinutes = 0; }
                S.Save();
                progress(L.T("サーバーの設定を書き換えています…"));
                PushCore();
            }
            if (minutes <= 0) return true;
            progress(L.T("家から出られるか確かめています…"));
            Thread.Sleep(2000);
            return SelfTest(S.Current.Ip, 3, viaHome: true);
        }

        public void Dispose() { Live(false); home.Dispose(); }
    }
}
