# Runbook: testing the self-update from one release to the next (#352)

The app updates itself with Velopack. A broken update path looks like "no new version yet" until
a user is left on an old build, and a bad update can remove the working app from a PC that
nobody watches. This runbook is the test to repeat before a release is published: the normal
update, and the ways it can fail.

Each run uses two real releases: **N-1** (installed first) and **N** (the update). The test has
two gates:

1. **Draft gate.** While N is still a **draft**, test it through a local feed: rows 1, 3 to 9 and
   11 to 17. Publish N only when these rows pass. If a row fails because of the app, do not
   publish N: its tag cannot move, and a rebuild uses the code of the tag. Fix the app, give it a
   new version, and start again with that one.
2. **After publication.** Rows 2 and 10 need the published release: GitHub serves the release
   notes and the public feed only for a published release. Start from a **new** N-1 installation
   with `DAQIFI_UPDATE_FEED` unset, and record these rows in their own table. If one of them
   fails, **withdraw N** (see "Withdrawing a bad release" below) before more users find it.

```mermaid
flowchart LR
  A[N is a draft] --> B[Draft gate: local feed<br/>rows 1, 3-9, 11-17]
  B -->|all pass| C[Publish N]
  B -->|a row fails| F[Fix, then make a new version<br/>it is the next N]
  F --> A
  C --> D[New N-1 install<br/>no DAQIFI_UPDATE_FEED]
  D --> E[After publication: GitHub<br/>rows 2 and 10]
  E -->|a row fails| G[Withdraw N:<br/>delete the release]
  G --> H[Check: an N-1 copy<br/>says Up to date]
```

## Results

### 2027-01-01: v4.0.2, v4.1.1 and v4.2.0 → v4.3.0

