# Published source text of the apps section of daqifi.com/privacy-policy

The text below the line is the published section "DAQiFi Applications" of
https://daqifi.com/privacy-policy/. Play, the App Store and the WinGet manifest give this URL. On
2026-12-07 the live section and the text below had the same words.

This file is the source text. The site does not update from it: a person must edit the page by
hand. When the app starts to send, collect or ask for something new, change these together, in
the same change where possible:

1. This file, then the live page.
2. The Play Data safety answers (see `listing-copy.md`).
3. The Apple App Privacy answers (see `apple-listing-copy.md`).
4. The "Privacy" section of the repository `README.md`, and the PRIVACY paragraphs of the two
   listing copies.

Play and Apple compare the listing, their questionnaire and the policy. If they do not agree, a
review can stop the release. Issue #487 tracked the policy URL.

## What to change with the next edit of the page (2027-01-02)

After 4.3.0 the app sends less than the published text says: no serial number, no address of a device, and no
name of a profile, device or file (`Daqifi.Desktop.Common/Loggers/PrivateDetails.cs`). The published text stays true
for older versions. Change these lines together with the store answers, when a stable version after 4.3.0 is out:

| The published text | The new text |
|---|---|
| "These can include readings that the application rejected and names you entered, such as the names of profiles or export files;" | "These can include readings that the application rejected;" |
| "if a DAQiFi device is connected, that device's model, serial number and firmware version;" | "if a DAQiFi device is connected, that device's model and firmware version, how it is connected and how many channels are on;" |
| "the address on your local network of a DAQiFi device that the application recently connected to ..." (the whole point) | Remove it. |
| "Names that you give profiles or export files can appear in a report's recent diagnostic messages, so do not put personal information in them ..." (the sentence) | "The applications remove file and folder names, network addresses, serial numbers and the names of devices from a report before they send it. Versions up to 4.3.0 did not." |
| "Because a report contains the installation identifier, and can contain your DAQiFi device's serial number, reports from one installation can be associated with each other, and a serial number could be matched to a purchase record." | "Because a report contains the installation identifier, reports from one installation can be associated with each other." |
| "Apart from the DAQiFi device's local address in a crash report, no information about your network ..." | "No information about your network ..." |
| "To ask us to delete reports, contact us using the details below." | Add before it: "You can turn error reports off in the settings of the application. Then it sends none, and it deletes the reports that still wait for a network connection." Only when a stable version with the switch is out. |

These sentences are wrong for published versions too, so they do not need to wait:

| The published text | The new text |
|---|---|
| "**Update checks (Windows and Linux).** When the desktop application is installed with its installer (Windows) or as an AppImage (Linux), it checks ..." and "The macOS, Android and iOS applications do not check for application updates." | "**Update checks (Windows, macOS and Linux).** ... installed with its installer (Windows), from our download or Homebrew (macOS) or as an AppImage (Linux), it checks ..." and "The Android and iOS applications do not check for application updates." The macOS app checks too (`VelopackAppUpdateService`). |
| "Readings streamed from your DAQiFi device stay on your phone, tablet or computer." | Add after it: "If the backup of your phone or tablet is on (Google or iCloud), it may include the recordings and settings of the application, in your own account." |
| "Uninstalling the application from a phone or tablet deletes the identifier." | "Uninstalling the application from a phone or tablet deletes the identifier there. If that backup is on, it can bring the identifier back when you install the application again." |

The reason for the last two: the Android app leaves `android:allowBackup` out, and Android then permits the backup
(seen as `ALLOW_BACKUP` in `dumpsys package` on a Galaxy A16, versions 4.1.1 and 4.4.0). We keep it on, because it
can take the recordings to a new phone. Google's backup skips all data of the app when it is larger than 25 MB in
total, so one large recording keeps the small ones and the settings out too. On an iPhone, the user can leave single
apps out of iCloud. So no text may promise that a backup has the recordings. A real backup and restore was not tried, on Android or on an iPhone.

## Why the section was rewritten

On 2026-11-30 the section was "DAQiFi Mobile Applications". It did not agree with the app:

| The 2026-11-30 section said | The app does |
|---|---|
| Crash reports are "anonymous" and "not linked to your identity" | Every report carries the same random installation ID (Sentry 7.1.0, global mode), and a report made while streaming carries the Nyquist serial number. Play declares Device or other IDs; the App Store answer is "linked" (see `apple-listing-copy.md`). |
| Android may request location permission | The app requests no location permission. |
| Android requests "Nearby devices" | The app does not request `NEARBY_WIFI_DEVICES`. It requests network and Wi-Fi state, Wi-Fi multicast, notifications, and a connected-device foreground service. |
| "No information about your network ... is recorded, transmitted, or shared" | Crash reports can contain the DAQiFi device's local IP address and port: the connection errors and warnings in `DaqifiStreamingDevice` and the manual-IP errors in `ConnectionDialogViewModel` log them, and log lines go to Sentry. |
| Reports contain no measurement data | A report carries the recent log messages (Sentry breadcrumbs) as well as the error. They can contain several rejected readings (`AbstractChannel.TryScale` logs the input of each of the first rejected scale results), a profile name (`ProfilesPaneViewModel` adds "Profile activated: <name>" as a breadcrumb), and an export file name (`StorageExportWriter` logs it when an export fails). |
| Crash diagnostics are the only data sent | The installed Windows and Linux apps also check GitHub for updates (`AppUpdateViewModel`: 30 s after start, then every 6 hours; feed `GithubSource` for `daqifi/daqifi-app`). Velopack 1.3.39's `GitBase.GetReleaseFeed` lists the releases and downloads `releases.<channel>.json`; it sends no staging ID and no local version. The off switch (`MachinePolicy.DisableUpdates`) is a Windows registry policy only. When an update is offered, `GitHubReleaseNotes` also reads the release notes from api.github.com with the User-Agent `DAQiFi/<version>`. |
| (not mentioned) | The desktop app on Windows, macOS and Linux asks GitHub for the latest Nyquist firmware release while a device is connected (`DaqifiViewModel.UpdateUi` → `FirmwareUpdateCoordinator.RefreshFirmwareUpdatesAsync` → `GitHubFirmwareDownloadService`), and downloads firmware from GitHub when the user updates a device. The mobile apps do not. |
| Covers "mobile applications" only | The Windows, macOS and Linux app sends the same crash reports, and the WinGet manifest points to this policy. |

