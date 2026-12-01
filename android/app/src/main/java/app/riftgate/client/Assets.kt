package app.riftgate.client

import android.content.Context
import java.io.File

// 地図データ（geoip.dat・geosite.dat）を、アプリの中から書き出す（大きさが違うときだけ）。Xray が読む
fun xrayAssetDir(ctx: Context): File {
    val dir = File(ctx.filesDir, "xray").apply { mkdirs() }
    for (name in listOf("geoip.dat", "geosite.dat")) {
        val dst = File(dir, name)
        val size = ctx.assets.openFd(name).use { it.length }
        if (dst.length() == size) continue
        val tmp = File(dir, "$name.tmp")
        ctx.assets.open(name).use { inp -> tmp.outputStream().use { inp.copyTo(it) } }
        tmp.renameTo(dst)
    }
    return dir
}
