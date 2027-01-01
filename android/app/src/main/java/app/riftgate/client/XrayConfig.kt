package app.riftgate.client

import org.json.JSONArray
import org.json.JSONObject

// Xray の設定。Windows 版の全局モード（client/Core.cs の Xray.TunConfig）と同じ決まり：
// ・スマホ全体の通信（UDP も）を中継に通す。中国の決まり（china）のときは、中国のサイトとテンセント（QQ・WeChat）は直接
// ・DNS は Xray が中継の先（1.1.1.1 など）で引く。中国の決まりのときは、中国のサイト名だけ中国の DNS（223.5.5.5）で直接
// ・IPv6 は止める（中継は IPv4 だけ。止めるとアプリはすぐ IPv4 でつなぎ直す）
// 違うところ：Android では、このアプリ自身（＝Xray の通信）と QQ・WeChat を VPN の外に出す（RiftVpnService）
object XrayConfig {
    const val TUN_ADDRESS = "172.19.0.1"
    const val TUN_PREFIX = 30
    const val TUN_DNS = "172.19.0.2"
    const val TUN_ADDRESS6 = "fdfe:dcba:9876::1"
    const val TUN_PREFIX6 = 126

    private fun obj(vararg kv: Pair<String, Any?>) = JSONObject().apply { kv.forEach { put(it.first, it.second) } }
    private fun arr(vararg v: Any?) = JSONArray().apply { v.forEach { put(it) } }

    // このスマホの中の入口（127.0.0.1）の鍵。Xray を動かすたびに作り直す。
    // 入口はどのアプリからも届くので、鍵が無いと、VPN の外に出した QQ・WeChat などが中継を使えてしまう（サーバーの IP も知られる）
    @Volatile var user = ""; private set
    @Volatile var pass = ""; private set
    private fun rnd(): String {
        val b = ByteArray(16); java.security.SecureRandom().nextBytes(b)
        return b.joinToString("") { "%02x".format(it) }
    }
    private fun httpIn(port: Int): JSONObject {
        user = rnd(); pass = rnd()
        return obj(
            "tag" to "http", "listen" to "127.0.0.1", "port" to port, "protocol" to "http",
            "settings" to obj("accounts" to arr(obj("user" to user, "pass" to pass))),
        )
    }
    // 入口から出られるのは、このアプリが使う宛先だけ（登録・使用量と、接続の確かめ）
    private val HTTP_HOSTS = arr("full:info.riftgate", "full:www.youtube.com", "full:www.google.com")
    private fun httpRules() = listOf(
        obj("inboundTag" to arr("http"), "domain" to HTTP_HOSTS, "outboundTag" to "proxy"),
        obj("inboundTag" to arr("http"), "outboundTag" to "block"),
    )

    private fun proxy(l: VlessLink, tag: String = "proxy") = obj(
        "tag" to tag, "protocol" to "vless",
        "settings" to obj("address" to l.host, "port" to l.port, "id" to l.id, "flow" to l.flow, "encryption" to "none"),
        "streamSettings" to obj(
            "network" to l.type, "security" to "reality",
            "realitySettings" to obj("serverName" to l.sni, "fingerprint" to l.fp, "password" to l.pbk, "shortId" to l.sid),
        ),
    )

    // 登録や確かめのときだけ使う：このスマホの中の入口（127.0.0.1）から中継へ。スマホ全体の通信は変えない
    fun plain(l: VlessLink, httpPort: Int): String = obj(
        "log" to obj("loglevel" to "error", "access" to "none"),
        "inbounds" to arr(httpIn(httpPort)),
        "outbounds" to arr(proxy(l), obj("tag" to "block", "protocol" to "blackhole")),
        "routing" to obj("domainStrategy" to "AsIs", "rules" to JSONArray(httpRules())),
    ).toString()

    // 中継を通すと開けないサイト。どの国の決まりでも直接つなぐ（Windows の client/Core.cs の DirectSites と同じに保つ）
    private val DIRECT_SITES = arr("domain:avtrdb.com")

    // place：友達がいる国（Place.decide で決める。その国のサイトは直接。"" = 全部中継）。countryIps：その国の IP の範囲（中国・ロシア・イラン以外）
    private val GENERIC_TLDS = setOf("AC", "AD", "AI", "AM", "AS", "BZ", "CC", "CD", "CO", "CX", "DJ", "FM", "GG", "GL", "IM", "IO", "IS", "LA", "LI", "LY",
        "MD", "ME", "MS", "MU", "NU", "PW", "SC", "SH", "SO", "ST", "SU", "TK", "TO", "TV", "VC", "VG", "WS")

