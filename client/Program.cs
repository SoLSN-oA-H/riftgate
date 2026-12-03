using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// このアプリが直接呼ぶ Windows の DLL（wininet.dll）は、システムフォルダからだけ読む
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RiftgateClient
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // exe に埋め込んだ DLL（QRCoder）を読み込む。exe と同じフォルダに同じ名前のファイルがあると Windows はそちらを先に読むので、
            // QR コードを作る前に QrLink.Planted で確かめる（ダウンロードのフォルダに、だれかが置いたものを動かさないように）
            AppDomain.CurrentDomain.AssemblyResolve += (o, e) =>
            {
                var name = new System.Reflection.AssemblyName(e.Name).Name;
                if (name != "QRCoder") return null;
                using (var st = typeof(Program).Assembly.GetManifestResourceStream("lib." + name + ".dll"))
                {
                    if (st == null) return null;
                    var ms = new MemoryStream();
                    st.CopyTo(ms);
                    return System.Reflection.Assembly.Load(ms.ToArray());
                }
            };
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            Paths.Ensure();
            var s = Settings.Load();
            L.Lang = s.Lang ?? L.DefaultLang();
            bool restoreOnly = Array.IndexOf(args, "--restore-only") >= 0;

            // 予期しないエラーで落ちるときも、Windows のプロキシ設定は必ず戻す（戻さないとネットが使えなくなる）
            AppDomain.CurrentDomain.UnhandledException += (o, e) => { try { SysProxy.Restore(s.Backup, s.Port); RestoreAtLogon.Clear(); } catch { } };
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (o, e) =>
            {
                Log.Write("error: " + e.Exception);
                try { SysProxy.Restore(s.Backup, s.Port); RestoreAtLogon.Clear(); } catch { }
                Environment.Exit(1);
            };

            if (Admin.IsElevated) { try { XrayProcess.PrepareConfigDir(); } catch { } }   // 管理者のときのログ・設定の置き場所

            // 管理者として起動し直したとき：元のユーザーと同じアカウントか確かめる（違うとリンクや設定が見えない）
            int ui = Array.IndexOf(args, "--user");
            if (ui >= 0 && ui + 1 < args.Length)
            {
                string me;
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent()) me = id.User?.Value ?? "";
                if (!string.Equals(me, args[ui + 1], StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(L.T("管理者として起動したアカウントが違うので、全部のアプリを通すモードは使えません。自分のアカウントが管理者のときだけ使えます。"),
                        L.T("Riftgate"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            // 管理者として動くのは、Program Files のコピー（普通のユーザーには書き換えられない）だけにする。
            // ほかの場所から管理者で起動されたら、自分をそこに写して、そちらを起動し直す
            // （Windows 起動時にプロキシ設定を戻すだけのとき（--restore-only）は、レジストリしか触らないのでそのまま）
            if (Admin.IsElevated && !restoreOnly && !string.Equals(Application.ExecutablePath, Paths.SecureExe, StringComparison.OrdinalIgnoreCase))
            {
                try { SecureInstall.Run(args); }
                catch (Exception ex)
                {
                    Log.Write("secure install: " + ex.Message);
                    MessageBox.Show(L.T("全部のアプリを通すモードを始められませんでした。ログを見てください。"), L.T("Riftgate"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }

            // 設定ファイル（鍵入り）は Xray が読んだらすぐ消している。前の版や、落ちたときの残りがあれば消す
            if (!Admin.IsElevated)
            {
                try { File.Delete(Path.Combine(Paths.Data, "config.json")); } catch { }
                try { File.Delete(Info.BadFile); } catch { }   // 「前の版に戻す」でどかした版
            }
            XrayProcess.DeleteConfig();
            if (Admin.IsElevated) SecureInstall.CleanOld();

            // ダウンロードフォルダなどの古いコピーから起動されたが、アップデートで入った新しい版があるなら、そちらに任せる
            // （管理者のときはしない：ユーザーのフォルダの exe を管理者のまま起動しないため）
            if (!restoreOnly && !Admin.IsElevated && !string.Equals(Application.ExecutablePath, ClientForm.InstalledExe, StringComparison.OrdinalIgnoreCase) &&
                ClientForm.InstalledVersion() is Version iv && iv > Info.Current)
            {
                try
                {
                    var pass = string.Join(" ", Array.FindAll(args, a => a == "--hidden" || a == "--connect"));
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ClientForm.InstalledExe, pass) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(ClientForm.InstalledExe) });
                    return;
                }
                catch (Exception ex) { Log.Write("start installed: " + ex.Message); }
            }

            bool created;
            Mutex mutexOrNull;
            try { mutexOrNull = new Mutex(true, "RiftgateClient_" + Paths.Data.ToLowerInvariant().GetHashCode().ToString("x"), out created); }
            catch (UnauthorizedAccessException)
            {
                // 管理者として動いている方（全局モード）がもう起動している
                if (!restoreOnly) MessageBox.Show(L.T("Riftgate はもう起動しています。"), L.T("Riftgate"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var mutex = mutexOrNull)
            {
                if (!created && !restoreOnly)
                {
                    // 更新・管理者での起動し直しのときは、前のアプリが切断して終わるのを長めに待つ
                    bool handover = Array.IndexOf(args, "--updated") >= 0 || Array.IndexOf(args, "--connect") >= 0;
                    try { created = mutex.WaitOne(handover ? 20000 : 5000); } catch (AbandonedMutexException) { created = true; }
                }
                if (restoreOnly)
                {
                    // Windows 起動時の予約から呼ばれた：アプリが動いていなければ、プロキシ設定を戻すだけ
                    if (created && SysProxy.IsOurs(s.Port)) { SysProxy.Restore(s.Backup, s.Port); Log.Write("restored proxy at logon"); }
                    if (created) RestoreAtLogon.Clear();
                    return;
                }
                if (!created)
                {
                    MessageBox.Show(L.T("Riftgate はもう起動しています。"), L.T("Riftgate"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Xray.Ensure();
                Xray.KillStale();

                // 前回つないだまま落ちていたら、Windows のプロキシ設定を元に戻す（戻さないとネットが使えなくなる）
                string notice = null;
                if (SysProxy.IsOurs(s.Port))
                {
                    SysProxy.Restore(s.Backup, s.Port);
                    RestoreAtLogon.Clear();
                    notice = L.T("前回、正しく終了しなかったので、Windows のプロキシ設定を元に戻しました。");
                    Log.Write("restored stale proxy");
                }

                if (!Admin.IsElevated) ClientForm.RefreshAutoStart();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new ClientForm(s, Array.IndexOf(args, "--hidden") >= 0, notice, Array.IndexOf(args, "--connect") >= 0));
            }
        }
    }
}
