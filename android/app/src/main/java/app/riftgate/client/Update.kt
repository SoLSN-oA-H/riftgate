package app.riftgate.client

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.os.Build
import org.json.JSONObject
import java.io.File
import java.io.InputStream
import java.math.BigInteger
import java.security.KeyFactory
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.X509EncodedKeySpec

// アップデート。ホストの PC が、署名した新しい版をサーバーに置く（Windows 版の友達用アプリと同じ仕組み）。
// 署名（友達のリンクに入っている、ホストの PC の公開鍵 rk）と大きさ・SHA-256 を確かめたものだけを入れる。
// そのうえ Android 自身が、このアプリと同じ鍵で署名した、今より新しい版でなければ入れない
object Update {
    data class Info(val code: Int, val name: String, val sha: String, val size: Long)

    private const val MAX = 200L * 1024 * 1024

    // インストールの結果を画面に知らせる。画面が無ければ null
    const val OK = 0
    const val FAILED = 1
    const val ABORTED = 2    // 確認の画面で取りやめた
    const val CONFLICT = 3   // 入っているアプリと署名が違う（試験版など）。何度押しても入らない
    @Volatile var onResult: ((Int) -> Unit)? = null
    // Android から届いた「アップデートしますか」の確認の画面。画面が前に出ているときに MainActivity が出す
    // （後ろにあるアプリからは画面を出せない決まりがあるため。受け口から直接は出さない）
    @Volatile var confirm: Intent? = null
    @Volatile var onConfirm: (() -> Unit)? = null

    fun current(ctx: Context): Long {
        val p = ctx.packageManager.getPackageInfo(ctx.packageName, 0)
        @Suppress("DEPRECATION")
        return if (Build.VERSION.SDK_INT >= 28) p.longVersionCode else p.versionCode.toLong()
    }

    // サーバーに置いてある版（署名を確かめたもの）。無い・古いサーバー・確かめられないときは null
    fun latest(port: Int, rk: String?): Info? {
        if (rk == null) return null
        return try {
            val c = Net.open(port, "http://info.riftgate/client/android.json", 15000)
            try {
                if (c.responseCode != 200) return null
                val o = JSONObject(String(c.inputStream.use { read(it, 4096) } ?: return null, Charsets.UTF_8))
                val code = o.optLong("code", -1)
                val name = o.optString("name")
                val sha = o.optString("sha256")
                val size = o.optLong("size", -1)
                val sig = o.optString("sig")
                if (code !in 1..Int.MAX_VALUE.toLong() || !Regex("^\\d{1,5}(\\.\\d{1,5}){1,3}$").matches(name) ||
                    !Regex("^[0-9a-f]{64}$").matches(sha) || size !in 1..MAX || !Regex("^[A-Za-z0-9_-]{40,200}$").matches(sig)) return null
                if (!verify(rk, "riftgate-android-update\n$code\n$name\n$sha\n$size", sig)) {
                    android.util.Log.w("Riftgate", "update: bad signature")
                    return null
                }
                Info(code.toInt(), name, sha, size)
            } finally {
                c.disconnect()
            }
        } catch (e: Exception) {
            android.util.Log.w("Riftgate", "update: " + e.javaClass.simpleName + ": " + e.message)
            null
        }
    }

    // 最大 max バイトまで読む（それより大きければ null）
    private fun read(s: InputStream, max: Int): ByteArray? {
        val out = java.io.ByteArrayOutputStream()
        val b = ByteArray(4096)
        while (true) {
            val n = s.read(b)
            if (n < 0) return out.toByteArray()
            if (out.size() + n > max) return null
            out.write(b, 0, n)
        }
    }

    private fun b64(s: String): ByteArray = java.util.Base64.getUrlDecoder().decode(s)
    private fun hex(b: ByteArray) = b.joinToString("") { "%02x".format(it) }

