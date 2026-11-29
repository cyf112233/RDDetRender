
plugins {
    kotlin("jvm") version "2.4.21"
    id("org.jetbrains.kotlin.plugin.compose") version "2.4.21"
    id("org.jetbrains.compose") version "1.12.2"
    // Nucleus extends the Compose Desktop plugin; it generates the GraalVM reachability
    // metadata (reflection / resources / JNI) instead of the hand-written JSON we used before.
    id("dev.nucleusframework") version "2.5.18"
}

group = "studio.detrender"
version = "1.2.0"

base {
    archivesName.set("detrender-studio")
}

kotlin {
    jvmToolchain(21)
}

dependencies {
    implementation(compose.desktop.currentOs)
    implementation("top.yukonga.miuix.kmp:miuix-ui-desktop:0.9.4")
    implementation("top.yukonga.miuix.kmp:miuix-preference-desktop:0.9.4")
    implementation("top.yukonga.miuix.kmp:miuix-icons-desktop:0.9.4")

    // GraalVM runtime baseline: AWT/Skiko native-image substitutions, the java.home /
    // java.library.path bootstrap (GraalVmInitializer) and the bundled resource patterns.
    implementation("dev.nucleusframework:nucleus.graalvm-runtime:2.5.18")
}

nucleus.application {
    mainClass = "studio.MainKt"

    nativeDistributions {
        packageName = "RDDetRenderStudio"
        packageVersion = "1.2.0"
    }

    graalvm {
        isEnabled = true
        imageName = "RDDetRenderStudio"
        // The panel opens a window: keep the GUI metadata and the companion native libs.
        headless = false
        buildArgs.addAll(
            // The console talks to the mod over http://127.0.0.1:51789. native-image keeps only
            // the URL handlers that are named here.
            "--enable-url-protocols=http,https",
            // GUI subsystem plus the CRT entry point: double-clicking the exe must not open a
            // black console window, and closing that window must not kill the app.
            "-H:NativeLinkerOption=/SUBSYSTEM:WINDOWS",
            "-H:NativeLinkerOption=/ENTRY:mainCRTStartup",
            "-H:+ReportExceptionStackTraces",
        )
    }
}

/**
 * jpackage needs one directory holding the application jar plus every runtime dependency.
 * The Compose plugin's own packaging task insists on downloading WiX even for a plain app
 * image, so the distribution is assembled here and handed to jpackage by build-panel-jvm.ps1.
 */
val appLibs by tasks.registering(Sync::class) {
    group = "distribution"
    description = "Stages the application jar and its dependencies for jpackage"
    dependsOn(tasks.named("jar"))
    from(tasks.named("jar"))
    from(configurations.runtimeClasspath)
    into(layout.buildDirectory.dir("jpackage/libs"))
}
