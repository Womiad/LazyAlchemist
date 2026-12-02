plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}
android {
    namespace = "org.lazyalchemist.h20bridge"
    compileSdk = 35
    defaultConfig { applicationId = "org.lazyalchemist.h20bridge"; minSdk = 33; targetSdk = 35; versionCode = 1; versionName = "1.0" }
}
dependencies {
    implementation("com.github.polarofficial:polar-ble-sdk:8.3.0")
    implementation("androidx.activity:activity-ktx:1.10.0")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.7")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
}
