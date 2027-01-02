# Microsoft Store listing — DAQiFi (Windows, MSI/EXE)

The record of the first Microsoft Store submission: what was entered in Partner Center, why, and
what to check next. The text blocks are the exact text that was submitted. The character counts
were checked with a script against the Partner Center limits.

| | |
|---|---|
| Product type | EXE or MSI app (not MSIX) |
| Name | `DAQiFi`, reserved 2026-12-09 |
| Partner Center ID | `c7e87986-3149-4714-a99f-4260a7bce8b7` |
| Publisher | DAQiFi (company account, verified) |
| Submitted | 2026-12-10, version 4.0.2 |
| State | **Live** since 2026-12-11, about one day after the submission. |
| Store ID | `XPDL19FRBJTCHB`: <https://apps.microsoft.com/detail/XPDL19FRBJTCHB> |
| Tracking issue | #483 |

## Why the MSI/EXE route

The Store does not update an MSI/EXE app. The app updates itself through Velopack from the GitHub
releases, as every other Windows install does. So the Store is a discovery and install channel
only, and there is one updater on every Windows install. `docs/distribution-strategy.md` §3 and
§5.1 give the full reasoning. The MSIX route was closed in #484.

## Packages

After each stable release, the [App stores workflow](../.github/workflows/stores.yml) submits the new
URLs with `tools/microsoft-store/submit.py`. It changes only the version in the URLs and keeps the
rest of the last submission, so keep the form of the URLs below. The table is the first submission.

Partner Center refuses a package URL that redirects. A GitHub release asset redirects to a signed,
expiring URL, so the packages come from `downloads.daqifi.com`. That host copies the MSIs of each
stable release 10 to 17 minutes after it is published, and the file never changes after that
(`docs/RUNBOOK-release.md` §5).

| Architecture | Package URL | Installer parameters | Type | Language |
|---|---|---|---|---|
| x64 | `https://downloads.daqifi.com/windows/4.0.2/DAQiFi-4.0.2-win-x64.msi` | `/qn` | MSI | English (United States) |
| arm64 | `https://downloads.daqifi.com/windows/4.0.2/DAQiFi-4.0.2-win-arm64.msi` | `/qn` | MSI | English (United States) |

Both URLs answered 200, and the sizes agreed with the release assets, before they were entered.
`/qn` without `ALLUSERS=1` installs per user, into `%LOCALAPPDATA%\Daqifi.App`, with no UAC
prompt. That is the install that the 4.0.2 update tests used (`docs/RUNBOOK-updates.md`).

### Package validation did not finish before the submission

**Result:** certification passed, and the app went live on 2026-12-11. The Add/Remove Programs
concern below did not cause a rejection. The text below records what was known at the
submission.

Partner Center ran its package validation from 2026-12-10 21:36 (US Mountain time). It was still
running 40 minutes later, when the app was submitted with "Submit anyway". At that time:

- The malware check and the code-sign check were still running.
- The silent-install, "Entry in add or remove programs" and bundleware checks showed a question
  mark: "We could not identify the app name and the publisher name that your app has added in
  the add or remove programs."

The question marks may only mean that the run had not finished. But they can also be a real
finding. The per-user install writes its visible Add/Remove Programs entry under
`HKCU\...\Uninstall` (Velopack). The MSI's own entry is hidden (under the machine-wide Windows
Installer key). If certification rejects the app for this check, start there.

This submission also answers the open question in `docs/distribution-strategy.md` §9.2: whether
an Azure Artifact Signing certificate is accepted for the MSI/EXE route. The answer is yes: the
MSIs passed the code-sign check in certification. The installer chain is `DAQiFi, LLC` → Microsoft
ID Verified CS AOC CA 04 → Microsoft ID Verified Code Signing PCA 2021 → Microsoft Identity
Verification Root CA 2020.

### Each new stable release

The Store keeps the package URL that was submitted, so a new install from the Store gets 4.0.2 and
then updates itself. To make the Store install a newer version, make a new submission with the
new version's URLs. Enter a URL only after it answers 200. Run package validation again after
each URL change, and let it finish before you submit.

## Availability

| Field | Value |
|---|---|
| Markets | 237 of 240. Not Afghanistan, Belarus or Russia. |
| New markets | Off ("Distribute my application to new regions as they become available") |
| Discoverability | Available and discoverable in the Microsoft Store |
| Pricing | Free |

Cloudflare blocks Afghanistan and Russia for all of `daqifi.com`, so the package URLs do not
download there. Belarus and Russia are also not in the Google Play and App Store listings.

