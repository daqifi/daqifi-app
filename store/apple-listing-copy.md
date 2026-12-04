# App Store listing copy — DAQiFi (iOS and iPadOS)

Paste-ready text for App Store Connect. Adapted from `listing-copy.md` (the Play listing). The
character counts were checked with a script against Apple's limits.

Bundle ID `com.daqifi.app`, team PBN4Y99PQ2, SKU `daqifi-app`, Apple ID 6841559442. The app record
was created on 2026-12-01 (the Free Apps Agreement is enough for a free app). Entered from this
file on that day: App Information (subtitle, categories, content rights, age rating 4+), price
Free in 174 countries (all except China mainland, see below), App Privacy (published), and the
4.0.0 version text with "Sign-in required" off. Not entered yet: the screenshots, and the App
Review contact and notes. App Store Connect turned on "iPhone and iPad Apps on Apple Silicon Macs"
and "Apple Vision Pro" availability by default; neither has been tested.

China mainland was removed from availability on 2026-12-01. App Store Connect's App Compliance
page lists a Security Assessment and an AI-generated content declaration for China mainland, and
Apple asks for an ICP filing number where it applies. Apple makes the first two conditional on
regulated features. Nobody has reviewed which of the three apply to this app (it has no feature
that is known to need the AI declaration). Do that review before China mainland is added back.

Russia and Belarus were removed from availability on 2026-12-04, to match the Google Play
listing, which does not include them. The app is now available in 172 countries or regions.

## Submit only a build with the multicast entitlement

Device discovery on a real iPhone needs `com.apple.developer.networking.multicast`
(`apple-multicast-entitlement-request.md`, daqifi-app#104). **Apple granted it (seen
2026-12-04).** `Daqifi.Avalonia.iOS/Entitlements.plist` carries it for device builds. Version
4.0.0 build 1 (2026-12-01) was built without it, so only "connect by IP address" works in that
build. The description below says devices are found automatically. Submit only a build that
carries the entitlement (4.0.2 or later), and check on a real iPhone that discovery finds a
device before you send it for review.

## App information

| Field | Value | Limit |
|---|---|---|
| Name | `DAQiFi` | 6 / 30 |
| Subtitle | `Live data from DAQiFi devices` | 29 / 30 |
| Primary category | Utilities | |
| Secondary category | Productivity | |
| Support URL | `https://daqifi.com/contact` | |
| Marketing URL | `https://daqifi.com` | |
| Privacy policy URL | `https://daqifi.com/privacy-policy/` (the same URL Play has) | |
| Copyright | `2026 DAQiFi, LLC` | |
| Price | Free, in every country or region except China mainland | |

## Promotional text (170 max)

```
Connect your iPhone or iPad to a DAQiFi Nyquist over Wi-Fi, choose your channels, and watch your signals live.
```
`110 / 170`

## Keywords (100 max, comma separated, no spaces needed)

```
data acquisition,DAQ,Nyquist,sensor,voltage,analog,logger,measurement,oscilloscope,CSV,Wi-Fi
```
`92 / 100`

## Description (4000 max)

```
DAQiFi turns your iPhone or iPad into a front end for DAQiFi Nyquist wireless
data-acquisition hardware. Connect over Wi-Fi, configure your channels, watch
signals live, and save recordings on your device.

REQUIRES DAQiFi HARDWARE
This app is a companion for DAQiFi Nyquist devices. It is not a standalone
measurement tool and does nothing useful without a Nyquist on your network.
Hardware is available at daqifi.com.

DISCOVER AND CONNECT
• Nyquist devices on your Wi-Fi network are found automatically
• Or join the device's own DAQiFi-XXXX access point and connect directly,
  with no router involved
• Manual IP entry for fixed-address setups

CONFIGURE YOUR CHANNELS
• Enable and disable analog input channels individually
• Set sample frequency
• Per-channel scaling
• Digital I/O configuration

SEE YOUR DATA
• Live plotting while the device streams
• Numeric readouts for every enabled channel
• Plot several channels together, or focus on one

RECORD
• Save streamed data on your device as a session
• Export sessions as CSV to a location you choose in Files, ready to share
  or open on a computer

PRIVACY
Your recordings stay on your iPhone or iPad. There are no accounts, no
ads and no tracking. When the app has an error, it sends a report to our
error-reporting provider so we can find and fix the defect. A report
carries a random ID for this installation and, if a DAQiFi device is
connected, its serial number. The app does not add your name, email
address or IP address. A report also includes the app's recent diagnostic
messages, which can contain readings it rejected and names you gave
profiles or export files.

SUPPORTED DEVICES
Nyquist 1 (16 analog inputs, 16 digital I/O). Nyquist 2 and 3 share the same
protocol family.

OPEN SOURCE
This app is open source under the MIT License. Read or build the code yourself
at github.com/daqifi/daqifi-app.

Questions or problems: daqifi.com/contact
```
`1917 / 4000`

