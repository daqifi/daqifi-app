# Runbook: publishing a release (#344)

Everything the release pipeline does is automatic. What is **not** automatic is the handful of
decisions around it, and each one has a way of going quietly wrong: a tag the tree disagrees
with, a release published before the update was tested, a stable version signed by the test
certificate. This is the order to do them in.

It does not repeat what is already written down:

| For | Read |
| --- | --- |
| Testing that the update itself works | [`RUNBOOK-updates.md`](RUNBOOK-updates.md) |
| The first WinGet submission, and which release goes first | [`../installer/winget/README.md`](../installer/winget/README.md) |
| macOS and iOS signing | [`RUNBOOK-macos-ios.md`](RUNBOOK-macos-ios.md) |
| Why the channels are what they are | [`distribution-strategy.md`](distribution-strategy.md) |

## What ships today, and what does not

| Platform | State |
| --- | --- |
| **Windows** | MSI + update package, signed by Azure Artifact Signing. Full path. |
| **Linux** | AppImage + update package, unsigned by design. Full path. |
| **macOS** | Zip of `DAQiFi.app` + update package for Apple silicon (`osx-arm64`) and Intel (`osx-x64`), signed with the Developer ID Application certificate and notarized (#350). No `.pkg` installer: that needs a Developer ID Installer certificate, which does not exist. The update from 4.0.2 to 4.1.0 passed on Apple silicon ([results](RUNBOOK-updates.md#results)). An Intel Mac is **not tested yet**. |
| **Android** | Not in the GitHub release (#341). When a stable release is published, the [App stores workflow](../.github/workflows/stores.yml) builds the bundle from the tag, signs it and sends it to production on Google Play. Google reviews it before users get it. |
| **Microsoft Store** | The same workflow submits the x64 and ARM64 MSIs, after `downloads.daqifi.com` has them. Microsoft certifies them before the Store changes. |
| **iOS** | Out of scope (#341). By hand, after step 1b. |
| **WinGet** | Manifests are built and checked on every stable release, with the MSI from `downloads.daqifi.com` (4.0.2 and later), after a wait of up to 30 minutes for the host to copy it. The workflow opens the winget-pkgs pull request whenever `WINGET_TOKEN` exists; without it the job writes a notice and succeeds. The first submission, 4.0.1, made by hand, is in winget-pkgs since December 2026, so the token can be set now. 4.0.2 to 4.1.1 were not submitted. |
| **Homebrew** | Nothing to do in this repository. [daqifi/homebrew-tap](https://github.com/daqifi/homebrew-tap) checks for a new stable release every day at 14:17 UTC. When the release has both macOS zips, it changes the cask to that version and the SHA-256 digests that GitHub records. It commits only after `brew audit --online`, an install and a Gatekeeper check pass. A prerelease does not move the cask. To move it at once, start the tap's `Bump cask` workflow by hand. |

## One-time state, and who holds it

None of this is in the repository, so it is invisible until it fails.

| Where | Name | Purpose | Set? |
| --- | --- | --- | --- |
| `release` environment secret | `AZURE_CLIENT_ID` | the signing identity `daqifi-app-signing-ci` | yes |
| `release` environment secret | `AZURE_TENANT_ID` | the DAQiFi tenant | yes |
| `release` environment secret | `AZURE_SUBSCRIPTION_ID` | the subscription holding the signing account | yes |
| `release` environment variable | `SIGNING_CERT_PROFILE` | which certificate profile signs | yes — see the next section |
| `release` environment secret | `APPLE_DEVELOPER_ID_P12_BASE64`, `APPLE_DEVELOPER_ID_P12_PASSWORD` | the Developer ID Application certificate and its private key, as a base64 `.p12`, and its password. Made by the Account Holder; expires 2027-12-31 | yes |
| `release` environment secret | `APPLE_SIGNING_IDENTITY`, `APPLE_TEAM_ID` | the certificate's name (or SHA-1) for `codesign`, and the team the signature must name | yes |
| `release` environment secret | `APPLE_API_KEY_P8_BASE64`, `APPLE_API_KEY_ID`, `APPLE_API_ISSUER_ID` | the App Store Connect API key (role Developer) that `notarytool` uses | yes |
| repository setting | Immutable releases (`gh api repos/daqifi/daqifi-app/immutable-releases`) | after publication, GitHub refuses any change to a release's files or tag, and the release cannot become a draft again | yes, since 2026-12-13 |
| repository secret | `WINGET_TOKEN` | classic PAT, `public_repo`, owned by an account that can push to `daqifi/winget-pkgs` | **no** |
| `stores` environment secret | `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD` | the upload key for Google Play, as base64, and its password | **no** |
| `stores` environment secret | `PLAY_SERVICE_ACCOUNT_JSON` | the key of the service account that uploads to Google Play | **no** |
| `stores` environment secret | `MS_STORE_TENANT_ID`, `MS_STORE_CLIENT_ID`, `MS_STORE_CLIENT_SECRET`, `MS_STORE_SELLER_ID` | the sign-in for Partner Center. The client secret expires after 24 months at the latest | **no** |
| `stores` environment variable | `MS_STORE_DRAFT_FINGERPRINT` | the Microsoft Store draft that a person reviewed: the listing and the installer settings, without the version. The workflow submits no other one | **no** |

For Windows there is no key, no `.pfx` and no password anywhere in that list, and nothing to
renew. (The Apple rows are different: the `.p12` holds a private key, and the certificate must be
renewed before it expires. If any Apple secret is missing, the macOS job stops at its first step
and attaches nothing; the Windows and Linux files are not affected.) Artifact
Signing keeps the certificate in Microsoft's service, where it lasts three days and rotates on
its own; a release run proves who it is with the run's own OIDC token. If signing ever breaks,
the thing to check is the federated credential's subject —
`repo:daqifi@23706072/daqifi-app@1297869314:environment:release` — which is why the Windows job
declares that environment.

The subject uses `name@id` for the owner and the repo, because the repo uses GitHub's immutable
subject. The plain form `repo:daqifi/daqifi-app:environment:release` does not match, and the
"Sign in to Azure" step then fails with `AADSTS700213: No matching federated identity record`.
The step log prints the subject that the token presented, on the line `subject claim -`. To read
the form that the repo uses:

```bash
gh api repos/daqifi/daqifi-app/actions/oidc/customization/sub
```

## Set up the app stores

One time, by a person who has the accounts. While a store has none of its secrets, its job succeeds,
nothing goes to that store, and the summary of the run shows a warning that it was skipped. So look
at the summary and not only at the green mark. If only some are there, the job fails and says which
ones are missing.

**1. The environment.** Settings → Environments → New environment, with the name `stores`. Under
"Deployment branches and tags", select only the branch `main` and the tag pattern `v*`, as for
`release`. Without this, a workflow on any branch could read the keys.

**2. Google Play.** In Play Console → Users and permissions, give
`play-publisher@daqifi-play-publishing.iam.gserviceaccount.com` the permission *Release to
production* for the app. Then, on the computer that has the keys:

```
base64 < <path to daqifi-upload.jks> | tr -d '\n' | gh secret set ANDROID_KEYSTORE_BASE64 -R daqifi/daqifi-app --env stores
tr -d '\r\n' < <path to its password file> | gh secret set ANDROID_KEYSTORE_PASSWORD -R daqifi/daqifi-app --env stores
gh secret set PLAY_SERVICE_ACCOUNT_JSON -R daqifi/daqifi-app --env stores < ~/keys/play-sa.json
```

**3. Microsoft Store.** In Partner Center → Account settings → User management → Microsoft Entra
applications, add an application and give it the role *Manager*. Make a key for it: Partner Center
shows the client secret one time only. Then set these four. Each command asks for the value:

```
gh secret set MS_STORE_TENANT_ID -R daqifi/daqifi-app --env stores
gh secret set MS_STORE_CLIENT_ID -R daqifi/daqifi-app --env stores
gh secret set MS_STORE_CLIENT_SECRET -R daqifi/daqifi-app --env stores
gh secret set MS_STORE_SELLER_ID -R daqifi/daqifi-app --env stores
```

The seller ID is in Account settings → Legal info (or Identifiers).

**4. Try it.** Actions → App stores → Run workflow, with the tag and "dry run" on. For Google Play it
builds, signs and uploads the bundle into a Play edit, and discards the edit. For the Microsoft Store
it signs in and shows the package URLs that it would change, and the fingerprint of the draft.

**5. Record the draft of the Microsoft Store.** A submission sends the whole draft, also a text or an
installer parameter that somebody changed and did not finish. So look at the draft in Partner Center,
with the packages (the parameter is `/qn`, with nothing after it). If all of it may go live, record the fingerprint from the dry run:

```
gh variable set MS_STORE_DRAFT_FINGERPRINT -R daqifi/daqifi-app --env stores --body <fingerprint>
```

Do this again after each change there. Until then the workflow submits nothing and shows the new
fingerprint.

## The signing profile: test until proven, then production

Two profiles exist on the signing account `daqifisigning`:

| Profile | Signature |
| --- | --- |
| `daqifi-public-trust` | trusted by Windows. What a real release uses. |
| `daqifi-public-trust-test` | signed by a root Windows does **not** trust. Exercises the pipeline without a real signature. |

`SIGNING_CERT_PROFILE` is `daqifi-public-trust` since 2026-12-02: v4.0.1-beta.2 was the first
release signed with it, and v4.0.1 the first stable one. Before that it was the **test** profile, so
that the first run proved OIDC, the certificate profile and vpk's signing path without a real
signature. The test profile can prove a changed pipeline in the same way. A stable tag is refused
while it is set that way, so the worst case is a failed run and not a bad release. Prereleases are
allowed either profile.

Set the production profile again once a run has signed successfully **and** the `release`
environment is protected (next section):

```
gh variable set SIGNING_CERT_PROFILE -R daqifi/daqifi-app --env release --body daqifi-public-trust
```

### Protect the `release` environment

The federated credential trusts any job that names `environment: release` in this repository.
Without protection on the environment, that includes a workflow on any branch: a person or a token
with write access can push a branch with a changed workflow, dispatch it, and sign any file. The
smoke test for #755 did exactly that from a feature branch, before the environment was protected.
With the test profile this is harmless, because Windows does not trust that signature. With the
production profile, the same run makes a file that Windows trusts as `DAQiFi, LLC`.

Pull requests from forks cannot do this: GitHub gives them no OIDC token and no environment
secrets. The risk is a branch in this repository, from a person, an automation or a leaked token
with write access.

These settings close that gap. The first three are set (read with `gh api` on 2026-12-24); keep
them:

- **Deployment branches and tags** (Settings → Environments → release): selected only, `main` and
  the tag pattern `v*`. A workflow on any other branch then cannot get the token. Dispatch a
  rebuild with `--ref main`.
- **Tag ruleset "release tag creation"** for `refs/tags/v*`: only a repository admin can push a
  NEW `v*` tag. A tag runs the workflow from the code of the tag, so without this rule a person
  with write access could sign changed code.
- **Tag ruleset "release tags"** for `refs/tags/v*`: block update and deletion, so that a release
  tag cannot be moved to other code after it is pushed. This also enforces "one attempt per tag".
- **Required reviewers** (optional, not set): a person approves each Windows signing run. This is
  the only setting that also stops a leaked admin token, if "Prevent self-review" is on and "Allow
  administrators to bypass" is off. It adds one approval to each release.

Check the result:

```
gh api repos/daqifi/daqifi-app/environments/release -q '{deployment_branch_policy, protection_rules, can_admins_bypass}'
gh api repos/daqifi/daqifi-app/rulesets -q '.[] | [.id, .name, .target, .enforcement]'
```

## Publishing

### 0. Take the new versions of the packages

Do this at the start of the work on a release, not at the end, so that the tests of the release cover it.
On a Mac with the `android` and `ios` workloads:

```bash
dotnet list Daqifi.Avalonia.slnx package --outdated
```

- Change the versions in the `.csproj` files, then run `.github/scripts/refresh_lock_files.sh`. Commit both in one
  pull request.
- **`Daqifi.Core` decides how the app talks to a board.** Take it in its own pull request, with board tests. When Core
  needs a newer `System.IO.Ports` or `System.Management`, raise them in the same change, or the restore fails with `NU1605`.
- All Avalonia packages move together, in every project. The iOS project, `AvaloniaCapture` and
  `third_party/oxyplot-avalonia/Directory.Build.props` name their versions themselves. CI compares the
  desktop, Android and iOS apps only, so look at the other two.
- A package with a new major version can wait for the next release. Write in the pull request which ones wait, and why.

### 1. Make the tag and the tree agree

The tag must be `v<DaqifiAppVersion>` with an optional prerelease suffix, and
`Daqifi.Avalonia.Desktop/app.manifest` must carry `<DaqifiAppVersion>.0`. The `version` job
checks this and stops the run if they disagree, because a tag that disagrees with the tree ships
packages the updater compares wrongly and a Sentry release under the wrong name.

Only these suffixes exist, and their order is the order the in-app updater uses:
`-alpha.N`, `-beta.N`, `-rc.N`, then the bare stable version. Anything else the run refuses.

Only a repository admin can push the tag (see "Protect the `release` environment").

A change of `DaqifiAppVersion` also changes the parity captures that show the version: the settings
drawer on the desktop and some phone screens. The macOS check of that pull request fails until they
are recorded again: [how](../tools/parity-audit/README.md#record-a-changed-picture).

### 1a. Record the start profile of the Android app again, if it is old

This step is for the Android bundle only. Do it before the tag: the App stores workflow builds the
bundle for Google Play from the tag.

`Daqifi.Avalonia.Android/startup.aotprofile` names the methods that the build compiles ahead of
time for the start and for the first use of each page (#844). An old profile is safe: the app works,
but the phone must compile the methods that the profile does not name, so the start is slower.

The app counts the methods that the phone compiled, and this number shows an old profile. Install the
Release build that you want to ship, start it once from its icon, and wait until the first screen
answers. Then read the line of the first frame:

```
adb logcat -d -s DOTNET | grep "first frame"
```

The end of the line says `(598 methods compiled)` with the present profile. Record the profile again
when the number is above 1,500: the start is then about 0.15 s slower. Without a profile it is about
9,000. A new version of Avalonia or .NET, or much new code on the first screen, makes the number go up.
The number was the same in five starts (598 to 600), so one start is sufficient. The start time is not:
it changes with the phone and its temperature.

The line does not show the pages after the first screen. After a large change of the connection, the
recording or the graph, record the profile again also when the number is low.

The README of the tool has the steps:
[`tools/android-startup-profile/README.md`](../tools/android-startup-profile/README.md). Merge the
new profile into `main` before you make the tag.

Before the tag, also raise `ApplicationVersion` in
`Daqifi.Avalonia.Android/Daqifi.Avalonia.Android.csproj`. It is Play's versionCode, and Play refuses
a number that it already has. [`tools/play/README.md`](../tools/play/README.md) lists each number
that was used. And write the text "What's new" for Google Play
([`store/whats-new/README.md`](../store/whats-new/README.md)).

### 1b. Test the iOS build on a real iPhone

This step is for the iOS app only, which the tag does not build. Do it before you send a build to App
Store review. CI builds for the simulator only, and that build is not trimmed. The build for a device
is trimmed and compiled ahead of time, so a method that is missing shows only there, when the app
runs. The changes to the database code in #1438 and #1451 did not run on a real iPhone yet.

Make the IPA as [`RUNBOOK-macos-ios.md`](RUNBOOK-macos-ios.md#building-the-app-store-ipa-first-done-2026-11-30)
says, and install it from TestFlight. Then do these steps with a device:

1. Delete the app first, then install and start it. It makes a new database.
2. Record for 10 seconds, and stop. The session is in the list, with a sample count.
3. Open the session in the plot. Export it, and import a log file.
4. Delete one session.
5. Close the app and start it again. The list and the sample counts are the same as before.

### 2. Push the tag

```
git tag v4.1.0 && git push origin v4.1.0
```

Tag a commit of `main`: check with `git fetch origin main && git status` that you are on it and up to
date. The workflow refuses any other commit, because the branch of a version bump has the right
version number but not what was merged since. The commit does not have to be the newest one of `main`:
when the final commit of a release is chosen, `main` can go on, if its next merge raises
`DaqifiAppVersion`. Then name that commit: `git tag v4.2.0 d843914f`.

For a hotfix, make a branch such as `release/4.2` from the final commit, and merge each fix into `main` too.
The rules of `main` don't protect that branch, so check its CI yourself. The run that the tag starts
refuses the commit and builds nothing. Start the workflow again by hand, from the tag:

```
gh workflow run release.yml --ref v4.2.0 -f tag=v4.2.0 -f allow_off_main=true
```

Not from `main`, because its workflow file can be a newer one, and not from the hotfix branch, because the
`release` environment gives it no signing keys.

That is the whole trigger. To rebuild an existing tag — after fixing the workflow itself, not
the app — use the workflow's `workflow_dispatch` with that tag instead; it checks out the tag,
never the branch the run starts from.

### 3. Read the run before trusting it

The run creates the release as a **draft**. The Windows job creates it and attaches the two MSIs
(x64 and ARM64, #875), their update packages and their feeds; two separate jobs, **Attach the
Linux AppImage** and **Attach the macOS apps**, add the Linux and macOS files afterwards and can
still be running or fail when the Windows files are already there. Notarization can make the
macOS job the slowest. Wait until the whole Release workflow has succeeded, then check that the
draft has all twenty files:

- `DAQiFi-<version>-win-x64.msi`, `DAQiFi-<version>-win-arm64.msi`,
  `DAQiFi-<version>-linux-x64.AppImage`, `DAQiFi-<version>-osx-arm64.zip` and
  `DAQiFi-<version>-osx-x64.zip`
- `Daqifi.App-<version>-full.nupkg`, `Daqifi.App-<version>-win-arm64-full.nupkg`,
  `Daqifi.App-<version>-linux-full.nupkg`, `Daqifi.App-<version>-osx-arm64-full.nupkg` and
  `Daqifi.App-<version>-osx-x64-full.nupkg`
- `releases.win.json`, `RELEASES`, `releases.win-arm64.json`, `RELEASES-win-arm64`,
  `releases.linux.json`, `RELEASES-linux`, `releases.osx-arm64.json`, `RELEASES-osx-arm64`,
  `releases.osx-x64.json` and `RELEASES-osx-x64`

Do not publish before that: after publication the Linux and macOS attach steps refuse the
release, and the correction is a new version.

In the macOS job, **`Check the signed apps`** reads each app out of the zip that users download.
It runs `codesign --verify --deep --strict`, `xcrun stapler validate` and `spctl --assess`, and
it refuses an app that is not signed by a Developer ID Application certificate of
`APPLE_TEAM_ID` with the hardened runtime, or that does not name its own channel. If Apple
refuses to notarize, `Pack, sign and notarize the apps` fails and prints Apple's log. To check a
downloaded zip on a Mac: unzip it, then `spctl -a -vv DAQiFi.app` must say
`source=Notarized Developer ID`.

Then the same step lets the app's own updater install the update package over that app, and
checks the result again. An update does not keep extended attributes, so a signature that is
stored there (every file in `Contents/MacOS` that is not a Mach-O file) is lost. 4.0.2 and the
betas of 4.1.0 before beta 3 have this fault: the download is accepted, an updated app is not.

Four things in the Windows job are worth looking at rather than assuming:

- **`Decide and check what signs this build` echoes the metadata it wrote**, including the
  certificate profile. It is the first step after the checkout, it has no condition of its own,
  and it is the only place the signer is decided. Confirm the profile is the one you meant.
- **`Pack the MSIs` logs `Using Azure Trusted Signing (endpoint: …)`.** If instead it wrote
  `::notice::Nothing is configured to sign this build`, the release is unsigned and the run
  still went green. A **prerelease** is allowed to do that — a fork must still build — which is
  exactly why the line has to be read rather than assumed. A **stable** tag with no signer is
  refused outright, in the step above (see the refusals below).
- **`Check the MSIs' signatures` prints what `Get-AuthenticodeSignature` reports** for each
  packed MSI, before anything is uploaded. The two profiles sign with different publisher
  names: the production certificate is `DAQiFi, LLC`, and the test certificate is
  `DAQiFi, LLC(TEST ONLY)`. When a signer is configured, the step refuses an MSI with no
  signature or with a different signer. A prerelease can have either name, and an untrusted
  status (`UnknownError` or `NotTrusted`) is correct for the test profile. A stable release must
  be `DAQiFi, LLC` with the status `Valid`.
- **A downloaded MSI is trusted on a clean Windows machine** once the production profile is in
  use. This is #342's acceptance check. The name `DAQiFi, LLC` shows the production profile,
  but only the status shows that Windows trusts it. Download the MSI from the release, then:
  `Get-AuthenticodeSignature .\DAQiFi-<version>-win-x64.msi | Format-List Status, SignerCertificate`.
  `Status` must be `Valid` and the signer `DAQiFi, LLC`. Then also check the MSI's Digital
  Signatures tab, and that the installer shows `DAQiFi, LLC` as the publisher.

One case breaks the rule above: if `WINDOWS_SIGN_PARAMS` is set, that certificate signs instead
of Artifact Signing, and the pack log carries **no** `Using Azure Trusted Signing` line even
though the build is signed. The decide step says so (`WINDOWS_SIGN_PARAMS is set; signing with
that certificate, not Artifact Signing`). That override is also the one signing path that can
involve credentials of its own, so the "nothing to store or renew" above is true of Artifact
Signing and not of it. Nothing uses it today.

### Refusals you can hit, and what each means

These three stop the run before anything is packaged:

| Message | Cause |
| --- | --- |
| `… is a stable release and nothing is configured to sign it` | no signer at all, usually a `release` environment that was deleted and recreated empty |
| `… must be signed by daqifi-public-trust, but SIGNING_CERT_PROFILE is '…'` | still on the test profile; see the profile section above |
| `SIGNING_CERT_PROFILE is unset on the release environment` | the variable is missing while the Azure secrets are present |

These stop the run after packing, before anything is uploaded (`Check the MSIs' signatures`):

| Message | Cause |
| --- | --- |
| `A signer was configured, but the packed MSI has no signature` | vpk did not sign; read the `Pack the MSIs` log |
| `The packed MSI is signed by '…', not 'DAQiFi, LLC'` | a different certificate signed, for example through `WINDOWS_SIGN_PARAMS` |
| `… signed by 'DAQiFi, LLC(TEST ONLY)', which is the test profile's certificate, and this is a stable release` | the test profile signed a stable tag |
| `… Windows reports its signature as '…', not Valid` | a stable release signed by the test profile or by an untrusted certificate |

### 4. Test the update while it is still a draft

[`RUNBOOK-updates.md`](RUNBOOK-updates.md) draft gate. Do not skip this because the build looks
fine: the failure it catches is an update that silently never arrives, which is indistinguishable
from having nothing to offer.

Then check the stores: run the App stores workflow by hand with the tag and "dry run" on. It works
on a draft. It finds a versionCode that Play already has, or a key that expired, while a new tag is
still possible.

### 5. Write the notes and publish

The draft's notes say "Notes to follow" — replace them. Publishing a **stable** release fires
the WinGet workflow and the App stores workflow; publishing a prerelease does not. So a stable release
also goes to Google Play and the Microsoft Store: publish only when the Android app was tested on a
phone too.

**Publishing makes the release immutable.** After you publish, GitHub refuses to add, replace or
delete a file, to move or delete the tag, and to make the release a draft again. You can still
edit the notes and the pre-release flag. So, before you publish, make sure that the draft has all
the files of every job (Windows, macOS, Linux).

Publishing a stable release is final for the Windows MSI. About 10 to 17 minutes later, the
download host copies it to `https://downloads.daqifi.com/windows/<version>/DAQiFi-<version>-win-x64.msi`,
and that file never changes, even if the release's MSI is replaced later. So publish only when the
MSI is the one to ship. The WinGet workflow waits for that URL to answer 200 and fails after 30
minutes. The Microsoft Store does not take a new version by itself: it keeps installing the version in
the last submission, and that copy then updates itself. The App stores workflow makes the new
submission. By hand, it is a new Partner Center submission with the new URLs, after they answer 200
([`../store/microsoft-store-listing.md`](../store/microsoft-store-listing.md)).

If a store job fails, the GitHub release is still good. Correct the cause and run the App stores
workflow by hand for that store, with "dry run" off. After a success, record the versionCode in
[`tools/play/README.md`](../tools/play/README.md).

A stable release
with no Windows MSI on purpose must first go on the host's ignore list (see
[`../installer/winget/README.md`](../installer/winget/README.md)).

Then the two rows of `RUNBOOK-updates.md` that only a published release can exercise (rows 2
and 10). Start them from an installed version that is **eligible** for the new release:

- A published **prerelease**: start from an older prerelease, for example `4.0.2-beta.1` for
  `4.1.0-beta.1`, and make sure that "Receive beta updates" is on (Settings → UPDATES). With the
  switch off, as it is in a stable copy until the user turns it on, the app never offers a
  prerelease, and the rows would fail although the release is good. Versions before 4.0.2-beta.1
  do not have the switch: there, only a prerelease copy reads prereleases.
- A published **stable** release: start from the previous stable release, or from a prerelease
  of it.

Record both versions with the results.

## You get one attempt per tag

The attach step **refuses to replace the files of a release that is already published**, and
fails the run instead:

> Release vX is already published, so its files are not replaced: a failed upload would break the
> live update feed. Ship the correction as a new version; nothing was uploaded.

This is deliberate. A half-finished upload over a live release leaves users' update feed pointing at
files that do not exist. **The correction for a bad published release is a new version**, not a
re-run — and withdrawing the bad one is in `RUNBOOK-updates.md`. The same is true for a draft with a
fault in the app: the tag cannot move, and a rebuild uses the code of the tag. Immutable releases
make this a GitHub rule too: GitHub refuses to change the files of a published release, and a tag
name that an immutable release used can never be used again, even after the release is deleted.

Two related refusals, both recoverable:

| Message | Fix |
| --- | --- |
| `has prerelease=X, but the tag says prerelease=Y` | tick or untick the release's "Set as a pre-release" box, re-run |
| `PACK_ID changed from Daqifi.App` | revert it. Changing it strands every installed copy on its current version |

## Still open after the first stable signed release

v4.0.1 (2026-12-02) was the first stable release with the production signature, and
`RUNBOOK-updates.md` has its update test. These points are open:

- [ ] `RUNBOOK-updates.md`: the rows that no run has passed yet (#352)
- [ ] WinGet: 4.0.1 is in winget-pkgs
      ([winget-pkgs#496171](https://github.com/microsoft/winget-pkgs/pull/496171)). Set
      `WINGET_TOKEN` before the next stable release, and it goes there by itself (step 5 of
      installer/winget/README.md)
- [ ] macOS: a downloaded zip that opens on a clean Mac with no right-click → Open, and an update
      from one tagged release to the next one (#350)

SmartScreen is worth one sentence of expectation management: a trusted signature removes
"Unknown publisher", it does not remove the SmartScreen prompt. Reputation accrues with download
volume, and since 2024 an EV certificate does not shortcut that either — see
`distribution-strategy.md`.
