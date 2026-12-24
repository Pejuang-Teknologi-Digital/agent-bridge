import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "id.pejuang.agentbridge"
    compileSdk = 36

    defaultConfig {
        applicationId = "id.pejuang.agentbridge"
        minSdk = 26
        targetSdk = 36
        versionCode = 1
        versionName = "0.1.0"
    }

    androidResources {
        localeFilters += listOf("en", "in")
    }

    // Release key lives outside the repo; alias and key password are optional (CI passes them)
    fun prop(name: String) = providers.gradleProperty(name).orNull?.takeIf { it.isNotBlank() }
    val store = prop("AB_STORE")
    signingConfigs {
        if (store != null) create("release") {
            storeFile = file(store)
            storePassword = providers.gradleProperty("AB_STORE_PASSWORD").get()
            keyAlias = prop("AB_KEY_ALIAS") ?: "agentbridge"
            keyPassword = prop("AB_KEY_PASSWORD") ?: providers.gradleProperty("AB_STORE_PASSWORD").get()
        }
    }

    buildTypes {
        debug {
            if (store != null) signingConfig = signingConfigs.getByName("release")
        }
        release {
            // No key: signed with the debug key so the APK still installs
            signingConfig = if (store != null) signingConfigs.getByName("release") else signingConfigs.getByName("debug")
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"))
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        buildConfig = true
    }

    packaging {
        resources.excludes += listOf("**/*.kotlin_builtins", "META-INF/*.version", "kotlin-tooling-metadata.json")
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
    }
}

// QR scanner runs inside Play services: no camera permission
dependencies {
    implementation("com.google.android.gms:play-services-code-scanner:16.1.0")
}
