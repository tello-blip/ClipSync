import java.util.Properties

plugins {
    id("com.android.application")
}

// Release signing: put the keystore details in android/keystore.properties (never committed):
//   storeFile=C:/path/to/clipsync.jks
//   storePassword=...
//   keyAlias=clipsync
//   keyPassword=...
val keystoreFile = rootProject.file("keystore.properties")
val keystore = Properties().apply { if (keystoreFile.exists()) keystoreFile.inputStream().use { load(it) } }

android {
    namespace = "com.crosscopy.clipsync"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.crosscopy.clipsync"
        minSdk = 26
        targetSdk = 35
        versionCode = 2
        versionName = "1.1"
    }

    signingConfigs {
        if (keystoreFile.exists()) {
            create("release") {
                storeFile = file(keystore.getProperty("storeFile"))
                storePassword = keystore.getProperty("storePassword")
                keyAlias = keystore.getProperty("keyAlias")
                keyPassword = keystore.getProperty("keyPassword")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            if (keystoreFile.exists()) signingConfig = signingConfigs.getByName("release")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    implementation("androidx.core:core:1.16.0")
    testImplementation("junit:junit:4.13.2")
}

tasks.withType<Test>().configureEach {
    // Interop test against a running PC app: set CLIPSYNC_KEY (base64) and CLIPSYNC_CODE
    environment("CLIPSYNC_KEY", System.getenv("CLIPSYNC_KEY") ?: "")
    environment("CLIPSYNC_CODE", System.getenv("CLIPSYNC_CODE") ?: "")
}
