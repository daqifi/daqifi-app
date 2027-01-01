# Runbook: the app on macOS and iOS

How to build, sign and check the two Apple versions of the app. You need a Mac.

- **macOS** is the desktop head, `Daqifi.Avalonia.Desktop`, built for `osx-arm64` or `osx-x64`. The
  `macos` job of `build.yml` builds it on every pull request. The `macos` job of `release.yml` signs,
  notarizes and packs both versions (#350). The certificate and the notarization key are secrets of the
  `release` environment: [RUNBOOK-release.md](RUNBOOK-release.md).
- **iOS** is a head of its own, `Daqifi.Avalonia.iOS`. CI compiles it for the simulator only (#105).

---

## 0. One-time setup

```bash
git clone https://github.com/daqifi/daqifi-avalonia
```

Install the .NET SDK **version pinned in `global.json`** — currently `10.0.303`, with
`rollForward: disable`, so nothing else will do. That is not fussiness: the SDK's
bundled runtime version decides `Microsoft.NET.ILLink.Tasks`, an *implicit* package
reference on the trimming heads which the lock files record. A different SDK therefore
fails locked-mode restore with `NU1004` before it fails anything you would recognise as
a real problem. A floating SDK is what took CI down in #107.

Check with `dotnet --version`; if it disagrees with `global.json`, install that exact
version rather than editing the pin.

Then, **for the iOS head only**:

```bash
dotnet workload install ios
```

> **This command can fail and still exit 0.** If your dotnet sits under a
> root-owned prefix — the Homebrew cask uses `/usr/local/share/dotnet`, but the
> prefix varies by install method — it prints `Inadequate permissions. Run the
> command with elevated privileges.` and then **returns success**. It needs
> `sudo`, and it needs an absolute path, because root's `PATH` will not
> necessarily contain your dotnet. Find yours — the answer must be an absolute
> path, i.e. it starts with `/`:
>
> ```bash
> command -v dotnet
> ```
>
> If instead you get an alias or function body — which is what `command -v`
> prints when `dotnet` is shell-defined rather than a binary — ask the
> filesystem, which cannot see shell definitions because it is a separate
> process:
>
> ```bash
> /usr/bin/which dotnet
> ```
>
> Then elevate that exact path:
>
> ```bash
> sudo /the/path/it/printed workload install ios
> ```
>
> Two steps on purpose. Do **not** collapse them into
> `sudo "$(command -v dotnet)" …`. To be precise about why, since the mechanism
> is easy to get backwards: `sudo` does **not** do the lookup. The substitution
> runs first, in *your* shell and as *you*, and `sudo` then elevates whatever
> string it produced. That is exactly the problem — the one thing being run as
> root is the one thing you never see. Splitting the steps puts it on screen.
>
> Either way, verify the artifact rather than the exit code: `dotnet workload
> list` must actually list `ios`. This is the same trap as the one at the bottom
> of this document, caught in the wild. The `ios` CI job makes the same
> assertion, in its own step, for the same reason.

macOS needs no workload — the Desktop head is plain `net10.0` published to an
`osx-arm64` RID, not `net10.0-maccatalyst`. Don't install `maccatalyst` unless
you deliberately decide to add a Catalyst head, which is not in scope here.

---

## PART 1 — macOS head

### 1.1 Build it

```bash
cd daqifi-avalonia
dotnet build Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj \
  -c Release -r osx-arm64 --self-contained false
```

The result is a bare executable: no icon, and no `Info.plist` to hold `NSLocalNetworkUsageDescription`
(#108). For an app that a Mac user can start, publish it:

```bash
dotnet publish Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj \
  -c Release -r osx-arm64 --self-contained false
# → Daqifi.Avalonia.Desktop/bin/Release/net10.0/osx-arm64/DAQiFi.app
```

A local publish is **unsigned**. If it arrives by download, Gatekeeper stops it, and the first start needs
right-click → Open. To try the signing of a release on your Mac, give `vpk pack` the published `DAQiFi.app`
as `--packDir`, plus `--signAppIdentity "<name or SHA-1>"` and `--signEntitlements`
(`Daqifi.Avalonia.Desktop/macOS/DAQiFi.entitlements`), and leave out `--notaryProfile`. Apple notarizes only
a Developer ID signature. It refused one made with the Apple Distribution identity (2026-12-07). That
build still started and drew the plot, also without the entitlement `disable-library-validation`.

`WinExe`, `BuiltInComInteropSupport` and `ApplicationManifest` in the project file do nothing on macOS. Do
not make them conditional. If you ever need such a condition, test `$(RuntimeIdentifier)`, not
`IsOSPlatform('Windows')`: that one tests the computer that builds, and CI builds Windows on Linux.

> **Trap: lock-file churn.** A build with an explicit `-r` rewrites
> `packages.lock.json` files to reflect that RID. Committing the result can break
> CI with `NU1004: the project's runtime identifiers have changed`, and in a diff
> it looks like harmless churn. On Windows this has rewritten 1004 lines across
> three lock files.
>
> On macOS the osx-arm64 build is milder — one file, two lines, *adding* a RID
> section rather than dropping others:
>
> ```diff
>    third_party/oxyplot-avalonia/OxyPlot.Avalonia/packages.lock.json
> -    }
> +    },
> +    "net10.0/osx-arm64": {}
> ```
>
> Still do not commit it. After any `-r` build run `git status`; if a
> `packages.lock.json` is modified, **revert it — do not stage it.**
> `dotnet restore` without `-r` (or with `--force-evaluate`) restores the full
> set. CI guards this (`.github/workflows/build.yml`, "Lock files must be
> unchanged by restore"), so it cannot land silently — but it will waste a cycle.

### 1.2 Run and QA it

No run of this whole list is recorded yet. §1.3 has what a real board on USB
already proved on macOS. The list mirrors the desktop list that was run on
Windows in
[#72 — Avalonia 12 visual + device acceptance](https://github.com/daqifi/daqifi-avalonia/issues/72),
because those are the paths the Avalonia 12 migration actually touched:

- [ ] app launches; nav rail renders and all five panes open —
      **Live Graph, Logged Data, Channels, Devices, Profiles**
- [ ] icons render throughout (Optris icon pack — a font/glyph provider is a
      classic per-platform failure)
- [ ] WiFi discovery finds a bench Nyquist; connect works
- [ ] enable 16 channels → stream → **PlotView actually draws series pixels**
- [ ] minimap pan/zoom
- [ ] session PNG export opens and is non-blank
- [ ] DeviceLogs copy-to-clipboard (macOS clipboard is a distinct implementation)
- [ ] window maximize/restore round-trip
- [ ] file dialogs (`IStorageProvider`) open natively

**The PlotView check is not a formality.** If the OxyPlot theme `StyleInclude`
fails to apply, `PlotView.OnApplyTemplate` silently no-ops and the plot renders
**nothing, with no exception**. Confirm you see actual plotted lines.

### 1.3 What differs from Windows

- USB works through `System.IO.Ports` with `/dev/cu.usbmodem*`. A real board has run discovery, connection,
  streaming, SD card import and the PIC32 firmware update. The update of the WiFi module is for Windows only.
- When another program holds the port, the app refuses to connect and names that program (#889). A scan does
  not touch such a port, and says that it is busy.
- An unplugged board shows in `DAQiFi/Logs/DAQifiAppLog.log` as "connection lost unexpectedly".
- macOS asks for access to the local network on the first search. If the user refuses, the search finds
  nothing and says nothing. A connect then fails with "No route to host", and the message names the setting
  (`LocalNetworkAccess`). The same message shows for an address that no device has.

---

## PART 2 — iOS head

### 2.1 Connections

iOS has WiFi only. It gives no USB host to a device without MFi certification, so the head registers no
`MobileUsbConnector` and the button stays hidden. Discovery is UDP on port 30303. It needs the local network
permission (`NSLocalNetworkUsageDescription`) and the `com.apple.developer.networking.multicast` entitlement,
which Apple has granted (#104).

### 2.2 The project file

`Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj` mirrors the Android head. Two things in it must stay:

- **`UndefineProperties="RuntimeIdentifier;SelfContained"`** on the reference to the shared library. That
  library is the same for all platforms. If the RID of the head reaches its build, Avalonia's XamlIl task
  fails with `AVLN9999`.
- **The version of `Avalonia.iOS`**, which must be the one of the other heads. A mixed set compiles and then
  throws `MissingMethodException` at run time, so `.github/scripts/check_avalonia_versions.py` fails CI.

### 2.3 Start

`AppDelegate.cs` registers the platform services. That must happen before the first view loads.

### 2.4 Build, deploy, QA

```bash
dotnet restore Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj
dotnet build Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj \
  -c Release -r iossimulator-arm64 --no-restore
```

Two commands, not one, and both flags are load-bearing.

**`-r iossimulator-arm64`** — a Release build with no RID resolves the **device**
RID and then wants a signing identity. The simulator does not.

**`--no-restore`, with the RID-less restore ahead of it** — because `-r` springs
the lock-file trap from §1.1, and it springs it from **`build`**, not only from
`restore`. `dotnet build` restores implicitly unless told not to, so

```bash
dotnet build Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj \
  -c Release -r iossimulator-arm64          # ← rewrites the lock file
```

prunes this head's `packages.lock.json` to `iossimulator-arm64` alone, dropping
`ios-arm64`, exactly as an explicit `dotnet restore -r` would — and the csproj
declares both RIDs at its `RuntimeIdentifiers` line precisely so that loss is
detectable. Restoring without `-r` first and then building against those assets
is what CI does, for this reason. If you do run a bare `-r` build anyway, check
`git status` afterwards and **revert** the lock file rather than staging it.

#### The Xcode version pin — decided (#103)

.NET for iOS checks the host Xcode for **exact `major.minor` equality**, not a
floor (`_ValidateXcodeVersion` in `Xamarin.Shared.Sdk.targets`). A *newer* Xcode
fails identically to an older one, so upgrading Xcode does not fix the error —
it causes it. Recorded in #103, from an SDK 10.0.203 machine on Xcode 26.6 (so
the numbers are that day's, not what you will see under the current pin):

```
error : This version of .NET for iOS (26.4.10259) requires Xcode 26.4.
The current version of Xcode is 26.6. Either install Xcode 26.4, or use a
different version of .NET for iOS.
```

**In CI: pin Xcode, and leave the check armed.** The `ios` job asks the SDK which
Xcode it wants and `xcode-select`s that one out of the runner image, which ships
every minor of its Xcode major (26.0.1 … 26.6 today). It does **not** pass
`-p:ValidateXcodeVersion=false`; switching a real compatibility gate off inside
the one job whose purpose is to be a gate is not a trade worth making.

**Locally: match the Xcode if you can, and flag it deliberately if you cannot.**

```bash
# what the SDK you have pinned actually wants — evaluation only, no restore needed
dotnet msbuild Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj \
  -getProperty:_RecommendedXcodeVersion

# if you have that Xcode, point the toolchain at it
sudo xcode-select -s /Applications/Xcode_<version>.app/Contents/Developer
```

If you only have a mismatched Xcode — the ordinary case on a machine that also
does other iOS work — `-p:ValidateXcodeVersion=false` is the escape hatch. #103
records it working: the head built and ran correctly on Xcode 26.6 against the
26.4 workload of the day. Use it on the command line, knowingly. It is
deliberately **not** in the csproj and deliberately not in CI, because there it
would be silent, and the next mismatch is the one you want to hear about.

**Do not hardcode the version anywhere, and do not infer it.** It moves with
`global.json`, and nothing else on screen is a reliable proxy for it. Measured:

| SDK | iOS workload manifest | Xcode it actually wants |
|---|---|---|
| 10.0.203 | `26.4.10259` | 26.4 |
| 10.0.302 | `26.5.10315` | 26.6 |
| 10.0.303 (pinned) | `26.5.10315` | **26.6** |

The manifest number is an *iOS* version, and the lock file's `net10.0-ios26.5`
framework is that same iOS version — neither is the Xcode version, and under the
current pin they differ from it. #103 quotes 26.4 throughout because that is what
the SDK of the day wanted; it is no longer the answer. Ask the SDK.

Device deployment needs an Apple Developer account and a provisioning profile.
The simulator is fine for UI work but **cannot validate discovery** — the network
behaviour is the whole risk, so a real device on the same LAN as a bench Nyquist
is required before calling it done.

#### Building the App Store IPA (first done 2026-11-30)

With the "Apple Distribution: DAQiFi, LLC" identity in the login keychain and
the "DAQiFi App Store" profile installed. Delete **both** output folders for the
device RID first (see the stamp trap below):

    rm -rf Daqifi.Avalonia.iOS/bin/Release/net10.0-ios/ios-arm64 \
           Daqifi.Avalonia.iOS/obj/Release/net10.0-ios/ios-arm64
    ~/.dotnet/dotnet restore Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj
    ~/.dotnet/dotnet publish Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj \
      -c Release -r ios-arm64 --no-restore \
      -p:CodesignKey=<SHA-1 of the Apple Distribution certificate> \
      "-p:CodesignProvision=DAQiFi App Store"

The IPA is `Daqifi.Avalonia.iOS/bin/Release/net10.0-ios/ios-arm64/publish/Daqifi.Avalonia.iOS.ipa`
(about 22 MB). Four traps, each one failed build or upload:

- **Pass the certificate's SHA-1, not its name.** MSBuild splits `-p:` values at
  commas, so `CodesignKey="Apple Distribution: DAQiFi, LLC (…)"` fails with
  `MSB1006: Property is not valid`. Get the hash with
  `security find-identity -v -p codesigning`.
- **Do not pass `-o`.** With `publish -o <dir>` the frameworks (Sentry, SkiaSharp,
  HarfBuzz) are not copied into `.app/Frameworks`, and the build fails in
  `dsymutil`: `cannot parse the debug map for '…/Frameworks/libHarfBuzzSharp…'`.
- **Before the csproj fix, every build was a simulator build.** The SDK sets
  `SdkIsSimulator` when `RuntimeIdentifiers` contains a simulator RID, even with
  `-r ios-arm64`, so `main.arm64.o` was compiled for the simulator and the link
  failed (`building for 'iOS-simulator', but linking in dylib … built for 'iOS'`).
  The csproj now narrows the list when the RID is `ios-arm64`; see the comment
  there.

- **A stale `obj` folder leaves two frameworks unsigned.** The SDK writes a stamp
  per framework under `obj/Release/net10.0-ios/ios-arm64/codesign/` and skips a
  framework whose stamp is newer than its files. `libSkiaSharp.framework` and
  `libHarfBuzzSharp.framework` are copied from the NuGet cache with their old
  file dates (months old), so after any earlier device build their stamps always
  look newer, and they stay ad-hoc signed. App Store Connect then refuses the
  upload: ITMS-90034, "not signed using an Apple submission certificate".
  (`SentryObjC.framework` is unpacked fresh on each build, so it is signed.)

Check the result before uploading it, on the unzipped `.app`. Do **both** of
the first two checks: each one finds a failure that the other does not.

- `codesign --verify --deep --strict <app>` succeeds. This checks that the
  sealed contents are intact; a changed resource fails it even when the signer
  looks correct.
- **Every** `Frameworks/*.framework`, and the app, shows
  `Authority=Apple Distribution: DAQiFi, LLC (PBN4Y99PQ2)` in `codesign -dvv`.
  The first check passes ad-hoc signed frameworks, so it does not find the
  stamp trap above.
- `get-task-allow` is false in the entitlements
  (`codesign -d --entitlements :- <app>`).
- In `Info.plist`: `ITSAppUsesNonExemptEncryption` false, and `MinimumOSVersion`
  15.0 or higher. Below 14, App Store Connect refuses the `UILaunchScreen` key
  (ITMS-90475), and from April 2027 it refuses anything below 15.0 (ITMS-90068).
- In `Info.plist`: `CFBundleVersion` (the build number) is higher than every
  build already uploaded for this `CFBundleShortVersionString`. App Store Connect
  refuses a build number that it already has.

**Choose the build number before the build.** `ApplicationVersion` in the
csproj is `CFBundleVersion`, and cleaning the output folders does not change it.
Pass the next unused number, `-p:ApplicationVersion=<N>`, to the publish
command (it keeps the display version, for example 4.0.0), or raise the value in
the csproj in the PR that ships the build. Record each upload here:

| Version | Build | Commit | Uploaded | Notes |
|---|---|---|---|---|
| 4.0.0 | 1 | `626818b4` | 2026-12-01 | First upload accepted. TestFlight, internal group. |
| 4.0.2 | 1 | `c64eff86` + the multicast entitlement (#768) | 2026-12-03 | First build with `com.apple.developer.networking.multicast` (#104). Accepted with one warning, ITMS-90725 (iOS 27 SDK from April 2027). |

To upload, the person who owns the Apple ID runs this in their own terminal. It
uses an app-specific password (account.apple.com → Sign-In and Security →
App-Specific Passwords), not the Apple ID password. An App Store Connect API key
would avoid the password, but only the Account Holder can turn on API access.

    read -s "ASC_APP_PASSWORD?App-specific password: " && export ASC_APP_PASSWORD
    xcrun altool --upload-app -t ios -u <Apple ID> -p @env:ASC_APP_PASSWORD \
      -f Daqifi.Avalonia.iOS/bin/Release/net10.0-ios/ios-arm64/publish/Daqifi.Avalonia.iOS.ipa

From April 2027, App Store Connect also requires the iOS 27 SDK (Xcode 27) for
uploads (ITMS-90725, a warning until then). The build warns
`IL2045` about `AssemblyMetadataAttribute` in `AppLogger.ResolveSentryDsn`; the
attribute (and so the Sentry DSN) is still in the device build's
`Daqifi.Avalonia.dll`, checked with `System.Reflection.Metadata` on 2026-11-30.

QA mirrors the Android list in
[#72](https://github.com/daqifi/daqifi-avalonia/issues/72): boots, WiFi discovery
finds devices, **tap-to-connect works**, stream + plot 16 ch @ 100 Hz renders,
`i:Icon` glyphs render, TextBox placeholder shows.

#### The interpreter is scoped to EF Core, and cannot yet be removed (#102)

The head sets `MtouchInterpreter` to a list of three EF assemblies. It used to set
`UseInterpreter=true`, which the .NET for iOS SDK treats as the exact same
property set to `all` (`Xamarin.Shared.props`: *"Accept 'UseInterpreter' as an
alternative for 'MtouchInterpreter'"*), i.e. **interpret the entire app**.

What that cost, measured after deleting `Daqifi.Avalonia.iOS/bin` and
`Daqifi.Avalonia.iOS/obj` each time and then running the gate's own two commands —
**a RID-less restore first, then the RID on the build with `--no-restore`**,
because a `-r` build that restores springs §1.1's lock-file trap and prunes
`packages.lock.json` to one RID:

```
dotnet restore Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj
dotnet build   Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj \
  -c Release -r iossimulator-arm64 --no-restore
```

Read the first two rows as the two heads people actually build, and the third as
the isolation experiment:

| config | app binary | `.app` | dlls in bundle | trimmed? | warnings |
|---|---|---|---|---|---|
| `UseInterpreter=true` in the csproj (what the head shipped) | 2.0 MB | 53 MB | 34 MB | yes, `SdkOnly` | 1248 |
| the five EF assemblies of that time (three since #1451) | 35.5 MB + 5.6 MB deduped generics | 136 MB | 79 MB | **no**, `None` | 293 |
| `-p:MtouchInterpreter=all` on the command line | 6.7 MB | 103 MB | 79 MB | no, `None` | 293 |

The 6.7 MB binary in row 3 is the tell: under `all` there is essentially **no AOT
code in the app at all** — Avalonia's render loop, OxyPlot and our stream handling
were all running interpreted to keep one library working. Naming assemblies buys
that back for everything unnamed. Rows 2 and 3 differ only in the interpreter
scope, so they are the AOT cost on its own: **28.8 MB more app binary plus the
5.6 MB dedup file, ~33 MB of `.app`** (103 → 136). Rows 1 and 2 are what actually
changed on disk, and that is **+83 MB on the simulator** (53 → 136), because the
switch also turns the trimmer off there. Take the trade knowingly if you ever
change it.

**Read that table with the evaluation-order trap below in hand — it is the reason
rows 1 and 3 are not the same build, even though they are the same value.**

Two side effects of the same SDK property, worth knowing before you read a diff:

- **Trimming is off on the simulator when `MtouchInterpreter` is set *as a project
  property*, and that is a change from what the head used to do.**
  `Xamarin.Shared.Sdk.Trimming.props` sets `_DefaultLinkMode=None` when
  `MtouchInterpreter != ''` — but it is injected through
  `CustomAfterDirectoryBuildTargets`, so it is evaluated **before**
  `Xamarin.Shared.props` translates `UseInterpreter=true` into
  `MtouchInterpreter=all`. So the old head was trimmed (`SdkOnly` → `TrimMode
  partial`) even though it interpreted everything, and today's head is not
  (`None` → `TrimMode copy` → `SuppressTrimAnalysisWarnings=true`). Verify with
  `dotnet msbuild Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj -getProperty:_LinkMode
  -p:Configuration=Release -p:RuntimeIdentifier=iossimulator-arm64`, and note that a
  `-p:MtouchInterpreter=...` on the command line is a *global* property that IS
  visible to that file — which is why row 3 above trims like row 2, not like row 1.
  Two consequences:
  - The `~1,240` `IL2xxx` warnings are simply **suppressed**, not fixed. That is
    the whole of the 1248 → 293 drop in the iOS head's warning count. It is not a
    cleanup, and nothing was cleaned up.
  - The **`iOS head` CI job no longer runs the trimmer**. It used to, and its
    comment in `build.yml` said so as the reason a simulator build stands in for
    the device one; that comment now records the gap instead. Device builds
    (`ios-arm64`) are still `SdkOnly` in both configs, so the shipping
    configuration is trimmed and CI exercises none of that. Put
    `<MtouchLink>SdkOnly</MtouchLink>` in the head to get it back, and expect the
    four-figure warning count to come back with it; do not do it without
    re-running the app, since the SDK's own default is to stop trimming once the
    interpreter is on.
- Dedup of generic instances is enabled for any value **except** the literal
  `all`, which is where `aot-instances.aotdata.arm64` comes from.

**Removing the interpreter entirely is blocked, and it is not a small job.** Three
aot-only walls, each only visible once the previous one is cleared. Measured in
order on the iPhone 17 simulator:

1. **`DbContext` construction.** `DbSetFinder` built a `ClrPropertySetter` for
   every `DbSet` property that has a setter, via `Expression.Compile()`, and the
   interpreted lambda needed a Reflection.Emit thunk →
   `ExecutionEngineException ... while running in aot-only mode`. **Fixed**:
   `LoggingContext`'s DbSets are now get-only (`=> Set<T>()`), which is the branch
   in `FindSetsNonCached` that skips setter creation entirely.
2. **Model building.** `InvalidOperationException: Model building is not supported
   when publishing with NativeAOT. Use a compiled model.` Solvable —
   `dotnet ef dbcontext optimize` was run, wired through `UseModel`, and confirmed
   to create `DAQiFiDatabase.db` with all four migrations applied and no
   interpreter. Two gotchas if you redo it: generate into namespace
   `Daqifi.Desktop.Channel.CompiledModels`, because `Daqifi.Core.Channel` and
   `Daqifi.Desktop.Channel` both contain a `DataSample` and the generator emits
   unqualified names (a namespace nested under `Daqifi.Desktop.Channel` resolves
   them from the enclosing namespace instead); and set the
   `Microsoft.EntityFrameworkCore.Issue31751` runtimeconfig switch, because the
   generated model's static constructor starts a thread and joins it, which
   **deadlocks** under Mono AOT (class init runs at method entry there, so the new
   thread waits on the initializer that is waiting on the thread).
3. **Every query.** `InvalidOperationException: Query wasn't precompiled and
   dynamic code isn't supported with NativeAOT.` This is the blocker. It needs
   EF's experimental query precompilation, and that **fails on this codebase**:

   ```
   Encountered unknown identifier name '_session', which doesn't correspond to a
   lambda parameter or captured variable
       at CSharpToLinqTranslator.VisitIdentifierName
   ```

   EF's C#-to-LINQ translator cannot read queries that close over instance
   fields, and the data layer — `SessionDataRepository`, `LoggingManager`,
   `SdCardSessionImporter`, the exporters — is written that way throughout.
   Clearing it means rewriting those queries against an experimental feature with
   no test project here to catch a regression. Compiled model and switch were
   therefore **reverted**; wall 2 is worthless while wall 3 stands.

**Not verified on hardware.** All of the above is the simulator. The simulator
runs the same aot-only Mono configuration — which is why the failures reproduce
there at all — but it is not a device, and a provisioned device run is still owed.

---

## Two traps in the build files that waste an afternoon

Neither gives an error message that points at the cause.

**1. `--` is illegal inside an XML comment.** Writing something like
`-r/--runtime` in a `Directory.Build.props` or `.csproj` comment makes MSBuild
fail to load *the entire file* with `MSB4024`. The properties it defines then
silently do not apply, so a restore can still print "OK" while locked mode was
never armed. Write `-r / -runtime` or reword.

**2. Verify the artifact, not the exit code.** `cmd >/dev/null 2>&1 && echo OK`
reports OK for a silently degraded run. Check the evaluated value — e.g.
`dotnet msbuild -getProperty:RestoreLockedMode` — or the file that should exist.
