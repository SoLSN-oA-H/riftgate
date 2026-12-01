package app.riftgate.client

import android.content.Context
import android.telephony.TelephonyManager
import java.net.HttpURLConnection
import java.net.Proxy
import java.net.URL
import java.util.TimeZone

// 友達がいる国を、このスマホで決める（ホストが「自動」のとき）。Windows 版の Place と同じ決まり。
// 決めた国のサイトは中継を通さない（銀行・役所・買い物などが、いつもの国の IP から見えるように）。
// 間違えたときの損が大きいのは「規制のある国（中国・ロシア・イラン）にいるのに、その国と決めない」なので、迷ったらその国にする：
//  1. サーバーが送り元の IP で中国と決めた → 中国
//  2. 規制のある国にいる強い印（つないでいる携帯の電波・SIM・時間帯が中国・ロシア・イラン）→ その国（IP がほかの国でも）
//  3. Google・YouTube に直接（中継を通さず）つないでみる。どちらもつながらない → 中国（検閲のあるネットワーク）。IP がロシア・イランならその国
//  4. つながる → サーバーが送り元の IP で決めた国。まだ無ければ、つないでいる携帯の電波・SIM の国（つないだ直後に IP で確かめ直す）。それも無ければ全部中継
// 表示の言語・地域の形式は使わない（その国の外で、その国の言葉の形式を使っている人を間違えるため）。
// このアプリ自身の通信は VPN の外なので、つないでいる最中でも「直接」で試せる
object Place {
    private val CHINA_ZONES = setOf("Asia/Shanghai", "Asia/Chongqing", "Asia/Chungking", "Asia/Harbin", "Asia/Urumqi", "Asia/Kashgar", "PRC",
        "Asia/Hong_Kong", "Asia/Macau")   // 香港・マカオも（Windows の China Standard Time に入っているのと合わせる。中国寄りに間違えても困らない）
    private val ZONES = mapOf("Asia/Tehran" to "IR", "Iran" to "IR", "Europe/Moscow" to "RU", "W-SU" to "RU")

    fun isCode(c: String?): Boolean = c != null && Regex("^[A-Z]{2}$").matches(c)

    // 戻り値：国のコード（"" = 全部中継）と、その理由（ログ用）
    // hostPlace：ホストの設定（null / auto = 自動、none = 全部中継、国のコード。前の版の cn / other も読む）。last：前に決めた国
    // ipc：サーバーが送り元の IP で決めた、中国か（cn / other / null）。ipcc：その IP の国のコード（null はまだ・わからない）
    fun decide(ctx: Context, hostPlace: String?, last: String, ipc: String?, ipcc: String?): Pair<String, String> {
        val host = when (hostPlace) { "cn" -> "CN"; "other" -> "none"; else -> hostPlace }
        if (host == "none") return "" to "host: none"
        if (isCode(host)) return host!! to "host: $host"
        if (ipc == "cn") return "CN" to "auto: ip cn"
        censoredSign(ctx)?.let { return it.first to "auto: ${it.second} ${it.first}" }
        // 中国かどうかは Xray の一覧（ipc）で決める（登録機関の一覧の CN は、中国の会社の海外の IP のことがある）
        val ipCode = ipcc?.takeIf { isCode(it) && it != "CN" }
        val ip = if (ipCode != null) "ip $ipCode, " else if (ipc == "other") "ip other, " else ""
        val open = googleDirect()
        if (!open) return (if (ipCode == "RU" || ipCode == "IR") ipCode else "CN") to "auto: ${ip}probe failed"
        if (ipCode != null) return ipCode to "auto: ${ip}probe ok"
        val home = phoneCountry(ctx)
        if (home != null && home != "CN") return home to "auto: ${ip}probe ok, mobile network $home"
        return "" to "auto: ${ip}probe ok"
    }

    // ホストに知らせる決め手の短い名前（ホストの「デバイス」一覧に出す。理由の文そのものは送らない）
    fun code(why: String): String = when {
        why.startsWith("host") -> "host"
        why.contains(" ip ") -> "ip"
        why.contains("mobile network") -> "net"
        why.contains("sim") -> "sim"
        why.contains("timezone") -> "tz"
        why.contains("region") -> "region"
        why.contains("probe") -> "probe"
        else -> ""
    }

    // 規制のある国（中国・ロシア・イラン）にいる強い印。表示の言語・地域の形式は入れない（上の説明）
    private fun censoredSign(ctx: Context): Pair<String, String>? {
        val censored = setOf("CN", "RU", "IR")
        try {
            val tm = ctx.getSystemService(TelephonyManager::class.java)
            tm?.networkCountryIso?.uppercase()?.takeIf { it in censored }?.let { return it to "mobile network" }
            tm?.simCountryIso?.uppercase()?.takeIf { it in censored }?.let { return it to "sim" }
        } catch (e: Exception) { }
        val z = TimeZone.getDefault().id
        if (z in CHINA_ZONES) return "CN" to "timezone"
        ZONES[z]?.let { return it to "timezone" }
        return null
    }

