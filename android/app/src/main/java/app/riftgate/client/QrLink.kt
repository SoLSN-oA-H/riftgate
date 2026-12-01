package app.riftgate.client

import java.net.URLEncoder
import java.nio.ByteBuffer
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.SecretKeySpec

// Riftgate 用 QR コードの中身（RG1:…）を、元の vless:// リンクに戻す。
// ホストの PC（src/QrLink.cs）が、リンクの値だけを詰めて暗号化し、Base45（QR の英数字）にしたもの。直すときは両方とも直す
object QrLink {
    const val PREFIX = "RG1:"
    private const val FORMAT: Byte = 2
    private const val B45 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:"
    private val FPS = listOf("chrome", "firefox", "safari", "edge", "ios", "android", "random", "randomized", "360", "qq")

    fun isQr(text: String) = text.trimStart().startsWith(PREFIX, ignoreCase = true)

    // 戻せなければ null（形がおかしい・壊れている・別のもの）
    fun decode(text: String): String? = try {
        // 空白は Base45 の文字（真ん中に出ることがある。最後には来ない）。後ろの改行だけ落とす
        val all = base45(text.trimStart().substring(PREFIX.length).trimEnd { it.code == 13 || it.code == 10 }.uppercase())!!
        require(all.size >= 1 + 8 + 16 + 8 && all[0] == FORMAT)
        val macEnd = all.size - 8
        val mac = Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(LinkCrypt.macKey, "HmacSHA256")) }.doFinal(all.copyOfRange(0, macEnd))
        require(java.security.MessageDigest.isEqual(mac.copyOfRange(0, 8), all.copyOfRange(macEnd, all.size)))
        val iv = all.copyOfRange(1, 9) + ByteArray(8)
        val c = Cipher.getInstance("AES/CTR/NoPadding")
        c.init(Cipher.DECRYPT_MODE, SecretKeySpec(LinkCrypt.encKey, "AES"), IvParameterSpec(iv))
        val b = ByteBuffer.wrap(c.doFinal(all, 9, macEnd - 9))

        fun bytes(): ByteArray { val n = b.get().toInt() and 0xFF; return ByteArray(n).also { b.get(it) } }
        val idRaw = ByteArray(16).also { b.get(it) }
        val hex = idRaw.joinToString("") { "%02x".format(it) }
        val id = "${hex.substring(0, 8)}-${hex.substring(8, 12)}-${hex.substring(12, 16)}-${hex.substring(16, 20)}-${hex.substring(20)}"
        val host = when (b.get().toInt()) {
            4 -> ByteArray(4).also { b.get(it) }.joinToString(".") { (it.toInt() and 0xFF).toString() }
            0 -> String(bytes(), Charsets.US_ASCII)
            else -> throw IllegalArgumentException("host")
        }
        val port = b.short.toInt() and 0xFFFF
        val pbk = ByteArray(32).also { b.get(it) }
        val sid = bytes().joinToString("") { "%02x".format(it) }
        val sni = String(bytes(), Charsets.US_ASCII)
        val flags = b.get().toInt() and 0xFF
        val fp = FPS[flags shr 4]
        val xy = bytes()
        val name = String(bytes(), Charsets.UTF_8)
        val url = Base64.getUrlEncoder().withoutPadding()
        // rk は Windows の鍵の形（"ECS1" + 32 + X + Y）に戻す
        val rk = if (xy.size == 64) url.encodeToString(byteArrayOf(0x45, 0x43, 0x53, 0x31, 0x20, 0, 0, 0) + xy) else null
        fun enc(s: String) = URLEncoder.encode(s, "UTF-8").replace("+", "%20")
        "vless://$id@$host:$port?encryption=none" +
            (if (flags and 1 != 0) "&flow=xtls-rprx-vision" else "") +
            "&security=reality&sni=${enc(sni)}&fp=$fp&pbk=${url.encodeToString(pbk)}&sid=$sid&type=tcp" +
            (if (rk != null) "&rk=$rk" else "") + "#" + enc(name)
    } catch (e: Exception) {
        null
    }

    // Base45（RFC 9285）：3 文字で 2 バイト（最後が 2 文字なら 1 バイト）
    private fun base45(s: String): ByteArray? {
        if (s.length % 3 == 1) return null
        val out = java.io.ByteArrayOutputStream()
        var i = 0
        while (i < s.length) {
            val c = s.substring(i, minOf(i + 3, s.length)).map { B45.indexOf(it).also { v -> if (v < 0) return null } }
            if (c.size == 3) {
                val n = c[0] + c[1] * 45 + c[2] * 2025
                if (n > 0xFFFF) return null
                out.write(n shr 8); out.write(n and 0xFF)
            } else {
                val n = c[0] + c[1] * 45
                if (n > 0xFF) return null
                out.write(n)
            }
            i += 3
        }
        return out.toByteArray()
    }
}
