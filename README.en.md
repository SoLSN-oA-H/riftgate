<img src="docs/icon.png" width="96" align="right" alt="">

# Riftgate

[日本語](README.md) | **English** | [中文（简体）](README.zh-CN.md) | [한국어](README.ko.md)

A Windows app that lets friends far away use the internet through a VPS you rent.
Creating the VPS, changing its IP and managing friends are all done with buttons.

> [!WARNING]
> **This is a beta.** It is still being tested and some things are unverified (see "Not yet verified" below). Settings and behavior may change without notice.

```
Friend's phone / PC ──(encrypted)──> VPS ──> YouTube, etc.
                                      └─(per friend, for a set time)──> your PC ──> YouTube, etc.
```

- Your friends' traffic **normally leaves from the VPS**. It does not appear on your home connection or your home IP
- Only when needed, you can **send a friend's "game videos" out through your home** for a set time. Only **YouTube opened by the game (VRChat) and its video tool (yt-dlp)** goes through your home. Your friend's browser and other apps do not, so your friend's Google account is never linked to your home IP. When the time is up, it switches back to the VPS automatically, even if your PC is off
- Your friends and the networks in between only see **the VPS's IP**. If that IP gets blocked, you can rebuild the VPS with one button
- Your home PC only makes outgoing connections, so **no router port forwarding is needed**

> [!IMPORTANT]
> ### Read this before use
> 1. **You need a VPS (Vultr) account.** You pay only for the time used (about $5/month at the cheapest location). Vultr bills you directly
> 2. **Your friends' traffic leaves from the VPS you rent. For a friend set to "send game videos out through home", their game videos leave from your home connection.** To the outside it looks like you did it. Only give links to people you trust
> 3. **Some countries and regions prohibit using relays like this.** Everyone must check their own local laws and the terms of their VPS and internet provider

<img src="docs/client-zh-1.9.png" width="340" alt="Riftgate Client window">

## Download

Download the two exe files from [Releases](../../releases). No installation needed (Windows 10 / 11).

| File | For |
|---|---|
| `Riftgate.exe` | You (the person who sets up the VPS and manages friends) |
| `RiftgateClient.exe` | Your friends (on Windows) |

The files are not code-signed, so the first time Windows may say "Windows protected your PC". Click "More info" → "Run anyway".

## How to use

