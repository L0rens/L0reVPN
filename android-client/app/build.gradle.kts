import java.net.URI
import java.security.MessageDigest
import java.util.zip.ZipFile

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}
fun quoted(value: String) = "\"" + value.replace("\\", "\\\\").replace("\"", "\\\"") + "\""

val upstreamAwg = rootProject.file("vendor/amneziawg-android")
val awgNative = layout.buildDirectory.dir("generated/officialAwg/jniLibs")
val awgApk = providers.gradleProperty("officialAwgApk")
val prepareOfficialAwg by tasks.registering {
    val checksum = "74f109a948f012e8b90b4055e98bb9bee77bbb8e5d0fe7d5a057dd9698009697"
    inputs.property("apkSha256", checksum)
    if (awgApk.isPresent) inputs.file(file(awgApk.get()))
    outputs.dir(awgNative)
    doLast {
        val archive = awgApk.orNull?.let(::file) ?: File(temporaryDir, "AmneziaWG.apk").also { download ->
            val url = URI("https://github.com/amnezia-vpn/amneziawg-android/releases/download/v3.1.20260814/AmneziaWG-3.1.202060814.apk")
            url.toURL().openConnection().apply {
                connectTimeout = 15_000
                readTimeout = 30_000
            }.getInputStream().use { input -> download.outputStream().use { input.copyTo(it) } }
        }
        val digest = MessageDigest.getInstance("SHA-256")
        archive.inputStream().use { input ->
            val buffer = ByteArray(64 * 1024)
            while (true) {
                val count = input.read(buffer)
                if (count < 0) break
                digest.update(buffer, 0, count)
            }
        }
        check(digest.digest().joinToString("") { "%02x".format(it) } == checksum) {
            "The AmneziaWG APK does not match the pinned official release."
        }
        ZipFile(archive).use { apk ->
            for (abi in listOf("arm64-v8a", "armeabi-v7a", "x86", "x86_64")) {
                val entry = checkNotNull(apk.getEntry("lib/$abi/libwg-go.so"))
                val library = awgNative.get().file("$abi/libwg-go.so").asFile
                library.parentFile.mkdirs()
                apk.getInputStream(entry).use { input -> library.outputStream().use { input.copyTo(it) } }
            }
        }
    }
}
tasks.matching { it.name == "preBuild" }.configureEach { dependsOn(prepareOfficialAwg) }

android {
    namespace = "io.lorevpn"
    compileSdk = 35
    sourceSets["main"].res.srcDir(rootProject.file("../assets/client"))
    sourceSets["main"].java.srcDir(upstreamAwg.resolve("java"))
    sourceSets["main"].jniLibs.srcDir(awgNative)
    sourceSets["main"].assets.srcDir(upstreamAwg.resolve("licenses"))
    buildToolsVersion = "35.0.0"
    defaultConfig {
        applicationId = "io.lorevpn"
        minSdk = 26
        targetSdk = 35
        versionCode = 12
        versionName = "0.1.11"
        buildConfigField("String", "API_URL", quoted(providers.gradleProperty("vpnApiUrl").orElse("").get()))
        buildConfigField("String", "API_RELAY_IP", quoted(providers.gradleProperty("vpnApiRelayIp").orElse("").get()))
        // Known addresses of the API server (deploy/api-endpoints.txt, set by CI), tried next to DNS.
        buildConfigField("String", "API_ADDRESSES", quoted(providers.gradleProperty("vpnApiAddresses").orElse("").get()))
        // Self-update: base64 SubjectPublicKeyInfo of the manifest signing key (set by CI) and the release URL.
        buildConfigField("String", "UPDATE_PUBLIC_KEY", quoted(providers.gradleProperty("updatePublicKey").orElse("").get()))
        buildConfigField("String", "UPDATE_URL", quoted(providers.gradleProperty("updateUrl")
            .orElse("https://github.com/L0rens/L0reVPN/releases/download/android-latest/").get()))
    }
    // Release builds are signed with the PKCS#12 keystore from CI. Every update must use the same key,
    // otherwise Android refuses to install it over the existing app.
    val releaseKeystore = providers.environmentVariable("ANDROID_KEYSTORE_FILE")
    signingConfigs {
        create("release") {
            if (releaseKeystore.isPresent) {
                storeFile = file(releaseKeystore.get())
                storeType = "pkcs12"
                storePassword = providers.environmentVariable("ANDROID_KEYSTORE_PASSWORD").get()
                keyAlias = providers.environmentVariable("ANDROID_KEY_ALIAS").orElse("lorevpn").get()
                keyPassword = storePassword
            }
        }
    }
    buildTypes {
        release {
            isMinifyEnabled = false
            if (releaseKeystore.isPresent) signingConfig = signingConfigs.getByName("release")
        }
    }
    lint { checkReleaseBuilds = false }
    buildFeatures { compose = true; buildConfig = true }
    // Keep the universal APK small by letting Android extract the aligned native libraries.
    packaging { jniLibs.useLegacyPackaging = true }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
        isCoreLibraryDesugaringEnabled = true
    }
    kotlinOptions { jvmTarget = "17" }
}

dependencies {
    coreLibraryDesugaring("com.android.tools:desugar_jdk_libs:2.1.5")
    implementation("androidx.activity:activity-compose:1.10.1")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.8.7")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.7")
    implementation(platform("androidx.compose:compose-bom:2025.02.00"))
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-core")
    implementation("androidx.annotation:annotation:1.9.1")
    implementation("androidx.core:core:1.13.1")
    implementation("androidx.collection:collection:1.5.0")
    compileOnly("com.google.code.findbugs:jsr305:3.0.2")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.9.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20250107")
    testImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
    testImplementation("com.squareup.okhttp3:okhttp-tls:4.12.0")
}