    // ホストの PC の署名（ECDSA P-256・SHA-256）を確かめる。rk は Windows の鍵の形（"ECS1" + 32 + X + Y）、署名は r と s を並べた 64 バイト
    fun verify(rk: String, msg: String, sig: String): Boolean = try {
        val blob = b64(rk)
        val raw = b64(sig)
        if (blob.size != 72 || !blob.copyOfRange(0, 8).contentEquals(byteArrayOf(0x45, 0x43, 0x53, 0x31, 0x20, 0, 0, 0)) || raw.size != 64) false
        else {
            // P-256 の公開鍵の決まった頭 + 04 + X + Y（X.509 の形）
            val head = "3059301306072a8648ce3d020106082a8648ce3d030107034200".chunked(2).map { it.toInt(16).toByte() }.toByteArray()
            val key = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(head + byteArrayOf(4) + blob.copyOfRange(8, 72)))
            fun int(b: ByteArray): ByteArray { val v = BigInteger(1, b).toByteArray(); return byteArrayOf(2, v.size.toByte()) + v }
            val r = int(raw.copyOfRange(0, 32))
            val s = int(raw.copyOfRange(32, 64))
            Signature.getInstance("SHA256withECDSA").run {
                initVerify(key)
                update(msg.toByteArray(Charsets.UTF_8))
                verify(byteArrayOf(0x30, (r.size + s.size).toByte()) + r + s)
            }
        }
    } catch (e: Exception) {
        false
    }

    // ホストが IP を変えたとき、古いサーバーに置いていく新しいリンク（Windows 版の client/Core.cs の Info.Move と同じ決まり）。
    // ホストの PC の鍵（rk）で署名（"riftgate-move\n" + ID + "\n" + リンク）を確かめ、
    // 自分の ID と rk が同じで、行き先だけが違うものだけを使う（サーバーが乗っ取られても、偽の行き先には変えられない）。使えなければ null
    fun move(cur: VlessLink, link: String?, sig: String?): VlessLink? {
        val rk = cur.rk ?: return null
        if (link == null || sig == null || link.length > 2000 || !Regex("^[A-Za-z0-9_-]{40,200}$").matches(sig)) return null
        val next = VlessLink.parse(link) ?: return null
        if (!next.id.equals(cur.id, ignoreCase = true) || next.rk != rk) return null
        if (next.host == cur.host && next.port == cur.port) return null
        return if (verify(rk, "riftgate-move\n${next.id}\n$link", sig)) next else null
    }

    fun file(ctx: Context) = File(ctx.cacheDir, "update.apk")

    private fun sha(f: File): String {
        val md = MessageDigest.getInstance("SHA-256")
        f.inputStream().use { s -> val b = ByteArray(65536); while (true) { val n = s.read(b); if (n < 0) break; md.update(b, 0, n) } }
        return hex(md.digest())
    }

    // ダウンロード済みのものが、この情報どおりか
    fun ready(ctx: Context, u: Info): Boolean = try {
        val f = file(ctx)
        f.isFile && f.length() == u.size && sha(f) == u.sha
    } catch (e: Exception) {
        false
    }

    // 進み具合（0〜100）を知らせながら中継を通してダウンロードし、大きさと SHA-256 を確かめる。だめなら消して false
    fun download(ctx: Context, port: Int, u: Info, progress: (Int) -> Unit): Boolean {
        if (ready(ctx, u)) return true
        val f = file(ctx)
        val tmp = File(ctx.cacheDir, "update.part")
        f.delete(); tmp.delete()
        try {
            val c = Net.open(port, "http://info.riftgate/client/Riftgate.apk", 30000)
            try {
                if (c.responseCode != 200) return false
                val md = MessageDigest.getInstance("SHA-256")
                var got = 0L
                var last = -1
                c.inputStream.use { inp ->
                    tmp.outputStream().use { out ->
                        val b = ByteArray(65536)
                        while (true) {
                            val n = inp.read(b)
                            if (n < 0) break
                            got += n
                            if (got > u.size) return false
                            md.update(b, 0, n)
                            out.write(b, 0, n)
                            val p = (got * 100 / u.size).toInt()
                            if (p != last) { last = p; progress(p) }
                        }
                    }
                }
                if (got != u.size || hex(md.digest()) != u.sha) { android.util.Log.w("Riftgate", "update: download did not match"); return false }
                return tmp.renameTo(f)
            } finally {
                c.disconnect()
            }
        } catch (e: Exception) {
            android.util.Log.w("Riftgate", "update download: " + e.javaClass.simpleName + ": " + e.message)
            return false
        } finally {
            tmp.delete()
        }
    }

    // Android のインストーラーに渡す（確かめ直してから）。この後、Android が「アップデートしますか」と聞く
    fun install(ctx: Context, u: Info): Boolean {
        if (!ready(ctx, u)) return false
        val f = file(ctx)
        val pi = ctx.packageManager.packageInstaller
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply { setAppPackageName(ctx.packageName) }
        var id = -1
        return try {
            // 前に押したまま終わっていないものは取りやめる（押し直したとき）
            for (s in pi.mySessions) runCatching { pi.abandonSession(s.sessionId) }
            confirm = null
            id = pi.createSession(params)
            pi.openSession(id).use { s ->
                s.openWrite("base.apk", 0, f.length()).use { out ->
                    f.inputStream().use { it.copyTo(out, 65536) }
                    s.fsync(out)
                }
                // 結果は、このアプリの中だけの受け口に届く（ほかのアプリからは呼べない）。Android が結果を書き込むので FLAG_MUTABLE
                val i = Intent(ctx, UpdateReceiver::class.java).setPackage(ctx.packageName)
                val flags = PendingIntent.FLAG_UPDATE_CURRENT or (if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0)
                s.commit(PendingIntent.getBroadcast(ctx, id, i, flags).intentSender)
            }
            true
        } catch (e: Exception) {
            android.util.Log.w("Riftgate", "update install: " + e.javaClass.simpleName + ": " + e.message)
            if (id >= 0) runCatching { pi.abandonSession(id) }
            false
        }
    }

    // 前にダウンロードしたものが、もう入っている版（か、それより古い）なら消す
    fun cleanup(ctx: Context) {
        try {
            File(ctx.cacheDir, "update.part").delete()   // ダウンロードの途中で終わったもの
            val f = file(ctx)
            if (!f.isFile) return
            @Suppress("DEPRECATION")
            val p = ctx.packageManager.getPackageArchiveInfo(f.path, 0)
            @Suppress("DEPRECATION")
            val code = if (p == null) -1L else if (Build.VERSION.SDK_INT >= 28) p.longVersionCode else p.versionCode.toLong()
            if (code <= current(ctx)) f.delete()
        } catch (e: Exception) { }
    }
}

