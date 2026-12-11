# AUR package: `daqifi-bin`

This folder holds the Arch Linux package for the DAQiFi app. The package is for the
[AUR](https://aur.archlinux.org/). Omarchy users get it from the Omarchy menu
(**Install > AUR**, which runs `yay`), or with:

```bash
yay -S daqifi-bin
```

The package does not build the app. It takes the Linux release from GitHub
(`DAQiFi-<version>-linux-x64.AppImage`), extracts it with `unsquashfs`, and installs it for
pacman. The extraction needs no FUSE and does not run the AppImage.

| File | Installed to | Purpose |
|---|---|---|
| `PKGBUILD` | – | The package recipe. Pins the SHA-256 of every source. |
| `.SRCINFO` | – | The AUR reads this. Make it again after each change to `PKGBUILD`. |
| `daqifi.desktop` | `/usr/share/applications/` | The launcher entry. |
| `70-daqifi.rules` | `/usr/lib/udev/rules.d/` | Device access for the user at the seat. |
| (from the AppImage) | `/opt/daqifi/`, the icon | The app. `/usr/bin/daqifi` is a symlink to `/opt/daqifi/Daqifi.Avalonia.Desktop`. |

```mermaid
flowchart LR
  R["GitHub release: DAQiFi-x.y.z-linux-x64.AppImage"] -->|"sha256 pinned"| P["PKGBUILD"]
  P -->|"unsquashfs, no FUSE"| E["squashfs-root/usr/bin"]
  E -->|"UpdateNix removed"| O["/opt/daqifi"]
  P --> U["udev rule: uaccess"]
  P --> D["desktop entry and icon"]
  A["AUR git repo"] -->|"yay, Omarchy Install > AUR"| I["pacman install"]
  O --> I
  U --> I
  D --> I
```

## Updates: pacman owns them

`docs/distribution-strategy.md` §3 has one rule: one updater for each channel. In this package,
pacman is the updater. The app is not in an AppImage's `.../usr/bin/` folder, and the package
does not install Velopack's updater (`UpdateNix`). Thus Velopack finds no installation, and
**Settings > Updates** shows "This copy was not installed with the DAQiFi installer, so it does
not update itself." The app offers no update. A user gets the next version from `yay -Syu`.

## Device access: the udev rule

The Nyquist is a USB CDC serial port (`/dev/ttyACM*`, VID `04d8`, PID `f794`). On Arch, the
group of that device is `uucp`. Without a rule, the user must join `uucp` and log in again.
`70-daqifi.rules` adds `TAG+="uaccess"`, so systemd-logind gives access to the user at the
local seat immediately. The rule also:

- tells ModemManager not to probe the port (`ID_MM_DEVICE_IGNORE`), and
- gives the same access to the bootloader (`hidraw`, VID `04d8`, PID `003c`), which the
  firmware update uses.

After the install, the `35-systemd-udev-reload.hook` of the `systemd` package reloads the udev
rules and runs `udevadm trigger -c change`. Thus a device that is already connected also gets the
access. If it does not, disconnect the device and connect it again.

## Test a change locally

On Arch (or in a container), as a normal user:

```bash
makepkg -si
```

```bash
namcap PKGBUILD
```

```bash
namcap daqifi-bin-*.pkg.tar.zst
```

### What namcap reports, and why it is correct

- `E: ELF files outside of a valid path ('opt/')`. The app is a self-contained .NET publish
  (283 files). Arch puts large self-contained applications in `/opt`. To remove the error,
  install to `/usr/lib/daqifi` instead.
- `W: Dependency included, but may not be needed` for `icu`, `openssl`, `zlib`, `ttf-font` and
  the X11 libraries. .NET and Avalonia load them at run time (`dlopen`), so namcap cannot see
  them. Without a font, the app stops at start.
- `W: Referenced library 'liblttng-ust.so.0'`. Only .NET's optional LTTng trace provider uses
  it. The runtime continues without it.
- RELRO, unstripped and unused-library warnings are about the prebuilt .NET and Skia libraries.

### Tested (2026-12-11, v4.0.2-1)

In a clean `archlinux:latest` container (x86_64 under emulation on an Apple Silicon Mac):

- `makepkg -si` downloaded the release, all four checksums passed, and pacman installed the
  package with its dependencies from the Arch repositories. `.SRCINFO` agreed with
  `makepkg --printsrcinfo`.
- `ldd`: every library resolves, except `liblttng-ust.so.0` (optional, above).
- `daqifi` under Xvfb: the window "DAQiFi v4.0.2" drew, the app made its database in
  `~/.local/share/DAQiFi`, and it stayed up. `WM_CLASS` is `Daqifi.Avalonia.Desktop`, which is
  the `StartupWMClass` of the desktop entry.
- Velopack's log: `Failed to initialise LinuxVelopackLocator`. **Settings > Updates** shows the
  "does not update itself" text, with no update button.
- `desktop-file-validate` and `udevadm verify` passed. `pacman -R` removed `/opt/daqifi`.

Not tested:

- A real Nyquist on the udev rule (Docker on macOS cannot pass a USB device through), and the
  firmware update over `hidraw`.
- Omarchy itself: Hyprland, XWayland, the **Install > AUR** menu and `yay`.
- A build on native x86_64 hardware, and an upgrade from one `pkgrel` to the next.

## Bump for a release

Do this for each stable release. Do not package a prerelease (`-beta.N`) in `daqifi-bin`.

1. Set `pkgver` to the new version. Set `pkgrel=1`.
2. Get the digest of the AppImage from the release:

   ```bash
   gh release view v4.0.3 --repo daqifi/daqifi-app --json assets --jq '.assets[] | select(.name | endswith("linux-x64.AppImage")) | .digest | ltrimstr("sha256:")'
   ```

   Put it in the first `sha256sums` entry. The `LICENSE` entry changes only when the license
   changes. Or run `updpkgsums` and compare its value with the digest.
3. Make `.SRCINFO` again:

   ```bash
   makepkg --printsrcinfo > .SRCINFO
   ```

4. Test with `makepkg -si` and `namcap`, as above.
5. Commit the change here, then push it to the AUR (below).

If only the packaging changes (not the app), increase `pkgrel` and keep `pkgver`.

## Publish to the AUR

The AUR needs a maintainer account. The repository owner does these steps; nothing in CI does
them.

1. Make an account on <https://aur.archlinux.org/register> and add an SSH public key to it
   (**My Account > SSH Public Key**).
2. Clone the package repository. For a new package name, the first push creates it:

   ```bash
   git clone ssh://aur@aur.archlinux.org/daqifi-bin.git aur-daqifi-bin
   ```

3. Copy `PKGBUILD`, `.SRCINFO`, `daqifi.desktop` and `70-daqifi.rules` into it.
   Do not copy this `README.md`.
4. Commit and push to `master`:

   ```bash
   git -C aur-daqifi-bin add PKGBUILD .SRCINFO daqifi.desktop 70-daqifi.rules
   ```

   ```bash
   git -C aur-daqifi-bin commit -m "Update to 4.0.2"
   ```

   ```bash
   git -C aur-daqifi-bin push origin master
   ```

The AUR rejects a push without `.SRCINFO`, or with a `.SRCINFO` that does not agree with the
`PKGBUILD`. Set the `# Maintainer:` line in `PKGBUILD` to the account holder first.

## Omarchy's own repository (later)

Omarchy also has a curated binary repository, `omacom-io/omarchy-pkgs`, served from
`pkgs.omarchy.org`. pacman installs its packages directly, without an AUR build. Basecamp
chooses what goes in it. Ask for it only after `daqifi-bin` is in the AUR and works for users.
