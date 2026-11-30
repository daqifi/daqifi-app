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
| Protocol | UDP. Subnet-directed broadcast of `DAQiFi?` to port 30303, replies received on UDP port 30303. Then unicast TCP to the port the device advertises (9760 by default). |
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
> one short UDP query ("DAQiFi?") as a subnet-directed broadcast to UDP port 30303, once on each
> active network interface. Each Nyquist on the network replies with its name, IP address, TCP
> port, firmware version and serial number, and the app lists the devices so the user can tap one
> to connect. After the user picks a device, all device communication is ordinary unicast TCP to
> that device's IP address, on the TCP port the device gave in its reply (9760 by default). A user
> who connects by IP address can also type a port.
>
> The Nyquist firmware does not advertise itself with Bonjour/mDNS, so the Network framework's
> browse APIs cannot find it. The broadcast query is the device's only discovery protocol, and it
> is the same protocol the DAQiFi desktop and Android apps use.

**How often, and to whom?**

> Only while the user scans, and only on the local subnet. A scan sends the query about every
> 4.5 seconds. The scan stops after 30 seconds, when the user taps Stop, when the app connects to a
> device, or when the app goes to the background. If a connection fails, the scan continues until
> one of those events, so the user can pick a device again.
>
> All broadcast traffic stays on the local subnet, and the app sends no broadcast in the
> background. Separately from discovery, the app can send crash reports to Sentry over the
> internet. Those are ordinary unicast HTTPS requests, not broadcast or multicast traffic.

**What happens without the entitlement?**

> The app cannot list devices. The user must type the device's IP address by hand. That is
> possible, but most users do not know the IP address their device received from the router.

## Before submitting

- Make sure the scan timings above still match `MobileShellViewModel` (`WifiPassWindow` 3 s,
  `WifiPassPause` 1.5 s, `WifiSweepLimit` 30 s on 2026-11-29) and the query still matches Core's
  `WifiDeviceFinder`. In Core 2.0.0 the finder sends only `DAQiFi?\r\n`. It uses
  `Discovery: Who is out there?` only to reject its own echoes, so do not describe that string as
  a query.
- The app's `Info.plist` already has `NSLocalNetworkUsageDescription`. iOS also requires the user
  to grant Local Network access, separately from this entitlement.