// Android のインストーラーからの結果（このアプリの中だけ。AndroidManifest で exported="false"）
class UpdateReceiver : BroadcastReceiver() {
    override fun onReceive(ctx: Context, i: Intent) {
        when (val st = i.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)) {
            PackageInstaller.STATUS_PENDING_USER_ACTION -> {
                // 「アップデートしますか」の確認の画面を出す
                @Suppress("DEPRECATION")
                val c = if (Build.VERSION.SDK_INT >= 33) i.getParcelableExtra(Intent.EXTRA_INTENT, Intent::class.java) else i.getParcelableExtra(Intent.EXTRA_INTENT)
                if (c == null) { Update.onResult?.invoke(Update.FAILED); return }
                Update.confirm = c.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                Update.onConfirm?.invoke()
            }
            PackageInstaller.STATUS_SUCCESS -> Update.onResult?.invoke(Update.OK)
            else -> {
                android.util.Log.w("Riftgate", "update install: status $st " + i.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE))
                Update.onResult?.invoke(when (st) {
                    PackageInstaller.STATUS_FAILURE_ABORTED -> Update.ABORTED
                    PackageInstaller.STATUS_FAILURE_CONFLICT, PackageInstaller.STATUS_FAILURE_INCOMPATIBLE -> Update.CONFLICT
                    else -> Update.FAILED
                })
            }
        }
    }
}
