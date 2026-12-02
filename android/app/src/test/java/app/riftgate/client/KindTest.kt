package app.riftgate.client

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

// VR ヘッドセットを作った会社・機種の名前で見分けられるか（スマホを VR と見間違えないか）
class KindTest {
    @Test fun vrHeadsets() {
        assertTrue(Kind.byName("Oculus", "oculus", "Quest 3"))
        assertTrue(Kind.byName("Meta", "Meta", "Meta Quest 3S"))
        assertTrue(Kind.byName("Oculus", "oculus", "Quest"))
        assertTrue(Kind.byName("Pico", "Pico", "A9210"))
        assertTrue(Kind.byName("", "", "PICO 4"))
    }

    @Test fun phonesAndTablets() {
        assertFalse(Kind.byName("Xiaomi", "Redmi", "25040RP0AG"))
        assertFalse(Kind.byName("samsung", "samsung", "SM-S918B"))
        assertFalse(Kind.byName("Google", "google", "Pixel 9"))
        assertFalse(Kind.byName("HUAWEI", "HUAWEI", "ALN-AL00"))
        assertFalse(Kind.byName(null, null, null))
    }

    @Test fun names() {
        assertEquals("VR", Kind.name("vr"))
        assertEquals("Android", Kind.name("android"))
        assertEquals("Windows", Kind.name("win"))
    }
}
