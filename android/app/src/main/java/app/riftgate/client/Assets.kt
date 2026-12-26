package app.riftgate.client

import android.content.Context
import java.io.File

// 地図データ（geoip.dat・geosite.dat）を、アプリの中から書き出す（アプリを入れ直した・更新したあとと、大きさが違うときだけ）。Xray が読む。
// アプリの中では圧縮されていて大きさを読めないので、書き出したときのアプリの更新時刻と大きさを控えておいて比べる
@Synchronized
fun xrayAssetDir(ctx: Context): File {
    val dir = File(ctx.filesDir, "xray").apply { mkdirs() }
    val names = listOf("geoip.dat", "geosite.dat")
    val updated = ctx.packageManager.getPackageInfo(ctx.packageName, 0).lastUpdateTime
    val mark = File(dir, "extracted.txt")
    if (mark.exists() && mark.readText() == "$updated " + names.map { File(dir, it).length() }) return dir
    val sizes = names.map { name ->
        val tmp = File(dir, "$name.tmp")
        ctx.assets.open(name).use { inp -> tmp.outputStream().use { inp.copyTo(it) } }
        val size = tmp.length()   // 移せなかったときは、置いてある物の大きさと合わず、次にやり直す
        tmp.renameTo(File(dir, name))
        size
    }
    mark.writeText("$updated $sizes")
    return dir
}
