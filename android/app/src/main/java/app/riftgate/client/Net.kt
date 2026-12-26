package app.riftgate.client

import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.Socket
import java.net.URL
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

// 今月の使用量（サーバーのお知らせ係から）
// max：このリンクで使えるデバイスの数（0 = 制限なし、-1 = わからない）、devices：このリンクを使っているデバイス（古いサーバーなら null）、now：サーバーの時刻
data class Usage(val used: Long, val cap: Long, val updated: Date?, val max: Int = -1, val devices: List<Net.Dev>? = null, val now: Date? = null,
                 val region: String? = null,   // ホストが決めた「友達がいる国」（auto / none / 国のコード。古いサーバーの cn / other は CN / none に。無ければ null）
                 val moreOk: Boolean = false,   // デバイスの数を増やすよう頼めるか（ホストが決める。古いサーバーなら false）
                 val moreN: Int = 0, val moreSt: String? = null, val moreT: Long = 0,   // 台数のお願いへのホストの返事（n 台・wait / yes / no・お願いの時刻。無ければ moreSt は null）
                 val moveLink: String? = null, val moveSig: String? = null)   // ホストが IP を変えたとき、古いサーバーに置いていく新しいリンクと署名（確かめるのは Update.move）

object Net {
    internal fun open(port: Int, url: String, timeoutMs: Int): HttpURLConnection {
        // このアプリの通信は VPN の外。中継は、Xray のこのスマホの中だけの入口（127.0.0.1）を通して使う
        val c = URL(url).openConnection(Proxy(Proxy.Type.HTTP, InetSocketAddress("127.0.0.1", port))) as HttpURLConnection
        c.connectTimeout = timeoutMs
        c.readTimeout = timeoutMs
        c.instanceFollowRedirects = false
        c.useCaches = false
        // 入口の鍵（XrayConfig が Xray を動かすたびに作る）。Android は https の CONNECT にこの見出しを付けないので、
        // 入口を通す通信は全部 http にする（中継の中は REALITY で暗号化されている）
        c.setRequestProperty("Proxy-Authorization", "Basic " + java.util.Base64.getEncoder().encodeToString((XrayConfig.user + ":" + XrayConfig.pass).toByteArray()))
        return c
    }

    private fun get204(port: Int, url: String, timeoutMs: Int = 8000): Int {
        val sw = System.nanoTime()
        val c = open(port, url, timeoutMs)
        return try {
            if (c.responseCode == 204) ((System.nanoTime() - sw) / 1_000_000).toInt().coerceAtLeast(1) else -1
        } catch (e: Exception) {
            -1
        } finally {
            c.disconnect()
        }
    }

    // つないでいる間に、ときどき測り直す「遅延」（新しい接続で 1 回。YouTube がだめなら Google）。だめなら -1
    fun latency(port: Int): Int {
        for (url in listOf("http://www.youtube.com/generate_204", "http://www.google.com/generate_204")) {
            val ms = get204(port, url)
            if (ms > 0) return ms
        }
        return -1
    }

    // 中継を通ってネットに出られるか。出られれば往復の時間（ミリ秒）、だめなら -1。
    // 最初の 1 回は準備（つなぎ始め）を含むので、2 回目を測る（3 秒で測れなければ 1 回目の値）。
    // YouTube と Google を順に試すと、だめな方の時間切れを待つので、同時に試す
    fun test(port: Int): Int {
        for (round in 0 until 3) {
            if (round > 0) Thread.sleep(1000)
            val ms = firstOk(15_000, { measure(port, "http://www.youtube.com/generate_204") }, { measure(port, "http://www.google.com/generate_204") })
            if (ms > 0) return ms
        }
        return -1
    }

    private fun measure(port: Int, url: String): Int {
        val first = get204(port, url)
        if (first <= 0) return -1
        val second = get204(port, url, 3000)
        return if (second > 0) second else first
    }

    // 同時に試し、最初に成功したもの（0 より大きい値）を、残りを待たずに返す。どれもだめ・時間切れなら -1
    internal fun firstOk(timeoutMs: Long, vararg tries: () -> Int): Int {
        val done = java.util.concurrent.LinkedBlockingQueue<Int>()
        for (t in tries) Thread { done.put(try { t() } catch (e: Throwable) { -1 }) }.start()
        val until = System.nanoTime() + timeoutMs * 1_000_000
        repeat(tries.size) {
            val ms = done.poll(until - System.nanoTime(), java.util.concurrent.TimeUnit.NANOSECONDS) ?: return -1
            if (ms > 0) return ms
        }
        return -1
    }

    // サーバー（の 443 番）まで届くか。届かない＝止まっている・IP が変わった。届くのにつながらない＝断られた
    fun reach(host: String, port: Int): Boolean {
        repeat(2) {
            try {
                Socket().use { s -> s.connect(InetSocketAddress(host, port), 5000); return true }
            } catch (e: Exception) { }
        }
        return false
    }

