#!/bin/sh
# Builds a Sable file as an Android app, installs it and runs it — the
# prototype of docs/05 §5.2.13's APK, until the compiler makes one itself:
#
#     tools/android/apk.sh <file.sb> [out-dir]
#
# The file exports the entry, '@export("sable_app_main") fn main() -> I32'.
# It is built as a static library for aarch64-linux-android, linked with
# tools/android/native_activity.c into lib<name>.so for
# android.app.NativeActivity (an app with no Java of its own), packaged by
# the SDK's build-tools (aapt2, zipalign, apksigner with a debug key made
# here) and, with a device or emulator adb lists, installed and started;
# what it prints is in logcat under the tag "sable".
#
# Needs ANDROID_HOME (or ~/Library/Android/sdk) with build-tools, a
# platform and the NDK, and keytool (a JDK) for the debug key.
set -eu

source=$1
root=$(cd "$(dirname "$0")/../.." && pwd)
name=$(basename "$source" .sb | tr -c 'a-z0-9\n' '_')
out=${2:-$(mktemp -d)}
sdk=${ANDROID_HOME:-$HOME/Library/Android/sdk}
ndk=${ANDROID_NDK_HOME:-$(ls -d "$sdk"/ndk/* | sort -V | tail -1)}
tools=$(ls -d "$sdk"/build-tools/* | sort -V | tail -1)
platform=$(ls -d "$sdk"/platforms/android-* | sort -V | tail -1)
host=$(uname -s | tr 'A-Z' 'a-z')-x86_64
clang=$ndk/toolchains/llvm/prebuilt/$host/bin/clang
sable=${SABLE:-$root/src/Sable.Driver/bin/Debug/net11.0/sable}
api=${SABLE_ANDROID_API:-28}

mkdir -p "$out/stage/lib/arm64-v8a"
"$sable" build "$source" --emit staticlib --target "aarch64-linux-android$api" -o "$out/lib${name}_sable.a"
"$clang" --target="aarch64-linux-android$api" -shared -fPIC -o "$out/stage/lib/arm64-v8a/lib$name.so" \
    "$root/tools/android/native_activity.c" \
    -Wl,--whole-archive "$out/lib${name}_sable.a" -Wl,--no-whole-archive -landroid -llog -lm -ldl

cat > "$out/AndroidManifest.xml" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="dev.sable.$name" android:versionCode="1" android:versionName="1.0">
    <uses-sdk android:minSdkVersion="$api" android:targetSdkVersion="${platform##*android-}" />
    <application android:label="$name" android:hasCode="false" android:extractNativeLibs="true">
        <activity android:name="android.app.NativeActivity" android:exported="true">
            <meta-data android:name="android.app.lib_name" android:value="$name" />
            <intent-filter>
                <action android:name="android.intent.action.MAIN" />
                <category android:name="android.intent.category.LAUNCHER" />
            </intent-filter>
        </activity>
    </application>
</manifest>
EOF

"$tools/aapt2" link -o "$out/unaligned.apk" --manifest "$out/AndroidManifest.xml" -I "$platform/android.jar"
(cd "$out/stage" && zip -q -r ../unaligned.apk lib)
"$tools/zipalign" -f -P 16 4 "$out/unaligned.apk" "$out/aligned.apk"
if [ ! -f "$out/debug.keystore" ]; then
    # A debug key, made for this build: what 'apksigner' signs a test app with.
    keytool -genkeypair -keystore "$out/debug.keystore" -storepass android -keypass android -alias debug \
        -keyalg RSA -keysize 2048 -validity 365 -dname "CN=Sable Debug" -noprompt >/dev/null 2>&1
fi
"$tools/apksigner" sign --ks "$out/debug.keystore" --ks-pass pass:android --key-pass pass:android \
    --out "$out/$name.apk" "$out/aligned.apk" 2>/dev/null
echo "$out/$name.apk"

adb=$sdk/platform-tools/adb
if "$adb" get-state >/dev/null 2>&1; then
    # One signed with another key is the app's last build's, from elsewhere: replaced.
    "$adb" install -r "$out/$name.apk" >/dev/null 2>&1 \
        || { "$adb" uninstall "dev.sable.$name" >/dev/null; "$adb" install "$out/$name.apk" >/dev/null; }
    "$adb" logcat -c
    "$adb" shell am start -W -n "dev.sable.$name/android.app.NativeActivity" >/dev/null
    # The app finishes as its main returns: wait for its last line.
    for _ in 1 2 3 4 5 6 7 8 9 10; do
        if "$adb" logcat -d -s sable:I | grep -q "exit status"; then
            break
        fi
        sleep 1
    done
    "$adb" logcat -d -s sable:I | sed -n 's/^.* sable *: //p'
fi
