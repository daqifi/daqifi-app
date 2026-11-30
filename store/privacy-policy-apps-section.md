# Proposed text for the apps section of daqifi.com/privacy-policy

The policy at https://daqifi.com/privacy-policy/ is the URL that Play, the App Store and the WinGet
manifest give. Its section "DAQiFi Mobile Applications" (read 2026-11-30) no longer matches the
app:

| The published section says | The app does |
|---|---|
| Crash reports are "anonymous" and "not linked to your identity" | Every report carries the same random installation ID (Sentry 7.1.0, global mode), and a report made while streaming carries the Nyquist serial number. Play declares Device or other IDs; the App Store answer is "linked" (see `apple-listing-copy.md`). |
| Android may request location permission | The app requests no location permission. |
| Android requests "Nearby devices" | The app does not request `NEARBY_WIFI_DEVICES`. It requests network and Wi-Fi state, Wi-Fi multicast, notifications, and a connected-device foreground service. |
| "No information about your network ... is recorded, transmitted, or shared" | Crash reports can contain the DAQiFi device's local IP address and port: the connection errors and warnings in `DaqifiStreamingDevice` and the manual-IP errors in `ConnectionDialogViewModel` log them, and log lines go to Sentry. |
| Reports contain no measurement data | An error message can contain one reading (`AbstractChannel.TryScale` logs the input that a scale expression rejected) or a file name the user typed (`StorageExportWriter` logs it when an export fails). Log messages go to Sentry. |
| Crash diagnostics are the only data sent | The installed Windows and Linux apps also check GitHub for updates (`AppUpdateViewModel`: 30 s after start, then every 6 hours; feed `GithubSource` for `daqifi/daqifi-app`). Velopack 1.3.39's `GitBase.GetReleaseFeed` lists the releases and downloads `releases.<channel>.json`; it sends no staging ID and no local version. The off switch (`MachinePolicy.DisableUpdates`) is a Windows registry policy only. |
| Covers "mobile applications" only | The Windows, macOS and Linux app sends the same crash reports, and the WinGet manifest points to this policy. |

Replace that section with the text below. It is a proposal: someone who owns the policy must
approve it (the serial-number sentence especially), and the site must be edited by hand. Issue #487
tracks the policy.

---

## DAQiFi Applications

The DAQiFi applications for Android, iOS, Windows, macOS and Linux are companions for DAQiFi
data-acquisition hardware. They communicate with your DAQiFi device over your local network or a
USB cable.

There are no user accounts, no ads and no tracking. DAQiFi operates no server that the
applications send your measurements to. The applications send data off your phone, tablet or
computer only for the error reports and, on Windows and Linux, the update checks described below.

**Measurement data.** Readings streamed from your DAQiFi device stay on your phone, tablet or
computer. If you save or export a recording, it is written where you choose. Recordings and data
streams are never uploaded to DAQiFi. The one exception is that an error report can contain a
single value, as described below.

**Crash diagnostics.** When an application has an error or crashes, it sends a report to our
error-reporting provider, Sentry, so that we can find and fix the defect. A report contains:

- the error, where in the application it occurred, and the application version;
- the error message and the application's recent log messages. These can include a value the
  application was working on when the error happened, such as one reading that it could not
  process, or text you entered, such as the name you gave an export file;
- the model and operating-system version of your phone, tablet or computer;
- a random identifier that the application creates when it first runs. It lets us see that
  several reports came from the same installation. It is not made from your name, account,
  phone number or advertising identifier. If the application cannot store it, Sentry makes it
  from a one-way hash of the computer's network hardware address or computer name instead;
- if a DAQiFi device is connected, that device's model, serial number and firmware version;
- if the error happened while connecting to a DAQiFi device, that device's address on your local
  network.

The applications also report that a session started and whether it ended normally or in a
crash, with the same identifier, so that we can tell how often crashes happen.

The applications are configured not to add your name, email address or IP address to a
report, and reports never contain a recording or a data stream. Text that you type, such as a file
name, is sent only when it is part of an error message, so do not put personal information in file
names if you want to keep it out of error reports. Because a report contains the installation
identifier, and can contain your DAQiFi device's serial number, reports from one installation can
be associated with each other, and a serial number could be matched to a purchase record. We use
the reports only to diagnose and fix defects, and we do not use them to identify you or to contact
you. Sentry processes them on our behalf and does not use them for advertising; Sentry's privacy
policy is at sentry.io/privacy. Uninstalling the application from a phone or tablet deletes the
identifier. To ask us to delete reports, contact us using the details below.

**Update checks (Windows and Linux).** When the desktop application is installed with its
installer (Windows) or as an AppImage (Linux), it checks for a new version about 30 seconds after
it starts and then every six hours while it runs. Each check is a request to GitHub, which hosts
the releases, and a download from GitHub when you choose to install an update. GitHub receives
the request and your IP address, as for any web request; the request contains no measurement data
and no identifier from the application. GitHub's privacy statement is at
docs.github.com/site-policy/privacy-policies/github-general-privacy-statement. On Windows, an
administrator can turn update checks off with a machine policy. The macOS, Android and iOS applications do not make these checks; app
stores update those.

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
