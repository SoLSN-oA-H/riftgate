<img src="docs/icon.png" width="96" align="right" alt="">

# Riftgate

[日本語](README.md) | **English** | [中文（简体）](README.zh-CN.md) | [한국어](README.ko.md)

Riftgate lets users connect to the internet through a VPS (server) set up by an administrator. The administrator uses Windows; users can connect from Windows or Android, or from iPhone and other devices using a compatible app.

> [!IMPORTANT]
> ### ⚠ Read this before use
> 1. **You need a VPS (server).** Either Vultr (pay for the time used; about $5/month at the cheapest location) or your own server (such as the Oracle Cloud free tier)
> 2. **User traffic goes through the administrator’s VPS.** With "send game videos out through home" enabled, the relevant traffic goes through the administrator’s home connection. The destination sees traffic coming from the VPS or the home connection. Share links only with people you trust.
> 3. **Some countries and regions prohibit relays like this.** Check your local laws and the terms of your VPS and internet provider
> 4. **This is a beta.** What is not yet verified is listed in the [details](docs/DETAILS.en.md#not-yet-verified)

## Getting started (3 steps)

1. **Set up a server**: start `Riftgate.exe`, paste your Vultr API key and click "Create server" (about 5 minutes). Or "Use your own server"
2. **Add a user**: click "Add user", enter a display name, and choose the app the user will use (Riftgate or another app, such as on iPhone). In the next window, select the user’s language, click "Copy guide and encrypted link", and send the copied text to the user.
3. **Connect as a user**: paste the link into `RiftgateClient.exe` (Windows) or the Android app and click "Connect". In other apps, scan the QR code instead.

Setup is complete when **"● Running"** appears at the top of the window. Users can then connect even when the administrator’s PC is off.

## Download

Download the appropriate file from [Releases](https://github.com/SoLSN-oA-H/riftgate/releases). No installation is required on Windows 10/11.

| File | For |
|---|---|
| `Riftgate.exe` | Administrator (sets up the VPS and manages users) |
| `RiftgateClient.exe` | Users (Windows) |
| `Riftgate-android-<version>.apk` | Users (Android 8.0 or later, 64-bit). "Use on Android" in the Windows client app displays a QR code to download the APK on a phone connected to the same Wi-Fi. |

## Features

<img src="docs/client-zh-1.9.png" width="340" alt="Client app window">

- **Setup in the app**: create the VPS, change its IP, and add users in `Riftgate.exe`. Users can connect by pasting their link into the client app.
- **The administrator’s home IP stays hidden**: users' traffic normally leaves from the VPS. Your home PC only connects outward, so no port forwarding is needed
- **Works while the administrator’s PC is off**: the VPS runs the relay, tracks traffic, and suspends connections that exceed their limits.
- **Automatic switching after an IP change**: connected client apps switch to the new VPS automatically. Send a new link to users who were not connected.
- **Devices per link**: by default, users can register up to two devices each. Sharing a link does not increase that limit. Users can unregister devices in the client app. If enabled, users can request a higher limit, and the administrator approves or declines each request.
- **Automatic updates**: new versions of the Windows client app are delivered from the VPS and signed with a key held only by the administrator’s PC. Your app replaces itself with "Update" after checking the signature
- **Four languages and dark mode**: both apps support Japanese, Chinese, English, and Korean. The setup guide can be generated in the user’s language.

## Optional settings

### User country
- **The client app works out where the user is on its own** (from the source IP the server sees, the device settings — time zone, region, SIM — and whether Google can be reached directly; when unsure between a censored country — China, Russia, Iran — and elsewhere, the censored country). Sites of that country (banks, government, shopping, etc.) skip the relay and use the normal connection (so they don't see an IP from an unusual country and block the login). In China, QQ / WeChat (on Android also payment and shopping apps) are direct too
- If the result is incorrect, choose the country or send everything through the relay in "Manage server ▾" → "User country" (also per user)
- Users in China who use a game accelerator: in normal mode of the Windows client app, game traffic does not go through the relay, so the accelerator works as is

### Videos inside games (VRChat)
- **Only game videos can leave from your home**: YouTube inside VRChat (yt-dlp) alone can be sent out through your home connection for a set time (YouTube stops playback from VPS IPs). Users can choose this from their own app too (up to 3 at a time, with a queue). Keep `Riftgate.exe` running meanwhile
- **The sites and apps sent out through home can be changed**: "Manage server ▾" → "Home exit sites and apps…" (the more you add, the more users' traffic and accounts get tied to the administrator’s home IP)
- Users enable global mode in the Windows client app (the Android app routes all apps by default).

## Important

- To route games and calls through the relay, enable **global mode** in the Windows client app. Normally, only browsers and similar apps use the relay. Global mode requires Windows administrator privileges; Windows asks for confirmation each time you connect. Only the copy in `Program Files`, which standard Windows accounts cannot modify, runs with elevated privileges.
- Each user's limit is set automatically from the VPS's monthly traffic allowance (you can change it later)

## More details

[Details](docs/DETAILS.en.md): setup in detail (Vultr, your own server, users), features, security, not yet verified, known limitations, where things are stored, how to build

## Support the developer

- [Ko-fi](https://ko-fi.com/SoL5noAH) (credit card, PayPal)
- [爱发电 (Afdian)](https://afdian.com/a/SoL5noAH) (Alipay, WeChat Pay)

## License

Free to use, modify and redistribute for non-commercial purposes. **Commercial use is prohibited. Modified versions must be distributed with their source code.** ([LICENSE](LICENSE); bundled software: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md))
