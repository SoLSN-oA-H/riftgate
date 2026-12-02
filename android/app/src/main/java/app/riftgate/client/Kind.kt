package app.riftgate.client

import android.content.Context
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.os.Build

// このデバイスの種類（サーバーに登録するとき・一覧に出すとき）：android（スマホ・タブレット）か vr（VR ヘッドセット）。
// ホストの PC の「デバイス」の一覧で、スマホか VR かを見分けられるように
object Kind {
    fun of(ctx: Context): String = if (isVr(ctx)) "vr" else "android"

    // VR ヘッドセットか。どれか 1 つでも当てはまれば VR とする：
    // ・頭の動きを追う機能（VR のアプリが必要とする機能）がある
    // ・画面の種類が VR ヘッドセット
    // ・作った会社・機種の名前（Meta Quest は機種名が「Meta Quest」、PICO は会社が「Pico」）
    fun isVr(ctx: Context): Boolean {
        if (runCatching { ctx.packageManager.hasSystemFeature(PackageManager.FEATURE_VR_HEADTRACKING) }.getOrDefault(false)) return true
        if ((ctx.resources.configuration.uiMode and Configuration.UI_MODE_TYPE_MASK) == Configuration.UI_MODE_TYPE_VR_HEADSET) return true
        return byName(Build.MANUFACTURER, Build.BRAND, Build.MODEL)
    }

    fun byName(maker: String?, brand: String?, model: String?): Boolean {
        val mk = (maker ?: "").trim().lowercase()
        val br = (brand ?: "").trim().lowercase()
        val md = (model ?: "").trim().lowercase()
        return mk == "oculus" || br == "oculus" || mk == "pico" || br == "pico" ||
            md.startsWith("meta quest") || md.startsWith("oculus quest") || md.startsWith("quest") || md.startsWith("pico")
    }

    // 一覧に出す名前
    fun name(kind: String) = when (kind) { "android" -> "Android"; "vr" -> "VR"; else -> "Windows" }
}
