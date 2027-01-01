using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;

// DLL は Windows のシステムフォルダからだけ読む
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Riftgate
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // exe に埋め込んだ DLL（QRCoder）を読み込む
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                var name = new AssemblyName(e.Name).Name;
                using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("Riftgate.lib." + name + ".dll"))
                {
                    if (st == null) return null;
                    var ms = new MemoryStream();
                    st.CopyTo(ms);
                    return Assembly.Load(ms.ToArray());
                }
            };
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;

            L.Lang = Settings.PeekLang() ?? L.DefaultLang();
            // Windows は、埋め込んだ DLL より先に exe と同じフォルダの QRCoder.dll などを探して読む。
            // ダウンロードのフォルダなどに、だれかが同じ名前のファイルを置いていたら、それが動いてしまうので、起動しない
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var planted in new[] { "QRCoder.dll", "QRCoder.exe", Path.Combine("QRCoder", "QRCoder.dll"), Path.Combine("QRCoder", "QRCoder.exe") })
            {
                if (!File.Exists(Path.Combine(dir, planted))) continue;
                MessageBox.Show(L.F("Riftgate.exe と同じフォルダに {0} があります。だれかが置いた危ないファイルかもしれないので、起動をやめました。Riftgate.exe を、ほかのファイルの無い自分専用のフォルダに移してから起動してください。", planted),
                    "Riftgate", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            bool created;
            using (var mutex = new Mutex(true, "Riftgate_" + Paths.InstanceKey, out created))
            {
                // 言語を変えて自分で起動し直したときは、前のものが終わるのを少し待つ
                if (!created && Array.IndexOf(args, "--restarted") >= 0)
                {
                    try { created = mutex.WaitOne(15000); } catch (AbandonedMutexException) { created = true; }
                }
                if (!created)
                {
                    MessageBox.Show(L.T("Riftgate はもう起動しています。"), "Riftgate", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Log.Clean();
                AppUpdate.CleanUp();   // 更新で入れ替えたあとの古い版を消す
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                MainForm form;
                bool minimized = Array.IndexOf(args, "--minimized") >= 0;
                try { form = new MainForm(minimized); }
                catch (SettingsBrokenException)
                {
                    var ans = MessageBox.Show(
                        L.T("設定ファイルが壊れていて読めません。\n\n") +
                        L.T("Vultr のサーバーに残っている控えから復元しますか？\n") +
                        L.T("・利用者のリンクはそのまま使えます\n") +
                        L.T("・今月の使用量は、控えの数字と Vultr の合計から戻します\n") +
                        L.T("・壊れたファイルは消さずに、別の名前で残します\n\n") +
                        L.T("「いいえ」を押すと、何も変更せずに終了します。\n") +
                        L.T("場所：") + Paths.SettingsFile,
                        "Riftgate", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (ans != DialogResult.Yes) return;
                    var uk = Settings.SalvageUpdateKey();   // 署名の鍵は VPS に無いので、壊れたファイルから拾えるなら拾う
                    Settings.QuarantineBroken();
                    new Settings { RecoveryPending = true, UpdateKeyProtected = uk?.Item1, UpdatePublicKey = uk?.Item2 }.Save();
                    form = new MainForm(false);
                }
                Application.Run(form);
            }
        }
    }
}
