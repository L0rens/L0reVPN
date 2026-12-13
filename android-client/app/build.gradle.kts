plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}
fun quoted(value: String) = "\"" + value.replace("\\", "\\\\").replace("\"", "\\\"") + "\""

android {
    namespace = "io.lorevpn"
    compileSdk = 35
    sourceSets["main"].res.srcDir(rootProject.file("../assets/client"))
    buildToolsVersion = "35.0.0"
    defaultConfig {
        applicationId = "io.lorevpn"
        minSdk = 26
        targetSdk = 35
        versionCode = 2
        versionName = "0.1.1"
        buildConfigField("String", "API_URL", quoted(providers.gradleProperty("vpnApiUrl").orElse("").get()))
        buildConfigField("String", "API_RELAY_IP", quoted(providers.gradleProperty("vpnApiRelayIp").orElse("").get()))
    }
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
    implementation("com.zaneschepke:amneziawg-android:2.1.0") {
        exclude(group = "com.zaneschepke", module = "hevtunnel")
    }
    // The dependency supplies a JNI wrapper. The client does not use its Android UI dependencies.
    runtimeOnly("com.zaneschepke:hevtunnel:1.0.1") { isTransitive = false }
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.9.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20250107")
    testImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
    testImplementation("com.squareup.okhttp3:okhttp-tls:4.12.0")
}