    // 登録の返事
    // kind：サーバーが受け付けた種類（古いサーバーは vr を知らないので android で頼み直す）
    // busy：登録や削除が 1 時間に 6 回を超えたので、サーバーが今は受け付けない
    data class Act(val id: String? = null, val video: String? = null, val unlimited: Boolean = false, val full: Boolean = false, val max: Int = 0,
                   val now: Date? = null, val devices: List<Dev> = emptyList(), val kind: String = "android", val busy: Boolean = false,
                   val moreOk: Boolean = false)   // 台数がいっぱいのとき：台数を増やすよう頼める（ホストが許可している）
    // 台数がいっぱいのときに見せる、このリンクを使っているデバイス（h は一覧の印。デバイスの ID そのものは見せない）
    data class Dev(val h: String, val kind: String, val seen: Date?, val added: Date?, val idle: Boolean,
                   val ipc: String? = null,    // サーバーが送り元の IP で決めた、中国か（cn / other / null）
                   val ipcc: String? = null)   // その IP の国のコード（JP など / null）

    // このデバイスを登録する（招待の鍵＝リンクの ID で頼み、このデバイス専用の ID をもらう）。
    // 返事が無い・古いサーバー（登録が無い）なら null（そのときはリンクの ID のままつなぐ）
    // kind：このデバイスの種類（android / vr）。同じデバイスでもう一度頼むと、サーバーは種類だけ直す
    fun activate(port: Int, invite: String, key: String, kind: String = "android"): Act? {
        val g = runCatching { java.util.UUID.fromString(invite).toString() }.getOrNull() ?: return null
        if (!Regex("^[0-9a-f]{16}$").matches(key)) return null
        fun ask(k: String): Int {
            val c = open(port, "http://info.riftgate/u/$g/activate/$k/$key", 15000)
            c.requestMethod = "POST"
            c.doOutput = true
            c.setFixedLengthStreamingMode(0)
            try { return c.responseCode } finally { c.disconnect() }
        }
        var sent = if (kind == "vr") "vr" else "android"
        try {
            var code = ask(sent)
            // vr を知らない古いサーバー（Riftgate.exe 1.3.2 まで）は 404 を返すので、android で頼み直す
            if (code == 404 && sent == "vr") { sent = "android"; code = ask(sent) }
            if (code !in 200..299) return null
        } catch (e: Exception) {
            return null
        }
        // サーバーは届いたらすぐ決める。決めるときに中継を入れ直すので、途中で 1 回切れることがある（そのあいだは読み直す）
        repeat(20) {
            Thread.sleep(1500)
            try {
                val c = open(port, "http://info.riftgate/u/$g/activate/$key", 10000)
                try {
                    if (c.responseCode == 200) {
                        val o = JSONObject(c.inputStream.bufferedReader().use { it.readText().take(4096) })
                        val max = o.optInt("max", 0)
                        if (o.optBoolean("unlimited", false)) return Act(unlimited = true, max = max, kind = sent)
                        if (o.optString("error") == "full") return Act(full = true, max = max, now = utc(o.optString("now")), devices = devs(o, "devices"), kind = sent,
                                                                       moreOk = o.optBoolean("more_ok", false))
                        if (o.optString("error") == "busy") return Act(busy = true, max = max, kind = sent)
                        val id = o.optString("id"); val video = o.optString("video")
                        if (runCatching { java.util.UUID.fromString(id); java.util.UUID.fromString(video) }.isSuccess) return Act(id = id, video = video, max = max, kind = sent)
                        return null
                    }
                } finally { c.disconnect() }
            } catch (e: Exception) { }
        }
        return null
    }

    // デバイスの一覧（形の正しいものだけ、10 台まで）
    private fun devs(o: JSONObject, k: String): List<Dev> {
        val a = o.optJSONArray(k) ?: return emptyList()
        return (0 until minOf(10, a.length())).mapNotNull { i ->
            val d = a.optJSONObject(i) ?: return@mapNotNull null
            val h = d.optString("h")
            if (!Regex("^[0-9a-f]{12}$").matches(h)) null
            else Dev(h, d.optString("kind").takeIf { it == "android" || it == "vr" } ?: "win", utc(d.optString("seen")), utc(d.optString("added")), d.optBoolean("idle", false),
                     d.optString("ipc").takeIf { it == "cn" || it == "other" }, d.optString("ipcc").takeIf { Place.isCode(it) })
        }
    }

