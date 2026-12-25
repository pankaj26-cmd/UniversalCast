# Keep UniversalCast wire protocol & CameraX/ZXing classes intact in release builds
-keep class org.universalcast.app.** { *; }
-keep class com.google.zxing.** { *; }
-dontwarn okhttp3.**
-dontwarn okio.**
-dontwarn javax.annotation.**
