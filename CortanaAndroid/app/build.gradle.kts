plugins {
    id("com.android.application") version "9.5.1"
    id("org.jetbrains.kotlin.plugin.compose") version "2.4.21"
}

abstract class CortanaIconResources : DefaultTask() {
    @get:InputFile abstract val portrait: RegularFileProperty
    @get:InputFile abstract val roundPortrait: RegularFileProperty
    @get:OutputDirectory abstract val resources: DirectoryProperty

    @TaskAction
    fun copyIcons() {
        val drawables = resources.dir("drawable-nodpi").get().asFile
        portrait.get().asFile.copyTo(drawables.resolve("cortana_portrait.png"), overwrite = true)
        roundPortrait.get().asFile.copyTo(drawables.resolve("cortana_round.png"), overwrite = true)
    }
}

val cortanaIcons = tasks.register<CortanaIconResources>("cortanaIconResources") {
    portrait.set(layout.projectDirectory.file("../../CortanaLib/Storage/cortana.png"))
    roundPortrait.set(layout.projectDirectory.file("../../CortanaLib/Storage/cortana_round.png"))
    resources.set(layout.buildDirectory.dir("generated/cortanaIcons"))
}

androidComponents.onVariants { variant ->
    variant.sources.res?.addGeneratedSourceDirectory(cortanaIcons, CortanaIconResources::resources)
}

android {
    namespace = "net.cortana.companion"
    compileSdk = 37

    defaultConfig {
        applicationId = "net.cortana.companion"
        minSdk = 26
        targetSdk = 36
        versionCode = 1
        versionName = "0.1.0"
    }

    sourceSets.named("main") {
        res.srcDir("../../CortanaLib/Storage/Icons/android")
    }

    buildFeatures {
        compose = true
    }
}

dependencies {
    implementation(platform("androidx.compose:compose-bom:2026.08.00"))
    implementation("androidx.browser:browser:1.10.0")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.activity:activity-compose:1.13.0")
    implementation("androidx.lifecycle:lifecycle-viewmodel-ktx:2.11.0")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.11.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20250517")
}