### What changed from the Play copy

- "Android phone" became "iPhone or iPad".
- **"Acquisition keeps running when you switch away from the app" is removed.** It is true on
  Android, where a foreground service holds the connection. The iOS app has no
  `UIBackgroundModes` in `Info.plist`, so iOS suspends it and the stream stops when the app leaves
  the screen. Do not restore this line unless the iOS head gets a supported background mode.
- "Save streamed data to your phone as CSV" became a session that is exported to Files, which is
  how the iOS export works (Export all, PR #603).

## App Privacy (the "nutrition label")

Keep this consistent with Play's Data safety answers (Crash logs, Diagnostics, Device or other
IDs) and the privacy policy. The purposes differ on purpose: Apple's **App Functionality**
includes minimizing app crashes, while Play puts diagnosing crashes under **Analytics**.

| Question | Answer |
|---|---|
| Do you or your third-party partners collect data from this app? | Yes |
| Data types | **Diagnostics → Crash Data**, **Diagnostics → Other Diagnostic Data** (Sentry crash reports and session health; `AutoSessionTracking = true`) and **Identifiers → Device ID** (Sentry's installation ID, see below) |
| Linked to the user's identity? | **Yes, for all three.** Apple counts data as linked when it is tied to the user through their device or other details. Every crash report and session update carries the same installation ID, and a crash report made while streaming also carries the connected Nyquist's serial number (`MobileShellViewModel` → `AppLogger.SetDeviceContext`), which DAQiFi can match to an order. The app adds no name, email or IP address (`SendDefaultPii = false`; account names are scrubbed from events and breadcrumbs in `AppLogger`), but names a user typed can appear in log messages (see below). |
| Used for tracking? | No |
| Purpose | App Functionality |

A report includes the recent log messages (Sentry breadcrumbs) as well as the error. They can
contain rejected readings (`AbstractChannel.TryScale` logs the input of each of the first scale
results it rejects), a profile name (`ProfilesPaneViewModel` adds "Profile activated: <name>"), and
an export file name (`StorageExportWriter` logs it when an export fails). These are collected
only as part of a diagnostic report, so they are declared under **Other Diagnostic Data**, and
the description says that they can occur instead of promising that a report never contains a
reading.

All other data types: not collected. There is no account, no location, no contacts, no
identifiers for advertising.

**Why Device ID is declared.** Sentry 7.1.0 makes a random installation ID and keeps it in the
app's storage. It sends this ID with each session update (the `did` field) and, because
`AppLogger` sets `IsGlobalModeEnabled = true`, as the user ID on every crash event
(`GlobalRootScopeIntegration` sets `scope.User.Id ??= options.InstallationId`).
`SendDefaultPii = false` does not stop this. The ID lets Sentry see that two reports came from
the same installation, so it is an identifier and must be declared. It is not used for tracking
and it is not shared. Not sending it was considered and rejected on 2026-11-30: the app would
have to clear the user ID in `BeforeSend`, turn off `AutoSessionTracking` (which removes the
crash-free-session numbers) and drop the Nyquist serial number from crash reports. So the data
is declared as linked, and the description and privacy policy describe the ID instead of
calling the reports anonymous.

Play's Data safety form says the same since 2026-11-30: **Device or other IDs**, collected, not
shared, not ephemeral, required, purpose Analytics. That matches Play's Crash logs and Diagnostics
answers, because Play's definition of Analytics includes diagnosing crashes. See
`store/listing-copy.md`.

## Age rating

Answer **None / No** to every content question. The result is 4+. The app has no web view, no
user-generated content, no chat and no purchases.

## Export compliance

The app uses only standard HTTPS (Sentry) and the operating system's encryption. That is exempt.
`Daqifi.Avalonia.iOS/Info.plist` already declares `ITSAppUsesNonExemptEncryption` = `false`
(PR #745), so App Store Connect does not ask the export question on upload. Do not add the key
again. Before an upload, check its value in the packaged app, as the runbook's "Building the App
Store IPA" section in `docs/RUNBOOK-macos-ios.md` describes. If the app or a dependency changes
how it uses encryption, answer App Store Connect's encryption questions again before that release.
Whether the key stays `false`, and which documents (if any) are needed, depends on whether the use
is exempt, the algorithm, and the countries the app is sold in; see Apple's
[export compliance documentation](https://developer.apple.com/help/app-store-connect/reference/app-information/export-compliance-documentation-for-encryption/).

## Screenshots

In `store/ios/`. Taken on 2026-11-29 in the iOS 26 simulators, connected over Wi-Fi to the
bench Nyquist (fw 3.9.1) running its built-in sine test pattern
(`SYSTem:STReam:TEST:PATtern 6`, set back to `0` after). The status bar was set to 9:41, full
battery, with `xcrun simctl status_bar … override`.

**The Live Graph and connected screenshots show the layout from PR #742** (a 4.0.0 Release
build of its commit `034bfc9e`), which makes the Live Graph fill the iPad width and height.
#742 was merged on 2026-11-30 as `59735373`. Its only later commit (`8faefc73`) re-recorded the
macOS visual baselines and did not change the app, so these screenshots match `main`. The build
that goes to review must be from `main` at or after that commit. The two Channels screenshots
were taken with `main` before #742; that PR does not change the Channels tab.

| File | Size | Apple slot |
|---|---|---|
| `iphone-69-01-live-graph.png` | 1320 × 2868 | iPhone 6.9" — hero: three channels, phase-shifted sines, 100 Hz |
| `iphone-69-02-connected.png` | 1320 × 2868 | iPhone 6.9" — connected, rate and channel picker |
| `iphone-69-03-live-graph-detail.png` | 1320 × 2868 | iPhone 6.9" — the plot a few seconds later, more cycles |
| `iphone-69-04-channels.png` | 1320 × 2868 | iPhone 6.9" — Channels tab with live voltages |
| `ipad-13-01-live-graph.png` | 2064 × 2752 | iPad 13" — live graph |
| `ipad-13-02-connected.png` | 2064 × 2752 | iPad 13" — connected, channel picker |
| `ipad-13-03-channels.png` | 2064 × 2752 | iPad 13" — Channels tab |

Notes:

- The live graph keeps the whole stream on screen, so after about 20 s the sines become a solid
  band. Take the hero shot 3–5 s after Start streaming.
- Over Wi-Fi from the simulator, a dropped packet shows as a vertical jump in all three traces.
  Take a burst of frames (`xcrun simctl io … screenshot` once a second) and keep one with no
  jump.
- No discovery screenshot: the simulator scan did not find the board (its UDP discovery reply was
  also missing from the Mac at that time, while TCP worked), so the shots were taken after
  "connect by IP address".

## Signing (for the TestFlight build)

Done 2026-11-29 by an Admin, without the Account Holder:

- **Apple Distribution certificate** "Apple Distribution: DAQiFi, LLC (PBN4Y99PQ2)", ID
  `WUV9V62U6W`, expires 2027-11-29. Its private key was made on the build Mac and is in
  `~/.daqifi-signing/` and the login keychain. Back up `apple-distribution.p12` (password in
  `apple-distribution.p12.pw`) to the DAQiFi TrueNAS share next to the Android upload key.
- **App Store provisioning profile** "DAQiFi App Store", for `com.daqifi.app`, expires
  2027-11-29. Installed in `~/Library/MobileDevice/Provisioning Profiles/` (a copy is in
  `~/.daqifi-signing/`). Apple granted the multicast entitlement before 2026-12-04, and on that
  day Multicast Networking was turned on for the App ID and the profile was regenerated with it
  (new UUID `cbbef4e5-2624-40f5-b924-e1fc3e3f511e`). The first profile, UUID
  `25106182-c6b1-4dd3-ae70-d0bbbf312f4e`, does not carry the entitlement and Apple now marks it
  Invalid.
- The team also has an older "iOS Distribution" certificate made by the Account Holder (expires
  2027-04-15). Its key is not on the build Mac.