    private fun placeDirect(place: String, countryIps: List<String>?): List<JSONObject> = when {
        place == "CN" -> listOf(
            obj("domain" to arr("geosite:tencent"), "outboundTag" to "direct"),
            obj("domain" to arr("geosite:cn", "geosite:private"), "outboundTag" to "direct"),
            obj("ip" to arr("geoip:cn", "geoip:private"), "outboundTag" to "direct"),
        )
        // ロシア・イラン：アプリに入っている一覧（その国のサイト・銀行・役所・支払い）と、その国の IP
        place == "RU" -> listOf(
            obj("domain" to arr("geosite:category-ru", "geosite:category-gov-ru", "geosite:category-bank-ru", "geosite:located-in-ru", "geosite:tld-ru",
                                "domain:ru", "domain:su", "domain:xn--p1ai", "geosite:private"), "outboundTag" to "direct"),
            obj("ip" to arr("geoip:ru", "geoip:private"), "outboundTag" to "direct"),
        )
        place == "IR" -> listOf(
            obj("domain" to arr("geosite:category-ir", "geosite:category-bank-ir", "geosite:category-gov-ir", "geosite:category-payment-ir", "geosite:located-in-ir",
                                "domain:ir", "geosite:private"), "outboundTag" to "direct"),
            obj("ip" to arr("geoip:ir", "geoip:private"), "outboundTag" to "direct"),
        )
        // ほかの国：その国のドメイン（.jp など）と、サーバーから受け取ったその国の IP の範囲
        // .io・.tv・.me などは国に関係なく世界中で使われるので、国のドメインとしては直接にしない（その国の IP の範囲だけ）
        Place.isCode(place) -> listOf(
            obj("domain" to JSONArray((if (place in GENERIC_TLDS) emptyList() else if (place == "GB") listOf("domain:uk", "domain:gb") else listOf("domain:" + place.lowercase())) + "geosite:private"), "outboundTag" to "direct"),
            obj("ip" to JSONArray((countryIps ?: emptyList()) + "geoip:private"), "outboundTag" to "direct"),
        )
        else -> listOf(
            obj("domain" to arr("geosite:private"), "outboundTag" to "direct"),
            obj("ip" to arr("geoip:private"), "outboundTag" to "direct"),
        )
    }

    fun tun(l: VlessLink, httpPort: Int, place: String = "CN", countryIps: List<String>? = null): String {
        val china = place == "CN"
        val hostIsIp = Regex("^\\d{1,3}(\\.\\d{1,3}){3}$").matches(l.host)
        val rules = JSONArray(httpRules())
        for (r in listOf(
            obj("inboundTag" to arr("tun"), "port" to "53", "outboundTag" to "dns-out"),
            obj("inboundTag" to arr("dns-internal"), "ip" to arr("223.5.5.5"), "outboundTag" to "direct"),
            obj("inboundTag" to arr("dns-internal"), "outboundTag" to "proxy"),
            obj("inboundTag" to arr("tun"), "ip" to arr("::/0"), "outboundTag" to "block"),
            // 中継サーバーそのものへの通信は直接
            if (hostIsIp) obj("ip" to arr(l.host), "outboundTag" to "direct") else obj("domain" to arr("full:" + l.host), "outboundTag" to "direct"),
        )) rules.put(r)
        rules.put(obj("domain" to DIRECT_SITES, "outboundTag" to "direct"))
        // 友達がいる国のサイトは直接（銀行・役所・買い物などが、いつもの国の IP から見えるように）。全部中継のときは家の中（LAN）だけ直接
        for (r in placeDirect(place, countryIps)) rules.put(r)
        val http = httpIn(httpPort).put("sniffing", obj("enabled" to true, "destOverride" to arr("http", "tls"), "routeOnly" to true))
        return obj(
            "log" to obj("loglevel" to "error", "access" to "none"),
            "dns" to obj(
                "tag" to "dns-internal", "queryStrategy" to "UseIPv4",
                "servers" to if (china) arr(obj("address" to "223.5.5.5", "domains" to arr("geosite:cn"), "skipFallback" to true), "1.1.1.1", "8.8.8.8")
                              else arr("1.1.1.1", "8.8.8.8"),   // 中国以外では、中国の DNS は使わない
            ),
            "inbounds" to arr(
                // 接続の確認・使用量の確認用（このスマホの中だけ）
                http,
                obj(
                    "tag" to "tun", "protocol" to "tun",
                    "settings" to obj("name" to "riftgate", "MTU" to 1500),
                    "sniffing" to obj("enabled" to true, "destOverride" to arr("http", "tls", "quic"), "routeOnly" to false),
                ),
            ),
            "outbounds" to arr(
                proxy(l),
                obj("tag" to "direct", "protocol" to "freedom", "settings" to obj("domainStrategy" to "UseIPv4")),
                obj("tag" to "block", "protocol" to "blackhole"),
                obj("tag" to "dns-out", "protocol" to "dns"),
            ),
            "routing" to obj("domainStrategy" to "AsIs", "rules" to rules),
        ).toString()
    }
}