### You (Riftgate.exe)
1. Create a [Vultr](https://www.vultr.com/) account and register a payment method
2. In Vultr, go to Account → API, create an API key and **add your own IP under Access Control**
3. Start `Riftgate.exe`, paste the API key, choose a location and click "Create server" (about 5 minutes)
   - A location **close to both you and your friends** works best
4. "Add friend" → "Copy guide (Chinese) and encrypted link", and send it to your friend
   - The **encrypted link** (`riftgate://…`) hides both `vless://` and the server IP. It is meant to avoid automatic checks in WeChat or QQ, and only the friend app (1.2 or later) can read it. The key is built into the app, so it is not a strong secret
   - Phone apps (Hiddify, etc.) cannot read encrypted links, so send phone users the QR code or the "phone link" (which contains the IP)
   - The server IP on the main window and the QR code are hidden by default, so they don't show up in screenshots

Closing the window with × keeps it running in the tray.

### Without Vultr (your own server)
Servers from other providers, such as the Oracle Cloud free tier (Ubuntu / Debian, x86_64 or ARM64), also work.
1. Open "Use your own server" in the app and copy the **public key** shown
2. Register that public key as the SSH key when you create the server
3. **Open TCP port 443** in your provider's console (on Oracle, the Security List). Allowing port 22 only from your home IP is recommended
4. Enter the server IP, the user name (`ubuntu` for Oracle's Ubuntu) and the monthly traffic allowance, then click "Set up"

In this mode, changing the IP and creating/deleting the server are done in your provider's console, not in the app. On the very first connection there is no way to verify the server, so always copy the IP from your own provider's console.

### Friends
- **Windows**: start `RiftgateClient.exe` → paste the link → "Connect". Normally, apps that follow the Windows proxy setting (browsers, the Discord app, etc.) go through the relay. Sites in mainland China connect directly, without the relay
  - "Connect games directly (when using an accelerator)" (on by default): in normal mode, the game's (VRChat's) login and world downloads connect directly instead of through the relay. Game accelerators keep working and relay traffic is not used. When off, these go through the relay and conflict with accelerators (game match traffic never goes through the relay in normal mode either way; in-game videos need global mode either way). It can be switched while connected. It is an exception in the Windows proxy setting, so **it has no effect in global mode** (it turns grey and says so). Only VRChat is in the list for now; other games will be added when they conflict
  - **Global mode** ("route all apps"): creates a virtual network adapter (Wintun) and sends all of the PC's traffic (including UDP, voice and games) through the relay. Requires administrator approval (asked every time you connect). **YouTube inside the game (VRChat) only plays in global mode with "send game videos out through home" turned on** (YouTube rejected both the VPS's IP and WARP). Works together with game accelerators (verified on a friend's PC in China: accelerator speed and in-game videos at the same time)
  - While connected, "Speed test" measures the round-trip time (ms) to the VPS and to YouTube, and the download speed (Mbps). The result can be copied and sent
  - The window shows **this month's usage and limit** (updated by the VPS every minute)
  - From the "game video (yt-dlp)" line, friends can **send in-game videos and yt-dlp downloads out through your home connection** themselves, for 30 minutes to 24 hours (switches within about 3 minutes, with a seconds counter while waiting; in-game videos in VRChat need global mode)
  - **Every time it starts, it checks for a new version and installs it before use** (old versions cannot connect; if the server can't be reached to check, it works as is). The "Update" link also checks. The previous version can be restored with "Restore previous version" in the tray menu (a restored version is not reinstalled automatically)
- **Phones**: scan the QR code with [Hiddify](https://github.com/hiddify/hiddify-app) (Android / iPhone), v2rayNG (Android), etc.

## Features

- **Change IP**: creates a new VPS, then deletes the old one (friends re-scan the QR code)
- **Send game videos out through home**: per friend, 30 minutes to 24 hours. When the time is up, the VPS switches back automatically. The friend app sends only game videos with a separate ID (a per-friend "video ID", received automatically at startup), and the VPS sends only that ID's YouTube traffic to your home. Browsers and other apps keep the normal ID, so they never go through your home (friend app 1.8 or later). **Friends can choose it from their own app too** (the "game video (yt-dlp)" line, 1.9 or later). The friend app only leaves a request on the server; your PC picks it up at its next check (every 2 minutes) and switches. If your PC is not running, nothing switches, and the friend's window says so. Requests older than 15 minutes are ignored. **Up to 3 people can use your home at the same time**; from the 4th person on, they wait in line (the friend's window shows their position). When someone is waiting, a spot is freed within 10 minutes of them joining: if someone's time ends naturally before then, nobody is cut short; otherwise **the person who has been using it the longest** (who started first) is cut short (people who just started are left alone). When a spot opens, the first person in line starts automatically. Only when you choose it from your own menu can you go over the limit (you'll be asked to confirm). Friends can switch it themselves **up to 6 times per hour each** (every switch reloads the relay on the server, which briefly interrupts everyone's connection). The friend's menu shows how many switches are left, and when they run out, when they can switch again. It can't be selected while sending or switching, so repeated clicks don't waste switches
- **Per-friend traffic limits**: by default, the VPS's monthly allowance × 0.9 ÷ number of friends. Select a friend and use "Change limit" (also on right-click) to set that friend's own limit (GB). Friends without their own limit share the rest equally. Friends who go over are stopped automatically (the VPS stops them even if your PC is off) and are restored on the 1st of each month (UTC). With your own server, the overall allowance can also be changed later
- **Rename friends**: right-click a friend → "Rename…". Only the name shown on your side changes; the friend's link and settings stay the same
- **Usage**: shows "in use", exit, and today's and this month's traffic for each friend (updated every 2 minutes)
- **Settings backup**: friends' names and usage are also backed up on the VPS. If the settings on your PC break, you can restore them by entering the API key (friends' links stay the same)
- **Friend app distribution**: the latest friend app built into `Riftgate.exe` is placed on the VPS, and friend apps download it through the relay (no need to reach GitHub from China)
- **YouTube via Cloudflare WARP**: YouTube sometimes refuses video requests from data-center IPs (the VPS), for example from in-game video players. So the VPS registers with the free Cloudflare WARP automatically and sends only YouTube traffic through it (registration is done from the VPS; your home IP is not used). When WARP is refused too, use "send game videos out through home" (in tests from China, in-game videos were refused from both the VPS's IP and WARP, and played from the home IP)
- **Works while your PC is off**: the relay runs on the VPS alone, so friends can use it even when your PC is off. The VPS also counts traffic every minute, **stops friends who go over their limit, and restores them when the month changes**. The usage shown in the friend app is updated every minute too. When you turn your PC on, it collects the usage from while it was off

## Security

- Friends **cannot reach the inside of the VPS, Vultr's management addresses, your home LAN, your home PC, or your home's global IP** (IPv6 is not used when going out through your home)
- Traffic sent out through your home is **only YouTube traffic of the video ID (TCP 80/443, UDP 443)** (the game's own traffic goes out from the VPS, so the game doesn't disconnect while this is on). Unencrypted BitTorrent and outgoing mail are blocked on both exits
- The tunnel to your home is **only opened while some friend is set to go out through your home**
- The initial setup handed to Vultr when creating the VPS **contains no encryption keys or friend IDs**. They are sent over SSH after startup
- The VPS's SSH **does not accept passwords, and Vultr's firewall opens it only to your home IP**. Your PC trusts only the host key it created
- Xray on the VPS runs as a restricted user with OS restrictions (it can't connect to internal addresses, etc.). Logs are kept in memory only, and visited sites are not recorded
- The friend app doesn't leak the sites being visited to the local DNS, and always restores the Windows proxy setting even after a crash. The link is stored encrypted with Windows DPAPI. Server IPs are masked in the friend app's log (e.g. `*.*.*.68`), so logs and screenshots can be shared safely
- In global mode, DNS and IPv6 that don't go through TUN are blocked with the Windows Filtering Platform (WFP). Windows removes these filters automatically when Xray exits (even if it crashes). Only a copy in a dedicated folder runs as administrator, and Xray etc. are placed in `Program Files`, which normal users can't modify
- **Friend app updates are signed with a key that only your PC has (ECDSA P-256).** The friend app verifies the signature with the public key in the link before replacing itself. Even if the VPS were taken over, fake updates couldn't be distributed
- The VPS's "info service" (usage and update distribution) listens only inside the VPS (127.0.0.1) and runs as a dedicated user that can't read Xray's settings or keys. Friends can only read the usage of their own ID. Requests to switch the exit are accepted only for known IDs and fixed durations

## Not yet verified

- Behavior on real Vultr (tested with a server that imitates the Vultr API and with Ubuntu on a PC). Verified on a self-provided server (Oracle Cloud free tier, x86_64)
- Long-term stability from China (connecting, about 70 ms to YouTube and about 10 Mbps download have been verified)
- Long use of global mode with all of the PC's traffic (in a test routing only test destinations, TCP, UDP and DNS went through the relay and everything was restored after stopping). Discord voice calls themselves
- "Restore previous version" in practice (automatic updates were verified on a friend's PC in China)
- The waiting line with 4 or more people using "send game videos out through home" at once (verified in tests)
- Whether in-game videos in VRChat play with the current design (only the video ID goes through home) (downloads with yt-dlp were verified on a friend's PC in China)
- The exact format of Vultr's bandwidth API and the real allowance including the account's free bandwidth (advertised as 2 TB/month). The app calculates conservatively using only the server plan's allowance

## Known limitations

- Encrypted BitTorrent and other non-web traffic can't be fully blocked when leaving from the VPS
- YouTube blocks yt-dlp (in-game videos and downloads) as a possible "bot" from both the VPS's IP and WARP. Using yt-dlp needs "send game videos out through home"
- The friend app's normal mode only routes apps that follow the Windows proxy setting (browsers, the Discord app, etc.). UDP doesn't go through. Games and apps that ignore the proxy setting need global mode (Discord text chat, voice and screen sharing were reported to work from China in normal mode; voice probably connects directly, not through the relay)
- Global mode needs administrator rights. It can't be used from a non-administrator Windows account
- Even with "send game videos out through home" on, only YouTube opened by the game (VRChat.exe) and yt-dlp.exe goes through your home. The in-game video player ignores the proxy setting, so friends need global mode. If the friend is logged in to YouTube inside the game, that account is linked to your home IP
- Updates only work for friends connected with a new link that contains the signing public key (send a new link to friends with old links)
- Other Windows users on the same PC can use the friend app's local relay (127.0.0.1)

## Where things are stored

- `%LOCALAPPDATA%\Riftgate`: settings and per-friend usage (the API key is encrypted with Windows DPAPI), and the SSH key for the VPS
- `/usr/local/etc/riftgate/backup.json` on the VPS: settings backup (no API key; readable only by root)
- `/var/lib/riftgate-info` on the VPS: the usage table shown to friends and the friend app for distribution
- `/usr/local/etc/riftgate/limits.json` and `usage-state.json` on the VPS: this month's limits and usage, and usage not yet collected by your PC (readable only by root)
- `%LOCALAPPDATA%\RiftgateClient`: friend app settings
- `%LOCALAPPDATA%\Programs\RiftgateClient`: the friend app itself (used for auto-start, global mode and updates)
- `C:\Program Files\RiftgateClient`: Xray and Wintun for global mode (only administrators can modify them)

`settings.json` and the `ssh` folder contain your friends' links and the VPS keys. Don't send them to anyone.

## Build

Requires the .NET SDK (6 or later).

```powershell
.\build.ps1
```

It downloads Xray, verifies its SHA-256, and builds the two exe files in `dist\` (the friend app is built first and embedded in your exe). To deliver a new version to friends, raise `Version` in `client\RiftgateClient.csproj` before building. Icons can be regenerated with `tools\make-icons.ps1`.

## Support the developer

If this app helps you, supporting the developer is greatly appreciated (also available from "♥ 開発者を支援" (Support the developer) at the top right of the app).

- [Ko-fi](https://ko-fi.com/SoL5noAH) (credit card, PayPal)
- [爱发电 (Afdian)](https://afdian.com/a/SoL5noAH) (Alipay, WeChat Pay)

## License

[Riftgate Noncommercial Share-Alike License](LICENSE): you may use, modify and redistribute it for non-commercial purposes only. Distributing a modified version requires publishing its source code. For the licenses of the bundled software, see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
