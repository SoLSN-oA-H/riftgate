package app.riftgate.client

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

// 「台数を増やしてもらう」のお願いへの返事の読み方（Net.moreAnswer）。
// 返事はお願いの時刻（t）で見分け、別のお願いへの返事は使わない。台数が頼んだ数以上になっていれば、返事が無くても「増えた」
class MoreAnswerTest {
    private fun u(max: Int, st: String? = null, n: Int = 0, t: Long = 0) = Usage(1, 10, null, max = max, moreN = n, moreSt = st, moreT = t)

    @Test fun noRequest() {
        assertNull(Net.moreAnswer(0, 0, u(2)))
        assertNull(Net.moreAnswer(4, 0, u(2)))
    }

    @Test fun waitingWhenNoAnswerYet() {
        assertEquals("wait", Net.moreAnswer(4, 100, null))
        assertEquals("wait", Net.moreAnswer(4, 100, u(2)))
        assertEquals("wait", Net.moreAnswer(4, 100, u(2, "wait", 4, 100)))
    }

    @Test fun approvedByLimit() {
        assertEquals("yes", Net.moreAnswer(4, 100, u(4)))
        assertEquals("yes", Net.moreAnswer(4, 100, u(5)))
        assertEquals("yes", Net.moreAnswer(4, 100, u(0)))   // 制限なしにしてもらえた
        assertEquals("yes", Net.moreAnswer(4, 100, u(2, "yes", 4, 100)))
    }

    @Test fun declinedOnlyForThisRequest() {
        assertEquals("no", Net.moreAnswer(4, 100, u(2, "no", 4, 100)))
        // 前のお願いへの「断る」は、新しいお願いの返事にしない
        assertEquals("wait", Net.moreAnswer(4, 200, u(2, "no", 4, 100)))
    }

    @Test fun replacedByLaterRequest() {
        // 同じリンクの別のデバイスが後から頼んだ：このお願いへの返事はもう来ない
        assertEquals("gone", Net.moreAnswer(4, 100, u(2, "no", 5, 200)))
        assertEquals("gone", Net.moreAnswer(4, 100, u(2, "wait", 5, 200)))
        // 後のお願いで台数が増えていれば、こちらも「増えた」
        assertEquals("yes", Net.moreAnswer(4, 100, u(5, "yes", 5, 200)))
    }
}
