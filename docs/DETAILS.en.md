# Riftgate details

[日本語](DETAILS.md) | [English](DETAILS.en.md) | [中文（简体）](DETAILS.zh-CN.md) | [한국어](DETAILS.ko.md)

[← Back to README](../README.en.md)

## How to use

### You (Riftgate.exe)
1. Create a [Vultr](https://www.vultr.com/) account and register a payment method
2. In Vultr, go to Account → API, create an API key and **add your own IP under Access Control**
3. Start `Riftgate.exe`, paste the API key, choose a location and click "Create server" (about 5 minutes)
   - A location **close to both you and your friends** works best
4. "Add friend" → enter a name and choose the app your friend uses → choose your friend's language (Chinese, English, Korean, Japanese) → "Copy guide and encrypted link", and send it to your friend
   - **App**: with "Riftgate app (Windows, Android)" you can limit how many devices can use one link (2 at first). With "Other apps (iPhone, etc.)" there is no device limit (other apps cannot register devices)
   - The **encrypted link** (`riftgate://…`) hides both `vless://` and the server IP. It is meant to avoid automatic checks in WeChat or QQ, and only the friend app (1.2 or later) can read it. The key is built into the app, so it is not a strong secret
   - Other apps cannot read encrypted links, so send the QR code or the "link for other apps" (which contains the IP). These two are not shown for friends with a device limit (other apps cannot connect for them)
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
- **Windows**: start `RiftgateClient.exe` → paste the link → "Connect". Normally, apps that follow the Windows proxy setting (browsers, the Discord app, etc.) go through the relay. When "where friends are" (see Features below) is China, sites in mainland China and QQ / WeChat connect directly, without the relay
  - "Connect games directly (when using an accelerator)" (on by default): in normal mode, the game's (VRChat's) login and world downloads connect directly instead of through the relay. Game accelerators keep working and relay traffic is not used. When off, these go through the relay and conflict with accelerators (game match traffic never goes through the relay in normal mode either way; in-game videos need global mode either way). It can be switched while connected. It is an exception in the Windows proxy setting, so **it has no effect in global mode** (it turns grey and says so). Only VRChat is in the list for now; other games will be added when they conflict. Accelerators are used in China, so **it only appears when where friends are is China** (outside China, games also go through the relay)
  - **Global mode** ("All apps (incl. game videos; needs admin)"): creates a virtual network adapter (Wintun) and sends all of the PC's traffic (including UDP, voice and games) through the relay. Requires administrator approval (asked every time you connect). **YouTube inside the game (VRChat) only plays in global mode with "send game videos out through home" turned on** (YouTube refuses playback from the VPS's IP and WARP). Works together with game accelerators
  - While connected, "Speed test" measures the round-trip time (ms) to the VPS and to YouTube, and the download speed (Mbps). The result can be copied and sent
   - While connected, the app shows the latency (measured again every minute) and the current speed (↓ down, ↑ up, every 2 seconds). The current speed only counts the traffic that actually flows, so it adds no extra traffic (nothing is counted while the window is closed; Windows 1.17.5 and Android 0.4.4 or later)
  - The window shows **this month's usage and limit** (updated by the VPS every minute)
  - **When it can't connect, it tells you why**: whether the server can't be reached (stopped, or its IP changed) or it was reached but refused (old link, removed, or this month's limit). If the last usage it saw had reached the limit, it says the limit may be the reason
  - From the "game video (yt-dlp)" line, friends can **send in-game videos and yt-dlp downloads out through your home connection** themselves, for 30 minutes to 24 hours (switches within about 3 minutes, with a seconds counter while waiting; in-game videos in VRChat need global mode)
  - **Every time it starts, it checks for a new version and installs it before use** (old versions cannot connect; if the server can't be reached to check, it works as is). The "Update" link also checks. The previous version can be restored with "Restore previous version" in the tray menu (a restored version is not reinstalled automatically)
- **Android** (8.0 or later, 64-bit): install `Riftgate-android-<version>.apk`, paste the link or scan the QR code → "Connect". All apps on the phone go through the relay (it uses Android's VPN feature; you are asked for permission the first time). When where friends are is China, Chinese sites and QQ, WeChat and payment / shopping apps (Alipay, Taobao, JD, banks, DiDi, etc.) stay outside the VPN and use the normal connection. PayPal is outside the VPN in every country (it dislikes VPN IPs). It also shows usage and has "Manage devices…". There is no automatic update (install new versions from Releases)
- **iPhone and other apps**: scan the QR code with an app that supports VLESS (Reality), such as Shadowrocket, [Hiddify](https://github.com/hiddify/hiddify-app) or v2rayNG. Only friends added with "Other apps", or set to 0 (no limit) in "Devices…", can use them (with a device limit the Riftgate app registers the device to connect, so other apps cannot connect)

## Features

- **Change IP**: creates a new VPS, then deletes the old one. **Friend apps that are connected at that moment (1.12 or later) move to the new VPS automatically** (your PC places each friend's new link on the old VPS, signed with the key only your PC has, and waits about 90 seconds before deleting the old VPS. Vultr bills by the hour, so the wait costs nothing extra). Send a new QR code to friends who weren't connected
- **Send game videos out through home**: per friend, 30 minutes to 24 hours. When the time is up, the VPS switches back automatically. The friend app sends only game videos with a separate ID (a per-friend "video ID", received automatically at startup), and the VPS sends only that ID's YouTube traffic to your home. Browsers and other apps keep the normal ID, so they never go through your home (friend app 1.8 or later). **Friends can choose it from their own app too** (the "game video (yt-dlp)" line, 1.9 or later). The friend app only leaves a request on the server; your PC picks it up at its next check (every 2 minutes) and switches. If your PC is not running, nothing switches, and the friend's window says so. Requests older than 15 minutes are ignored. **Up to 3 people can use your home at the same time**; from the 4th person on, they wait in line (the friend's window shows their position). When someone is waiting, a spot is freed within 10 minutes of them joining: if someone's time ends naturally before then, nobody is cut short; otherwise **the person who has been using it the longest** (who started first) is cut short (people who just started are left alone). When a spot opens, the first person in line starts automatically. Only when you choose it from your own menu can you go over the limit (you'll be asked to confirm). Friends can switch it themselves **up to 6 times per hour each** (every switch reloads the relay on the server, which briefly interrupts everyone's connection). The friend's menu shows how many switches are left, and when they run out, when they can switch again. It can't be selected while sending or switching, so repeated clicks don't waste switches. Only friends who are allowed can choose it from their own app (for everyone: "Manage server ▾" → "Let friends use the home exit themselves"; per friend: the friend's "Manage…" → "Home exit"). Friends who are not allowed do not see "Use friend's home connection", and the server refuses their requests. Turning it off stops that friend's current home exit and queue place. You can still choose it for them from your own "Change exit"
- **Home exit sites and apps**: set them with "Home exit sites and apps…" below the friend list (one per line; by default the YouTube sites and VRChat.exe / yt-dlp.exe). Sites are names only (pasted URLs are reduced to the name); apps are exe names (case-sensitive). Up to 50 sites and 30 apps. Friend apps use the new list from their next reconnect. "Reset" restores the defaults
- **Per-friend traffic limits**: by default, the VPS's monthly allowance × 0.95 ÷ number of friends. Select a friend and use "Change limit" (also on right-click) to set that friend's own limit (GB). Friends without their own limit share the rest equally. Friends who go over are stopped automatically (the VPS stops them even if your PC is off) and are restored on the 1st of each month (UTC). With your own server, the overall allowance can also be changed later. **You can select several friends** (Ctrl or Shift + click, Ctrl + A for everyone); "Change limit" and "Remove" apply to all of them at once. With "Change amount per friend…" you can set a fixed amount (GB): friends without a limit set by hand get that amount instead of an equal split (friends you add later too). If the limits add up to more than 95% of the allowance, you get a warning before setting it or adding a friend ("raise the allowance or lower the amounts"), and the note below the list turns red
- **Where friends are**: "Manage server ▾" → "Where friends are". Sites of the chosen country (banks, government, shopping, etc.) skip the relay and use your friend's normal connection (so they don't see an IP from an unusual country and block the login or ask for extra checks). The choices are **Auto** (the default, recommended), choose a country, and all via relay. With Auto, the friend app decides on each device in this order: (1) if the server has decided from the source IP that it is China, China; (2) if the device shows a strong sign of being in a censored country (China, Russia, Iran) — time zone, Windows region; on Android, the country of the mobile network and SIM — that country, even with an IP elsewhere (using another VPN inside the country gives an IP elsewhere); (3) it tries to reach Google and YouTube directly (without the relay): if neither works it is China (or Russia / Iran if the IP is there; it tries once more first, so a single failure does not count); (4) if it works, the country the server decided from the source IP (until that arrives, the Windows "Country or region", or on Android the country of the mobile network or SIM; if none, all via relay). The display language and formats (such as Simplified Chinese) are not used, because people outside a country who use its formats would be mistaken for being there. The server decides the IP country right after the friend app connects, and the app checks it a few seconds later and reconnects right away if the rules should change (friend app Windows 1.17 / Android 0.4 or later; older apps only know "China" and "Outside China" = all via relay). Whether an IP is Chinese is looked up on the server with Xray's country IP list (geoip.dat) bundled with this app, without asking any outside service, and the IP itself is not stored. Other countries' names and IP ranges come from the public lists of the five IP registries (APNIC, ARIN, RIPE NCC, LACNIC, AFRINIC), which the server downloads in bulk every 7 days (friends' IPs are not sent anywhere). They tell where an IP is registered, so a foreign VPN or cloud IP shows its registration country. The host's "Country" column shows the country the app decided (the IP country for all via relay or older apps). It leans towards the censored country because deciding another country while there would make QQ / WeChat and banks see a Japanese IP (the opposite mistake only makes that country's sites connect directly, which hardly matters). If it is wrong, you can set the country for everyone, or per friend with the friend's "Manage…" → "Change country" (several friends at once; friends without their own setting use the default). Friend apps pick this up the next time they read their usage (within a few minutes while connected) and reconnect
  - China: sites in mainland China and QQ / WeChat (on Android, also payment and shopping apps) skip the relay, and Chinese site names are looked up with a Chinese DNS server. "Connect games directly" also appears on Windows
  - Russia / Iran: the bundled list of that country's sites (banks, government, payments, etc.), its domains (.ru, .ir, etc.) and its IPs skip the relay
  - Other countries: the country's domain (.jp for Japan) and its IPs skip the relay (banks that don't use the country domain are direct too if the site is on an IP in that country)
  - All via relay: only the home network (LAN) is direct; everything else goes through the relay
- **Rename friends**: right-click a friend → "Rename…". Only the name shown on your side changes; the friend's link and settings stay the same
- **Device limit per link**: 2 devices per friend by default. The friend app (Windows 1.13 or later) registers its device with the server automatically the first time it connects and gets an ID just for that device (your friend does not need to do anything). When the limit is reached, the friend's app says to ask you to remove a device they no longer use. Right-click a friend → "Devices (N / 2)…" to change the number (0 = no limit, up to 10) or remove devices. The server decides registrations by itself, so it works while your PC is off. For friends added in 1.3.0 or later, the link itself (the invite key) can only be used to register and to read usage and updates, from the start (a passed-on link cannot be used on more devices than the limit). Existing friends keep working as before until they register a device (the Windows friend app updates itself at startup and registers). Once a friend has registered, the invite key alone stays unusable even if all devices are removed. **Friends can remove their own devices** (like deactivating a license. "Manage devices" in the friend app lists the devices using the link, with type and last use, and removes them: on Windows, "Manage devices" in the window or right-click the tray icon → "Manage devices…"; on Android, "Manage devices…" on the screen. This device can be removed at any time; other devices only after a day without use). The free slot can then be used by another device, so friends can switch devices by themselves. Only the device itself can do this (it asks with a key only that device has, so nobody else can remove it). If devices are lost, connecting from a new device shows the devices using the link (type and last use), and a device **not used for a day** can be selected, removed and replaced right away (devices in regular use cannot be removed, so a passed-on link cannot take them over). The host's "Devices…" list also shows, for each device, the country decision (China / outside China and what decided it), the IP country (Japan, etc.), the current speed and this month's traffic (speed every 2 seconds while the window is open, the rest every 2 minutes; the main friend list also has "Country" and "Speed" columns, and "Country" shows names such as Japan; friend app Windows 1.16.1 / Android 0.3.0 or later)
- **Usage**: shows "in use", exit, and today's and this month's traffic for each friend (updated every 2 minutes)
- **Settings backup**: friends' names and usage are also backed up on the VPS. If the settings on your PC break, you can restore them by entering the API key (friends' links stay the same)
- **Friend app distribution**: the latest friend app built into `Riftgate.exe` is placed on the VPS, and friend apps download it through the relay (friends can update even if they can't reach GitHub)
- **YouTube via Cloudflare WARP**: YouTube sometimes refuses video requests from data-center IPs (the VPS), for example from in-game video players. So the VPS registers with the free Cloudflare WARP automatically and sends only YouTube traffic through it (registration is done from the VPS; your home IP is not used). When WARP is refused too, use "send game videos out through home"
- **Works while your PC is off**: the relay runs on the VPS alone, so friends can use it even when your PC is off. The VPS also counts traffic every minute, **stops friends who go over their limit, and restores them when the month changes**. The usage shown in the friend app is updated every minute too. When you turn your PC on, it collects the usage from while it was off

## Security

- Friends **cannot reach the inside of the VPS, Vultr's management addresses, your home LAN, your home PC, or your home's global IP** (IPv6 is not used when going out through your home)
- Traffic sent out through your home is **only YouTube traffic of the video ID (TCP 80/443, UDP 443)** (the game's own traffic goes out from the VPS, so the game doesn't disconnect while this is on). Unencrypted BitTorrent and outgoing mail are blocked on both exits
- The tunnel to your home is **only opened while some friend is set to go out through your home**
- The initial setup handed to Vultr when creating the VPS **contains no encryption keys or friend IDs**. They are sent over SSH after startup
- The VPS's SSH **does not accept passwords, and Vultr's firewall opens it only to your home IP**. Your PC trusts only the host key it created
- Xray on the VPS runs as a restricted user with OS restrictions (it can't connect to internal addresses, etc.). Logs are kept in memory only, and visited sites are not recorded
- The friend app doesn't leak the sites being visited to the local DNS, and always restores the Windows proxy setting even after a crash. The link is stored encrypted with Windows DPAPI. Server IPs are masked in the friend app's log (e.g. `*.*.*.68`), so logs and screenshots can be shared safely
- In global mode, DNS and IPv6 that don't go through TUN are blocked with the Windows Filtering Platform (WFP). Windows removes these filters automatically when Xray exits (even if it crashes). Only the copy of this app and Xray etc. placed in `Program Files`, which normal users can't modify, run as administrator (the copy in the dedicated folder copies itself there the first time, and once after each new version). While running as administrator, the app doesn't write to your user folder and doesn't update itself (it updates when you reopen it normally)
- **Friend app updates are signed with a key that only your PC has (ECDSA P-256).** The friend app verifies the signature with the public key in the link before replacing itself. Even if the VPS were taken over, fake updates couldn't be distributed
- **The new link after an IP change is signed with the same key.** The friend app only switches to a link with the same ID and public key and a valid signature, so even a hijacked old VPS can't redirect friends elsewhere
- The VPS's "info service" (usage and update distribution) listens only inside the VPS (127.0.0.1) and runs as a dedicated user that can't read Xray's settings or keys. Friends can only read the usage of their own ID. Requests to switch the exit are accepted only for known IDs and fixed durations
- **Updates of your app (Riftgate.exe) are signed with the author's key (ECDSA P-256)** (from 1.3.0). Besides GitHub's SHA-256, the app checks this signature (Riftgate.exe.sig) before replacing itself. Even if the GitHub account is taken over, a fake version is not installed
- Riftgate.exe does not start if a file such as `QRCoder.dll` is in the same folder (so that a fake DLL placed in the Downloads folder is never loaded)
- The Android friend app's local entrance (127.0.0.1) has a key made at every start. Apps kept outside the VPN, such as QQ and WeChat, cannot use it (and cannot learn the server IP). Links passed in from other apps or web pages are always confirmed before use
- Device registration accepts at most 3 pending requests and 20 answers per friend (one friend sending many requests cannot stop other friends from registering)

## Not yet verified

- Behavior on real Vultr
- Whether connected friend apps move to the new server automatically when you change the IP on real Vultr (tested with two local relays, including that a forged signature is refused)
- Long-term stability
- Long use of global mode with all of the PC's traffic, and Discord voice calls through it
- "Restore previous version" in practice
- The waiting line with 4 or more people using "send game videos out through home" at once
- Whether in-game videos in VRChat play with the current design (only the video ID goes through home)
- The exact format of Vultr's bandwidth API and the real allowance including the account's free bandwidth (advertised as 2 TB/month). The app calculates conservatively using only the server plan's allowance
- The automatic "where friends are" check on real devices inside China (the rules were checked only on this PC and in local tests)
- Whether the signed release of the Android app can be installed over the earlier test build (a different signature cannot update it, so the test build has to be uninstalled once)
- Device registration on a real server (checked with a local relay and info service: registering, a second device, the limit being full, no limit, and that the invite key can no longer go online after registering)

## Known limitations

- Encrypted BitTorrent and other non-web traffic can't be fully blocked when leaving from the VPS
- YouTube blocks yt-dlp (in-game videos and downloads) as a possible "bot" from both the VPS's IP and WARP. Using yt-dlp needs "send game videos out through home"
- The friend app's normal mode only routes apps that follow the Windows proxy setting (browsers, the Discord app, etc.). UDP doesn't go through. Games and apps that ignore the proxy setting need global mode
- Global mode needs administrator rights. It can't be used from a non-administrator Windows account
- Even with "send game videos out through home" on, only YouTube opened by the game (VRChat.exe) and yt-dlp.exe goes through your home. The in-game video player ignores the proxy setting, so friends need global mode. If the friend is logged in to YouTube inside the game, that account is linked to your home IP
- Updates only work for friends connected with a new link that contains the signing public key (send a new link to friends with old links)
- Other Windows users on the same PC can use the friend app's local relay (127.0.0.1)
- A removed device registers again the next time it connects, if there is a free slot (removing is for freeing slots of devices that are no longer used). If a link has been passed to someone else, delete that friend, add them again, and send the new link
- Encrypted links (riftgate://…) and Riftgate QR codes only keep vless:// and the server IP from showing in chats. Anyone who examines the app can decode them. Send links only to people you trust, directly
- The device limit counts device IDs. It cannot stop a friend from extracting an ID from their own device and copying it to another one (it does stop ordinary link sharing)

## Where things are stored

- `%LOCALAPPDATA%\Riftgate`: settings and per-friend usage (the API key is encrypted with Windows DPAPI), and the SSH key for the VPS
- `/usr/local/etc/riftgate/backup.json` on the VPS: settings backup (no API key; readable only by root)
- `/var/lib/riftgate-info` on the VPS: the usage table shown to friends and the friend app for distribution
- `/usr/local/etc/riftgate/limits.json` and `usage-state.json` on the VPS: this month's limits and usage, and usage not yet collected by your PC (readable only by root)
- `%LOCALAPPDATA%\RiftgateClient`: friend app settings (the Android app keeps them inside the app; the link is encrypted with a key in the Android keystore)
- `%LOCALAPPDATA%\Programs\RiftgateClient`: the friend app itself (used for auto-start, global mode and updates)
- `C:\Program Files\RiftgateClient`: the copy of this app, Xray and Wintun for global mode (only administrators can modify them). The `run` folder inside holds the settings and log used in global mode (only administrators can read or write it; you can read the settings)

`settings.json` and the `ssh` folder contain your friends' links and the VPS keys. Don't send them to anyone.

## Build

Requires the .NET SDK (6 or later).

```powershell
.\build.ps1
```

It downloads Xray, verifies its SHA-256, and builds the two exe files in `dist\` (the friend app is built first and embedded in your exe). To deliver a new version to friends, raise `Version` in `client\RiftgateClient.csproj` before building. Icons can be regenerated with `tools\make-icons.ps1`. 

The Android app is built with `android\build.ps1` (needs Go, JDK 21 and the Android SDK, as described in the script). With `-Release` it signs the APK with a key kept outside the repository and puts it in `dist\`.
