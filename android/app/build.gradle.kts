import org.gradle.api.file.DirectoryProperty
import org.gradle.api.tasks.Exec
import org.gradle.api.tasks.OutputDirectory
import org.gradle.api.tasks.Sync

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

val supportedAbis = mapOf(
    "arm64-v8a" to "aarch64-linux-android",
    "x86_64" to "x86_64-linux-android",
)
val repoRoot = rootProject.layout.projectDirectory.dir("..")
val rustOutput = layout.buildDirectory.dir("rust-target")
val generatedLibraries = layout.buildDirectory.dir("rust-jniLibs")
val cargo = providers.gradleProperty("phonebridgeCargo").orElse("cargo")
val releaseSigning = listOf("KEYSTORE", "STORE_PASSWORD", "KEY_ALIAS", "KEY_PASSWORD").associateWith {
    providers.environmentVariable("PHONEBRIDGE_ANDROID_RELEASE_$it").orNull?.takeUnless(String::isEmpty)
}

abstract class StageRustLibraries : Sync() {
    @get:OutputDirectory
    abstract val jniDirectory: DirectoryProperty

    init { into(jniDirectory) }
}

android {
    namespace = "org.phonebridge.m0"
    compileSdk = 37
    buildToolsVersion = "37.0.0"
    ndkVersion = "28.2.13676358"

    defaultConfig {
        applicationId = "org.phonebridge.app"
        minSdk = 29
        targetSdk = 37
        versionCode = 31
        versionName = "2.1.2"
        ndk.abiFilters += supportedAbis.keys
    }

    if (releaseSigning.values.any { it != null }) {
        val missing = releaseSigning.filterValues { it == null }.keys
        require(missing.isEmpty()) { "Missing Android signing settings: ${missing.joinToString { "PHONEBRIDGE_ANDROID_RELEASE_$it" }}" }
        val releaseKey = signingConfigs.create("production") {
            storeFile = file(releaseSigning.getValue("KEYSTORE")!!)
            storePassword = releaseSigning.getValue("STORE_PASSWORD")
            keyAlias = releaseSigning.getValue("KEY_ALIAS")
            keyPassword = releaseSigning.getValue("KEY_PASSWORD")
        }
        buildTypes.getByName("release").signingConfig = releaseKey
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    buildFeatures { compose = true }
    sourceSets.getByName("main").assets.srcDir(repoRoot.dir("docs/user-guide"))
    testOptions.unitTests.all {
        it.systemProperty("phonebridge.pairingVectors", repoRoot.file("contracts/wire/v1/pairing-vectors.json").asFile.absolutePath)
    }
}

kotlin {
    sourceSets.getByName("main").kotlin.srcDir("../platform/src/main/kotlin")
    compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17)
}

dependencies {
    implementation(project(":feature:ui"))
    implementation(platform("androidx.compose:compose-bom:2025.05.00"))
    implementation("androidx.compose.runtime:runtime")
    implementation("androidx.activity:activity-compose:1.10.1")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.9.0")
    implementation("org.bouncycastle:bcprov-jdk18on:1.79")
    implementation("com.google.zxing:core:3.5.4")
    testImplementation("junit:junit:4.13.2")
    testImplementation("com.google.code.gson:gson:2.11.0") {
        exclude(group = "com.google.errorprone", module = "error_prone_annotations")
    }
}

val ndkDirectory = androidComponents.sdkComponents.ndkDirectory
val os = System.getProperty("os.name")
val windowsHost = os.startsWith("Windows")
val hostTag = when {
    windowsHost -> "windows-x86_64"
    os.startsWith("Mac") -> "darwin-x86_64"
    os.startsWith("Linux") -> "linux-x86_64"
    else -> error("Unsupported Android NDK host: $os")
}

val installRustLibraries = tasks.register<StageRustLibraries>("installRustLibraries") {
    jniDirectory.set(generatedLibraries)
}

supportedAbis.forEach { (abi, rustTarget) ->
    val nativeLibrary = rustOutput.map { it.file("$rustTarget/release/libphonebridge_android.so") }
    val task = tasks.register<Exec>("buildRust_${abi.replace('-', '_')}") {
        workingDir(repoRoot)
        inputs.files(repoRoot.file("Cargo.toml"), repoRoot.file("Cargo.lock"))
        inputs.files(fileTree(repoRoot.dir("crates")) {
            include("phonebridge-core/**", "phonebridge-android/**")
        })
        inputs.property("ndkVersion", android.ndkVersion)
        inputs.property("minSdk", android.defaultConfig.minSdk!!)
        inputs.property("cargo", cargo)
        outputs.file(nativeLibrary)
        doFirst {
            val toolchain = ndkDirectory.get().dir("toolchains/llvm/prebuilt/$hostTag/bin")
            val compiler = toolchain.file(if (windowsHost) "clang.exe" else "clang").asFile
            require(compiler.isFile) { "NDK linker missing: $compiler" }
            val targetVariable = rustTarget.uppercase().replace('-', '_')
            environment("CARGO_TARGET_${targetVariable}_LINKER", compiler.absolutePath)
            environment(
                "CARGO_TARGET_${targetVariable}_RUSTFLAGS",
                "-C link-arg=--target=$rustTarget${android.defaultConfig.minSdk} -C link-arg=-Wl,-z,max-page-size=16384",
            )
            commandLine(
                cargo.get(), "build", "--locked", "--release", "-p", "phonebridge-android",
                "--target", rustTarget, "--target-dir", rustOutput.get().asFile.absolutePath,
            )
        }
    }
    installRustLibraries.configure {
        dependsOn(task)
        from(nativeLibrary) { into(abi) }
    }
}

androidComponents.onVariants { variant ->
    variant.sources.jniLibs?.addGeneratedSourceDirectory(installRustLibraries, StageRustLibraries::jniDirectory)
}