The text below replaced that section (daqifi-wp#28). It is live since 2026-12-01.

---

## DAQiFi Applications

The DAQiFi applications for Android, iOS, Windows, macOS and Linux are companions for DAQiFi
data-acquisition hardware. They communicate with your DAQiFi device over your local network or,
on Android and on a computer, a USB cable.

There are no user accounts, no ads and no tracking. DAQiFi operates no server that the
applications send your measurements to. The applications send data off your phone, tablet or
computer only for the error reports, the desktop update checks and the desktop firmware checks
described below.

**Measurement data.** Readings streamed from your DAQiFi device stay on your phone, tablet or
computer. If you save or export a recording, it is written where you choose. Recordings and data
streams are never uploaded to DAQiFi. Error reports are the one exception: as described below,
they can include readings that the application rejected.

**Crash diagnostics.** When an application has an error or crashes, it sends a report to our
error-reporting provider, Sentry, so that we can find and fix the defect. A report contains:

- the error, where in the application it occurred, and the application version;
- the error message and the application's recent diagnostic messages. These can include
  readings that the application rejected and names you entered, such as the names of profiles
  or export files;
- the model and operating-system version of your phone, tablet or computer;
- a random identifier that the application creates when it first runs. It lets us see that
  several reports came from the same installation. It is not made from your name, account,
  phone number or advertising identifier. If the application cannot store it, Sentry makes it
  from a one-way hash of the computer's network hardware address or computer name instead;
- if a DAQiFi device is connected, that device's model, serial number and firmware version;
- the address on your local network of a DAQiFi device that the application recently
  connected to or failed to connect to, because connection messages are among the recent
  diagnostic messages.

The applications also report that a session started and whether it ended normally or in a
crash, with the same identifier, so that we can tell how often crashes happen.

The applications are configured not to add your name, email address or IP address to a
report, and reports never contain a recording or a data stream. Names that you give profiles or
export files can appear in a report's recent diagnostic messages, so do not put personal
information in them if you want to keep it out of error reports. Because a report contains the
installation identifier, and can contain your DAQiFi device's serial number, reports from one
installation can be associated with each other, and a serial number could be matched to a
purchase record. We use
the reports only to diagnose and fix defects, and we do not use them to identify you or to contact
you. Sentry processes them on our behalf and does not use them for advertising; Sentry's privacy
policy is at sentry.io/privacy. Uninstalling the application from a phone or tablet deletes the
identifier. To ask us to delete reports, contact us using the details below.

**Update checks (Windows and Linux).** When the desktop application is installed with its
installer (Windows) or as an AppImage (Linux), it checks for a new version about 30 seconds after
it starts and then every six hours while it runs. Each check is a request to GitHub, which hosts
the releases. When a new version is found, the application also reads its release notes from
GitHub, and it downloads the update from GitHub when you choose to install it. GitHub receives
each request and your IP address, as for any web request. The requests contain the application's
version in a standard header, but no measurement data and no identifier from the application.
GitHub's privacy statement is at
docs.github.com/site-policy/privacy-policies/github-general-privacy-statement. On Windows, an
administrator can turn update checks off with a machine policy. The macOS, Android and iOS
applications do not check for application updates.

**Firmware checks (Windows, macOS and Linux).** While a DAQiFi device is connected, the desktop
application also asks GitHub for the latest Nyquist firmware release, so that it can tell you
when your device's firmware is out of date. It downloads firmware from GitHub only when you choose
to update a device. As with update checks, GitHub receives the request and your IP address, and
the request contains no measurement data. The Android and iOS applications do not check for
firmware.

**Permissions.** The applications ask only for what they need to find and talk to your DAQiFi
device:

- *Android:* network and Wi-Fi state and Wi-Fi multicast, to find DAQiFi devices on your network;
  a foreground service and a notification, so that streaming continues while the app is in the
  background and you can see that it is running. The Android application does not request
  location permission.
- *iOS:* local network, to find and connect to DAQiFi devices on your network.

Apart from the DAQiFi device's local address in a crash report, no information about your
network, or about other devices on it, is sent anywhere.

Questions about privacy in the DAQiFi applications: contact DAQiFi, LLC at 1-800-251-1024 or via
daqifi.com/contact-us.
