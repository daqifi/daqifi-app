# Apple request — Multicast Networking entitlement

Entitlement: `com.apple.developer.networking.multicast`. Request form:
https://developer.apple.com/contact/request/networking-multicast

**Only the Account Holder can open the form.** On 2026-11-29 an Admin of team PBN4Y99PQ2 got
"Your account can't access this page", after the license agreement was accepted. The Account
Holder must sign in and submit it.

Apple reviews each request. Approval adds the entitlement to the App ID under **Additional
Capabilities**. After that, the iOS provisioning profile and `Entitlements.plist` must include it.
Tracked in daqifi-app#104.

## Facts for the form

| Field | Answer |
|---|---|
| Team | DAQiFi, LLC (PBN4Y99PQ2) |
| App name | DAQiFi |
| Bundle ID | `com.daqifi.app` (registered 2026-11-29) |
| App Store URL | None yet. The app is not on the App Store. The Android version is on Google Play testing as `com.daqifi.app`. |
| Protocol | UDP. Subnet-directed broadcast to port 30303, replies received on UDP port 30303. |
| APIs | BSD sockets through .NET `System.Net.Sockets.UdpClient` (the app is .NET / Avalonia). |
| Platforms | iOS and iPadOS |

## Paste-ready text

**Describe your app.**

> DAQiFi is the companion app for DAQiFi Nyquist data-acquisition devices. A Nyquist is a
> battery-powered measurement instrument with analog and digital inputs. The app connects to the
> device over the local Wi-Fi network, shows live measurements on a graph, records them, and
> exports them to CSV.

**Why does your app need to send or receive multicast or broadcast traffic?**

> To find DAQiFi devices on the local network. When the user taps "Scan for devices", the app sends
> two short UDP queries ("DAQiFi?" and the older "Discovery: Who is out there?") as subnet-directed
> broadcasts to UDP port 30303. Each Nyquist on
> the network replies with its name, IP address, firmware version and serial number, and the app
> lists the devices so the user can tap one to connect. After the user picks a device, all traffic
> is ordinary unicast TCP to that device's IP address on port 9760.
>
> The Nyquist firmware does not advertise itself with Bonjour/mDNS, so the Network framework's
> browse APIs cannot find it. The broadcast query is the device's only discovery protocol, and it
> is the same protocol the DAQiFi desktop and Android apps use.

**How often, and to whom?**

> Only while the user scans, and only on the local subnet. A scan sends the queries about every
> 4.5 seconds and stops after 30 seconds, or when the user picks a device or the app goes to the
> background.
> No traffic leaves the local network, and no traffic is sent in the background.

**What happens without the entitlement?**

> The app cannot list devices. The user must type the device's IP address by hand. That is
> possible, but most users do not know the IP address their device received from the router.

## Before submitting

- Make sure the scan timings above still match `MobileShellViewModel` (`WifiPassWindow` 3 s,
  `WifiPassPause` 1.5 s, `WifiSweepLimit` 30 s on 2026-11-29) and the queries still match Core's
  `WifiDeviceFinder`.
- The app's `Info.plist` already has `NSLocalNetworkUsageDescription`. iOS also requires the user
  to grant Local Network access, separately from this entitlement.
