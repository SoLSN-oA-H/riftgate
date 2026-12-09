plugins {
    id("com.android.application")
}

android {
    namespace = "app.riftgate.client"
    compileSdk = 36

    defaultConfig {
        applicationId = "app.riftgate.client"
        minSdk = 26          // Android 8.0 以降
        targetSdk = 36
        versionCode = 28
        versionName = "0.4.10"
        ndk { abiFilters += listOf("arm64-v8a") }   // 今のスマホはほぼ全部 64 ビット（Xray もこれだけビルドする）
    }

    // 配る版の署名。鍵はリポジトリの外（build.ps1 -Release が、DPAPI で守った合言葉を戻して環境変数で渡す）。
    // 鍵が無いときは署名しない（配る版は作れない）
    val ksFile = System.getenv("RIFTGATE_KS_FILE")
    val ksPass = System.getenv("RIFTGATE_KS_PASS")
    signingConfigs {
        if (ksFile != null && ksPass != null) create("release") {
            storeFile = file(ksFile)
            storeType = "PKCS12"
            storePassword = ksPass
            keyAlias = "riftgate"
            keyPassword = ksPass
        }
    }
    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release")
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    packaging {
        jniLibs { useLegacyPackaging = true }
    }
    androidResources {
        noCompress += listOf("dat")   // 地図データは圧縮しない（大きさをそのまま読めるように）
    }
}

dependencies {
    // Xray（gomobile でビルドしたもの。android/build.ps1 が作る）
    implementation(files("libs/xraylib.aar"))
    // QR コードを読む（zxing-cpp。Apache 2.0。カメラの映像の受け渡しに AndroidX の camera-core を使う）
    implementation("io.github.zxing-cpp:android:3.1.1")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20250517")   // 試験だけ：Android の外でも org.json を本物で動かす（設定の JSON を作るため）
}
