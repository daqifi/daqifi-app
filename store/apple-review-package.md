# App Review package — DAQiFi (iOS and iPadOS)

What App Review needs to review the app, and the order to do it in. The app has no demo mode and
no account, and it does nothing useful without a DAQiFi Nyquist on the same Wi-Fi network. A
reviewer does not have a Nyquist. Without the information below, the most probable result is a
rejection under guideline 2.1 (the reviewer cannot test the app).

Apple's rules for this case (read on 2026-12-01):

- "Provide information for a complete review"
  (developer.apple.com/help/app-review/before-submitting-for-review/complete-review/) says that an
  app with required hardware must provide a video, not a screen recording, that shows the app on
  a physical Apple device as it pairs and interacts with the hardware. The same page asks for the
  device models and OS versions that you tested on, and says incomplete submissions are rejected.
- The App Review page (developer.apple.com/distribute/app-review/) says to be prepared to provide
  a demo video or the hardware when features need specific hardware.
- The Notes field holds up to 4000 bytes.

```mermaid
flowchart TD
  E[Multicast entitlement approved<br/>build 4.0.2 1 carries it] --> V[Demo video filmed<br/>iPhone 17 Pro, 2026-12-08]
  P[Privacy policy update published<br/>2026-12-01] --> S
  V --> F[Notes filled<br/>to match the video]
  F --> S[App Review Information entered<br/>video attached]
  Sh[Screenshots uploaded<br/>4 iPhone, 3 iPad] --> S
  S --> R[Submitted for review<br/>2026-12-09, manual release]
  R --> A[Approved<br/>Pending Developer Release]
  A --> L[Released by hand<br/>live 2026-12-11]
```

## Result

| | |
|---|---|
| Review | Approved on the first submission. No rejection under guideline 2.1. |
| Released | 2026-12-11, by hand ("Release This Version"), in 172 countries or regions |
| Product page | <https://apps.apple.com/us/app/daqifi/id6841559442> (4.0.2, iOS 15 or later, iPhone and iPad, Utilities, 4+) |
| Seller | `DAQiFi, LLC` (correct) |
| Developer | **TruuMe** (not correct) |

**The developer name is wrong, and only Apple can change it.** The line under the app name, the
"Developer" field, the developer page link and the App Privacy section all say "TruuMe". App Store
Connect sets the developer name once, from the account's first app (TruuMe, not published), and
has no field to change it. The Account Holder asked Apple Support to change it before the release.
Ask Apple Support again, with the product page link, to change the developer name to DAQiFi. The
seller name comes from the legal entity in the membership details, so it is already correct.

## Before you submit

