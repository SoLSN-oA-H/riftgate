package app.riftgate.client

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

// 設定。友達からもらったリンク（中に鍵が入っている）は、Android の鍵の保管庫（AndroidKeyStore）の鍵で暗号化して残す。
// Windows 版で DPAPI を使っているのと同じ考え方（鍵はこのスマホの外に出ない）
class Prefs(ctx: Context) {
    private val sp = ctx.getSharedPreferences("riftgate", Context.MODE_PRIVATE)

    // 元に戻したリンクは、暗号文が同じ間は覚えておく（画面の更新のたびに保管庫を使わないように）
    @Volatile private var opened: Pair<String, String>? = null
    var link: String?
        get() {
            val sealed = sp.getString("link", null) ?: return null
            opened?.let { if (it.first == sealed) return it.second }
            return Secret.open(sealed)?.also { opened = sealed to it }
        }
        set(v) { opened = null; sp.edit().putString("link", v?.let { Secret.seal(it) }).apply() }

    var lang: String?
        get() = sp.getString("lang", null)
        set(v) { sp.edit().putString("lang", v).apply() }

    // 最後に見た今月の使用量と上限（つながらなかったときに「上限かも」と出すため）
    var lastUsed: Long
        get() = sp.getLong("lastUsed", 0)
        set(v) { sp.edit().putLong("lastUsed", v).apply() }
    var lastCap: Long
        get() = sp.getLong("lastCap", 0)
        set(v) { sp.edit().putLong("lastCap", v).apply() }
    var lastMonth: String?
        get() = sp.getString("lastMonth", null)
        set(v) { sp.edit().putString("lastMonth", v).apply() }

    // ホストが決めた「友達がいる国」（none = 全部中継 / JP などの国のコード。サーバーから受け取る。null は自動。前の版の cn / other も読む）
    var region: String?
        get() = sp.getString("region", null)
        set(v) { sp.edit().putString("region", v).apply() }
    // 今のつながりの国の決め手（ホストに知らせる短い名前）と、それを知らせたか
    var lastWhy: String
        get() = sp.getString("lastWhy", "") ?: ""
        set(v) { sp.edit().putString("lastWhy", v).putBoolean("reported", false).apply() }
    var reported: Boolean
        get() = sp.getBoolean("reported", false)
        set(v) { sp.edit().putBoolean("reported", v).apply() }
    // サーバーが最後に送り元の IP で決めた国（cn / other。null はまだ）
    var lastIpc: String?
        get() = sp.getString("lastIpc", null)
        set(v) { sp.edit().putString("lastIpc", v).apply() }
    // 同じ IP の国のコード（JP など。null はまだ・わからない）
    var lastIpcc: String?
        get() = sp.getString("lastIpcc", null)
        set(v) { sp.edit().putString("lastIpcc", v).apply() }
    // 最後につないだとき中国の決まりを使ったか（前の版の設定。lastPlace が無いときに読む）
    var lastChina: Boolean
        get() = sp.getBoolean("lastChina", true)
        set(v) { sp.edit().putBoolean("lastChina", v).apply() }
    // 最後につないだときの国（その国のサイトは直接。"" = 全部中継）
    var lastPlace: String
        get() = sp.getString("lastPlace", null) ?: (if (lastChina) "CN" else "")
        set(v) { sp.edit().putString("lastPlace", v).putBoolean("lastChina", v == "CN").apply() }

    // このデバイスの登録（招待の鍵＝リンクの ID・このデバイス専用の ID・動画用の ID・登録の印）。鍵の保管庫で暗号化する
    data class Device(val id: String, val video: String, val key: String)

    private fun devParts(): List<String> = (sp.getString("device", null)?.let { Secret.open(it) } ?: "").split('|')

    fun deviceFor(invite: String): Device? {
        val q = devParts()
        return if (q.size == 4 && q[0] == invite && q[1].length == 36 && q[2].length == 36) Device(q[1], q[2], q[3]) else null
    }

    // 登録の印（このデバイスで 1 つ。登録し直しても同じものを使う）
    fun deviceKey(): String {
        val q = devParts()
        if (q.size == 4 && Regex("^[0-9a-f]{16}$").matches(q[3])) return q[3]
        val b = ByteArray(8).also { java.security.SecureRandom().nextBytes(it) }
        val key = b.joinToString("") { "%02x".format(it) }
        sp.edit().putString("device", Secret.seal("|||$key")).apply()
        return key
    }

    fun setDevice(invite: String, d: Device) { sp.edit().putString("device", Secret.seal(invite + "|" + d.id + "|" + d.video + "|" + d.key)).apply() }
    fun clearDevice() { val key = deviceKey(); sp.edit().putString("device", Secret.seal("|||$key")).apply() }

    private fun hash(s: String) = java.security.MessageDigest.getInstance("SHA-256").digest(s.toByteArray()).joinToString("") { "%02x".format(it) }
    fun unlimitedFor(invite: String) = sp.getString("unlimited", null) == hash(invite)
    fun setUnlimited(invite: String?) { sp.edit().putString("unlimited", invite?.let { hash(it) }).apply() }

    // 送った「デバイスの数を増やして」のお願い（どのリンクか＝ID の SHA-256、何台、サーバーが受け取った時刻）。返事が出たら消す
    fun moreAskFor(invite: String): Pair<Int, Long>? {
        if (sp.getString("moreHash", null) != hash(invite)) return null
        val n = sp.getInt("moreN", 0); val t = sp.getLong("moreT", 0)
        return if (n > 0 && t > 0) Pair(n, t) else null
    }
    fun setMoreAsk(invite: String, n: Int, t: Long) { sp.edit().putString("moreHash", hash(invite)).putInt("moreN", n).putLong("moreT", t).apply() }
    fun clearMoreAsk() { sp.edit().remove("moreHash").remove("moreN").remove("moreT").apply() }

    // このリンクで「VR」とサーバーに知らせ終えたか（VR を見分けられない前の版で android として登録した VR を、1 回だけ直すため）
    fun vrSentFor(invite: String) = sp.getString("vrSent", null) == hash(invite)
    fun setVrSent(invite: String) { sp.edit().putString("vrSent", hash(invite)).apply() }
}

private object Secret {
    private const val ALIAS = "riftgate-link"

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getEntry(ALIAS, null) as? KeyStore.SecretKeyEntry)?.let { return it.secretKey }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        return gen.generateKey()
    }

    fun seal(plain: String): String {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, key())
        val body = c.doFinal(plain.toByteArray(Charsets.UTF_8))
        return Base64.encodeToString(c.iv + body, Base64.NO_WRAP)
    }

    fun open(sealed: String): String? = try {
        val all = Base64.decode(sealed, Base64.NO_WRAP)
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, all, 0, 12))
        String(c.doFinal(all, 12, all.size - 12), Charsets.UTF_8)
    } catch (e: Exception) {
        null
    }
}
