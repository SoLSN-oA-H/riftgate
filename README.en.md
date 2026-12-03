<img src="docs/icon.png" width="96" align="right" alt="">

# Riftgate

[日本語](README.md) | **English** | [中文（简体）](README.zh-CN.md) | [한국어](README.ko.md)

A Windows app that lets friends far away use the internet through a VPS (server) you set up. You use Windows; friends use Windows or Android (iPhone and others with other apps).

> [!IMPORTANT]
> ### ⚠ Read this before use
> 1. **You need a VPS (server).** Either Vultr (pay for the time used; about $5/month at the cheapest location) or your own server (such as the Oracle Cloud free tier)
> 2. **Your friends' traffic leaves from your VPS.** With "send game videos out through home", that part leaves from your home connection. To the outside it looks like you did it, so only give links to people you trust
> 3. **Some countries and regions prohibit relays like this.** Check your local laws and the terms of your VPS and internet provider
> 4. **This is a beta.** What is not yet verified is listed in the [details](docs/DETAILS.en.md#not-yet-verified)

## Getting started (3 steps)

1. **Set up a server**: start `Riftgate.exe`, paste your Vultr API key and click "Create server" (about 5 minutes). Or "Use your own server"
2. **Add a friend**: "Add friend" → enter a name and the app your friend uses (Riftgate app / other apps such as iPhone) → in the window that opens, choose your friend's language and send them "Copy guide and encrypted link"
3. **Your friend connects**: paste the link into `RiftgateClient.exe` (Windows) or the Android app and click "Connect" (other apps scan the QR code)

When the top of the window shows **"● Running"**, you're done. After that, friends can use it even while your PC is off.

## Download

Get them from [Releases](https://github.com/SoLSN-oA-H/riftgate/releases) and run (no installation on Windows; Windows 10/11).

| File | For |
|---|---|
| `Riftgate.exe` | You (the person who sets up the VPS and manages friends) |
| `RiftgateClient.exe` | Friends (Windows) |
| `Riftgate-android-<version>.apk` | Friends (Android 8.0 or later, 64-bit; "Use on Android" in the Windows friend app hands it to a phone on the same Wi-Fi with a QR code) |

## Features

<img src="docs/client-zh-1.9.png" width="340" alt="Friend app window">

- **Just buttons**: create the VPS, change its IP and add friends in `Riftgate.exe`. Friends just paste a link into their app
- **Your home IP stays hidden**: friends' traffic normally leaves from the VPS. Your home PC only connects outward, so no port forwarding is needed
- **Works while your PC is off**: the relay, traffic counting and stopping friends at their limits all run on the VPS alone
- **Changing the IP doesn't drop connected friends**: their apps move to the new VPS automatically (send new links to friends who weren't connected)
- **Devices per link**: friends using the Riftgate app can normally use 2 devices each (like a license key, a shared link only works on that many devices). Friends can remove devices from their own app. Friends you allow can ask for more devices (you decide each time)
- **Automatic updates**: new versions of the Windows friend app are delivered from the VPS and signed with a key only your PC has. Your app replaces itself with "Update" after checking the signature
- **4 languages, dark mode**: both apps in Japanese, Chinese, English and Korean. The guide you send can be written in your friend's language

## Only if you need it

### Where friends are
- **The friend app works out where the friend is on its own** (from the source IP the server sees, the device settings — time zone, region, SIM — and whether Google can be reached directly; when unsure between a censored country — China, Russia, Iran — and elsewhere, the censored country). Sites of that country (banks, government, shopping, etc.) skip the relay and use the normal connection (so they don't see an IP from an unusual country and block the login). In China, QQ / WeChat (on Android also payment and shopping apps) are direct too
- If it gets it wrong, choose the country or send everything through the relay in "Manage server ▾" → "Where friends are" (also per friend)
- Friends in China who use a game accelerator: in normal mode of the Windows friend app, game traffic does not go through the relay, so the accelerator works as is

### Videos inside games (VRChat)
- **Only game videos can leave from your home**: YouTube inside VRChat (yt-dlp) alone can be sent out through your home connection for a set time (YouTube stops playback from VPS IPs). Friends can choose this from their own app too (up to 3 at a time, with a queue). Keep `Riftgate.exe` running meanwhile
- **The sites and apps sent out through home can be changed**: "Manage server ▾" → "Home exit sites and apps…" (the more you add, the more your friends' traffic and accounts get tied to your home IP)
- Friends turn on global mode ("All apps") in the Windows friend app (the Android app routes all apps from the start)

## Important

- Friends' games and calls need **global mode** ("All apps") in the Windows friend app. Normally only browsers and similar apps go through the relay. It needs administrator permission (Windows asks each time you connect), and only a copy placed in `Program Files`, which normal users can't modify, runs as administrator
- Each friend's limit is set automatically from the VPS's monthly traffic allowance (you can change it later)

## More details

[Details](docs/DETAILS.en.md): setup in detail (Vultr, your own server, friends), features, security, not yet verified, known limitations, where things are stored, how to build

## Support the developer

- [Ko-fi](https://ko-fi.com/SoL5noAH) (credit card, PayPal)
- [爱发电 (Afdian)](https://afdian.com/a/SoL5noAH) (Alipay, WeChat Pay)

## License

Free to use, modify and redistribute for non-commercial purposes. **Commercial use is prohibited. Modified versions must be distributed with their source code.** ([LICENSE](LICENSE); bundled software: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md))
