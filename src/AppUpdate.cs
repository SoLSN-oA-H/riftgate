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
    // あなたの PC のアプリ（Riftgate.exe）の新しい版を、GitHub の Releases で確かめる。
    // 入れ替えは自動ではしない（ダウンロードのページを開くだけ。ダウンロードした exe を置き換えてもらう）
    static class AppUpdate
    {
        // フォークして配るときは、ここを自分のリポジトリにする
        public const string Repo = "SoLSN-oA-H/riftgate";

        public class Release { public Version Version; public string Tag; public string Url; }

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
                if (best == null || v > best.Version) best = new Release { Version = v, Tag = tag, Url = url };
            }
            return best;
        }
    }
}
