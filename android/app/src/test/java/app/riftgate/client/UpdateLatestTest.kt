package app.riftgate.client

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.math.BigInteger
import java.net.ServerSocket
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.util.Base64

// Update.latest を、手元の偽の入口（127.0.0.1 の HTTP の中継）につないで、取りに行く場所・入口の鍵の見出し・
// 中身の読み取り・署名の確かめまでを通しで試す（本物の端末とサーバーが無くても確かめられる部分）
class UpdateLatestTest {
    private val b64 = Base64.getUrlEncoder().withoutPadding()

    // Windows の鍵の形（"ECS1" + 32 + X + Y）と、その鍵で r・s を並べた 64 バイトの署名を作る
    private class Signer {
        val kp = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        private fun fix(v: BigInteger): ByteArray {
            val b = v.toByteArray()
            return if (b.size >= 32) b.copyOfRange(b.size - 32, b.size) else ByteArray(32 - b.size) + b
        }
        val rk: String get() {
            val w = (kp.public as ECPublicKey).w
            return Base64.getUrlEncoder().withoutPadding().encodeToString(byteArrayOf(0x45, 0x43, 0x53, 0x31, 0x20, 0, 0, 0) + fix(w.affineX) + fix(w.affineY))
        }
        fun sign(msg: String): String {
            val der = Signature.getInstance("SHA256withECDSA").run { initSign(kp.private); update(msg.toByteArray(Charsets.UTF_8)); sign() }
            // DER（30 len 02 lr r 02 ls s）から r と s を取り出す
            var i = 2
            if (der[1].toInt() and 0x80 != 0) i += der[1].toInt() and 0x7f
            val lr = der[i + 1].toInt(); val r = BigInteger(1, der.copyOfRange(i + 2, i + 2 + lr)); i += 2 + lr
            val ls = der[i + 1].toInt(); val s = BigInteger(1, der.copyOfRange(i + 2, i + 2 + ls))
            return Base64.getUrlEncoder().withoutPadding().encodeToString(fix(r) + fix(s))
        }
    }

    private class Seen { @Volatile var line = ""; @Volatile var auth = false }

    // 1 回だけ答える偽の入口。届いた最初の行と、入口の鍵の見出しがあったかを覚える
    private fun serve(status: String, body: String, seen: Seen): Int {
        val ss = ServerSocket(0, 1, java.net.InetAddress.getLoopbackAddress())
        Thread {
            ss.use { s ->
                s.accept().use { c ->
                    val r = c.getInputStream().bufferedReader(Charsets.ISO_8859_1)
                    seen.line = r.readLine() ?: ""
                    while (true) {
                        val h = r.readLine() ?: break
                        if (h.isEmpty()) break
                        if (h.startsWith("Proxy-Authorization: Basic ", ignoreCase = true)) seen.auth = true
                    }
                    val b = body.toByteArray(Charsets.UTF_8)
                    c.getOutputStream().apply {
                        write(("HTTP/1.1 $status\r\nContent-Type: application/json\r\nContent-Length: ${b.size}\r\nConnection: close\r\n\r\n").toByteArray(Charsets.ISO_8859_1))
                        write(b); flush()
                    }
                }
            }
        }.apply { isDaemon = true }.start()
        return ss.localPort
    }

    private val sha = "0123456789abcdef".repeat(4)

    private fun json(k: Signer, code: Long = 24, name: String = "0.4.6", size: Long = 24926753, sigOf: String? = null): String {
        val sig = sigOf ?: k.sign("riftgate-android-update\n$code\n$name\n$sha\n$size")
        return """{"code":$code,"name":"$name","sha256":"$sha","size":$size,"sig":"$sig"}"""
    }

    @Test fun signedInfoIsReadThroughTheInlet() {
        val k = Signer()
        val seen = Seen()
        val port = serve("200 OK", json(k), seen)
        val u = Update.latest(port, k.rk)
        assertEquals(Update.Info(24, "0.4.6", sha, 24926753), u)
        assertEquals("GET http://info.riftgate/client/android.json HTTP/1.1", seen.line)
        assertTrue("入口の鍵の見出しが付いていない", seen.auth)
    }

    @Test fun noServerKeyMeansNoUpdate() = assertNull(Update.latest(1, null))

    @Test fun notFoundMeansNoUpdate() {
        val k = Signer()
        assertNull(Update.latest(serve("404 Not Found", "", Seen()), k.rk))
    }

    // 形のおかしい情報は、署名を確かめる前に断る
    @Test fun badFieldsAreRejected() {
        val k = Signer()
        assertNull(Update.latest(serve("200 OK", json(k, code = 0), Seen()), k.rk))
        assertNull(Update.latest(serve("200 OK", json(k, name = "0.4.6-x"), Seen()), k.rk))
        assertNull(Update.latest(serve("200 OK", json(k, size = 0), Seen()), k.rk))
        assertNull(Update.latest(serve("200 OK", json(k, size = 300L * 1024 * 1024), Seen()), k.rk))
        assertNull(Update.latest(serve("200 OK", json(k, sigOf = "short"), Seen()), k.rk))
        assertNull(Update.latest(serve("200 OK", "x".repeat(5000), Seen()), k.rk))   // 4096 バイトより大きい
    }
}
