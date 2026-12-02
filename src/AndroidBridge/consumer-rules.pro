# ProGuard rules for consumers of android-bridge
-keep class com.github.earth_restored.mcepcatcher.bridge.** { *; }
-keep class brut.** { *; }
-keep class com.android.apksig.** { *; }
-keep class ro.andob.** { *; }
-keep class javax.imageio.** { *; }
-keep class java.awt.** { *; }

-dontwarn brut.**
-dontwarn com.android.apksig.**
-dontwarn ro.andob.**
-dontwarn javax.imageio.**
-dontwarn java.awt.**
-dontwarn org.apache.**
-dontwarn org.antlr.**
-dontwarn antlr.**
-dontwarn com.google.**
-dontwarn org.librepdf.**
-dontwarn org.stringtemplate.**
