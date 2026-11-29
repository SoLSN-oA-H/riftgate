using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Riftgate
{
    // あなたの PC のアプリ（Riftgate.exe）の新しい版を、GitHub の Releases で確かめて、入れ替える。
    // ダウンロードした exe は、GitHub が出している SHA-256・大きさ・中身（Riftgate のその版か）を確かめてから使う
    static class AppUpdate
    {
        // フォークして配るときは、ここを自分のリポジトリにする
        public const string Repo = "SoLSN-oA-H/riftgate";

        public class Release
        {
            public Version Version; public string Tag; public string Url;
            public string AssetUrl, AssetSha; public long AssetSize;   // Riftgate.exe（無い・形がおかしいときは null）
        }

        const long MaxSize = 300_000_000;
        static string exePath;   // 試すときだけ、別の場所の exe を指す
        public static string ExePath => exePath ?? System.Windows.Forms.Application.ExecutablePath;
        public static string NewPath => Path.Combine(Path.GetDirectoryName(ExePath), "Riftgate.new.exe");
        public static string OldPath => Path.Combine(Path.GetDirectoryName(ExePath), "Riftgate.old.exe");

        public static Version Current
        {
            get { var v = typeof(AppUpdate).Assembly.GetName().Version; return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }
        }

        // 一番新しい版（下書きは除く。beta も含める）。読めなければ例外
        public static Release Latest()
        {
            var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases?per_page=20");
            req.UserAgent = "Riftgate";
            req.Accept = "application/vnd.github+json";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            string body;
            using (var res = (HttpWebResponse)req.GetResponse())
            using (var r = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
            {
                var buf = new char[2_000_000];
                int n = r.ReadBlock(buf, 0, buf.Length);   // 大きすぎる返事は読まない
                body = new string(buf, 0, n);
            }
            var list = new JavaScriptSerializer { MaxJsonLength = 4_000_000 }.Deserialize<ArrayList>(body);
            Release best = null;
            foreach (var item in list)
            {
                if (!(item is Dictionary<string, object> o)) continue;
                if (o.TryGetValue("draft", out var d) && d is bool db && db) continue;
                var tag = o.TryGetValue("tag_name", out var t) ? t as string : null;
                var url = o.TryGetValue("html_url", out var u) ? u as string : null;
                var m = tag == null ? null : Regex.Match(tag, @"^v?(\d{1,4})\.(\d{1,4})\.(\d{1,4})(?:[-.][0-9A-Za-z.-]{1,32})?$");
                if (m == null || !m.Success) continue;
                // 開くのは、このリポジトリのページだけ
                if (url == null || !url.StartsWith("https://github.com/" + Repo + "/", StringComparison.OrdinalIgnoreCase)) continue;
                var v = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
                if (best == null || v > best.Version) best = WithAsset(new Release { Version = v, Tag = tag, Url = url }, o);
            }
            return best;
        }

        // リリースに付いている Riftgate.exe（このリポジトリのダウンロード URL で、SHA-256 があるものだけ）
        static Release WithAsset(Release r, Dictionary<string, object> o)
        {
            if (!(o.TryGetValue("assets", out var x) && x is ArrayList assets)) return r;
            foreach (var item in assets)
            {
                if (!(item is Dictionary<string, object> a) || !(a.TryGetValue("name", out var n) && n as string == "Riftgate.exe")) continue;
                var dl = a.TryGetValue("browser_download_url", out var u) ? u as string : null;
                var digest = a.TryGetValue("digest", out var d) ? d as string : null;
                long size = a.TryGetValue("size", out var s) && s != null && long.TryParse(s.ToString(), out var sz) ? sz : 0;
                if (dl == null || !dl.StartsWith("https://github.com/" + Repo + "/releases/download/", StringComparison.OrdinalIgnoreCase)) continue;
                if (digest == null || !Regex.IsMatch(digest, "^sha256:[0-9a-f]{64}$") || size <= 0 || size > MaxSize) continue;
                r.AssetUrl = dl; r.AssetSha = digest.Substring(7); r.AssetSize = size;
            }
            return r;
        }

        // 新しい版をダウンロードして、確かめてから Riftgate.new.exe として置く。おかしければ消して例外
        public static void Download(Release r, Action<string> progress)
        {
            if (r?.AssetUrl == null) throw new Exception(L.T("このリリースには、確かめられる Riftgate.exe がありません。"));
            var tmp = NewPath + ".part";
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(r.AssetUrl);
                req.UserAgent = "Riftgate";
                req.Timeout = 30000;
                req.ReadWriteTimeout = 30000;
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var src = res.GetResponseStream())
                using (var dst = File.Create(tmp))
                {
                    var buf = new byte[81920];
                    long total = 0; int n, lastPct = -1;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += n;
                        if (total > r.AssetSize) throw new Exception(L.T("ダウンロードした大きさが合いません。"));
                        dst.Write(buf, 0, n);
                        int pct = (int)(total * 100 / r.AssetSize);
                        if (pct != lastPct && pct % 5 == 0) { lastPct = pct; progress(L.F("ダウンロードしています… {0}%", pct)); }
                    }
                    if (total != r.AssetSize) throw new Exception(L.T("ダウンロードした大きさが合いません。"));
                }
                string sha;
                using (var h = System.Security.Cryptography.SHA256.Create())
                using (var f = File.OpenRead(tmp))
                    sha = BitConverter.ToString(h.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                if (sha != r.AssetSha) throw new Exception(L.T("ダウンロードしたファイルの SHA-256 が、GitHub の値と合いません。"));
                // 中身が Riftgate のその版か（名前と版を、読み込まずに確かめる）
                var name = System.Reflection.AssemblyName.GetAssemblyName(tmp);
                var v = name.Version;
                if (name.Name != "Riftgate" || new Version(v.Major, v.Minor, Math.Max(0, v.Build)) != r.Version)
                    throw new Exception(L.T("ダウンロードしたファイルが、Riftgate の新しい版ではありません。"));
                if (File.Exists(NewPath)) File.Delete(NewPath);
                File.Move(tmp, NewPath);
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }

        // 置いておいた新しい版と入れ替える（動いている exe は名前を変えられる）。失敗したら元に戻して例外
        public static void Swap()
        {
            if (File.Exists(OldPath)) File.Delete(OldPath);
            File.Move(ExePath, OldPath);
            try { File.Move(NewPath, ExePath); }
            catch { File.Move(OldPath, ExePath); throw; }
        }

        // 前回の入れ替えで残った古い版を消す（起動したときに呼ぶ。消せなくても困らない）
        public static void CleanUp()
        {
            foreach (var p in new[] { OldPath, NewPath, NewPath + ".part" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }
}
