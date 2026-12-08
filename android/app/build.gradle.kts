plugins {
    id("com.android.application")
}

android {
    namespace = "com.crosscopy.clipsync"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.crosscopy.clipsync"
        minSdk = 26
        targetSdk = 35
        versionCode = 1
        versionName = "1.0"
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    implementation("androidx.core:core:1.16.0")
}

dependencies {
    testImplementation("junit:junit:4.13.2")
}

tasks.withType<Test>().configureEach {
    // Interop test against a running PC app: set CLIPSYNC_KEY (base64) and CLIPSYNC_CODE
    environment("CLIPSYNC_KEY", System.getenv("CLIPSYNC_KEY") ?: "")
    environment("CLIPSYNC_CODE", System.getenv("CLIPSYNC_CODE") ?: "")
}
