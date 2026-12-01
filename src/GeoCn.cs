using System;
using System.IO;
using System.Net;
using System.Text;

namespace Riftgate
{
    // 中国の IP の範囲を、Xray の geoip.dat（このアプリに入れてある）から取り出す。
    // サーバーに置いて、友達のデバイスの送り元の IP が中国かを決めるのに使う（外の「IP の場所を調べるサービス」には聞かない）。
    // geoip.dat は protobuf：GeoIPList { repeated GeoIP entry = 1 }、GeoIP { string country_code = 1; repeated CIDR cidr = 2 }、CIDR { bytes ip = 1; uint32 prefix = 2 }
    static class GeoCn
    {
        static string cached;

        // 1 行 1 つの CIDR（例：1.0.1.0/24）
        public static string List()
        {
            if (cached != null) return cached;
            byte[] data;
            using (var s = typeof(GeoCn).Assembly.GetManifestResourceStream("Riftgate.geoip.dat"))
            {
                if (s == null) throw new Exception("geoip.dat が見つかりません");
                using (var m = new MemoryStream()) { s.CopyTo(m); data = m.ToArray(); }
            }
            var sb = new StringBuilder();
            int pos = 0;
            while (pos < data.Length)
            {
                ulong key = Varint(data, ref pos);
                if (key != ((1 << 3) | 2)) { Skip(data, ref pos, key); continue; }   // entry 以外は飛ばす
                int len = (int)Varint(data, ref pos);
                int end = checked(pos + len);
                if (end > data.Length) throw new Exception("geoip.dat の形が正しくありません");
                ReadEntry(data, pos, end, sb);
                pos = end;
            }
            if (sb.Length == 0) throw new Exception("geoip.dat に中国の範囲がありません");
            return cached = sb.ToString();
        }

        // 1 つの国。中国（CN）のときだけ、範囲を書き足す
        static void ReadEntry(byte[] d, int pos, int end, StringBuilder sb)
        {
            string code = null;
            var found = new StringBuilder();
            while (pos < end)
            {
                ulong key = Varint(d, ref pos);
                int field = (int)(key >> 3);
                if ((key & 7) != 2) { Skip(d, ref pos, key); continue; }
                int len = (int)Varint(d, ref pos);
                int e = checked(pos + len);
                if (e > end) throw new Exception("geoip.dat の形が正しくありません");
                if (field == 1) code = Encoding.ASCII.GetString(d, pos, len);
                else if (field == 2) Cidr(d, pos, e, found);
                pos = e;
            }
            if (string.Equals(code, "CN", StringComparison.OrdinalIgnoreCase)) sb.Append(found);
        }

        static void Cidr(byte[] d, int pos, int end, StringBuilder sb)
        {
            byte[] ip = null;
            int prefix = -1;
            while (pos < end)
            {
                ulong key = Varint(d, ref pos);
                int field = (int)(key >> 3);
                if (field == 1 && (key & 7) == 2)
                {
                    int len = (int)Varint(d, ref pos);
                    if (pos + len > end) return;
                    ip = new byte[len];
                    Array.Copy(d, pos, ip, 0, len);
                    pos += len;
                }
                else if (field == 2 && (key & 7) == 0) prefix = (int)Varint(d, ref pos);
                else Skip(d, ref pos, key);
            }
            if (ip == null || (ip.Length != 4 && ip.Length != 16) || prefix < 0 || prefix > ip.Length * 8) return;
            sb.Append(new IPAddress(ip)).Append('/').Append(prefix).Append('\n');
        }

        static ulong Varint(byte[] d, ref int pos)
        {
            ulong v = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                if (pos >= d.Length) throw new Exception("geoip.dat の形が正しくありません");
                byte b = d[pos++];
                v |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return v;
            }
            throw new Exception("geoip.dat の形が正しくありません");
        }

        static void Skip(byte[] d, ref int pos, ulong key)
        {
            switch (key & 7)
            {
                case 0: Varint(d, ref pos); break;
                case 1: pos += 8; break;
                case 2: pos = checked(pos + (int)Varint(d, ref pos)); break;
                case 5: pos += 4; break;
                default: throw new Exception("geoip.dat の形が正しくありません");
            }
        }
    }
}
