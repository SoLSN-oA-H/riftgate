package app.riftgate.client

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.VpnService
import android.os.Build
import android.os.ParcelFileDescriptor
import java.io.File
import java.net.ServerSocket

// スマホ全体の通信を中継に通す（VPN）。仮想ネットワーク（TUN）を作って、その番号を Xray に渡す。
// ・このアプリ自身（＝Xray が中継へつなぐ通信）は VPN の外に出す（輪にならないように）
// ・中国の決まりのときは、QQ・WeChat なども VPN の外（いつもの本当の IP から出す。日本の IP から見えると怪しまれるため）
class RiftVpnService : VpnService() {

    companion object {
        const val ACTION_START = "app.riftgate.client.START"
        const val ACTION_STOP = "app.riftgate.client.STOP"
        private const val CHANNEL = "vpn"

        // VPN の外に出すアプリ（いつもの本当の IP・ふつうのネットワークを使わせる）
        // ・QQ・WeChat・TIM・企業微信（Windows 版の RealIpApps と同じ考え方。日本の IP から見えると怪しまれるため）
        // ・支払い・銀行・買い物・生活のアプリ：VPN がつながっていること自体を見て止めることがある（支付宝で報告あり）。
        //   どれも中国から直接つながるサービスなので、外に出して困ることはない。パッケージ名は Google Play・应用宝の公式ページで確かめた
        // 中国以外（Place で決める）では PayPal だけを外に出す（VPN の IP を嫌うのはどこの国でも同じ。ほかは中国のサービス）
        private const val PAYPAL = "com.paypal.android.p2pmobile"
        private val REAL_IP_APPS = listOf(
            "com.tencent.mobileqq", "com.tencent.tim", "com.tencent.mm", "com.tencent.wework",
            "com.eg.android.AlipayGphone",       // 支付宝
            "com.unionpay",                      // 云闪付
            "com.icbc",                          // 中国工商银行
            "com.chinamworld.main",              // 中国建设银行
            "com.android.bankabc",               // 中国农业银行
            "com.chinamworld.bocmbci",           // 中国银行
            "cmb.pb",                            // 招商银行
            PAYPAL,                              // PayPal
            "com.taobao.taobao",                 // 淘宝
            "com.tmall.wireless",                // 天猫
            "com.jingdong.app.mall",             // 京东
            "com.xunmeng.pinduoduo",             // 拼多多
            "com.taobao.idlefish",               // 闲鱼
            "com.sankuai.meituan",               // 美团
            "me.ele",                            // 饿了么（淘宝闪购）
            "com.sdu.didi.psnger",               // 滴滴
            "com.MobileTicket",                  // 铁路12306
        )

        @Volatile var running = false; private set
        @Volatile var httpPort = 0; private set
        @Volatile var lastError: String? = null
        // このサービスが Xray を動かしている。Xray はアプリに 1 つだけなので、
        // 止めるのは自分が動かしたときだけ（登録のために画面側が動かした Xray を止めないように）
        @Volatile var xrayUp = false; private set
        private val lock = Any()
        // 開始・停止の頼みの番号。開始の途中で停止（や次の開始）が来たら、古い開始は VPN を作らずにやめる
        // （やめないと、画面は「切れた」なのに VPN だけが残り、Xray が動かずスマホの通信が全部止まる）
        private val gen = java.util.concurrent.atomic.AtomicInteger()
        private val startLock = Any()   // 開始は 1 つずつ

        fun start(ctx: Context) {
            val i = Intent(ctx, RiftVpnService::class.java).setAction(ACTION_START)
            if (Build.VERSION.SDK_INT >= 26) ctx.startForegroundService(i) else ctx.startService(i)
        }

        fun stop(ctx: Context) {
            ctx.startService(Intent(ctx, RiftVpnService::class.java).setAction(ACTION_STOP))
        }
    }

