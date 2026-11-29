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
                            var req = (HttpWebRequest)WebRequest.Create("https://www.gstatic.com/generate_204");
                            req.Proxy = new WebProxy("127.0.0.1", port) { Credentials = new NetworkCredential(user, pass) };
                            req.Timeout = 15000;
                            req.ReadWriteTimeout = 15000;
                            using (var res = (HttpWebResponse)req.GetResponse())
                                if ((int)res.StatusCode == 204) return true;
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

        public const int HandOffSeconds = 90;   // 友達のアプリは 1 分ごとにお知らせ係に聞くので、それより少し長く待つ

        // 今つないでいる友達のアプリを、新しいサーバーへ移す。古いサーバーに「新しいリンク + この PC の署名」を置いて、
        // 少し待ってから消す（Vultr は 1 時間単位の料金なので、待っても料金は増えない）。つないでいない友達には、リンクを送り直す
        void HandOff(Server old, Server fresh, Action<string> progress, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(S.UpdatePublicKey) || S.Friends.Count == 0 || string.IsNullOrEmpty(old.Ip)) return;
            try
            {
                progress(L.T("友達のアプリに、新しいサーバーを知らせています…"));
                if (old.InfoVersion < CloudInit.InfoVersion) { Ssh.InstallInfo(old.Ip); old.InfoVersion = CloudInit.InfoVersion; S.Save(); }
                var map = new Dictionary<string, object>();
                foreach (var f in S.Friends)
                {
                    var link = XrayConfig.ShareLink(S, f, fresh.Ip);
                    map[f.Uuid] = new Dictionary<string, object> { ["link"] = link, ["sig"] = UpdateSign.SignMove(S, f.Uuid, link) };
                }
                Ssh.PlaceMove(old.Ip, Json.Write(map));
                Log.Write(L.T("古いサーバーに、友達のアプリ用の新しいリンクを置きました"));
                progress(L.F("友達のアプリが新しいサーバーに移るのを待っています（{0} 秒）…", HandOffSeconds));
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(HandOffSeconds));
                TryPoll(old.Ip);   // 待っている間に古いサーバーで使った分も数える
            }
            catch (Exception ex) { Log.Write(L.T("友達のアプリに新しいサーバーを知らせられませんでした: ") + ex.Message); }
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
            ["waiting"] = S.HomeQueue().Count,
            ["home_sites"] = S.HomeSiteList.ToList(),   // 友達のアプリが「どのアプリのどのサイトを動画用の ID で送るか」に使う
            ["home_apps"] = S.HomeAppList.ToList(),   // 順番待ちの人数（家から出している友達のアプリに「待っている人がいる」と見せる）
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
            }).ToList(),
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
                    srv.InfoVersion = CloudInit.InfoVersion;
                    srv.ClientSha = null;   // 入れ直したら、友達用アプリも置き直す
                    S.PushPending = true;   // Xray の設定（info.riftgate をお知らせ係へ回す決まり）も入れ直す
                    S.Save();
                    Log.Write(L.T("サーバーにお知らせ係（使用量・アップデート配布）を入れました"));
                }
                EnsureWarp(ip);
                if (S.EnsureUpdateKey())
                {
                    srv.ClientSha = null;   // 新しい鍵で署名し直す
                    S.Save();
                    Log.Write(L.T("友達用アプリの更新に使う署名の鍵を作りました（友達のリンクに入ります）"));
                }
                var sha = ClientPackage.Sha;
                // 署名した鍵が変わったら置き直す（記録は「SHA-256 + 公開鍵」で持つ）
                var mark = sha == null ? null : sha + ":" + S.UpdatePublicKey;
                if (mark != null && srv.ClientSha != mark)
                {
                    var bytes = ClientPackage.Bytes();
                    var sig = UpdateSign.Sign(S, ClientPackage.Version, sha, bytes.Length);
                    Log.Write(L.F("友達用アプリ（{0}）をサーバーに置いています…", ClientPackage.Version));
                    Ssh.UploadClient(ip, bytes, sha, ClientPackage.Version, sig);
                    srv.ClientSha = mark;
                    S.Save();
                    Log.Write(L.F("友達用アプリ（{0}）をサーバーに置きました", ClientPackage.Version));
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
                var usage = Ssh.QueryUsage(ip, S.ToServerBackup(), LimitsJson(), out var requests);
                foreach (var f in S.Friends)
                {
                    if (!usage.TryGetValue(f.Uuid, out var b)) continue;
                    f.UsedBytes += b;
                    f.TodayBytes += b;
                    if (b >= ActiveThresholdBytes) f.LastActive = DateTime.Now.ToString("o");
                }
                ApplyFriendRequests(requests);
                S.Save();
                EnsureInfo(ip);
            }
            catch (Exception ex)
            {
                Log.Write(L.T("通信量の読み取りに失敗: ") + ex.Message);
                // 家の IP が変わって SSH が閉じられているかもしれないので、ファイアウォールを直す
                if (S.HasApiKey && S.Current != null && !S.Current.Manual && (ex.Message.Contains("timed out") || ex.Message.Contains("タイムアウト")))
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
                var reqs = Ssh.QueryRequests(S.Current.Ip);
                if (reqs.Count == 0) return false;
                ApplyFriendRequests(reqs);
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
                if (name.Length == 0) name = L.T("友達") + (friends.Count + 1);
                if (name.Length > 30) name = name.Substring(0, 30);
                friends.Add(new Friend
                {
                    Name = name, Uuid = f.Uuid,
                    UsedBytes = Math.Max(0, Math.Min(f.UsedBytes, 100_000_000_000_000L)),
                    TodayBytes = Math.Max(0, Math.Min(f.TodayBytes, 100_000_000_000_000L)),
                    CapGb = f.CapGb is int c && c >= 1 && c <= Settings.MaxCapGb ? c : (int?)null,
                    VideoUuid = IsGuid(f.VideoUuid) && f.VideoUuid != f.Uuid ? f.VideoUuid : Guid.NewGuid().ToString(),
                });
            }
            if (friends.Count > 200) friends = friends.Take(200).ToList();
            b.Friends = friends;
            if (b.PlanBandwidthGb < 100 || b.PlanBandwidthGb > 100_000) b.PlanBandwidthGb = 1024;
            if (b.DefaultCapGb is int d && (d < 1 || d > Settings.MaxCapGb)) b.DefaultCapGb = null;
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
                throw new Exception(L.T("Vultr に Riftgate のサーバーが見つかりませんでした。\n「サーバーを作る」で作り直してください（友達には新しい QR コードを送る必要があります）。"));
            }
            if (!System.IO.File.Exists(Ssh.KeyFile))
            {
                S.RecoveryPending = false; S.Save();
                throw new Exception(L.T("サーバーに入るための鍵（ssh フォルダ）も消えているため、復元できません。\n") +
                                    L.T("Vultr の画面で古いサーバーを消してから、「サーバーを作る」で作り直してください（友達には新しい QR コードを送る必要があります）。"));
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
                    note = L.F("今月の使用量：Vultr の合計 {0} GB のうち、記録に無かった {1} GB を {2} 人で割って足しました。", (total / 1e9).ToString("0.0"), ((total - known) / 1e9).ToString("0.0"), S.Friends.Count);
                }
                else note = L.T("今月の使用量：記録どおりに戻しました。");
            }
            catch (Exception ex)
            {
                Log.Write(L.T("Vultr の通信量が読めませんでした: ") + ex.Message);
                note = v == null ? L.T("今月の使用量：サーバーの控えの数字のままです。") : L.T("今月の使用量：Vultr から読めなかったので、サーバーの控えの数字のままです。");
            }

            S.RecoveryPending = false;
            S.Save();
            progress(L.T("サーバーの設定を新しい ID で書き直しています…"));
            lock (sshGate) PushCore();
            progress(L.T("つながるか確かめています…"));
            bool ok = SelfTest(S.Current.Ip, 4);
            Log.Write(L.F("復元しました: サーバー {0}、友達 {1} 人。", inst.Ip, S.Friends.Count) + note);
            return L.F("復元しました。\n\nサーバー：{0}\n友達：{1} 人（リンクはそのまま使えます）\n", inst.Ip, S.Friends.Count) + note +
                   (S.Friends.Count > 0 && S.Friends.All(f => f.Name.StartsWith(L.T("友達"))) ? L.T("\n友達の名前は戻せなかったので「友達1」などにしています。") : "") +
                   L.T("\n\n友達の一覧に、知らない人が入っていないか確認してください。") +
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
                b.Friends.Add(new Friend { Name = L.T("友達") + (++n), Uuid = c["id"] as string });
            }
            Log.Write(L.T("サーバーに控えが無かったので、Xray の設定から戻しました（友達の名前は戻せません。上限で止めていた友達も戻せません）"));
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

        public void Dispose() => home.Dispose();
    }
}
