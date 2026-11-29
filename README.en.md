<img src="docs/icon.png" width="96" align="right" alt="">

# Riftgate

[日本語](README.md) | **English** | [中文（简体）](README.zh-CN.md) | [한국어](README.ko.md)

A Windows app that lets friends far away use the internet through a VPS you set up.

> [!IMPORTANT]
> ### ⚠ Read this before use
> 1. **You need a VPS (server).** Either Vultr (pay for the time used; about $5/month at the cheapest location) or your own server (such as the Oracle Cloud free tier)
> 2. **Your friends' traffic leaves from your VPS.** With "send game videos out through home", that part leaves from your home connection. To the outside it looks like you did it, so only give links to people you trust
> 3. **Some countries and regions prohibit relays like this.** Check your local laws and the terms of your VPS and internet provider
> 4. **This is a beta.** What is not yet verified is listed in the [details](docs/DETAILS.en.md#not-yet-verified)

## Features

<img src="docs/client-zh-1.9.png" width="340" alt="Friend app window">

- **Two exe files, just buttons**: no installation. Create the VPS, change its IP and add friends in `Riftgate.exe`. Friends just paste a link into `RiftgateClient.exe`
- **Your home IP stays hidden**: friends' traffic normally leaves from the VPS. Your home PC only connects outward, so no port forwarding is needed
- **Only game videos can go through your home**: only YouTube inside VRChat (yt-dlp) can be sent out through your home connection, for a set time. Friends can choose it from their own app too (up to 3 at once, with a waiting line)
- **You choose which sites and apps go through your home**: by default only YouTube with VRChat and yt-dlp. For other uses (such as video sites only available in your country), add them under "Home exit sites and apps…" (the more you add, the more your friends' traffic and accounts get linked to your home IP)
- **Works while your PC is off**: the relay, traffic counting and per-friend limits all run on the VPS alone
- **Changing the IP doesn't drop connected friends**: their apps move to the new VPS automatically (friends who weren't connected get a new link from you)
- **The friend app updates itself**: new versions are delivered from the VPS and signed with a key only your PC has
- **4 languages**: both apps are in Japanese, Chinese, English and Korean. The setup guide you send can be in your friend's language too (with an encrypted link that hides the IP)
- **Dark mode**: both apps follow Windows' app mode (dark / light). You can also switch yourself with the ☾ / ☀ button at the bottom (right-click it to follow Windows again)
- **Update checks**: your app's "Update" button downloads the new version from GitHub, verifies its SHA-256 and replaces itself (from 1.2.5), and the friend app updates itself every time it starts

## Download

Get the two exe files from [Releases](https://github.com/SoLSN-oA-H/riftgate/releases) and run them (no installation, Windows 10/11).

| File | For |
|---|---|
| `Riftgate.exe` | You (sets up the VPS and manages friends) |
| `RiftgateClient.exe` | Your friends (Windows) |

## How to use

1. Set up a VPS in `Riftgate.exe` (paste a Vultr API key and "Create server", or "Use your own server")
2. "Add friend" → choose your friend's language → "Copy guide and encrypted link", and send it to your friend
3. Your friend pastes the link into `RiftgateClient.exe` and clicks "Connect"

You're done when the top of the window says **"● Running"**.

## Important

- Friends need the friend app's **global mode** ("route all apps") for games, voice calls and in-game videos
- YouTube blocks yt-dlp from the VPS and WARP. **In-game videos in VRChat and downloads with yt-dlp need "send game videos out through home"**, and `Riftgate.exe` must stay running meanwhile
- Each friend's limit is set automatically from the VPS's monthly traffic allowance (and can be changed later)

## More details

[Details](docs/DETAILS.en.md): setup in detail (Vultr, your own server, friends), features, security, not yet verified, known limitations, where things are stored, how to build

## Support the developer

- [Ko-fi](https://ko-fi.com/SoL5noAH) (credit card, PayPal)
- [爱发电 (Afdian)](https://afdian.com/a/SoL5noAH) (Alipay, WeChat Pay)

## License

Free to use, modify and redistribute for non-commercial purposes. **Commercial use is prohibited. Modified versions must be distributed with their source code.** ([LICENSE](LICENSE); bundled software: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md))