    private var tun: ParcelFileDescriptor? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val my = gen.incrementAndGet()
        when (intent?.action) {
            ACTION_STOP -> { shutdown(); stopSelf(); return START_NOT_STICKY }
            else -> {
                foreground()
                Thread { synchronized(startLock) { if (my == gen.get()) begin(my) } }.start()
            }
        }
        return START_NOT_STICKY
    }

    private fun begin(my: Int) {
        lastError = null
        try {
            val prefs = Prefs(this)
            val invite = VlessLink.parse(prefs.link) ?: throw Exception("no link")
            // リンクの ID は招待の鍵。登録したデバイスなら、このデバイス専用の ID でつなぐ
            val link = prefs.deviceFor(invite.id)?.let { invite.copy(id = it.id) } ?: invite
            val assets = assetDir()
            val port = ServerSocket(0).use { it.localPort }   // 空いているポート
            val place = prefs.lastPlace   // 画面側（MainActivity.begin）が、つなぐ前に Place で決めたもの
            val china = place == "CN"
            val countryIps = if (CountryIps.needed(place)) CountryIps.load(this, place) else null
            val b = Builder()
                .setSession(getString(R.string.app_name))
                .setMtu(1500)
                .addAddress(XrayConfig.TUN_ADDRESS, XrayConfig.TUN_PREFIX)
                .addRoute("0.0.0.0", 0)
                .addAddress(XrayConfig.TUN_ADDRESS6, XrayConfig.TUN_PREFIX6)
                .addRoute("::", 0)
                .addDnsServer(XrayConfig.TUN_DNS)
            b.addDisallowedApplication(packageName)
            for (p in if (china) REAL_IP_APPS else listOf(PAYPAL)) try { b.addDisallowedApplication(p) } catch (e: PackageManager.NameNotFoundException) { }
            if (Build.VERSION.SDK_INT >= 29) b.setMetered(false)
            val pfd = b.establish() ?: throw Exception("VPN not permitted")
            synchronized(lock) {
                // 作っている間に停止（や次の開始）が来ていたら、作った VPN を閉じてやめる
                if (my != gen.get()) { try { pfd.close() } catch (e: Exception) { }; return }
                synchronized(this) { tun?.close(); tun = pfd }
                if (xrayUp) { try { xraylib.Xraylib.stop() } catch (e: Throwable) { }; xrayUp = false }   // 前の開始の Xray（2 つ動かさない）
                xraylib.Xraylib.start(XrayConfig.tun(link, port, place, countryIps), pfd.fd, assets.absolutePath)
                xrayUp = true
                httpPort = port
                running = true
            }
        } catch (e: Throwable) {
            if (my != gen.get()) return   // もう新しい頼みが来ている（その頼みに任せる）
            lastError = e.message ?: e.toString()
            shutdown()
            stopSelf()
        }
    }

    private fun shutdown() {
        running = false
        synchronized(lock) {
            running = false   // 開始が lock の中で true にした直後でも、ここで必ず false に戻す
            if (xrayUp) { try { xraylib.Xraylib.stop() } catch (e: Throwable) { }; xrayUp = false }
        }
        synchronized(this) { try { tun?.close() } catch (e: Exception) { }; tun = null }
        if (Build.VERSION.SDK_INT >= 24) stopForeground(STOP_FOREGROUND_REMOVE)
    }

    override fun onRevoke() {   // ほかの VPN アプリに切り替えられたなど
        shutdown()
        stopSelf()
    }

    override fun onDestroy() {
        shutdown()
        super.onDestroy()
    }

    // 地図データ（geoip.dat・geosite.dat）を、アプリの中から書き出す（大きさが違うときだけ）
    private fun assetDir(): File = xrayAssetDir(this)

    private fun foreground() {
        val nm = getSystemService(NotificationManager::class.java)
        if (Build.VERSION.SDK_INT >= 26) nm.createNotificationChannel(NotificationChannel(CHANNEL, getString(R.string.app_name), NotificationManager.IMPORTANCE_LOW))
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val n = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.mipmap.ic_launcher)
            .setContentTitle(L.t("Riftgate でつないでいます"))
            .setContentIntent(open)
            .setOngoing(true)
            .build()
        if (Build.VERSION.SDK_INT >= 34) startForeground(1, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        else startForeground(1, n)
    }
}
