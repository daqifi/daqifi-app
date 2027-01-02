# Play Store listing copy — DAQiFi

Paste-ready. Character counts verified against Play limits.

Adapted from `daqifi-android`'s `qa-captures/store/listing-copy.md`, which was written for the
native app. That file was gitignored and had never been committed to any branch, so it existed
only on one developer machine — it is committed here because this repo is now the one that ships.
See "What changed from the native app's copy" at the bottom for the three claims that were not
true of this build.

---

## App name (30 max)

```
DAQiFi
```
`6 / 30`

---

## Short description (80 max)

```
Stream and record live data from your DAQiFi Nyquist over Wi-Fi.
```
`64 / 80`

Alternates, if the first reads too flat:

```
Live data acquisition from your DAQiFi Nyquist, straight to your phone.
```
`71 / 80`

```
Connect to a DAQiFi Nyquist over Wi-Fi. Plot live. Record to your phone.
```
`72 / 80`

---

## Full description (4000 max)

```
DAQiFi turns your Android phone into a front end for DAQiFi Nyquist wireless
data-acquisition hardware. Connect over Wi-Fi, configure your channels, watch
signals live, and save recordings straight to your phone.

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
• Acquisition keeps running when you switch away from the app

RECORD
• Save streamed data to your phone as CSV
• Export to a location you choose, ready to share or open on a computer

PRIVACY
Your recordings stay on your phone or tablet. Its backup may include them.
Export the recordings you need before you remove the app or change your phone
or tablet. There are no accounts, no ads and no tracking. When the app has an error, it sends a report to our
error-reporting provider so we can find and fix the defect. A report
carries a random ID for this installation and, if a DAQiFi device is
connected, its model and firmware version. The app does not add your name,
email address or IP address. A report also includes the app's recent
diagnostic messages, which can contain readings it rejected.

SUPPORTED DEVICES
Nyquist 1 (16 analog inputs, 16 digital I/O). Nyquist 2 and 3 share the same
protocol family.

OPEN SOURCE
This app is open source under the MIT License. Read or build the code yourself
at github.com/daqifi/daqifi-app.

Questions or problems: daqifi.com/contact
```
`2040 / 4000`

---

## Privacy policy URL

```
https://daqifi.com/privacy-policy/
```

Play Console has this URL under App content. The App Store and the WinGet manifest give the same
URL. Its section "DAQiFi Applications" comes from `privacy-policy-apps-section.md`. That file is
the one source text for the policy.

---

## Graphics

| File | Notes |
|---|---|
| `play-icon-512.png` | 512x512, RGB with no alpha (Play refuses alpha). The DAQIFI wordmark with its blue traces over the brand wave, with no "Data Acquisition" tagline: the same art as the Android launcher icon. Copied without change from daqifi-design-tokens `assets/app-icons/platform/android/play-store-icon-512.png` (generator commit `9182a97`). Do not edit it here: change the generator and copy the file again. On Play since 2026-12-08 (sent for review that day). Before that, Play showed a placeholder (a white square on blue) from 2026-08-13, and this file was an older generator output that still had the tagline. |
| `play-feature-graphic-1024x500.png` | **Out of date:** its device glyph is the old placeholder icon (a white square on blue), not the icon above. The generator makes no banner. Brand-blue gradient, device glyph, wordmark, tagline. **Repaired here** — the inherited version had the tagline truncated at the canvas edge ("Record to your p"). The band was repainted by interpolating the gradient from the clean rows above and below, and the text redrawn at 21px so it fits with a symmetric right margin. |
| `screenshot-01-live-plot.png` | **Hero shot.** Three analog inputs (AI0/AI2/AI4) stream at 10 Hz. Three phase-staggered sine waves, live voltage readouts, "2,418 samples acquired". |
| `screenshot-02-live-plot-detail.png` | The same view at 100 Hz. More cycles on screen, "13,254 samples acquired". |
| `screenshot-03-channel-config.png` | Channel selection (AI0/AI2/AI4), the 100 Hz sample rate and the "Record to APP LOGS" switch. |
| `screenshot-04-channels-live.png` | The Channels tab while it streams: 3 / 16 active, live voltage on each active channel. |
| `screenshot-05-logged-data.png` | Logged Data > APP LOGS: the list of recorded sessions, each with Export and Delete. |
| `screenshot-06-session-detail.png` | A recorded session (Session_5, about 18 s at 100 Hz) opened as a plot of AI0/AI2/AI4. |

