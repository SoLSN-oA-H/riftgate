package app.riftgate.client

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

// 同時に試す部品（Net.firstOk）：成功したら残りを待たない・全部だめなら -1・時間切れで戻る
class FirstOkTest {
    private fun timed(f: () -> Int): Pair<Int, Long> { val t = System.nanoTime(); val r = f(); return r to (System.nanoTime() - t) / 1_000_000 }

    @Test fun returnsFirstSuccessWithoutWaiting() {
        val (r, ms) = timed { Net.firstOk(10_000, { Thread.sleep(5000); 1 }, { Thread.sleep(50); 42 }) }
        assertEquals(42, r); assertTrue("$ms ms", ms < 2000)
    }
    @Test fun fastFailureWaitsForTheOther() = assertEquals(7, Net.firstOk(10_000, { throw RuntimeException("x") }, { Thread.sleep(200); 7 }))
    @Test fun allFail() = assertEquals(-1, Net.firstOk(10_000, { -1 }, { throw RuntimeException("x") }))
    @Test fun timesOut() {
        val (r, ms) = timed { Net.firstOk(200, { Thread.sleep(5000); 1 }) }
        assertEquals(-1, r); assertTrue("$ms ms", ms < 2000)
    }
}
