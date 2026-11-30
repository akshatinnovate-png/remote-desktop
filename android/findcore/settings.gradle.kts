// Plain Kotlin (JVM) module with the find-my-phone protocol. Built on its own for
// fast tests on any machine, and included by the Android app (../settings.gradle.kts).
rootProject.name = "findcore"

dependencyResolutionManagement {
    repositories {
        mavenCentral()
    }
}
