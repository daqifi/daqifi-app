# daqifi-app

DAQiFi is the app for [DAQiFi Nyquist](https://daqifi.com/) data-acquisition hardware.
Connect a Nyquist over USB or WiFi, choose its channels, watch the signals live, record
them, and export the recordings to CSV. One app runs on **Windows, macOS, Linux, Android
and iOS** (on iPhone and iPad, over WiFi only).

![Live Graph with three analog inputs as moving sine waves, and the value of each channel at the right](store/windows/windows-01-live-graph.png)

*Live Graph on Windows. A Nyquist 1 streams its built-in test signal on three analog inputs at
100 Hz.*

> **To measure, this app needs a DAQiFi Nyquist.** Without one, choose **Try the demo**: a simulated
> board shows live signals that you can record and export.

## Status

The current desktop release is
[v4.0.2](https://github.com/daqifi/daqifi-app/releases/latest) (Windows MSIs for x64 and Arm64,
macOS apps for Apple silicon and Intel, and a Linux AppImage).

Get DAQiFi 4.0.2 from:

- **iPhone and iPad:** [App Store](https://apps.apple.com/us/app/daqifi/id6841559442)
- **Android:** [Google Play](https://play.google.com/store/apps/details?id=com.daqifi.app)
- **Windows:** [Microsoft Store](https://apps.microsoft.com/detail/XPDL19FRBJTCHB), or the MSI
  from the [release](https://github.com/daqifi/daqifi-app/releases/latest)
- **macOS:** `brew install --cask daqifi/tap/daqifi`, or the zip from the release (see
  "Installing on macOS")
- **Linux:** the AppImage from the release (see "Installing on Linux")

Maturity differs sharply by platform, so it is worth being specific:

- **Windows / Android** — the most exercised. Discovery, connection, channel
  configuration, live plotting, and CSV recording have been run against real Nyquist
  hardware.
- **macOS** — serial over USB is verified against a real Nyquist board
  (`/dev/cu.usbmodem*`): discovery, connection, streaming, SD card import and the
  PIC32 firmware update. The WiFi module (WINC) firmware update is Windows-only.
  When another program holds the port, the app refuses the connect and names that
  program; close it and connect again. Known limit: a device scan can still miss a
  board whose port another program holds (#885, waits on Core).
- **iOS** — on the App Store since 2026-12-11 (4.0.2). Validated on a real iPhone on
  2026-12-05 with TestFlight build 4.0.2. A scan found two Nyquist boards in about 3 s
  after the user allowed the Local Network prompt.
  The app connected, then streamed and recorded 16 channels at 100 Hz. One case is not
  tested yet: a user who dismisses or denies the Local Network prompt (#104).

## First steps

On a computer:

1. Install the app (see the sections below) and start it.
2. Turn on the Nyquist and connect it to the computer with a USB cable that carries data.
   Some cables only charge. On Linux, you may first need access to the USB port: see
   [Installing on Linux](#installing-on-linux).
3. On **Live Graph**, click **CONNECT A DEVICE**. On the **USB** tab, click your Nyquist, then
   click **Connect**.
4. Click **START WITH AI0**. The app draws analog input 0 live. This is a preview and records
   nothing. To use other inputs, click **CHOOSE CHANNELS** instead, turn them on, then go back
   to **Live Graph** and click **START**.
5. To record, turn on the **REC** switch at the top right. Turn it off to end the recording.
6. Open **Logged Data**. Your recording is in the list. Click its **Open in spreadsheet** icon
   to see the samples in Excel, or its **Export session** icon to save it as a file.

On a phone or tablet:

1. Connect the phone to the same WiFi network as the Nyquist. A Nyquist with no WiFi settings
   makes its own network, with a name that starts with `DAQiFi-`: connect the phone to that one.
2. On **Live Graph**, tap **Scan for devices**. On an iPhone or iPad, allow the Local Network
   prompt.
3. Tap **Connect** next to your Nyquist, then tap **Start streaming**.

An Android device can also connect with a USB-C OTG cable.

## Installing on Windows

Each release carries `DAQiFi-<version>-win-x64.msi`. Run it and choose whether to install
for everyone on the PC (the default, needs administrator rights) or only for you. After
that, the app updates itself. Releases from the first one after #875 also carry
`DAQiFi-<version>-win-arm64.msi` for Windows on ARM PCs; the x64 MSI also runs there, but
under emulation, so it starts more slowly. Each copy updates only to its own CPU's build.

For a silent install, `msiexec /i DAQiFi-<version>-win-x64.msi /qn ALLUSERS=1` installs for
the whole PC, and the same command without `ALLUSERS=1` installs for the current user only.

A WinGet package (`DAQiFi.DAQiFi`) is not yet in the WinGet repository. The submission for
4.0.1 ([microsoft/winget-pkgs#496171](https://github.com/microsoft/winget-pkgs/pull/496171))
passed validation and waits for a moderator review. See
[installer/winget](installer/winget/README.md).

### Firewall rule for device discovery (for IT administrators)

WiFi discovery sends a UDP broadcast and receives the replies on local UDP port 30303. Windows
Defender Firewall must let inbound UDP to port 30303 reach the app. A USB connection does not
need this rule.

The installer does not add a firewall rule. The app adds one only when it runs as administrator
(`Configuration/FirewallManager.cs`). A normal start does not add it. When a normal start opens
the WiFi scan for the first time, Windows can ask the user to allow the app. A user without
administrator rights cannot allow it, and then Windows can add its own Block rules for the app.

The rule that the app adds is:

| Property | Value |
| --- | --- |
| Name | `DAQiFi` |
| Direction and action | Inbound, Allow |
| Protocol and local port | UDP, 30303 |
| Profiles | Domain, Private and Public |
| Program | The `Daqifi.Avalonia.Desktop.exe` of that copy (see below) |

The program path depends on the install scope:

| Install | Program path |
| --- | --- |
| For the whole PC (`ALLUSERS=1`) | `C:\Program Files\Daqifi.App\current\Daqifi.Avalonia.Desktop.exe` |
| For one user | `%LOCALAPPDATA%\Daqifi.App\current\Daqifi.Avalonia.Desktop.exe` of that user, normally `C:\Users\<user>\AppData\Local\...` |

The win-arm64 MSI uses the same paths. #353 tracks a check that an in-app update keeps the path.

A per-user install has a different path for each user, so each user needs a rule with the full
path. On managed PCs, install for the whole PC and add one rule. To add the rule before the
first start, run this in an elevated PowerShell:

```powershell
New-NetFirewallRule -DisplayName "DAQiFi" -Direction Inbound -Action Allow -Protocol UDP `
  -LocalPort 30303 -Profile Any `
  -Program "C:\Program Files\Daqifi.App\current\Daqifi.Avalonia.Desktop.exe"
```

Use the same display name and program path. An elevated start then finds this rule and does not
add a second one. If a Group Policy does not let local rules apply, add the same rule in that
Group Policy.

If a user already opened the WiFi scan and did not allow the app, Windows can have added Block
rules for the same program. A Block rule has priority over an Allow rule, so discovery stays
empty after you add the rule above. To find these Block rules, run this in an elevated
PowerShell (use the program path of that copy):

```powershell
Get-NetFirewallApplicationFilter -Program "C:\Program Files\Daqifi.App\current\Daqifi.Avalonia.Desktop.exe" |
  Get-NetFirewallRule | Where-Object Action -eq Block |
  Format-Table Name, DisplayName, Profile, Direction, Enabled
```

Disable or remove each Block rule that applies to inbound UDP on the active network profile
(`Disable-NetFirewallRule -Name <Name>`). Then start a new WiFi scan.

## Installing on macOS

The app needs macOS 14 (Sonoma) or later, on Apple silicon or Intel. With
[Homebrew](https://brew.sh), use our tap ([daqifi/homebrew-tap](https://github.com/daqifi/homebrew-tap)):

```bash
brew install --cask daqifi/tap/daqifi
```

Without Homebrew, download `DAQiFi-<version>-osx-arm64.zip` (Apple silicon) or
`DAQiFi-<version>-osx-x64.zip` (Intel) from the release, unzip it and move `DAQiFi.app` to
Applications. The app is signed with the DAQiFi, LLC Developer ID and notarized by Apple, so it
opens with no Gatekeeper warning.

After that, the app updates itself, the same as on Windows and Linux. The cask says
`auto_updates true`, so `brew upgrade` does not replace a copy that is already installed. The tap
moves to each new stable release within a day, so a new `brew install` gets that release. An
update from one released macOS version to the next is not yet proven (#350).

Your data is in `~/Library/Application Support/DAQiFi`. `brew uninstall --cask daqifi` removes
the app and keeps your data. `brew uninstall --zap --cask daqifi` also moves that folder, with
your recordings and settings, to the Trash. Back up your recordings before you use `--zap`. If you
used `--zap` by mistake, do not empty the Trash: drag the `DAQiFi` folder from the Trash back to
`~/Library/Application Support`.

## Installing on Linux

Releases built by the release workflow carry `DAQiFi-<version>-linux-x64.AppImage`.
(`v3.3.0-beta.1` was built by hand before that workflow existed, and has no Linux file.)
An AppImage is one file that runs on most x86-64 distributions. You do not install it,
but the first run needs one manual step that the Windows installer does not:

```bash
chmod +x DAQiFi-*-linux-x64.AppImage
./DAQiFi-*-linux-x64.AppImage
```

The AppImage mounts itself with FUSE, which almost every desktop distribution has. It
does not need the older `libfuse2`. If it stops with a FUSE error, install your
distribution's `fuse3` package, or start it with `--appimage-extract-and-run`.

After that, the app updates itself. When a new version exists it tells you, and when you
click Install it replaces the AppImage file where it is and starts the new version. If
the file is in a folder you cannot write to, such as `/opt`, the update asks for an
administrator password through `pkexec`. This update path is new. Each build is
tested by updating an older copy in a folder its user owns, but an update in a folder
such as `/opt` and an update on a real Linux desktop are not yet proven (#352).

Linux lets only the members of one group open a USB serial port. On most distributions
the group is `dialout`. On Arch it is `uucp`. A new user is not a member, so the app
cannot open the device. The USB tab in 4.0.2 then says that another program has the port
open. Later releases say that Linux does not let you open the port (#1240). To get access, run this command once, then log out of all sessions or restart
the computer:

```bash
sudo usermod -aG dialout $USER   # on Arch: sudo usermod -aG uucp $USER
```

If you do not want to change your groups, a udev rule can give the user at the desktop
access to the device instead. Put these lines in `/etc/udev/rules.d/70-daqifi.rules`, run
`sudo udevadm control --reload && sudo udevadm trigger`, then plug the device in again.
No new login is necessary:

```text
# DAQiFi Nyquist (USB serial) and its PIC32 bootloader (USB HID).
SUBSYSTEM=="tty", ATTRS{idVendor}=="04d8", ATTRS{idProduct}=="f794", TAG+="uaccess", ENV{ID_MM_DEVICE_IGNORE}="1"
SUBSYSTEM=="hidraw", ATTRS{idVendor}=="04d8", ATTRS{idProduct}=="003c", TAG+="uaccess"
```

Your data is not stored beside the AppImage. It is in `~/.local/share/DAQiFi` (or
`$XDG_DATA_HOME/DAQiFi`), so you can move or rename the file and the app still finds
your settings and recordings.

There is no `.deb` or `.rpm`. The in-app updater (Velopack) can update only an AppImage,
and a distribution package is updated by the package manager instead, which would be a
second release process with updates the app does not control.

## Where this fits

- **[daqifi-desktop](https://github.com/daqifi/daqifi-desktop)** — the original WPF,
  Windows-only application. This app started as a port of it and replaced it, so much of the
  code still has its `Daqifi.Desktop.*` namespaces.
- **[daqifi-core](https://github.com/daqifi/daqifi-core)** — device discovery,
  transport, protobuf, and firmware-update logic all come from this NuGet package.
  The pinned version lives in one place, `Daqifi.Avalonia/Daqifi.Avalonia.csproj`; it is
  deliberately not repeated here, because a version restated in prose is a version that
  goes stale on the next bump. That logic is *referenced, not ported*; bugs in device
  communication usually belong there rather than here.

## Projects

The app is built on [Avalonia UI](https://avaloniaui.net/) from one codebase: a shared library
and one head for each platform group.

| Project | Target framework | Notes |
| --- | --- | --- |
| `Daqifi.Avalonia` | `net10.0` | Shared library — views, view models, device logic |
| `Daqifi.Avalonia.Desktop` | `net10.0` | Windows, Linux, macOS |
| `Daqifi.Avalonia.Android` | `net10.0-android36.0` | minSdk 29 |
| `Daqifi.Avalonia.iOS` | `net10.0-ios` | |

## Building

Requires the **.NET 10 SDK**, pinned in `global.json` to `10.0.303` with
`rollForward: disable` — the exact version matters, because the mobile heads are
sensitive to workload versions.

```bash
dotnet build Daqifi.Avalonia.Desktop/Daqifi.Avalonia.Desktop.csproj
dotnet run   --project Daqifi.Avalonia.Desktop
```

Android and iOS need their respective workloads (`dotnet workload install android ios`),
and iOS needs macOS with Xcode. See [docs/RUNBOOK-macos-ios.md](docs/RUNBOOK-macos-ios.md)
for the macOS and iOS specifics, including what device deployment requires.

Building the Android head additionally needs an Android SDK, which the workload does not
supply. [docs/RUNBOOK-android.md](docs/RUNBOOK-android.md) covers that, plus installing
the app on a phone and driving it over `adb`. When the hardware rather than the app is
the suspect, [docs/nyquist-bench-notes.md](docs/nyquist-bench-notes.md) is the faster
place to start.

Every project commits a `packages.lock.json`, and CI restores in **locked mode** — a
lock file that has drifted from its project's dependencies fails the build rather than
being silently regenerated. If you change a `PackageReference`, refresh the lock file in
the same commit.

## Releasing

Pushing a `v*` tag builds, signs and attaches a draft release;
[docs/RUNBOOK-release.md](docs/RUNBOOK-release.md) is the order to do the rest in, including the
one-time state that lives outside the repository and the refusals that are deliberate.

## Repository layout

- `Daqifi.Avalonia/` — the shared application: views (`.axaml`), view models, and the
  device layer that wraps Daqifi.Core
- `Daqifi.Avalonia.Desktop/`, `.Android/`, `.iOS/` — the platform heads
- `third_party/oxyplot-avalonia/` — a vendored build of OxyPlot's Avalonia bindings
  (MIT; see `third_party/oxyplot-avalonia/LICENSE` and `VENDORED.md` for why it is
  vendored rather than referenced)
- `docs/` — runbooks and design notes. [docs/signal-lab-guide.md](docs/signal-lab-guide.md) is the user guide of the signal lab (Beta). [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) is the map of
  the code: what runs where, on which thread, and where to start a change
- `tools/` — build and release tooling, including the harness that takes a picture of every
  screen and finds changed pixels (`tools/parity-audit/`)
- `.github/` — CI workflows and the guard scripts they run. The policy directories
  (`dependency-updates/`, `merge-queue/`) each carry a README
  explaining what they enforce and why

## Privacy

The privacy policy is at
[daqifi.com/privacy-policy](https://daqifi.com/privacy-policy/). Its "DAQiFi Applications"
section comes from [store/privacy-policy-apps-section.md](store/privacy-policy-apps-section.md).
If you change what the app sends, change that text, this section and the store answers together.

Your recordings stay on your computer, phone or tablet. There are no accounts, no ads and
no tracking. The app sends error reports (via Sentry) so defects can be found and fixed.
Each report carries a random ID for the installation and, if a Nyquist is connected, its
serial number. The app does not add a name, email address or IP address, but a report
includes the app's recent diagnostic messages, which can contain rejected readings and the
names a user gave profiles or export files. Because of the ID, the App Store lists these
reports as data linked to you. Crash reporting can be compiled out with `-p:SentryDsn=`.
The installed Windows, macOS and Linux apps also check GitHub for updates (see "Installing on
Linux" above), and the desktop app checks GitHub for Nyquist firmware while a device is
connected.

## Contributing

Issues and pull requests are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md). CI builds
every head on every pull request, so expect the build to tell you quickly if a change
breaks a platform you did not test.

## License

[MIT](LICENSE) — the same license as
[daqifi-desktop](https://github.com/daqifi/daqifi-desktop) and
[daqifi-core](https://github.com/daqifi/daqifi-core).

## Support

Questions about the hardware or the app: [daqifi.com/contact](https://daqifi.com/contact)
