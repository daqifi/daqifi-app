# WinGet (Windows Package Manager)

Package identifier: **`DAQiFi.DAQiFi`**. Tracked in #481.

The package points at the MSI that the release workflow attaches to each GitHub Release
(`DAQiFi-<version>-win-x64.msi`). Nothing extra is hosted.

## What is in this folder

`manifests/d/DAQiFi/DAQiFi/4.0.0-beta.1/` holds the three manifests (version, installer,
default locale, schema 1.10.0) for v4.0.0-beta.1, in the folder layout winget-pkgs uses. They
are the base for the first submission. After that, `.github/workflows/winget.yml` makes the
manifests for each new stable release, so these files are not kept up to date.

## How the installer is declared

- `InstallerType: msi`. winget adds the silent switches itself (`/quiet /norestart`).
- Two installers point at the same MSI:
  - **Scope machine**, with `ALLUSERS=1`. It installs to `C:\Program Files\Daqifi.App` and
    needs administrator rights. The MSI's default for an interactive install is the whole PC,
    but a silent install without `ALLUSERS=1` installs for the current user only.
  - **Scope user**, no extra switch. It installs to `%LOCALAPPDATA%\Daqifi.App` with no UAC
    prompt.
- `ProductCode` and `AppsAndFeaturesEntries` (ProductCode, UpgradeCode, DisplayName, Publisher)
  let winget match an installed copy. The MSI hides its own Apps entry
  (`ARPSYSTEMCOMPONENT=1`). The entry Windows shows is Velopack's `MSI:Daqifi.App`, with
  DisplayName `DAQiFi`, Publisher `DAQiFi`, the full version as DisplayVersion
  (`4.0.0-beta.1`), and a quiet uninstall command (`msiexec /x {ProductCode} /qn`).
- The ProductCode changes with every version. The UpgradeCode
  `{9D6BF458-920E-5EE5-BEAE-A0524165E85A}` does not.
- `UpgradeBehavior: install`: an upgrade runs the new MSI over the old one, which is how the
  MSI is built to upgrade (vpk 1.3, same-version upgrades allowed).

The app also updates itself (Velopack). Whether the Apps entry's DisplayVersion follows a
self-update, so that `winget upgrade` does not offer a version that is already installed, is
not tested yet: it needs two MSI releases (#352).

## Tested (2026-11-29)

On the Parallels Windows 11 ARM64 VM (x64 emulation), winget v1.29.380, with these manifests
and the published v4.0.0-beta.1 MSI:

| Check | Result |
|---|---|
| `winget validate --manifest` | Manifest validation succeeded |
| `winget install --manifest … --scope user --silent` | Hash verified, installed to `%LOCALAPPDATA%\Daqifi.App`, exit 0, Apps entry under HKCU with DisplayVersion `4.0.0-beta.1` |
| `winget install --manifest … --scope machine --silent` (elevated) | Hash verified, installed to `C:\Program Files\Daqifi.App`, exit 0, Apps entry under HKLM with DisplayVersion `4.0.0-beta.1` |
| Uninstall with the entry's quiet command | Exit 0, no Apps entry and no install folder left |

Not tested:

- `winget uninstall`, `winget list` and `winget upgrade`. On a client that has the Microsoft
  Store source, these stop until someone accepts that source's terms, and they were not
  accepted on the test VM. `winget list` and `winget upgrade` can match the package only after
  it is in winget-pkgs.
- An upgrade from one version to the next: there is only one MSI release so far.

Local manifest installs need the admin setting `LocalManifestFiles`. It is per user: enable it
from an elevated prompt in the same account (`winget settings --enable LocalManifestFiles`), and
disable it after the test.

## First submission (by hand)

1. Wait for the first release that should be offered through winget (see "Which release goes
   first"). Copy this folder's manifests to a new version folder and change the version, URL,
   SHA-256 and ProductCode. The SHA-256 is on the release asset
   (`gh api repos/daqifi/daqifi-app/releases/tags/<tag> --jq '.assets[] | select(.name|endswith(".msi")) | .digest'`).
   The ProductCode is in the MSI's Property table, or in the log of an install with `/l*v`.
2. Run `winget validate --manifest <folder>` and install from it once, as above.
3. Fork microsoft/winget-pkgs, add the folder under `manifests/d/DAQiFi/DAQiFi/<version>/`, and
   open a pull request. Komac (`komac new`) or `wingetcreate new` can do steps 1–3 instead.
4. After it is merged, add the `WINGET_TOKEN` secret (see the comment at the top of
   `.github/workflows/winget.yml`). Later stable releases then go out automatically.

## Which release goes first

winget sorts `4.0.0` above `4.0.0-beta.1`, and the community repository has no rule against a
beta under the main identifier. But `winget install DAQiFi.DAQiFi` installs the newest version
in the repository. If the first submission is a beta, everyone who uses winget gets the beta
until a stable version is merged, and the installed app then follows beta updates, because the
updater follows prereleases when the running version has a `-` suffix.

The plan is to make the first submission with the first stable 4.0.0 release.

## Not done here

- The MSI is not signed yet (#342). winget lists unsigned installers, but Windows SmartScreen
  can warn on the first run.
