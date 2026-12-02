package app.riftgate.client

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

// ホストの PC（Windows の CNG の ECDsaCng）で作った署名を、Android の側で確かめられるか
class UpdateTest {
    private val rk = "RUNTMSAAAAAkcFGc7FEFYbcCgyDqnlDgGgopCIKlez5V-ileCbSy-Pad3iSf81DEHVRnALOsmCRh5RPmezuHkWtMf3LMLH9E"
    private val sig = "NWfxEUM9vfOjN-z0vFt4J_LFscmbx5duldnFLkrkhG6TevefHC7I7FSpNENqI9m0Erb7798X3iUIJFroiRB9LA"
    private val msg = "riftgate-android-update\n23\n0.4.5\n" + "ab".repeat(32) + "\n24916989"

    @Test fun windowsSignatureVerifies() = assertTrue(Update.verify(rk, msg, sig))

    // 同じ鍵の署名 12 個（r・s の最初のバイトが 0x80 以上のもの・小さいものを含む。DER に直すときに 0 を足す・足さないの両方）
    @Test fun manySignaturesVerify() {
        val k = "RUNTMSAAAABZhvgul-Qz8Ku0cyl0Ja1EC-qpQNt5XxfnCZ0S9yq1BIinI7K1N0pvy_ioibB6FIgnGIpAuj2SQOXBmQeCp6YO"
        val sigs = listOf(
            "6_JKUZ2Wxhxv1iu2u5T-aXq651TQqU7WCZqCfu0WyAhu9MnxNJnI8VWbrXjqddaeQRuvhMK9LSTbEj23Zp7YyA",
            "sLYBv-_uU1VK6h59tWsKYpZSf3Z0NU_fjFQ6gFLOaqBNAUgp31XWjKKyIX_AIH0faNr9-4_SNrTYhiYE8Y27WQ",
            "V51MQiEwSqIRubO9Thv1RSgFjPxQEsVgy6WvtGJSGXVQuefhOixyBPRwElp5yyR4qI1Xy_AIUxQ9kudvRQjOAg",
            "Z0oIaxVC5J865jCmzY5S3ahaJaiZHHdB8bsQae_mFZ-PUYGRBY4lc2xmkPqHzQWDILV3324jarp6acvaAOGUjA",
            "lylwN__Tjd8PhveCfRc6pDnv7phdyGz-7UTxUyeeAxB1pODbeIzEX1qppnoIH_R6O80Mzd6F1TcE2b2ZEkwIaQ",
            "p_vtEeFvg7T-JVa6Sjq7cngN5Sq1Ya18QL4gMtP72VJRWi4BEeeTeQK00QGTOS8zxy_lDFCd61Qwg3fSj78Z_A",
            "MuNvkuhhBlK9urTeiOP1aElkJ5yMmAA8azXSwSv4Vv100nbXz8yJ3JVMbrCZW5_80zxqEHSnxndQSoqOq8heMw",
            "WbX-UNggY38I2Y007iM1fDCM8gmb8WED3M_x5hZoN3XIq5fal_2qoEMlpJKyU_B04R7tmkqmMHlXLwIa1L21wg",
            "q7rE2MJmQYHRToe4dmfJzNfAo2ChnKkTuPXNDJK251Hr-tler7ra67gKfFbS0ZnxJIyLSpmaTyG4s_8dK02v2g",
            "AtCRdAyvq6bNwgMiOD5CmSHfz12Moog4YxVrRs1_TyFRASha1iLadRZRoIidiBYKg7LzEXe9bErdaA5DMSYVYQ",
            "-wpWQEzQ634kPqwX-gGwSY_Y4luwWN0H2cLOR7LFR9DGP89kwrCl2BW9_8V-Zsy9OPFPaKkSPLC9IuIDVJcBOg",
            "4uvR20JrqaNF4N8FPdj5vRcj3kXRIQmuJ0lx1YghoCSnNaL-vPZH13BSB3MvfeCc6stHmFQ-cptDWn3-1frf9g")
        for (s in sigs) assertTrue(s, Update.verify(k, msg, s))
        assertFalse(Update.verify(rk, msg, sigs[0]))   // 別の鍵の署名
    }

    @Test fun changedMessageFails() {
        assertFalse(Update.verify(rk, msg.replace("\n23\n", "\n24\n"), sig))
        assertFalse(Update.verify(rk, msg.replace("24916989", "24916990"), sig))
    }

    @Test fun brokenKeyOrSignatureFails() {
        assertFalse(Update.verify(rk.replaceRange(20, 21, if (rk[20] == 'A') "B" else "A"), msg, sig))
        assertFalse(Update.verify(rk, msg, sig.replaceRange(10, 11, if (sig[10] == 'A') "B" else "A")))
        assertFalse(Update.verify(rk, msg, sig.dropLast(4)))
        assertFalse(Update.verify("", msg, sig))
        assertFalse(Update.verify(rk, msg, "!!"))
    }
}
