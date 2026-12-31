# WinGet (Windows Package Manager)

Package identifier: **`DAQiFi.DAQiFi`**. Tracked in #481.

From 4.0.2 on, the package points at the MSI on DAQiFi's download host:

    https://downloads.daqifi.com/windows/<version>/DAQiFi-<version>-win-x64.msi

The Microsoft Store listing uses the same URL. The file is the same one that the release
workflow attaches to the GitHub Release; the host copies it from there. A GitHub download URL is
not used, because it redirects to a signed URL that expires, and the Store refuses a URL that
redirects. The first submission, 4.0.1, still points at its GitHub URL, because the host does not
serve 4.0.1.

How the download host works (it is not part of this repository):

```mermaid
flowchart LR
  A[Release workflow<br/>makes a draft] --> B[A person publishes<br/>a stable release]
  B --> C[Download host reads<br/>the public releases]
  C --> D{Unchanged for<br/>10 minutes?}
  D -- no --> C
  D -- yes --> E[Copy the MSI,<br/>check the digest]
  E --> F[Serve it at its URL,<br/>for good]
  B --> G[WinGet workflow waits<br/>for 200 on the URL]
  F --> G
  G --> H[Manifests use the URL<br/>and the digest]
```

- It reads only **stable** releases with a `vX.Y.Z` tag. Drafts and prereleases are never
  copied.
- It copies only an asset named `DAQiFi-<version>-win-<arch>.msi`.
- It copies each version **once**, from the first complete release that has not changed for 10
  minutes. The file never changes and is never removed. To replace a bad MSI, ship a new version.
- Before the copy, the URL answers 404 with `Cache-Control: no-store`. Expect the file 10 to 17
  minutes after publication. The WinGet workflow waits up to 30 minutes.
- The URL refuses a query string (`?…`). Always use the plain URL.
- The host does not serve Afghanistan or Russia. Leave those markets out of the Store listing.
  The WinGet workflow adds `Markets: ExcludedMarkets: [AF, RU]` to the installer manifest
  (`make_winget_manifests.py --excluded-markets`), so WinGet does not choose an installer on a PC
  whose Windows region is one of them. `winget validate` accepts the field (winget v1.29.380,
  2026-12-09).
- A dry run by hand for a **pre-release** uses the GitHub asset URL, because the host never copies
  a pre-release. It only checks the manifests; a pre-release is never submitted.
- The limit is 512 MB per MSI. The 4.0.1 MSI is about 73 MB.
- A stable release that has no Windows MSI on purpose (for example a Linux-only fix) must be put
  on the host's ignore list before it is published, or the host reports an error. Ask the
  person who runs the host.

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
- The top-level `ProductCode` is the MSI's product code. It changes with every version. The
  UpgradeCode `{9D6BF458-920E-5EE5-BEAE-A0524165E85A}` does not.