## Properties

| Field | Value |
|---|---|
| Category | Utilities & tools (no subcategory) |
| Secondary category | Productivity |
| Privacy policy URL | https://daqifi.com/privacy-policy/ |
| Website | https://daqifi.com |
| Support contact info | https://daqifi.com/contact |
| Email, phone, address | Empty |
| Product declarations | None selected. The app uses the Windows built-in USB serial driver, so "depends on non-Microsoft drivers or NT services" is off. The app has no generative AI features. |
| System requirements | None specified |

### Notes for certification

1757 / 2000 characters. Each statement was checked against the code: the Help URL, the
button names, and `FirewallManager` (it runs only when the app is elevated, so a per-user install
shows only the Windows firewall prompt, if any).

```
DAQiFi is the companion app for DAQiFi Nyquist data-acquisition hardware (daqifi.com). The app connects to a Nyquist over USB or over the local Wi-Fi network. Without a Nyquist, the app cannot read data, and a new installation shows empty screens. This is expected and not a defect.

The app is free, with no account, sign-in, in-app purchases or ads.

WITHOUT A DEVICE YOU CAN CHECK
- The app starts and shows the Live Graph, Channels, Logged Data, Profiles and Settings pages.
- "Connect a device" opens the connection dialog. Its USB and WiFi tabs scan and find nothing. Manual USB (COM port) and Manual WiFi (IP address) are also there.
- Settings: CSV delimiter, and Updates (version, channel, "Check now").
- Help (F1) opens the user guide on github.com.

WITH A DEVICE
Connect a Nyquist by USB, or put it on the same network. "Connect a device", select it, Connect. On Channels, turn on an analog input. On Live Graph, press START to stream; REC records a session, which Logged Data lists and exports to CSV.

USB uses the Windows built-in USB serial driver. No third-party driver or service is installed.

NETWORK
Wi-Fi discovery sends a UDP broadcast to port 30303 on the local subnet. Windows can ask to allow DAQiFi through the firewall the first time it scans. Device traffic is TCP to the selected device (port 9760).

UPDATES
Settings > Updates checks the app's GitHub releases. The user starts the download and the restart. Updates are signed by DAQiFi, LLC, like the Store installer.

DATA
Recordings stay on the PC. When the app has an error, it sends an error report to our error-reporting provider (Sentry), as the privacy policy describes.

Tested on Windows 11 (x64 app; per-user install with /qn). Open source (MIT): github.com/daqifi/daqifi-app
```

## Age ratings

The IARC questionnaire (IARC version 10.4): the app is a utility, and every content and
interactive-element question was answered No. Result:

| System | Rating |
|---|---|
| IARC (global) | 3+ |
| Microsoft Store | 3+ |
| ESRB (United States) | Everyone |
| PEGI (Europe) | 3+ |
| USK (Germany) | Everyone |
| DJCTQ (Brazil), CCC (Chile), PCBP (Russia) | All ages |

A person (not an agent) must tick the IARC Terms of Use box before the ratings can be saved.

## Store listing — English (United States)

Adapted from the Play and App Store copy (`listing-copy.md`, `apple-listing-copy.md`) for a
Windows PC: USB as well as Wi-Fi, CSV export, SD card logs and self-update.

Product name: `DAQiFi`.

### Short description (124 / 1000)

```
Stream, plot and record live data from DAQiFi Nyquist data-acquisition hardware over USB or Wi-Fi. Requires a DAQiFi device.
```

### Description (1718 / 10000)

```
DAQiFi turns your Windows PC into a front end for DAQiFi Nyquist data-acquisition hardware. Connect over USB or Wi-Fi, configure your channels, watch signals live, and save recordings to your PC.

REQUIRES DAQiFi HARDWARE
This app is a companion for DAQiFi Nyquist devices. It is not a standalone measurement tool and does nothing useful without a Nyquist. Hardware is available at daqifi.com.

CONNECT
• Plug in a Nyquist by USB, or find Nyquist devices on your Wi-Fi network
• Manual COM port or IP address entry for fixed setups
• If you unplug a USB board, the app reconnects when you plug it back in

CONFIGURE YOUR CHANNELS
• Turn analog inputs and digital I/O on and off, and name them
• Set the sample rate
• Save and restore device and channel setups as profiles

SEE YOUR DATA
• Live Graph with a scrolling or a sweep display, and windows from seconds to minutes
• Plot several devices and channels together

RECORD AND EXPORT
• Record sessions to your PC and review them in Logged Data
• Export to CSV with readable headers (input, unit and time zone)
• Save logs from the device's SD card as CSV, or import them

UPDATES
The app updates itself. Settings > Updates shows your version and offers new releases.

PRIVACY
Your recordings stay on your PC. There are no accounts, no ads and no tracking. When the app has an error, it sends a report to our error-reporting provider so we can find and fix the defect. The privacy policy describes what a report contains.

SUPPORTED DEVICES
Nyquist 1 (16 analog inputs, 16 digital I/O). Nyquist 2 and 3 share the same protocol family.

OPEN SOURCE
This app is open source under the MIT License: github.com/daqifi/daqifi-app

Questions or problems: daqifi.com/contact
```