v4.3.0 is commit `a30aa9c8`. The updater and the database did not change since v4.2.0. Tested with the draft from a
local feed, and again with the files on GitHub after the release was published at 09:10 UTC. "Receive beta updates"
was off on Windows. Windows was a GitHub runner with Windows Server, x64 ([how](#without-a-windows-computer)). On the
Mac the update ran from the command line, as for v4.2.0 below.

| | Windows, per-user | macOS, arm64, command line |
|---|---|---|
| 4.0.2 to 4.3.0 | Pass from the draft | Pass from the draft |
| 4.1.1 to 4.3.0 | Pass, both feeds | Pass from the draft |
| 4.2.0 to 4.3.0 | Pass, both feeds | Pass from the draft, and with the package on GitHub |
| New installation, demo recording and export | Pass | Not tested |
| After the update, 4.2.0 and then 4.1.1 open the data again | Not tested | Pass: they start, and the recordings are unchanged |

Pass has the same meaning as for v4.2.0. Both Mac zips are signed and notarized, and the Intel version starts with
Rosetta. All files on GitHub have the digests of the draft. Not tested: the update notice and "Restart to update" in
the packaged Mac app, a Mac with an Intel processor, the machine install, Windows on ARM and Linux.

### 2026-12-31: v4.0.2, v4.1.1 and v4.2.0-beta.3 → v4.2.0

v4.2.0 is commit `d843914f`. The updater did not change since beta 3. Tested with the draft from a local feed,
and on Windows again from GitHub after the release was published at 15:34 UTC. "Receive beta updates" was off.
Windows was a GitHub runner with Windows Server, x64 ([how](#without-a-windows-computer)). At the Mac nobody could
allow a test to click in the app, so the update ran from the command line, with the `UpdateMac` of the old version
and the package of the draft. "Restart to update" starts the same program.

| | Windows, per-user | macOS, arm64, command line |
|---|---|---|
| 4.0.2 to 4.2.0 | Pass from the draft | Pass from the draft |
| 4.1.1 to 4.2.0 | Pass, both feeds | Pass from the draft, and with the package on GitHub |
| 4.2.0-beta.3 to 4.2.0 | Pass, both feeds | Pass from the draft |
| New installation, demo recording and export | Pass | Not tested |
| After the update, 4.1.1 opens the data again | Not tested | Pass: it starts, and the data is unchanged |

On Windows, pass has the same meaning as in the run of v4.1.1. On the Mac it means: `codesign`, `stapler` and `spctl`
accept the updated app, it starts three times on the data of the old version, the database is intact, and each old
recording is unchanged. Both Mac zips are signed and notarized. The feed files on GitHub have the digests of the
draft. Not tested: clicks in the packaged Mac app, if an older Mac app shows that 4.2.0 is available, the Intel Mac
version, the machine install, Windows on ARM and Linux.

### 2026-12-31: v4.2.0-beta.2 and v4.1.1 → v4.2.0-beta.3

v4.2.0-beta.3 is commit `ed5ed357`. It adds a database column (`Sessions.PartialSourceLogPath`). Tested two
times: with the draft from a local feed, and from GitHub after the beta was published at 04:42 UTC. Windows
was a GitHub runner with Windows Server, x64 ([how](#without-a-windows-computer)).

| | Windows, per-user | macOS, arm64 |
|---|---|---|
| 4.2.0-beta.2 to beta 3 | Pass, both feeds | Pass, both feeds |
| 4.1.1 to beta 3, "Receive beta updates" on | Pass, both feeds | Pass, both feeds |
| 4.1.1 with "Receive beta updates" off, from GitHub | Pass: "Up to date", nothing offered | The same |
| New installation, demo recording and export | Pass | Not tested |
| After the update, beta 2 and 4.1.1 open the data again | Not tested | Pass: they export the recordings with the same CSV |

Pass has the same meaning as in the run of v4.1.1. On Windows, 4.1.1 had a recording that the test wrote into
its database. In the minutes after publishing, the Mac app showed "Release notes unavailable" for a few
seconds before the notes came. Not tested: the machine install, Windows on ARM, an Intel Mac and Linux.

### 2026-12-30: v4.2.0-beta.1 and v4.0.2 → v4.2.0-beta.2

v4.2.0-beta.2 is commit `dfe52757`. The updater did not change since v4.2.0-beta.1, so only the normal
update was tested, two times: with the draft from a local feed, and from GitHub after the beta was
published at 21:43 UTC, with "Receive beta updates" on. The Mac is the one of the runs below. Windows was
not the VM but a GitHub runner with Windows Server, x64 ([how](#without-a-windows-computer)).

| | Windows, per-user | macOS, arm64 |
|---|---|---|
| 4.2.0-beta.1 to beta 2 | Pass, both feeds | Pass, both feeds |
| 4.0.2 to beta 2 | Pass, both feeds | Pass, both feeds |
| 4.1.1 with "Receive beta updates" off, from GitHub | Pass: "Up to date", nothing offered | Not tested |
| New installation, demo recording and export | Pass | Not tested |

Pass has the same meaning as in the run of v4.1.1. On Windows, 4.0.2 had a recording that the test wrote
into its database. Not tested: the machine install, Windows on ARM, an Intel Mac and Linux.

### 2026-12-29: v4.1.1 → v4.2.0-beta.1

v4.2.0-beta.1 is commit `c6401bb4`. The same Windows VM and Mac as in the runs below. The updater did not
change since v4.1.1, so only the normal update was tested, two times: with the draft from a local feed, and
from GitHub after the beta was published at 01:06 UTC on 30 December, with "Receive beta updates" on.

| | Windows, per-user | macOS, arm64 |
|---|---|---|
| 4.1.1 to the beta | Pass, both feeds | Pass, both feeds |
| 4.1.1 with "Receive beta updates" off, from GitHub | Pass: "Up to date", nothing offered | The same |
| After the update, 4.1.1 opens the data again, with a compact recording from the beta | Pass: it exports the recordings with the same CSV | The same |

Pass has the same meaning as in the run below. Not tested: the machine install, Windows on ARM, an Intel
Mac and Linux.

### 2026-12-28: v4.1.0 and v4.0.2 → v4.1.1

v4.1.1 is commit `44ccff71`. The same Windows VM and Mac as in the run below. The updater did not change
since v4.1.0, so only the normal update was tested, two times: with the draft from a local feed, and from
GitHub after v4.1.1 was published at 18:01 UTC, with "Receive beta updates" off.

| From | Windows, per-user | macOS, arm64 |
|---|---|---|
| 4.1.0 | Pass, both feeds | Pass, both feeds |
| 4.0.2 | Pass, both feeds | Not tested |

Pass means: the app opens as 4.1.1 and says "Up to date", recordings and settings are kept, and the
signatures are valid (Windows: `Valid`, `DAQiFi, LLC`; macOS: `source=Notarized Developer ID`). After the
update from GitHub, the release notes show in Settings, and the files have the SHA-256 of the tested draft.
Not tested: the machine install, Windows on ARM, an Intel Mac and Linux.

### 2026-12-27: v4.0.2 → v4.1.0-beta.3 → v4.1.0 (the first run on macOS)

v4.1.0 and v4.1.0-beta.3 are the same commit, `6252170b`. N-1 is v4.0.2, the last stable release, and
for v4.1.0 also v4.1.0-beta.3. Windows: the same VM as before (Windows 11 ARM64, x64 app through
emulation). macOS: 26.5 on Apple silicon, an app in a folder that the user can write. Local feeds
with the files of the drafts, and each SHA-256 equal to the release digest.

Two betas before were not published. In beta 1, the first START on a board in standby gave no data
(#1641). In beta 2, an updated Mac app had no usable Apple signature (#1649). 4.0.2 has that fault too:
a downloaded zip passes, an app that updated itself to 4.0.2 does not.

#### Draft gate (local feed)

| # | Test | Windows, per-user | Windows, machine install | macOS, arm64 |
|---|---|---|---|---|
| 1, 3, 5 to 8 | The normal update | Pass: 4.0.2 to beta 1, beta 2 and 4.1.0, and beta 3 to 4.1.0 | Pass: 4.0.2 to beta 2 | Pass: 4.0.2 to beta 3 and 4.1.0, and beta 3 to 4.1.0. Rows 6 and 8 are for Windows only |
| 4 | Elevation | Not needed | Pass: a person clicked Yes in the UAC prompt | Not needed in this folder |
| 9 | Sentry sessions | **Not read** | Not read | Not read |
| 14 | DLL locked during Restart to update | Pass (beta 1) | Not tested | Not tested |
| 16 | Second copy | Pass (beta 1) | Not tested | Not tested |
| 11 to 13 | Offline, dropped, corrupt | **Not repeated**, they passed in the run of 2026-12-10 | Not tested | Not tested |
| 15 | `current\sq.version` locked | **Not repeated**. The last result, of 2026-12-10, is **partial**: the update stops, and DAQiFi stays closed until someone starts it again | Not tested | Not tested |
| 17 | N reads the data of N-1 | Pass: sessions, settings, CSV export byte for byte the same (beta 1 and beta 2) | Pass: data and settings (beta 2) | Pass: sessions, samples, CSV export (beta 3) |
| — | A browser that DAQiFi opened from Help is still open (#1165) | 4.0.2 fails: 4.0.2 comes back, and Try again works after the browser is closed. Beta 1 to beta 2 passes, so 4.1.0 has the correction | Not tested | Not tested |
| — | Signature after the update | All checked files `Valid`, `DAQiFi, LLC` | The same | `codesign`, `stapler` and `spctl` pass (`source=Notarized Developer ID`), beta 3 also with a quarantine mark |

"Restart to update" was also done from inside beta 3 on the Mac. That is the first time that the
bundle with the .NET files in `Contents/Resources` updated itself.

#### After publication (GitHub)

v4.1.0-beta.3 was published as a prerelease at 19:48 UTC. New copies of 4.0.2, `DAQIFI_UPDATE_FEED` not
set, no local feed.

| # | Test | Windows, per-user | macOS, arm64 |
|---|---|---|---|
| — | "Receive beta updates" off | Pass: 4.0.2 says "Up to date" | Pass |
| 2 | Release notes of N in Settings → UPDATES | Pass | Pass |
| 10 | Download and Restart to update from GitHub | Pass: the package has the release's SHA-256, it opens as 4.1.0-beta.3, the data is kept, N says "Up to date" | Pass, and the signature is accepted |

v4.1.0 was published at 22:16 UTC. The same rows, with "Receive beta updates" off and new copies of
4.0.2. The package was compared with the release's SHA-256 again.

| # | Test | Windows, per-user | macOS, arm64 |
|---|---|---|---|
| 2 | Release notes of N in Settings → UPDATES | Pass | Pass |
| 10 | Download and Restart to update from GitHub | Pass: it opens as 4.1.0, data and settings are kept, the signatures are valid, N says "Up to date" | Pass, and the signature is accepted (`source=Notarized Developer ID`) |

### 2026-12-10: v4.0.1-beta.2 → v4.0.2-beta.1 (the first release with a `win-arm64` channel)

v4.0.2-beta.1 is `b6f4bc6f` (draft, prerelease, 20 files). N-1 is v4.0.1-beta.2, the newest signed
prerelease (it contains #753). Same VM (Windows 11 ARM64, x64 app through emulation). Local feed
with `releases.win.json`, `RELEASES` and the full nupkg from the draft; every file's SHA-256 equal to
the release digest. Sentry environments `update-test-20261210-402b1-user`, `-machine`, `-fail`.
The data folder of earlier runs was moved aside first, so the run started from an empty data
folder. The bench Nq1 (fw 3.9.1) was connected to the VM (COM5) for rows 5 and 17
and for the logging gate.

#### Draft gate (local feed)

| # | Test | Per-user install | Machine install |
|---|---|---|---|
| 1 | N-1 finds N, about 30 s after start | Pass (about 36 s) | Pass (about 34 s) |
| 3 | Download, size and SHA-256 | Pass (82,310,395 bytes; the package in `packages\` has the release digest) | Pass; the package goes to the user's `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 4 | Elevation | Not needed | "Installing needs administrator permission. Windows will ask when DAQiFi restarts.", OK, then UAC for `Update.exe`; a person clicked Yes |
| 5 | Restart to update relaunches as N | Pass, not elevated, about 20 s. **The Nq1 was connected (not logging) at the restart** | Pass, not elevated |
| 6 | Apps entry DisplayVersion is N | Pass (`sq.version` 4.0.2-beta.1, channel `win`) | Pass. The hidden Windows Installer entry stays at the N-1 product code, as before |
| 7 | Data folder kept (a marker file in it) | Pass | Pass |
| 8 | Uninstall after the self-update | Pass: no install folder, no Apps entry, data folder kept, and `velopack_Daqifi.App.log` removed (#948, new in N) | Pass (uninstall as SYSTEM): only `packages\.betaId` stays in the user's `%LOCALAPPDATA%\Daqifi.App`, as "What an uninstall removes" says |
| 9 | Sentry sessions (sessions API, by release and environment) | Pass: `-user` has one 4.0.1-beta.2 session, `healthy` (Restart to update ended it: #753), and one 4.0.2-beta.1 session, `healthy` | Pass: `-machine` has one 4.0.2-beta.1 session, `healthy`, and one 4.0.1-beta.2 session, `errored`: it reported the handled COM5 connect error (DAQIFI-AVALONIA-V, see the note below), so `errored` passes |
| — | Signatures after the update | `Update.exe`, `DAQiFi.exe`, and in `current\` `Daqifi.Avalonia.Desktop.exe`, `.dll`, `Daqifi.Avalonia.dll`, `Daqifi.Core.dll`: all `Valid`, `DAQiFi, LLC` | The same six files, all `Valid`, `DAQiFi, LLC` |
| — | Restart gate during logging (real hardware, first run) | — | **Pass**: with a logging session running, Settings says "DAQiFi 4.0.2-beta.1 is ready. Restart when logging stops." and Restart to update is not shown. After logging stopped, the button came back |
| 11 | Offline (dead proxy) | Pass: "Couldn't check for updates.", one WARN per check (4 checks), no error event queued (the only queued envelope is the start-up session) | Not tested |
| 12 | Connection drops at 20 MB | Pass: "Couldn't download the update." + Try again; with mode `ok`, Try again downloads the exact package and Restart to update installs N | Not tested |
| 13 | Corrupt package | Pass: `ChecksumFailedException: SHA256 doesn't match`; partial file deleted; N-1 unchanged. (Velopack also logs "Failed to extract new Update.exe": a side step, not the cause) | Not tested |
| 14 | DLL locked during Restart to update | **Pass with the #753 hand-off**: Velopack retries for about 10 s, gives up ("one or more running processes prevented it") and relaunches N-1, which says "DAQiFi 4.0.2-beta.1 wasn't installed." + Try again. After the lock, Try again and Restart to update install N | Not tested |
| 15 | `current\sq.version` locked | **Partial, as in the beta.1 → beta.2 run**: the update stops after about 2 s ("Manifest file does not exist or is not readable") and nothing is relaunched, so DAQiFi stays closed. N-1 is unchanged and starts normally; it says "wasn't installed" + Try again, and Try again installs N. #753 does not change this | Not tested |
| 16 | Second copy | Pass: "Restart when other copies of DAQiFi on this PC are closed."; with the other copy closed, the same button installs N. The message does not change when the other copy closes (as before) | Not tested |
| 17 | N reads the data of N-1 | **Pass, the first full pass**: the CSV delimiter (semicolon) is kept; the profile "UpdateTest402b1 AI0+AI3" (AI0 + AI3, 1 Hz) is listed and, applied to the connected Nq1, sets AI0 and AI3 active at 1 Hz; Session_0 (11:13, 18 samples, 1 Hz) is in Logged Data; a new CSV export has the same 9 data rows as the N-1 export. The header (`AI0 (V)`) and the UTC offset in the time column differ: intended changes of #814 and #832 | Not repeated |
| — | N checks again | "Up to date"; Settings shows CHANNEL Beta with "Receive beta updates" on | "Up to date" |

While N is a draft, Settings → UPDATES says "Release notes unavailable." (row 2 after publication).

Note, N-1 behaviour (not N): in the machine run, the first USB connect in 4.0.1-beta.2 failed with
`SerialPortConnectException: Serial port 'COM5' is in use` about 20 s after the copy's own USB
scan added the device; the second press connected. Sentry DAQIFI-AVALONIA-V. The per-user N copy
connected at the first press.

Sessions in `-fail` (rows 11 to 16, not part of row 9): 4.0.2-beta.1 healthy 4; 4.0.1-beta.2 healthy 7, abnormal 1. The abnormal session is not attributed to one row: the rig closes copies with CloseMainWindow and kills a copy that does not exit in 15 s, and the run did not log which copies it killed.

#### After publication (GitHub)

Per-user install only. v4.0.2-beta.1 was published as a prerelease at 20:14 UTC on 2026-12-10
(v4.0.1 stays the latest stable release). A new 4.0.1-beta.2 installation from its MSI, with
`DAQIFI_UPDATE_FEED` not set in the shell, the user or the machine, with the local feed stopped
(port 8765 closed), and with no `update-attempt` file. Environment `update-test-20261210-402b1-live`.

| # | Test | Per-user install |
|---|---|---|
| 2 | Release notes of N in Settings → UPDATES | Pass: "DAQiFi 4.0.2-beta.1 is available." and the v4.0.2-beta.1 notes from GitHub (Highlights, Devices and connection, …) |
| 10 | Download and Restart to update from GitHub | Pass: 4.0.1-beta.2 found 4.0.2-beta.1 by itself in less than 60 s. The download took about 3 s; the package is 82,310,395 bytes with the release's SHA-256. It relaunched as 4.0.2-beta.1, not elevated. The Apps entry shows 4.0.2-beta.1, the marker file and the semicolon delimiter were kept, the six files are `Valid` / `DAQiFi, LLC`, and N says "Up to date". Sentry: the 4.0.1-beta.2 session and the 4.0.2-beta.1 session are both `healthy`. Velopack logs at Trace level that v3.3.0-beta.1 and beta.2 have no `releases.win.json` (the known skip) |

### 2026-12-02: v4.0.1-beta.2 and v4.0.0 → v4.0.1 (the first signed stable release)

v4.0.1 is `22a8de22`. Since v4.0.1-beta.2 only the documentation changed (#758), so the
application and the updater are the same code as beta.2. The release run used the production
profile and passed the stable-release check: signer `DAQiFi, LLC`, status `Valid`. In the VM,
`Get-AuthenticodeSignature` read the downloaded MSI (SHA-256 equal to the release digest) as
`Valid`, signer `DAQiFi, LLC`, with a Microsoft timestamp.

The draft gate has two N-1 releases:

- **v4.0.1-beta.2**, the signed prerelease. A prerelease installation reads prereleases and
  stable releases, so it sees 4.0.1. This N-1 contains #753.
- **v4.0.0**, the current stable release. This is the update that most users get.

Per-user install only. The machine install is not repeated: the application and the updater are
the same as in beta.2, which passed the machine install about one hour before (see the next
section). Same VM as the earlier runs. Sentry environments `update-test-20261202-4011-pre` (from
beta.2) and `update-test-20261202-4011-stable` (from 4.0.0).

```mermaid
flowchart LR
  B2[4.0.1-beta.2<br/>prerelease, signed] -->|draft gate| N[4.0.1]
  S0[4.0.0<br/>stable, unsigned] -->|draft gate| N
  N -->|publish| P[4.0.1 on GitHub]
  S1[new 4.0.0 install] -->|rows 2 and 10| P
```

#### Draft gate (local feed)

| # | Test | From 4.0.1-beta.2 | From 4.0.0 |
|---|---|---|---|
| 1 | N-1 finds N, about 30 s after start | Pass (about 33 s) | Pass (about 35 s) |
| 3 | Download, size and SHA-256 | Pass (81,561,144 bytes; the package in `packages\` has the release digest) | Pass (the same) |
| 4 | Elevation | Not needed | Not needed |
| 5 | Restart to update relaunches as N | Pass, not elevated | Pass, not elevated |
| 6 | Apps entry DisplayVersion is N | Pass | Pass |
| 7 | Data folder kept (a marker file in it) | Pass | Pass |
| 8 | Uninstall after the self-update | Pass: no install folder, no Apps entry, data folder kept | Pass: the same |
| 9 | A Sentry session from the updated installation carries N | Pass: one `4.0.1+22a8de22…` session, `healthy`. **The beta.2 session that Restart to update ended is also `healthy`.** This is the first run whose N-1 contains #753, so it is the first proof that the updater hand-off of #753 ends the session | Pass: one `4.0.1+22a8de22…` session, `healthy`. The 4.0.0 session is `abnormal`, as expected: 4.0.0 does not contain #753 |
| — | Signatures after the update | `Update.exe`, `DAQiFi.exe`, and in `current\` `Daqifi.Avalonia.Desktop.exe`, `Daqifi.Avalonia.Desktop.dll`, `Daqifi.Avalonia.dll` and `Daqifi.Core.dll`: all `Valid`, `DAQiFi, LLC` | The same six files, all `Valid`, `DAQiFi, LLC`. The 4.0.0 files were `NotSigned` before the update |
| 11–16 | Failure paths | **Not tested.** 4.0.1-beta.2 contains #753, which changed `ApplyAndRestart`: it starts the updater, ends the logging and the Sentry session, then exits. No earlier run tested the failure paths with this hand-off. Row 5 shows only the normal restart. Rows 14 and 15 lock files during Restart to update, so their result with the new hand-off is not known | Not repeated. The last run of rows 11 to 16 is the beta.1 → beta.2 run (2026-11-30), with N-1 beta.1: rows 11 to 14 and 16 passed, row 15 was partial |
| 17 | N reads the data of N-1 | **Partly**: the CSV delimiter set to semicolon in beta.2 is kept in N | **Not verified.** N shows comma, which is also the default (`DaqifiSettings.DefaultCsvDelimiter`), so a lost setting gives the same result. The settings file still has `<CsvDelimiter chosenByUser="true">,</CsvDelimiter>` after the update, so the stored choice was not deleted, but this does not show that N read it. Use semicolon to test this |
| — | N checks again | "Up to date" | "Up to date" |

While N is a draft, Settings → UPDATES says "Release notes unavailable." GitHub serves the notes
only for a published release (row 2).

#### After publication (GitHub)

Per-user install only. v4.0.1 was published as the latest release at 23:36 UTC on 2026-12-02. A
new v4.0.0 installation from its MSI, with `DAQIFI_UPDATE_FEED` not set in the shell, the user or
the machine, with the local feed stopped (port 8765 closed), and with no `update-attempt` file.
Environment `update-test-20261202-4011-live`.

| # | Test | Per-user install |
|---|---|---|
| 2 | Release notes of N in Settings → UPDATES | Pass: "DAQiFi 4.0.1 is available." and the v4.0.1 notes from GitHub, with the "Windows: signed by DAQiFi, LLC" section |
| 10 | Download and Restart to update from GitHub | Pass: 4.0.0 found 4.0.1 by itself in less than 45 s. The download took 11 s; the package is 81,561,144 bytes with the release's SHA-256. It relaunched as 4.0.1, not elevated. The Apps entry shows 4.0.1, the marker file was kept, the six files are `Valid` / `DAQiFi, LLC`, and N says "Up to date". The delimiter is comma, the default, so it gives no evidence about the settings (see row 17 above). Sentry: the 4.0.1 session is `healthy`, the 4.0.0 session `abnormal` |

### 2026-12-02: v4.0.0-beta.2 → v4.0.1-beta.2 (the first signed release)

The first release that the pipeline signed with the production profile of Artifact Signing
(#342). v4.0.1-beta.2 is `cc65bbfa`. Since v4.0.0 it adds the signing pipeline (#755) and the
Sentry session fix (#753). N-1 is v4.0.0-beta.2, not v4.0.0: a stable installation reads stable
releases only, so it does not see a prerelease. The update skips v4.0.0, because the feed offers
the newest release only. Same VM as the earlier runs (Windows 11 ARM64, x64 app through
emulation). Run ID `update-test-20261202-401`.

Before the update test, `Get-AuthenticodeSignature` in the VM read the downloaded MSI (SHA-256
equal to the release digest) as `Valid`, signer `DAQiFi, LLC`, timestamped by Microsoft Public
RSA Time Stamping Authority, chain to Microsoft Identity Verification Root Certificate Authority
2020.

#### Draft gate (local feed)

| # | Test | Per-user install | Machine install |
|---|---|---|---|
| 1 | N-1 finds N, about 30 s after start | Pass (about 41 s) | Pass (about 35 s) |
| 3 | Download, size and SHA-256 | Pass (81,561,079 bytes; the package in `packages\` has the release digest) | Pass; the package goes to the user's `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 4 | Elevation | Not needed | The "Update" dialog says that installing needs administrator permission; OK, then the UAC prompt for `Update.exe`. **The prompt shows "Verified publisher: DAQiFi, LLC"** (it said Unknown in every earlier run). The installed `Update.exe` of N-1 is unsigned, so the prompt is for the signed `Update.exe` of N. A person clicked Yes |
| 5 | Restart to update relaunches as N | Pass, not elevated | Pass, not elevated |
| 6 | Apps entry DisplayVersion is N | Pass | Pass. The hidden Windows Installer entry stays at beta.2's product code, as before |
| 7 | Data folder kept (a marker file in it) | Pass | Pass |
| 8 | Uninstall after the self-update | Pass: no install folder, no Apps entry, data folder kept | Pass, but 87.7 MB stay in `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 9 | A Sentry session from the updated installation carries N | Pass: `update-test-20261202-401-user` has one `4.0.1-beta.2+cc65bbfa…` session, status **`healthy`** (the copy was closed normally, so #753 ended it). The beta.2 session before the update is `abnormal` (beta.2 has no #753) | Pass: `update-test-20261202-401-machine` has one N session, `healthy`; the beta.2 session is `abnormal` |
| — | Signatures after the update (new in this run) | `Update.exe`, `DAQiFi.exe`, and in `current\` `Daqifi.Avalonia.Desktop.exe`, `Daqifi.Avalonia.Desktop.dll`, `Daqifi.Avalonia.dll` and `Daqifi.Core.dll`: all `Valid`, `DAQiFi, LLC`. Before the update, the same files of beta.2 are `NotSigned` | The same six files, all `Valid`, `DAQiFi, LLC` |
| 11–16 | Failure paths | Not repeated. These rows test the updater of N-1, and N-1 is the same beta.2 as in the v4.0.0 run | **Not verified** (no run has tested them on a machine install) |
| 17 | N reads the data of N-1 | **Partly**: the CSV delimiter set to semicolon in beta.2 is kept in N. Profiles and sessions not tested | **Not verified**: the delimiter was changed back to comma in beta.2, and comma is also the default, so N shows the same value if the setting is lost (corrected after the run) |
| — | N checks again | "Up to date" | "Up to date" |

#### After publication (GitHub)

Per-user install only. v4.0.1-beta.2 was published as a prerelease at 23:04 UTC on 2026-12-02.
A new beta.2 installation from its MSI, with `DAQIFI_UPDATE_FEED` not set in the shell, the user
or the machine, with the local feed stopped (port 8765 closed), and with no `update-attempt` file.
Environment `update-test-20261202-401-live`.

| # | Test | Per-user install |
|---|---|---|
| 2 | Release notes of N in Settings → UPDATES | Pass: the v4.0.1-beta.2 notes from GitHub, then the notes of v4.0.0, which the update skips. |
| 10 | Download and Restart to update from GitHub | Pass: beta.2 found 4.0.1-beta.2 by itself in less than 45 s. The download took less than 10 s; the package is 81,561,079 bytes with the release's SHA-256. It relaunched as 4.0.1-beta.2, not elevated. The Apps entry shows 4.0.1-beta.2, the marker was kept, the six files are `Valid` / `DAQiFi, LLC`, and N says "Up to date" |

### 2026-12-01: v4.0.0-beta.2 → v4.0.0

The first update from a pre-release to a stable release. v4.0.0 (`4c37d4c5`) has the same Windows
application and updater code as beta.2. Other files changed since beta.2: the iOS project, the
documentation, the WinGet manifest generator, its tests and the beta.1 template (the
`AppsAndFeaturesEntries` values of #746; the beta.2 tag still has the old values), and the
update-test scripts in `tools/update-test/windows/`. Same VM as the beta.1 → beta.2 run. Run ID `update-test-20261202`.

#### Draft gate (local feed)

| # | Test | Per-user install | Machine install |
|---|---|---|---|
| 1 | N-1 finds N, about 30 s after start | Pass (about 35 s) | Pass |
| 3 | Download, size and SHA-256 | Pass (80,745,195 bytes; the package in `packages\` has the release digest) | Pass; the package goes to the user's `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 4 | Elevation | Not needed | The app's "Update" dialog says "Installing needs administrator permission. Windows will ask when DAQiFi restarts." While the dialog is open, the status line says "Restart when DAQiFi's other windows are closed" (the dialog is the other window). OK, then the UAC prompt for `Update.exe` (publisher Unknown); a person clicked Yes |
| 5 | Restart to update relaunches as N | Pass, not elevated | Pass, not elevated |
| 6 | Apps entry DisplayVersion is N | Pass | Pass. The hidden Windows Installer entry stays at beta.2's product code, as before |
| 7 | Data folder kept (a marker file in it) | Pass | Pass |
| 8 | Uninstall after the self-update | Pass: no install folder, no Apps entry, data folder kept | Pass, but 82.9 MB stay in `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 9 | A Sentry session from the updated installation carries N | Pass: environment `update-test-20261202-user` has one session of `4.0.0+4c37d4c5…` (read from Sentry's sessions API in a signed-in browser). Its status is `abnormal`. The beta.2 session before the update is `abnormal` too (see the note below the table) | Pass: `update-test-20261202-machine` has one `4.0.0+4c37d4c5…` session, status `healthy`. The beta.2 session before the update is `abnormal` |
| 11–16 | Failure paths | Not repeated (the updater code is unchanged). In the beta.1 → beta.2 run, rows 11 to 14 and 16 passed and row 15 was **partial**: with `current\sq.version` locked, Velopack did not relaunch DAQiFi | **Not verified**: no run has tested the failure paths on a machine install |
| 17 | N reads the data of N-1 | **Partly**: a setting changed in beta.2 (CSV delimiter to semicolon) is kept in N. Profiles and sessions not tested | The same setting kept |
| — | N checks again | "Up to date" (N is stable, so it reads stable releases only) | — |

**Sentry marks each N-1 session `abnormal` when Restart to update ends it.** Two causes, in both
beta.2 and v4.0.0:

- `AppLogger.Shutdown()` flushes and disposes the SDK, but it does not call `EndSession`. Sentry
  7.1.0 does not end a desktop session on dispose or at process exit, so it keeps the session open
  and reports it as `abnormal` at the next start. This applies to a normal close too.
- On Restart to update, Velopack's `ApplyUpdatesAndRestart` exits the process itself, so the app's
  `Exit` handler, which calls `AppLogger.Shutdown()`, does not run at all.

Both beta.2 sessions in this run show this. So every update lowers the N-1 release's
healthy-session rate in Sentry, although nothing crashed. daqifi-app#753 (merged after the v4.0.0
tag) makes two changes: `AppLogger.Shutdown()` ends the session as exited, and the updater
hand-off runs that clean-up after `Update.exe` starts and before the process exits. Updates from
4.0.0 still show this, because the N-1 copy runs the old code.

#### After publication (GitHub)

Per-user install only. v4.0.0 was published at 04:31 UTC on 2026-12-02. A new beta.2 installation
from its MSI, started with `DAQIFI_UPDATE_FEED` not set in the shell, the user or the machine,
and with the local feed stopped (port 8765 closed). Environment `update-test-20261202-live`.

| # | Test | Per-user install |
|---|---|---|
| 2 | Release notes of N in Settings → UPDATES | Pass: Settings → UPDATES shows the v4.0.0 notes from GitHub. |
| 10 | Download and Restart to update from GitHub | Pass: beta.2 found 4.0.0 by itself about 35 s after start (it skips the two 3.3.0 betas, which have no `releases.win.json`). The download took less than 45 s. The package is 80,745,195 bytes with the release's SHA-256. It relaunched as 4.0.0, not elevated. The Apps entry shows 4.0.0, the marker file and the CSV delimiter were kept, and N says "Up to date" |

**The first offer said "DAQiFi 4.0.0 wasn't installed." and showed Try again, not Download
update.** The cause is the test, not the release. The app writes the version that it installs to
`update-attempt` in the data folder before the restart, and the new copy deletes the file after
its first check that works. Uninstall keeps the data folder. A file from the draft gate that said
`4.0.0` must still have been there (the message shows only then), so the new beta.2 copy read it as a failed install of 4.0.0. The app
deleted the file when it read it, and Try again downloaded and installed normally. This
explanation applies only to this test set-up. In normal use the message means that an install
did not happen: for example, a cancelled administrator prompt or a locked file (row 14). In that
case, read `%LOCALAPPDATA%\velopack\velopack_Daqifi.App.log` and correct the cause before you
press Try again. Try again only downloads again; installing still needs Restart to update. For
the next run, delete `%LOCALAPPDATA%\DAQiFi\update-attempt` before the installation in step 1.

### 2026-11-30: v4.0.0-beta.1 → v4.0.0-beta.2

Test machine: Parallels Windows 11 ARM64 VM (the app runs under x64 emulation). Controls pressed
through UI Automation (`tools/update-test/windows/uia.ps1`).

#### Draft gate (local feed)

| # | Test | Per-user install | Machine install |
|---|---|---|---|
| 1 | N-1 finds N, about 30 s after start | Pass | Pass |
| 3 | Download, size and SHA-256 | Pass (80,745,361 bytes) | Pass; the package goes to the user's `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 4 | Elevation | Not needed | The app says "Installing needs administrator permission. Windows will ask when DAQiFi restarts.", then UAC |
| 5 | Restart to update relaunches as N | Pass | Pass, and the relaunched app is **not** elevated |
| 6 | Apps entry DisplayVersion is N | Pass | Pass |
| 7 | Data folder `%LOCALAPPDATA%\DAQiFi` kept (a marker file in it) | Pass. This shows only that the folder stays; row 17 is the data check | Pass |
| 8 | Uninstall after the self-update | Pass | Pass, but 83 MB stay in `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 9 | A Sentry session from the updated installation carries N | **Not verified.** Sentry has release `4.0.0-beta.2+41d73561`, and no CI step creates releases, so some running copy of beta.2 sent it. That is supporting evidence only: nothing ties it to this VM. This run did not set a run-specific environment. | — |
| 11 | **Offline** (all HTTP and HTTPS through a dead proxy) | Pass: no dialog, "Couldn't check for updates." + Check now, one warning per check (no retry storm), no Sentry report queued | Not repeated |
| 12 | **Connection drops** at 20 MB of 80 MB | Pass: Velopack retries once, then "Couldn't download the update." + Try again; no partial file kept; N-1 still installed and running. Try again with a good feed installs N. | Not repeated |
| 13 | **Corrupt package** (full length, 64 KB changed) | Pass: `ChecksumFailedException: SHA256 doesn't match`; partial file deleted; N-1 unchanged | Not repeated |
| 14 | **A DLL locked** by another process (like an antivirus scan) during Restart to update | Pass: Velopack retries for about 10 s, gives up ("one or more running processes prevented it"), and **relaunches N-1**. The app then says "DAQiFi 4.0.0-beta.2 wasn't installed." + Try again. | Not repeated |
| 15 | **The manifest `current\sq.version` locked** during Restart to update | **Partial**: the update stops after about 2 s ("Manifest file does not exist or is not readable") and Velopack does **not** relaunch anything, so DAQiFi stays closed. The installed N-1 is unchanged and starts normally; the app then says "wasn't installed" + Try again, and Try again installs N. | Not repeated |
| 16 | **A second copy running** | Pass: the app holds the restart ("Restart when other copies of DAQiFi on this PC are closed."). With the other copy closed, Restart to update installs N. The message does not change when the other copy closes, but the button works. | Not repeated |
| 17 | N reads the data of N-1: a changed setting, a saved profile, a recorded session | **Not tested** | Not tested |

No Sentry issue was created for either release during these tests (checked for the last 24 h).
Row 15 is an artificial lock on Velopack's own manifest; a real one would have to last longer than
Velopack's three retries.

#### After publication (GitHub)

Per-user install only. A new beta.1 installation (the earlier copy uninstalled first), started
with `DAQIFI_UPDATE_FEED` removed, after beta.2 was published.

| # | Test | Per-user install |
|---|---|---|
| 2 | Release notes of N in Settings → UPDATES | Pass. (While N was a draft, the local-feed run showed "Release notes unavailable", as expected.) |
| 10 | Download and Restart to update from GitHub | Pass: beta.1 found beta.2 by itself, downloaded it in about 1 minute, and relaunched as beta.2 |

#### Withdrawal after a download (local feed, 2026-11-30)

Per-user install only. This simulates a withdrawal: the GitHub step was not done.

1. beta.1 downloaded beta.2 from the local feed: "DAQiFi 4.0.0-beta.2 is ready." + Restart to
   update.
2. beta.2 was taken off the feed (`releases.win.json` with no assets).
3. Check now: the offer changed to "Up to date. Checked at …", and Restart to update went away. The
   downloaded package stayed in `%LOCALAPPDATA%\Daqifi.App\packages`.
4. DAQiFi was closed and started again: still beta.1 (window title and `current\sq.version`), and
   "Up to date". The package on disk was not installed.

### Not tested yet

- **Data readability (row 17) on a machine install.** The per-user install passed all of row 17
  in the v4.0.2-beta.1 run (setting, profile, session and export).
- **Disk full** during the download.
- **Skipping versions** further than one release: the v4.0.1-beta.2 run skips v4.0.0 (N-2 → N
  with a full package). A longer skip has not been tested.
- **The firmware-update restart gate on real hardware:** a restart must not occur during a
  firmware update. Unit tests cover this gate. The logging gate passed with a Nyquist connected in
  the VM in the v4.0.2-beta.1 run.
- **macOS:** an app in `/Applications` that a standard user cannot write: there Velopack asks for an
  administrator password through AppleScript (`osascript`). An update on an Intel Mac: the `osx-x64`
  update ran only in the release job, and its app was only started under Rosetta.
- **Linux:** each release run of `linux-appimage.yml` applies the new package over an older
  AppImage ("Update the AppImage from an older version"). A real desktop update from N-1 has not
  been done.
- The machine install for rows 11 to 16 (in no run), and for the rows after publication.
- **The `win-arm64` channel:** since v4.0.2-beta.1 each release has a `win-arm64` MSI and update
  package. No update on that channel has been done.

## How to run it (Windows)

### The VM

The examples use a Parallels VM named "Windows 11" on a Mac host.

- `prlctl exec "Windows 11" --current-user <command>` runs a command as the logged-in user.
  Without `--current-user` it runs as SYSTEM, which is elevated but cannot see the shared Mac
  folders.
- Run `prlctl resume "Windows 11"` before each call. The VM pauses when it is idle.
- `prlctl exec … start ""` can hang. Run it in a subshell and kill the `prlctl` call after about
  15 s.
- Parallels can run the VM with no window. Before a step that needs a person (the UAC prompt),
  open the VM window: `open "$HOME/Parallels/Windows 11.pvm"`.
- To give the VM the bench Nyquist (row 17 and the restart gates), connect the USB device to the
  VM with `prlctl set "Windows 11" --device-connect <device name>`. It shows up as a USB serial
  COM port. The Mac does not see the board until you disconnect it again.

### Without a Windows computer

The workflow "Update test (Windows)" (`.github/workflows/update-test-windows.yml`) does the normal update on
a GitHub runner, for the current user. It installs N-1, changes a setting, makes a recording, updates through
the app's own buttons, and checks the version, the setting, the recording, the CSV export and the signatures.
Then it records and exports the demo board. Start it by hand with the version, the id of the Release run,
and the older versions. It reads the files from that run, so it works while the release is a draft: compare
the SHA-256 lines in its log with the digests of the draft.

A runner is Windows Server and has no board, so it covers neither Windows 11 nor USB. It does not do the
machine install, the damaged downloads or the Sentry rows.

### Set-up, once per run

1. Make a folder `%USERPROFILE%\daqifi-update-test` in the VM, and copy into it:
   - the N-1 MSI from its GitHub release;
   - into `feed\`: `releases.win.json`, `RELEASES` and `Daqifi.App-<N>-full.nupkg` from the N
     release (a draft is fine: `gh release download <tag> --pattern …` works for drafts);
   - `tools/update-test/windows/faultfeed.ps1` and `uia.ps1` from this repository.
2. Check the hashes of the copied files against the release asset digests.
3. Start the feed, hidden: `Start-Process powershell -WindowStyle Hidden -ArgumentList
   '-NoProfile','-ExecutionPolicy','Bypass','-File','<folder>\faultfeed.ps1'`. Set the mode with
   `Set-Content <folder>\mode.txt ok` (or `truncate`, `corrupt`).
4. Choose a run ID, for example `update-test-20261130`. Each install scope gets its own Sentry
   environment: `<run ID>-user` and `<run ID>-machine`. With one environment for both scopes, the
   session from the first scope would also pass row 9 for the second scope. You set the
   environment at the start of each scope (step 3 of the normal update).

### The normal update (rows 1 to 9 and 17)

1. Install N-1 for the current user: `msiexec /i <N-1 msi> /qn`. For the machine install, run
   the same with `ALLUSERS=1` as SYSTEM (`prlctl exec` without `--current-user`).
2. Put a marker file in `%LOCALAPPDATA%\DAQiFi` (row 7).
3. Set the Sentry environment of this scope (`<run ID>-user` or `<run ID>-machine`) for the
   user, so that every DAQiFi process reports under it, including the copy that Velopack
   relaunches:
   `[Environment]::SetEnvironmentVariable('DAQIFI_SENTRY_ENVIRONMENT', '<environment>', 'User')`.
   Set `$env:DAQIFI_SENTRY_ENVIRONMENT` to the same value in the shell that starts DAQiFi, because
   a shell that is already open does not read the new user value. Then start N-1 with the local
   feed: `$env:DAQIFI_UPDATE_FEED='http://127.0.0.1:8765/'; Start-Process "<install
   folder>\DAQiFi.exe"`.
4. Prepare the data for row 17, in N-1:
   - change one setting from its default, and write down which setting and value;
   - save a profile with a name you can recognise, and write down its channels and rate;
   - with the Nyquist connected, record a short logging session. In Logged Data, write down its
     name, start time and number of samples, and export it to CSV.
5. Wait until the update notification shows (about 30 s after start). Then
   `uia.ps1 -Press Settings`, `uia.ps1 -Press 'Download update'`, wait for "is ready", and
   `uia.ps1 -Press 'Restart to update'`. Each call exits with code 1 if it could not press the
   button.
6. For the machine install, a person must click Yes on the UAC prompt.
7. Check:
   - the window title is `DAQiFi v<N>`, and `current\sq.version` says N;
   - the Apps entry (`MSI:Daqifi.App` under HKCU or HKLM) says N;
   - the marker is still there (row 7);
   - the relaunched process is not elevated (read `TokenElevation` from the process token);
   - row 17, in N: the setting has the value you wrote down; the profile loads with the same
     channels and rate; the session is in Logged Data with the same name, start time and number
     of samples, and a new CSV export has the same data rows as the export from N-1 (the header
     can differ if N changed the export format);
   - row 9, in Sentry: filter to the environment of the scope you are testing. N-1 shows a
     session from step 3, and N shows at least one session. A session in the other scope's
     environment, or a release entry with no session, does not pass the row.
   - row 9, release health: N-1 has exactly one session in this scope's environment, from step 3
     to Restart to update. Read the sessions API (`/api/0/organizations/<org>/sessions/` with
     `field=sum(session)`, `groupBy=session.status`, `environment=<this scope's environment>`,
     `query=release:"<N-1 release>"`). Expected: total 1, `healthy` 1, `abnormal` 0, `crashed` 0.
     The app sends the end of that session as `exited`, and the API counts an `exited` session as
     `healthy`, or as `errored` when the session reported a handled error. So `errored` 1 instead
     of `healthy` 1 also passes, but only when the run's Sentry issues for this environment show
     that error for N-1; write it down. `abnormal` 1 means the session was not ended, and fails.
     Only an N-1 that contains the fix (#753) can pass this part: 4.0.0 and older did not end the
     session on an update or on a normal close, so every one of their sessions shows `abnormal`.
8. Uninstall with the Apps entry's quiet command and check that only the data folder stays.
   Read "What an uninstall removes" below first: the result depends on the account that runs the
   uninstall.

### What an uninstall removes

An uninstall cleans only the profile of the account that runs `msiexec`. For the per-user
install that is always the user. For the machine install, the steps above run it as SYSTEM, so
some files of the user who started DAQiFi stay. That is expected. It is not a failed uninstall.

| Path | Removed by | When the uninstall runs as the user who started DAQiFi | When it runs as SYSTEM or another administrator |
|---|---|---|---|
| The install folder and the Apps entry | The MSI | Removed | Removed |
| `%LOCALAPPDATA%\DAQiFi` (data) | Nobody, on purpose | Stays | Stays |
| `%LOCALAPPDATA%\Daqifi.App` (machine install: update downloads and a copy of `Update.exe`) | The app at each start (#747), the app's uninstall hook, and Velopack's MSI cleanup (`UserRustCleanup`) | Removed | Not removed by the uninstall. The app removed the downloads and `Update.exe` at its last start, unless a downloaded update was waiting then. Only `packages\.betaId` can stay. |
| `%LOCALAPPDATA%\velopack\velopack_Daqifi.App.log` (Velopack's log) | The app's uninstall hook (#948) | Removed | Stays in the user's profile |
| `%LOCALAPPDATA%\velopack` | The app's uninstall hook, only when the folder is empty | Removed when empty. Other Velopack apps and Velopack's `velopack.log` use the same folder, so a folder with any other file stays. | Stays |

How we know (Windows VM, 2026-12-07; see the comment on #747 and PR #952):

- Velopack's MSI reads `%LOCALAPPDATA%` from the account that runs `msiexec`. The MSI log shows
  `C:\WINDOWS\system32\config\systemprofile\AppData\Local\` for an uninstall as SYSTEM. An
  uninstall as the user, elevated (as Settings > Apps does it), removed all of
  `%LOCALAPPDATA%\Daqifi.App`, including a file that the app does not know.
- The app's uninstall hook (`--veloapp-uninstall`) runs as the same account. The same limit is in
  item 3 of #747.
- To check the user's side of the cleanup, uninstall as the user, elevated: run `msiexec /x
  {ProductCode} /qn` from a one-time scheduled task that runs as the user with highest rights
  (`schtasks /create … /ru <user> /it /rl highest`, made from SYSTEM), then delete the task.

### The failure paths (rows 11 to 16)

Reinstall N-1 before each row.

| Row | How |
|---|---|
| 11 Offline | Start N-1 with `$env:HTTPS_PROXY` and `$env:HTTP_PROXY` set to `http://127.0.0.1:9` and no `DAQIFI_UPDATE_FEED`. Press Check now three times. Read the app log (`%LOCALAPPDATA%\DAQiFi\Logs`) and look for new files in `%LOCALAPPDATA%\DAQiFi\SentryCache`. |
| 12 Dropped connection | Mode `truncate`, Download update. Then mode `ok`, Try again, Restart to update. |
| 13 Corrupt package | Mode `corrupt`, Download update. Read `%LOCALAPPDATA%\velopack\velopack_Daqifi.App.log` for the checksum error. |
| 14 Locked DLL | Mode `ok`, download until "is ready". From a separate process, open `current\Avalonia.Base.dll` with `[IO.File]::Open(<path>, 'Open', 'Read', 'Read')` and hold it for 2 minutes. Press Restart to update. |
| 15 Locked manifest | The same, with `current\sq.version` opened with share `None`. |
| 16 Second copy | With N-1 running, start a second copy, download, press Restart to update; then close the other copy and press it again. |

Velopack's updater writes to `%LOCALAPPDATA%\velopack\velopack.log` and
`velopack_Daqifi.App.log`; read them for every failure row.

### After publication (rows 2 and 10)

Do these only after N is published.

1. Uninstall every test copy, delete `%LOCALAPPDATA%\DAQiFi\update-attempt` (an earlier run can
   leave it), then install N-1 again from its MSI. Do not use a copy that the local feed already
   updated.
2. Make sure that `DAQIFI_UPDATE_FEED` is not set: remove it from the shell
   (`Remove-Item Env:DAQIFI_UPDATE_FEED`) and check that it is not a user or machine variable
   (`[Environment]::GetEnvironmentVariable('DAQIFI_UPDATE_FEED', 'User')` and `'Machine'` both
   return nothing). Otherwise the app tests the local feed again.
3. Stop the local feed process, so that a missed variable fails instead of passing.
4. Start N-1. If N is a pre-release, make sure that "Receive beta updates" is on (Settings →
   UPDATES): the data folder keeps the choice of an earlier run. An N-1 before 4.0.2-beta.1 does
   not have this switch, and must be a pre-release itself. Then wait until the update notification
   shows.
5. Row 2: `uia.ps1 -Press Settings`. Settings → UPDATES must show the release notes of N.
6. Row 10: `uia.ps1 -Press 'Download update'`, wait for "is ready" (from GitHub this takes
   longer than from the local feed), and `uia.ps1 -Press 'Restart to update'`. Then do the
   checks of step 7 above for the version, the Apps entry and the elevation.
7. Record rows 2 and 10 in the "After publication" table of the run.

### Withdrawing a bad release

Do this if a row after publication fails, or if users report that N breaks the update.

- **Do not use the pre-release flag for this.** The app reads GitHub pre-releases when "Receive
  beta updates" is on in Settings. Until the user changes that switch, it is on in a copy whose
  own version is a pre-release, and off in a stable copy (`UpdateChannel.ReceivesBetas`). Copies
  before 4.0.2-beta.1 have no switch: only their own version counts. A beta
  release is a pre-release already, so the flag changes nothing for these users. On a stable
  release, the flag hides N only from copies with the switch off; the others still find it.
- **Do not make the release a draft again.** Releases in this repository are immutable after
  publication, and GitHub refuses `gh release edit <tag> --draft=true` with "state cannot be
  changed when release is immutable" (tested on 2026-12-13 on `daqifi/homebrew-tap` with the same
  setting).
- **To withdraw N for all users,** the release owner deletes the release:
  `gh release delete <tag> --yes`. The app reads releases from the GitHub API with no token, so
  after the delete no copy finds N. **You cannot undo this.** The release files are gone, and
  GitHub never accepts the tag name again ("tag_name was used by an immutable release"), so N
  can never be published again. Ship the correction as N+1. Before you delete, keep a copy of the
  files if you want to examine them (`gh release download <tag>`). Leave the tag in place (do not
  add `--cleanup-tag`): it records which commit was shipped.
- **The other channels do not follow GitHub.** Tell the operator of `downloads.daqifi.com` about
  each withdrawal: the host keeps its copy of the MSI, and its operator recalls a version and
  changes `MIN_VERSION` and the downloads monitor. The Microsoft Store and WinGet install from
  that host: the Store keeps the version of its last submission, and a WinGet manifest stays until
  a pull request removes it. The Homebrew tap's daily `Bump cask` workflow moves the cask back to
  GitHub's latest release, because it compares the versions for equality; start it by hand to do
  it at once.
- **Check the result** from an affected N-1 copy, set up as in "After publication" (no
  `DAQIFI_UPDATE_FEED`). Press Check now in Settings → UPDATES. It must say "Up to date", not
  offer N.
- **Withdrawal stops new offers only.** A running N-1 copy that already downloaded N still shows
  "DAQiFi N is ready." with Restart to update. The button installs the package from the last
  check, with no new request to GitHub. The offer goes away only after the copy's next successful
  check: 30 s after start-up, every 6 hours, or Check now. Auto-apply at start-up is off
  (`Program.cs`), so a copy that closes without a restart does not install N. Tell users who see
  "N is ready" to press Check now in Settings → UPDATES before they restart: the offer must change
  to "Up to date". A check that fails (offline) keeps the offer.
- **Copies that already have N keep it.** Velopack does not install an older version over a newer
  one. Fix them with N+1.
- If N is a stable release that is already in winget-pkgs, also ask for its removal there.
  WinGet reads its own manifests, not the update feed, so they still list N.

### Afterwards

Stop the feed process, uninstall the test copies, and delete the test folder. Remove the user
variable: `[Environment]::SetEnvironmentVariable('DAQIFI_SENTRY_ENVIRONMENT', $null, 'User')`.
Record the run in the Results section above: the date, the versions, the machine and every row,
with the draft gate and the rows after publication in separate tables.
