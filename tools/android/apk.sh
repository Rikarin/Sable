#!/bin/sh
# Builds a Sable file as an Android app, installs it and runs it — the
# prototype of docs/05 §5.2.13's APK, until the compiler makes one itself:
#
#     tools/android/apk.sh <file.sb> [out-dir]
#
# The file exports the entry, '@export("sable_app_main") fn main() -> I32'
# (tools/android/hello.sb is one). It is built as a static library for the
# device's ABI — aarch64-linux-android, or x86_64-linux-android on the
# emulator of an x86-64 host; SABLE_ANDROID_ABI (arm64-v8a or x86_64) names
# it, with no device to ask — linked with
# tools/android/native_activity.c into lib<name>.so for
# android.app.NativeActivity (an app with no Java of its own), packaged by
# the SDK's build-tools (aapt2, zipalign, apksigner with a debug key made
# here) and, with a device or emulator adb lists, installed and started;
# what it prints is in logcat under the tag "sable", and shown here; the
# script's status is then the app's, which is there under "sable.exit". The
# app is dev.sable.<name>, the file's name in small letters, with "app_"
# before one that starts with no letter.
#
# Needs ANDROID_HOME (or ~/Library/Android/sdk) with build-tools, a
# platform and the NDK, and keytool (a JDK) for the debug key.
set -eu

source=$1
root=$(cd "$(dirname "$0")/../.." && pwd)
name=$(basename "$source" .sb | tr 'A-Z' 'a-z' | tr -c 'a-z0-9\n' '_')
case $name in
    [a-z]*) ;;
    *) name=app_$name ;;
esac
out=${2:-$(mktemp -d)}
sdk=${ANDROID_HOME:-$HOME/Library/Android/sdk}
ndk=${ANDROID_NDK_HOME:-$(ls -d "$sdk"/ndk/* | sort -V | tail -1)}
tools=$(ls -d "$sdk"/build-tools/* | sort -V | tail -1)
host=$(uname -s | tr 'A-Z' 'a-z')-x86_64
clang=$ndk/toolchains/llvm/prebuilt/$host/bin/clang
. "$root/tools/sable-executable.sh"
sable=$(sable_executable Debug --missing-ok)
api=${SABLE_ANDROID_API:-28}
adb=$sdk/platform-tools/adb
abi=${SABLE_ANDROID_ABI:-$("$adb" shell getprop ro.product.cpu.abi 2>/dev/null | tr -d '\r' || true)}
case $abi in
    x86_64) arch=x86_64 ;;
    *) abi=arm64-v8a arch=aarch64 ;;
esac
# The platform the app is built against: the device's own API level's, else
# the newest release's (an app built against a preview runs on that preview alone).
level=$("$adb" shell getprop ro.build.version.sdk 2>/dev/null | tr -d '\r' || true)
if [ -n "$level" ] && [ -d "$sdk/platforms/android-$level" ]; then
    platform=$sdk/platforms/android-$level
else
    platform=$(ls -d "$sdk"/platforms/android-* | grep -E '/android-[0-9]+(\.[0-9]+)?$' | sort -V | tail -1)
fi

mkdir -p "$out/stage/lib/$abi"
"$sable" build "$source" --emit staticlib --target "$arch-linux-android$api" -o "$out/lib${name}_sable.a"
"$clang" --target="$arch-linux-android$api" -shared -fPIC -o "$out/stage/lib/$abi/lib$name.so" \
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
    --out "$out/$name.apk" "$out/aligned.apk"
echo "$out/$name.apk"

if "$adb" get-state >/dev/null 2>&1; then
    # One signed with another key is the app's last build's, from elsewhere: replaced.
    if ! "$adb" install -r "$out/$name.apk" > "$out/install.log" 2>&1; then
        "$adb" uninstall "dev.sable.$name" >/dev/null 2>&1 || true
        "$adb" install "$out/$name.apk" > "$out/install.log" 2>&1 || { cat "$out/install.log" >&2; exit 1; }
    fi
    "$adb" logcat -c
    "$adb" shell am start -W -n "dev.sable.$name/android.app.NativeActivity" >/dev/null
    # The app says its status as its main returns, after all it printed.
    status=
    for _ in $(seq 60); do
        status=$("$adb" logcat -d -s sable.exit:I | sed -n 's/^.* sable\.exit *: *\(-\{0,1\}[0-9][0-9]*\).*$/\1/p' | tail -1)
        [ -z "$status" ] || break
        sleep 1
    done
    "$adb" logcat -d -s sable:I | sed -n 's/^.* sable *: //p'
    if [ -z "$status" ]; then
        echo "apk.sh: dev.sable.$name did not finish" >&2
        exit 1
    fi
    exit "$((status & 255))"
fi