    // 台数がいっぱいのとき、使っていないデバイス（1 日使っていないもの）を外す。外すデバイスは一覧の印（h）で選ぶ。
    // "ok"：外した（もう無かったときも）、"recent"：1 日以内に使われていて外せない、null：返事が無い・古いサーバー
    fun kick(port: Int, invite: String, key: String, h: String): String? {
        val g = runCatching { java.util.UUID.fromString(invite).toString() }.getOrNull() ?: return null
        if (!Regex("^[0-9a-f]{16}$").matches(key) || !Regex("^[0-9a-f]{12}$").matches(h)) return null
        try {
            val c = open(port, "http://info.riftgate/u/$g/kick/$key/$h", 15000)
            c.requestMethod = "POST"
            c.doOutput = true
            c.setFixedLengthStreamingMode(0)
            try { if (c.responseCode !in 200..299) return null } finally { c.disconnect() }
        } catch (e: Exception) {
            return null
        }
        repeat(20) {
            Thread.sleep(1500)
            try {
                val c = open(port, "http://info.riftgate/u/$g/activate/$key", 10000)
                try {
                    if (c.responseCode == 200) {
                        val o = JSONObject(c.inputStream.bufferedReader().use { it.readText().take(1024) })
                        if (o.optBoolean("kicked", false) || o.optString("error") == "gone") return "ok"
                        if (o.optString("error") == "recent") return "recent"
                        if (o.optString("error") == "busy") return "busy"   // 登録や削除が 1 時間に 6 回を超えた
                        return null
                    }
                } finally { c.disconnect() }
            } catch (e: Exception) { }
        }
        return null
    }

    // このデバイスで決めた国（国のコード / "" = 全部中継）と決め手を、ホストに知らせる（ホストの「デバイス」一覧に出すだけ）。
    // このデバイスだけが持つ鍵で知らせる。返事があれば（古いサーバーの「知らない」も）true、届かなければ false
    private val CODES = setOf("host", "tz", "region", "lang", "net", "sim", "keep", "probe", "ip")
    fun report(port: Int, invite: String, key: String, place: String, code: String): Boolean {
        val g = runCatching { java.util.UUID.fromString(invite).toString() }.getOrNull() ?: return true
        if (!Regex("^[0-9a-f]{16}$").matches(key) || code !in CODES || !(place == "" || Place.isCode(place))) return true
        return try {
            val c = open(port, "http://info.riftgate/u/$g/report/$key/" + (if (place == "") "none" else place) + "/$code", 15000)
            c.requestMethod = "POST"
            c.doOutput = true
            c.setFixedLengthStreamingMode(0)
            try { c.responseCode; true } finally { c.disconnect() }
        } catch (e: Exception) {
            false
        }
    }

    // 国の IP の範囲（1 行 1 つの CIDR）をサーバーから受け取る（その国のサイトを中継に通さないのに使う）。受け取れなければ null
    fun countryIps(port: Int, invite: String, cc: String): List<String>? {
        val g = runCatching { java.util.UUID.fromString(invite).toString() }.getOrNull() ?: return null
        if (!Place.isCode(cc)) return null
        return try {
            val c = open(port, "http://info.riftgate/u/$g/cc/$cc", 30000)
            try {
                if (c.responseCode != 200) null else {
                    val body = c.inputStream.bufferedReader(Charsets.US_ASCII).use { r ->   // 大きすぎるものは読まない（アメリカでも 1 MB ほど）
                        val sb = StringBuilder(); val b = CharArray(65536)
                        while (sb.length <= 8 * 1024 * 1024) { val n = r.read(b); if (n < 0) break; sb.append(b, 0, n) }
                        sb.toString()
                    }
                    if (body.length > 8 * 1024 * 1024) null else CountryIps.parse(body)
                }
            } finally { c.disconnect() }
        } catch (e: Exception) {
            android.util.Log.w("Riftgate", "country list: " + e.javaClass.simpleName)
            null
        }
    }

    // このデバイスの登録を外す（ライセンスの「この PC の認証を外す」と同じ）。このデバイスだけが持つ鍵で頼む。外せたら "ok"、登録や削除が 1 時間に 6 回を超えたら "busy"、返事が無ければ null
    fun deactivate(port: Int, invite: String, key: String): String? {
        val g = runCatching { java.util.UUID.fromString(invite).toString() }.getOrNull() ?: return null
        if (!Regex("^[0-9a-f]{16}$").matches(key)) return null
        try {
            val c = open(port, "http://info.riftgate/u/$g/deactivate/$key", 15000)
            c.requestMethod = "POST"
            c.doOutput = true
            c.setFixedLengthStreamingMode(0)
            try { if (c.responseCode !in 200..299) return null } finally { c.disconnect() }
        } catch (e: Exception) {
            return null
        }
        repeat(20) {
            Thread.sleep(1500)
            try {
                val c = open(port, "http://info.riftgate/u/$g/activate/$key", 10000)
                try {
                    if (c.responseCode == 200) {
                        val o = JSONObject(c.inputStream.bufferedReader().use { it.readText().take(1024) })
                        if (o.optBoolean("removed", false)) return "ok"
                        if (o.optString("error") == "busy") return "busy"
                    }
                } finally { c.disconnect() }
            } catch (e: Exception) { }
        }
        return null
    }

