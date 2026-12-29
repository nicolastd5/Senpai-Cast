# Senpai Cast

[Português](README.md) | **English**

Paste an episode link on your PC and watch it on your TV. Your phone becomes the remote and, if you like, your graphics card upscales the picture with [Anime4K](https://github.com/bloc97/Anime4K) before sending it.

It runs on Windows, works with DLNA and Chromecast TVs, and stays entirely inside your home network.

![Main screen with the link field, watched episodes, the queue and the player at the bottom. Sample data.](docs/screenshot.en.png)

## What it does

- **Plays on the TV from a link.** It accepts direct video links and pages with a player. New sites are checked by agents, which look for the episode list, direct links and iframe players (JSON or jwplayer, with subtitles in several languages when available) and try them one by one until the video opens. If the episodes can be listed and played, the site joins the supported list by itself. You can also check a site on demand under “Supported sites”. On other pages, Castor tries to find the video on its own.
- **Upscales the picture.** You choose the quality (720p to 4K, or up to 1080p on the TV) and the method: **Anime4K**, fast and true to the drawing, or **Real-ESRGAN**, which cleans up the picture far more and takes 45 minutes to 3 hours per episode on an RTX 2060.
- **Starts before it finishes.** With Anime4K, the episode opens after a small buffer and the rest is upscaled while you watch.
- **Shows what is happening.** From finding the episode to sending it to the TV, each step appears on screen as it happens, and upscaling shows the percentage and the time left.
- **Follows the TV.** Paused with the TV's own remote? The app shows the pause and the right position. If Castor crashes midway, it is reopened automatically.
- **Plays on the PC itself.** In the app, **Watch on PC** upscales the episode from the site and opens it in the player, without the TV. The player has a true full screen that covers even the Windows taskbar.
- **Prepares the next episode.** The queue processes the next one while the current one plays, and moves on by itself.
- **Lets you pick dubbed or subtitled**, when the episode has both.
- **Burns the subtitles into the video.** Subtitles embedded in MKV files show up on any TV.
- **Plays videos already on your PC.** On the TV or in the app's player, with the original picture, upscaled while you watch, or only once it is done. They can join the queue too. If you would rather keep it, it saves a 1080p, 1440p or 4K copy in a folder named `melhorados` (Portuguese for “upscaled”), next to the original.
- **Compares before and after.** The app's player shows the original and the upscaled version side by side, in sync.
- **Remembers what you watched.** The history replays an episode with one tap, and the ones already upscaled play instantly. The anime link stays in the field, and the episode list marks the ones you have seen and the last one.
- **Fits your phone.** There, the screen becomes tabs (On TV, Queue, Watched and More), with the options collapsed.
- **Speaks English and Portuguese.** It starts in your device's language, and you can switch at the top of the page (on the phone, under **More**). Each device keeps its own choice, and the app windows follow the page on the PC.
- **Browses the sites inside the app.** The **Browse** button opens a browser inside the window with an ad blocker: host lists, EasyList and AdGuard (downloaded to the PC and refreshed every 7 days), ad popups and redirects blocked, overlays hidden, and scrolling locked by ads released. You can turn blocking off in the bar itself, and the choice is saved. Found the anime or the episode? **Use this link** sends the address to Senpai Cast as if you had pasted it.

## What you need

| Item | What for |
|---|---|
| Windows 10 or 11, 64-bit | Running the app |
| [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) | Showing the window (Windows 11 already includes it) |
| Graphics card with Vulkan | Only for upscaling |
| DLNA or Chromecast TV | On the same network as the PC |

The app downloads ffmpeg, Castor and Node.js by itself on first run, if they are missing.

Upscaling encodes the video with the NVIDIA card, the AMD card or the processor, whichever works first in that order. Intel graphics use the processor, which can be slower. The screen shows what is being used while it upscales. **The AMD path has not been tested on a real card yet:** if you have one, tell us how it went in the [issues](https://github.com/nicolastd5/Senpai-Cast/issues).

## Install

Download [`SenpaiCast-Setup.exe`](https://github.com/nicolastd5/Senpai-Cast/releases/latest/download/SenpaiCast-Setup.exe) and open it. No administrator rights needed.

The installer has no paid digital signature, so Windows may show “Windows protected your PC”. If you downloaded it from this page, click **More info** and then **Run anyway**.

Prefer no installer? Download [`SenpaiCast-win-x64.zip`](https://github.com/nicolastd5/Senpai-Cast/releases/latest/download/SenpaiCast-win-x64.zip), extract it to a folder of your own, such as `C:\SenpaiCast`, and open `dist\SenpaiCast.exe`. Avoid `Program Files`, where the app cannot update itself.

The first time:

1. The **Dependencies** screen shows what is missing and installs it in the `tools/` folder, without touching the rest of the system.
2. Create a 4-digit PIN.
3. Click **Use your phone** and point the camera at the QR code. The phone must be on the same Wi-Fi.

If Windows asks about the firewall, allow it only on **private networks**.

### Updates

The app looks for new versions every 30 minutes (the first time, one minute after opening) and downloads them in the background. The swap happens when you exit, or right away if you click the notification (this stops whatever is playing). Your PIN, history, cache and `config.yaml` are kept. If anything fails, the previous version comes back.

### Build

With the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```powershell
git clone https://github.com/nicolastd5/Senpai-Cast.git
cd Senpai-Cast
dotnet publish app\SenpaiCast.csproj -c Release -r win-x64 --self-contained false -o dist
.\dist\SenpaiCast.exe
```

Keep the `dist` folder inside the project: the executable looks nearby for the interface and the Anime4K filters. A git copy does not update itself, so it never overwrites your code: use `git pull` and build again.

### Node mode (alternative)

The same server also exists in Node.js (22 or newer) as an alternative, chosen in the app's tray menu (**switch to Node** / **switch to built in**). `server.mjs` stays at the root as the reference and fallback for this mode; the native player only exists in the app.

## How to use it

Under **On TV**, paste the link and choose **Play on TV** or **Add to queue**. If the link is for a show, the episode list appears next. Playing something right away empties the queue. The player sits at the bottom on the PC and at the top on the phone.

Under **PC files**, click a video and choose **Play on TV**, **Watch on PC**, **Add to queue** or **Save upscaled copy**. In the options, clear **Upscale while watching** to see the original, or **Start before it finishes** to wait for the whole video.

In the app, **Browse** opens the sites inside the window (with an ad blocker you can turn off in the bar). On the anime or episode page, **Use this link** returns the address to the link field and carries on as if you had pasted it.

Closing the window only hides it near the clock. To quit, use **Exit** in the icon's menu or in the window's **Menu** button.

## Security

The project was made for a home network. **Do not expose its ports to the internet.**

- The PIN protects the interface (port 8090), and attempts are limited.
- Castor's API (port 8091) asks for no PIN, but only answers the PC itself.
- Port 8410 delivers the video being played to the TV. The connection is HTTP, without encryption: avoid using it on public or shared Wi-Fi.
- The PIN, history and cache stay only on your PC, outside git.

## How it works

```
phone or PC ──> server (8090) ──> Castor (API 8091, video 8410) ──> TV
                     │
                     └──> ffmpeg + Anime4K ──> upscaled video
```

| Path | What it is |
|---|---|
| `index.html` | The whole interface, for PC and phone, in both languages |
| `app/` | Windows app in C# ([details](app/README.md), in Portuguese) |
| `app/Server/` | Default server, inside the app |
| `server.mjs` | The same server in Node.js, for the app's alternative Node mode |
| `anime4k/` | Anime4K filters |
| `config.yaml` | Castor's ports |

## About the content

Senpai Cast does not host or distribute videos and is not affiliated with any site. You choose the links: use it with content you have the right to watch. DRM-protected services, such as Netflix and Crunchyroll, do not work.

## Credits

Senpai Cast brings together the work of other open source projects. The essential part is their merit:

| Project | Author | What it does here | License |
|---|---|---|---|
| [Anime4K](https://github.com/bloc97/Anime4K) | bloc97 | The filters that upscale the picture | MIT |
| [Real-ESRGAN](https://github.com/xinntao/Real-ESRGAN) and [Real-ESRGAN-ncnn-vulkan](https://github.com/xinntao/Real-ESRGAN-ncnn-vulkan) | Xintao Wang | The second upscaling method, downloaded the first time it is used | BSD 3-Clause and MIT |
| [Castor](https://github.com/stupside/castor) | stupside | Finds the video on the pages and sends it to the TV | MIT |
| [FFmpeg](https://ffmpeg.org/) | FFmpeg team | Reads, converts and encodes the videos | LGPL/GPL |
| [libplacebo](https://github.com/haasn/libplacebo) | Niklas Haas and contributors | Runs the filters on the graphics card | LGPL 2.1 |
| [FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds) | BtbN | The ready-made FFmpeg for Windows that the app downloads | MIT (scripts), GPL (downloaded build) |
| [LibVLC](https://www.videolan.org/vlc/libvlc.html) and [LibVLCSharp](https://github.com/videolan/libvlcsharp) | VideoLAN | The player that watches and compares | LGPL 2.1 |
| [qrcode-generator](https://github.com/kazuhikoarase/qrcode-generator) | Kazuhiko Arase | The QR code to open it on the phone | MIT |
| Filter lists: [AdGuard DNS](https://github.com/AdguardTeam/AdGuardSDNSFilter), [EasyList](https://easylist.to/), [EasyPrivacy](https://easylist.to/), [StevenBlack hosts](https://github.com/StevenBlack/hosts) and [Peter Lowe](https://pgl.yoyo.org/adservers/) | AdGuard, EasyList, Steven Black, Peter Lowe and contributors | Ad blocking in the built-in browser (downloaded to the PC; each list follows its own license) | CC BY-SA / LGPL (depending on the list) |

The app also uses [.NET](https://dotnet.microsoft.com/) and [WebView2](https://developer.microsoft.com/microsoft-edge/webview2/), from Microsoft, and [Node.js](https://nodejs.org/), from the OpenJS Foundation.

## License

Senpai Cast's code uses the [MIT](LICENSE) license. The Anime4K filters (`anime4k/`) and `qrcode.js` are included in the repository with the authors' original notices. The other projects are downloaded during installation and follow their own licenses.