### What's new in this version (241 / 1500)

```
DAQiFi 4.0.2: a faster, clearer Live Graph with a new Sweep mode, better Wi-Fi discovery, more reliable USB connections, SD card logs you can save as CSV, and readable CSV headers. Full notes: github.com/daqifi/daqifi-app/releases/tag/v4.0.2
```

### Product features

| # | Feature | Length |
|---|---|---|
| 1 | `Connect a DAQiFi Nyquist over USB or Wi-Fi` | 42 / 200 |
| 2 | `Live Graph with scrolling and sweep modes` | 41 / 200 |
| 3 | `Configure analog inputs, digital I/O and the sample rate` | 56 / 200 |
| 4 | `Record sessions and export them to CSV` | 38 / 200 |
| 5 | `Save SD card logs from the device as CSV` | 40 / 200 |
| 6 | `Save and restore setups as profiles` | 35 / 200 |
| 7 | `Updates itself; signed by DAQiFi, LLC` | 37 / 200 |

### Keywords

| Keyword | Length |
|---|---|
| `data acquisition` | 16 / 40 |
| `DAQ` | 3 / 40 |
| `data logger` | 11 / 40 |
| `measurement` | 11 / 40 |
| `sensor` | 6 / 40 |
| `Nyquist` | 7 / 40 |
| `CSV` | 3 / 40 |

### Other fields

| Field | Value |
|---|---|
| Copyright and trademark info | `Copyright (c) 2026 DAQiFi` |
| Developed by | `DAQiFi` |
| Applicable license terms | `MIT License. https://github.com/daqifi/daqifi-app/blob/main/LICENSE` |
| Minimum and recommended hardware | Empty |
| 2:3 poster art | Not uploaded (optional) |

### Screenshots and logo

In `store/windows/`.

| File | Size | Slot |
|---|---|---|
| `windows-01-live-graph.png` | 3028 × 1710 | Screenshot 1: Live Graph, AI0, AI2 and AI4, phase-shifted sines at 100 Hz with live values |
| `windows-02-logged-session.png` | 3028 × 1710 | Screenshot 2: Logged Data, a recorded 27 s session with the overview and the min/max/mean table |
| `windows-03-channels.png` | 3028 × 1710 | Screenshot 3: Channels, three active inputs with live voltages |
| `windows-boxart-1080.png` | 1080 × 1080 | 1:1 box art (the main logo) |

The screenshots were taken on 2026-12-10 in a Windows 11 VM (Parallels, 200 % display scaling)
with the 4.0.2 MSI installed per user. The bench Nyquist 1 (fw 3.9.1) was connected over USB and
ran its built-in sine test pattern (`SYSTem:STReam:TEST:PATtern 6`, set back to `0` after). The
captures are `PrintWindow` images of the app window from a DPI-aware PowerShell process, with the
13 px invisible window border cut off. Without `SetProcessDPIAware()` the capture holds only the
top-left quarter of the window. The Devices page was not used: it is mostly empty space.

The box art is `Daqifi.Avalonia.iOS/Assets.xcassets/AppIcon.appiconset/AppIcon-1024.png` scaled
to 1080 × 1080 with `sips`. That is a small upscale, because the repo has no larger or vector copy
of the icon.

## Filling Partner Center from the desktop app's built-in browser

- The built-in browser cannot attach files, and it blocks a public page from reaching
  `localhost`. A person must attach the images with "click to browse". Partner Center does not
  save a store listing that has no screenshot and no box art, so attach the images before the
  first save.
- `window.open` from page script opens in the same tab, and the unsaved form is lost.
- Use **Save draft**, not **Next**, when there are unsaved changes: the browser closes the
  "leave this page?" dialog with Cancel, and nothing happens.
- After the submission, the overview page shows a **Cancel review** button and a feedback survey.
  Close the survey with its own X or Cancel.
