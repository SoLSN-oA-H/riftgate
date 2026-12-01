using System;
using System.Collections.Generic;
using System.Globalization;

namespace Riftgate
{
    // 国・地域のコード（JP など。サーバーが IP の登録機関の一覧で決めたもの）を、アプリの言語の名前にする（表示だけ）
    static class CountryNames
    {
        // コード, 日本語, English, 中文, 한국어
        static readonly string[] Table =
        {
            "CN|中国|China|中国|중국",
            "JP|日本|Japan|日本|일본",
            "KR|韓国|South Korea|韩国|한국",
            "TW|台湾|Taiwan|台湾|대만",
            "HK|香港|Hong Kong|香港|홍콩",
            "MO|マカオ|Macao|澳门|마카오",
            "MN|モンゴル|Mongolia|蒙古|몽골",
            "SG|シンガポール|Singapore|新加坡|싱가포르",
            "MY|マレーシア|Malaysia|马来西亚|말레이시아",
            "TH|タイ|Thailand|泰国|태국",
            "VN|ベトナム|Vietnam|越南|베트남",
            "PH|フィリピン|Philippines|菲律宾|필리핀",
            "ID|インドネシア|Indonesia|印度尼西亚|인도네시아",
            "KH|カンボジア|Cambodia|柬埔寨|캄보디아",
            "LA|ラオス|Laos|老挝|라오스",
            "MM|ミャンマー|Myanmar|缅甸|미얀마",
            "IN|インド|India|印度|인도",
            "PK|パキスタン|Pakistan|巴基斯坦|파키스탄",
            "BD|バングラデシュ|Bangladesh|孟加拉国|방글라데시",
            "NP|ネパール|Nepal|尼泊尔|네팔",
            "LK|スリランカ|Sri Lanka|斯里兰卡|스리랑카",
            "KZ|カザフスタン|Kazakhstan|哈萨克斯坦|카자흐스탄",
            "AU|オーストラリア|Australia|澳大利亚|호주",
            "NZ|ニュージーランド|New Zealand|新西兰|뉴질랜드",
            "US|アメリカ|United States|美国|미국",
            "CA|カナダ|Canada|加拿大|캐나다",
            "MX|メキシコ|Mexico|墨西哥|멕시코",
            "BR|ブラジル|Brazil|巴西|브라질",
            "AR|アルゼンチン|Argentina|阿根廷|아르헨티나",
            "CL|チリ|Chile|智利|칠레",
            "CO|コロンビア|Colombia|哥伦比亚|콜롬비아",
            "PE|ペルー|Peru|秘鲁|페루",
            "GB|イギリス|United Kingdom|英国|영국",
            "IE|アイルランド|Ireland|爱尔兰|아일랜드",
            "FR|フランス|France|法国|프랑스",
            "DE|ドイツ|Germany|德国|독일",
            "NL|オランダ|Netherlands|荷兰|네덜란드",
            "BE|ベルギー|Belgium|比利时|벨기에",
            "LU|ルクセンブルク|Luxembourg|卢森堡|룩셈부르크",
            "CH|スイス|Switzerland|瑞士|스위스",
            "AT|オーストリア|Austria|奥地利|오스트리아",
            "IT|イタリア|Italy|意大利|이탈리아",
            "ES|スペイン|Spain|西班牙|스페인",
            "PT|ポルトガル|Portugal|葡萄牙|포르투갈",
            "GR|ギリシャ|Greece|希腊|그리스",
            "SE|スウェーデン|Sweden|瑞典|스웨덴",
            "NO|ノルウェー|Norway|挪威|노르웨이",
            "FI|フィンランド|Finland|芬兰|핀란드",
            "DK|デンマーク|Denmark|丹麦|덴마크",
            "PL|ポーランド|Poland|波兰|폴란드",
            "CZ|チェコ|Czechia|捷克|체코",
            "HU|ハンガリー|Hungary|匈牙利|헝가리",
            "RO|ルーマニア|Romania|罗马尼亚|루마니아",
            "UA|ウクライナ|Ukraine|乌克兰|우크라이나",
            "RU|ロシア|Russia|俄罗斯|러시아",
            "TR|トルコ|Türkiye|土耳其|튀르키예",
            "IL|イスラエル|Israel|以色列|이스라엘",
            "AE|アラブ首長国連邦|United Arab Emirates|阿联酋|아랍에미리트",
            "SA|サウジアラビア|Saudi Arabia|沙特阿拉伯|사우디아라비아",
            "EG|エジプト|Egypt|埃及|이집트",
            "ZA|南アフリカ|South Africa|南非|남아프리카공화국",
            "NG|ナイジェリア|Nigeria|尼日利亚|나이지리아",
        };

        static Dictionary<string, string[]> map;

        public static bool IsCode(string code) =>
            code != null && code.Length == 2 && code[0] >= 'A' && code[0] <= 'Z' && code[1] >= 'A' && code[1] <= 'Z';

        // 表に無い国は英語の名前（Windows が知っていれば）、それも無ければコードのまま
        public static string Name(string code)
        {
            if (!IsCode(code)) return "";
            if (map == null)
            {
                var m = new Dictionary<string, string[]>();
                foreach (var row in Table) { var p = row.Split('|'); m[p[0]] = p; }
                map = m;
            }
            if (map.TryGetValue(code, out var n))
                return n[L.Lang == "en" ? 2 : L.Lang == "zh" ? 3 : L.Lang == "ko" ? 4 : 1];
            try { return new RegionInfo(code).EnglishName; } catch { return code; }
        }

        // いくつかの国を 1 つの欄に並べるときの区切り
        public static string Separator => L.Lang == "ja" ? "・" : L.Lang == "zh" ? "、" : ", ";
    }
}
