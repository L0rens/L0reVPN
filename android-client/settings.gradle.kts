// Google's Maven Central mirror goes first: GitHub runners often get HTTP 429 from repo.maven.apache.org.
val centralMirror = "https://maven-central.storage-download.googleapis.com/maven2/"
pluginManagement {
    repositories {
        google()
        maven("https://maven-central.storage-download.googleapis.com/maven2/")
        mavenCentral()
        gradlePluginPortal()
    }
}
dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories { google(); maven(centralMirror); mavenCentral() }
}
rootProject.name = "L0reVPN"
include(":app")
