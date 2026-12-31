# Install DAQiFi

The [README](../README.md#install) has the short version. This page has the details for each computer: silent
installs, the firewall rule for IT administrators, USB access on Linux, and where your data is.

- [Windows](#installing-on-windows)
- [macOS](#installing-on-macos)
- [Linux](#installing-on-linux)

All files are on the [releases page](https://github.com/daqifi/daqifi-app/releases/latest).

## Installing on Windows

Each release carries `DAQiFi-<version>-win-x64.msi`. Run it and choose whether to install
for everyone on the PC (the default, needs administrator rights) or only for you. After
that, the app updates itself. For a Windows on ARM PC, choose `DAQiFi-<version>-win-arm64.msi`.
The x64 MSI also runs there, but under emulation, so it starts more slowly. Each copy updates
only to its own CPU's build.

For a silent install, `msiexec /i DAQiFi-<version>-win-x64.msi /qn ALLUSERS=1` installs for
the whole PC, and the same command without `ALLUSERS=1` installs for the current user only.

With [WinGet](https://learn.microsoft.com/windows/package-manager/winget/):

```powershell
winget install DAQiFi.DAQiFi
```

The WinGet package can be older than the newest release. The app then offers the update by itself.

### Firewall rule for device discovery (for IT administrators)

WiFi discovery sends a UDP broadcast and receives the replies on local UDP port 30303. Windows
Defender Firewall must let inbound UDP to port 30303 reach the app. A USB connection does not
need this rule.

The installer does not add a firewall rule. The app adds one only when it runs as administrator
([`FirewallManager.cs`](../Daqifi.Avalonia/Daqifi.Desktop/Configuration/FirewallManager.cs)). A normal start does not add it. When a normal start opens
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

The win-arm64 MSI uses the same paths.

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
moves to each new stable release within a day, so a new `brew install` gets that release.

Your data is in `~/Library/Application Support/DAQiFi`. `brew uninstall --cask daqifi` removes
the app and keeps your data. `brew uninstall --zap --cask daqifi` also moves that folder, with
your recordings and settings, to the Trash. Back up your recordings before you use `--zap`. If you
used `--zap` by mistake, do not empty the Trash: drag the `DAQiFi` folder from the Trash back to
`~/Library/Application Support`.

## Installing on Linux

Each release carries `DAQiFi-<version>-linux-x64.AppImage`.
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
administrator password through `pkexec`.

Linux lets only the members of one group open a USB serial port. On most distributions
the group is `dialout`. On Arch it is `uucp`. A new user is not a member, so the app
cannot open the device, and the USB tab says that Linux does not let you open the port. To get
access, run this command once, then log out of all sessions or restart the computer:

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
