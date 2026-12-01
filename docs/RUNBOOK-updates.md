# Runbook: testing the self-update from one release to the next (#352)

The app updates itself with Velopack. A broken update path looks like "no new version yet" until
a user is left on an old build, and a bad update can remove the working app from a PC that
nobody watches. This runbook is the test to repeat before a release is published: the normal
update, and the ways it can fail.

Each run uses two real releases: **N-1** (installed first) and **N** (the update). Test N while it
is still a **draft**, through a local feed, and publish it only when the Windows rows pass. Then
repeat the GitHub row once N is published.

## Results

### 2026-11-30: v4.0.0-beta.1 → v4.0.0-beta.2

Test machine: Parallels Windows 11 ARM64 VM (the app runs under x64 emulation). Controls pressed
through UI Automation (`tools/update-test/windows/uia.ps1`).

| # | Test | Per-user install | Machine install |
|---|---|---|---|
| 1 | N-1 finds N, about 30 s after start | Pass | Pass |
| 2 | Release notes of N in Settings → UPDATES | Pass after publishing ("Release notes unavailable" while N is a draft, as expected) | Same |
| 3 | Download, size and SHA-256 | Pass (80,745,361 bytes) | Pass; the package goes to the user's `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 4 | Elevation | Not needed | The app says "Installing needs administrator permission. Windows will ask when DAQiFi restarts.", then UAC |
| 5 | Restart to update relaunches as N | Pass | Pass, and the relaunched app is **not** elevated |
| 6 | Apps entry DisplayVersion is N | Pass | Pass |
| 7 | Data folder `%LOCALAPPDATA%\DAQiFi` kept | Pass | Pass |
| 8 | Uninstall after the self-update | Pass | Pass, but 83 MB stay in `%LOCALAPPDATA%\Daqifi.App` (#747) |
| 9 | Sentry release after the update | Pass: Sentry has release `4.0.0-beta.2+41d73561`, which only a running copy can create (no CI step creates releases) | — |
| 10 | The same update from the published GitHub release, no local feed | Pass (download about 1 minute) | Not repeated |
| 11 | **Offline** (all HTTP and HTTPS through a dead proxy) | Pass: no dialog, "Couldn't check for updates." + Check now, one warning per check (no retry storm), no Sentry report queued | Not repeated |
| 12 | **Connection drops** at 20 MB of 80 MB | Pass: Velopack retries once, then "Couldn't download the update." + Try again; no partial file kept; N-1 still installed and running. Try again with a good feed installs N. | Not repeated |
| 13 | **Corrupt package** (full length, 64 KB changed) | Pass: `ChecksumFailedException: SHA256 doesn't match`; partial file deleted; N-1 unchanged | Not repeated |
| 14 | **A DLL locked** by another process (like an antivirus scan) during Restart to update | Pass: Velopack retries for about 10 s, gives up ("one or more running processes prevented it"), and **relaunches N-1**. The app then says "DAQiFi 4.0.0-beta.2 wasn't installed." + Try again. | Not repeated |
| 15 | **The manifest `current\sq.version` locked** during Restart to update | **Partial**: the update stops after about 2 s ("Manifest file does not exist or is not readable") and Velopack does **not** relaunch anything, so DAQiFi stays closed. The installed N-1 is unchanged and starts normally; the app then says "wasn't installed" + Try again, and Try again installs N. | Not repeated |
| 16 | **A second copy running** | Pass: the app holds the restart ("Restart when other copies of DAQiFi on this PC are closed."). With the other copy closed, Restart to update installs N. The message does not change when the other copy closes, but the button works. | Not repeated |

No Sentry issue was created for either release during these tests (checked for the last 24 h).
Row 15 is an artificial lock on Velopack's own manifest; a real one would have to last longer than
Velopack's three retries.

### Not tested yet

- **Disk full** during the download.
- **Skipping versions** (N-3 → N): there are only two Velopack releases so far.
- **The restart gates on real hardware:** a restart must not occur during a logging session or a
  firmware update. Unit tests cover the gates; a run with a Nyquist connected in the VM does not
  exist yet.
- **macOS:** no updater until notarisation (#350).
- **Linux:** each release run of `linux-appimage.yml` applies the new package over an older
  AppImage ("Update the AppImage from an older version"). A real desktop update from N-1 has not
  been done.
- The machine install for rows 11 to 16.

## How to run it (Windows)

### Set-up, once per run

1. Use the Parallels "Windows 11" VM (`prlctl exec "Windows 11" --current-user …` runs as the
   logged-in user; see the notes in `docs/RUNBOOK-macos-ios.md` for the VM). Run `prlctl resume
   "Windows 11"` before each call, because the VM pauses when it is idle.
2. Make a folder `%USERPROFILE%\daqifi-update-test` in the VM, and copy into it:
   - the N-1 MSI from its GitHub release;
   - into `feed\`: `releases.win.json`, `RELEASES` and `Daqifi.App-<N>-full.nupkg` from the N
     release (a draft is fine: `gh release download <tag> --pattern …` works for drafts);
   - `tools/update-test/windows/faultfeed.ps1` and `uia.ps1` from this repository.
3. Check the hashes of the copied files against the release asset digests.
4. Start the feed, hidden: `Start-Process powershell -WindowStyle Hidden -ArgumentList
   '-NoProfile','-ExecutionPolicy','Bypass','-File','<folder>\faultfeed.ps1'`. Set the mode with
   `Set-Content <folder>\mode.txt ok` (or `truncate`, `corrupt`).

### The normal update (rows 1 to 8)

1. Install N-1 for the current user: `msiexec /i <N-1 msi> /qn`. For the machine install, run
   the same with `ALLUSERS=1` as SYSTEM (`prlctl exec` without `--current-user`).
2. Put a marker file in `%LOCALAPPDATA%\DAQiFi`.
3. Start N-1 with the local feed: `$env:DAQIFI_UPDATE_FEED='http://127.0.0.1:8765/';
   Start-Process "<install folder>\DAQiFi.exe"`. (`prlctl exec … start ""` can hang: run it in a
   subshell and kill the `prlctl` call after about 15 s.)
4. Wait 40 s. Then `uia.ps1 -Press Settings`, `uia.ps1 -Press 'Download update'`, wait for
   "is ready", and `uia.ps1 -Press 'Restart to update'`.
5. For the machine install, a person must click Yes on the UAC prompt. Open the VM window first
   (`open "~/Parallels/Windows 11.pvm"`), because Parallels can run with no window.
6. Check: the window title is `DAQiFi v<N>`; `current\sq.version` says N; the Apps entry
   (`MSI:Daqifi.App` under HKCU or HKLM) says N; the marker is still there; the relaunched process
   is not elevated (read `TokenElevation` from the process token).
7. Uninstall with the Apps entry's quiet command and check that only the data folder stays.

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

### Afterwards

Stop the feed process, uninstall the test copies, and delete the test folder. Record the run in
the Results section above: the date, the versions, the machine and every row.
