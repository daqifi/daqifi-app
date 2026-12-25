# Runbook — macOS and iOS heads for daqifi-avalonia

**For:** Tyler (Mac required)
**Repo:** `daqifi/daqifi-avalonia`
**Engine:** `daqifi/portomatic`

You are adding the last two of five target platforms. Windows, Linux and Android
are done and shipping.

---

## Read this first: what is and is not already done

**macOS builds and runs today.** Verified on 2026-08-01 on an Apple-silicon Mac
with .NET SDK 10.0.203 — **a historical record, from before `global.json` pinned
the SDK.** Do not install 10.0.203 to reproduce it: with `rollForward: disable`
that now fails with *"A compatible .NET SDK was not found"* before any build
runs. Use the pinned SDK from §0; the result below still holds.

```
dotnet build Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj \
  -c Release -r osx-arm64 --self-contained false
→ 0 Error(s), 296 Warning(s), 23s
→ bin/Release/net10.0/osx-arm64/Daqifi.Avalonia.Desktop: Mach-O 64-bit executable arm64
```

The app launches, the window renders, and `DAQifiAppLog.log` reports
`Plot render tick active (first tick fired)`.

**That bare Mach-O is still what `build` produces, on purpose — use `publish`
for something a Mac user can launch.** Building is not packaging, and a loose
executable has no name, no icon, no bundle id and, more to the point, no
`Info.plist` to hold `NSLocalNetworkUsageDescription` (#108). Publishing an
`osx-*` RID now assembles a real bundle:

```
dotnet publish Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj \
  -c Release -r osx-arm64 --self-contained false
→ Daqifi.Avalonia.Desktop/bin/Release/net10.0/osx-arm64/DAQiFi.app
```

A local publish is **unsigned** — Gatekeeper quarantines it if it arrives by
download, and the first launch then needs right-click → Open. The release
pipeline signs and notarizes it (#350): the `macos` job in
`.github/workflows/release.yml` publishes `osx-arm64` and `osx-x64`, and
`vpk pack` signs each bundle with the Developer ID Application certificate
(hardened runtime, `Daqifi.Avalonia.Desktop/macOS/DAQiFi.entitlements`),
notarizes it with `notarytool` and staples the ticket. The certificate and the
notarization key are secrets of the `release` environment; see
`docs/RUNBOOK-release.md`. `osx-x64` is built only there.

To try the same signing on this Mac without a release, give `vpk pack` the
published `DAQiFi.app` as `--packDir`, plus `--signAppIdentity "<name or SHA-1>"`
and `--signEntitlements`, and leave out `--notaryProfile`. Apple notarizes only
a Developer ID signature: on 2026-12-07 a build signed with the Apple
Distribution identity was refused, with "The binary is not signed with a valid
Developer ID certificate" as the only issue. That build, with these
entitlements and no `disable-library-validation`, started, opened its database
and rendered (the plot's first render tick fired) on Apple silicon, natively and
as `osx-x64` under Rosetta.

**macOS needs no new project.** `Daqifi.Avalonia.Desktop` already declares
`osx-x64;osx-arm64` in its `RuntimeIdentifiers` — written during the
shared-project split (`4489f28`) — and that declaration now has a build behind
it — by hand, and now in CI as well. The `macos` job in
`.github/workflows/build.yml` builds the Desktop head for `osx-arm64` and asserts
the result is an arm64 Mach-O whose macOS native libraries are all present and all
carry an arm64 slice (#88). It runs on every pull request and on pushes to `main`
— which is this workflow's trigger, so a feature branch is covered from the moment
it has a PR and not before. `osx-x64` is built only by the release workflow.

So the remaining macOS work is not "will it compile" — it is:

- **Runtime behaviour under QA** (1.2). Compiling is not rendering; the
  PlotView and icon checks are the real gate, and the CI job does not run the
  app, so it cannot stand in for this.
- **Windows-only code paths that degrade rather than crash** (1.3).

Budget: less than the day originally planned for bring-up, more than zero for QA.

**iOS is a genuinely new head**, mirroring `Daqifi.Avalonia.Android`. It needs a
new project, a platform entry point, platform-service registrations, and an
Apple provisioning story. Budget: several days, and the device-connectivity
question below may reshape the scope.

Do macOS first. It de-risks the shared library on Apple platforms before you take
on iOS-specific work, and if the Desktop head has a macOS problem you want to
know that before it is tangled up with a new head.

---

## 0. One-time setup

```bash
git clone https://github.com/daqifi/daqifi-avalonia
git clone https://github.com/daqifi/daqifi-desktop      # upstream, needed as a sibling
git clone https://github.com/daqifi/portomatic

cd portomatic
python3 -m venv .venv && .venv/bin/pip install -e '.[dev,treesitter,visual]'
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

### ⚠ You have to create `.portomatic/project.yaml` — it is not in the clone

**The whole of `.portomatic/` is gitignored**, as of the commit that opened this
repo to the public. It used to be only `project.yaml`, `reports/`, `research/` and
`cache/`, with `map/`, `plans/`, `suites/` and `sync_state.yaml` committed; now
none of it is tracked.

That changes the setup step: a fresh clone has **no** `.portomatic/` at all, and no
`git pull` will produce one. You need both `project.yaml` (per-machine config, never
committed) *and* the map/plans, which now have to be carried across from an existing
clone or restored from a commit before the untracking:

```bash
# restore the map and plans from the commit just before they were untracked
git restore --source="$(git log --diff-filter=D -1 --format=%H -- .portomatic)^" \
            --worktree .portomatic
```

`--worktree` is load-bearing. Plain `git checkout <sha> -- .portomatic` also brings
the files back, but it writes them into the **index** as well, so they show up
staged and the next `git commit -a` re-commits all 23k lines. `git restore
--worktree` touches only the working tree, leaving them untracked and ignored,
which is the intended state.

Create it before running any portomatic command. It holds absolute paths to your
two clones:

```yaml
upstream_root: /Users/<you>/GitHub/daqifi-desktop
downstream_root: /Users/<you>/GitHub/daqifi-avalonia
```

Do not copy the values from the Windows box — they are WSL paths
(`/mnt/c/Users/...`) and mean nothing here. If portomatic ships an init/bootstrap
command or an example file, prefer that over hand-writing; otherwise run
`doctor` (below) and let its complaints tell you which keys are missing.

There is also an `android` target carrying an `AndroidSdkDirectory`. Either point
it at your own SDK or drop the target from your local file — you are not building
Android on this machine.

**Nothing in this file is ever committed**, so there is no "do not commit the
path edits" hazard — git already ignores it. That also means it is invisible to
review: if a portomatic command behaves oddly, this file is the first thing to
check and the last thing anyone else can see.

> The same applies to the `dotnet.targets` edit below — `dotnet.targets` lives
> in `.portomatic/project.yaml`, so it is a **local** edit on your machine only
> and no one else will ever see it. Adding the iOS head to
> `Daqifi.Avalonia.slnx` (§2.2) *is* a committed change.

### The two target blocks you need

Append these to `dotnet.targets` now — this is the one place they are written
out, and §2.2's "add the head to `dotnet.targets`" refers back here rather than
asking for a second edit. Add the `osx-arm64` block today; the `ios` block only
matters once you start PART 2, but adding both now costs nothing and arms
`doctor` to tell you what iOS will need.

Both were validated against portomatic's own
loader (`portomatic.config.load_project`) rather than written from memory — the
schema is `extra="forbid"`, so a mistyped key fails loudly instead of being
silently ignored:

```yaml
  - name: osx-arm64
    rid: osx-arm64
    configuration: Release
    self_contained: true
  - name: ios
    tfm: net10.0-ios
    configuration: Release
    project: Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj
```

Desktop targets take a **`rid`**; mobile heads take a **`tfm`** plus their own
`project`, because a mobile head is a different csproj rather than a different
RID of the same one — compare the existing `android` entry.

Adding the `ios` target is what arms `doctor`'s iOS checks — they are driven off
this matrix, so until the target exists `doctor` has nothing to say about iOS.

**On your Mac, having done §0's workload install, the line you want is:**

```
✓ dotnet workload: ios: installed
```

`doctor` marks status with a glyph — `✓` ok, `⚠` warn, `✗` fail, `·` skipped —
not a word. Grep for the check *name* (`dotnet workload: ios`), never for a
status token.

If you instead get the `⚠` form, then §0's `dotnet workload install ios` did not
take. That is a real finding, not expected noise; run the fix hint `doctor`
prints under it:

```
⚠ dotnet workload: ios: required by the dotnet target matrix but not installed
   → dotnet workload install ios
```

There is a second warning you will **not** see on a Mac, and should not go
hunting for when it fails to appear:

```
⚠ dotnet ios host: iOS targets need a macOS host for full builds; this host can 
only do compile-level checks
```

It fires only *off* Mac — it is what the Windows/WSL box reports, which is where
these two `⚠` blocks were captured, verbatim, by adding the `ios` target to a
throwaway copy of `project.yaml` and running `doctor`. (The mid-sentence break
is Rich's 80-column wrap, reproduced as-is rather than tidied — including the
trailing space after `can`, which is Rich's and is deliberate here, not stray.
`cat -A` on the real output shows `…this host can $`. Please don't strip it;
what is printed here is what you can actually match against.) On darwin it is
suppressed
entirely. The gate is a `sys.platform != "darwin"` check in portomatic's
dotnet-workload check; find it with `grep -n 'darwin' src/portomatic/doctor.py`
rather than by line number, since §0 clones portomatic unpinned and any line
quoted here would drift.

Sanity check:

```bash
cd portomatic
.venv/bin/python -m portomatic doctor --downstream ../daqifi-avalonia
```

Expect some `fail` lines for toolchains you do not have (Android SDK). What
matters is that it finds the project and reports no *critical* failures for the
.NET toolchain.

---

## PART 1 — macOS head

### 1.1 Build it

```bash
cd daqifi-avalonia
dotnet build Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj \
  -c Release -r osx-arm64 --self-contained false
```

**This succeeds as-is.** 0 errors, ~23s, producing an arm64 Mach-O executable.

An earlier draft of this runbook predicted friction from three Windows-shaped
properties on the Desktop head:

```xml
<OutputType>WinExe</OutputType>
<BuiltInComInteropSupport>true</BuiltInComInteropSupport>
<ApplicationManifest>app.manifest</ApplicationManifest>
```

**None of them break the build.** The SDK ignores all three for a non-Windows
RID — `WinExe` only suppresses the console window on Windows, and the manifest
and COM properties are simply not consumed. **Do not preemptively make them
conditional.** There is no bug to fix here, and the RID-conditioned
`ApplicationManifest` that draft proposed would have been a change with no
observable effect.

(If you ever *do* need to condition one, condition on the **target RID**
(`$(RuntimeIdentifier)`), never `$([MSBuild]::IsOSPlatform('Windows'))` — the
latter tests the build host, which is wrong the moment CI cross-compiles a
Windows build from `ubuntu-latest`, as this repo's does.)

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

### 1.3 Windows-only code paths — what is confirmed, and what is not

**Already guarded correctly — do not go hunting these:**

- `SetThreadExecutionState` (a `kernel32` P/Invoke) is called only by
  `KeepAwakeOwner` in `Device/KeepAwake.cs`, and `KeepAwakeOwner.ForThisProcess`
  creates that owner only when `OperatingSystem.IsWindows()` is true. That is a
  runtime check, so it covers macOS properly. This threw a
  `DllNotFoundException` on Android once; the fix generalises.

**Was confirmed on macOS, now fixed (issue #90) — USB hotplug detection:**

- `ConnectionManager`'s constructor used to build a `ManagementEventWatcher`
  (WMI, Windows-only) inside a `try` whose `catch (Exception ex)` only *logged*,
  so first launch on macOS produced this in `DAQiFi/Logs/DAQifiAppLog.log`:

  ```
  LEVEL=ERROR: Failed to initialize ManagementEventWatcher: System.Management
  currently is only supported for Windows desktop applications.
  System.PlatformNotSupportedException
     at System.Management.WqlEventQuery..ctor(String queryOrEventClassName)
  ```

  and USB hotplug-removal detection was dead on macOS with no user-visible
  signal. #90 replaced it with a per-platform watcher (`Services/DeviceWatcher/`),
  and #441 deleted that too: Core's `SerialStreamTransport` polls for its own
  port once a second on every platform and reports two consecutive misses as
  `ConnectionStatus.Lost`, which `ConnectionManager.OnDeviceConnectionLost`
  tears down as "<device> disconnected (connection lost)." The app no longer
  constructs any watcher, so **expect no `PlatformNotSupportedException` at
  startup on any head.** To confirm an unplug, look in
  `DAQiFi/Logs/DAQifiAppLog.log` for "connection lost unexpectedly".

**Fixed in this PR — hardcoded path separators:**

- `DaqifiSettings.cs` and `LoggingManager.cs` built their XML paths as
  `AppDirectory + "\\DAQifi...xml"`. A backslash is a legal *filename* character
  on macOS, so this did not fail — it silently created files literally named
  `DAQiFi\DAQifiConfiguration.xml` and `DAQiFi\DAQifiProfilesConfiguration.xml`
  **next to** the data directory while the database and logs went correctly
  *inside* it. Settings and profiles were therefore split away from the rest of
  the app data. Now `Path.Combine`, which is byte-identical on Windows.
  If you have already run a pre-fix build, delete the two stray backslash-named
  files from `~/Library/Application Support/`; settings regenerate at defaults.

**Verified since this PR — serial over USB:**

- `System.IO.Ports` works on macOS with `/dev/cu.usbmodem*` device paths. A real
  Nyquist board on USB has run discovery, connection, streaming, SD card import and
  the PIC32 firmware update (fw 3.9.1, through the GUI, 2026-11-16). The WiFi module
  (WINC) firmware update stays Windows-only.
- A busy port: when another program holds the port, the app refuses the connect
  and names that program (#889). Close that program, then connect again.
- A device scan does not probe a port that another program holds. The USB tab of
  the connection dialog says that the port is busy (Core 2.1.0, core#1098).

**Unverified — check these yourself:**

- Firewall / privacy prompts. macOS will ask for local-network access on first
  discovery. Grant it — and note in the QA record that dismissing it produces a
  **silent** discovery failure, which is a support burden worth documenting.

Record every real difference as a divergence, not a code tweak, if upstream
behaviour genuinely cannot be reproduced. The standing rule in this project: a
coverage gap becomes a ticket, never a rationale tweak.

---

## PART 2 — iOS head

### 2.1 Decide the connectivity story FIRST

Before writing code, settle this, because it determines whether the head is worth
building as more than a shell:

- **No USB host, and this is already a recorded decision.** Divergence
  **DIV-UI-003** (`.portomatic/map/UI.yaml`, accepted 2026-07-06) states it
  outright: *"System.IO.Ports does not exist on iOS and is unusable as-is on
  Android — mobile is WiFi/TCP + UDP discovery ONLY. Desktop keeps serial."* So
  this is settled, not something to re-litigate. Concretely,
  `MobileUsbConnector.Current` (a settable static in
  `Daqifi.Avalonia/Services/IMobileUsbConnector.cs`) stays `null`, and
  `IsAvailable => Current is not null` makes the UI hide the affordance for free.
  **Leave it unset.**
- **UDP discovery needs an Apple entitlement.** Discovery is UDP on port
  **30303** (`WifiDeviceFinder.DefaultDiscoveryPort` in Daqifi.Core).
  iOS requires the **Local Network** privacy permission
  (`NSLocalNetworkUsageDescription`) and, for true multicast, the
  `com.apple.developer.networking.multicast` entitlement — **which requires
  approval from Apple.** Without it, discovery may work only for subnet-directed
  traffic, or not at all.

Android hit the mirror image of this: broadcast to `255.255.255.255` was dropped
by the OS, and the fix was subnet-directed broadcast plus a `MulticastLock`. Read
`Daqifi.Avalonia/Services/INetworkDiscoveryScope.cs` (the
`NetworkDiscoveryScope.Current` static hook) and
`Daqifi.Avalonia.Android/MulticastDiscoveryScope.cs` before designing the iOS one
— that file is the whole pattern you are mirroring.

**If the multicast entitlement is not obtainable, say so early.** A manual
connect-by-IP path already exists in the mobile shell — the box `ManualIpBox`
in `MobileShellView.axaml`, labelled *"Or connect by IP (data port 9760)"* —
and may be the honest iOS story. (Its `PlaceholderText` is a hardcoded
`192.168.1.234`. That is a static placeholder, not leaked device state; I filed a
bug against it once and was wrong.)

### 2.2 Create the head

The head exists since #101: `Daqifi.Avalonia.iOS/Daqifi.Avalonia.iOS.csproj` is
the truth, and this is only its shape. It mirrors `Daqifi.Avalonia.Android`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0-ios</TargetFramework>
    <SupportedOSPlatformVersion>15.0</SupportedOSPlatformVersion>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <ApplicationId>com.daqifi.app</ApplicationId>
    <ApplicationVersion>1</ApplicationVersion>
    <ApplicationDisplayVersion>$(DaqifiAppVersion)</ApplicationDisplayVersion>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Avalonia.iOS" Version="12.2.1" />
    <PackageReference Include="Avalonia.Fonts.Inter" Version="12.2.1" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="..\Daqifi.Avalonia\Daqifi.Avalonia.csproj"
                      UndefineProperties="RuntimeIdentifier;SelfContained" />
  </ItemGroup>
</Project>
```

> **`UndefineProperties` is load-bearing, not decoration.** The shared app dll is
> platform-neutral. Letting the head's RID flow into its build RID-flavours the
> `obj` tree and breaks Avalonia's XamlIl task with `AVLN9999`. The Android head
> carries the same attribute for the same reason.

**Pin `Avalonia.iOS` to the exact version the other heads use** (`12.2.1` on
2026-12-24). CI enforces this: `.github/scripts/check_avalonia_versions.py` fails
the build if any head resolves a different Avalonia version, because a split
graph is silent at compile time and throws `MissingMethodException` at runtime.

Then add the head to `Daqifi.Avalonia.slnx` (a committed change). Its
`dotnet.targets` entry is the `ios` block from §0 — if you added it there, this
step is already done and needs no second edit.

### 2.3 Entry point and platform services

Android's `MainActivity` / `MainApplication` split is the model:

- `App.axaml.cs` already branches on `ISingleViewApplicationLifetime` (the
  desktop arm is `IClassicDesktopStyleApplicationLifetime`). **That
  branch is shared and platform-neutral — iOS should need no change there.**
  Verify rather than assume, but do not start by rewriting it.
- Register platform hooks before any view loads, as `MainActivity.OnCreate`
  does: `NetworkDiscoveryScope.Current = <your iOS scope>`. Leave
  `MobileUsbConnector.Current` unset (see 2.1).
- Read the comment block in `MainActivity.cs` about Context lifetime — the iOS
  analogue is avoiding a retained view controller.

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

Both of these cost me real time on this repo, and neither produces an error
message that points at the cause.

**1. `--` is illegal inside an XML comment.** Writing something like
`-r/--runtime` in a `Directory.Build.props` or `.csproj` comment makes MSBuild
fail to load *the entire file* with `MSB4024`. The properties it defines then
silently do not apply, so a restore can still print "OK" while locked mode was
never armed. I did this twice. Write `-r / -runtime` or reword.

**2. Verify the artifact, not the exit code.** `cmd >/dev/null 2>&1 && echo OK`
reports OK for a silently degraded run. Check the evaluated value — e.g.
`dotnet msbuild -getProperty:RestoreLockedMode` — or the file that should exist.

And the WSL-specific one, which becomes a **macOS-specific** one for you: when a
check surprises you, re-verify the instrument before diagnosing the code. The
fastest way is an A/B against a known-good baseline (`git worktree` on a
pre-change commit) run *identically*. I once filed a ticket blaming a migration
for breaking a harness; the A/B proved the harness fine and turned up a real
18-screen visual diff instead.

---

## Working conventions in these repos

These are enforced, not stylistic:

1. **Conventional Commits** on every commit, PR and issue title
   (`feat:`, `fix:`, `chore(deps):`).
2. **Never push straight to `main`.** Branch, PR, and let CI run.
3. **CI must be green.** `.github/workflows/build.yml` builds every head, enforces
   NuGet lock files in locked mode, verifies the lock files are unchanged by
   restore, and checks Avalonia version lockstep across heads.
4. **A coverage gap becomes a ticket, not a rationale tweak.** If you cannot
   verify something, say so explicitly and file it.
5. **A gate that has only ever passed is not a gate.** If you add a check, show it
   failing on input it should reject before you trust it. This is
   [portomatic #386 — every gate must ship a demonstrated failing case](https://github.com/daqifi/portomatic/issues/386),
   and it exists because a run of separate checks in this project reported
   success while verifying nothing — including, twice, checks written
   specifically to prevent that.

---

## portomatic commands you will actually use

Every command below was run against this real project on 2026-08-01, and the
notes are what it actually did — not what the `--help` text implies.

```bash
P=".venv/bin/python -m portomatic"          # from the portomatic checkout
D="--downstream ../daqifi-avalonia"

$P doctor $D     # toolchains, grammars, workloads. Exits 1 if any are missing —
                 # expect that, since you will not have the android workload.
$P status $D     # port progress: sync watermark, shards, projection state.
                 # Also exits 1; read the output, not the exit code.
$P check $D      # classify upstream changes since the watermark.
                 # NOT read-only: writes a plan under .portomatic/plans/ and
                 # bumps last_check_at in .portomatic/sync_state.yaml. Check
                 # `git status` afterwards and revert if you were only looking.
```

**`portomatic coverage` does not apply here.** It is Python-only and exits 2 on
this project with *"no Python package found under . or src"*. Ignore it; the C#
equivalent is the symbol pairing in `status`.

### The visual parity gate — needs PR #388 merged first

`portomatic differential visual` is **not on `main` yet**. It lives on
`feat/visual-differential-384` ([PR #388](https://github.com/daqifi/portomatic/pull/388)).
If `differential --help` shows only `lift / specs / gen / compare`, you have a
build without it — wait for the merge or check out the branch.

Once it lands (needs the `visual` extra for Pillow):

```bash
$P differential visual <baseline-dir> <candidate-dir> --determinism
$P differential visual <baseline-dir> <candidate-dir> --threshold 0.001 --diff-out /tmp/diffs
```

**Always run `--determinism` first.** It captures the same side twice and
requires byte-identity. A harness that races its own animations produces
differences indistinguishable from a real regression — on this project that
produced a **65.6%** false positive that looked exactly like a catastrophic
visual break.

`--diff-out` must be a directory separate from both capture sets; the tool now
refuses an overlapping one. That guard originally compared paths case-sensitively
and **your Mac is the platform where that mattered** — APFS is case-insensitive by
default, so `--diff-out CAPS` against a capture dir `caps` slipped through and
overwrote the captures, self-concealingly (the amplified black-vs-white diff is
solid white, so the rerun compared white against white and reported "identical").
Fixed in #388 via `samefile` identity. Mentioned because if you are ever on an
older build, that trap is live and silent.

> **The Avalonia capture leg now runs on your Mac; the WPF leg still cannot.**
> `AvaloniaCapture` used to pin `RuntimeIdentifier=win-x64` — not because it needed
> Windows, but because win-x64 Skia natives were the reliable option from WSL — and
> that pin meant the visual gate had no macOS coverage at all (#89). It is RID-less
> now, so from this directory:
>
> ```bash
> DOTNET=~/.dotnet/dotnet ./run.sh --determinism /tmp/parity   # confirm the host first
> DOTNET=~/.dotnet/dotnet ./run.sh /tmp/parity                 # -> /tmp/parity/avalonia
> ```
>
> **Run `--determinism` before you trust any number it produces** — see the
> 65.6% false positive above. Doing that on macOS on 2026-09-01 found two live
> races in the settle loop (one saved a pane mid-fade with 81% of its pixels
> wrong); both are fixed, and the result is 18 screens byte-identical across
> twelve runs on macOS 26.5 / Apple silicon.
>
> `WpfCapture` genuinely needs Windows (it hosts the sibling WPF app and targets
> `net10.0-windows`), so `run.sh` skips it and the montages here and says so. What
> you get on the Mac is the **Avalonia side only** — a real macOS regression baseline
> (`tools/parity-audit/baselines/macos-arm64.sha256`), *not* a WPF-vs-Avalonia
> comparison. That comparison still requires a Windows host.

---

## Where to ask, and what to read first

- Port issues: `daqifi/daqifi-avalonia`
- Engine issues: `daqifi/portomatic`

Worth reading before you start, for why things are the way they are:

- [daqifi-avalonia #70 — the coordinated Avalonia 11.3 → 12.1 migration meta](https://github.com/daqifi/daqifi-avalonia/issues/70)
  (closed) — everything that moved, and why.
- [daqifi-avalonia #72 — Avalonia 12 visual + device acceptance](https://github.com/daqifi/daqifi-avalonia/issues/72)
  (closed) — the QA checklist actually run on Windows and Android. **This is the
  list you are mirroring on macOS and iOS.**
- [daqifi-avalonia #79 — parity captures are not hermetic](https://github.com/daqifi/daqifi-avalonia/issues/79)
  (closed as invalid) — worth 30 seconds purely as a caution: it was filed on a
  wrong diagnosis. The "leaked device state" was a hardcoded placeholder.

## Confidence, by section

This runbook was drafted from the Windows/Linux side and then partly corrected by
running it on an Apple-silicon Mac (2026-08-01, .NET SDK 10.0.203 — the SDK of
the day, before `global.json` pinned it; §0 has the version to actually install).
Trust it accordingly:

| Section | Status |
|---|---|
| portomatic commands | **Executed** against this project |
| §1.1 macOS build | **Executed** — succeeds; the predicted `ApplicationManifest` friction did not happen |
| §1.1 lock-file churn | **Reproduced** on macOS (one file, two lines) |
| §1.3 WMI degradation | **Reproduced** — exact log line quoted |
| §1.3 path-separator bug | **Found by running it**; fixed in this PR |
| §1.2 QA checklist | **Not run as a whole.** What a real board on USB proved is in §1.3 |
| §1.3 `System.IO.Ports` on macOS | **Executed** with a real Nyquist on USB: discovery, connection, streaming, SD card import and the PIC32 firmware update (§1.3) |
| §2.2–2.3 iOS head | **Built and run** on the simulator (#101). Written from the Android head by analogy, then corrected by building it |
| §2.4 Xcode pin | **Partly executed.** The version derivation was run twice for real — 26.4 under SDK 10.0.203 locally, 26.6 under the pinned 10.0.302 in CI — and CI selects and asserts the Xcode on every run. The mismatch *error* is quoted from #103, not re-reproduced here |
| §2.4 iOS QA / device | **Partly executed.** TestFlight build 4.0.2 ran on a real iPhone on 2026-12-05, and a scan found two Nyquist boards (see the README). No run of the whole QA list is recorded. CI compiles `iossimulator-arm64` only (#105) |

An earlier revision of this document opened by asserting nobody had ever built or
run this on a Mac. That was wrong — the app log already had a run recorded from
2026-07-25. Corrected here, and worth noting as a reminder that this runbook's
weakest claims are the confident ones about untested things.

If something here is wrong, saying so is more useful than working around it.
