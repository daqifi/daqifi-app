# WinGet (Windows Package Manager)

Package identifier: **`DAQiFi.DAQiFi`**. Tracked in #481.

The package points at the MSI that the release workflow attaches to each GitHub Release
(`DAQiFi-<version>-win-x64.msi`). Nothing extra is hosted.

## What is in this folder

`manifests/d/DAQiFi/DAQiFi/4.0.0-beta.1/` holds the three manifests (version, installer,
default locale, schema 1.10.0) for v4.0.0-beta.1, in the folder layout winget-pkgs uses. They
are the **template** for every later version: `.github/scripts/make_winget_manifests.py` copies
them and changes only the version, the installer URL, its SHA-256 and the MSI ProductCode. Keep
them correct; do not change them to a newer version.

The script exists because the usual tools lose an installer. winget-releaser and
`komac update` rebuild the installer list from an analysis of the new MSI, and for this MSI that
analysis gives one entry. The machine installer and its `ALLUSERS=1` switch would be lost, and
`winget install --scope machine` would install for the current user only. The script fails if its
result does not have both installers and the switch. Its self-test,
`.github/scripts/test_make_winget_manifests.py`, runs in the CI script self-tests.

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

The app also updates itself (Velopack). The Apps entry's DisplayVersion follows a self-update
(measured 2026-11-30, beta.1 to beta.2, both scopes; #352), so WinGet sees the version that is
really installed.

**Known problem: `winget upgrade` does not upgrade an installed DAQiFi (#746).** WinGet looks for
the installed app by the manifest's `ProductCode`, but the MSI's own Apps entry is hidden
(`SystemComponent` = 1), so WinGet does not find it. The visible entry, `MSI:Daqifi.App`, is
written by Velopack without `WindowsInstaller` = 1, so WinGet treats DAQiFi as an `exe` install
and refuses to upgrade it with an MSI. Fresh installs work. Decide how to correct this, or accept
it, before the first submission.

## Tested (2026-11-29)

On the Parallels Windows 11 ARM64 VM (x64 emulation), winget v1.29.380, with these manifests
and the published v4.0.0-beta.1 MSI:

| Check | Result |
|---|---|
| `winget validate --manifest` | Manifest validation succeeded |
| `winget install --manifest … --scope user --silent` | Hash verified, installed to `%LOCALAPPDATA%\Daqifi.App`, exit 0, Apps entry under HKCU with DisplayVersion `4.0.0-beta.1` |
| `winget install --manifest … --scope machine --silent` (elevated) | Hash verified, installed to `C:\Program Files\Daqifi.App`, exit 0, Apps entry under HKLM with DisplayVersion `4.0.0-beta.1` |
| Uninstall with the entry's quiet command | Exit 0, no Apps entry and no install folder left |

Tested 2026-11-30, with v4.0.0-beta.1 and v4.0.0-beta.2 (the Microsoft Store source's terms
were accepted on the VM for this):

| Check | Result |
|---|---|
| `msiexec /i` beta.2 over beta.1, each scope (what `UpgradeBehavior: install` runs) | Major upgrade: one visible Apps entry, beta.2's product code, DisplayVersion `4.0.0-beta.2` |
| `winget upgrade --manifest <beta.2>`, each scope | **Fails**: `No installed package found matching input criteria` (#746) |
| The same, with `ProductCode: MSI:Daqifi.App` | **Fails**: `Installed package type 'exe' is not compatible with installer type msi` (#746) |
| `winget list --name DAQiFi` | Lists `ARP\User\Arm64\MSI:Daqifi.App` and `ARP\Machine\Arm64\MSI:Daqifi.App` |

Not tested:

- `winget upgrade` and `winget uninstall` for a package installed from a source (not from
  `--manifest`). WinGet records such an install in its own tracking catalog, which can change
  the result above. That needs the package in winget-pkgs, or a test source.

Local manifest installs need the admin setting `LocalManifestFiles`. It is per user: enable it
from an elevated prompt in the same account (`winget settings --enable LocalManifestFiles`), and
disable it after the test.

## First submission (by hand)

1. Wait for the first release that should be offered through winget (see "Which release goes
   first"). Run the WinGet workflow by hand with that tag and with "dry run" ticked. It makes
   and checks the manifests and prints them in the log. To make them locally instead:
   `python3 .github/scripts/make_winget_manifests.py --template <this folder's 4.0.0-beta.1>
   --version <version> --url <MSI URL> --sha256 <hash> --product-code <code> --out <dir>`.
   The SHA-256 is the release asset's digest
   (`gh api repos/daqifi/daqifi-app/releases/tags/<tag> --jq '.assets[] | select(.name|endswith(".msi")) | .digest | ltrimstr("sha256:")'`; the script
   also accepts the value with its `sha256:` prefix).
   The ProductCode is in the MSI's Property table (`msiinfo export <msi> Property`, from
   msitools), or in the log of an install with `/l*v`.
2. On Windows, run `winget validate --manifest <new folder>`.
3. Test the upgrade from the published beta, once for each scope. Until #746 is corrected,
   step 2 of this test fails. For the machine scope, from an elevated prompt:
   1. `winget install --manifest <this folder's 4.0.0-beta.1> --scope machine --silent`
   2. `winget upgrade --manifest <new folder> --scope machine --silent`
   3. Check that the Apps entry under HKLM (`MSI:Daqifi.App`) shows the new DisplayVersion, that
      the app is still in `C:\Program Files\Daqifi.App`, and that there is no second entry.
   4. Uninstall it with the entry's quiet uninstall command.

   Then the same with `--scope user`, without elevation: the entry is under HKCU and the app is
   in `%LOCALAPPDATA%\Daqifi.App`. Also do one fresh `winget install --manifest <new folder>`
   for each scope. Do not submit if the upgrade adds a second entry or changes the scope.
4. Submit the folder: `komac submit <new folder>` (it uses your own fork of winget-pkgs), or add
   it to a fork by hand under `manifests/d/DAQiFi/DAQiFi/<version>/` and open the pull request.
5. After it is merged, add the `WINGET_TOKEN` secret. Komac opens each pull request from the
   fork of winget-pkgs that belongs to the token's own account, so the account that makes the
   token must have a fork named `winget-pkgs`. There is no fork setting: the token decides it.
   Later stable releases then go out automatically (see `.github/workflows/winget.yml`).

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
