import java.security.MessageDigest

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

val protocolJniDir = rootProject.layout.projectDirectory.dir("../Build/android/jni")

val releaseStorePath = providers.environmentVariable("MIGA_RELEASE_STORE_FILE").orNull
val releaseStorePassword = providers.environmentVariable("MIGA_RELEASE_STORE_PASSWORD").orNull
val releaseKeyAlias = providers.environmentVariable("MIGA_RELEASE_KEY_ALIAS").orNull
val releaseKeyPassword = providers.environmentVariable("MIGA_RELEASE_KEY_PASSWORD").orNull
val requestedVersion = providers.gradleProperty("migaVersionName").orNull ?: "1.4.16"
val qaRelease = providers.gradleProperty("migaQaRelease").orNull?.toBooleanStrict()
    ?: requestedVersion.endsWith("-qa")
check(qaRelease || !requestedVersion.endsWith("-qa")) { "A QA version requires the QA update channel" }
val endToEnd = providers.gradleProperty("migaE2e").orNull == "true"
val serverAssets = providers.gradleProperty("migaServerAssets").map { file(it) }
// Compare against the site module actually packaged in this APK.
val mirrorScript = serverAssets.orNull?.let { assets ->
    tarTree(resources.gzip(assets.resolve("vpn-server/server-bundle.dat")))
        .matching { include("**/miga-mirror.py") }.singleFile
} ?: rootProject.file("../miga_server/miga-mirror.py")
val mirrorRevision = Regex("""(?m)^MODULE_REVISION = "([0-9]+\.[0-9]+\.[0-9]+)"\s*$""")
    .find(providers.fileContents(layout.projectDirectory.file(mirrorScript.absolutePath)).asText.get())
    ?.groupValues?.get(1).orEmpty()
val bundledServiceVersion = serverAssets.orNull?.let { assets ->
    tarTree(resources.gzip(assets.resolve("vpn-server/server-bundle.dat")))
        .matching { include("**/ServerVersion.inc") }.singleFile.readText().trim().trim('"')
        .also { require(it.matches(Regex("""[0-9]+(\.[0-9]+){2,3}"""))) }
}.orEmpty()
val prepareLifecycle = tasks.register<Sync>("prepareLifecycle") {
    from(rootProject.file("../MIGA Agent/Administration/server-lifecycle.py"))
    into(layout.buildDirectory.dir("generated/lifecycleAssets"))
}
val releaseSigningValues = listOf(releaseStorePath, releaseStorePassword, releaseKeyAlias, releaseKeyPassword)
val updateSourceOrigin = providers.gradleProperty("migaUpdateSourceOrigin")
    .orElse("https://45.90.16.221")
val fullPortal = providers.gradleProperty("migaFullPortal").orNull?.toBooleanStrict() ?: false
check(!fullPortal || providers.gradleProperty("migaUpdateSourceOrigin").orNull?.isNotBlank() == true) {
    "A full portal requires an explicit migaUpdateSourceOrigin"
}
val releaseSigningEnabled = releaseSigningValues.all { !it.isNullOrBlank() }
check(releaseSigningValues.none { !it.isNullOrBlank() } || releaseSigningEnabled) {
    "Set all four MIGA_RELEASE_* environment variables to sign the release APK."
}

