
plugins {
    kotlin("jvm") version "2.4.21"
    id("org.jetbrains.kotlin.plugin.compose") version "2.4.21"
    id("org.jetbrains.compose") version "1.12.2"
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
}

compose.desktop {
    application {
        mainClass = "studio.MainKt"
    }
}

/**
 * jpackage needs one directory holding the application jar plus every runtime dependency.
 * The Compose plugin's own packaging task insists on downloading WiX even for a plain app
 * image, so the distribution is assembled here and handed to jpackage by build_panel.ps1.
 */
val appLibs by tasks.registering(Sync::class) {
    group = "distribution"
    description = "Stages the application jar and its dependencies for jpackage"
    dependsOn(tasks.named("jar"))
    from(tasks.named("jar"))
    from(configurations.runtimeClasspath)
    into(layout.buildDirectory.dir("jpackage/libs"))
}