Play has two sets of rules for phone screenshots
([Play Console Help](https://support.google.com/googleplay/android-developer/answer/9866151)):

- **To upload:** 2 to 8 screenshots, PNG or JPEG, each side 320 to 3,840 px. The long side can be
  at most 2.3 times the short side.
- **To be eligible for recommendations (promotion):** at least 4 screenshots, 9:16 portrait at a
  minimum of 1080x1920 (or 16:9 landscape at a minimum of 1920x1080).

Six are supplied, all **1080x1920 (9:16)**, so the set meets both. Raw captures off the bench A16
are 1080x2340. Each one is cropped to rows 117-2036 of the raw capture: the crop removes the status
bar, 17 blank px above the app's top bar, the app's bottom tab bar and the gesture-nav bar. The app's
top bar (Notifications, Settings, Help) stays. No other pixels are changed.

**Current set: captured 2026-12-03.** App 4.0.1 (versionCode 6 build) on the bench Galaxy A16
(Android 16). Nyquist 1 `DAQiFi,Nq1,7E2815916200E898,01-02`, firmware 3.9.1, hardware 2.0.0
(from `*IDN?` and `SYSTem:SYSInfoPB?`). Wi-Fi, connect by IP. The device name in the shots is
the app's name for a device connected by IP, and the address is on a private range. No shot
shows a person's name, an account or a network name.

**Discovery could not be shown.** On 2026-12-03 the board answered UDP 30303 and TCP 9760 only
when they were sent to its own address. It did not answer a broadcast — not discovery, and not
ARP. The phone scan found nothing, so the set has no scan-result screen. Capture one when
discovery works again on the bench, and add it as the next file.

**About the signal in the screenshots.** The waveforms are generated by the Nyquist itself, using
its built-in test-pattern generator:

```
SYSTem:STReam:TEST:PATtern 6     # 0=off 1=counter 2=midscale 3=fullscale 4=walking 5=triangle 6=sine
```

Pattern 6 is a 256-sample sine with a per-channel phase offset (`channel * 32`), so AI0/AI2/AI4
come out 0/90/180 degrees apart. One cycle is 256 samples, so it lasts 25.6 s at 10 Hz and 2.56 s
at 100 Hz. That is why the hero shot uses 10 Hz: at 100 Hz the live plot holds about 24 cycles.
This is real hardware streaming real packets over Wi-Fi to the
app — the ADC is reading a synthesised source rather than an external one, exactly as a function
generator on the inputs would be. Nothing about the UI is mocked.

Set the pattern back to `0` when finished; a bench device left in test mode returns synthetic data
to whoever picks it up next.

**The stale-screenshot note is resolved.** The previous set came from app 3.3.0. Screens 01 and 02
showed the old "points plotted" label, and every screen showed the old lower-case header. The
2026-12-03 set replaces all four and adds two. The old scan-result screen is removed (see above). The readout now reads **"N samples acquired"**
and counts every sample the device delivers (#120). Check: 2,418 samples at 3 channels x 10 Hz
is about 81 s of streaming.

---

## Notes for whoever pastes this

- **Play strips most formatting.** Plain text with `•` bullets survives; markdown does not.
- The **"REQUIRES DAQiFi HARDWARE"** paragraph is deliberately near the top. This app is useless
  without a device, and being blunt up front is the cheapest defence against one-star
  "doesn't work / won't connect to anything" reviews from speculative installs.
- The privacy paragraph must stay consistent with the Data safety answers and the published
  privacy policy. Play checks them against each other. Change these together: the policy text
  (`privacy-policy-apps-section.md`, then the live page), the Data safety answers, the Apple App
  Privacy answers (`apple-listing-copy.md`), the PRIVACY paragraphs and the README "Privacy"
  section.
- Update the supported-devices line once Nyquist 2 / 3 are hardware-verified.

---

## What changed from the native app's copy

Three claims in the inherited text were not true of this build.

**1. The location-permission explanation — removed.**
The native app scanned for Wi-Fi SSIDs, which Android gates behind location permission, so its
listing had to explain why a data-acquisition app wanted location. This build requests **no
location permission at all** (verified against the shipping artifact with `aapt2 dump badging`).
Discovery is UDP broadcast on the joined network, confirmed working on hardware with no location
granted. Explaining a permission the app does not request would only confuse.

**2. "no accounts, no analytics, and no ads" — reworded.**
Sentry crash reporting is now active, and the Data safety form declares Crash logs and
Diagnostics. Claiming "no analytics" beside that declaration reads as a contradiction. The
replacement text distinguishes tracking (none) from crash diagnostics (yes, anonymous).

*2026-11-30:* Sentry sends its random installation ID with every crash event and session update
(see "Why Device ID is declared" in `apple-listing-copy.md`), so the Data safety form now also
declares **Device or other IDs**: collected, not shared, not ephemeral, required, purpose
Analytics (the same answers as Crash logs and Diagnostics). The same day, "Per-channel range and
scaling" became "Per-channel scaling" in the Play Console description. Both changes are saved in
Play Console and wait for "Send for review". Play's form has no "linked" question. The App
Store's has one, and the answer there is Yes (see `apple-listing-copy.md`), so the PRIVACY
paragraph above no longer calls the reports anonymous. It names what a report carries.

*2027-01-02:* After 4.3.0 a report no longer carries the serial number or the names of profiles and
files, so the paragraph names the model and the firmware version instead. Use it in the Play Console
only together with a release after 4.3.0.

The description live in Play Console (last fully edited 2026-08-14) is an older text than the
one above. On 2026-11-30 two parts of it were changed to match: the range bullet, and the PRIVACY
paragraph, which is now the same as above (the description there is 1830 characters). Both
changes are saved and wait for "Send for review".

**3. The OPEN SOURCE paragraph — removed, then restored 2026-10-27 with corrections.**
The inherited text advertised GPL-3.0 with source at `github.com/daqifi/daqifi-android` — the
wrong licence and the wrong repo. It was removed while this repo was private and unlicensed, on
the stated condition that it return "once the repo is public and licensed, pointing at the right
URL". All three now hold: the repo is **public**, carries an **MIT** `LICENSE`, and was renamed
to `daqifi/daqifi-app` to match `com.daqifi.app`, the id both stores share. The restored
paragraph says MIT and points at the new URL. **Do not reintroduce the GPL-3.0 claim** — this
repo has never been under it, and the listing must agree with the `LICENSE` file in the tree.

Two further claims were softened rather than removed, because they are plausible but were not
verified on this build:

- **Pinch and drag to zoom the time axis** — dropped. Not tested on the mobile plot.
- **"Works with more than one device at a time"** — REMOVED, it was false for the 4.0 to 4.2 apps.
  The app can do it now (ADD DEVICE, issue #761). Do not restore this line before two real boards
  have streamed to a phone at the same time and #761 has the result.
- **"Recordings land in your Documents folder"** — replaced with "Export to a location you
  choose", because export goes through a file picker rather than writing to a fixed folder.

Both are quick to confirm on the bench, and worth confirming before promising them in a listing.