- `AppsAndFeaturesEntries` describes the Apps entry that Windows shows, not the MSI's own
  entry: `ProductCode: MSI:Daqifi.App` and `InstallerType: exe`, the same in every version
  (#746). See "How WinGet matches an installed copy" below.
- `UpgradeBehavior: install`: an upgrade runs the new MSI over the old one, which is how the
  MSI is built to upgrade (vpk 1.3, same-version upgrades allowed).

The app also updates itself (Velopack). The Apps entry's DisplayVersion follows a self-update
(measured 2026-11-30, beta.1 to beta.2, both scopes; #352), so WinGet sees the version that is
really installed.

### How WinGet matches an installed copy (#746)

An installed DAQiFi has two Apps entries:

| Key | Written by | Visible | `WindowsInstaller` |
|---|---|---|---|
| `{ProductCode}` of the MSI | Windows Installer | No: the MSI sets `ARPSYSTEMCOMPONENT=1` | Yes |
| `MSI:Daqifi.App` | Velopack (the MSI template in vpk) | Yes: DisplayName `DAQiFi`, Publisher `DAQiFi`, the full version as DisplayVersion, quiet uninstall `msiexec /x {ProductCode} /qn` | No |

WinGet ignores hidden entries, and it reads an entry without `WindowsInstaller` = 1 as an `exe`
install. So WinGet sees DAQiFi only as `MSI:Daqifi.App`, an `exe` install. vpk has no option to
change either entry. The `AppsAndFeaturesEntries` item says exactly that: `ProductCode:
MSI:Daqifi.App` lets WinGet match the visible entry, and `InstallerType: exe` lets WinGet accept
the MSI as an upgrade for it (WinGet accepts an installer when the installer type, or the type of
one of its `AppsAndFeaturesEntries`, is compatible with the installed type).
`.github/scripts/make_winget_manifests.py` refuses a manifest that does not have these two
values. It also refuses an `AppsAndFeaturesEntries` list inside an installer: WinGet uses a
non-empty installer-level list instead of the top-level one, so such a list would drop the
`MSI:Daqifi.App` / `exe` item for that scope.

`winget upgrade --manifest` and `winget uninstall --manifest` search only the top-level
`ProductCode`, the hidden MSI entry, so they never find an installed copy. To test an upgrade
from a local manifest, use a copy of the new manifest whose top-level `ProductCode` is also
`MSI:Daqifi.App` (see "First submission"). Do not publish that copy: the top-level
`ProductCode` must stay the MSI's.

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
| `winget list --name DAQiFi` | Lists `ARP\User\Arm64\MSI:Daqifi.App` and `ARP\Machine\Arm64\MSI:Daqifi.App` |
| Before #746 was corrected: `winget upgrade --manifest <beta.2>`, each scope | Fails: `No installed package found matching input criteria` |
| Before #746 was corrected, with the top-level `ProductCode` set to `MSI:Daqifi.App` | Fails: `Installed package type 'exe' is not compatible with installer type msi` |
| After the correction, with the top-level `ProductCode` set to `MSI:Daqifi.App` for the test: `winget upgrade --manifest <beta.2>` from beta.1, each scope | **Works.** One visible Apps entry, DisplayVersion `4.0.0-beta.2`. Machine scope: only beta.2's product is registered. (With a per-user AND a machine copy on one PC, an elevated `--scope machine` upgrade matched the per-user copy.) |
| After the correction, the published form (top-level `ProductCode` = the MSI's): `winget install --manifest`, each scope | Works |
| The same: `winget uninstall --manifest` | Fails: `No installed package found` (it searches only the top-level `ProductCode`) |
| The same: `winget uninstall --product-code MSI:Daqifi.App`, each scope | **Works.** No Apps entry, no install folder and no MSI product left. The data folder stays. |

These results all come from `--manifest` installs and from searches by product code. A package
installed from a source (`winget install DAQiFi.DAQiFi`) and `winget upgrade DAQiFi.DAQiFi` /
`winget uninstall DAQiFi.DAQiFi` without `--manifest` are **not tested**: that needs the package
in winget-pkgs or a test source. They are expected to work, because a source search matches the
installed key `msi:daqifi.app` against the product codes of the catalog package, which include the
`AppsAndFeaturesEntries` product code, and WinGet takes the installed type from the Apps entry
also for a source install (the tracking catalog does not override it).

The catalog side of this was checked in the winget-cli source on 2026-12-01 (commit
[`f311fc21`](https://github.com/microsoft/winget-cli/tree/f311fc21e6dd90a7d5eea6c8ad73a9823d834f1c)):

- `Manifest::GetProductCodes()` returns the installer product codes **and** the product code of
  each `AppsAndFeaturesEntries` item
  ([Manifest.cpp, line 172](https://github.com/microsoft/winget-cli/blob/f311fc21e6dd90a7d5eea6c8ad73a9823d834f1c/src/AppInstallerCommonCore/Manifest/Manifest.cpp#L172)).
- The index of a source (the winget-pkgs index) stores that list in its product-code table
  ([Interface_1_1.cpp, line 72](https://github.com/microsoft/winget-cli/blob/f311fc21e6dd90a7d5eea6c8ad73a9823d834f1c/src/AppInstallerRepositoryCore/Microsoft/Schema/1_1/Interface_1_1.cpp#L72)).
  The 2.0 index copies it per package
  ([Interface_2_0.cpp, line 753](https://github.com/microsoft/winget-cli/blob/f311fc21e6dd90a7d5eea6c8ad73a9823d834f1c/src/AppInstallerRepositoryCore/Microsoft/Schema/2_0/Interface_2_0.cpp#L753)),
  and searches product codes with the case folded
  ([line 34](https://github.com/microsoft/winget-cli/blob/f311fc21e6dd90a7d5eea6c8ad73a9823d834f1c/src/AppInstallerRepositoryCore/Microsoft/Schema/2_0/Interface_2_0.cpp#L34)).

So a catalog search for the installed key `msi:daqifi.app` finds `DAQiFi.DAQiFi` through the
`AppsAndFeaturesEntries` item. Each part of the path is now measured or read in the source, but
the whole path from a source is not measured. A source-backed upgrade
needs two versions in a source, so #746 stays open until the second version is in winget-pkgs:
then install the older version by package ID, upgrade by package ID and uninstall by package ID,
in both scopes, with the unchanged manifests.

Local manifest installs need the admin setting `LocalManifestFiles`. It is per user: enable it
from an elevated prompt in the same account (`winget settings --enable LocalManifestFiles`), and
disable it after the test.

Tested 2026-12-02 with the published v4.0.0, before the first submission. The manifests are the
ones that the WinGet workflow made from the release (identical to the output of
`make_winget_manifests.py` with the same values). Same VM, winget v1.29.380:

| Check | Per-user (not elevated) | Machine (elevated) |
|---|---|---|
| `winget validate --manifest`, the published form and the test copy | Manifest validation succeeded | — |
| `winget install --manifest <4.0.0-beta.1>` | Exit 0, hash verified. Apps entry under HKCU, `4.0.0-beta.1` | Exit 0, hash verified. Apps entry under HKLM, `4.0.0-beta.1`, in `C:\Program Files\Daqifi.App` |
| `winget upgrade --manifest <4.0.0 test copy>` | Exit 0. One visible Apps entry, `4.0.0`, still in `%LOCALAPPDATA%\Daqifi.App` | Exit 0. One visible Apps entry, `4.0.0`, still in `C:\Program Files\Daqifi.App`. Only 4.0.0's MSI product is registered |
| `winget uninstall --product-code MSI:Daqifi.App` | Exit 0, no entry and no install folder left | The same |
| `winget install --manifest <4.0.0 published form>`, then uninstall | Exit 0 both. Apps entry `4.0.0` | The same |

Tested 2026-12-02 with the published v4.0.1, the first signed stable release and the first
submission. The WinGet workflow ran on the publication: it made and checked the manifests, and it
did not submit, because `WINGET_TOKEN` is not set. The manifests below are the output of
`make_winget_manifests.py` from `origin/main` with the release's MSI URL, its digest
(`FA5ED727…B400`) and its ProductCode (`{E5E2942B-313C-4670-984E-A1DCCD077AB2}`, MSI version
4.0.199). The N-1 is the v4.0.0 manifest made the same way. Same VM, winget v1.29.380:

```mermaid
flowchart LR
  A[winget install<br/>4.0.0 manifest] --> B[winget upgrade<br/>4.0.1 test copy]
  B --> C[winget uninstall<br/>--product-code MSI:Daqifi.App]
  C --> D[winget install<br/>4.0.1 published form]
  D --> E[Signatures read]
  E --> F[winget uninstall<br/>--product-code MSI:Daqifi.App]
```

| Check | Per-user (not elevated) | Machine (elevated) |
|---|---|---|
| `winget validate --manifest`, the published form and the test copy | Manifest validation succeeded | — |
| `winget install --manifest <4.0.0>` | Exit 0, hash verified. Apps entry under HKCU, `4.0.0`, in `%LOCALAPPDATA%\Daqifi.App` | Exit 0, hash verified. Apps entry under HKLM, `4.0.0`, in `C:\Program Files\Daqifi.App` |
| `winget upgrade --manifest <4.0.1 test copy>` | Exit 0, hash verified. One visible Apps entry, `4.0.1`, still in `%LOCALAPPDATA%\Daqifi.App`. Only 4.0.1's MSI product is registered | Exit 0, hash verified. One visible Apps entry, `4.0.1`, still in `C:\Program Files\Daqifi.App`. Only 4.0.1's MSI product is registered |
| `winget uninstall --product-code MSI:Daqifi.App` | Exit 0, no entry and no install folder left | The same |
| `winget install --manifest <4.0.1 published form>` | Exit 0, hash verified. Apps entry `4.0.1`. `DAQiFi.exe` and `current\Daqifi.Avalonia.Desktop.exe` are `Valid`, signer `DAQiFi, LLC` | The same, in `C:\Program Files\Daqifi.App` |
| Then `winget uninstall --product-code MSI:Daqifi.App` | Exit 0, nothing left | The same |

## First submission (by hand)

1. Wait for the first release that should be offered through winget (see "Which release goes
   first"). Run the WinGet workflow by hand with that tag and with "dry run" ticked. It makes
   and checks the manifests and prints them in the log. To make them locally instead:
   `python3 .github/scripts/make_winget_manifests.py --template <this folder's 4.0.0-beta.1>
   --version <version> --url <MSI URL> --sha256 <hash> --product-code <code> --out <dir>`.
   For a `downloads.daqifi.com` URL (4.0.2 and later), add `--excluded-markets AF RU`, as the
   workflow does: the host refuses those markets, and the URL check in step 4 cannot show that
   the `Markets` block is missing. The 4.0.1 command, with its GitHub URL, had no markets.
   The SHA-256 is the release asset's digest
   (`gh api repos/daqifi/daqifi-app/releases/tags/<tag> --jq '.assets[] | select(.name|endswith(".msi")) | .digest | ltrimstr("sha256:")'`; the script
   also accepts the value with its `sha256:` prefix).
   The ProductCode is in the MSI's Property table (`msiinfo export <msi> Property`, from
   msitools), or in the log of an install with `/l*v`.
2. On Windows, run `winget validate --manifest <new folder>`.
3. Test the upgrade from the published beta, once for each scope. `--manifest` searches only
   the top-level `ProductCode`, so make a TEST copy of the new folder whose top-level
   `ProductCode` is `MSI:Daqifi.App` (see "How WinGet matches an installed copy"). Submit the
   unchanged folder, never the test copy. For the machine scope, from an elevated prompt:
   1. `winget install --manifest <this folder's 4.0.0-beta.1> --scope machine --silent`
   2. `winget upgrade --manifest <test copy> --scope machine --silent`
   3. Check that the Apps entry under HKLM (`MSI:Daqifi.App`) shows the new DisplayVersion, that
      the app is still in `C:\Program Files\Daqifi.App`, and that there is no second entry.
   4. Uninstall it with `winget uninstall --product-code MSI:Daqifi.App --scope machine --silent`.

   Then the same with `--scope user`, without elevation: the entry is under HKCU and the app is
   in `%LOCALAPPDATA%\Daqifi.App`. Also do one fresh `winget install --manifest <new folder>`
   for each scope. Do not submit if the upgrade adds a second entry or changes the scope.
4. Submit the folder from the organization's fork, `daqifi/winget-pkgs`. Set
   `KOMAC_FORK_OWNER` first: without it, Komac uses the fork of your own account.
   - PowerShell: `$env:KOMAC_FORK_OWNER = 'daqifi'`, then `komac submit <new folder>`.
   - Bash: `KOMAC_FORK_OWNER=daqifi komac submit <new folder>`.

   For 4.0.2 and later, use the download host URL (see the top of this file), not the GitHub
   URL. Before you submit, check that `curl -sI <URL>` answers `200` with no `Location:` header,
   and that the installer manifest has `Markets:` with `ExcludedMarkets:` `AF` and `RU`.

   Or add the folder to the fork by hand under `manifests/d/DAQiFi/DAQiFi/<version>/` and open
   the pull request.
5. After it is merged (4.0.1 is), add the `WINGET_TOKEN` secret to the repository: a classic
   personal access token with only the `public_repo` scope. The workflow sets
   `KOMAC_FORK_OWNER: daqifi`, so Komac opens each pull request from `daqifi/winget-pkgs`.
   The token's account must be able to push to that fork, and it shows as the author of each
   pull request. Later stable releases then go out automatically (see
   `.github/workflows/winget.yml`).

The first submission is 4.0.1: microsoft/winget-pkgs#496171 (2026-12-03), from the branch
`DAQiFi.DAQiFi-4.0.1` of `daqifi/winget-pkgs`, with the three files of the tested 4.0.1 folder
unchanged. It is merged. On 2026-12-31, 4.0.1 was the only version in winget-pkgs.

## Which release goes first

winget sorts `4.0.0` above `4.0.0-beta.1`, and the community repository has no rule against a
beta under the main identifier. But `winget install DAQiFi.DAQiFi` installs the newest version
in the repository. If the first submission is a beta, everyone who uses winget gets the beta
until a stable version is merged, and the installed app then follows beta updates, because the
updater follows prereleases when the running version has a `-` suffix.

The first submission is the first stable release that is signed: 4.0.1. The plan was 4.0.0, but
4.0.0 was published unsigned before Artifact Signing worked (#342). winget accepts an unsigned
MSI, but Windows then shows "Unknown publisher". With a signed first submission, every version
from winget shows `DAQiFi, LLC` as the publisher. Do not submit 4.0.0.

A valid signature does not stop SmartScreen warnings. SmartScreen can still warn about the signed
MSI until the file and the publisher have download reputation. A warning is not a sign that
signing failed: the signature check below is the test.

Before the submission, read the signature of the published MSI on a clean Windows machine:
`Get-AuthenticodeSignature <msi>` must show `Valid` and the signer `DAQiFi, LLC` (see
`docs/RUNBOOK-release.md`).

## Not done here

- The MSI is not signed in 4.0.0 and earlier. Signing starts with the release pipeline from
  #342; the first signed release is the first that goes to winget (see "Which release goes
  first").