| # | Item | Why | State on 2026-12-09 |
|---|---|---|---|
| 1 | The multicast entitlement is approved, and the build that goes to review carries it (`apple-multicast-entitlement-request.md`, daqifi-app#104). | Without it, "Scan for devices" finds nothing on a real iPhone. The video must show the scan, and the notes and the description say that the app finds devices. | Approved. Build 4.0.2 (1) carries it. On 2026-12-05 the scan on a physical iPhone found two Nyquist devices in about 3 seconds. |
| 2 | The privacy policy update is published (daqifi-wp#28). | Before the update, the live policy called an error report "anonymous". The App Privacy answers and the description say that a report carries an installation ID and, when a device is connected, its serial number. Guideline 5.1.1 requires the privacy policy to identify the data that the app collects. | Done: the live policy describes the installation ID and the serial number since 2026-12-01 (checked on the page). |
| 3 | The screenshots in `store/ios/` are uploaded. | A version without screenshots cannot be submitted. | Done on 2026-12-09: 4 iPhone and 3 iPad screenshots. App Store Connect's iPhone slot now takes only the 6.1-inch and 6.3-inch sizes (for example 1206 x 2622). The 6.9-inch files in `store/ios/` were scaled to 1206 x 2622 for the upload (`ffmpeg -i in.png -vf scale=1206:2622:flags=lanczos -pix_fmt rgb24 out.png`). The iPad files were uploaded without change. |
| 4 | The build is from `main` with the iOS 15 minimum (daqifi-app#750) and the Live Graph layout (daqifi-app#742). | Earlier builds are refused at upload (ITMS-90475) or do not match the screenshots. | Done. Build 4.0.2 (1) was submitted. |
| 5 | Decide about "iPhone and iPad Apps on Apple Silicon Macs" and "Apple Vision Pro" availability. | App Store Connect turned both on by default. Nobody has run the app on either. | Decided on 2026-12-09: Apple Silicon Macs on (the team uses Apple silicon Macs), Apple Vision Pro off. |
| 6 | Fill the placeholders in the notes (the `[...]` text). | The notes must name the video's iPhone, the firmware and the tested devices. | Done on 2026-12-09. The notes below are the submitted text. |

## App Review Information fields

| Field | Value |
|---|---|
| Sign-in required | Off (set on 2026-12-01). There is no account. |
| Contact first and last name, phone, email | A person who can answer App Review's messages and calls quickly during the review. Write the phone number with the plus sign and the country code. Enter these only in App Store Connect: this repository is public. |
| Notes | The text below. |
| Attachment | The demo video (see "Demo video"). |
| App Store version release | Manually release this version. After approval, release the version by hand. |

## Notes (as submitted)

This is the text that was submitted with 4.0.2 (1) on 2026-12-09. It is 3340 bytes, under the
4000-byte limit. It is plain ASCII, so the byte count is the character count. For a new version,
change "DEMO VIDEO" if the video changes, and change "TESTED ON" to the devices that you tested.

```text
DAQiFi is the companion app for DAQiFi Nyquist data-acquisition hardware. A Nyquist is a battery-powered measurement instrument with analog and digital inputs. The app connects to it over the local Wi-Fi network. Without a Nyquist on the same network, the app cannot read data, and a new installation shows empty screens.

BUSINESS MODEL
The app is free, with no in-app purchases, subscriptions or ads. It is a companion for Nyquist hardware, which customers buy separately from DAQiFi (daqifi.com). There is no account and no sign-in.

REGIONS
The app has the same features and content in all regions. It is not offered in China mainland.

DEMO VIDEO
The attached video was filmed with a camera, so the iPhone and the Nyquist are both in the frame. It shows the app on a physical iPhone 17 Pro (iOS 27.2.1) and a Nyquist 1 (firmware 3.9.1). The scan has found two Nyquist devices, and the list shows them. The user taps one to connect (step 2 below), selects AI0 at 100 Hz and taps "Start streaming" (step 3). A potentiometer is connected to AI0. When the user turns it, the AI0 trace follows it. Then the user stops the stream, sets 1000 Hz and streams again.

HOW TO USE THE APP WITH A DEVICE
1. Live Graph tab: tap "Scan for devices". The first time, iOS asks for Local Network access. The app needs it to find the device. Each Nyquist on the network appears in a list.
2. Tap a device to connect. Or type the device's IP address under "Or connect by IP" and tap Connect.
3. Set "Rate (Hz)", select the channels to stream, and tap "Start streaming". The graph shows the live signals.
4. To record: tap "Stop streaming". Turn on "Record to APP LOGS" (it shows only while the app is connected and not streaming), tap "Start recording", then tap "Stop recording". The Logged Data tab lists the recorded session. "Export" saves it as a CSV file to a location that you select in Files.
5. Channels tab: turn channels on or off, name them, and set digital outputs. Profiles tab: save and restore a device and channel configuration.

WHAT YOU SEE WITHOUT A DEVICE
This is the expected behavior and not a defect:
- A scan stops after 30 seconds with "No DAQiFi device found on this WiFi network."
- Channels shows "No device connected".
- On a new installation, Logged Data and Profiles are empty. Sessions and profiles that were saved earlier stay available without a device, and a saved session can be exported.
- Settings (CSV delimiter), Notifications and Help (opens the user guide on github.com) work.

NETWORK USE
The app uses the multicast networking entitlement only to find devices. While the user scans, it sends a short UDP broadcast query to port 30303 on the local subnet, and repeats it about every 4.5 seconds. A scan stops after 30 seconds, when the user taps Stop, when the app connects, or when the app goes to the background. All other device traffic is unicast TCP to the device that the user selected (port 9760 by default).

DATA
Recordings stay on the device. There are no accounts, ads or tracking. When the app has an error, it sends an error report to our error-reporting provider (Sentry). The privacy policy describes it.

TESTED ON
iPhone 17 Pro, iOS 27.2.1 (physical device, with a Nyquist 1, firmware 3.9.1). The iPad layout was checked in the iOS Simulator (iPad 13-inch).

Open source (MIT): github.com/daqifi/daqifi-app
```

The notes were checked against the app on 2026-12-01: the button and tab names, the 30-second
scan limit, the 4.5-second repeat of the query and the scan's message (`MobileShellViewModel`), the Help link (`MobileMainView`), the export
to Files (`LoggedSessionsMobileView`), and the empty screens of a new installation in the iOS
simulator with no device on the network. The "NETWORK USE" paragraph must agree with
`apple-multicast-entitlement-request.md`. Change both together.

## Demo video

### The submitted video

The video that was attached to 4.0.2 (1) is 60 seconds, 720 x 1280, filmed with a camera on
2026-12-08 on an iPhone 17 Pro with iOS 27.2.1 and a Nyquist 1 with firmware 3.9.1. It shows:

| Seconds | On camera |
|---|---|
| 0 to 6 | The scan list shows two Nyquist devices. The user taps one, and the app connects. |
| 8 to 18 | The user selects only AI0 at 100 Hz and taps "Start streaming". |
| 20 to 38 | The user turns a potentiometer on AI0. The AI0 trace follows it. |
| 38 to 58 | The user stops the stream, sets 1000 Hz and streams again. |

It does not show the tap on "Scan for devices", the Local Network prompt, recording or export.
The notes say only what the video shows. The file is not in this repository, because the
repository is public and the video shows a person. Keep it with the other private store assets.
If you film again, use the shot list below.

### What Apple asks for

A video, not a screen recording, of the app on a physical iPhone or iPad as it pairs and interacts
with the hardware. Apple's pages give no length, resolution or file format.

### Set-up

- A Nyquist 1 on the bench, charged and on, with a known firmware version. Write the version in
  the notes.
- The iPhone on the same Wi-Fi network as the Nyquist. Use a build that carries the multicast
  entitlement (item 1 above). Delete the app first and install it again, so that the Local Network
  prompt appears on camera.
- A real signal on one analog input that you can change on camera, for example a 1.5 V cell
  that you connect to AI0 and ground and then disconnect, or a potentiometer across that cell with
  its wiper on AI0. Do not use the firmware test pattern: the video must show the app reading the
  hardware.
- A second phone or a camera on a stand. Film the iPhone screen and the Nyquist in one frame.
  Turn off auto-brightness on the iPhone and turn its brightness up, so that the screen is
  readable on camera.

### Shot list

Film it as one continuous take if possible. If you must cut, cut only between scenes, never in the
middle of a step.

| Scene | On camera | Seconds |
|---|---|---|
| 1 | The Nyquist on, and the iPhone's Settings > Wi-Fi with the network name. | 10 |
| 2 | Open DAQiFi. Tap "Scan for devices". The Local Network prompt appears: tap Allow. The Nyquist appears in the list. | 20 |
| 3 | Tap the Nyquist. The device bar shows its name. | 10 |
| 4 | Set "Rate (Hz)", select AI0 and one or two more channels, and tap "Start streaming". | 15 |
| 5 | Change the signal on AI0 (turn the potentiometer, or connect and disconnect the cell). The AI0 trace follows it. | 20 |
| 6 | While the stream runs, open the Channels tab. Change the signal again: the AI0 voltage follows it. Go back to Live Graph. | 15 |
| 7 | Tap "Stop streaming". Turn on "Record to APP LOGS", tap "Start recording", change the signal again for about 10 s, then tap "Stop recording". "Stop recording" also stops the stream. | 25 |
| 8 | Logged Data tab: the new session. Tap Export, select a folder in Files, save. Open the CSV in Files. | 30 |
| 9 | Live Graph tab: tap DISCONNECT. | 5 |

About 2.5 minutes in total.

### Do it again if

- The trace jumps in all channels at the same time (a dropped Wi-Fi packet). It looks like a
  defect.
- The screen is not readable in the video, or the device is out of the frame when the trace
  changes.
- The scan does not find the device and you must use "connect by IP". The notes say that the scan
  finds it.

### File and delivery

Export as MP4 (H.264), 1080p. Attach it in App Review Information. A developer on Apple's forums
reports that an attachment must be uploaded again for each new version, and that a direct link to
the video file also works. Keep the original file with the other store assets, so that it is
available for each version.

## Open decision

Apple's App Review page also allows providing the hardware. Whether DAQiFi lends App Review a
Nyquist if they ask is a decision for DAQiFi. The notes do not offer it.
