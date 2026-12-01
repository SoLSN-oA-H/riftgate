package app.riftgate.client

import android.graphics.Bitmap
import android.graphics.Rect
import android.media.Image
import androidx.camera.core.ImageInfo
import androidx.camera.core.ImageProxy
import androidx.camera.core.impl.TagBundle
import androidx.camera.core.impl.utils.ExifData
import zxingcpp.BarcodeReader

// QR コードを読む（zxing-cpp。斜め・傾き・小さい QR に強い。Apache 2.0）。カメラの映像からも、保存した画像からも
object Qr {
    private val reader by lazy {
        BarcodeReader(
            BarcodeReader.Options(
                formats = setOf(BarcodeReader.Format.QR_CODE),
                tryHarder = true,     // 斜め・ぼやけにも粘る
                tryRotate = true,     // 横向き・逆さま
                tryInvert = true,     // 暗い画面に白い QR
                tryDownscale = true,  // 大きい映像は縮めても試す（遠くて小さい QR も、近くて大きい QR も）
            )
        )
    }

    // カメラの映像（YUV）。明るさの面だけを、そのまま渡す（写さない・保存しない）
    fun fromImage(img: Image): String? = try {
        reader.read(CameraFrame(img)).firstOrNull { it.text != null }?.text
    } catch (e: Exception) {
        null
    }

    // 保存した画像（WeChat・QQ で受け取って保存したものなど）
    fun fromBitmap(b: Bitmap): String? = try {
        val argb = if (b.config == Bitmap.Config.ARGB_8888) b else b.copy(Bitmap.Config.ARGB_8888, false)
        reader.read(argb).firstOrNull { it.text != null }?.text
    } catch (e: Exception) {
        null
    }

    // zxing-cpp はカメラの映像を AndroidX の ImageProxy の形で受け取るので、Camera2 の Image をその形に見せる
    private class CameraFrame(private val img: Image) : ImageProxy {
        private val crop = Rect(0, 0, img.width, img.height)
        override fun close() {}   // Image は呼んだ側で閉じる
        override fun getCropRect(): Rect = crop
        override fun setCropRect(rect: Rect?) {}
        override fun getFormat(): Int = img.format
        override fun getHeight(): Int = img.height
        override fun getWidth(): Int = img.width
        override fun getPlanes(): Array<ImageProxy.PlaneProxy> = img.planes.map { p ->
            object : ImageProxy.PlaneProxy {
                override fun getRowStride() = p.rowStride
                override fun getPixelStride() = p.pixelStride
                override fun getBuffer() = p.buffer
            }
        }.toTypedArray()
        override fun getImageInfo(): ImageInfo = Info
        override fun getImage(): Image = img
    }

    private object Info : ImageInfo {
        override fun getTagBundle(): TagBundle = TagBundle.emptyBundle()
        override fun getTimestamp(): Long = 0
        override fun getRotationDegrees(): Int = 0
        override fun populateExifData(exifBuilder: ExifData.Builder) {}
    }
}
