package app.riftgate.client

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.ClipboardManager
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.net.TrafficStats
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.AdapterView
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Spinner
import android.widget.TextView
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

class MainActivity : Activity() {
    private lateinit var prefs: Prefs
    private val ui = Handler(Looper.getMainLooper())

    private lateinit var status: TextView
    private lateinit var detail: TextView
    private lateinit var help: TextView
    private lateinit var input: EditText
    private lateinit var save: Button
    private lateinit var scan: Button
    private lateinit var pick: Button
    private lateinit var node: TextView
    private lateinit var usageLine: TextView
    private lateinit var liveLine: TextView   // 遅延と今の速さ（つないでいる間）
    private lateinit var change: TextView
    private lateinit var devicesLink: TextView
    private lateinit var updateLink: TextView   // 新しい版があるときだけ出す
    private lateinit var connect: Button
    private lateinit var langBox: Spinner
    private lateinit var version: TextView

    private var state = "off"          // off / connecting / on / ng
    private var notice: String? = null // つながらなかった理由
    private var latency = 0
    private var usage: Usage? = null
    private var lastUsageAt = 0L
    // 今の速さ：このアプリ（中の Xray）がネットとやりとりした量を 2 秒ごとに読み、差から出す（画面が出ている間だけ）。
    // 外に出したアプリ（QQ など）以外の通信は全部このアプリの Xray を通るので、Riftgate を通った通信の量になる
    // （中継を通したものと、いる国のサイトなど Xray が直接つないだものの合計）
    private var liveLast: LongArray? = null
    private var liveLastAt = 0L
    private var rateUp = -1.0
    private var rateDown = -1.0   // バイト／秒（-1 = まだ）
    private var liveTicks = 0
    @Volatile private var measuring = false
    private var liveGen = 0        // つなぐたびに増やす（前のつながりで測った遅延を、新しいつながりに使わない）
    @Volatile private var shown = false      // 画面が前に出ているか（裏の読み込みからも見る）
    // アップデート：サーバーにある新しい版（署名を確かめたもの）。つないだとき・そのあと 6 時間ごとに確かめる
    private var upd: Update.Info? = null
    @Volatile private var updCheckedAt = 0L
    private var updBusy = false           // ダウンロード中（そのあとは、押せばいつでもやり直せる）
    private var updText: String? = null   // 進み具合・結果（null ならふつうの表示）
    private var downloaded: Update.Info? = null   // 画面が後ろにある間にダウンロードが終わったもの（前に出たら入れる）
    private var installWanted = false     // 「不明なアプリのインストール」を許可してもらってから入れる