android {
    namespace = "org.miga.android"
    compileSdk = 37

    defaultConfig {
        applicationId = "org.miga.android"
        minSdk = 29
        buildConfigField("String", "BUNDLED_SERVICE_VERSION", "\"$bundledServiceVersion\"")
        buildConfigField("String", "SITE_REVISION", "\"$mirrorRevision\"")
        targetSdk = 37
        versionCode = (providers.gradleProperty("migaVersionCode").orNull?.toInt() ?: 47).also {
            require(it > 33) { "The merged Android client must upgrade versionCode 33." }
        }
        versionName = requestedVersion
        buildConfigField("boolean", "UPDATE_LOCAL_SOURCE",
            (providers.gradleProperty("migaUpdateLocalSource").orNull == "true").toString())
        // MIGA-1 (D4/D5): the installer seed of the update source. The trusted packaging
        // system overrides it with -PmigaUpdateSourceOrigin; the shared build keeps the
        // official origin so a first check goes to the official v2 manifest.
        buildConfigField("String", "UPDATE_SOURCE_ORIGIN", "\"${updateSourceOrigin.get()}\"")

        buildConfigField("boolean", "FULL_PORTAL", fullPortal.toString())

        testInstrumentationRunner = when {
            // Compose UI smoke tests use the standard AndroidJUnitRunner; the custom
            // instrumentation runners stay the default for the native/device checks.
            providers.gradleProperty("composeUiTest").orNull == "true" -> "androidx.test.runner.AndroidJUnitRunner"
            endToEnd -> "org.miga.android.EndToEndInstrumentation"
            providers.gradleProperty("routingScaleTest").orNull == "true" -> "org.miga.android.RoutingScaleInstrumentation"
            else -> "org.miga.android.NativeLoadInstrumentation"
        }
    }
    sourceSets.getByName("androidTest").kotlin.directories.add(layout.buildDirectory.dir("generated/directTests").get().asFile.absolutePath)
    sourceSets.getByName("main").assets.directories.add(layout.buildDirectory.dir("generated/lifecycleAssets").get().asFile.absolutePath)
    serverAssets.orNull?.let {
        sourceSets.getByName("main").assets.directories.add(it.absolutePath)
    }
    sourceSets.getByName("main").jniLibs.directories.apply {
        clear()
        add(protocolJniDir.asFile.absolutePath)
    }
    packaging.jniLibs {
        useLegacyPackaging = true
        keepDebugSymbols += "**/libmigaawg*.so"
    }
    buildFeatures { compose = true; buildConfig = true }
    val releaseSigningConfig = if (releaseSigningEnabled) {
        signingConfigs.create("release") {
            storeFile = file(requireNotNull(releaseStorePath))
            storePassword = requireNotNull(releaseStorePassword)
            keyAlias = requireNotNull(releaseKeyAlias)
            keyPassword = requireNotNull(releaseKeyPassword)
        }
    } else null
    buildTypes {
        getByName("debug") {
            buildConfigField("String", "UPDATE_CHANNEL", "\"qa\"")
            if (!requestedVersion.endsWith("-qa")) versionNameSuffix = "-qa"
            if (endToEnd) applicationIdSuffix = ".e2e"
        }
        getByName("release") {
            buildConfigField("String", "UPDATE_CHANNEL", if (qaRelease) "\"qa\"" else "\"stable\"")
            val localQaSigning = providers.gradleProperty("migaLocalQaSigning").orNull == "true"
            check(!localQaSigning || qaRelease && requestedVersion.endsWith("-qa") && !releaseSigningEnabled) {
                "Local Android test signing requires an explicit QA build without release credentials."
            }
            signingConfig = if (localQaSigning) signingConfigs.getByName("debug") else releaseSigningConfig
            if (qaRelease && !requestedVersion.endsWith("-qa")) versionNameSuffix = "-qa"
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    implementation("com.github.mwiede:jsch:2.28.0")
    implementation("com.google.code.gson:gson:2.13.2")
    implementation(project(":core"))
    implementation(platform("androidx.compose:compose-bom:2026.02.01"))
    implementation("androidx.activity:activity-compose:1.8.2")
    implementation("androidx.activity:activity-ktx:1.8.2")
    implementation("androidx.core:core-ktx:1.16.0")
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.9.4")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.9.4")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.9.0")
    implementation("androidx.datastore:datastore-preferences:1.2.1")
    implementation("com.journeyapps:zxing-android-embedded:4.3.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.bouncycastle:bcpkix-jdk18on:1.80.2")
    androidTestImplementation("junit:junit:4.13.2")
    // MIGA-32 Compose UI smoke (pending sheet, discard, liveRegion, Activity recreation).
    androidTestImplementation(platform("androidx.compose:compose-bom:2026.02.01"))
    androidTestImplementation("androidx.compose.ui:ui-test-junit4")
    androidTestImplementation("androidx.test:core:1.6.1")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
    androidTestImplementation("androidx.test:rules:1.6.1")
    debugImplementation("androidx.compose.ui:ui-test-manifest")
    testImplementation("org.json:json:20260814")
}

val protocolNativeInputs = rootProject.fileTree("..") {
    include("miga_android/app/src/main/cpp/ProtocolV3Jni.cpp")
    include("miga_android/build-v2.py", "miga_android/app/src/main/cpp/ProtocolV2Jni.cpp")
    include("miga_client/src/ProtocolV2Session.cpp", "miga_client/include/ProtocolV2Session.h")
    include("miga_client/src/ProtocolV3Session.cpp", "miga_client/include/ProtocolV3Session.h")
    include("Shared/MirrorDatagram.h", "Shared/MirrorPath.h", "Shared/MirrorTcp.h", "Shared/ProtocolV2.*", "Shared/ProtocolV3.*", "Shared/ProtocolV2Packets.*", "Shared/ControlPortSignature.h", "Shared/InternetChecksum.*", "Shared/nlohmann/**/*.hpp")
    include("dependencies/manifest.json", "dependencies/libsodium-*.tar.gz", "dependencies/noise-c-*.tar.gz")
}
val protocolAbis = listOf("arm64-v8a", "armeabi-v7a", "x86", "x86_64")
val repositoryDir = rootProject.projectDir.parentFile

fun nativeDigest(file: File): String {
    val digest = MessageDigest.getInstance("SHA-256")
    file.inputStream().use { stream ->
        val buffer = ByteArray(64 * 1024)
        while (true) {
            val count = stream.read(buffer)
            if (count < 0) break
            digest.update(buffer, 0, count)
        }
    }
    return digest.digest().joinToString("") { "%02x".format(it) }
}

// The helper is an executable PIE shipped through nativeLibraryDir for each ABI.
val prepareAwgLibraries = tasks.register("prepareAwgLibraries") {
    val ndk = providers.gradleProperty("migaNdk").orElse(providers.environmentVariable("ANDROID_NDK_HOME"))
        .orElse(providers.environmentVariable("ANDROID_NDK_ROOT"))
    val script = repositoryDir.resolve("tools/build-awg-client.py")
    val arches = mapOf("arm64-v8a" to "arm64", "armeabi-v7a" to "arm", "x86" to "386", "x86_64" to "amd64")
    val output = protocolJniDir.asFile
    inputs.file(script)
    inputs.file(repositoryDir.resolve("Shared/AwgPacket.go.in"))
    outputs.files(arches.keys.flatMap { abi -> listOf("20", "31").map { output.resolve("$abi/libmigaawg$it.so") } })
    doLast {
        arches.forEach { (abi, arch) ->
            val directory = output.resolve(abi)
            val helpers = listOf("20", "31").map { directory.resolve("libmigaawg$it.so") }
            run {
                val path = checkNotNull(ndk.orNull) { "Set ANDROID_NDK_HOME or -PmigaNdk to build AmneziaWG" }
                val result = ProcessBuilder("python", script.absolutePath, "--platform", "android",
                    "--arch", arch, "--ndk", path, "--out", directory.absolutePath).inheritIO().start().waitFor()
                check(result == 0 && helpers.all { it.isFile && it.length() > 0L }) { "Cannot build AmneziaWG for $abi" }
            }
        }
    }
}
val verifyProtocolV2Libraries = tasks.register("verifyProtocolV2Libraries") {
    inputs.files(protocolNativeInputs)
    inputs.files(protocolAbis.flatMap { abi ->
        listOf(protocolJniDir.file("$abi/libmiga-v2.so"), protocolJniDir.file("$abi/libmiga-v2.sha256"), protocolJniDir.file("$abi/libhev-socks5-tunnel.so"))
    })
    doLast {
        val expected = protocolNativeInputs.files.associate {
            it.relativeTo(repositoryDir).invariantSeparatorsPath to nativeDigest(it)
        }
        protocolAbis.forEach { abi ->
            val directory = protocolJniDir.dir(abi)
            val binary = directory.file("libmiga-v2.so").asFile
            val stamp = directory.file("libmiga-v2.sha256").asFile
            check(directory.file("libhev-socks5-tunnel.so").asFile.isFile) { "Run build-hev.ps1 to build the HEV library for $abi." }
            val instruction = "Run build-v2.py with the installed NDK before packaging."
            check(binary.isFile && stamp.isFile) { "Missing v2 library or build stamp for $abi. $instruction" }
            val recorded = stamp.readLines().associate { line -> line.substringAfter(' ') to line.substringBefore(' ') }
            check(recorded == expected + (binary.name to nativeDigest(binary))) {
                "Stale v2 library for $abi. $instruction"
            }
        }
    }
}
tasks.named("preBuild") { dependsOn(verifyProtocolV2Libraries, prepareAwgLibraries, prepareLifecycle) }

abstract class GenerateServerAssets : Exec() {
    @get:OutputDirectory
    abstract val assetsDirectory: DirectoryProperty
}

if (!serverAssets.isPresent) {
    val serverBinary = repositoryDir.resolve("Build/miga_server/bin/x64/Release/miga_server")
        .takeIf { it.isFile } ?: repositoryDir.resolve("Build/miga_server-linux")
    val bundleBuilder = repositoryDir.resolve("miga_server/build-vpn-install-bundle.py")
    val bundleInputs = rootProject.fileTree("..") {
        include("MIGA Agent/Administration/control-ports.py", "MIGA Agent/Administration/server-lifecycle.py")
        include("miga_server/ServerVersion.inc", "miga_server/install-v2.sh", "miga_server/install.sh")
        include("miga_server/prepare-dependencies.sh", "miga_server/update-v2.py")
        include("miga_server/install-access.sh", "miga_server/miga-access.service", "miga_server/miga-awg-net.sh")
        include("miga_server/build-awg.py", "Build/awg-linux/miga-awg20*", "Build/awg-linux/miga-awg31*")
        include("miga_server/vpn-update.py", "miga_server/site-transfer.py")
        include("miga_server/ADMIN_GRANT_PROTOCOL.md", "miga_server/admin_*.py", "miga_server/install-admin.sh")
        include("miga_server/miga-mirror.py", "miga_server/miga-site.*", "miga_server/miga_site_page.py")
        include("miga_server/miga_*.py", "miga_rules/src/**", "miga_rules/public/**")
        include("tools/update-manifest/python/miga_manifest_verify.py")
        include("LICENSE.txt", "MigaInstaller.Wix/OpenSSL-LICENSE.txt")
        include("dependencies/manifest.json", "dependencies/libsodium-*.tar.gz", "dependencies/noise-c-*.tar.gz")
    }
    val generateServerAssets = tasks.register<GenerateServerAssets>("generateServerAssets") {
        inputs.files(serverBinary, bundleBuilder, bundleInputs, repositoryDir.resolve("miga_server/verify_bundle.py"))
        doFirst {
            check(serverBinary.isFile) {
                "Missing Linux server ELF at $serverBinary. Build the Linux server in Release configuration first."
            }
            commandLine(
                "python", "-B", bundleBuilder.absolutePath,
                "--server", serverBinary.absolutePath,
                "--server-sha256", nativeDigest(serverBinary),
                "--assets-dir", assetsDirectory.get().asFile.absolutePath,
            )
        }
    }
    androidComponents.onVariants { variant ->
        if (variant.buildType == "debug" || (variant.buildType == "release" && qaRelease)) {
            variant.sources.assets?.addGeneratedSourceDirectory(generateServerAssets, GenerateServerAssets::assetsDirectory)
        }
    }
}

val verifyServerReleaseAssets = tasks.register<Exec>("verifyServerReleaseAssets") {
    val verifier = repositoryDir.resolve("miga_server/verify_bundle.py")
    inputs.files(verifier, repositoryDir.resolve("miga_server/ServerVersion.inc"))
    inputs.files(serverAssets.map { root -> listOf(root.resolve("vpn-server/server-bundle.dat"), root.resolve("vpn-server/SHA256SUMS")) }
        .orElse(emptyList()))
    doFirst {
        val directory = checkNotNull(serverAssets.orNull) { "Pass -PmigaServerAssets with the reviewed Linux VPN installation archive." }
        val bundle = directory.resolve("vpn-server/server-bundle.dat")
        val checksum = directory.resolve("vpn-server/SHA256SUMS")
        check(bundle.isFile && checksum.isFile) { "Missing Linux VPN installation archive or checksum." }
        val expected = checksum.readLines().singleOrNull()?.substringBefore("  ")
        check(expected != null && Regex("[0-9a-f]{64}").matches(expected) && nativeDigest(bundle) == expected) {
            "Linux VPN installation archive checksum mismatch."
        }
        commandLine("python", "-B", verifier.absolutePath, bundle.absolutePath, checksum.absolutePath, "--require-access")
    }
}
tasks.matching {
    (it.name == "preReleaseBuild" && (!qaRelease || serverAssets.isPresent)) ||
        (it.name == "preDebugBuild" && serverAssets.isPresent)
}.configureEach { dependsOn(verifyServerReleaseAssets) }

val prepareDirectDeviceTests = tasks.register<Sync>("prepareDirectDeviceTests") {
    from("../core/src/test/kotlin") { include("**/LocalDirectSocks*Test.kt") }
    from("src/test/kotlin") { include("**/InvitationFixture.kt") }
    into(layout.buildDirectory.dir("generated/directTests"))
}
tasks.matching { it.name == "preDebugAndroidTestBuild" }.configureEach { dependsOn(prepareDirectDeviceTests) }