    // ホストに「デバイスの数を n 台に増やして」と頼む。サーバーはお願いを置くだけで、決めるのはホスト（毎回ホストの PC で答える）。
    // 受け取られたらサーバーの時刻（返事を見分ける印）、許可されていない・今より多くないなら -1、届かない・古いサーバーなら 0
    fun askMore(port: Int, invite: String, n: Int): Long {
        val g = runCatching { java.util.UUID.fromString(invite).toString() }.getOrNull() ?: return 0
        if (n !in 2..10) return 0
        return try {
            val c = open(port, "http://info.riftgate/u/$g/more/$n", 15000)
            c.requestMethod = "POST"
            c.doOutput = true
            c.setFixedLengthStreamingMode(0)
            try {
                when (c.responseCode) {
                    202 -> JSONObject(c.inputStream.bufferedReader().use { it.readText().take(256) }).optLong("t", 0).coerceAtLeast(0)
                    403 -> -1
                    else -> 0
                }
            } finally { c.disconnect() }
        } catch (e: Exception) {
            android.util.Log.w("Riftgate", "more: " + e.javaClass.simpleName)
            0
        }
    }

    // 送ったお願いの返事：「yes」（増えた）・「no」（断られた）・「wait」（まだ）。お願いしていなければ null。
    // 返事を見分けるのはお願いの時刻（同じ時刻の返事だけ使う）。台数が頼んだ数以上になっていれば、返事が無くても「yes」
    fun moreAnswer(askN: Int, askT: Long, u: Usage?): String? {
        if (askN <= 0 || askT <= 0) return null
        if (u == null) return "wait"
        if (u.max == 0 || u.max >= askN) return "yes"
        if (u.moreT == askT && u.moreSt == "yes") return "yes"
        if (u.moreT == askT && u.moreSt == "no") return "no"
        // 同じリンクの別のデバイスが後から頼み、このお願いはサーバーで置き換わった（返事はもう来ない）
        if (u.moreSt != null && u.moreT > askT) return "gone"
        return "wait"
    }

    fun usage(port: Int, uuid: String): Usage? = try {
        val c = open(port, "http://info.riftgate/u/" + java.util.UUID.fromString(uuid), 15000)
        try {
            if (c.responseCode != 200) null else {
                // 終わりまで読む（1 回の read では途中までしか来ないことがある）。大きすぎる返事は読まない
                val body = c.inputStream.bufferedReader().use { r ->
                    val sb = StringBuilder(); val b = CharArray(8192)
                    while (sb.length < 65536) { val n = r.read(b); if (n < 0) break; sb.append(b, 0, n) }
                    sb.toString()
                }
                val o = JSONObject(body)
                val used = o.optLong("used", -1); val cap = o.optLong("cap", -1)
                val mo = o.optJSONObject("more")
                val moreSt = mo?.optString("st")?.takeIf { it == "wait" || it == "yes" || it == "no" }
                val moreN = mo?.optInt("n", 0)?.coerceIn(0, 10) ?: 0
                val moreT = mo?.optLong("t", 0)?.coerceAtLeast(0) ?: 0
                if (used < 0 || cap <= 0) null
                else Usage(used, cap, utc(o.optString("updated")), if (o.has("max")) o.optInt("max", -1).coerceIn(-1, 100) else -1,
                           if (o.has("list")) devs(o, "list") else null, utc(o.optString("now")),
                           o.optString("place").takeIf { it == "auto" || it == "none" || Place.isCode(it) }
                               ?: when (o.optString("region")) { "cn" -> "CN"; "other" -> "none"; "auto" -> "auto"; else -> null },
                           o.optBoolean("more_ok", false), moreN, if (moreN > 0 && moreT > 0) moreSt else null, moreT,
                           o.optJSONObject("move")?.optString("link")?.takeIf { it.isNotEmpty() && it.length <= 2000 },
                           o.optJSONObject("move")?.optString("sig")?.takeIf { it.isNotEmpty() && it.length <= 200 })
            }
        } finally {
            c.disconnect()
        }
    } catch (e: Exception) {
        android.util.Log.w("Riftgate", "usage: " + e.javaClass.simpleName + ": " + e.message)
        null
    }

    private fun utc(s: String?): Date? {
        if (s.isNullOrEmpty()) return null
        for (p in listOf("yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ssXXX", "yyyy-MM-dd HH:mm:ss")) {
            try {
                return SimpleDateFormat(p, Locale.US).apply { timeZone = TimeZone.getTimeZone("UTC") }.parse(s)
            } catch (e: Exception) { }
        }
        return null
    }
}
