package app.riftgate.client

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

// ホストの PC（src/QrLink.cs）が作った QR の中身（rg1_samples.txt。PC 側で作ったもの）を、元のリンクと同じに戻せるか
class QrLinkTest {
    private val samples = javaClass.classLoader!!.getResourceAsStream("rg1_samples.txt")!!.bufferedReader(Charsets.UTF_8).readLines().filter { it.isNotBlank() }

    @Test fun decodesToSameLink() {
        for (line in samples) {
            val (qr, link) = line.split('\t')
            val fromQr = VlessLink.parse(qr)
            val orig = VlessLink.parse(link)
            assertNotNull("original parses", orig)
            assertNotNull("qr parses", fromQr)
            // つなぐための値は全部同じ。名前だけは、長いと QR に入れるとき縮める（前の部分が同じ）
            assertEquals(orig!!.copy(name = ""), fromQr!!.copy(name = ""))
            assertTrue(orig.name.startsWith(fromQr.name) && fromQr.name.isNotEmpty())
        }
    }

    // Windows の友達用アプリ（client/QrLink.cs。「Android で使う」→「自分のリンクの QR コード」）が作った中身も、同じように戻せるか
    @Test fun decodesClientSamples() {
        val client = javaClass.classLoader!!.getResourceAsStream("rg1_client_samples.txt")!!.bufferedReader(Charsets.UTF_8).readLines().filter { it.isNotBlank() }
        assertTrue(client.isNotEmpty())
        for (line in client) {
            val (qr, link) = line.split('\t')
            val fromQr = VlessLink.parse(qr)
            val orig = VlessLink.parse(link)
            assertNotNull("original parses", orig)
            assertNotNull("qr parses", fromQr)
            assertEquals(orig!!.copy(name = ""), fromQr!!.copy(name = ""))
            assertTrue(orig.name.startsWith(fromQr.name) && fromQr.name.isNotEmpty())
        }
    }

    // 前の空白・後ろの改行は無視して読む（チャットから貼ったときなど）
    @Test fun ignoresSurroundingWhitespace() {
        val qr = samples.first().split('\t')[0]
        assertNotNull(VlessLink.parse("  $qr"))
        assertNotNull(VlessLink.parse(qr + "\r\n"))
    }

    @Test fun rejectsBrokenQr() {
        val qr = samples.first().split('\t')[0]
        // 1 文字変えたら（壊れたら）読まない
        val broken = qr.substring(0, 20) + (if (qr[20] == 'A') 'B' else 'A') + qr.substring(21)
        assertNull(QrLink.decode(broken))
        assertNull(QrLink.decode("RG1:"))
        assertNull(QrLink.decode("RG1:hello"))
    }
}
