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
        // テスト用の RIFTGATE_CLIENT_DATA は、管理者として動くときは使わない（ほかのプログラムが決められる値なので）
        public static readonly string Data =
            !Admin.IsElevated && Environment.GetEnvironmentVariable("RIFTGATE_CLIENT_DATA") is string d && d.Length > 0
                ? d
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RiftgateClient");
        public static string Bin => Path.Combine(Data, "bin");
        // 管理者として動くとき（全局モード）は、普通のユーザーが書き換えられない Program Files に xray.exe などを置く
        // （ユーザーのフォルダの exe を管理者として起動すると、すり替えられたときに乗っ取られるため）
        public static string SecureBin => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RiftgateClient");
        // 全局モードのとき管理者として起動するのは、このコピーだけ（普通のユーザーには書き換えられない）
        public static string SecureExe => Path.Combine(SecureBin, "RiftgateClient.exe");
        // SYSTEM と管理者だけが読み書きできるフォルダ（管理者として動くときの設定・ログ・国の一覧の置き場所）
        public static string SecureRun => Path.Combine(SecureBin, "run");
        public static readonly string UserSid = CurrentSid();
        static string CurrentSid()
        {
            try { using (var id = System.Security.Principal.WindowsIdentity.GetCurrent()) return id.User?.Value ?? ""; }
            catch { return ""; }
        }
        public static string SettingsFile => Path.Combine(Data, "settings.json");
        // 管理者として動いている間に変えた設定。本人も読める（次に普通に起動したとき、自分のフォルダに写す）
        public static string SecureSettingsFile => Path.Combine(SecureRun, "settings-" + UserSid + ".json");
        // 管理者として動くときは、ログを管理者だけのフォルダに書く（ユーザーのフォルダを管理者で消したり書いたりしない）
        public static string SecureLogFile => Path.Combine(SecureRun, "app-" + UserSid + ".log");
        public static string LogFile => Admin.IsElevated ? SecureLogFile : Path.Combine(Data, "app.log");
        public static void Ensure()
        {
            // 管理者として動くときは、ユーザーのフォルダに何も作らない・動かさない
            // （フォルダを付け替えるリンクで、管理者の権限で別の場所を書き換えさせられないように）
            if (Admin.IsElevated) return;
            // 前の名前（HomeRelayClient）の保存場所があれば引き継ぐ
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeRelayClient");
            if (!(Environment.GetEnvironmentVariable("RIFTGATE_CLIENT_DATA") is string d && d.Length > 0) && !Directory.Exists(Data) && Directory.Exists(old))
                try { Directory.Move(old, Data); } catch { }
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Bin);
        }
    }

    // 管理者として動くときのファイルの扱い
    static class SafeFile
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, StringBuilder buf, uint len, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        struct FileInfoByHandle
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out FileInfoByHandle info);

        // ユーザーが書き換えられるフォルダのファイルを読む。管理者として動くときは、リンクで別のファイル
        // （管理者だけが読めるファイルなど）に向けられていたら読まない。無い・大きすぎる・読めないときは null
        public static string ReadUserText(string path, Encoding enc, long max)
        {
            try
            {
                // 先に File.Exists で確かめない（名前付きパイプなどに向けられたとき、開く前の問い合わせで管理者になりすまされないように。
                // FileStream は、なりすましを許さない指定で開き、ディスクのファイル以外は開かない）
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (Admin.IsElevated)
                    {
                        var sb = new StringBuilder(1024);
                        uint n = GetFinalPathNameByHandle(f.SafeFileHandle, sb, (uint)sb.Capacity, 0);
                        if (n == 0 || n >= sb.Capacity) return null;
                        // この PC の固定ディスクのファイルだけ（ネットワークの場所に向けて、管理者のプロセスにつながせない）
                        var fin = sb.ToString();
                        if (!Regex.IsMatch(fin, @"^\\\\\?\\[A-Za-z]:\\") || new DriveInfo(fin.Substring(4, 1)).DriveType != DriveType.Fixed) return null;
                        // 開いたファイルの本当の名前が違う（リンクの先）・ハードリンクなら読まない
                        if (!string.Equals(Path.GetFileName(sb.ToString()), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) return null;
                        if (!GetFileInformationByHandle(f.SafeFileHandle, out var info) || info.Links != 1 || (info.Attributes & 0x410) != 0) return null;   // ディレクトリ・リパースポイント
                    }
                    if (f.Length > max) return null;
                    using (var r = new StreamReader(f, enc)) return r.ReadToEnd();
                }
            }
            catch { return null; }
        }

        // 管理者だけのフォルダに置くファイルを、本人（このアカウント）も読めるようにする
        public static void AllowUserRead(string path)
        {
            var sec = new System.Security.AccessControl.FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
                sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(sid, null),
                    System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(Paths.UserSid),
                System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
            File.SetAccessControl(path, sec);
        }
    }

    // 全局モード用に Program Files に置くコピー
    static class SecureInstall
    {
        public static Version VersionOf(string exe)
        {
            try { return File.Exists(exe) ? AssemblyName.GetAssemblyName(exe).Version : null; }
            catch { return null; }
        }

        // 管理者として起動するのに、Program Files のコピーをそのまま使えるか（今の exe と中身が同じ。
        // 違えば、今の exe が自分を写し直す。「前の版に戻す」で戻したときも、戻した版が使われるように）
        public static bool Usable()
        {
            if (VersionOf(Paths.SecureExe) != Info.Current) return false;
            try { return Info.FileSha(Paths.SecureExe) == Info.FileSha(System.Windows.Forms.Application.ExecutablePath); }
            catch { return false; }
        }

        // 管理者として、Program Files 以外から起動された：自分を Program Files に写して（中身が同じなら写さない）、
        // そちらを起動し直す。自分はすぐ終わる（ユーザーのフォルダのものを、管理者のまま動かし続けない）
        public static void Run(string[] args)
        {
            // 写したものとして起動されたのに、ここに来た（パスの書き方の違いなど）：起動し直しを繰り返さないよう止める
            if (Array.IndexOf(args, "--installed") >= 0) throw new Exception("not started from " + Paths.SecureExe);
            var me = System.Windows.Forms.Application.ExecutablePath;
            var dst = Paths.SecureExe;
            PrepareBin();
            var bytes = File.ReadAllBytes(me);   // 1 回だけ読み、確かめた中身をそのまま写す
            string mySha;
            using (var h = SHA256.Create()) mySha = BitConverter.ToString(h.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            bool copy = !File.Exists(dst) || Info.FileSha(dst) != mySha;
            if (copy)
            {
                var tmp = dst + ".new";
                File.WriteAllBytes(tmp, bytes);
                if (VersionOf(tmp) != Info.Current) { File.Delete(tmp); throw new Exception("copy mismatch"); }
                if (File.Exists(dst)) File.Move(dst, dst + ".old-" + Guid.NewGuid().ToString("N"));   // 動いていても名前は変えられる
                File.Move(tmp, dst);
                Log.Write("installed to Program Files, version " + Info.Current);   // 「version 」の後ろの数字は、IP として伏せられない
            }
            // 渡すのは決まった印だけ
            var pass = new List<string> { "--installed" };
            if (Array.IndexOf(args, "--connect") >= 0) pass.Add("--connect");
            if (Array.IndexOf(args, "--hidden") >= 0) pass.Add("--hidden");
            int ui = Array.IndexOf(args, "--user");
            if (ui >= 0 && ui + 1 < args.Length && Regex.IsMatch(args[ui + 1], @"^S-1-[0-9-]{1,180}$")) { pass.Add("--user"); pass.Add(args[ui + 1]); }
            Process.Start(new ProcessStartInfo(dst, string.Join(" ", pass)) { UseShellExecute = false, WorkingDirectory = Paths.SecureBin });
        }

        // Program Files\RiftgateClient を、Program Files と同じ決まり（普通のユーザーは読む・実行するだけ）にしておく。
        // 前の版で「管理者だけ」になっていたら直す（普通の権限から版を確かめられず、毎回写し直しになるため）。中の run は管理者だけのまま
        // 決まりははっきり書く：SYSTEM・管理者は全部、Users は読む・実行するだけ、持ち主は管理者
        // （Program Files から受け継ぐと「作った人に全部」が入り、作った人が本人になる設定の PC では書き換えられてしまうため）。
        // 中のファイルは、この決まりを受け継ぐだけにする
        static bool binReady;
        public static void PrepareBin()
        {
            if (binReady || !Admin.IsElevated) return;
            var dir = Paths.SecureBin;
            var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            var sec = new System.Security.AccessControl.DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            var admins = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
            foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
                sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(sid, null),
                    System.Security.AccessControl.FileSystemRights.FullControl, inherit, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.ReadAndExecute, inherit, System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            sec.SetOwner(admins);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);   // 作ってすぐ、下で決まりを付ける（中はまだ空）
            Directory.SetAccessControl(dir, sec);
            foreach (var f in Directory.GetFiles(dir))
            {
                try
                {
                    var fs = new System.Security.AccessControl.FileSecurity();
                    fs.SetAccessRuleProtection(false, false);   // フォルダの決まりを受け継ぐだけ
                    fs.SetOwner(admins);
                    File.SetAccessControl(f, fs);
                }
                catch { }
            }
            binReady = true;
        }

        // 入れ替えでどかした古いコピーを消す（動いている間は消せないので、次に起動したとき）
        public static void CleanOld()
        {
            try
            {
                if (!Directory.Exists(Paths.SecureBin)) return;
                foreach (var f in Directory.GetFiles(Paths.SecureBin, "RiftgateClient.exe.old-*")) try { File.Delete(f); } catch { }
                try { File.Delete(Paths.SecureExe + ".new"); } catch { }
            }
            catch { }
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
        public bool? AutoDetect { get; set; }      // 「設定を自動的に検出する」（WPAD）。つないでいる間は切る（null は前の版の控え：触らない）
    }

    public class Settings
    {
        public string LinkProtected { get; set; }  // 友達からもらったリンク（DPAPI で暗号化。中に鍵が入っているため）
        public string Lang { get; set; }           // "zh" / "ja"
        public string ThemeMode { get; set; }      // 画面の明るさ（light / dark）。null なら Windows の設定に合わせる
        public bool AutoConnect { get; set; }
        public bool Tun { get; set; }              // 全局モード：PC の全部のアプリの通信を中継に通す（管理者権限が必要）
        public string SkipSha { get; set; }        // 「前の版に戻す」で戻した版（自動ではもう入れない）
        public int TunLeakLevel { get; set; } = 1;   // 全局モードで、前にうまくいった漏れ止めの段階（1 = DNS のポートを止める）
        public List<string> HomeSites { get; set; }   // 家から出すサイト（ホストが決めたもの。サーバーから受け取る。null なら最初の決まり）
        public List<string> HomeApps { get; set; }    // 家から出すアプリ（同上）
        public string Region { get; set; }            // ホストが決めた「友達がいる国」（none = 全部中継 / JP などの国のコード。サーバーから受け取る。null は自動）
        public string LastIpc { get; set; }           // サーバーが最後に送り元の IP で決めた、中国か（cn / other。null はまだ）
        public string LastIpcc { get; set; }          // 同じ IP の国のコード（JP など。null はまだ・わからない）
        public bool LastChina { get; set; } = true;   // 最後につないだとき、中国の決まりを使ったか（前の版の設定。LastPlace が無いときに読む）
        public string LastPlace { get; set; }         // 最後につないだときの国（その国のサイトは直接。"" = 全部中継。null はまだ = LastChina から）
        [System.Web.Script.Serialization.ScriptIgnore] public string PlaceNow => LastPlace ?? (LastChina ? "CN" : "");
        public string VideoProtected { get; set; }   // ゲーム（VRChat）の動画用の ID（DPAPI で暗号化）。サーバーのお知らせ係から受け取る
        // このデバイスの登録（DPAPI で暗号化。中身は「招待の鍵（リンクの ID）・このデバイス専用の ID・動画用の ID・登録の印」）。
        // リンクの ID は招待の鍵で、つなぐときはこのデバイス専用の ID を使う（ほかのデバイスに写しても使えないように）
        public string DeviceProtected { get; set; }
        public string UnlimitedHash { get; set; }     // 「このリンクは台数の制限なし」とサーバーが答えたリンク（ID の SHA-256）
        // 送った「デバイスの数を増やして」のお願い（どのリンクか＝ID の SHA-256、何台、サーバーが受け取った時刻）。返事が出たら消す
        public string MoreAskHash { get; set; }
        public int MoreAskN { get; set; }
        public long MoreAskT { get; set; }

        static string Unprotect(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); }
            catch { return null; }
        }
        static string Protect(string s) =>
            string.IsNullOrEmpty(s) ? null : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));

        // このリンク（招待の鍵）で登録したデバイス。無ければ null
        internal DeviceReg DeviceFor(string invite)
        {
            var p = (Unprotect(DeviceProtected) ?? "").Split('|');
            return p.Length == 4 && p[0] == invite && Guid.TryParse(p[1], out _) && Guid.TryParse(p[2], out _) ? new DeviceReg { Id = p[1], Video = p[2], Key = p[3] } : null;
        }
        // 登録の印（このデバイスで 1 つ。登録し直しても同じものを使う）
        public string DeviceKey()
        {
            var p = (Unprotect(DeviceProtected) ?? "").Split('|');
            if (p.Length == 4 && System.Text.RegularExpressions.Regex.IsMatch(p[3], "^[0-9a-f]{16}$")) return p[3];
            var b = new byte[8];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            var key = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            DeviceProtected = Protect("|||" + key);
            return key;
        }
        internal void SetDevice(string invite, DeviceReg d) => DeviceProtected = Protect(invite + "|" + d.Id + "|" + d.Video + "|" + d.Key);
        public void ClearDevice() { var key = DeviceKey(); DeviceProtected = Protect("|||" + key); }
        static string Hash(string s) { using (var h = SHA256.Create()) return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""))); }
        public bool UnlimitedFor(string invite) => UnlimitedHash != null && UnlimitedHash == Hash(invite);
        public bool MoreAskFor(string invite) => MoreAskHash != null && MoreAskHash == Hash(invite) && MoreAskN > 0 && MoreAskT > 0;
        public void SetMoreAsk(string invite, int n, long t) { MoreAskHash = Hash(invite); MoreAskN = n; MoreAskT = t; }
        public void ClearMoreAsk() { MoreAskHash = null; MoreAskN = 0; MoreAskT = 0; }
        public void SetUnlimited(string invite) => UnlimitedHash = invite == null ? null : Hash(invite);
        public long LastUsed { get; set; }            // 最後に見た今月の使用量と上限（つながらなかったときに「上限かも」と出すため）
        public long LastCap { get; set; }
        public string LastMonth { get; set; }         // それを見た月（UTC、yyyy-MM）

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

        public long Saved { get; set; }   // 最後に保存した時刻（UTC の tick）。自分のフォルダと管理者のフォルダの、新しい方を使うため

        static Settings Read(string path, bool userFolder)
        {
            try
            {
                var text = userFolder ? SafeFile.ReadUserText(path, Encoding.UTF8, 4_000_000)
                                      : File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
                return text == null ? null : Json.Read<Settings>(text);
            }
            catch (Exception ex) { Log.Write("settings: " + ex.Message); return null; }
        }

        // 自分のフォルダの設定と、管理者として動いていたときの設定（Program Files の中）の新しい方を使う
        public static Settings Load()
        {
            var user = Read(Paths.SettingsFile, true);
            var sec = Read(Paths.SecureSettingsFile, false);
            if (sec != null && (user == null || sec.Saved > user.Saved))
            {
                if (!Admin.IsElevated) { try { sec.Save(); } catch (Exception ex) { Log.Write("settings copy: " + ex.Message); } }   // 自分のフォルダにも写す
                return sec;
            }
            return user ?? new Settings();
        }

        static readonly object SaveLock = new object();
        // 管理者として動くときは、管理者だけが書けるフォルダに保存する（ユーザーのフォルダを管理者で書き換えない）
        public void Save()
        {
            lock (SaveLock)
            {
                Saved = Math.Max(DateTime.UtcNow.Ticks, Saved + 1);
                if (Admin.IsElevated)
                {
                    XrayProcess.PrepareConfigDir();
                    var path = Paths.SecureSettingsFile;
                    var t = path + ".tmp";
                    try
                    {
                        File.WriteAllText(t, Json.Write(this), new UTF8Encoding(false));
                        SafeFile.AllowUserRead(t);
                        if (File.Exists(path)) File.Replace(t, path, null);
                        else File.Move(t, path);
                    }
                    catch (Exception ex) { Log.Write("settings save: " + ex.Message); }   // 保存できなくても動き続ける（次の保存でまた試す）
                    return;
                }
                var tmp = Paths.SettingsFile + ".tmp";
                File.WriteAllText(tmp, Json.Write(this), new UTF8Encoding(false));
                if (File.Exists(Paths.SettingsFile)) File.Replace(tmp, Paths.SettingsFile, Paths.SettingsFile + ".bak");
                else File.Move(tmp, Paths.SettingsFile);
            }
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
                    bool isNew = !File.Exists(Paths.LogFile);
                    File.AppendAllText(Paths.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + Mask(msg) + Environment.NewLine, Encoding.UTF8);
                    if (isNew && Admin.IsElevated) SafeFile.AllowUserRead(Paths.LogFile);   // 管理者のときのログも、本人は読める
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
            ["デバイスを管理…"] = "管理设备…",
            ["デバイスを管理"] = "管理设备",
            ["このリンクで使っているデバイス（上限 {0} 台）"] = "使用这个链接的设备（上限 {0} 台）",
            ["このリンクで使っているデバイス（制限なし）"] = "使用这个链接的设备（不限制）",
            ["（このデバイス）"] = "（本机）",
            ["（外せません）"] = "（不能移除）",
            ["このデバイスはいつでも外せます。ほかのデバイスは、最後に使ってから 1 日たったものだけ外せます（なくしたデバイスなど）。"] = "本机随时可以移除。其他设备只有最后使用超过 1 天的才能移除（例如丢失的设备）。",
            ["選んだデバイスの登録を外す"] = "移除选中设备的登记",
            ["閉じる"] = "关闭",
            ["読み込んでいます…"] = "正在读取…",
            ["一覧を読めませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。"] = "无法读取列表。可能连不上服务器，或服务器版本较旧。",
            ["選んだデバイスの登録を外しますか？\n\n外したデバイスはつながらなくなり、空いた分をほかのデバイスで使えます。"] = "要移除选中设备的登记吗？\n\n移除后该设备将无法连接，空出的名额可以给其他设备使用。",
            ["選んだデバイスの登録を外しました。"] = "已移除选中设备的登记。",
            ["（まだありません）"] = "（暂无）",
            ["キャンセル"] = "取消",
            ["このリンクは、ほかのデバイスで使われています（上限 {0} 台）。使わなくなったデバイスを選んで外すと、このデバイスで使えます。\n最後に使ってから 1 日たっていないデバイスは外せません。"] = "这个链接正在其他设备上使用（上限 {0} 台）。选择不再使用的设备并移除后，就能在本机使用。\n最近 1 天内用过的设备不能移除。",
            ["外してこのデバイスで使う"] = "移除并在本机使用",
            ["最後に使った：{0}"] = "最后使用：{0}",
            ["{0} 分前"] = "{0} 分钟前",
            ["{0} 時間前"] = "{0} 小时前",
            ["{0} 日前"] = "{0} 天前",
            ["まだ使っていない"] = "尚未使用",
            ["（1 日以内に使っているので外せません）"] = "（1 天内用过，不能移除）",
            ["そのデバイスは 1 日以内に使われているので外せませんでした。"] = "这台设备 1 天内用过，无法移除。",
            ["このデバイスの登録を外す…"] = "移除本机登记…",
            ["このデバイスの登録を外しますか？\n\n外すと、このデバイスではつながらなくなり、空いた分をほかのデバイスで使えます（このデバイスでまた「接続」を押すと、空きがあれば登録し直します）。"] = "要移除本机的登记吗？\n\n移除后，本机将无法连接，空出的名额可以给其他设备使用（在本机再次点击“连接”时，如有空位会重新登记）。",
            ["このデバイスの登録を外しました。ほかのデバイスで、同じリンクを使えます。"] = "已移除本机的登记。其他设备可以使用同一个链接。",
            ["登録を外せませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。少したってからもう一度試してください。"] = "无法移除登记。可能连不上服务器，或服务器版本较旧。请稍后再试。",
            ["このリンクで登録できるデバイスの上限（{0} 台）に達しました。使っていないデバイスのアプリで「このデバイスの登録を外す」を選ぶか、管理者に登録の解除を依頼してください。"] = "此链接已达到可登记的设备上限（{0} 台）。请在不再使用的设备上选择“移除本机登记”，或请管理员移除一台设备。",
            ["デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度つないでください。"] = "设备的登记和移除次数太多，暂时无法处理。请过 1 小时左右再连接。",
            ["デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度試してください。"] = "设备的登记和移除次数太多，暂时无法处理。请过 1 小时左右再试。",
            ["Riftgate"] = "Riftgate",   // 中国語でも名前は Riftgate のまま
            ["● 未接続"] = "● 未连接",
            ["● 接続中…"] = "● 正在连接…",
            ["● 接続しています"] = "● 已连接",
            ["● つながりません"] = "● 连接失败",
            ["管理者から受け取ったリンクを貼り付けてください："] = "请粘贴管理员提供的链接：",
            ["保存"] = "保存",
            ["リンクを変える"] = "更换链接",
            ["接続"] = "连接",
            ["切断"] = "断开",
            ["Windows の起動時に自動で接続"] = "开机自动连接",
            ["ログ"] = "日志",
            ["ゲーム動画（yt-dlp）：通常"] = "游戏视频（yt-dlp）：普通",
            ["ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}"] = "游戏视频（yt-dlp）：管理员家中的网络，剩余 {0}",
            ["ゲーム動画（yt-dlp）：送っています…"] = "游戏视频（yt-dlp）：正在发送…",
            ["ゲーム動画（yt-dlp）：順番待ち {0} 番、10 分以内"] = "游戏视频（yt-dlp）：排队第 {0} 位，10 分钟内",
            ["ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}（順番待ちあり）"] = "游戏视频（yt-dlp）：管理员家中的网络，剩余 {0}（有人排队）",
            ["ゲーム動画（yt-dlp）：切替中 {0}（1 分ほど）"] = "游戏视频（yt-dlp）：切换中 {0}（约 1 分钟）",
            ["ゲーム動画（yt-dlp）：管理者の PC がオフラインです"] = "游戏视频（yt-dlp）：管理员的电脑未上线",
            ["{0} 時間"] = "{0} 小时",
            ["{0} 分"] = "{0} 分钟",
            ["管理者の家の回線を使う：{0}"] = "使用管理员家中的网络：{0}",
            ["通常に戻す"] = "恢复普通",
            ["この 1 時間に、あと {0} 回切り替えられます"] = "这一小时内还能切换 {0} 次",
            ["切り替えの回数を使い切りました（{0}後にまた使えます）"] = "切换次数已用完（{0}后可以再用）",
            ["切り替え中です。終わるまでお待ちください"] = "正在切换，请稍等",
            ["「全部のアプリを通す」のときだけ効きます（VRChat の中の動画・yt-dlp）"] = "只在全局模式下有效（VRChat 里的视频 / yt-dlp）",
            ["切り替えられませんでした。しばらくしてからもう一度お試しください。"] = "切换失败。请过一会儿再试。",
            ["開く"] = "打开",
            ["終了"] = "退出",
            ["ブラウザだけが中継を通ります（YouTube など）。"] = "已经可以正常使用了。",
            ["中国のサイトは中継を通さず、そのままつながります。"] = "关闭窗口后也会在右下角继续运行。",
            ["ウィンドウを閉じても、右下で動き続けます。"] = "关闭窗口后也会在右下角继续运行。",
            ["ボタンを押すとつながります。"] = "点击按钮即可连接。",
            ["サーバーに接続できませんでした。管理者に稼働状況の確認を依頼してください。"] = "无法连接服务器。请联系管理员确认运行状态。",
            ["サーバーに接続できません。サーバーが停止したか、IP アドレスが変わった可能性があります。管理者に確認してください。"] = "无法连接服务器。服务器可能已停止运行，或地址已更改。请联系管理员确认。",
            ["サーバーには到達しましたが、接続が拒否されました。リンクが古い可能性があります。管理者に新しいリンクを依頼してください。"] = "服务器可以访问，但拒绝了连接。链接可能已失效，请向管理员索取新链接。",
            ["サーバーには届きましたが、断られました。今月の上限に達したのかもしれません（来月に戻ります）。"] = "能连到服务器，但被拒绝了。可能已达到本月上限（下个月会恢复）。",
            ["サーバーが新しくなったので、自動で切り替えました。"] = "服务器已更换，已自动切换。",
            ["明るい画面にする"] = "切换为浅色",
            ["暗い画面にする"] = "切换为深色",
            ["右クリック：Windows の設定に合わせる"] = "右键：跟随 Windows 设置",
            ["Windows の設定に合わせる"] = "跟随 Windows 设置",
            ["明るい画面"] = "浅色",
            ["暗い画面"] = "深色",
            ["リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"] = "链接不正确（请粘贴以 riftgate:// 或 vless:// 开头的链接）。",
            ["中継先："] = "连接：",
            ["遅延："] = "延迟：",
            ["今の速さ："] = "当前速度：",
            ["右下のアイコンで動き続けています。終了するときはアイコンを右クリック →「終了」。"] = "程序在右下角继续运行。要退出请右键点击图标 →「退出」。",
            ["切断して終了しますか？"] = "断开连接并退出吗？",
            ["前回、正しく終了しなかったので、Windows のプロキシ設定を元に戻しました。"] = "上次没有正常退出，已把网络设置恢复原样。",
            ["Riftgate はもう起動しています。"] = "Riftgate 已经在运行了。",
            ["管理者として動いている間は更新できません。いったん終了して開き直すと、新しい版を確かめます。"] = "以管理员身份运行时无法更新。请先退出再重新打开，会检查新版本。",
            ["自動起動の設定に失敗しました。"] = "设置开机自动启动失败。",
            ["速度テスト"] = "速度测试",
            ["測っています…（20 秒ほど）"] = "正在测试…（约 20 秒）",
            ["VPS まで"] = "到服务器",
            ["YouTube まで"] = "到网站",
            ["下り"] = "下载",
            ["測れませんでした"] = "测试失败",
            ["結果をコピー"] = "复制结果",
            ["コピーしました"] = "已复制",
            ["全部のアプリを通す（ゲーム動画も。要管理者権限）"] = "全局模式（含游戏内视频，需管理员权限）",
            ["PC の全部のアプリ（Discord など）が中継を通ります。"] = "电脑上的所有程序都已连接。",
            ["Windows の管理者権限が許可されなかったため、全局モードでは接続できませんでした。"] = "未获得 Windows 管理员权限，无法以全局模式连接。",
            ["全局モードを開始できませんでした。ログを確認してください。"] = "无法启动全局模式。请查看日志。",
            ["このリンクはアップデートに対応していません。管理者に新しいリンクを依頼してください。"] = "此链接不支持更新。请向管理员索取新链接。",
            ["別の Windows アカウントで起動したため、全局モードは使えません。現在の Windows アカウントに管理者権限が必要です。"] = "应用使用了其他 Windows 管理员账户启动，无法使用全局模式。当前登录的 Windows 账户必须具备管理员权限。",
            ["● 更新を確認しています…"] = "● 正在检查更新…",
            ["● 新しい版に更新しています…"] = "● 正在更新…",
            ["少し時間がかかります。"] = "需要一点时间。",
            ["● 更新が必要です"] = "● 需要更新",
            ["新しい版があります。更新しないと使えません。"] = "有新版本，更新后才能使用。",
            ["更新"] = "更新",
            ["今月の使用量："] = "本月已用：",
            ["（{0} 時点）"] = "（{0} 更新）",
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
            ["台数の引き上げを申請…"] = "请求增加设备数…",
            ["デバイス数の上限が {0} 台に引き上げられました。"] = "设备数已增加到 {0} 台。",
            ["デバイス数の上限が解除されました。"] = "设备数的限制已取消。",
            ["台数の引き上げ申請は承認されませんでした。"] = "增加设备数的请求被拒绝了。",
            ["上限を {0} 台に引き上げる申請を送信しました。回答待ちです。"] = "已请求增加到 {0} 台，正在等待回复。",
            ["申請を送信しました。管理者の回答は、この画面と通知に表示されます。"] = "请求已发送。管理员的回复将显示在此窗口和通知中。",
            ["管理者が許可していないため、台数の引き上げを申請できません。"] = "管理员未允许请求增加设备数。",
            ["申請を送信できませんでした。サーバーに接続できない可能性があります。しばらくしてからもう一度お試しください。"] = "无法发送请求。服务器可能无法访问，请稍后重试。",
            ["台数の引き上げを申請"] = "请求增加设备数",
            ["希望するデバイス数の上限を選んでください。\n現在の上限：{0} 台\n引き上げるかどうかは管理者が決めます。"] = "请选择所需的设备上限。\n当前上限：{0} 台\n是否提高由管理员决定。",
            ["{0} 台"] = "{0} 台",
            ["申請する"] = "发送请求",
            ["デバイス数の上限を {0} 台に引き上げるよう管理者に申請しました。承認されたら、もう一度「接続」を押してください。"] = "已向管理员请求将设备上限提高到 {0} 台。获准后，请再次点击“连接”。",
            ["Android で使う"] = "在安卓上使用",
            ["Android のスマホやタブレットでも使えます。① アプリを入れてから、② 自分のリンクをアプリで読み取ってください。"] = "安卓手机和平板也能用。先 ① 安装应用，再 ② 用应用扫描你自己的链接。",
            ["① アプリを入れる"] = "① 安装应用",
            ["Android 版を受け取っています…"] = "正在获取安卓版…",
            ["PC に保存…"] = "保存到电脑…",
            ["保存した APK を USB ケーブルや QQ などでスマホに送り、開いて入れることもできます。"] = "也可以把保存的 APK 用数据线或 QQ 等发到手机上，打开后安装。",
            ["② 自分のリンクを読み取る"] = "② 扫描你自己的链接",
            ["アプリを開いて「QR コードを読み取る」を押し、この PC に出した QR コードを読み取ります。"] = "打开应用，点「扫描二维码」，扫描这台电脑上显示的二维码。",
            ["自分のリンクの QR コードを表示…"] = "显示我的链接二维码…",
            ["Android 版を受け取っています… {0} / {1} MB"] = "正在获取安卓版… {0} / {1} MB",
            ["Android 版を取得できませんでした。サーバーに接続できないか、管理者の Riftgate が古い可能性があります。しばらくしてから開き直してください。"] = "无法获取安卓版。服务器可能无法访问，或管理员使用的 Riftgate 版本过旧。请稍后重新打开。",
            ["Wi-Fi や有線のネットワークが見つからないので、QR コードでは渡せません。「PC に保存」を使ってください。"] = "找不到 Wi-Fi 或有线网络，无法用二维码传给手机。请用「保存到电脑」。",
            ["スマホに渡す窓口を開けませんでした。「PC に保存」を使ってください。"] = "无法打开传给手机的入口。请用「保存到电脑」。",
            ["同じ Wi-Fi につないだスマホのカメラで、この QR コードを読み取ってください。ブラウザでダウンロードが終わったら、開いて入れます。"] = "用连着同一个 Wi-Fi 的手机相机扫描这个二维码。浏览器下载完成后，打开安装。",
            ["WeChat や QQ のスキャンでは開けません。スマホのカメラかブラウザで読み取ってください（下のアドレスをブラウザに打ち込んでも同じです）。"] = "用微信或 QQ 扫码打不开。请用手机自带的相机或浏览器扫码（也可以在浏览器里输入下面的地址）。",
            ["Windows のファイアウォールの確認が出たら「アクセスを許可する」を押してください。この画面を閉じると、スマホからは受け取れなくなります。"] = "如果弹出 Windows 防火墙的提示，请点「允许访问」。关闭这个窗口后，手机就无法再下载了。",
            ["exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。下のアドレスをスマホのブラウザに打ち込んでください。"] = "exe 所在的文件夹里有 {0}，因此无法显示二维码（可能是别人放的危险文件）。请在手机浏览器里输入下面的地址。",
            ["保存できませんでした："] = "无法保存：",
            ["exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。"] = "exe 所在的文件夹里有 {0}，因此无法显示二维码（可能是别人放的危险文件）。",
            ["リンクが正しくないので、QR コードを作れません。"] = "链接不正确，无法生成二维码。",
            ["自分のリンクの QR コード"] = "我的链接二维码",
            ["このコードはあなた専用です。ほかの人に見せたり、写真を撮らせたりしないでください。"] = "这个码只给你一个人用。请不要给别人看或拍照。",
            ["Android のアプリを開いて「QR コードを読み取る」を押し、この QR コードを読み取ってください。"] = "打开安卓应用，点「扫描二维码」，扫描这个二维码。",
        };

        static readonly Dictionary<string, string> En = new Dictionary<string, string>
        {
            ["デバイスを管理…"] = "Manage devices…",
            ["デバイスを管理"] = "Manage devices",
            ["このリンクで使っているデバイス（上限 {0} 台）"] = "Devices using this link (limit {0})",
            ["このリンクで使っているデバイス（制限なし）"] = "Devices using this link (no limit)",
            ["（このデバイス）"] = " (this device)",
            ["（外せません）"] = "(cannot remove)",
            ["このデバイスはいつでも外せます。ほかのデバイスは、最後に使ってから 1 日たったものだけ外せます（なくしたデバイスなど）。"] = "This device can be removed anytime. Others only after a day unused (e.g. a lost device).",
            ["選んだデバイスの登録を外す"] = "Unregister the selected device",
            ["閉じる"] = "Close",
            ["読み込んでいます…"] = "Loading…",
            ["一覧を読めませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。"] = "Could not load the list. The server may be unreachable or too old.",
            ["選んだデバイスの登録を外しますか？\n\n外したデバイスはつながらなくなり、空いた分をほかのデバイスで使えます。"] = "Unregister the selected device?\n\nThat device will no longer connect, and the free slot can be used on another device.",
            ["選んだデバイスの登録を外しました。"] = "The selected device was unregistered.",
            ["（まだありません）"] = "(none yet)",
            ["キャンセル"] = "Cancel",
            ["このリンクは、ほかのデバイスで使われています（上限 {0} 台）。使わなくなったデバイスを選んで外すと、このデバイスで使えます。\n最後に使ってから 1 日たっていないデバイスは外せません。"] = "This link is in use on other devices (limit {0}). Select a device you no longer use and remove it to use this device.\nDevices used within the last day cannot be removed.",
            ["外してこのデバイスで使う"] = "Remove it and use this device",
            ["最後に使った：{0}"] = "last used: {0}",
            ["{0} 分前"] = "{0} min ago",
            ["{0} 時間前"] = "{0} h ago",
            ["{0} 日前"] = "{0} days ago",
            ["まだ使っていない"] = "not used yet",
            ["（1 日以内に使っているので外せません）"] = "(used within a day, cannot be removed)",
            ["そのデバイスは 1 日以内に使われているので外せませんでした。"] = "That device was used within the last day, so it could not be removed.",
            ["このデバイスの登録を外す…"] = "Unregister this device…",
            ["このデバイスの登録を外しますか？\n\n外すと、このデバイスではつながらなくなり、空いた分をほかのデバイスで使えます（このデバイスでまた「接続」を押すと、空きがあれば登録し直します）。"] = "Unregister this device?\n\nThis device will no longer connect, and the free slot can be used on another device (if you press Connect on this device again, it registers again when a slot is free).",
            ["このデバイスの登録を外しました。ほかのデバイスで、同じリンクを使えます。"] = "This device was unregistered. You can use the same link on another device.",
            ["登録を外せませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。少したってからもう一度試してください。"] = "Could not unregister. The server may be unreachable or too old. Please try again later.",
            ["このリンクで登録できるデバイスの上限（{0} 台）に達しました。使っていないデバイスのアプリで「このデバイスの登録を外す」を選ぶか、管理者に登録の解除を依頼してください。"] = "This link has reached its device limit ({0}). Select \"Unregister this device\" on a device you no longer use, or ask the administrator to remove a device.",
            ["デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度つないでください。"] = "Devices were registered or removed too many times in the last hour, so this is paused for now. Please connect again in about an hour.",
            ["デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度試してください。"] = "Devices were registered or removed too many times in the last hour, so this is paused for now. Please try again in about an hour.",
            ["Riftgate"] = "Riftgate",
            ["● 未接続"] = "● Not connected",
            ["● 接続中…"] = "● Connecting…",
            ["● 接続しています"] = "● Connected",
            ["● つながりません"] = "● Connection failed",
            ["管理者から受け取ったリンクを貼り付けてください："] = "Paste the link provided by the administrator:",
            ["保存"] = "Save",
            ["リンクを変える"] = "Change link",
            ["接続"] = "Connect",
            ["切断"] = "Disconnect",
            ["Windows の起動時に自動で接続"] = "Connect automatically at startup",
            ["ログ"] = "Log",
            ["ゲーム動画（yt-dlp）：通常"] = "Game video (yt-dlp): normal",
            ["ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}"] = "Game video (yt-dlp): administrator's home connection, {0} remaining",
            ["ゲーム動画（yt-dlp）：送っています…"] = "Game video (yt-dlp): sending…",
            ["ゲーム動画（yt-dlp）：順番待ち {0} 番、10 分以内"] = "Game video (yt-dlp): #{0} in line, within 10 min",
            ["ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}（順番待ちあり）"] = "Game video (yt-dlp): administrator's home connection, {0} remaining (queue)",
            ["ゲーム動画（yt-dlp）：切替中 {0}（1 分ほど）"] = "Game video (yt-dlp): switching {0} (about 1 min)",
            ["ゲーム動画（yt-dlp）：管理者の PC がオフラインです"] = "Game video (yt-dlp): the administrator's PC is offline",
            ["{0} 時間"] = "{0} h",
            ["{0} 分"] = "{0} min",
            ["管理者の家の回線を使う：{0}"] = "Use the administrator's home connection: {0}",
            ["通常に戻す"] = "Back to normal",
            ["この 1 時間に、あと {0} 回切り替えられます"] = "{0} switches left this hour",
            ["切り替えの回数を使い切りました（{0}後にまた使えます）"] = "No switches left (available again in {0})",
            ["切り替え中です。終わるまでお待ちください"] = "Switching. Please wait until it finishes",
            ["「全部のアプリを通す」のときだけ効きます（VRChat の中の動画・yt-dlp）"] = "Only works in global mode (videos in VRChat, yt-dlp)",
            ["切り替えられませんでした。しばらくしてからもう一度お試しください。"] = "Couldn't switch. Please try again in a moment.",
            ["開く"] = "Open",
            ["終了"] = "Exit",
            ["ブラウザだけが中継を通ります（YouTube など）。"] = "You're connected and ready to use.",
            ["中国のサイトは中継を通さず、そのままつながります。"] = "Closing the window keeps it running in the tray.",
            ["ウィンドウを閉じても、右下で動き続けます。"] = "Closing the window keeps it running in the tray.",
            ["ボタンを押すとつながります。"] = "Press the button to connect.",
            ["サーバーに接続できませんでした。管理者に稼働状況の確認を依頼してください。"] = "Could not connect to the server. Ask the administrator to check whether it is running.",
            ["サーバーに接続できません。サーバーが停止したか、IP アドレスが変わった可能性があります。管理者に確認してください。"] = "The server is unreachable. It may be down or its IP address may have changed. Contact the administrator.",
            ["サーバーには到達しましたが、接続が拒否されました。リンクが古い可能性があります。管理者に新しいリンクを依頼してください。"] = "The server was reachable but rejected the connection. The link may be outdated. Ask the administrator for a new link.",
            ["サーバーには届きましたが、断られました。今月の上限に達したのかもしれません（来月に戻ります）。"] = "Reached the server, but it refused. You may have hit this month's limit (resets next month).",
            ["サーバーが新しくなったので、自動で切り替えました。"] = "The server was replaced, so the app switched to it automatically.",
            ["明るい画面にする"] = "Switch to light",
            ["暗い画面にする"] = "Switch to dark",
            ["右クリック：Windows の設定に合わせる"] = "Right-click: follow Windows",
            ["Windows の設定に合わせる"] = "Follow Windows",
            ["明るい画面"] = "Light",
            ["暗い画面"] = "Dark",
            ["リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"] = "The link is not valid (paste a link starting with riftgate:// or vless://).",
            ["中継先："] = "Server: ",
            ["遅延："] = "Latency: ",
            ["今の速さ："] = "Speed now: ",
            ["右下のアイコンで動き続けています。終了するときはアイコンを右クリック →「終了」。"] = "Still running in the tray. To quit, right-click the icon → \"Exit\".",
            ["切断して終了しますか？"] = "Disconnect and exit?",
            ["前回、正しく終了しなかったので、Windows のプロキシ設定を元に戻しました。"] = "The app didn't close properly last time, so the network settings were restored.",
            ["Riftgate はもう起動しています。"] = "Riftgate is already running.",
            ["管理者として動いている間は更新できません。いったん終了して開き直すと、新しい版を確かめます。"] = "Can't update while running as administrator. Quit and reopen the app to check for a new version.",
            ["自動起動の設定に失敗しました。"] = "Couldn't set up automatic startup.",
            ["速度テスト"] = "Speed test",
            ["測っています…（20 秒ほど）"] = "Measuring… (about 20 s)",
            ["VPS まで"] = "To server",
            ["YouTube まで"] = "To website",
            ["下り"] = "Download",
            ["測れませんでした"] = "Couldn't measure",
            ["結果をコピー"] = "Copy result",
            ["コピーしました"] = "Copied",
            ["全部のアプリを通す（ゲーム動画も。要管理者権限）"] = "Global mode (all apps; admin rights)",
            ["PC の全部のアプリ（Discord など）が中継を通ります。"] = "All apps on this PC are connected.",
            ["Windows の管理者権限が許可されなかったため、全局モードでは接続できませんでした。"] = "Windows administrator privileges were not granted, so global mode could not connect.",
            ["全局モードを開始できませんでした。ログを確認してください。"] = "Couldn't start global mode. Please check the log.",
            ["このリンクはアップデートに対応していません。管理者に新しいリンクを依頼してください。"] = "This link does not support updates. Ask the administrator for a new link.",
            ["別の Windows アカウントで起動したため、全局モードは使えません。現在の Windows アカウントに管理者権限が必要です。"] = "Global mode is unavailable because the app was started under a different Windows administrator account. Your signed-in Windows account must have administrator privileges.",
            ["● 更新を確認しています…"] = "● Checking for updates…",
            ["● 新しい版に更新しています…"] = "● Updating…",
            ["少し時間がかかります。"] = "This takes a moment.",
            ["● 更新が必要です"] = "● Update required",
            ["新しい版があります。更新しないと使えません。"] = "A new version is available. Update to continue.",
            ["更新"] = "Update",
            ["今月の使用量："] = "This month: ",
            ["（{0} 時点）"] = " (updated {0})",
            ["アップデート"] = "Check for updates",
            ["アップデート（新しい版あり）"] = "Update (new version)",
            ["確認しています…"] = "Checking…",
            ["最新版です"] = "You have the latest version",
            ["新しい版を確認できませんでした。サーバーにつながるか確かめてください。"] = "Couldn't check for a new version. Please make sure you can connect.",
            ["新しい版をダウンロードできませんでした。"] = "Couldn't download the new version.",
            ["新しい版に更新します。いったん切断して、自動でつなぎ直します。"] = "Updating to the new version. It will disconnect and reconnect automatically.",
            ["新しい版に更新します。"] = "Updating to the new version.",
            ["更新に失敗しました。"] = "The update failed.",
            ["前の版に戻す"] = "Restore previous version",
            ["前の版に戻します。"] = "Restoring the previous version.",
            ["今の版："] = "Current version: ",
            ["新しい版："] = "New version: ",
            ["台数の引き上げを申請…"] = "Request more devices…",
            ["デバイス数の上限が {0} 台に引き上げられました。"] = "Your device limit was raised to {0}.",
            ["デバイス数の上限が解除されました。"] = "Your device limit was removed.",
            ["台数の引き上げ申請は承認されませんでした。"] = "Your request for more devices was declined.",
            ["上限を {0} 台に引き上げる申請を送信しました。回答待ちです。"] = "Asked for {0} devices. Waiting for an answer.",
            ["申請を送信しました。管理者の回答は、この画面と通知に表示されます。"] = "Request sent. The administrator's response will appear here and in a notification.",
            ["管理者が許可していないため、台数の引き上げを申請できません。"] = "The administrator has not enabled requests for more devices.",
            ["申請を送信できませんでした。サーバーに接続できない可能性があります。しばらくしてからもう一度お試しください。"] = "Could not send the request. The server may be unreachable. Please try again later.",
            ["台数の引き上げを申請"] = "Request more devices",
            ["希望するデバイス数の上限を選んでください。\n現在の上限：{0} 台\n引き上げるかどうかは管理者が決めます。"] = "Choose the device limit you want.\nCurrent limit: {0}\nThe administrator decides.",
            ["{0} 台"] = "{0} devices",
            ["申請する"] = "Request",
            ["デバイス数の上限を {0} 台に引き上げるよう管理者に申請しました。承認されたら、もう一度「接続」を押してください。"] = "You requested a device limit of {0} from the administrator. Once approved, select \"Connect\" again.",
            ["Android で使う"] = "Use on Android",
            ["Android のスマホやタブレットでも使えます。① アプリを入れてから、② 自分のリンクをアプリで読み取ってください。"] = "You can also use it on an Android phone or tablet. (1) Install the app, then (2) scan your own link with the app.",
            ["① アプリを入れる"] = "(1) Install the app",
            ["Android 版を受け取っています…"] = "Getting the Android app…",
            ["PC に保存…"] = "Save to PC…",
            ["保存した APK を USB ケーブルや QQ などでスマホに送り、開いて入れることもできます。"] = "You can also send the saved APK to your phone with a USB cable or a chat app, then open it to install.",
            ["② 自分のリンクを読み取る"] = "(2) Scan your own link",
            ["アプリを開いて「QR コードを読み取る」を押し、この PC に出した QR コードを読み取ります。"] = "Open the app, tap \"Scan QR code\" and scan the QR code shown on this PC.",
            ["自分のリンクの QR コードを表示…"] = "Show my link as a QR code…",
            ["Android 版を受け取っています… {0} / {1} MB"] = "Getting the Android app… {0} / {1} MB",
            ["Android 版を取得できませんでした。サーバーに接続できないか、管理者の Riftgate が古い可能性があります。しばらくしてから開き直してください。"] = "Could not retrieve the Android app. The server may be unreachable, or the administrator's Riftgate version may be outdated. Please reopen this window later.",
            ["Wi-Fi や有線のネットワークが見つからないので、QR コードでは渡せません。「PC に保存」を使ってください。"] = "No Wi-Fi or wired network was found, so the app can't be passed by QR code. Use \"Save to PC\".",
            ["スマホに渡す窓口を開けませんでした。「PC に保存」を使ってください。"] = "Couldn't open the local download point. Use \"Save to PC\".",
            ["同じ Wi-Fi につないだスマホのカメラで、この QR コードを読み取ってください。ブラウザでダウンロードが終わったら、開いて入れます。"] = "Scan this QR code with the camera of a phone on the same Wi-Fi. When the browser has downloaded it, open it to install.",
            ["WeChat や QQ のスキャンでは開けません。スマホのカメラかブラウザで読み取ってください（下のアドレスをブラウザに打ち込んでも同じです）。"] = "Scanning in WeChat or QQ can't open it. Use the phone's camera or browser (or type the address below into the browser).",
            ["Windows のファイアウォールの確認が出たら「アクセスを許可する」を押してください。この画面を閉じると、スマホからは受け取れなくなります。"] = "If Windows Firewall asks, choose \"Allow access\". Once you close this window, the phone can no longer download it.",
            ["exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。下のアドレスをスマホのブラウザに打ち込んでください。"] = "{0} is in the same folder as the exe, so no QR code is shown (it may be a dangerous file someone placed). Type the address below into the phone's browser.",
            ["保存できませんでした："] = "Couldn't save: ",
            ["exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。"] = "{0} is in the same folder as the exe, so no QR code is shown (it may be a dangerous file someone placed).",
            ["リンクが正しくないので、QR コードを作れません。"] = "The link is not valid, so no QR code can be made.",
            ["自分のリンクの QR コード"] = "My link as a QR code",
            ["このコードはあなた専用です。ほかの人に見せたり、写真を撮らせたりしないでください。"] = "This code is only for you. Don't show it to others or let them take a photo of it.",
            ["Android のアプリを開いて「QR コードを読み取る」を押し、この QR コードを読み取ってください。"] = "Open the Android app, tap \"Scan QR code\" and scan this QR code.",
        };

        static readonly Dictionary<string, string> Ko = new Dictionary<string, string>
        {
            ["デバイスを管理…"] = "기기 관리…",
            ["デバイスを管理"] = "기기 관리",
            ["このリンクで使っているデバイス（上限 {0} 台）"] = "이 링크를 쓰는 기기(최대 {0}대)",
            ["このリンクで使っているデバイス（制限なし）"] = "이 링크를 쓰는 기기(제한 없음)",
            ["（このデバイス）"] = "(이 기기)",
            ["（外せません）"] = "(해제 불가)",
            ["このデバイスはいつでも外せます。ほかのデバイスは、最後に使ってから 1 日たったものだけ外せます（なくしたデバイスなど）。"] = "이 기기는 언제든 해제할 수 있습니다. 다른 기기는 마지막 사용 후 1일이 지난 것만 해제할 수 있습니다(잃어버린 기기 등).",
            ["選んだデバイスの登録を外す"] = "선택한 기기 등록 해제",
            ["閉じる"] = "닫기",
            ["読み込んでいます…"] = "불러오는 중…",
            ["一覧を読めませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。"] = "목록을 불러오지 못했습니다. 서버에 연결되지 않거나 서버 버전이 오래되었을 수 있습니다.",
            ["選んだデバイスの登録を外しますか？\n\n外したデバイスはつながらなくなり、空いた分をほかのデバイスで使えます。"] = "선택한 기기의 등록을 해제할까요?\n\n해제한 기기는 연결할 수 없게 되고, 빈 자리를 다른 기기에서 쓸 수 있습니다.",
            ["選んだデバイスの登録を外しました。"] = "선택한 기기의 등록을 해제했습니다.",
            ["（まだありません）"] = "(아직 없음)",
            ["キャンセル"] = "취소",
            ["このリンクは、ほかのデバイスで使われています（上限 {0} 台）。使わなくなったデバイスを選んで外すと、このデバイスで使えます。\n最後に使ってから 1 日たっていないデバイスは外せません。"] = "이 링크는 다른 기기에서 사용 중입니다(최대 {0}대). 더 이상 쓰지 않는 기기를 골라 제거하면 이 기기에서 쓸 수 있습니다.\n최근 1일 안에 쓴 기기는 제거할 수 없습니다.",
            ["外してこのデバイスで使う"] = "제거하고 이 기기에서 사용",
            ["最後に使った：{0}"] = "마지막 사용: {0}",
            ["{0} 分前"] = "{0}분 전",
            ["{0} 時間前"] = "{0}시간 전",
            ["{0} 日前"] = "{0}일 전",
            ["まだ使っていない"] = "아직 사용 안 함",
            ["（1 日以内に使っているので外せません）"] = "(1일 안에 사용해서 제거할 수 없음)",
            ["そのデバイスは 1 日以内に使われているので外せませんでした。"] = "그 기기는 1일 안에 사용되어 제거하지 못했습니다.",
            ["このデバイスの登録を外す…"] = "이 기기 등록 해제…",
            ["このデバイスの登録を外しますか？\n\n外すと、このデバイスではつながらなくなり、空いた分をほかのデバイスで使えます（このデバイスでまた「接続」を押すと、空きがあれば登録し直します）。"] = "이 기기의 등록을 해제할까요?\n\n해제하면 이 기기로는 연결할 수 없게 되고, 빈 자리를 다른 기기에서 쓸 수 있습니다(이 기기에서 다시 \"연결\"을 누르면 자리가 있을 때 다시 등록합니다).",
            ["このデバイスの登録を外しました。ほかのデバイスで、同じリンクを使えます。"] = "이 기기의 등록을 해제했습니다. 다른 기기에서 같은 링크를 쓸 수 있습니다.",
            ["登録を外せませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。少したってからもう一度試してください。"] = "등록을 해제하지 못했습니다. 서버에 연결되지 않거나 서버 버전이 오래되었을 수 있습니다. 잠시 후 다시 시도해 주세요.",
            ["このリンクで登録できるデバイスの上限（{0} 台）に達しました。使っていないデバイスのアプリで「このデバイスの登録を外す」を選ぶか、管理者に登録の解除を依頼してください。"] = "이 링크의 기기 등록 한도({0}대)에 도달했습니다. 사용하지 않는 기기에서 \"이 기기 등록 해제\"를 선택하거나 관리자에게 등록 해제를 요청해 주세요.",
            ["デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度つないでください。"] = "기기 등록과 해제가 너무 많아 잠시 요청을 처리할 수 없습니다. 1시간쯤 뒤에 다시 연결해 주세요.",
            ["デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度試してください。"] = "기기 등록과 해제가 너무 많아 잠시 요청을 처리할 수 없습니다. 1시간쯤 뒤에 다시 시도해 주세요.",
            ["Riftgate"] = "Riftgate",
            ["● 未接続"] = "● 연결 안 됨",
            ["● 接続中…"] = "● 연결 중…",
            ["● 接続しています"] = "● 연결됨",
            ["● つながりません"] = "● 연결 실패",
            ["管理者から受け取ったリンクを貼り付けてください："] = "관리자가 제공한 링크를 붙여 넣으세요:",
            ["保存"] = "저장",
            ["リンクを変える"] = "링크 바꾸기",
            ["接続"] = "연결",
            ["切断"] = "연결 끊기",
            ["Windows の起動時に自動で接続"] = "Windows 시작 시 자동 연결",
            ["ログ"] = "로그",
            ["ゲーム動画（yt-dlp）：通常"] = "게임 동영상(yt-dlp): 보통",
            ["ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}"] = "게임 동영상(yt-dlp): 관리자 자택 회선, {0} 남음",
            ["ゲーム動画（yt-dlp）：送っています…"] = "게임 동영상(yt-dlp): 보내는 중…",
            ["ゲーム動画（yt-dlp）：順番待ち {0} 番、10 分以内"] = "게임 동영상(yt-dlp): 대기 {0}번, 10분 이내",
            ["ゲーム動画（yt-dlp）：管理者の家の回線、残り {0}（順番待ちあり）"] = "게임 동영상(yt-dlp): 관리자 자택 회선, {0} 남음(대기 중인 사용자 있음)",
            ["ゲーム動画（yt-dlp）：切替中 {0}（1 分ほど）"] = "게임 동영상(yt-dlp): 전환 중 {0}(약 1분)",
            ["ゲーム動画（yt-dlp）：管理者の PC がオフラインです"] = "게임 동영상(yt-dlp): 관리자 PC가 오프라인입니다",
            ["{0} 時間"] = "{0}시간",
            ["{0} 分"] = "{0}분",
            ["管理者の家の回線を使う：{0}"] = "관리자 자택 회선 사용: {0}",
            ["通常に戻す"] = "보통으로 되돌리기",
            ["この 1 時間に、あと {0} 回切り替えられます"] = "이번 1시간 동안 {0}번 더 바꿀 수 있습니다",
            ["切り替えの回数を使い切りました（{0}後にまた使えます）"] = "바꿀 수 있는 횟수를 다 썼습니다({0} 후에 다시 사용 가능)",
            ["切り替え中です。終わるまでお待ちください"] = "전환 중입니다. 끝날 때까지 기다려 주세요",
            ["「全部のアプリを通す」のときだけ効きます（VRChat の中の動画・yt-dlp）"] = "전역 모드에서만 적용됩니다(VRChat 안 동영상・yt-dlp)",
            ["切り替えられませんでした。しばらくしてからもう一度お試しください。"] = "바꾸지 못했습니다. 잠시 후 다시 시도해 주세요.",
            ["開く"] = "열기",
            ["終了"] = "종료",
            ["ブラウザだけが中継を通ります（YouTube など）。"] = "연결되어 바로 사용할 수 있습니다.",
            ["中国のサイトは中継を通さず、そのままつながります。"] = "창을 닫아도 오른쪽 아래에서 계속 동작합니다.",
            ["ウィンドウを閉じても、右下で動き続けます。"] = "창을 닫아도 오른쪽 아래에서 계속 동작합니다.",
            ["ボタンを押すとつながります。"] = "버튼을 누르면 연결됩니다.",
            ["サーバーに接続できませんでした。管理者に稼働状況の確認を依頼してください。"] = "서버에 연결하지 못했습니다. 관리자에게 작동 상태를 확인해 달라고 요청해 주세요.",
            ["サーバーに接続できません。サーバーが停止したか、IP アドレスが変わった可能性があります。管理者に確認してください。"] = "서버에 연결할 수 없습니다. 서버가 중지되었거나 IP 주소가 변경되었을 수 있습니다. 관리자에게 확인해 주세요.",
            ["サーバーには到達しましたが、接続が拒否されました。リンクが古い可能性があります。管理者に新しいリンクを依頼してください。"] = "서버에 도달했지만 연결이 거부되었습니다. 링크가 오래되었을 수 있습니다. 관리자에게 새 링크를 요청해 주세요.",
            ["サーバーには届きましたが、断られました。今月の上限に達したのかもしれません（来月に戻ります）。"] = "서버에는 닿았지만 거절되었습니다. 이번 달 한도에 도달했을 수 있습니다(다음 달에 돌아옵니다).",
            ["サーバーが新しくなったので、自動で切り替えました。"] = "서버가 새로 바뀌어서 자동으로 전환했습니다.",
            ["明るい画面にする"] = "밝은 화면으로",
            ["暗い画面にする"] = "어두운 화면으로",
            ["右クリック：Windows の設定に合わせる"] = "오른쪽 클릭: Windows 설정 따르기",
            ["Windows の設定に合わせる"] = "Windows 설정 따르기",
            ["明るい画面"] = "밝은 화면",
            ["暗い画面"] = "어두운 화면",
            ["リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"] = "링크가 올바르지 않습니다(riftgate:// 또는 vless://로 시작하는 링크를 붙여 넣으세요).",
            ["中継先："] = "연결: ",
            ["遅延："] = "지연: ",
            ["今の速さ："] = "현재 속도: ",
            ["右下のアイコンで動き続けています。終了するときはアイコンを右クリック →「終了」。"] = "오른쪽 아래 아이콘으로 계속 동작합니다. 끝내려면 아이콘을 오른쪽 클릭 → \"종료\".",
            ["切断して終了しますか？"] = "연결을 끊고 종료할까요?",
            ["前回、正しく終了しなかったので、Windows のプロキシ設定を元に戻しました。"] = "지난번에 정상적으로 종료되지 않아 네트워크 설정을 원래대로 되돌렸습니다.",
            ["Riftgate はもう起動しています。"] = "Riftgate가 이미 실행 중입니다.",
            ["管理者として動いている間は更新できません。いったん終了して開き直すと、新しい版を確かめます。"] = "관리자로 실행 중에는 업데이트할 수 없습니다. 종료한 뒤 다시 열면 새 버전을 확인합니다.",
            ["自動起動の設定に失敗しました。"] = "자동 시작 설정에 실패했습니다.",
            ["速度テスト"] = "속도 테스트",
            ["測っています…（20 秒ほど）"] = "측정 중…(약 20초)",
            ["VPS まで"] = "서버까지",
            ["YouTube まで"] = "사이트까지",
            ["下り"] = "다운로드",
            ["測れませんでした"] = "측정 실패",
            ["結果をコピー"] = "결과 복사",
            ["コピーしました"] = "복사했습니다",
            ["全部のアプリを通す（ゲーム動画も。要管理者権限）"] = "전역 모드(게임 동영상 포함, 관리자 권한)",
            ["PC の全部のアプリ（Discord など）が中継を通ります。"] = "PC의 모든 프로그램이 연결되었습니다.",
            ["Windows の管理者権限が許可されなかったため、全局モードでは接続できませんでした。"] = "Windows 관리자 권한이 승인되지 않아 전역 모드로 연결할 수 없었습니다.",
            ["全局モードを開始できませんでした。ログを確認してください。"] = "전역 모드를 시작하지 못했습니다. 로그를 확인해 주세요.",
            ["このリンクはアップデートに対応していません。管理者に新しいリンクを依頼してください。"] = "이 링크는 업데이트를 지원하지 않습니다. 관리자에게 새 링크를 요청해 주세요.",
            ["別の Windows アカウントで起動したため、全局モードは使えません。現在の Windows アカウントに管理者権限が必要です。"] = "다른 Windows 관리자 계정으로 실행되어 전역 모드를 사용할 수 없습니다. 현재 로그인한 Windows 계정에 관리자 권한이 있어야 합니다.",
            ["● 更新を確認しています…"] = "● 업데이트 확인 중…",
            ["● 新しい版に更新しています…"] = "● 업데이트 중…",
            ["少し時間がかかります。"] = "잠시 시간이 걸립니다.",
            ["● 更新が必要です"] = "● 업데이트 필요",
            ["新しい版があります。更新しないと使えません。"] = "새 버전이 있습니다. 업데이트해야 사용할 수 있습니다.",
            ["更新"] = "업데이트",
            ["今月の使用量："] = "이번 달 사용량: ",
            ["（{0} 時点）"] = " ({0} 기준)",
            ["アップデート"] = "업데이트 확인",
            ["アップデート（新しい版あり）"] = "업데이트(새 버전 있음)",
            ["確認しています…"] = "확인 중…",
            ["最新版です"] = "최신 버전입니다",
            ["新しい版を確認できませんでした。サーバーにつながるか確かめてください。"] = "새 버전을 확인하지 못했습니다. 연결되는지 확인해 주세요.",
            ["新しい版をダウンロードできませんでした。"] = "새 버전을 내려받지 못했습니다.",
            ["新しい版に更新します。いったん切断して、自動でつなぎ直します。"] = "새 버전으로 업데이트합니다. 잠시 연결을 끊고 자동으로 다시 연결합니다.",
            ["新しい版に更新します。"] = "새 버전으로 업데이트합니다.",
            ["更新に失敗しました。"] = "업데이트에 실패했습니다.",
            ["前の版に戻す"] = "이전 버전으로 되돌리기",
            ["前の版に戻します。"] = "이전 버전으로 되돌립니다.",
            ["今の版："] = "현재 버전: ",
            ["新しい版："] = "새 버전: ",
            ["台数の引き上げを申請…"] = "기기 수 증가 요청…",
            ["デバイス数の上限が {0} 台に引き上げられました。"] = "기기 수가 {0}대로 늘었습니다.",
            ["デバイス数の上限が解除されました。"] = "기기 수 제한이 없어졌습니다.",
            ["台数の引き上げ申請は承認されませんでした。"] = "기기 수를 늘려 달라는 요청이 거절되었습니다.",
            ["上限を {0} 台に引き上げる申請を送信しました。回答待ちです。"] = "{0}대로 늘려 달라고 요청했습니다. 답을 기다리는 중입니다.",
            ["申請を送信しました。管理者の回答は、この画面と通知に表示されます。"] = "요청을 보냈습니다. 관리자의 응답은 이 화면과 알림에 표시됩니다.",
            ["管理者が許可していないため、台数の引き上げを申請できません。"] = "관리자가 허용하지 않아 기기 수 증가를 요청할 수 없습니다.",
            ["申請を送信できませんでした。サーバーに接続できない可能性があります。しばらくしてからもう一度お試しください。"] = "요청을 보내지 못했습니다. 서버에 연결할 수 없을 수 있습니다. 잠시 후 다시 시도해 주세요.",
            ["台数の引き上げを申請"] = "기기 수 증가 요청",
            ["希望するデバイス数の上限を選んでください。\n現在の上限：{0} 台\n引き上げるかどうかは管理者が決めます。"] = "원하는 기기 수 한도를 선택하세요.\n현재 한도: {0}대\n늘릴지는 관리자가 결정합니다.",
            ["{0} 台"] = "{0}대",
            ["申請する"] = "요청",
            ["デバイス数の上限を {0} 台に引き上げるよう管理者に申請しました。承認されたら、もう一度「接続」を押してください。"] = "관리자에게 기기 한도를 {0}대로 늘려 달라고 요청했습니다. 승인되면 \"연결\"을 다시 누르세요.",
            ["Android で使う"] = "Android에서 사용",
            ["Android のスマホやタブレットでも使えます。① アプリを入れてから、② 自分のリンクをアプリで読み取ってください。"] = "Android 휴대폰이나 태블릿에서도 쓸 수 있습니다. ① 앱을 설치한 뒤 ② 앱으로 내 링크를 스캔하세요.",
            ["① アプリを入れる"] = "① 앱 설치",
            ["Android 版を受け取っています…"] = "Android 앱을 받는 중…",
            ["PC に保存…"] = "PC에 저장…",
            ["保存した APK を USB ケーブルや QQ などでスマホに送り、開いて入れることもできます。"] = "저장한 APK를 USB 케이블이나 메신저로 휴대폰에 보내 열어서 설치할 수도 있습니다.",
            ["② 自分のリンクを読み取る"] = "② 내 링크 스캔",
            ["アプリを開いて「QR コードを読み取る」を押し、この PC に出した QR コードを読み取ります。"] = "앱을 열고 \"QR 코드 스캔\"을 눌러 이 PC에 나온 QR 코드를 스캔합니다.",
            ["自分のリンクの QR コードを表示…"] = "내 링크 QR 코드 보기…",
            ["Android 版を受け取っています… {0} / {1} MB"] = "Android 앱을 받는 중… {0} / {1} MB",
            ["Android 版を取得できませんでした。サーバーに接続できないか、管理者の Riftgate が古い可能性があります。しばらくしてから開き直してください。"] = "Android 앱을 받지 못했습니다. 서버에 연결할 수 없거나 관리자의 Riftgate 버전이 오래되었을 수 있습니다. 잠시 후 이 창을 다시 열어 주세요.",
            ["Wi-Fi や有線のネットワークが見つからないので、QR コードでは渡せません。「PC に保存」を使ってください。"] = "Wi-Fi나 유선 네트워크를 찾지 못해 QR 코드로 넘길 수 없습니다. \"PC에 저장\"을 쓰세요.",
            ["スマホに渡す窓口を開けませんでした。「PC に保存」を使ってください。"] = "휴대폰으로 넘기는 창구를 열지 못했습니다. \"PC에 저장\"을 쓰세요.",
            ["同じ Wi-Fi につないだスマホのカメラで、この QR コードを読み取ってください。ブラウザでダウンロードが終わったら、開いて入れます。"] = "같은 Wi-Fi에 연결된 휴대폰 카메라로 이 QR 코드를 스캔하세요. 브라우저에서 다운로드가 끝나면 열어서 설치합니다.",
            ["WeChat や QQ のスキャンでは開けません。スマホのカメラかブラウザで読み取ってください（下のアドレスをブラウザに打ち込んでも同じです）。"] = "WeChat이나 QQ 스캔으로는 열리지 않습니다. 휴대폰 카메라나 브라우저로 스캔하세요(아래 주소를 브라우저에 입력해도 됩니다).",
            ["Windows のファイアウォールの確認が出たら「アクセスを許可する」を押してください。この画面を閉じると、スマホからは受け取れなくなります。"] = "Windows 방화벽 확인이 나오면 \"액세스 허용\"을 누르세요. 이 창을 닫으면 휴대폰에서 더 이상 받을 수 없습니다.",
            ["exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。下のアドレスをスマホのブラウザに打ち込んでください。"] = "exe와 같은 폴더에 {0}이(가) 있어서 QR 코드를 보여 줄 수 없습니다(누군가 둔 위험한 파일일 수 있습니다). 아래 주소를 휴대폰 브라우저에 입력하세요.",
            ["保存できませんでした："] = "저장하지 못했습니다: ",
            ["exe と同じフォルダに {0} があるため、QR コードを出せません（だれかが置いた危ないファイルかもしれません）。"] = "exe와 같은 폴더에 {0}이(가) 있어서 QR 코드를 보여 줄 수 없습니다(누군가 둔 위험한 파일일 수 있습니다).",
            ["リンクが正しくないので、QR コードを作れません。"] = "링크가 올바르지 않아 QR 코드를 만들 수 없습니다.",
            ["自分のリンクの QR コード"] = "내 링크 QR 코드",
            ["このコードはあなた専用です。ほかの人に見せたり、写真を撮らせたりしないでください。"] = "이 코드는 나만 쓰는 것입니다. 다른 사람에게 보여 주거나 사진을 찍게 하지 마세요.",
            ["Android のアプリを開いて「QR コードを読み取る」を押し、この QR コードを読み取ってください。"] = "Android 앱을 열고 \"QR 코드 스캔\"을 눌러 이 QR 코드를 스캔하세요.",
        };

        // 表示する言語："ja"（日本語。キーそのもの）・"zh"・"en"・"ko"
        public static readonly string[] Langs = { "ja", "zh", "en", "ko" };
        public static readonly string[] LangNames = { "日本語", "中文", "English", "한국어" };

        public static string T(string ja)
        {
            var d = Lang == "zh" ? Zh : Lang == "en" ? En : Lang == "ko" ? Ko : null;
            return d != null && d.TryGetValue(ja, out var s) ? s : ja;
        }

        // Windows の表示言語に合わせる（日本語・韓国語・英語以外は中文）
        public static string DefaultLang()
        {
            var n = CultureInfo.CurrentUICulture.Name;
            if (n.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return "ja";
            if (n.StartsWith("ko", StringComparison.OrdinalIgnoreCase)) return "ko";
            if (n.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return "en";
            return "zh";
        }

        public static string FontName => Lang == "zh" ? "Microsoft YaHei UI" : Lang == "ko" ? "Malgun Gothic" : Lang == "en" ? "Segoe UI" : "Yu Gothic UI";
    }

    // ---------- 暗号化リンク（riftgate://…）を元の vless:// に戻す ----------
    // ホストの Riftgate が作る。WeChat などの自動チェックに vless:// や IP が見えないようにするためのもの（難読化）
    static class LinkCrypt
    {
        public const string Scheme = "riftgate://";
        internal static readonly byte[] EncKey = { 0x1F, 0x4D, 0xD7, 0xD9, 0x87, 0xB7, 0x4D, 0x87, 0xE9, 0xED, 0xFA, 0x66, 0xC7, 0xA8, 0x1D, 0xD0, 0xA3, 0x66, 0x24, 0x0C, 0x24, 0xF7, 0x90, 0xFA, 0xCC, 0x03, 0x40, 0x6F, 0x5F, 0x72, 0xB7, 0xCC };
        internal static readonly byte[] MacKey = { 0x2D, 0x8A, 0x8B, 0x30, 0x11, 0x1F, 0x1F, 0x39, 0xFD, 0x23, 0xE9, 0x30, 0xDC, 0x63, 0x8A, 0x13, 0xD9, 0x13, 0x83, 0x2C, 0x10, 0x2A, 0x11, 0x15, 0x28, 0x4F, 0x28, 0xF0, 0xA3, 0xEB, 0x88, 0x82 };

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

    class DeviceReg { public string Id, Video, Key; }

    // サーバーの返事（デバイスの登録）
    class ActResult
    {
        public string Id, Video; public bool Unlimited, Full; public int Max;
        public bool MoreOk;                                       // 台数がいっぱいのとき：台数を増やすよう頼める（ホストが許可している）
        public bool Busy;                                         // 登録や削除が 1 時間に 6 回を超えたので、サーバーが今は受け付けない
        public DateTime? Now;                                     // サーバーの今の時刻（「何日前」をサーバーの時計で数える）
        public List<DevInfo> Devices = new List<DevInfo>();       // 台数がいっぱいのとき：このリンクを使っているデバイス
    }
    // 台数がいっぱいのときに見せる、このリンクを使っているデバイス（H は一覧の印。デバイスの ID そのものは見せない）
    class DevInfo
    {
        public string H, Kind, Ipc, Ipcc; public DateTime? Seen, Added; public bool Idle;
        // 画面に出す種類の名前（vr は Android の VR ヘッドセット）
        public string KindName => Kind == "android" ? "Android" : Kind == "vr" ? "VR" : "Windows";
    }   // Ipc：サーバーが送り元の IP で決めた、中国か（cn / other / null）。Ipcc：その IP の国のコード

    // ---------- 友達からもらうリンク ----------
    class VlessLink
    {
        public string Id, Host, Flow, Sni, Fp, Pbk, Sid, Name, Security, Type;
        public string Rk;   // 更新の署名を確かめる公開鍵（無ければ、アップデートは使えない）
        public int Port;
        static readonly string[] Fingerprints = { "chrome", "firefox", "safari", "edge", "ios", "android", "random", "randomized", "360", "qq" };

        // 中継サーバーを IP に置き換えた写し（全局モードでは、つなぐ前に名前解決しておく。TUN の DNS を通って輪にならないように）
        public VlessLink WithHost(string ip) { var c = (VlessLink)MemberwiseClone(); c.Host = ip; return c; }
        // つなぐときの ID（登録したデバイス専用の ID）に変えた写し。リンクの ID（招待の鍵）は、使用量などを聞くときに使う
        public VlessLink WithId(string id) { var c = (VlessLink)MemberwiseClone(); c.Id = id; return c; }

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
        internal const string TunName = "Riftgate";
        const string TunGateway = "198.18.0.1/30";    // 仮想ネットワークカードのアドレス（家の LAN とぶつかりにくい範囲）
        const string TunDns = "198.18.0.2";           // Windows の DNS をここに向け、Xray が中継の先で名前解決する
        const string TunGateway6 = "fdfe:dcba:9876::1/126";   // IPv6 も TUN に入れて止めるためのアドレス

        // 埋め込んだ xray.exe・地図データ（管理者のときは wintun.dll も）を展開する（中身が違えば上書き）
        public static void Ensure()
        {
            if (Admin.IsElevated) SecureInstall.PrepareBin();
            Directory.CreateDirectory(Dir);
            foreach (var old in Directory.GetFiles(Dir, "*.old-*")) try { File.Delete(old); } catch { }   // 前に入れ替えたときにどかしたもの
            var names = new List<string> { "xray.exe", "geoip.dat", "geosite.dat" };
            if (Admin.IsElevated) names.Add("wintun.dll");
            // 「名前 SHA256」の一覧（build.ps1 が作る）。中身が同じなら、広げずに済ませる
            var sums = Encoding.ASCII.GetString(Resource("bin.sha256.txt")).Split('\n').Select(x => x.Trim().Split(' ')).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
            foreach (var name in names)
            {
                var path = Path.Combine(Dir, name);
                if (File.Exists(path) && Sha(File.ReadAllBytes(path)) == sums[name]) continue;
                byte[] bytes;
                using (var gz = new System.IO.Compression.GZipStream(new MemoryStream(Resource("bin." + name + ".gz")), System.IO.Compression.CompressionMode.Decompress))
                using (var m = new MemoryStream()) { gz.CopyTo(m); bytes = m.ToArray(); }
                if (Sha(bytes) != sums[name]) throw new InvalidDataException(name);
                KillStale();
                // 使われていて上書きできないとき（ほかの人のログオンで動いているなど）も入れ替えられるよう、名前を変えてどかしてから置く
                var tmp = path + ".new";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(path)) File.Move(path, path + ".old-" + Guid.NewGuid().ToString("N"));
                File.Move(tmp, path);
            }
        }

        static byte[] Resource(string name)
        {
            using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var m = new MemoryStream()) { st.CopyTo(m); return m.ToArray(); }
        }

        static string Sha(byte[] b) { using (var s = SHA256.Create()) return Convert.ToBase64String(s.ComputeHash(b)); }

        public static void KillStale()
        {
            foreach (var p in Process.GetProcessesByName("xray"))
            {
                // 同じ Windows のログオン（セッション）のものだけ（ほかの人が使っている最中の Xray は止めない）
                try { if (p.SessionId == Process.GetCurrentProcess().SessionId && string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); } }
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
        // 動画用の ID で送るアプリとサイト（ホストが決める。最初は VRChat・yt-dlp と YouTube）
        public static readonly string[] DefaultApps = { "VRChat.exe", "yt-dlp.exe" };
        public static readonly string[] DefaultSites = { "youtube.com", "youtu.be", "youtube-nocookie.com", "googlevideo.com", "ytimg.com", "ggpht.com", "youtubei.googleapis.com", "youtube.googleapis.com" };
        public static bool ValidSite(string s) => s != null && s.Length <= 253 &&
            System.Text.RegularExpressions.Regex.IsMatch(s, @"^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]$");
        public static bool ValidApp(string s) => s != null && s.Length <= 64 &&
            System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-Za-z0-9][A-Za-z0-9 _.()+-]{0,59}\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        static string[] AppsOrDefault(IList<string> a) => a != null && a.Count > 0 && a.Count <= 30 && a.All(ValidApp) ? a.ToArray() : DefaultApps;
        static string[] SitesOrDefault(IList<string> a) => a != null && a.Count > 0 && a.Count <= 50 && a.All(ValidSite) ? a.ToArray() : DefaultSites;

        static List<object> VideoOutbound(VlessLink l, string videoUuid) =>
            Guid.TryParse(videoUuid, out var g) && g.ToString() != l.Id ? new List<object> { Proxy(l, "proxy-video", g.ToString()) } : new List<object>();

        static List<object> VideoRule(string videoUuid, IList<string> apps, IList<string> sites) =>
            Guid.TryParse(videoUuid, out _)
                ? new List<object> { D("process", AppsOrDefault(apps), "domain", SitesOrDefault(sites).Select(d => "domain:" + d).ToArray(), "outboundTag", "proxy-video") }
                : new List<object>();

        static object HttpIn(int httpPort) => D("tag", "http", "listen", "127.0.0.1", "port", httpPort, "protocol", "http",
            "sniffing", D("enabled", true, "destOverride", new[] { "http", "tls" }, "routeOnly", true));

        // 中国のサイトと家の中の通信は中継を通さない（速いし、中継の通信量も減らない）
        // ゲーム（VRChat）の通信先。中継を通さず直接つなぐ（本人の加速器が効くように。中継の通信量も減らない）
        static readonly string[] GameDomains = { "vrchat.com", "vrchat.cloud", "vrchat.net", "vrcdn.cloud", "vrcdn.live", "vrcdn.video", "exitgames.com", "photonengine.io", "photonengine.com" };
        // Windows のプロキシ設定の「プロキシを使わない宛先」用（末尾は ;）
        public static string GameBypassHosts => BypassHosts(GameDomains);
        static string BypassHosts(string[] domains) => string.Concat(domains.Select(d => d + ";*." + d + ";"));

        // 中継を通すと開けないサイト。どの国の決まりでも、両方のモードで直接つなぐ（Android の XrayConfig.kt の DIRECT_SITES と同じに保つ）
        static readonly string[] DirectSites = { "avtrdb.com" };
        public static string DirectBypassHosts => BypassHosts(DirectSites);
        static object DirectSitesRule() => D("domain", DirectSites.Select(d => "domain:" + d).ToArray(), "outboundTag", "direct");

        // QQ・WeChat などは、必ず本人の本当の IP から出す（日本の IP から見えると、いつもと違う場所からのログインとして怪しまれるため）。
        // exe の名前は大文字・小文字を区別するので、よくある書き方を並べる
        static readonly string[] RealIpApps =
        {
            "QQ.exe", "qq.exe", "QQProtect.exe", "TIM.exe", "QQNT.exe",
            "WeChat.exe", "Weixin.exe", "WeChatAppEx.exe", "WeChatOCR.exe", "WeChatPlayer.exe", "WXWork.exe", "wechat.exe", "weixin.exe",
        };

        // ゲームの加速器が自分のサーバーへ送る通信。全局モードでも中継を通さず直接出す（どの国の決まりでも）。
        // 中継を通すと、加速器の近道が大阪を回る遠回りになる（UU で CS2 のシンガポールが 61 ms → 148 ms になった）。
        // ほかの加速器は、ぶつかったときにタスクマネージャーで見た名前を足す
        static readonly string[] AcceleratorApps = { "uu.exe", "UU.exe", "Uu.exe" };

        static readonly object[] CnDirect =
        {
            D("process", RealIpApps, "outboundTag", "direct"),
            D("domain", new[] { "geosite:tencent" }, "outboundTag", "direct"),
            D("domain", new[] { "geosite:cn", "geosite:private" }, "outboundTag", "direct"),
            D("ip", new[] { "geoip:cn", "geoip:private" }, "outboundTag", "direct"),
            // ゲームの通信先は、ここでは直接つながない（Riftgate が直接つなぐと加速器が効かず、中国からは止まることがある）。
            // Windows の「プロキシを使わない宛先」でゲーム本体に直接つながせ、それでも来たものは中継を通す
        };

        // 全部中継：家の中（LAN）だけ直接。ほかは全部中継を通す
        static readonly object[] LanDirect =
        {
            D("domain", new[] { "geosite:private" }, "outboundTag", "direct"),
            D("ip", new[] { "geoip:private" }, "outboundTag", "direct"),
        };

        // ロシア・イラン：アプリに入っている一覧（その国のサイト・銀行・役所・支払い）と、その国の IP は直接
        static readonly object[] RuDirect =
        {
            D("domain", new[] { "geosite:category-ru", "geosite:category-gov-ru", "geosite:category-bank-ru", "geosite:located-in-ru", "geosite:tld-ru",
                                "domain:ru", "domain:su", "domain:xn--p1ai", "geosite:private" }, "outboundTag", "direct"),
            D("ip", new[] { "geoip:ru", "geoip:private" }, "outboundTag", "direct"),
        };
        static readonly object[] IrDirect =
        {
            D("domain", new[] { "geosite:category-ir", "geosite:category-bank-ir", "geosite:category-gov-ir", "geosite:category-payment-ir", "geosite:located-in-ir",
                                "domain:ir", "geosite:private" }, "outboundTag", "direct"),
            D("ip", new[] { "geoip:ir", "geoip:private" }, "outboundTag", "direct"),
        };

        // 友達がいる国のサイトは中継を通さない（銀行・役所・買い物などが、いつもの国の IP から見えるように）。
        // place：国のコード（"" = 全部中継）。ほかの国は、その国のドメイン（.jp など）と、サーバーから受け取ったその国の IP の範囲
        static object[] PlaceDirect(string place, IList<string> countryIps)
        {
            if (place == "CN") return CnDirect;
            if (place == "RU") return RuDirect;
            if (place == "IR") return IrDirect;
            if (!Place.IsCode(place)) return LanDirect;
            // .io・.tv・.me などは国に関係なく世界中で使われるので、国のドメインとしては直接にしない（その国の IP の範囲だけ）
            var generic = new[] { "AC", "AD", "AI", "AM", "AS", "BZ", "CC", "CD", "CO", "CX", "DJ", "FM", "GG", "GL", "IM", "IO", "IS", "LA", "LI", "LY", "MD", "ME", "MS", "MU", "NU", "PW", "SC", "SH", "SO", "ST", "SU", "TK", "TO", "TV", "VC", "VG", "WS" };
            var tld = Array.IndexOf(generic, place) >= 0 ? new string[0] : place == "GB" ? new[] { "domain:uk", "domain:gb" } : new[] { "domain:" + place.ToLowerInvariant() };
            var ips = new List<string>(countryIps ?? new string[0]) { "geoip:private" };
            return new object[]
            {
                D("domain", tld.Concat(new[] { "geosite:private" }).ToArray(), "outboundTag", "direct"),
                D("ip", ips.ToArray(), "outboundTag", "direct"),
            };
        }

        // ふつうのモード：Windows のプロキシ設定に従うアプリ（ブラウザなど）だけ
        // place：友達がいる国（Place.Decide で決める。その国のサイトは直接。中国はさらに QQ・WeChat も）。countryIps：その国の IP の範囲（中国・ロシア・イラン以外）
        // 今の速さを出すための数え方：Xray が出口ごとに通信量を数え、この PC の中（127.0.0.1）だけで聞ける窓口で教える。
        // 窓口は数を読む機能（StatsService）だけ（設定を変える機能は開かない）。apiPort が 0 なら付けない
        static Dictionary<string, object> WithStats(Dictionary<string, object> cfg, int apiPort)
        {
            if (apiPort <= 0) return cfg;
            cfg["stats"] = D();
            cfg["api"] = D("tag", "api", "listen", "127.0.0.1:" + apiPort, "services", new[] { "StatsService" });
            cfg["policy"] = D("system", D("statsOutboundUplink", true, "statsOutboundDownlink", true));
            return cfg;
        }

        public static string Config(VlessLink l, int httpPort, int socksPort, string videoUuid = null, IList<string> apps = null, IList<string> sites = null, string place = "CN", IList<string> countryIps = null, int apiPort = 0)
        {
            var outbounds = new List<object> { Proxy(l), D("tag", "direct", "protocol", "freedom"), D("tag", "block", "protocol", "blackhole") };
            outbounds.AddRange(VideoOutbound(l, videoUuid));
            var rules = VideoRule(videoUuid, apps, sites);
            rules.Add(DirectSitesRule());
            rules.AddRange(PlaceDirect(place, countryIps));
            return Json.Write(WithStats(D(
                "log", D("loglevel", "error", "access", "none"),
                "inbounds", new[]
                {
                    HttpIn(httpPort),
                    D("tag", "socks", "listen", "127.0.0.1", "port", socksPort, "protocol", "socks", "settings", D("udp", true),
                      "sniffing", D("enabled", true, "destOverride", new[] { "http", "tls", "quic" }, "routeOnly", true)),
                },
                "outbounds", outbounds,
                // サイト名をこの PC で名前解決しない（AsIs）：見ようとしているサイト名が、地元の DNS に漏れないように
                "routing", D("domainStrategy", "AsIs", "rules", rules)), apiPort));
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

        public static string TunConfig(VlessLink l, int httpPort, int leakLevel = 0, string videoUuid = null, IList<string> apps = null, IList<string> sites = null, string place = "CN", IList<string> countryIps = null, int apiPort = 0)
        {
            bool china = place == "CN";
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
                D("process", AcceleratorApps, "outboundTag", "direct"),
            };
            rules.AddRange(VideoRule(videoUuid, apps, sites));
            rules.Add(DirectSitesRule());
            rules.AddRange(PlaceDirect(place, countryIps));
            var outbounds = new List<object> { Proxy(l), D("tag", "direct", "protocol", "freedom", "settings", D("domainStrategy", "UseIPv4")),
                                               D("tag", "block", "protocol", "blackhole"), D("tag", "dns-out", "protocol", "dns") };
            outbounds.AddRange(VideoOutbound(l, videoUuid));
            var tunSettings = D("name", TunName, "desc", TunName, "MTU", 1500,
                                "gateway", new[] { TunGateway, TunGateway6 }, "DNS", new[] { TunDns },
                                "autoSystemRoutingTable", new[] { "0.0.0.0/0", "::/0" },
                                "autoOutboundsInterface", "auto");
            var leak = LeakLevels[Math.Max(0, Math.Min(LeakLevels.Length - 1, leakLevel))];
            if (leak != null) tunSettings["autoSystemWfpBlockLeak"] = leak;
            return Json.Write(WithStats(D(
                "log", D("loglevel", "error", "access", "none"),
                // 中国以外では、中国の DNS（223.5.5.5）は使わない
                "dns", D("tag", "dns-internal", "queryStrategy", "UseIPv4", "servers", china
                    ? new object[] { D("address", "223.5.5.5", "domains", new[] { "geosite:cn" }, "skipFallback", true), "1.1.1.1", "8.8.8.8" }
                    : new object[] { "1.1.1.1", "8.8.8.8" }),
                "inbounds", new object[]
                {
                    HttpIn(httpPort),   // 接続の確認と速度テスト用（この PC の中だけ）
                    D("tag", "tun", "protocol", "tun", "settings", tunSettings,
                      "sniffing", D("enabled", true, "destOverride", new[] { "http", "tls", "quic" }, "routeOnly", false)),
                },
                // 直接つなぐときの名前解決は Xray の DNS（中国のサイトは 223.5.5.5）で行う
                "outbounds", outbounds,
                "routing", D("domainStrategy", "AsIs", "rules", rules)), apiPort));
        }
    }

    // 友達がいる国を、このデバイスで決める（ホストが「自動」のとき）。決めた国のサイトは中継を通さない（銀行・役所・買い物などが、いつもの国の IP から見えるように）。
    // 間違えたときの損が大きいのは「規制のある国（中国・ロシア・イラン）にいるのに、その国と決めない」（QQ・WeChat・銀行などが日本の IP から見える）なので、迷ったらその国にする：
    //  1. サーバーが送り元の IP で中国と決めた → 中国
    //  2. 規制のある国にいる強い印（時間帯・Windows の地域が中国・ロシア・イラン）→ その国（IP がほかの国でも。その国の中でほかの VPN を使うと IP がほかの国になるため）
    //  3. Google・YouTube に直接（中継を通さず）つないでみる。どちらもつながらない → 中国（検閲のあるネットワーク）。IP がロシア・イランならその国
    //  4. つながる → サーバーが送り元の IP で決めた国。まだ無ければ Windows の「国または地域」の国（つないだ直後に IP で確かめ直す）。それも無ければ全部中継
    // 表示の言語・形式（簡体字中国語など）は使わない（その国の外で、その国の言葉の形式を使っている人を間違えるため）
    static class Place
    {
        [DllImport("kernel32.dll")] static extern int GetUserGeoID(int geoClass);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetGeoInfo(int location, int geoType, StringBuilder data, int length, ushort langId);

        public static bool IsCode(string c) => c != null && c.Length == 2 && c[0] >= 'A' && c[0] <= 'Z' && c[1] >= 'A' && c[1] <= 'Z';

        // hostPlace：ホストの設定（null / auto = 自動、none = 全部中継、国のコード）。last：前に決めた国。
        // ipc：サーバーが送り元の IP で決めた、中国か（cn / other / null）。ipcc：その IP の国のコード（null はまだ・わからない）
        // 戻り値：国のコード（"" = 全部中継）
        public static string Decide(string hostPlace, string last, string ipc, string ipcc, out string why)
        {
            if (hostPlace == "cn") hostPlace = "CN";   // 前の版の設定
            if (hostPlace == "other") hostPlace = "none";
            if (hostPlace == "none") { why = "host: none"; return ""; }
            if (IsCode(hostPlace)) { why = "host: " + hostPlace; return hostPlace; }
            if (ipc == "cn") { why = "auto: ip cn"; return "CN"; }
            var sign = CensoredSign(out var reason);
            if (sign != null) { why = "auto: " + reason + " " + sign; return sign; }
            // 中国かどうかは Xray の一覧（ipc）で決める（登録機関の一覧の CN は、中国の会社の海外の IP のことがある）
            string ipCode = IsCode(ipcc) && ipcc != "CN" ? ipcc : null;
            string ip = ipCode != null ? "ip " + ipCode + ", " : ipc == "other" ? "ip other, " : "";
            // 中継の仮想ネットワークカードが残っていると、Google に中継を通って届いてしまうので試さない。
            // 前が規制のある国でなければ IP の国にする（旅行・回線の切り替え。規制のある国と決めたものは崩さない＝前の答えのまま）
            if (TunUp())
            {
                bool lastCensored = last == "CN" || last == "RU" || last == "IR";
                if (ipCode != null && !lastCensored) { why = "auto: " + ip + "tun up"; return ipCode; }
                why = "auto: " + ip + "tun still up, keep last";
                return last ?? "";
            }
            bool open = GoogleDirect();   // ログは QQ などで送られることがあるので、サイト名は書かない
            if (!open) { why = "auto: " + ip + "probe failed"; return ipCode == "RU" || ipCode == "IR" ? ipCode : "CN"; }
            if (ipCode != null) { why = "auto: " + ip + "probe ok"; return ipCode; }
            var home = HomeCountry();
            if (home != null && home != "CN") { why = "auto: " + ip + "probe ok, windows region " + home; return home; }
            why = "auto: " + ip + "probe ok";
            return "";
        }

        // ホストに知らせる決め手の短い名前（ホストの「デバイス」一覧に出す。理由の文そのものは送らない）
        public static string Code(string why)
        {
            if (why == null) return "";
            if (why.StartsWith("host")) return "host";
            if (why.Contains(" ip ")) return "ip";
            if (why.Contains("timezone")) return "tz";
            if (why.Contains("region")) return "region";
            if (why.Contains("language")) return "lang";
            if (why.Contains("keep")) return "keep";
            if (why.Contains("probe")) return "probe";
            return "";
        }

        // 規制のある国（中国・ロシア・イラン）にいる強い印。表示の言語・形式は入れない（上の説明）
        static string CensoredSign(out string reason)
        {
            reason = "timezone";
            try
            {
                switch (TimeZoneInfo.Local.Id)
                {
                    case "China Standard Time": return "CN";
                    case "Iran Standard Time": return "IR";
                    case "Russian Standard Time": return "RU";   // モスクワ
                }
            }
            catch { }
            reason = "windows region";
            var home = HomeCountry();
            return home == "CN" || home == "RU" || home == "IR" ? home : null;
        }

        // Windows の設定の「国または地域」（JP など。わからなければ null）
        static string HomeCountry()
        {
            try
            {
                int id = GetUserGeoID(16);   // 16 = 国
                if (id <= 0) return null;
                var sb = new StringBuilder(8);
                if (GetGeoInfo(id, 4, sb, sb.Capacity, 0) <= 0) return null;   // 4 = 2 文字の国のコード
                var c = sb.ToString().ToUpperInvariant();
                return IsCode(c) ? c : null;
            }
            catch { return null; }
        }

        static bool TunUp()
        {
            try
            {
                return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                    (n.Name == "Riftgate" || n.Description.StartsWith("Riftgate")) && n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up);
            }
            catch { return false; }
        }

        // 直接（中継・Windows のプロキシを通さず）Google か YouTube につながるか。どちらも中国では止められている。
        // 一度の失敗（電波・混雑）で中国と間違えないよう、2 つを同時に試し、どちらもだめならもう一度試す
        public static bool GoogleDirect()
        {
            for (int round = 0; round < 2; round++)
            {
                if (round > 0) System.Threading.Thread.Sleep(1000);
                if (Net.FirstOk(() => Reach204("https://www.google.com/generate_204") ? 1 : -1,
                                () => Reach204("https://www.youtube.com/generate_204") ? 1 : -1) > 0) return true;
            }
            return false;
        }

        static bool Reach204(string url)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;
                req.Timeout = 4000;
                req.ReadWriteTimeout = 4000;
                req.KeepAlive = false;
                req.AllowAutoRedirect = false;
                using (var res = (HttpWebResponse)req.GetResponse()) return (int)res.StatusCode == 204;
            }
            catch { return false; }
        }
    }

    // 国ごとの IP の範囲（サーバーから受け取ったもの。中国・ロシア・イランはアプリの一覧を使うので要らない）
    static class CountryIps
    {
        // 管理者として動くときは、管理者だけのフォルダに置く（読むときは、無ければ自分のフォルダのものを読むだけ）
        static string File(string cc) => Path.Combine(Admin.IsElevated ? Paths.SecureRun : Paths.Data, "cc-" + cc + ".txt");
        static string UserFile(string cc) => Path.Combine(Paths.Data, "cc-" + cc + ".txt");

        // 形の正しい CIDR だけ。1 つでもおかしければ使わない
        public static List<string> Parse(string text)
        {
            var list = new List<string>();
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var s = raw.Trim();
                if (s.Length == 0) continue;
                int slash = s.IndexOf('/');
                // 広すぎる範囲（IPv4 は /8、IPv6 は /16 より広い）は受け取らない（サーバーも分けて送る。0.0.0.0/0 などで全部が直接にならないように）。
                // 数字以外の字・スコープ付きの IPv6（%）も受け取らない（Xray が読めずにつなげなくなるのを防ぐ）
                if (slash <= 0 || s.IndexOf('%') >= 0 || !System.Text.RegularExpressions.Regex.IsMatch(s, "^[0-9a-fA-F:.]+/[0-9]{1,3}$")
                    || !IPAddress.TryParse(s.Substring(0, slash), out var a) || !int.TryParse(s.Substring(slash + 1), out var p)) return null;
                bool v4 = a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
                if (p < (v4 ? 8 : 16) || p > (v4 ? 32 : 128) || !v4 && a.ScopeId != 0) return null;
                if (v4 && !System.Text.RegularExpressions.Regex.IsMatch(s, @"^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}/")) return null;   // 頭に 0 の付いた数は受け取らない
                list.Add(a + "/" + p);
                if (list.Count > 100000) return null;
            }
            return list.Count > 0 ? list : null;
        }

        public static void Save(string cc, List<string> list)
        {
            XrayProcess.PrepareConfigDir();
            var tmp = File(cc) + ".tmp";
            System.IO.File.WriteAllText(tmp, string.Join("\n", list) + "\n", Encoding.ASCII);
            if (System.IO.File.Exists(File(cc))) System.IO.File.Delete(File(cc));
            System.IO.File.Move(tmp, File(cc));
        }

        // この PC に置いてある一覧（無ければ null）
        public static List<string> Load(string cc)
        {
            try
            {
                if (!Place.IsCode(cc)) return null;
                if (System.IO.File.Exists(File(cc))) return Parse(System.IO.File.ReadAllText(File(cc), Encoding.ASCII));
                return Admin.IsElevated ? Parse(SafeFile.ReadUserText(UserFile(cc), Encoding.ASCII, 20_000_000)) : null;
            }
            catch { return null; }
        }

        // 受け取り直したほうがよいか（無い・7 日より古い）
        public static bool Stale(string cc)
        {
            try { return !System.IO.File.Exists(File(cc)) || DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(File(cc)) > TimeSpan.FromDays(7); }
            catch { return true; }
        }

        // サーバーから受け取る一覧が要る国か（中国・ロシア・イランはアプリの一覧、全部中継は要らない）
        public static bool Needed(string cc) => Place.IsCode(cc) && cc != "CN" && cc != "RU" && cc != "IR";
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
        public static string ConfigFile => Path.Combine(Admin.IsElevated ? Paths.SecureRun : Paths.Data, "config.json");

        public static void DeleteConfig() { try { File.Delete(ConfigFile); } catch { } }

        static bool prepared;
        public static void PrepareConfigDir()
        {
            if (!Admin.IsElevated || prepared && Directory.Exists(Path.GetDirectoryName(ConfigFile))) return;
            prepared = true;
            SecureInstall.PrepareBin();   // 親のフォルダを先に作る（.NET は途中のフォルダにも同じ「管理者だけ」の決まりを付けてしまうため）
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

        // waitPort：設定の中の入口のポート。渡すと、この Xray がそこで待ち受けを始めたらすぐ戻る（最大 5 秒。途中で終わったときもすぐ戻る）。
        // 渡さなければ（全局モード）、決まった 1 秒だけ待つ
        public void Start(string json, int waitPort = 0)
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
            SafeEnv(psi);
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
            // Xray は起動してすぐに設定を読む。読み終わってから消す（待ち受けを始めていれば、もう読み終わっている）
            if (waitPort == 0) System.Threading.Thread.Sleep(1000);
            else WaitListening(proc, waitPort);
            DeleteConfig();
        }

        static void WaitListening(Process p, int port)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                int pid = p.Id;
                while (sw.ElapsedMilliseconds < 5000 && !p.HasExited && !Net.ListeningBy(port, pid)) System.Threading.Thread.Sleep(30);
            }
            catch (InvalidOperationException) { }   // 待っている間に Stop された
        }

        // 環境変数は、決まったものだけを渡す（XRAY_LOCATION_CONFDIR などで、管理者の Xray に別の設定を読ませられないように）
        static void SafeEnv(ProcessStartInfo psi)
        {
            var env = psi.EnvironmentVariables;
            string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            env.Clear();
            env["SystemRoot"] = sysRoot; env["windir"] = sysRoot;
            env["SystemDrive"] = Path.GetPathRoot(sysRoot).TrimEnd('\\');
            env["PATH"] = Environment.SystemDirectory + ";" + sysRoot;
            string tmpDir = Admin.IsElevated ? Paths.SecureRun : Path.GetTempPath();
            env["TEMP"] = tmpDir; env["TMP"] = tmpDir;
            env["XRAY_LOCATION_ASSET"] = Xray.Dir;
            env["xray.location.asset"] = Xray.Dir;
        }

        // 今の速さ用の窓口のポート（Xray.Config / TunConfig の apiPort と同じ値。0 = 使わない）
        public int ApiPort;

        // Xray がこれまでに出口から送った・受け取ったバイト数の合計（{上り, 下り}）。読めなければ null。
        // 同じ xray.exe の「api statsquery」で読む（数を読むだけ。リセットしない）
        public long[] Traffic()
        {
            int port = ApiPort;
            if (port <= 0 || !Running) return null;
            var psi = new ProcessStartInfo(Xray.Exe, "api statsquery --server=127.0.0.1:" + port + " --timeout=2")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Xray.Dir,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            SafeEnv(psi);
            try
            {
                using (var p = new Process { StartInfo = psi })
                {
                    Native.Start(p);
                    Native.KillWithUs(p);
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } return null; }
                    if (p.ExitCode != 0 || !outTask.Wait(1000)) return null;
                    string text = outTask.Result;
                    if (text.Length > 100_000) return null;
                    var d = Json.Read<Dictionary<string, object>>(text);
                    if (d == null || !(d.TryGetValue("stat", out var s) && s is System.Collections.ArrayList list)) return null;
                    long up = 0, down = 0;
                    foreach (var item in list)
                    {
                        if (!(item is Dictionary<string, object> st) || !(st.TryGetValue("name", out var n) && n is string name)) continue;
                        if (!name.StartsWith("outbound>>>")) continue;
                        long v = st.TryGetValue("value", out var vo) && vo != null && long.TryParse(vo.ToString(), out var vl) ? vl : 0;
                        if (name.EndsWith(">>>traffic>>>uplink")) up += v;
                        else if (name.EndsWith(">>>traffic>>>downlink")) down += v;
                    }
                    return new[] { up, down };
                }
            }
            catch { return null; }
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
        // 中継を通さない宛先。家の中のアドレスと、中継を通すと開けないサイト、gameDirect（中国の決まり）のときはゲーム（VRChat）の通信先も：
        // 加速器を使うときは、ゲーム本体が直接つなぐ方が速く、中継の通信量も減らない。
        // ゲームの中の動画は、どちらにしても全局モード（このプロキシ設定を使わない）が要るので、ここでは関係ない
        static string Bypass(bool gameDirect) => "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;169.254.*;" +
                              Xray.DirectBypassHosts + (gameDirect ? Xray.GameBypassHosts : "") + "<local>";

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
                    AutoDetect = AutoDetectOn(),
                };
        }

        // 「設定を自動的に検出する」（WPAD）。オンのままだと、同じネットワークの機器が配るプロキシの決まり（PAC）が
        // このアプリのプロキシより先に使われ、中継を通らなくなることがある。Connections の DefaultConnectionSettings の 9 バイト目の 0x08
        const string ConnKey = Key + @"\Connections";
        static bool? AutoDetectOn()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(ConnKey))
                return k?.GetValue("DefaultConnectionSettings") is byte[] b && b.Length >= 12 ? (b[8] & 0x08) != 0 : (bool?)null;
        }

        // 印だけを変えた写し（変える必要が無ければ null）。4〜7 バイト目の数は、変えたことを知らせるため 1 つ増やす
        static byte[] WithAutoDetect(byte[] b, bool on)
        {
            if (b == null || b.Length < 12 || ((b[8] & 0x08) != 0) == on) return null;
            var c = (byte[])b.Clone();
            c[8] = on ? (byte)(c[8] | 0x08) : (byte)(c[8] & 0xF7);
            Array.Copy(BitConverter.GetBytes(unchecked(BitConverter.ToUInt32(c, 4) + 1)), 0, c, 4, 4);
            return c;
        }

        static void SetAutoDetect(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(ConnKey))
            {
                var c = WithAutoDetect(k.GetValue("DefaultConnectionSettings") as byte[], on);
                if (c != null) k.SetValue("DefaultConnectionSettings", c, RegistryValueKind.Binary);
            }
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
            try { SetAutoDetect(false); } catch { }   // WPAD も同じ理由で、つないでいる間だけ切る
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
            if (b?.AutoDetect == true) try { SetAutoDetect(true); } catch { }   // 元がオンだったときだけ戻す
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
        public DateTime? Reset;       // 使い切ったとき、また使える時刻（UTC）
        public string MoveLink, MoveSig;   // IP が変わったときの新しいリンクと、ホストの PC の署名（確かめる前のもの）
        public int Max = -1;                 // このリンクで使えるデバイスの数（0 = 制限なし、-1 = わからない）
        public List<DevInfo> Devices;        // このリンクを使っているデバイス（古いサーバーなら null）
        public string Region;              // ホストが決めた「友達がいる国」（auto / none / 国のコード。古いサーバーの cn / other は CN / none に。無ければ null）
        public bool HomeOk = true;         // 自分で「家の回線を使う」を頼めるか（ホストが決める。古いサーバーなら true）
        public bool MoreOk;                // デバイスの数を増やすよう頼めるか（ホストが決める。古いサーバーなら false）
        public int MoreN; public string MoreSt; public long MoreT;   // 台数のお願いへのホストの返事（n 台・wait / yes / no・お願いの時刻）。無ければ MoreSt は null
        public List<string> Sites, Apps;   // 家から出すサイトとアプリ（ホストが決めたもの。古いサーバーなら null）   // すべて UTC。Home：ゲームの動画を家から出す期限、Host：ホストの PC が最後に動いていた時刻、Now：サーバーの時刻
        public readonly DateTime Fetched = DateTime.UtcNow;
        // 今のサーバーの時刻（読んだときのサーバーの時刻 + それからたった時間。PC の時計がずれていても残り時間が合うように）
        public DateTime? ServerNow => Now is DateTime n && Math.Abs((n - Fetched).TotalDays) < 7 ? n + (DateTime.UtcNow - Fetched) : (DateTime?)null;
        public bool HomeActive => Home is DateTime h && ServerNow is DateTime n && h > n;
        public bool HostOn => Host is DateTime h && Now is DateTime n && n - h < TimeSpan.FromMinutes(6);
    }
    class UpdateInfo { public Version Version; public string Sha; public long Size; }
    class AndroidInfo { public int Code; public string Name, Sha; public long Size; }   // サーバーに置いてある Android 版（署名を確かめたもの）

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

        static Dictionary<string, object> GetJson(int port, string path, bool quiet = false)
        {
            try
            {
                using (var res = (HttpWebResponse)Req(port, path, 15000).GetResponse())
                using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    var buf = new char[32768];
                    int n = r.ReadBlock(buf, 0, buf.Length);   // 小さい表だけ（大きすぎるものは読まない）
                    return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(new string(buf, 0, n));
                }
            }
            catch (Exception ex) { if (!quiet) Log.Write("info " + path.Split('/')[1] + ": " + ex.Message); return null; }
        }

        // このデバイスを登録する（招待の鍵＝リンクの ID で頼み、このデバイス専用の ID をもらう）。
        // 返事が無い・古いサーバー（登録が無い）なら null（そのときはリンクの ID のままつなぐ）
        public static ActResult Activate(int port, string invite, string key)
        {
            if (!Guid.TryParse(invite, out var g) || key == null || !System.Text.RegularExpressions.Regex.IsMatch(key, "^[0-9a-f]{16}$")) return null;
            try
            {
                var req = Req(port, "/u/" + g + "/activate/win/" + key, 15000);
                req.Method = "POST";
                req.ContentLength = 0;
                using (var res = (HttpWebResponse)req.GetResponse()) { }
            }
            catch (Exception ex) { Log.Write("activate: " + ex.Message); return null; }
            // サーバーは届いたらすぐ決める。決めるときに中継を入れ直すので、途中で 1 回切れることがある（そのあいだは読み直す）
            for (int i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(1500);
                var o = GetJson(port, "/u/" + g + "/activate/" + key, quiet: true);
                if (o == null) continue;
                var r = new ActResult { Max = (int)Math.Max(0, Num(o, "max")) };
                if (o.TryGetValue("unlimited", out var u) && u is bool ub && ub) { r.Unlimited = true; return r; }
                if (o.TryGetValue("error", out var e) && e as string == "full")
                {
                    r.Full = true;
                    r.MoreOk = o.TryGetValue("more_ok", out var mo) && mo is bool mb && mb;
                    r.Now = When(o, "now");
                    r.Devices = Devs(o, "devices");
                    return r;
                }
                if (o.TryGetValue("error", out var eb) && eb as string == "busy") { r.Busy = true; return r; }
                if (o.TryGetValue("id", out var id) && Guid.TryParse(id as string, out var ig) && o.TryGetValue("video", out var v) && Guid.TryParse(v as string, out var vg))
                {
                    r.Id = ig.ToString(); r.Video = vg.ToString(); return r;
                }
                return null;   // unknown など
            }
            Log.Write("activate: no answer");
            return null;
        }

        // デバイスの一覧（形の正しいものだけ、10 台まで）
        static List<DevInfo> Devs(Dictionary<string, object> o, string k)
        {
            var list = new List<DevInfo>();
            if (o.TryGetValue(k, out var dl) && dl is System.Collections.ArrayList arr)
                foreach (var x in arr)
                    if (x is Dictionary<string, object> d && d.TryGetValue("h", out var hv) && hv is string hs && System.Text.RegularExpressions.Regex.IsMatch(hs, "^[0-9a-f]{12}$") && list.Count < 10)
                        list.Add(new DevInfo
                        {
                            H = hs, Kind = d.TryGetValue("kind", out var kv) && (kv as string == "android" || kv as string == "vr") ? (string)kv : "win",
                            Seen = When(d, "seen"), Added = When(d, "added"), Idle = d.TryGetValue("idle", out var iv) && iv is bool ib && ib,
                            Ipc = d.TryGetValue("ipc", out var pv) && (pv as string == "cn" || pv as string == "other") ? (string)pv : null,
                            Ipcc = d.TryGetValue("ipcc", out var cv) && Place.IsCode(cv as string) ? (string)cv : null,
                        });
            return list;
        }

        static DateTime? When(Dictionary<string, object> o, string k) =>
            o.TryGetValue(k, out var v) && v is string s && DateTime.TryParseExact(s, "yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t) ? t : (DateTime?)null;

        // 台数がいっぱいのとき、使っていないデバイス（1 日使っていないもの）を外す。外すデバイスは一覧の印（h）で選ぶ。
        // "ok"：外した（もう無かったときも）、"recent"：1 日以内に使われていて外せない、null：返事が無い・古いサーバー
        public static string Kick(int port, string invite, string key, string h)
        {
            if (!Guid.TryParse(invite, out var g) || key == null || h == null || !System.Text.RegularExpressions.Regex.IsMatch(key, "^[0-9a-f]{16}$") || !System.Text.RegularExpressions.Regex.IsMatch(h, "^[0-9a-f]{12}$")) return null;
            try
            {
                var req = Req(port, "/u/" + g + "/kick/" + key + "/" + h, 15000);
                req.Method = "POST";
                req.ContentLength = 0;
                using (var res = (HttpWebResponse)req.GetResponse()) { }
            }
            catch (Exception ex) { Log.Write("kick: " + ex.Message); return null; }
            for (int i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(1500);
                var o = GetJson(port, "/u/" + g + "/activate/" + key, quiet: true);
                if (o == null) continue;
                if (o.TryGetValue("kicked", out var k) && k is bool kb && kb) return "ok";
                var err = o.TryGetValue("error", out var e) ? e as string : null;
                if (err == "gone") return "ok";
                if (err == "recent") return "recent";
                if (err == "busy") return "busy";   // 登録や削除が 1 時間に 6 回を超えた
                return null;
            }
            Log.Write("kick: no answer");
            return null;
        }

        // このデバイスで決めた国（国のコード / "" = 全部中継）と決め手を、ホストに知らせる（ホストの「デバイス」一覧に出すだけ）。
        // このデバイスだけが持つ鍵で知らせる。返事があれば（古いサーバーの「知らない」も）true、届かなければ false
        public static bool Report(int port, string invite, string key, string place, string code)
        {
            if (!Guid.TryParse(invite, out var g) || key == null || !System.Text.RegularExpressions.Regex.IsMatch(key, "^[0-9a-f]{16}$")
                || Array.IndexOf(new[] { "host", "tz", "region", "lang", "net", "sim", "keep", "probe", "ip" }, code) < 0
                || !(place == "" || Place.IsCode(place))) return true;
            try
            {
                var req = Req(port, "/u/" + g + "/report/" + key + "/" + (place == "" ? "none" : place) + "/" + code, 15000);
                req.Method = "POST";
                req.ContentLength = 0;
                using (var res = (HttpWebResponse)req.GetResponse()) { }
                return true;
            }
            catch (WebException ex) when (ex.Response != null) { ex.Response.Dispose(); return true; }
            catch { return false; }
        }

        // 国の IP の範囲（1 行 1 つの CIDR）をサーバーから受け取って、この PC に置く（その国のサイトを中継に通さないのに使う）。
        // 受け取れて置けたら true
        public static bool FetchCountryIps(int port, string invite, string cc)
        {
            if (!Guid.TryParse(invite, out var g) || !Place.IsCode(cc)) return false;
            try
            {
                string text;
                using (var res = (HttpWebResponse)Req(port, "/u/" + g + "/cc/" + cc, 30000).GetResponse())
                using (var r = new StreamReader(res.GetResponseStream(), Encoding.ASCII))
                {
                    var buf = new char[8 * 1024 * 1024];   // 大きすぎるものは読まない（アメリカでも 1 MB ほど）
                    int n = r.ReadBlock(buf, 0, buf.Length);
                    if (n >= buf.Length) return false;
                    text = new string(buf, 0, n);
                }
                var list = CountryIps.Parse(text);
                if (list == null) return false;
                CountryIps.Save(cc, list);
                return true;
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse hr && hr.StatusCode == HttpStatusCode.NotFound) { ex.Response.Dispose(); return false; }   // 古いサーバー・その国の一覧がまだ無い
            catch (Exception ex) { Log.Write("country list: " + ex.Message); return false; }
        }

        // このデバイスの登録を外す（ライセンスの「この PC の認証を外す」と同じ）。このデバイスだけが持つ鍵で頼む。
        // 外せたら "ok"、登録や削除が 1 時間に 6 回を超えたら "busy"。返事が無い・古いサーバーなら null
        public static string Deactivate(int port, string invite, string key)
        {
            if (!Guid.TryParse(invite, out var g) || key == null || !System.Text.RegularExpressions.Regex.IsMatch(key, "^[0-9a-f]{16}$")) return null;
            try
            {
                var req = Req(port, "/u/" + g + "/deactivate/" + key, 15000);
                req.Method = "POST";
                req.ContentLength = 0;
                using (var res = (HttpWebResponse)req.GetResponse()) { }
            }
            catch (Exception ex) { Log.Write("deactivate: " + ex.Message); return null; }
            for (int i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(1500);
                var o = GetJson(port, "/u/" + g + "/activate/" + key, quiet: true);
                if (o != null && o.TryGetValue("removed", out var r) && r is bool rb && rb) return "ok";
                if (o != null && o.TryGetValue("error", out var e) && e as string == "busy") return "busy";
            }
            Log.Write("deactivate: no answer");
            return null;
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
            int moreN = 0; string moreSt = null; long moreT = 0;
            if (o.TryGetValue("more", out var mr) && mr is Dictionary<string, object> mrd && mrd.TryGetValue("st", out var st) && (st as string == "wait" || st as string == "yes" || st as string == "no"))
            {
                moreN = (int)Math.Min(10, Num(mrd, "n")); moreT = Num(mrd, "t");
                if (moreN > 0 && moreT > 0) moreSt = (string)st;
            }
            string moveLink = null, moveSig = null;
            if (o.TryGetValue("move", out var mv) && mv is Dictionary<string, object> md)
            {
                moveLink = md.TryGetValue("link", out var a) ? a as string : null;
                moveSig = md.TryGetValue("sig", out var b) ? b as string : null;
            }
            return new UsageInfo { Used = used, Cap = cap, Updated = upd, Video = video, Home = Utc(o, "home"), Host = Utc(o, "host"), Now = Utc(o, "now"), Queue = Math.Max(0, Num(o, "queue")), Waiting = Math.Max(0, Num(o, "waiting")),
                                   Left = o.ContainsKey("left") ? Num(o, "left") : -1, Reset = Utc(o, "reset"),
                                   Sites = Strings(o, "sites", Xray.ValidSite, 50), Apps = Strings(o, "apps", Xray.ValidApp, 30),
                                   MoveLink = moveLink, MoveSig = moveSig,
                                   Region = o.TryGetValue("place", out var pl) && (pl as string == "auto" || pl as string == "none" || Place.IsCode(pl as string)) ? (string)pl
                                          : o.TryGetValue("region", out var rg) && (rg as string == "auto" || rg as string == "cn" || rg as string == "other") ? ((string)rg == "cn" ? "CN" : (string)rg == "other" ? "none" : "auto") : null,
                                   HomeOk = !(o.TryGetValue("home_ok", out var ho) && ho is bool hb && !hb),
                                   MoreOk = o.TryGetValue("more_ok", out var mok) && mok is bool mokb && mokb, MoreN = moreN, MoreSt = moreSt, MoreT = moreT,
                                   Max = o.ContainsKey("max") ? (int)Math.Min(100, Num(o, "max")) : -1, Devices = o.ContainsKey("list") ? Devs(o, "list") : null };
        }

        // 文字列の一覧（形の正しいものだけ。1 つでもおかしければ使わない）
        static List<string> Strings(Dictionary<string, object> o, string k, Func<string, bool> valid, int max)
        {
            if (!o.TryGetValue(k, out var v) || !(v is System.Collections.IEnumerable e) || v is string) return null;
            var list = new List<string>();
            foreach (var x in e) { if (!(x is string s) || !valid(s)) return null; list.Add(s); }
            return list.Count > 0 && list.Count <= max ? list : null;
        }

        static DateTime? Utc(Dictionary<string, object> o, string k) =>
            o.TryGetValue(k, out var v) && v is string s && s.Length > 0 &&
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTime?)null;

        // ホストに「デバイスの数を n 台に増やして」と頼む。サーバーはお願いを置くだけで、決めるのはホスト（毎回ホストの PC で答える）。
        // 受け取られたらサーバーの時刻（返事を見分ける印）、許可されていない・今より多くないなら -1、届かない・古いサーバーなら 0
        public static long AskMore(int port, string invite, int n)
        {
            if (!Guid.TryParse(invite, out var g) || n < 2 || n > 10) return 0;
            try
            {
                var req = Req(port, "/u/" + g + "/more/" + n, 15000);
                req.Method = "POST";
                req.ContentLength = 0;
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    var buf = new char[256];
                    int k = r.ReadBlock(buf, 0, buf.Length);
                    var o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(new string(buf, 0, k));
                    long t = Num(o, "t");
                    return res.StatusCode == HttpStatusCode.Accepted && t > 0 ? t : 0;
                }
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse hr && hr.StatusCode == HttpStatusCode.Forbidden) { ex.Response.Dispose(); return -1; }
            catch (Exception ex) { Log.Write("more: " + ex.Message); return 0; }
        }

        // 送ったお願いの返事：「yes」（増えた）・「no」（断られた）・「wait」（まだ）・「gone」（同じリンクの別のデバイスが後から頼み、
        // このお願いはサーバーで置き換わった。返事はもう来ない）。お願いしていなければ null。
        // 返事を見分けるのはお願いの時刻（同じ時刻の返事だけ使う）。台数が頼んだ数以上になっていれば、返事が無くても「yes」
        public static string MoreAnswer(Settings s, string invite, UsageInfo u)
        {
            if (!s.MoreAskFor(invite)) return null;
            if (u == null) return "wait";
            if (u.Max == 0 || u.Max >= s.MoreAskN) return "yes";
            if (u.MoreT == s.MoreAskT && u.MoreSt == "yes") return "yes";
            if (u.MoreT == s.MoreAskT && u.MoreSt == "no") return "no";
            if (u.MoreSt != null && u.MoreT > s.MoreAskT) return "gone";
            return "wait";
        }

        // 「増えた」の知らせの文（制限なしにしてもらえたときは、そう言う）
        public static string MoreYesText(int n, UsageInfo u) =>
            u != null && u.Max == 0 ? L.T("デバイス数の上限が解除されました。") : string.Format(L.T("デバイス数の上限が {0} 台に引き上げられました。"), n);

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

        // サーバーに置いてある Android 版（ホストの PC の鍵 rk で署名を確かめたもの）。無い・古いサーバー・確かめられないときは null。
        // 署名の決まりは Android のアプリの「アップデート」と同じ（"riftgate-android-update\n版の番号\n版\nSHA-256\n大きさ"）
        public static AndroidInfo AndroidLatest(int port, string rk)
        {
            if (rk == null) return null;
            var o = GetJson(port, "/client/android.json");
            if (o == null) return null;
            long code = Num(o, "code"), size = Num(o, "size");
            var name = o.TryGetValue("name", out var n) ? n as string : null;
            var sha = o.TryGetValue("sha256", out var s) ? s as string : null;
            var sig = o.TryGetValue("sig", out var g) ? g as string : null;
            if (code < 1 || code > int.MaxValue || name == null || !System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{1,5}(\.\d{1,5}){1,3}$") ||
                sha == null || !System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") || size <= 0 || size > MaxApkSize ||
                sig == null || !System.Text.RegularExpressions.Regex.IsMatch(sig, "^[A-Za-z0-9_-]{40,200}$")) return null;
            try
            {
                var msg = Encoding.UTF8.GetBytes("riftgate-android-update\n" + code + "\n" + name + "\n" + sha + "\n" + size);
                using (var key = CngKey.Import(FromB64Url(rk), CngKeyBlobFormat.EccPublicBlob))
                using (var ec = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 })
                    if (!ec.VerifyData(msg, FromB64Url(sig))) { Log.Write("android: bad signature"); return null; }
            }
            catch (Exception ex) { Log.Write("android: signature check failed: " + ex.Message); return null; }
            return new AndroidInfo { Code = (int)code, Name = name, Sha = sha, Size = size };
        }

        const long MaxApkSize = 200L * 1024 * 1024;   // Android のアプリの「アップデート」と同じ上限
        public static string ApkFile(AndroidInfo a) => Path.Combine(Paths.Data, "android", "Riftgate-android-" + a.Name + ".apk");

        // Android 版を中継を通して受け取り、大きさと SHA-256 を確かめてから置く（前に受け取ったものが同じなら、受け取り直さない）。
        // progress(受け取ったバイト数)。置いた場所を返す。だめなら null
        public static string DownloadApk(int port, AndroidInfo a, Action<long> progress, Func<bool> cancelled)
        {
            var path = ApkFile(a);
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length == a.Size && FileSha(path) == a.Sha) return path;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                // 古い版は消す（同じフォルダには、Riftgate が置いた APK しか無い）
                foreach (var old in Directory.GetFiles(Path.GetDirectoryName(path), "Riftgate-android-*.apk*"))
                    try { File.Delete(old); } catch { }
                var tmp = path + ".part";
                using (var res = Req(port, "/client/Riftgate.apk", 30000).GetResponse())
                using (var st = res.GetResponseStream())
                using (var f = File.Create(tmp))
                {
                    var buf = new byte[65536];
                    long total = 0;
                    int k;
                    while ((k = st.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (cancelled()) throw new OperationCanceledException();
                        total += k;
                        if (total > a.Size) throw new Exception("too large");
                        f.Write(buf, 0, k);
                        progress(total);
                    }
                }
                if (new FileInfo(tmp).Length != a.Size || FileSha(tmp) != a.Sha) { File.Delete(tmp); throw new Exception("checksum mismatch"); }
                File.Move(tmp, path);
                return path;
            }
            catch (OperationCanceledException) { try { File.Delete(path + ".part"); } catch { } return null; }
            catch (Exception ex) { Log.Write("android: " + ex.Message); try { File.Delete(path + ".part"); } catch { } return null; }
        }

        // ホストが IP を変えたとき、古いサーバーに置いていく新しいリンク。ホストの PC の鍵（rk）で署名を確かめ、
        // 自分の ID と rk が同じで、行き先だけが違うものだけを使う（サーバーが乗っ取られても、偽の行き先には変えられない）
        public static VlessLink Move(VlessLink cur, string link, string sig)
        {
            if (cur?.Rk == null || link == null || sig == null || link.Length > 2000) return null;
            if (!System.Text.RegularExpressions.Regex.IsMatch(sig, "^[A-Za-z0-9_-]{40,200}$")) return null;
            var next = VlessLink.Parse(link);
            if (next == null || !string.Equals(next.Id, cur.Id, StringComparison.OrdinalIgnoreCase) || next.Rk != cur.Rk) return null;
            if (next.Host == cur.Host && next.Port == cur.Port) return null;
            try
            {
                var msg = Encoding.UTF8.GetBytes("riftgate-move\n" + next.Id + "\n" + link);
                using (var key = CngKey.Import(FromB64Url(cur.Rk), CngKeyBlobFormat.EccPublicBlob))
                using (var ec = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 })
                    if (!ec.VerifyData(msg, FromB64Url(sig))) { Log.Write("move: bad signature"); return null; }
            }
            catch (Exception ex) { Log.Write("move: signature check failed: " + ex.Message); return null; }
            return next;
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
                if (i > 0) System.Threading.Thread.Sleep(1500);
                // YouTube だけが通らない（サーバーの YouTube 用の出口の不調など）ときも、ほかが通れば「つながった」とする。
                // 順に試すと、だめな方の時間切れ（10 秒）を待つので、同時に試す
                int ms = FirstOk(() => Measure(port, "youtube", "https://www.youtube.com/generate_204"),
                                 () => Measure(port, "google", "https://www.google.com/generate_204"));
                if (ms > 0) return ms;
            }
            return -1;
        }

        static int Measure(int port, string name, string url)
        {
            int first;
            try { first = Get204(port, Guid.NewGuid().ToString(), url); }
            catch (Exception ex) { Log.Write("test: " + name + ": " + ex.Message); return -1; }
            if (first < 0) return -1;
            // 1 回目は Xray が「どのアプリの通信か」を調べる準備で数秒かかることがあるので、
            // つながったら、新しい接続でもう一度測った値を「延迟」にする（3 秒で測れなければ 1 回目の値）
            try { int second = Get204(port, Guid.NewGuid().ToString(), url, 3000); return second > 0 ? second : first; }
            catch { return first; }
        }

        // 同時に試し、最初に成功したもの（0 より大きい値）を、残りを待たずに返す。どれもだめなら -1
        public static int FirstOk(params Func<int>[] tries)
        {
            var left = tries.Select(f => System.Threading.Tasks.Task.Run(() => { try { return f(); } catch { return -1; } })).ToList();
            while (left.Count > 0)
            {
                int i = System.Threading.Tasks.Task.WaitAny(left.ToArray());
                if (left[i].Result > 0) return left[i].Result;
                left.RemoveAt(i);
            }
            return -1;
        }

        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);

        // そのプロセスが、127.0.0.1（または全部のアドレス）のそのポートで待ち受けているか
        public static bool ListeningBy(int port, int pid)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);   // 2 = IPv4、3 = 待ち受けだけ（プロセス番号つき）
            size += 4096;   // 大きさを聞いてから読むまでに増えた分
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, 2, 3, 0) != 0) return false;
                int n = Marshal.ReadInt32(buf);
                for (int i = 0, row = 4; i < n; i++, row += 24)   // 1 行：状態・自分のアドレス・自分のポート・相手のアドレス・相手のポート・プロセス番号
                {
                    uint addr = (uint)Marshal.ReadInt32(buf, row + 4);
                    int p = (Marshal.ReadByte(buf, row + 8) << 8) | Marshal.ReadByte(buf, row + 9);
                    if (p == port && Marshal.ReadInt32(buf, row + 20) == pid && (addr == 0x0100007F || addr == 0)) return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // つないでいる間に、ときどき測り直す「遅延」（つないだときと同じ測り方：新しい接続で 1 回。YouTube がだめなら Google）。だめなら -1
        public static int Latency(int port)
        {
            foreach (var url in new[] { "https://www.youtube.com/generate_204", "https://www.google.com/generate_204" })
            {
                try { int ms = Get204(port, Guid.NewGuid().ToString(), url); if (ms > 0) return ms; }
                catch { }
            }
            return -1;
        }

        // group：.NET が接続を使い回さないように、測るたびに別の名前にする
        static int Get204(int port, string group, string url, int timeoutMs = 10000)
        {
            var sw = Stopwatch.StartNew();
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = new WebProxy("127.0.0.1", port);
            req.Timeout = timeoutMs;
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
                    // どれか 1 つでも TUN を通ればよい（加速器などが、よく使う DNS の宛先だけを別の道にしていることがあるため）。最後は、どこにも使われない説明用の宛先
                    if (tun != null && tun.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                    {
                        int tunIdx = tun.GetIPProperties().GetIPv4Properties().Index;
                        foreach (var ip in new[] { "8.8.8.8", "1.1.1.1", "198.51.100.1" })
                            if (GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse(ip).GetAddressBytes(), 0), out var idx) == 0 && idx == tunIdx) return true;
                    }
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

        public static int TcpRtt(string host, int port, bool bypassTun = false, int tries = 3)
        {
            int best = -1;
            int ifIndex = bypassTun ? PhysicalIfIndex() : -1;
            for (int i = 0; i < tries; i++)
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
