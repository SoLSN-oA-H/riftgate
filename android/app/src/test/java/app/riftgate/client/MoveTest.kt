package app.riftgate.client

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test
import java.math.BigInteger
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.util.Base64

// ホストが IP を変えたときの新しいリンク（Update.move）。Windows 版（client/Core.cs の Info.Move）と同じ決まりで、
// ホストの PC の鍵の署名・同じ ID・同じ rk・行き先が違う、のときだけ使う
class MoveTest {
    // Windows の鍵の形（"ECS1" + 32 + X + Y）と、その鍵で r・s を並べた 64 バイトの署名を作る（UpdateLatestTest と同じ作り）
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
            var i = 2
            if (der[1].toInt() and 0x80 != 0) i += der[1].toInt() and 0x7f
            val lr = der[i + 1].toInt(); val r = BigInteger(1, der.copyOfRange(i + 2, i + 2 + lr)); i += 2 + lr
            val ls = der[i + 1].toInt(); val s = BigInteger(1, der.copyOfRange(i + 2, i + 2 + ls))
            return Base64.getUrlEncoder().withoutPadding().encodeToString(fix(r) + fix(s))
        }
    }

    private val id = "0b6f3c1e-8a52-4d1f-9f0e-3c2a1b4d5e6f"
    private val pbk = "A".repeat(43)

    private fun link(host: String, rk: String?, uuid: String = id, port: Int = 443) =
        "vless://$uuid@$host:$port?encryption=none&flow=xtls-rprx-vision&security=reality&sni=www.example.com&fp=chrome&pbk=$pbk&sid=abcd&type=tcp" +
            (if (rk != null) "&rk=$rk" else "") + "#Riftgate-test"

    @Test fun signedMoveIsUsed() {
        val k = Signer()
        val cur = VlessLink.parse(link("203.0.113.1", k.rk))!!
        val next = link("198.51.100.7", k.rk)
        val m = Update.move(cur, next, k.sign("riftgate-move\n$id\n$next"))
        assertNotNull(m)
        assertEquals("198.51.100.7", m!!.host)
        assertEquals(id, m.id)
    }

    @Test fun badSignatureIsRejected() {
        val k = Signer(); val other = Signer()
        val cur = VlessLink.parse(link("203.0.113.1", k.rk))!!
        val next = link("198.51.100.7", k.rk)
        assertNull(Update.move(cur, next, other.sign("riftgate-move\n$id\n$next")))   // ほかの鍵の署名
        assertNull(Update.move(cur, next, k.sign("riftgate-move\n$id\n" + link("198.51.100.8", k.rk))))   // ほかのリンクの署名
        assertNull(Update.move(cur, next, "short"))
        assertNull(Update.move(cur, next, null))
        assertNull(Update.move(cur, null, k.sign("riftgate-move\n$id\n$next")))
    }

    @Test fun otherIdOrKeyOrSameServerIsRejected() {
        val k = Signer(); val other = Signer()
        val cur = VlessLink.parse(link("203.0.113.1", k.rk))!!
        val otherId = "1c7a4d2f-9b63-4e20-8a1f-4d3b2c5e6f70"
        val n1 = link("198.51.100.7", k.rk, uuid = otherId)   // ほかの友達の ID
        assertNull(Update.move(cur, n1, k.sign("riftgate-move\n$otherId\n$n1")))
        val n2 = link("198.51.100.7", other.rk)   // rk が変わる（ほかの鍵に乗り換えさせない）
        assertNull(Update.move(cur, n2, other.sign("riftgate-move\n$id\n$n2")))
        val n3 = link("203.0.113.1", k.rk)   // 行き先が同じ
        assertNull(Update.move(cur, n3, k.sign("riftgate-move\n$id\n$n3")))
        val noRk = VlessLink.parse(link("203.0.113.1", null))!!   // 今のリンクに rk が無い（確かめられない）
        val n4 = link("198.51.100.7", k.rk)
        assertNull(Update.move(noRk, n4, k.sign("riftgate-move\n$id\n$n4")))
    }

    @Test fun portChangeAloneIsUsed() {
        val k = Signer()
        val cur = VlessLink.parse(link("203.0.113.1", k.rk))!!
        val next = link("203.0.113.1", k.rk, port = 8443)
        assertNotNull(Update.move(cur, next, k.sign("riftgate-move\n$id\n$next")))
    }

    @Test fun tooLongLinkIsRejected() {
        val k = Signer()
        val cur = VlessLink.parse(link("203.0.113.1", k.rk))!!
        val next = link("198.51.100.7", k.rk) + "x".repeat(2000)
        assertNull(Update.move(cur, next, k.sign("riftgate-move\n$id\n$next")))
    }
}
