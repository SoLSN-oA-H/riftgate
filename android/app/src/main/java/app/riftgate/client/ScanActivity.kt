package app.riftgate.client

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.ImageFormat
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.media.ImageReader
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.util.Size
import android.view.Gravity
import android.view.Surface
import android.view.TextureView
import android.widget.FrameLayout
import android.widget.TextView

// カメラで QR コードを読む。読めたら、その文字を返して閉じる（カメラの映像はどこにも保存しない）
class ScanActivity : Activity() {
    companion object { const val EXTRA_TEXT = "text" }

    private lateinit var view: TextureView
    private var thread: HandlerThread? = null
    private var handler: Handler? = null
    private var camera: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var reader: ImageReader? = null
    @Volatile private var done = false
    private var frames = 0
    private var previewSize = Size(0, 0)
    private var sensorDegrees = 0

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        view = TextureView(this)
        val hint = TextView(this).apply {
            text = L.t("QR コードを枠の中に写してください。")
            setTextColor(0xFFFFFFFF.toInt()); setShadowLayer(4f, 0f, 0f, 0xFF000000.toInt())
            textSize = 18f; setPadding(32, 32, 32, 32)
        }
        setContentView(FrameLayout(this).apply {
            setBackgroundColor(0xFF000000.toInt())
            addView(view)
            addView(Frame(this@ScanActivity))
            addView(hint, FrameLayout.LayoutParams(FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL))
        })
        if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) requestPermissions(arrayOf(Manifest.permission.CAMERA), 1)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) start() else { setResult(RESULT_CANCELED); finish() }
    }

    override fun onResume() {
        super.onResume()
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) start()
    }

    override fun onPause() {
        stop()
        super.onPause()
    }

    private fun start() {
        if (camera != null || done) return
        if (view.isAvailable) open() else view.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(s: SurfaceTexture, w: Int, h: Int) = open()
            override fun onSurfaceTextureSizeChanged(s: SurfaceTexture, w: Int, h: Int) = transform()
            override fun onSurfaceTextureDestroyed(s: SurfaceTexture) = true
            override fun onSurfaceTextureUpdated(s: SurfaceTexture) {}
        }
    }

    @SuppressLint("MissingPermission")
    private fun open() {
        if (camera != null || done) return
        val cm = getSystemService(CameraManager::class.java)
        // 後ろのカメラ（無ければ最初のカメラ）
        val id = cm.cameraIdList.firstOrNull { cm.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK }
            ?: cm.cameraIdList.firstOrNull() ?: run { finish(); return }
        val map = cm.getCameraCharacteristics(id).get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: run { finish(); return }
        sensorDegrees = cm.getCameraCharacteristics(id).get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 0
        // 読み取り用は高い解像度（800 万画素くらいまで）：小さく・遠くに写った QR でも、点の数を数えられるように。
        // 画面に出す映像は、同じ縦横の比の軽いもの（1920×1440 くらいまで）
        val size = map.getOutputSizes(ImageFormat.YUV_420_888).filter { it.width.toLong() * it.height <= 8_500_000 }
            .maxByOrNull { it.width.toLong() * it.height } ?: Size(1920, 1080)
        val ratio = size.width.toFloat() / size.height
        val previews = map.getOutputSizes(SurfaceTexture::class.java)
        previewSize = previews.filter { kotlin.math.abs(it.width.toFloat() / it.height - ratio) < 0.02f && it.width <= 1920 && it.height <= 1440 }
            .maxByOrNull { it.width * it.height }
            ?: previews.filter { it.width <= 1920 && it.height <= 1440 }.maxByOrNull { it.width * it.height } ?: size
        thread = HandlerThread("scan").also { it.start() }
        handler = Handler(thread!!.looper)
        reader = ImageReader.newInstance(size.width, size.height, ImageFormat.YUV_420_888, 2).apply {
            setOnImageAvailableListener({ r ->
                val img = r.acquireLatestImage() ?: return@setOnImageAvailableListener
                try {
                    if (done) return@setOnImageAvailableListener
                    frames++
                    val text = Qr.fromImage(img)   // 映像全体を読む（斜め・小さい QR も探す）
                    if (frames % 30 == 1) android.util.Log.d("Riftgate", "scan frame $frames ${img.width}x${img.height} found=${text != null}")
                    if (text != null) { done = true; runOnUiThread { finishWith(text) } }
                } finally { img.close() }
            }, handler)
        }
        cm.openCamera(id, object : CameraDevice.StateCallback() {
            override fun onOpened(c: CameraDevice) {
                camera = c
                view.surfaceTexture?.setDefaultBufferSize(previewSize.width, previewSize.height)
                runOnUiThread { transform() }
                val preview = Surface(view.surfaceTexture)
                val targets = listOf(preview, reader!!.surface)
                @Suppress("DEPRECATION")
                c.createCaptureSession(targets, object : CameraCaptureSession.StateCallback() {
                    override fun onConfigured(s: CameraCaptureSession) {
                        session = s
                        val req = c.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).apply {
                            targets.forEach { addTarget(it) }
                            set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE)
                        }.build()
                        try { s.setRepeatingRequest(req, null, handler) } catch (e: Exception) { finish() }
                    }
                    override fun onConfigureFailed(s: CameraCaptureSession) = finish()
                }, handler)
            }
            override fun onDisconnected(c: CameraDevice) { c.close(); camera = null }
            override fun onError(c: CameraDevice, error: Int) { c.close(); camera = null; finish() }
        }, handler)
    }

    private fun stop() {
        try { session?.close() } catch (e: Exception) { }
        session = null
        try { camera?.close() } catch (e: Exception) { }
        camera = null
        reader?.close(); reader = null
        thread?.quitSafely(); thread = null; handler = null
    }

    // カメラの映像を、画面の向きに合わせて回し、縦横の比を保ったまま画面いっぱいに出す
    private fun transform() {
        val vw = view.width.toFloat(); val vh = view.height.toFloat()
        val pw = previewSize.width.toFloat(); val ph = previewSize.height.toFloat()
        if (vw <= 0f || vh <= 0f || pw <= 0f || ph <= 0f) return
        @Suppress("DEPRECATION")
        val displayDegrees = when ((if (android.os.Build.VERSION.SDK_INT >= 30) display else windowManager.defaultDisplay)?.rotation) {
            Surface.ROTATION_90 -> 90; Surface.ROTATION_180 -> 180; Surface.ROTATION_270 -> 270; else -> 0
        }
        // カメラ自身の向き（sensorDegrees）は、Android が映像の側でもう直している（端末の本来の向きで正しく見える）。
        // ここでは、画面を回した分（displayDegrees）だけを戻す
        val cw = if (sensorDegrees % 180 == 0) pw else ph   // 端末の本来の向きで見たときの映像の幅・高さ
        val ch = if (sensorDegrees % 180 == 0) ph else pw
        val r = (360 - displayDegrees) % 360
        val bw = if (r % 180 == 0) cw else ch
        val bh = if (r % 180 == 0) ch else cw
        val cx = vw / 2f; val cy = vh / 2f
        val m = android.graphics.Matrix()
        m.setScale(cw / vw, ch / vh, cx, cy)      // 引き伸ばしを戻す
        m.postRotate(r.toFloat(), cx, cy)          // 画面を回した分を戻す
        val sc = maxOf(vw / bw, vh / bh)
        m.postScale(sc, sc, cx, cy)                // 画面いっぱいに
        view.setTransform(m)
    }

    override fun onConfigurationChanged(newConfig: android.content.res.Configuration) {
        super.onConfigurationChanged(newConfig)
        view.post { transform() }
    }

    // 真ん中の四角い枠（外側は暗く）。読むのは、だいたいこの中
    private class Frame(ctx: android.content.Context) : android.view.View(ctx) {
        private val dim = android.graphics.Paint().apply { color = 0x88000000.toInt() }
        private val line = android.graphics.Paint().apply {
            color = 0xFFFFFFFF.toInt(); style = android.graphics.Paint.Style.STROKE
            strokeWidth = 6f * ctx.resources.displayMetrics.density / 2f
        }
        override fun onDraw(c: android.graphics.Canvas) {
            val side = minOf(width, height) * 0.7f
            val l = (width - side) / 2f; val t = (height - side) / 2f
            c.drawRect(0f, 0f, width.toFloat(), t, dim)
            c.drawRect(0f, t + side, width.toFloat(), height.toFloat(), dim)
            c.drawRect(0f, t, l, t + side, dim)
            c.drawRect(l + side, t, width.toFloat(), t + side, dim)
            c.drawRect(l, t, l + side, t + side, line)
        }
    }

    private fun finishWith(text: String) {
        setResult(RESULT_OK, Intent().putExtra(EXTRA_TEXT, text))
        finish()
    }
}
