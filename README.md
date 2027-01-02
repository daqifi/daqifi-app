![DAQiFi App: see, record and analyze live signals on your computer, phone or tablet](.github/images/readme-banner.webp)

# DAQiFi App

[![Release](https://img.shields.io/github/v/release/daqifi/daqifi-app?style=flat-square&label=release&color=0083B7)](https://github.com/daqifi/daqifi-app/releases/latest)
[![Platforms](https://img.shields.io/badge/platforms-Windows%20%7C%20macOS%20%7C%20Linux%20%7C%20Android%20%7C%20iOS-0083B7?style=flat-square)](#install)
[![License: MIT](https://img.shields.io/badge/license-MIT-0083B7?style=flat-square)](LICENSE)

**[Install](#install)** · **[First steps](#first-steps)** · **[User guide](docs/user-guide.md)** · **[Report a problem](https://github.com/daqifi/daqifi-app/issues)** · **[daqifi.com](https://daqifi.com/)**

The free, open-source app for [DAQiFi Nyquist](https://daqifi.com/) data acquisition devices. Connect a
Nyquist over USB or WiFi, choose its channels, watch the signals live, record them, and send the result
to anyone. There is no account and no license key.

![Live Graph with three analog inputs as moving sine waves, and the value of each channel at the right](store/windows/windows-01-live-graph.png)

No Nyquist yet? [Try the demo in your browser](https://live.daqifi.com/).

## What you can do

- **See every channel live.** Analog and digital inputs share one graph. Zoom, pan and read values while the data arrives.
- **Record where it suits you.** Record to the computer or phone, or to the SD card in the Nyquist, and import the card's recordings later.
- **Find the answer in the signal.** The [signal lab](docs/signal-lab-guide.md) (Beta) has a spectrum with THD and SNR, histograms, triggered capture, cursors, math channels and alarms.
- **Send a recording to anyone.** Export one web page with its own graph, zoom and cursors, and the other person needs only a browser. Or export Excel, CSV, HDF5, MATLAB, Parquet or TDMS.
- **Ask an AI assistant.** Claude or another assistant on your computer can [run a test in the app](docs/user-guide.md#let-an-ai-assistant-run-a-test) (Beta) and explain the recording. The app asks you before it switches an output.
- **Drive outputs.** Set digital outputs and PWM from the same screen.
- **Look after the device.** Set up its WiFi and update its firmware from the app.

<p>
  <img src="docs/images/signal-lab/spectrum.png" width="49%" alt="The spectrum of one input below the live graph, with its peaks marked">
  <img src="docs/images/signal-lab/limits.png" width="49%" alt="A saved recording, with a list of each time a signal went past a limit">
</p>

*The signal lab: the spectrum of a live signal, and each time a recorded signal went past a limit.*

## Install

| | Get it |
| --- | --- |
| **Windows** | [Microsoft Store](https://apps.microsoft.com/detail/XPDL19FRBJTCHB), `winget install DAQiFi.DAQiFi`, or the MSI from the [latest release](https://github.com/daqifi/daqifi-app/releases/latest) (x64 and Arm64) |
| **macOS** 14 or later | `brew install --cask daqifi/tap/daqifi`, or the zip from the [latest release](https://github.com/daqifi/daqifi-app/releases/latest) (Apple silicon and Intel) |
| **Linux** x86-64 | The AppImage from the [latest release](https://github.com/daqifi/daqifi-app/releases/latest) |
| **Android** 10 or later | [Google Play](https://play.google.com/store/apps/details?id=com.daqifi.app) |
| **iPhone and iPad** | [App Store](https://apps.apple.com/us/app/daqifi/id6841559442) (connects over WiFi) |

On a computer, the app updates itself. [Install DAQiFi](docs/installing.md) has the details: silent
installs, the firewall rule for IT administrators, and USB access on Linux.

## First steps

**On a computer**

1. Turn on the Nyquist and connect it with a USB cable that carries data. Some cables only charge.
   On Linux, you may first need [access to the USB port](docs/installing.md#installing-on-linux).
2. On **Live Graph**, click **CONNECT A DEVICE**. On the **USB** tab, click your Nyquist, then **Connect**.
3. Click **START WITH AI0** to see analog input 0 live. For other inputs, click **CHOOSE CHANNELS**.
4. Turn on **REC** at the top right to record, and turn it off to stop.
5. Open **Logged Data** to look at the recording. **Open in spreadsheet** shows it in Excel, and
   **Export session** saves it.

**On a phone or tablet**

1. Connect the phone to the WiFi network of the Nyquist. A Nyquist with no WiFi settings makes its own
   network, with a name that starts with `DAQiFi-`.
2. On **Live Graph**, tap **Scan for devices**. On an iPhone or iPad, allow the Local Network prompt.
3. Tap **Connect** next to your Nyquist, then **Start streaming**.

An Android device can also connect with a USB-C OTG cable.

The [user guide](docs/user-guide.md) goes on from here, with pictures: sensors, alarms, SD card recordings, exports,
the phone app and troubleshooting.

## Privacy

The privacy policy is at
[daqifi.com/privacy-policy](https://daqifi.com/privacy-policy/). Its "DAQiFi Applications"
section comes from [store/privacy-policy-apps-section.md](store/privacy-policy-apps-section.md).
If you change what the app sends, change that text, this section and the store answers together.

Your recordings stay on your computer, phone or tablet. The backup of a phone or tablet may include
them. Export the recordings you need before you remove the app or change your phone or tablet. There are no accounts, no ads and no tracking. The app sends error reports (via Sentry) so defects can be found and fixed.
Each report carries a random ID for the installation and, if a Nyquist is connected, its
model and firmware version. The app does not add a name, email address or IP address. A report
includes the app's recent diagnostic messages, which can contain rejected readings. The app
takes file names, folders, network addresses, serial numbers and the names of devices out of
them before it sends them (`PrivateDetails.cs`); the log on your computer keeps them. Because of
the ID, the App Store lists these reports as data linked to you. Crash reporting can be compiled
out with `-p:SentryDsn=`.
The installed Windows, macOS and Linux apps also check GitHub for updates, and the desktop app checks GitHub for Nyquist firmware while a device is
connected.

## Build it

The app is one [Avalonia UI](https://avaloniaui.net/) codebase: a shared library, and one small project
for each kind of device. [DAQiFi Core](https://github.com/daqifi/daqifi-core) does the communication with
the Nyquist. You need the .NET 10 SDK, in the version that [global.json](global.json) names.

```bash
dotnet run --project Daqifi.Avalonia.Desktop
```

| To | Read |
| --- | --- |
| Send a change | [CONTRIBUTING.md](CONTRIBUTING.md) |
| Find your way in the code | [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) |
| Build for Android | [docs/RUNBOOK-android.md](docs/RUNBOOK-android.md) |
| Build for macOS and iOS | [docs/RUNBOOK-macos-ios.md](docs/RUNBOOK-macos-ios.md) |
| Make a release | [docs/RUNBOOK-release.md](docs/RUNBOOK-release.md) |

Until 2026, the Windows app was [daqifi-desktop](https://github.com/daqifi/daqifi-desktop). This app replaced it
and can import its recordings and profiles.

## The DAQiFi family

| Project | What it is |
| --- | --- |
| **DAQiFi App** (this repository) | See, record and analyze live signals on Windows, macOS, Linux, Android and iOS |
| [DAQiFi Live](https://github.com/daqifi/daqifi-live) | The same signals in a web page, with nothing to install: [live.daqifi.com](https://live.daqifi.com/) |
| [DAQiFi Monitor](https://github.com/daqifi/daqifi-monitor) | Long recordings on the device, collected for you and readable from anywhere (beta) |
| [DAQiFi Core](https://github.com/daqifi/daqifi-core) | The .NET SDK, and an MCP server for AI assistants |
| [DAQiFi Python](https://github.com/daqifi/daqifi-python-core) | The Python library, with notebooks, Home Assistant and Node-RED |
| [DAQiFi for LabVIEW](https://github.com/daqifi/daqifi-labview) | A module for the Python Node, and VIs |
| [DAQiFi for MATLAB](https://github.com/daqifi/daqifi-matlab) | A MATLAB package to read, record and stream, and to open recordings (beta) |
| [Nyquist Firmware](https://github.com/daqifi/daqifi-nyquist-firmware) | The firmware that runs on every Nyquist |
| [Nyquist Hardware](https://github.com/daqifi/daqifi-nyquist-hardware) | Open schematics |

---

Made by [DAQiFi](https://daqifi.com/) · [Contact](https://daqifi.com/contact-us/) · [MIT license](LICENSE)
