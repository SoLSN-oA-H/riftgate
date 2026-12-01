package app.riftgate.client

import android.util.Base64
import java.io.ByteArrayOutputStream
import java.net.URI
import java.net.URLDecoder
import java.security.MessageDigest
import java.util.UUID
import java.util.zip.Inflater
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.SecretKeySpec

// 暗号化リンク（riftgate://…）を元の vless:// リンクに戻す。Windows 版（client/Core.cs の LinkCrypt）と同じ作り
object LinkCrypt {
    const val SCHEME = "riftgate://"
    internal val encKey get() = ENC
    internal val macKey get() = MAC
    private val ENC = bytes(0x1F, 0x4D, 0xD7, 0xD9, 0x87, 0xB7, 0x4D, 0x87, 0xE9, 0xED, 0xFA, 0x66, 0xC7, 0xA8, 0x1D, 0xD0, 0xA3, 0x66, 0x24, 0x0C, 0x24, 0xF7, 0x90, 0xFA, 0xCC, 0x03, 0x40, 0x6F, 0x5F, 0x72, 0xB7, 0xCC)
    private val MAC = bytes(0x2D, 0x8A, 0x8B, 0x30, 0x11, 0x1F, 0x1F, 0x39, 0xFD, 0x23, 0xE9, 0x30, 0xDC, 0x63, 0x8A, 0x13, 0xD9, 0x13, 0x83, 0x2C, 0x10, 0x2A, 0x11, 0x15, 0x28, 0x4F, 0x28, 0xF0, 0xA3, 0xEB, 0x88, 0x82)
    private val RE = Regex("riftgate://([A-Za-z0-9_-]{40,4000})", RegexOption.IGNORE_CASE)

    private fun bytes(vararg v: Int) = ByteArray(v.size) { v[it].toByte() }

    // 文章の中から riftgate://… を探して元のリンクに戻す。無い・壊れているときは null
    fun decode(text: String?): String? {
        if (text.isNullOrEmpty()) return null
        val m = RE.find(text) ?: return null
        return try {
            val all = Base64.decode(m.groupValues[1], Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP)
            if (all.size < 1 + 16 + 16 + 16 || all[0] != 1.toByte()) return null
            val bodyLen = all.size - 16
            val mac = Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(MAC, "HmacSHA256")) }.doFinal(all.copyOfRange(0, bodyLen))
            if (!MessageDigest.isEqual(mac.copyOfRange(0, 16), all.copyOfRange(bodyLen, all.size))) return null
            val aes = Cipher.getInstance("AES/CBC/PKCS5Padding")
            aes.init(Cipher.DECRYPT_MODE, SecretKeySpec(ENC, "AES"), IvParameterSpec(all.copyOfRange(1, 17)))
            val plain = aes.doFinal(all, 17, bodyLen - 17)
            // .NET の DeflateStream と同じ「頭の無い deflate」
            val inf = Inflater(true)
            inf.setInput(plain)
            val out = ByteArrayOutputStream()
            val buf = ByteArray(4096)
            while (!inf.finished() && out.size() < 8192) {
                val n = inf.inflate(buf)
                if (n == 0 && (inf.needsInput() || inf.needsDictionary())) break
                out.write(buf, 0, n)
            }
            inf.end()
            val link = out.toString("UTF-8")
            if (link.startsWith("vless://", ignoreCase = true)) link else null
        } catch (e: Exception) {
            null
        }
    }
}

// 友達からもらうリンク。想定どおりの形のものだけ受け付ける（おかしな値を Xray に渡さない）。Windows 版の VlessLink と同じ決まり
data class VlessLink(
    val id: String, val host: String, val port: Int, val flow: String, val security: String, val sni: String,
    val fp: String, val pbk: String, val sid: String, val type: String, val rk: String?, val name: String,
) {
    companion object {
        private val FINGERPRINTS = setOf("chrome", "firefox", "safari", "edge", "ios", "android", "random", "randomized", "360", "qq")

        fun parse(input: String?): VlessLink? {
            // Riftgate 用 QR コードの中身（RG1:…）。中に空白が入ることがある（Base45 の文字）ので、前後だけを削る
            var text = input?.trimStart() ?: return null
            if (QrLink.isQr(text)) text = QrLink.decode(text) ?: return null
            text = text.trim()
            if (text.isEmpty()) return null
            if (text.contains(LinkCrypt.SCHEME, ignoreCase = true)) text = LinkCrypt.decode(text) ?: return null
            val start = text.indexOf("vless://", ignoreCase = true)
            if (start < 0) return null
            text = text.substring(start).split(' ', '\r', '\n', '\t').first { it.isNotEmpty() }
            return try {
                val u = URI("http://" + text.substring("vless://".length))
                val q = HashMap<String, String>()
                (u.rawQuery ?: "").split('&').forEach { kv ->
                    val p = kv.split('=', limit = 2)
                    if (p.size == 2) q[p[0]] = URLDecoder.decode(p[1], "UTF-8")
                }
                val l = VlessLink(
                    id = URLDecoder.decode(u.rawUserInfo ?: "", "UTF-8"),
                    host = (u.host ?: "").trim('[', ']'),
                    port = u.port,
                    flow = q["flow"] ?: "",
                    security = q["security"] ?: "",
                    sni = q["sni"] ?: "",
                    fp = q["fp"] ?: "chrome",
                    pbk = q["pbk"] ?: "",
                    sid = q["sid"] ?: "",
                    type = q["type"] ?: "tcp",
                    rk = q["rk"]?.takeIf { Regex("^[A-Za-z0-9_-]{90,100}$").matches(it) },
                    name = URLDecoder.decode(u.rawFragment ?: "", "UTF-8").take(64),
                )
                val hasPort = Regex("@[^/?#]*:\\d+").containsMatchIn(text)
                when {
                    !hasPort || runCatching { UUID.fromString(l.id) }.isFailure || l.security != "reality" || l.type != "tcp" -> null
                    l.flow != "" && l.flow != "xtls-rprx-vision" -> null
                    l.fp !in FINGERPRINTS -> null
                    !Regex("^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$").matches(l.sni) -> null
                    !Regex("^[A-Za-z0-9_-]{43}$").matches(l.pbk) -> null
                    !Regex("^[0-9a-fA-F]{0,16}$").matches(l.sid) -> null
                    l.port < 1 || l.port > 65535 || l.host.isEmpty() -> null
                    else -> l
                }
            } catch (e: Exception) {
                null
            }
        }
    }
}