    private val dark get() = (resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES
    private fun dp(v: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v.toFloat(), resources.displayMetrics).toInt()
    private val green get() = if (dark) Color.rgb(90, 205, 140) else Color.rgb(30, 122, 72)
    private val red get() = if (dark) Color.rgb(255, 115, 115) else Color.rgb(178, 34, 34)
    private val orange get() = if (dark) Color.rgb(255, 175, 70) else Color.rgb(184, 86, 0)
    private val gray get() = if (dark) Color.rgb(160, 160, 160) else Color.rgb(105, 105, 105)
    private val link get() = if (dark) Color.rgb(110, 170, 255) else Color.rgb(0, 0, 238)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = Prefs(this)
        L.lang = prefs.lang ?: L.default()
        build()
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 2)
        follow()
        refresh()
        startTick()
        receive(intent)
        Thread { Update.cleanup(applicationContext) }.start()
    }

    // 画面を回したとき・タブレットで画面を分けたとき：並べ直す（ダークモードの切り替えは、Android が作り直す）
    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        val typed = if (::input.isInitialized) input.text.toString() else ""
        build()
        input.setText(typed)
        refresh()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        receive(intent)
    }

    // 「共有」や riftgate://… のリンクで渡されたリンクを受け取る。今と違うリンクなら、変えるか聞く
    private fun receive(i: Intent?) {
        val text = when (i?.action) {
            Intent.ACTION_SEND -> i.getStringExtra(Intent.EXTRA_TEXT)
            Intent.ACTION_VIEW -> i.dataString
            else -> null
        } ?: return
        setIntent(Intent())   // 画面を回したときなどに、もう一度受け取らないように
        if (VlessLink.parse(text) == null) { notice = L.t("リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"); refresh(); return }
        // ほかのアプリやウェブページから渡されたリンクは、初めてでも必ず聞く（知らないうちに別のサーバーに変えられないように）
        val now = prefs.link
        val nl = VlessLink.parse(text)!!
        if (now != null && VlessLink.parse(now) == nl) return
        AlertDialog.Builder(this)
            .setMessage(L.t(if (now == null) "このリンクを使いますか？" else "このリンクに変えますか？") + "\n\n" + nl.name.ifEmpty { "—" } + "（" + maskHost(nl.host) + "）")
            .setPositiveButton(L.t("はい")) { _, _ -> if (state != "off") disconnect(); useLink(text) }
            .setNegativeButton(L.t("いいえ"), null)
            .show()
    }

    private fun gotQr(text: String) {
        if (VlessLink.parse(text) == null) { notice = L.t("リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"); refresh(); return }
        useLink(text)
    }

    private fun useLink(text: String) {
        prefs.link = text
        notice = null; usage = null
        refresh()
    }

    override fun onResume() {
        super.onResume(); shown = true
        refresh()
        startTick()
        Update.onResult = { r -> ui.post {
            updText = when (r) {
                Update.ABORTED -> null   // 自分で取りやめた
                Update.CONFLICT -> L.t("入っているアプリと署名が違うので、アップデートできません。新しい版の APK を手で入れ直してください。")
                Update.FAILED -> L.t("アップデートできませんでした。もう一度押してください。")
                else -> updText
            }
            refresh()
        } }
        Update.onConfirm = { ui.post { showConfirm() } }
        // 設定から戻ってきた：許可されていれば続ける（されていなければ、もう一度押すまで何もしない）
        if (installWanted) {
            installWanted = false
            val u = upd
            if (u != null && (Build.VERSION.SDK_INT < 26 || packageManager.canRequestPackageInstalls())) install(u) else { updText = null; refresh() }
        }
        // 画面が後ろにあった間に、ダウンロードが終わった・確認の画面が届いた（後ろからは画面を出せないので、前に出たときに出す）
        downloaded?.let { downloaded = null; install(it) }
        showConfirm()
    }

    // Android の「アップデートしますか」の確認の画面を出す（画面が前に出ているときだけ）
    private fun showConfirm() {
        if (!shown) return
        val c = Update.confirm ?: return
        Update.confirm = null
        try { startActivity(c) } catch (e: Exception) { updText = L.t("アップデートできませんでした。もう一度押してください。"); refresh() }
    }
    override fun onPause() { shown = false; liveLast = null; rateUp = -1.0; rateDown = -1.0; showLive(); super.onPause() }

    override fun onDestroy() {
        ui.removeCallbacks(tick)
        Update.onResult = null
        Update.onConfirm = null
        super.onDestroy()
    }

    // 1 秒ごとに、変わったところがあれば表示を合わせる（通知から切られたときなど）。つないでいる間は 1 分ごとに使用量を読む。
    // 画面が後ろにあって、つないでもいないときは止める（前に出たとき・つながったときに startTick で動かし直す）
    private fun startTick() { ui.removeCallbacks(tick); if (!isDestroyed) ui.post(tick) }
    private val tick = object : Runnable {
        override fun run() {
            if (state == "on" && !RiftVpnService.running) state = "off"
            follow()
            if (state == "on" && System.currentTimeMillis() - lastUsageAt > 60_000) loadUsage()
            if (state == "on" && shown) live()
            if (screenKey() != drawn) refresh()
            if (shown || state == "on") ui.postDelayed(this, 1000)
        }
    }

    private fun build() {
        val pad = dp(24)
        val col = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(pad, pad, pad, pad) }
        fun text(size: Float, color: Int? = null, bold: Boolean = false) = TextView(this).apply {
            setTextSize(TypedValue.COMPLEX_UNIT_SP, size)
            color?.let { setTextColor(it) }
            if (bold) typeface = Typeface.DEFAULT_BOLD
        }
        status = text(26f, bold = true)
        detail = text(15f, gray).apply { setPadding(0, dp(4), 0, dp(16)) }
        help = text(15f)
        input = EditText(this).apply {
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            minLines = 2; maxLines = 4
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
        }
        save = Button(this).apply { setOnClickListener { saveLink() } }
        // QR コード：カメラで読む・保存した画像（WeChat や QQ で受け取ったもの）から読む
        scan = Button(this).apply { setOnClickListener { startActivityForResult(Intent(this@MainActivity, ScanActivity::class.java), 3) } }
        pick = Button(this).apply {
            setOnClickListener { startActivityForResult(Intent(Intent.ACTION_GET_CONTENT).setType("image/*").addCategory(Intent.CATEGORY_OPENABLE), 4) }
        }
        node = text(15f, gray)
        usageLine = text(15f, gray).apply { setPadding(0, dp(4), 0, 0) }
        liveLine = text(15f, gray).apply { setPadding(0, dp(4), 0, 0) }
        change = text(15f, link).apply {
            setPadding(0, dp(8), 0, dp(8))
            setOnClickListener { prefs.link = null; if (state != "off") disconnect(); state = "off"; notice = null; usage = null; refresh() }
        }
        // このデバイスの登録を外す（登録したデバイスのときだけ出す）
        devicesLink = text(15f, link).apply {
            setPadding(0, dp(4), 0, dp(8))
            setOnClickListener { if (!managing && state != "connecting") manageDevices() }
        }
        updateLink = text(15f, link).apply {
            setPadding(0, dp(4), 0, dp(8))
            setOnClickListener { update() }
        }
        connect = Button(this).apply {
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 22f)
            setTextColor(Color.WHITE)
            minHeight = dp(64)
            setOnClickListener { if (state == "on" || state == "connecting") disconnect() else startConnect() }
        }
        langBox = Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item, L.names)
            setSelection(L.langs.indexOf(L.lang).coerceAtLeast(0))
            onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
                override fun onItemSelected(p: AdapterView<*>?, v: View?, pos: Int, id: Long) {
                    val l = L.langs[pos]
                    if (l != L.lang) { L.lang = l; prefs.lang = l; refresh() }
                }
                override fun onNothingSelected(p: AdapterView<*>?) {}
            }
        }
        version = text(12f, gray).apply { text = "Riftgate " + packageManager.getPackageInfo(packageName, 0).versionName + " beta · Xray " + runCatching { xraylib.Xraylib.version() }.getOrDefault("?") }

        col.addView(status); col.addView(detail)
        col.addView(help); col.addView(input, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT)); col.addView(save)
        col.addView(LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            addView(scan, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
            addView(pick, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
        }, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        col.addView(node); col.addView(usageLine); col.addView(liveLine); col.addView(change); col.addView(devicesLink); col.addView(updateLink)
        col.addView(connect, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(16); bottomMargin = dp(24) })
        col.addView(langBox, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT))
        col.addView(version, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { topMargin = dp(16) })
        val wide = resources.configuration.screenWidthDp >= 600
        val frame = android.widget.FrameLayout(this).apply {
            addView(col, android.widget.FrameLayout.LayoutParams(if (wide) dp(560) else MATCH_PARENT, WRAP_CONTENT, Gravity.CENTER_HORIZONTAL))
        }
        val root = ScrollView(this).apply { addView(frame); isFillViewport = true }
        // Android 15 以降は画面のいちばん上まで使うので、時計の欄・下のバーの分をあける
        root.setOnApplyWindowInsetsListener { v, insets ->
            if (Build.VERSION.SDK_INT >= 30) {
                val b = insets.getInsets(android.view.WindowInsets.Type.systemBars() or android.view.WindowInsets.Type.ime())
                v.setPadding(b.left, b.top, b.right, b.bottom)
            }
            insets
        }
        setContentView(root)
    }

    // 画面が作り直された（ダークモードの切り替え・戻るボタンなど）とき、前の画面が始めた接続に表示を合わせる
    private fun follow() {
        if (!RiftVpnService.running) stopping = false
        if (state == "off" && pending) { following = true; state = "connecting" }
        // 画面の操作によらず動いている（つないだ後に画面が作り直された・常時オン VPN でシステムが始めた）
        if (state == "off" && RiftVpnService.running && !stopping && failure == null) { state = "on"; notice = null; latency = 0; lastUsageAt = 0; resetLive(); return }
        if (state != "off" && !following) return   // この画面が自分で始めた接続は、begin が結果を出す
        if (confirmed && RiftVpnService.running) { following = false; state = "on"; notice = null; latency = 0; lastUsageAt = 0; resetLive() }
        else if (following && !pending) { following = false; state = if (failure != null) "ng" else "off"; notice = failure }
    }

    // refresh が画面に出すもの。前に出したときと同じなら、描き直さない（refresh で使う値を足したら、ここにも足す）
    private fun screenKey(): List<Any?> = listOf(prefs.link, prefs.lastPlace, L.lang, state, notice, latency, usage, upd, updText, managing)
    private var drawn: List<Any?>? = null

    private fun refresh() {
        drawn = screenKey()
        val l = VlessLink.parse(prefs.link)
        val has = l != null
        help.visibility = if (has) View.GONE else View.VISIBLE
        input.visibility = help.visibility
        save.visibility = help.visibility
        (scan.parent as View).visibility = help.visibility
        scan.text = L.t("QR コードを読み取る")
        pick.text = L.t("画像から読み取る")
        node.visibility = if (has) View.VISIBLE else View.GONE
        change.visibility = node.visibility
        help.text = L.t("管理者から受け取ったリンク（riftgate:// で始まるもの）を貼り付けてください。")
        save.text = L.t("貼り付けて保存")
        change.text = L.t("リンクを変える")
        devicesLink.text = if (managing) L.t("読み込んでいます…") else L.t("デバイスを管理…")
        devicesLink.visibility = if (l != null && state != "connecting") View.VISIBLE else View.GONE
        if (l != null) node.text = L.t("中継先：") + l.name.ifEmpty { "—" }
        val u0 = upd
        updateLink.visibility = if (has && u0 != null) View.VISIBLE else View.GONE
        if (u0 != null) updateLink.text = updText ?: L.f("アップデート（新しい版：%s）", u0.name)
        liveLine.visibility = if (has && state == "on") View.VISIBLE else View.GONE
        if (has && state == "on") showLive()
        val u = usage
        usageLine.visibility = if (has && u != null) View.VISIBLE else View.GONE
        if (u != null) usageLine.text = L.t("今月の使用量：") + size(u.used) + " / " + size(u.cap) +
            (u.updated?.let { String.format(L.t("（%s 時点）"), SimpleDateFormat("HH:mm", Locale.US).format(it)) } ?: "")
        when (state) {
            "connecting" -> set(L.t("● 接続中…"), orange, "")
            "on" -> set(L.t("● 接続しています"), green, L.t("スマホの全部のアプリが中継を通ります。") +
                if (prefs.lastPlace == "CN") "\n" + L.t("中国のサイトと、QQ・WeChat・支払いや買い物のアプリ（支付宝・淘宝・銀行など）は中継を通さず、そのままつながります。")
                else if (prefs.lastPlace != "") "\n" + L.t("いる国のサイト（銀行など）は、そのまま直接つながります。") else "")
            "ng" -> set(L.t("● つながりません"), red, notice ?: "")
            else -> set(L.t("● 未接続"), gray, notice ?: if (has) L.t("ボタンを押すとつながります。") else "")
        }
        val on = state == "on" || state == "connecting"
        connect.text = if (on) L.t("切断") else L.t("接続")
        connect.isEnabled = has && state != "connecting" && !managing
        connect.background = GradientDrawable().apply {
            cornerRadius = dp(8).toFloat()
            setColor(when {
                !connect.isEnabled -> if (dark) Color.rgb(60, 60, 60) else Color.rgb(200, 200, 200)
                on -> if (dark) Color.rgb(70, 70, 70) else Color.rgb(120, 120, 120)
                else -> Color.rgb(0x1E, 0x88, 0x5A)
            })
        }
    }

    private fun showLive() {
        liveLine.text = (if (latency > 0) L.t("遅延：") + latency + " ms　　" else "") +
            L.t("今の速さ：") + (if (rateDown >= 0) "↓ " + rate(rateDown) + "　↑ " + rate(rateUp) else "－")
    }

    private fun set(title: String, color: Int, d: String) { status.text = title; status.setTextColor(color); detail.text = d }

    private fun size(b: Long) = when {
        b >= 100_000_000_000 -> String.format(Locale.US, "%.0f GB", b / 1e9)
        b >= 1_000_000_000 -> String.format(Locale.US, "%.1f GB", b / 1e9)
        else -> String.format(Locale.US, "%.0f MB", b / 1e6)
    }

    private fun saveLink() {
        var t = input.text.toString().trim()
        if (t.isEmpty()) t = (getSystemService(ClipboardManager::class.java).primaryClip?.getItemAt(0)?.coerceToText(this)?.toString() ?: "").trim()
        if (VlessLink.parse(t) == null) { notice = L.t("リンクが正しくありません（riftgate:// または vless:// で始まるリンクを貼ってください）。"); refresh(); return }
        input.setText("")
        useLink(t)
    }

    // つなぐ：VPN の許可（初回だけ Android が聞く）→ 中継を始める → ネットに出られるか確かめる
    private fun startConnect() {
        val prep = VpnService.prepare(this)
        if (prep != null) startActivityForResult(prep, 1) else begin()
    }

    @Deprecated("startActivityForResult")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == 3) {   // カメラで読んだ QR
            if (resultCode == RESULT_OK) data?.getStringExtra(ScanActivity.EXTRA_TEXT)?.let { gotQr(it) }
            return
        }
        if (requestCode == 4) {   // 画像から読む QR
            val uri = data?.data
            if (resultCode != RESULT_OK || uri == null) return
            Thread {
                val text = try {
                    // 大きすぎる画像は縮めて読む（そのまま読むとメモリが足りずにアプリごと落ち、VPN も切れる）
                    val o = android.graphics.BitmapFactory.Options().apply { inJustDecodeBounds = true }
                    contentResolver.openInputStream(uri)?.use { android.graphics.BitmapFactory.decodeStream(it, null, o) }
                    var sample = 1
                    while (o.outWidth / sample > 4096 || o.outHeight / sample > 4096) sample *= 2
                    if (o.outWidth <= 0 || o.outHeight <= 0) null
                    else contentResolver.openInputStream(uri)?.use {
                        android.graphics.BitmapFactory.decodeStream(it, null, android.graphics.BitmapFactory.Options().apply { inSampleSize = sample })
                    }?.let { Qr.fromBitmap(it) }
                } catch (e: Throwable) { null }
                ui.post { if (text != null) gotQr(text) else { notice = L.t("QR コードが見つかりませんでした。"); refresh() } }
            }.start()
            return
        }
        if (requestCode != 1) return
        if (resultCode == RESULT_OK) begin() else { state = "ng"; notice = L.t("VPN の許可がなかったので、つなげませんでした。"); refresh() }
    }

    private var reRegistered = false   // 断られたので登録し直した（続けて何度もしない）
    // 登録した直後：この時（起動してからのミリ秒。時計合わせでずれない）まではつながらなくても試し直す（サーバーの中継の入れ直し待ち）
    @Volatile private var settleUntil = 0L
    private val MORE_PICK = "+more"   // 台数がいっぱいの画面で「台数を増やしてもらう」を選んだ（デバイスの印は 16 進の 12 文字なので重ならない）
    @Volatile private var clearedId: String? = null   // 断られて登録し直す前の、このデバイスの ID
    private var following = false   // 前の画面が始めた接続の結果を待っている

    // つなぐ処理の状態。処理は画面が作り直されても続くので、画面ではなくアプリに 1 つ持つ（書き換えるのは画面のスレッドと、今の世代の処理だけ）
    private companion object {
        @Volatile var gen = 0              // つなぐ処理の世代（切ってすぐつなぎ直したとき、前の処理が新しい処理を邪魔しないように）
        @Volatile var pendingGen = -1      // つないでいる途中の世代（登録が済んでから、結果が出るまで。登録中は画面で選んでもらうことがあるので入れない）
        val pending get() = pendingGen == gen
        // 世代の確認と印を付けるのを分けない（間に新しい接続が始まると、古い処理が新しい印を上書きするため）
        @Synchronized fun claim(g: Int): Boolean { if (g != gen) return false; pendingGen = g; return true }
        @Volatile var stopping = false     // 切ったが、中継（サービス）がまだ止まりきっていない
        @Volatile var confirmed = false    // 中継を通ってネットに出られることを確かめた
        @Volatile var failure: String? = null   // つながらなかった理由
    }

    // このデバイスの登録を確かめる。まだなら、招待の鍵（リンクの ID）でサーバーに頼み、このデバイス専用の ID をもらう。
    // 登録できない（台数がいっぱい）ときは理由を返す。古いサーバー・返事が無いときは null（リンクの ID のままつなぐ）
    private fun register(invite: VlessLink): String? {
        if (prefs.deviceFor(invite.id) != null || prefs.unlimitedFor(invite.id)) return null
        // 切ったばかりなら、中継（サービス）の Xray が止まりきるのを待つ（最大 5 秒）
        val until = System.currentTimeMillis() + 5_000
        while (RiftVpnService.xrayUp && System.currentTimeMillis() < until) Thread.sleep(100)
        if (RiftVpnService.xrayUp) return null
        val port = java.net.ServerSocket(0).use { it.localPort }
        try {
            xraylib.Xraylib.start(XrayConfig.plain(invite, port), 0, xrayAssetDir(this).absolutePath)
            val key = prefs.deviceKey()
            val kind = Kind.of(this)
            var r = Net.activate(port, invite.id, key, kind) ?: return null
            if (r.unlimited) { prefs.setUnlimited(invite.id); return null }
            if (r.full && r.devices.isNotEmpty()) {
                // このリンクを使っているデバイスを見せ、使わなくなったデバイス（1 日使っていないもの）を選んで外してもらう
                val pick = pickDeviceToRemove(r)
                // 台数を増やしてもらう：何台にしてほしいかを選び、ホストに頼む（決めるのはホスト。返事は「デバイスを管理」に出る。アプリを開いていれば Toast でも）。
                // 選ばなければ、ふつうの「台数がいっぱい」を出す
                val n = if (pick == MORE_PICK) askCountWait(r.max) else 0
                if (n > 0) {
                    val t = Net.askMore(port, invite.id, n)
                    android.util.Log.i("Riftgate", "register: asked for more devices (" + (if (t > 0) "sent" else if (t < 0) "forbidden" else "failed") + ")")
                    if (t > 0) { prefs.setMoreAsk(invite.id, n, t); return L.f("デバイス数の上限を %d 台に引き上げるよう管理者に申請しました。承認されたら、もう一度「接続」を押してください。", n) }
                    return L.t(if (t < 0) "管理者が許可していないため、台数の引き上げを申請できません。" else "申請を送信できませんでした。サーバーに接続できない可能性があります。しばらくしてからもう一度お試しください。")
                }
                if (pick != null && pick != MORE_PICK) {
                    when (Net.kick(port, invite.id, key, pick)) {
                        "ok" -> { android.util.Log.i("Riftgate", "register: removed an unused device"); r = Net.activate(port, invite.id, key, kind) ?: r }
                        "recent" -> return L.t("そのデバイスは 1 日以内に使われているので外せませんでした。")
                        "busy" -> return L.t("デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度つないでください。")
                    }
                }
            }
            // 登録や削除が続いた（1 時間に 6 回まで）：理由を出す（招待の鍵のままつなぐと、ただ断られて理由が分からないため）
            if (r.busy) return L.t("デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度つないでください。")
            if (r.full) return L.f("このリンクで登録できるデバイスの上限（%d 台）に達しました。使っていないデバイスのアプリで「このデバイスの登録を外す」を選ぶか、管理者に登録の解除を依頼してください。", r.max)
            if (r.id == null || r.video == null) return null
            prefs.setDevice(invite.id, Prefs.Device(r.id!!, r.video!!, key))
            // サーバーは返事をしてから中継を入れ直す（直前にも入れ直していれば最大 5 秒待つ）。そのあいだにつなぐと断られるので、少しのあいだ試し直す
            // （断られて登録し直し、前と同じ ID が返ってきたときは、サーバーは何も変えていないので待たない）
            if (r.id != clearedId) settleUntil = SystemClock.elapsedRealtime() + 15_000
            clearedId = null
            if (r.kind == "vr") prefs.setVrSent(invite.id)
            android.util.Log.i("Riftgate", "this device is registered (" + r.kind + ")")
            return null
        } catch (e: Throwable) {
            android.util.Log.w("Riftgate", "register: " + e.message)
            return null
        } finally {
            try { xraylib.Xraylib.stop() } catch (e: Throwable) { }
        }
    }

    private fun begin() {
        val l = VlessLink.parse(prefs.link) ?: return
        state = "connecting"; notice = null; refresh()
        RiftVpnService.lastError = null
        val myGen = ++gen
        following = false; confirmed = false; failure = null; stopping = false
        Thread {
            val regError = register(l)
            if (regError != null) {
                ui.post { if (myGen == gen && state == "connecting") { state = "ng"; notice = regError; refresh() } }
                return@Thread
            }
            if (state != "connecting" || !claim(myGen)) return@Thread   // 登録している間に切られた・作り直した画面でつなぎ直された
            // 友達がいる国を決める（Google への試しに数秒かかることがあるので、下の 15 秒の待ち時間の前に）
            seenIpc = prefs.lastIpc
            seenIpcc = prefs.lastIpcc
            val (place, rulesWhy) = Place.decide(this, prefs.region, prefs.lastPlace, seenIpc, seenIpcc)
            android.util.Log.i("Riftgate", "rules: " + (if (place == "") "all via relay" else place) + " (" + rulesWhy + ")")
            prefs.lastPlace = place
            prefs.lastWhy = Place.code(rulesWhy)   // 知らせたかも「まだ」に戻る
            if (myGen != gen || state != "connecting") return@Thread   // 決めている間に切られた
            RiftVpnService.start(this)
            // 中継が動き始めるのを待つ（最大 15 秒）
            val until = System.currentTimeMillis() + 15_000
            while (!RiftVpnService.running && RiftVpnService.lastError == null && System.currentTimeMillis() < until) Thread.sleep(100)
            val err = RiftVpnService.lastError
            var ms = if (RiftVpnService.running) Net.test(RiftVpnService.httpPort) else -1
            // 登録した直後は、サーバーが中継を入れ直し終わるまで（登録から 15 秒まで）2 秒ごとに試し直す
            while (ms <= 0 && RiftVpnService.running && myGen == gen && state == "connecting" && SystemClock.elapsedRealtime() < settleUntil) {
                Thread.sleep(2000)
                if (RiftVpnService.running && myGen == gen && state == "connecting") ms = Net.test(RiftVpnService.httpPort)
            }
            // 待っている間に切られた・つなぎ直された：登録の控えは消さない（つなぎ直した新しい処理の待ち時間も消さない）
            if (myGen != gen || state != "connecting") { if (myGen == gen) settleUntil = 0L; return@Thread }
            settleUntil = 0L
            var why: String? = null
            if (ms <= 0) {
                RiftVpnService.stop(this)
                val reach = Net.reach(l.host, l.port)
                // 届くのに断られた：このデバイスが外された・台数の制限が付いたのかもしれない。登録し直して、1 回だけつなぎ直す
                if (reach && !reRegistered && (prefs.deviceFor(l.id) != null || prefs.unlimitedFor(l.id))) {
                    clearedId = prefs.deviceFor(l.id)?.id   // 同じ ID が返ってきたら、サーバーは中継を入れ直さないので待たない
                    prefs.clearDevice(); prefs.setUnlimited(null)
                    reRegistered = true
                    ui.post { if (myGen == gen && state == "connecting") { state = "off"; begin() } }
                    return@Thread
                }
                why = if (err != null && !RiftVpnService.running) L.t("中継を始められませんでした：") + maskIps(err) else failText(reach)
            } else reRegistered = false
            ui.post {
                if (myGen != gen || state != "connecting") return@post   // 待っている間に切られた
                confirmed = ms > 0; failure = why; pendingGen = -1
                if (ms > 0) { state = "on"; latency = ms; lastUsageAt = 0; updCheckedAt = 0; resetLive(); fixVrKind(l) } else { state = "ng"; notice = why }
                refresh()
                startTick()
            }
        }.start()
    }

    // VR を見分けられない前の版（0.4.5 まで）で登録した VR は、サーバーに android と残っている。
    // つながったら、同じ登録の印で「vr」と頼み直す（サーバーは種類だけ直す。新しい登録は作らない）。
    // 古いサーバー（vr を知らない）のときに毎回頼まないよう、アプリを起動している間は 1 回だけ。
    // つないでいる中継のポートだけを使う（一時的な Xray を立てると、すぐつなぎ直したときに中継の Xray とぶつかるため）
    private var vrTried = false
    private fun fixVrKind(l: VlessLink) {
        if (vrTried || prefs.vrSentFor(l.id) || Kind.of(this) != "vr") return
        val dev = prefs.deviceFor(l.id) ?: return
        vrTried = true
        Thread {
            val port = RiftVpnService.httpPort
            if (!RiftVpnService.running || port <= 0) return@Thread
            val r = Net.activate(port, l.id, dev.key, "vr")
            if (r != null && r.kind == "vr" && r.id == dev.id) { prefs.setVrSent(l.id); android.util.Log.i("Riftgate", "device kind: vr") }
        }.start()
    }

    // 画面に出すサーバーの IP は伏せる（スクショを送っても大丈夫なように。例：*.*.*.68）
    private fun maskHost(h: String): String =
        if (Regex("^\\d{1,3}(\\.\\d{1,3}){3}$").matches(h)) "*.*.*." + h.substringAfterLast('.') else "*" + h.takeLast(minOf(8, h.length / 2))
    private fun maskIps(s: String): String = s.replace(Regex("\\b\\d{1,3}\\.\\d{1,3}\\.\\d{1,3}\\.(\\d{1,3})\\b"), "*.*.*.$1")

    private var managing = false   // 「デバイスを管理」でサーバーと話している

    // 台数がいっぱいのとき：このリンクを使っているデバイスを見せ、外すデバイスを選んでもらう（外せるのは 1 日使っていないデバイスだけ）。
    // 裏の処理から呼ぶ（画面に聞いて、答えを待つ）。選ばなければ null
    private fun pickDeviceToRemove(r: Net.Act): String? {
        val now = r.now ?: Date()
        fun ago(t: Date?): String {
            if (t == null) return L.t("まだ使っていない")
            val m = (now.time - t.time) / 60_000
            return when {
                m < 60 -> L.f("%d 分前", maxOf(1L, m))
                m < 24 * 60 -> L.f("%d 時間前", m / 60)
                else -> L.f("%d 日前", m / (24 * 60))
            }
        }
        val items = r.devices.map { d ->
            Kind.name(d.kind) + "　" + L.f("最後に使った：%s", ago(d.seen ?: d.added)) +
                if (d.idle) "" else "　" + L.t("（1 日以内に使っているので外せません）")
        }.toTypedArray()
        val done = java.util.concurrent.CountDownLatch(1)
        var answer: String? = null
        ui.post {
            if (isFinishing || isDestroyed) { done.countDown(); return@post }   // 画面が作り直された後は出さない（落ちないように）
            var chosen = r.devices.indexOfFirst { it.idle }
            var dlg: AlertDialog? = null
            // 説明と一覧を本文に並べる（見出しに長い文を入れると途中で切れるため）
            val body = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(16), dp(24), 0) }
            body.addView(TextView(this).apply {
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
                text = L.f("このリンクは、ほかのデバイスで使われています（上限 %d 台）。使わなくなったデバイスを選んで外すと、このデバイスで使えます。\n最後に使ってから 1 日たっていないデバイスは外せません。", r.max)
            })
            val group = android.widget.RadioGroup(this).apply { setPadding(0, dp(8), 0, 0) }
            items.forEachIndexed { i, t ->
                group.addView(android.widget.RadioButton(this).apply {
                    id = View.generateViewId(); text = t; isEnabled = r.devices[i].idle; isChecked = i == chosen
                    setOnClickListener { chosen = i; dlg?.getButton(AlertDialog.BUTTON_POSITIVE)?.isEnabled = true }
                })
            }
            body.addView(group)
            val b = AlertDialog.Builder(this)
                .setView(ScrollView(this).apply { addView(body) })
                .setPositiveButton(L.t("外してこのデバイスで使う")) { _, _ -> if (chosen >= 0 && r.devices[chosen].idle) answer = r.devices[chosen].h }
                .setNegativeButton(L.t("キャンセル"), null)
                .setOnDismissListener { done.countDown() }
            // ホストが許可していれば、外す代わりに台数を増やしてもらうよう頼める
            if (r.moreOk && r.max in 1..9) b.setNeutralButton(L.t("台数の引き上げを申請…")) { _, _ -> answer = MORE_PICK }
            dlg = b.create()
            dlg.show()
            dlg.getButton(AlertDialog.BUTTON_POSITIVE).isEnabled = chosen >= 0
        }
        done.await(10, java.util.concurrent.TimeUnit.MINUTES)
        return answer
    }

    // 何台にしてほしいかを選んでもらう（今より多く、10 台まで）。選んだら pick(台数)
    private fun askCount(cur: Int, pick: (Int) -> Unit, cancel: () -> Unit = {}) {
        val ns = (cur + 1..10).toList()
        if (ns.isEmpty() || isFinishing || isDestroyed) { cancel(); return }   // 画面が作り直された後は出さない（落ちないように）
        var chosen = 0
        var picked = false
        // 説明と選ぶものを本文に並べる（見出しに長い文を入れると途中で切れるため）
        val body = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(16), dp(24), 0) }
        body.addView(TextView(this).apply {
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 15f)
            text = L.f("希望するデバイス数の上限を選んでください。\n現在の上限：%d 台\n引き上げるかどうかは管理者が決めます。", cur)
        })
        val group = android.widget.RadioGroup(this).apply { setPadding(0, dp(8), 0, 0) }
        ns.forEachIndexed { i, n ->
            group.addView(android.widget.RadioButton(this).apply {
                id = View.generateViewId(); text = L.f("%d 台", n); isChecked = i == 0
                setOnClickListener { chosen = i }
            })
        }
        body.addView(group)
        AlertDialog.Builder(this)
            .setTitle(L.t("台数の引き上げを申請"))
            .setView(ScrollView(this).apply { addView(body) })
            .setPositiveButton(L.t("申請する")) { _, _ -> picked = true; pick(ns[chosen]) }
            .setNegativeButton(L.t("キャンセル"), null)
            .setOnDismissListener { if (!picked) cancel() }
            .show()
    }

    // 裏の処理から呼ぶ版（画面に聞いて、答えを待つ）。選ばなければ 0
    private fun askCountWait(cur: Int): Int {
        val done = java.util.concurrent.CountDownLatch(1)
        var answer = 0
        ui.post { askCount(cur, { answer = it; done.countDown() }, { done.countDown() }) }
        done.await(10, java.util.concurrent.TimeUnit.MINUTES)
        return answer
    }

    // 台数のお願いの返事（yes / no は 1 回だけ。見せたら消す）。お願いしていなければ null。
    // 制限なしにしてもらえたときは yes0。別のデバイスの新しいお願いに置き換わったら、黙って消す（返事はもう来ない）。
    // 裏の読み込みと「デバイスを管理」が同時に呼んでも、同じ返事を 2 回出さないよう 1 つずつ
    @Synchronized
    private fun moreAnswerOnce(l: VlessLink, u: Usage?): Pair<String, Int>? {
        val a = prefs.moreAskFor(l.id) ?: return null
        val ans = Net.moreAnswer(a.first, a.second, u) ?: return null
        if (ans != "wait") prefs.clearMoreAsk()
        if (ans == "gone") return null
        return Pair(if (ans == "yes" && u?.max == 0) "yes0" else ans, a.first)
    }

    private fun moreText(a: Pair<String, Int>) = when (a.first) {
        "yes0" -> L.t("デバイス数の上限が解除されました。")
        "yes" -> L.f("デバイス数の上限が %d 台に引き上げられました。", a.second)
        "no" -> L.t("台数の引き上げ申請は承認されませんでした。")
        else -> L.f("上限を %d 台に引き上げる申請を送信しました。回答待ちです。", a.second)
    }

    // 「デバイスを管理」から頼む
    private fun askMore(l: VlessLink, cur: Int) {
        askCount(cur, { n ->
            managing = true; refresh()
            Thread {
                val t = viaInfo(l) { Net.askMore(it, l.id, n) } ?: 0L
                if (t > 0) prefs.setMoreAsk(l.id, n, t)
                val msg = L.t(if (t > 0) "申請を送信しました。管理者の回答は「デバイスを管理」に表示されます（アプリを開いている場合は画面にも短時間表示されます）。"
                              else if (t < 0) "管理者が許可していないため、台数の引き上げを申請できません。"
                              else "申請を送信できませんでした。サーバーに接続できない可能性があります。しばらくしてからもう一度お試しください。")
                ui.post { managing = false; refresh(); manageDevices(msg) }
            }.start()
        })
    }

    // サーバーと話す：つないでいればその中継で、つないでいなければ一時的に中継を動かして（招待の鍵でもお知らせ係には届く）。裏の処理から呼ぶ
    private fun <T> viaInfo(l: VlessLink, f: (Int) -> T?): T? {
        if (RiftVpnService.running && RiftVpnService.httpPort > 0) return f(RiftVpnService.httpPort)
        val until = System.currentTimeMillis() + 5_000
        while (RiftVpnService.xrayUp && System.currentTimeMillis() < until) Thread.sleep(100)
        if (RiftVpnService.xrayUp) return null
        val port = java.net.ServerSocket(0).use { it.localPort }
        return try {
            xraylib.Xraylib.start(XrayConfig.plain(l, port), 0, xrayAssetDir(this).absolutePath)
            f(port)
        } catch (e: Throwable) {
            android.util.Log.w("Riftgate", "devices: " + e.message)
            null
        } finally {
            try { xraylib.Xraylib.stop() } catch (e: Throwable) { }
        }
    }

    private fun handleOf(id: String) =
        java.security.MessageDigest.getInstance("SHA-256").digest(id.toByteArray()).joinToString("") { "%02x".format(it) }.substring(0, 12)

    // デバイスを管理：このリンクを使っているデバイスの一覧を見せ、登録を外せる（このデバイスはいつでも、ほかは 1 日使っていないものだけ）
    private fun manageDevices(message: String? = null) {
        val l = VlessLink.parse(prefs.link) ?: return
        managing = true; refresh()
        Thread {
            val u = viaInfo(l) { Net.usage(it, l.id) }
            ui.post { managing = false; refresh(); showDevices(l, u, message) }
        }.start()
    }

    private fun showDevices(l: VlessLink, u: Usage?, message: String?) {
        if (isFinishing || isDestroyed) return   // 画面が作り直された後（ダークモードの切り替えなど）は出さない
        val ds = u?.devices
        val mine = prefs.deviceFor(l.id)?.let { handleOf(it.id) }
        val now = u?.now ?: Date()
        fun ago(t: Date?): String {
            if (t == null) return L.t("まだ使っていない")
            val m = (now.time - t.time) / 60_000
            return when {
                m < 60 -> L.f("%d 分前", maxOf(1L, m))
                m < 24 * 60 -> L.f("%d 時間前", m / 60)
                else -> L.f("%d 日前", m / (24 * 60))
            }
        }
        val body = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(dp(24), dp(16), dp(24), 0) }
        fun line(t: String, size: Float, c: Int? = null) = TextView(this).apply { setTextSize(TypedValue.COMPLEX_UNIT_SP, size); text = t; c?.let { setTextColor(it) } }
        if (message != null) body.addView(line(message, 15f).apply { setPadding(0, 0, 0, dp(12)) })
        var chosen = -1
        var dlg: AlertDialog? = null
        if (ds == null) {
            body.addView(line(L.t("一覧を読めませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。"), 15f))
        } else {
            body.addView(line(if (u.max > 0) L.f("このリンクで使っているデバイス（上限 %d 台）", u.max) else L.t("このリンクで使っているデバイス（制限なし）"), 16f))
            val group = android.widget.RadioGroup(this).apply { setPadding(0, dp(8), 0, dp(8)) }
            ds.forEachIndexed { i, d ->
                val can = d.h == mine || d.idle
                group.addView(android.widget.RadioButton(this).apply {
                    id = View.generateViewId()
                    text = Kind.name(d.kind) + (if (d.h == mine) L.t("（このデバイス）") else "") + "　" +
                        L.f("最後に使った：%s", ago(d.seen ?: d.added)) + if (can) "" else "　" + L.t("（外せません）")
                    isEnabled = can
                    setOnClickListener { chosen = i; dlg?.getButton(AlertDialog.BUTTON_POSITIVE)?.isEnabled = true }
                })
            }
            if (ds.isEmpty()) body.addView(line(L.t("（まだありません）"), 15f, gray))
            body.addView(group)
            body.addView(line(L.t("このデバイスはいつでも外せます。ほかのデバイスは、最後に使ってから 1 日たったものだけ外せます（なくしたデバイスなど）。"), 13f, gray))
        }
        // 台数のお願いの返事（あれば）
        val more = moreAnswerOnce(l, u)
        if (more != null) body.addView(line(moreText(more), 14f).apply { setPadding(0, dp(12), 0, 0) })
        val canAsk = u != null && u.moreOk && u.max in 1..9   // 返事を待っている間も頼み直せる（お願いが届かずに消えたときに、待ち続けないように）
        val b = AlertDialog.Builder(this).setTitle(L.t("デバイスを管理…").trimEnd('…')).setView(ScrollView(this).apply { addView(body) })
            .setNegativeButton(L.t("閉じる"), null)
        if (ds != null) b.setPositiveButton(L.t("選んだデバイスの登録を外す")) { _, _ -> if (chosen >= 0) confirmRemove(l, ds[chosen], ds[chosen].h == mine) }
        if (canAsk) b.setNeutralButton(L.t("台数の引き上げを申請…")) { _, _ -> askMore(l, u!!.max) }
        dlg = b.create()
        dlg.show()
        dlg.getButton(AlertDialog.BUTTON_POSITIVE)?.isEnabled = false
    }

    private fun confirmRemove(l: VlessLink, d: Net.Dev, self: Boolean) {
        AlertDialog.Builder(this)
            .setMessage(L.t(if (self) "このデバイスの登録を外しますか？\n\n外すと、このデバイスではつながらなくなり、空いた分をほかのデバイスで使えます（このデバイスでまた「接続」を押すと、空きがあれば登録し直します）。"
                            else "選んだデバイスの登録を外しますか？\n\n外したデバイスはつながらなくなり、空いた分をほかのデバイスで使えます。"))
            .setPositiveButton(L.t("はい")) { _, _ -> removeDevice(l, d, self) }
            .setNegativeButton(L.t("いいえ"), null)
            .show()
    }

    // 登録を外す。このデバイスなら、先に切ってから（外すとつながらなくなるため）
    private fun removeDevice(l: VlessLink, d: Net.Dev, self: Boolean) {
        val dev = prefs.deviceFor(l.id)
        if (self && state != "off" && state != "ng") disconnect()
        managing = true; refresh()
        val key = prefs.deviceKey()
        Thread {
            val result = viaInfo(l) { p -> if (self) (if (dev != null) Net.deactivate(p, l.id, dev.key) else null) else Net.kick(p, l.id, key, d.h) }
            if (result == "ok" && self) { prefs.clearDevice(); android.util.Log.i("Riftgate", "this device is unregistered") }
            val msg = when (result) {
                "ok" -> L.t(if (self) "このデバイスの登録を外しました。ほかのデバイスで、同じリンクを使えます。" else "選んだデバイスの登録を外しました。")
                "recent" -> L.t("そのデバイスは 1 日以内に使われているので外せませんでした。")
                "busy" -> L.t("デバイスの登録や削除が続いたので、しばらく受け付けられません。1 時間ほどたってから、もう一度試してください。")
                else -> L.t("登録を外せませんでした。サーバーにつながらないか、サーバーの版が古いのかもしれません。少したってからもう一度試してください。")
            }
            ui.post {
                managing = false
                if (result == "ok" && self) state = "off"
                refresh()
                manageDevices(msg)
            }
        }.start()
    }

    private fun failText(reach: Boolean): String {
        if (!reach) return L.t("サーバーに接続できません。サーバーが停止したか、IP アドレスが変わった可能性があります。管理者に確認してください。")
        val month = SimpleDateFormat("yyyy-MM", Locale.US).apply { timeZone = TimeZone.getTimeZone("UTC") }.format(Date())
        val overCap = prefs.lastMonth == month && prefs.lastCap > 0 && prefs.lastUsed >= prefs.lastCap
        return if (overCap) L.t("サーバーには届きましたが、断られました。今月の上限に達したのかもしれません（来月に戻ります）。")
        else L.t("サーバーには到達しましたが、接続が拒否されました。リンクが古い可能性があります。管理者に新しいリンクを依頼してください。")
    }

    private fun disconnect() {
        RiftVpnService.stop(this)
        gen++; following = false; confirmed = false; failure = null; stopping = true
        state = "off"; latency = 0; resetLive()
        refresh()
    }

    private fun resetLive() { liveLast = null; rateUp = -1.0; rateDown = -1.0; liveTicks = 0; liveGen++ }

    // バイト／秒 → 「1.2 Mbps」「80 kbps」
    private fun rate(bytesPerSec: Double): String {
        val bits = bytesPerSec.coerceAtLeast(0.0) * 8
        return if (bits >= 999.5e3) String.format(Locale.US, "%.1f Mbps", bits / 1e6) else String.format(Locale.US, "%.0f kbps", bits / 1e3)
    }

    // 1 秒ごとに呼ばれる（つないでいて画面が出ているとき）。2 秒ごとに今の速さ、1 分ごとに遅延を測り直す
    private fun live() {
        liveTicks++
        if (liveTicks % 2 == 0) {
            val uid = android.os.Process.myUid()
            val rx = TrafficStats.getUidRxBytes(uid)
            val tx = TrafficStats.getUidTxBytes(uid)
            val now = System.currentTimeMillis()
            if (rx >= 0 && tx >= 0) {   // 数えられない端末（UNSUPPORTED = -1）なら出さない
                val last = liveLast
                val sec = (now - liveLastAt) / 1000.0
                if (last != null && sec > 0.5 && sec < 30 && tx >= last[0] && rx >= last[1]) {
                    rateUp = (tx - last[0]) / sec
                    rateDown = (rx - last[1]) / sec
                    showLive()
                }
                liveLast = longArrayOf(tx, rx); liveLastAt = now
            }
        }
        // 1 分ごと。アプリを開き直したばかりで遅延がまだ無いときは、すぐ測る
        if ((liveTicks % 60 == 0 || (latency <= 0 && liveTicks == 1)) && !measuring) {
            measuring = true
            val port = RiftVpnService.httpPort
            val gen = liveGen
            Thread {
                val ms = try { Net.latency(port) } catch (e: Throwable) { -1 }
                ui.post { measuring = false; if (ms > 0 && state == "on" && gen == liveGen) { latency = ms; refresh() } }
            }.start()
        }
    }

    // 今のつながりの決まりを決めたときに使った（またはそのあと確かめた）、サーバーの IP の判定
    @Volatile private var seenIpc: String? = null
    @Volatile private var seenIpcc: String? = null

    // 「アップデート」を押した：中継を通してダウンロードし、確かめてから Android のインストーラーに渡す
    private fun update() {
        val u = upd ?: return
        if (updBusy) return
        updBusy = true
        updText = L.f("ダウンロード中… %d%%", 0); refresh()
        val port = RiftVpnService.httpPort
        val on = state == "on"
        Thread {
            val ok = Update.ready(this, u) || (on && Update.download(this, port, u) { p -> ui.post { if (updBusy) { updText = L.f("ダウンロード中… %d%%", p); refresh() } } })
            ui.post {
                updBusy = false
                if (!ok) {
                    // 置いてある版が変わったのかもしれない：次に使用量を読むとき（1 分以内）に、新しい版の情報を読み直す
                    if (on) updCheckedAt = 0
                    updText = if (on) L.t("新しい版をダウンロードできませんでした。") else L.t("接続してから押してください。")
                    refresh()
                } else if (shown) install(u) else downloaded = u
            }
        }.start()
    }

    private fun install(u: Update.Info) {
        // このアプリからのインストールを許可していなければ、設定を開く（戻ってきたら続ける）
        if (Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
            installWanted = true
            updText = L.t("「このアプリからのインストールを許可」をオンにして、戻ってきてください。")
            refresh()
            val pkg = android.net.Uri.parse("package:$packageName")
            val opened = runCatching { startActivity(Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, pkg)) }.isSuccess ||
                runCatching { startActivity(Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES)) }.isSuccess
            if (!opened) installWanted = false
            return
        }
        updText = L.t("確認の画面が出たら、アップデートを許可してください（入れている間は接続が切れます。終わったらアプリを開いて、もう一度つないでください）。")
        refresh()
        Thread {
            val ok = Update.install(applicationContext, u)
            ui.post { if (!ok) { updText = L.t("アップデートできませんでした。もう一度押してください。"); refresh() } }
        }.start()
    }

    private fun loadUsage() {
        lastUsageAt = System.currentTimeMillis()
        val l = VlessLink.parse(prefs.link) ?: return
        val port = RiftVpnService.httpPort
        val myGen = gen
        Thread {
            // 新しい版があるか（6 時間ごと）
            if (System.currentTimeMillis() - updCheckedAt > 6 * 3600_000L) {
                updCheckedAt = System.currentTimeMillis()
                val n = Update.latest(port, l.rk)
                if (n != null && n.code > Update.current(this)) ui.post { if (upd != n) { upd = n; if (!updBusy) updText = null }; refresh() }
            }
            val u = Net.usage(port, l.id) ?: return@Thread
            // ホストが IP を変えた：古いサーバーに置かれた新しいリンク（ホストの PC の鍵で署名を確かめたもの）に入れ替えて、つなぎ直す
            val moveTo = Update.move(l, u.moveLink, u.moveSig)
            // 国の判定をまだ知らせていなければ、使用量を読むついでに知らせる（届かなければ次に読むときにもう一度）
            val dev = prefs.deviceFor(l.id)
            val place = prefs.lastPlace
            val reported = dev != null && !prefs.reported && state == "on" && Net.report(port, l.id, dev.key, place, prefs.lastWhy)
            if (reported) prefs.reported = true
            // その国の IP の範囲を受け取る（無い・古い）。無かったのを受け取れたら、つなぎ直して使う
            var ipsNew = false
            if (CountryIps.needed(place) && CountryIps.stale(this, place)) {
                val had = CountryIps.load(this, place) != null
                Net.countryIps(port, l.id, place)?.let { CountryIps.save(this, place, it); ipsNew = !had; android.util.Log.i("Riftgate", "country list updated: $place") }
            }
            // サーバーが送り元の IP で国を決めた：今の決まりを決めたときと違えば決め直し、違えばつなぎ直す（このアプリの通信は VPN の外なので、直接の試しができる）
            val myH = dev?.let { java.security.MessageDigest.getInstance("SHA-256").digest(it.id.toByteArray()).joinToString("") { b -> "%02x".format(b) }.take(12) }
            val me = u.devices?.firstOrNull { it.h == myH }
            val ipc = me?.ipc; val ipcc = me?.ipcc
            var ipChanged = ipsNew
            if (myGen != gen) return@Thread   // つなぎ直された後に新しい国だけを控えると、次に読んだとき「変わっていない」と見て、使われないままになる
            if (ipc != null && (ipc != seenIpc || ipcc != seenIpcc)) {
                seenIpc = ipc; seenIpcc = ipcc
                if (ipc != prefs.lastIpc) prefs.lastIpc = ipc
                if (ipcc != prefs.lastIpcc) prefs.lastIpcc = ipcc
                val (want, w) = Place.decide(this, prefs.region, place, ipc, ipcc)
                android.util.Log.i("Riftgate", "ip country: " + ipc + (if (ipcc != null) " $ipcc" else "") + " -> rules " + (if (want == "") "all via relay" else want) + " (" + w + ")")
                if (want != place) ipChanged = true
            }
            if (myGen != gen) return@Thread   // 上と同じ
            val month = SimpleDateFormat("yyyy-MM", Locale.US).apply { timeZone = TimeZone.getTimeZone("UTC") }.format(Date())
            prefs.lastUsed = u.used; prefs.lastCap = u.cap; prefs.lastMonth = month
            // ホストが「友達がいる国」を変えた：つないでいれば、つなぎ直して新しい決まりにする
            val newRegion = u.region != null && u.region != (prefs.region ?: "auto")
            if (newRegion) { prefs.region = if (u.region == "auto") null else u.region; android.util.Log.i("Riftgate", "region updated: " + u.region) }
            // 国が決まり、今の決まりと同じなら、つなぎ直さない（全部の通信が一瞬切れるため）
            val changed = ipChanged || (newRegion && (u.region == "auto" || (if (u.region == "none") "" else u.region) != place))
            // 画面を見ていないとき（裏に回している間）は返事を消さない（次に開いたときに出す）
            val more = if (shown) moreAnswerOnce(l, u)?.takeIf { it.first != "wait" } else null
            ui.post {
                if (myGen != gen) return@post   // 読んでいる間に切られた・つなぎ直された（作り直す前の画面の返事で、新しい接続を止めない）
                // 古いサーバーはこのあと消されるので、ほかのことより先に移る（まだ同じリンクを使っているときだけ）
                if (moveTo != null && u.moveLink != null && state == "on" && VlessLink.parse(prefs.link)?.host == l.host) {
                    android.util.Log.i("Riftgate", "server moved: reconnecting with the new link")
                    prefs.link = u.moveLink
                    usage = null
                    reconnect()
                    return@post
                }
                usage = u
                // 台数のお願いに返事があった：1 回だけ知らせる
                if (more != null) android.widget.Toast.makeText(this, moreText(more), android.widget.Toast.LENGTH_LONG).show()
                // 知らせた直後：サーバーはすぐ送り元の IP で国を決めるので、4 秒後と 12 秒後に読み直して確かめる
                if (reported) for (ms in longArrayOf(4000, 12000)) ui.postDelayed({ if (state == "on") loadUsage() }, ms)
                if (changed && state == "on") {
                    reconnect()
                    return@post
                }
                refresh()
            }
        }.start()
    }

    // 中継を止めて、つなぎ直す（国の決まりが変わった・ホストが IP を変えたとき）
    private fun reconnect() {
        RiftVpnService.stop(this); state = "connecting"; latency = 0; refresh()
        val myGen = ++gen
        claim(myGen); confirmed = false
        // 前の VPN が止まってから（止まる前の「動いている」を新しいつながりと取り違えないように）
        Thread {
            val until = System.currentTimeMillis() + 5000
            while (RiftVpnService.running && System.currentTimeMillis() < until) Thread.sleep(100)
            ui.post { if (myGen == gen && state == "connecting") { state = "off"; begin() } }
        }.start()
    }
}
