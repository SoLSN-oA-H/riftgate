package app.riftgate.client

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

// Xray の設定：このスマホの中の入口に鍵があり、入口から出られる宛先が決まっているか。
// 作った設定は build/xray-config-test/ に書き出す（本物の Xray で読めるかを、PC 側で `xray run -test` で確かめる）
class XrayConfigTest {
    private val link = VlessLink.parse(
        javaClass.classLoader!!.getResourceAsStream("rg1_samples.txt")!!.bufferedReader(Charsets.UTF_8).readLines().first { it.isNotBlank() }.split('\t')[1]
    )!!

    private fun check(json: String, name: String) {
        val o = JSONObject(json)
        val http = (0 until o.getJSONArray("inbounds").length()).map { o.getJSONArray("inbounds").getJSONObject(it) }.first { it.getString("tag") == "http" }
        assertEquals("127.0.0.1", http.getString("listen"))
        val acc = http.getJSONObject("settings").getJSONArray("accounts").getJSONObject(0)
        assertEquals(32, acc.getString("user").length)
        assertEquals(32, acc.getString("pass").length)
        assertEquals(XrayConfig.user, acc.getString("user"))
        assertEquals(XrayConfig.pass, acc.getString("pass"))
        val rules = o.getJSONObject("routing").getJSONArray("rules")
        val r0 = rules.getJSONObject(0); val r1 = rules.getJSONObject(1)
        assertEquals("http", r0.getJSONArray("inboundTag").getString(0)); assertEquals("proxy", r0.getString("outboundTag"))
        assertEquals("http", r1.getJSONArray("inboundTag").getString(0)); assertEquals("block", r1.getString("outboundTag"))
        assertTrue(!r1.has("domain"))
        val dir = File("build/xray-config-test").apply { mkdirs() }
        File(dir, "$name.json").writeText(json)
    }

    @Test fun plainHasLockedEntrance() {
        val a = XrayConfig.plain(link, 12345)
        val firstPass = XrayConfig.pass
        check(a, "plain")
        XrayConfig.plain(link, 12345)
        assertNotEquals("a new key every start", firstPass, XrayConfig.pass)
    }

    @Test fun tunHasLockedEntrance() = check(XrayConfig.tun(link, 12345), "tun")

    // 中継を通すと開けないサイトは、どの国の決まりでも直接
    @Test fun directSitesEverywhere() {
        for (place in listOf("", "CN", "RU", "IR", "JP", "TV")) {
            val rules = JSONObject(XrayConfig.tun(link, 12345, place = place)).getJSONObject("routing").getJSONArray("rules")
            val r = (0 until rules.length()).map { rules.getJSONObject(it) }.single { it.optString("domain").contains("avtrdb.com") }
            assertEquals("direct", r.getString("outboundTag"))
        }
    }

    // 中国以外：中国のサイト・テンセントを直接にしない、中国の DNS を使わない。家の中（LAN）だけ直接
    @Test fun tunOutsideChina() {
        val a = XrayConfig.tun(link, 12345, place = "")
        check(a, "tun_other")
        assertTrue(!a.contains("geosite:cn") && !a.contains("geoip:cn") && !a.contains("geosite:tencent"))
        assertTrue(a.contains("geosite:private") && a.contains("geoip:private"))
        val servers = JSONObject(a).getJSONObject("dns").getJSONArray("servers").toString()
        assertTrue(!servers.contains("223.5.5.5"))
        val b = XrayConfig.tun(link, 12345, place = "CN")
        assertTrue(b.contains("geosite:cn") && b.contains("geosite:tencent") && JSONObject(b).getJSONObject("dns").getJSONArray("servers").toString().contains("223.5.5.5"))
    }
}