    // つないでいる携帯の電波の国、無ければ SIM の国（JP など。わからなければ null）
    private fun phoneCountry(ctx: Context): String? = try {
        val tm = ctx.getSystemService(TelephonyManager::class.java)
        listOf(tm?.networkCountryIso, tm?.simCountryIso).map { it?.uppercase() }.firstOrNull { isCode(it) }
    } catch (e: Exception) { null }

    // 直接（VPN の外で）Google か YouTube につながるか。どちらも中国では止められている。
    // 一度の失敗（電波・混雑）で中国と間違えないよう、2 つを同時に試し、どちらもだめならもう一度試す
    fun googleDirect(): Boolean {
        repeat(2) { round ->
            if (round > 0) Thread.sleep(1000)
            val urls = listOf("https://www.google.com/generate_204", "https://www.youtube.com/generate_204")
            val ok = java.util.concurrent.atomic.AtomicBoolean(false)
            val ts = urls.map { u -> Thread { if (reach204(u)) ok.set(true) }.apply { start() } }
            ts.forEach { it.join(10_000) }
            if (ok.get()) return true
        }
        return false
    }

    private fun reach204(url: String): Boolean = try {
        val c = URL(url).openConnection(Proxy.NO_PROXY) as HttpURLConnection
        c.connectTimeout = 4000; c.readTimeout = 4000; c.instanceFollowRedirects = false; c.useCaches = false
        try { c.responseCode == 204 } finally { c.disconnect() }
    } catch (e: Exception) { false }
}

// 国ごとの IP の範囲（サーバーから受け取ったもの。中国・ロシア・イランはアプリの一覧を使うので要らない）
object CountryIps {
    private fun file(ctx: Context, cc: String) = java.io.File(ctx.filesDir, "cc-$cc.txt")

    // 形の正しい CIDR だけ。1 つでもおかしければ使わない。
    // 広すぎる範囲（IPv4 は /8、IPv6 は /16 より広い）は受け取らない（サーバーも分けて送る。0.0.0.0/0 などで全部が直接にならないように）。
    // 頭に 0 の付いた数・形の崩れた IPv6 も受け取らない（Xray が読めずにつなげなくなるのを防ぐ）
    private val OCT = "(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])"
    private val V4 = Regex("^$OCT\\.$OCT\\.$OCT\\.$OCT/([0-9]{1,2})$")
    private val V6 = Regex("^([0-9a-fA-F:]{2,39})/([0-9]{1,3})$")
    private val HEX = Regex("^[0-9a-fA-F]{1,4}$")

    private fun v6ok(a: String): Boolean {
        if (a.indexOf("::") != a.lastIndexOf("::")) return false   // :: は 1 回まで
        val parts = a.split("::")
        val groups = parts.flatMap { p -> if (p.isEmpty()) emptyList() else p.split(':') }
        if (groups.any { !HEX.matches(it) }) return false
        return if (parts.size == 2) groups.size <= 7 else groups.size == 8
    }

    fun parse(text: String): List<String>? {
        val out = ArrayList<String>()
        for (raw in text.split('\n')) {
            val s = raw.trim()
            if (s.isEmpty()) continue
            val m4 = V4.matchEntire(s)
            val ok = if (m4 != null) m4.groupValues[5].toInt() in 8..32
                     else V6.matchEntire(s)?.let { it.groupValues[2].toInt() in 16..128 && v6ok(it.groupValues[1]) } ?: false
            if (!ok) return null
            out.add(s)
            if (out.size > 100_000) return null
        }
        return out.ifEmpty { null }
    }

    fun save(ctx: Context, cc: String, list: List<String>) {
        val f = file(ctx, cc)
        val tmp = java.io.File(f.path + ".tmp")
        tmp.writeText(list.joinToString("\n") + "\n", Charsets.US_ASCII)
        if (!tmp.renameTo(f)) { f.delete(); tmp.renameTo(f) }
    }

    fun load(ctx: Context, cc: String): List<String>? = try {
        val f = file(ctx, cc)
        if (Place.isCode(cc) && f.exists()) parse(f.readText(Charsets.US_ASCII)) else null
    } catch (e: Exception) { null }

    // 受け取り直したほうがよいか（無い・7 日より古い）
    fun stale(ctx: Context, cc: String): Boolean = file(ctx, cc).let { !it.exists() || System.currentTimeMillis() - it.lastModified() > 7L * 86_400_000 }

    // サーバーから受け取る一覧が要る国か（中国・ロシア・イランはアプリの一覧、全部中継は要らない）
    fun needed(cc: String): Boolean = Place.isCode(cc) && cc != "CN" && cc != "RU" && cc != "IR"
}
