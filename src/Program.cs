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
                        L.T("・友達のリンクはそのまま使えます\n") +
                        L.T("・今月の使用量は、控えの数字と Vultr の合計から戻します\n") +
                        L.T("・壊れたファイルは消さずに、別の名前で残します\n\n") +
                        L.T("「いいえ」を押すと、何も変更せずに終了します。\n") +
                        L.T("場所：") + Paths.SettingsFile,
                        "Riftgate", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (ans != DialogResult.Yes) return;
                    Settings.QuarantineBroken();
                    new Settings { RecoveryPending = true }.Save();
                    form = new MainForm(false);
                }
                Application.Run(form);
            }
        }
    }
}
