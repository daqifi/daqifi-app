# Start-up profile of the Android app

`Daqifi.Avalonia.Android/startup.aotprofile` names the methods that a cold start and the first
visit to each tab use. A Release build compiles these methods ahead of time (AOT). The SDK's own
profile names no method of Avalonia or of this app, so without this file the phone compiles about
9,000 methods before the first screen (#844).

| Galaxy A16, Release, median of 11 or 12 cold starts | without | with |
|---|---|---|
| `am start -W` TotalTime | 2857 ms | 1376 ms |
| Methods that the phone compiles before the first screen | 8,769 | 620 |
| Database ready | 5417 ms | 2542 ms |
| Download for a 64-bit ARM phone | 32.0 MB | 36.7 MB |

An old profile is safe. The build skips a method that is gone, and the phone compiles a new method
when it needs it. The start only becomes slower with time. Record the profile again after a large
change of the first screen, or after a new Avalonia or .NET version.

## Record the profile again

You need a phone with `adb`. The recording build has the application id of the real app. If the real
app is on the phone, change `ApplicationId`, and `Authority` in `Share/AndroidFileSharer.cs`, before
you build. Do not commit that change.

```bash
# 1. Build the app that logs each method the phone must compile.
rm -rf Daqifi.Avalonia.Android/obj/Release
dotnet build Daqifi.Avalonia.Android/Daqifi.Avalonia.Android.csproj -c Release \
  -p:AndroidSdkDirectory="$ANDROID_HOME" -p:AndroidPackageFormat=apk -p:RecordStartupProfile=true
adb install -r Daqifi.Avalonia.Android/bin/Release/net10.0-android36.0/com.daqifi.app-Signed.apk

# 2. Record. Start the app from its icon, wait 15 s, open each tab once, then stop with Ctrl+C.
adb logcat -c && adb logcat -v raw > /tmp/startup-log.txt

# 3. Make the profile from the log and the assemblies of the same build.
dotnet run tools/android-startup-profile/make-aot-profile.cs -- /tmp/startup-log.txt \
  Daqifi.Avalonia.Android/obj/Release/net10.0-android36.0/android-arm64/linked \
  Daqifi.Avalonia.Android/startup.aotprofile
```

The last step prints the number of methods, about 24,000. Then delete `obj/Release` again, build
without `RecordStartupProfile`, and compare `adb shell am start -W` with the table. Look at the
`DAQIFI-STARTUP` lines too (`adb logcat -s DOTNET`): `AppLogger: start` must come after
`first frame`.
