# Remote Desktop

Control your Windows PC from your phone, from anywhere.

1. Install the app on your PC. It shows a **permanent 9-digit code** and asks you to set a **password**.
2. On your phone, open the website, type the code and password.
3. You see your PC's screen and can tap, type, scroll and download files.

It keeps working when the PC is locked or at the sign-in screen, so you can unlock it from your phone.
The PC must be switched on and connected to the internet.

## Status

| Part | State |
|---|---|
| Connection server | Working, tested |
| Phone web app | Working, tested against the mock PC and the C# agent core |
| Windows app | Working on a real PC (screen, input, lock screen, files) |
| Android app (My PC, Find, Settings) | Built in CI; find-my-phone and screen sharing tested on a real phone, 0.7 features not yet |
| 0.7 features (camera, game mode, agent mode, Bluetooth) | Pass automated tests; not yet tested on real hardware |
| Mock PC (for testing without Windows) | Working |

## How it works

```
 Phone (web page)  ──wss──►  Server  ◄──wss──  Windows PC (background service)
        └──────────── end-to-end encrypted ─────────────┘
```

- The **server** only connects the phone to the right PC and passes encrypted bytes along.
  It never sees your password or your screen.
- The **code** says which PC to reach. The **password** proves it is you. The code alone
  is useless, so it is fine to write it down.
- After 5 wrong passwords the PC refuses all attempts for 30 seconds, doubling each time (up to 1 hour).
- The first time a phone connects, it shows the PC's **fingerprint** (e.g. `0F17 B129 D027 4872`).
  Check it matches the PC app. After that the phone remembers it and refuses to connect if
  a different PC ever answers for that code.

Full details: [docs/PROTOCOL.md](docs/PROTOCOL.md).

## What you can do from the phone

| Tab | Features |
|---|---|
| **Home** | Live battery, CPU, memory and storage · lock, sleep, restart, shut down · volume and media keys · **privacy curtain** (the PC's own monitor goes dark and its keyboard and mouse stop while you work) · open a link or print a file on the PC · shared clipboard · open apps, with a Close button |
| **Screen** | See and control the PC, including the lock screen and sign-in screen · **game mode** (H.264 video, up to 60 fps) with an on-screen game pad |
| **Files** | Search the whole PC by name in seconds · browse and download · upload from the phone |
| **AI** | Ask in plain words, or hold the mic and talk. **Agent mode** opens apps, clicks and types on the PC itself. Runs on the PC with Groq (`openai/gpt-oss-120b`, Whisper for speech); asks before anything risky |
| **Security** | Alerts (connections, wrong passwords, USB drives, sign-ins, new apps) · camera live view and **motion alarm** · **intruder photo** on a wrong Windows password · **find my laptop**: location, alarm, lost-mode message on the sign-in screen · walk-away lock (Android app, Bluetooth) · activity log · time-limited guest links |
| **Tools** | PowerShell terminal (as you or as administrator) · one-tap **macros** · schedules ("lock at 23:00") · app limits ("no games after 21:00") |

Someone else's PC: run `RemoteDesktop.exe` there without installing and click **Get help** for a
one-time code and password (gone when they close the window).

## Phone controls

| Gesture | Action |
|---|---|
| Tap | Click |
| Double tap | Double-click |
| Press and hold, let go | Right-click |
| Press and hold, then move | Drag |
| One finger drag | Move around when zoomed in |
| Pinch | Zoom |
| Two finger drag | Scroll |

The toolbar has a keyboard, special keys (Ctrl, Alt, Win, arrows, F-keys, shortcuts),
a file browser, Ctrl+Alt+Del, picture quality and monitor choice.
On Android, the Remote Desktop app includes all of this. On iPhone you can "Add to Home Screen" to use it like an app.

## Try it locally (no Windows needed)

Needs Node.js 20 or newer.

```bash
npm install
```

```bash
npm start
```

In a second terminal, start a pretend PC that shares the current folder:

```bash
npm run mock-agent -- --server ws://localhost:8080 --password "choose a password"
```

It prints a code. Open http://localhost:8080 on the same computer, enter the code and password.

Phones can't use a plain `http://192.168…` address: browsers only allow the
encryption this app uses on `https://` pages (or `localhost`). To test from a
phone, put the server online (below).

## Tests

```bash
npm test
```

```bash
npm run test:ui
```

`npm test` includes tests that run the Windows app's C# protocol code against the phone's
JavaScript. Build that first with
`dotnet build agent-windows/RemoteDesktop.InteropHost -c Release -o build/interop`
(otherwise those tests are skipped).

`test:ui` drives the phone page in a headless Chromium and needs Playwright installed.

## Android app

**Remote Desktop for Android** (`RemoteDesktop.apk` on the Releases page) is one app for
everything. It installs over the older Phone Finder app and keeps its pairing.

- **My PC**: the same remote-desktop page, with downloads saved to the phone, hold-to-talk,
  and **Share → Remote Desktop** from any app (open a link on the PC, send it a file).
- **Find**: your PC can make the phone ring at full volume (even on silent or locked), see where
  it is (and where it was last seen), and send it alerts with intruder or motion photos.
- **Settings**: show this phone's notifications on the PC (with reply), back up new photos to the
  PC over Wi-Fi, the walk-away lock, and screen sharing.

1. Install `RemoteDesktop.apk`, enter your server address and tap **Start**. Fix anything red
   in the Find tab's checklist (location "Allow all the time", no battery restrictions).
2. On the PC, open Remote Desktop → **Find my phone** → **Pair a phone**, and type the
   12-character code from the Find tab.

**Screen sharing and AI control (optional, Android 11+):** Settings → Accessibility →
**Remote Desktop screen sharing** → On. Then click **View and control screen** next to the
phone in the PC app: click to tap, drag to swipe, or type a task in the AI box ("open WhatsApp
and read my last message") and the PC's assistant does it on the phone.

Details: [docs/FIND-MY-PHONE.md](docs/FIND-MY-PHONE.md).

## AI assistant

1. Create a free API key at [console.groq.com](https://console.groq.com) → **API Keys**.
2. Paste it in the Windows app under **AI assistant** and click **Save**.

The PC talks to Groq directly; requests never pass through the connection server. The
assistant can only use a fixed set of tools (search/list/read files, send a file to the
phone, status, apps, power, media, alarm, clipboard). Closing apps, sleep, restart and
shut down always ask for confirmation on the phone.

## Windows app

Download `RemoteDesktop.exe` from the [Releases page](https://github.com/akshatinnovate-png/remote-desktop/releases)
and run it. (Every push also builds one: Actions tab → Build → Artifacts → `RemoteDesktop-windows`.)

To publish a new release: on GitHub open **Actions → Build → Run workflow**, enter a version
such as `v0.2.0`, and run it (or push a tag like `v0.2.0`). GitHub Actions runs the tests,
builds the .exe on Windows and attaches it to a new release.

1. Windows asks for administrator rights (needed to install the background service).
2. Windows SmartScreen may warn that the app is unrecognised, because it is not code-signed.
   Click **More info → Run anyway**.
3. In the window: enter your server address, click **Set password…**, then **Install and start**.
4. Write down the 9-digit code. The status line shows **Online** when it is ready.

What the installer does:
- Copies the app to `C:\Program Files\RemoteDesktop` and adds a Start menu entry.
- Creates the **Remote Desktop Agent** service (starts with Windows, runs as SYSTEM so it
  works on the lock screen and sign-in screen).
- Turns on the Windows policy that allows software to send Ctrl+Alt+Del
  (`SoftwareSASGeneration`).
- Keeps the code, identity key and password key in `C:\ProgramData\RemoteDesktop`,
  readable only by SYSTEM and administrators. Logs are in the `logs` folder there.

Optional: **Keep this PC awake when plugged in** stops sleep and hibernation on mains power,
including with the laptop lid closed.

To try it without installing the service: `RemoteDesktop.exe --console`. That mode works while
you are signed in, but not on the lock screen.

Build it yourself (Windows, macOS or Linux with the .NET 8 SDK):

```bash
dotnet publish agent-windows/RemoteDesktop.Agent -c Release -o build/windows
```

## Putting the server online

The quickest way is [Render](https://render.com): create a free account, choose
**New → Blueprint**, pick this repository, and it uses `render.yaml`. You get an address
like `https://remote-desktop-xxxx.onrender.com`. Put that address in the Windows app, and
open it on your phone.

On Render's free plan the server goes to sleep when unused and forgets its code list when
it restarts. Both are handled: the PC reconnects and re-registers its code automatically,
and the phone keeps retrying for a minute while the server wakes up. The first connection
after a quiet period can take up to a minute.

The server must be reachable from the internet over **HTTPS**, because phones
need a secure page for the encryption to work. Any Node.js host with WebSocket
support works. Settings (environment variables):

| Variable | Default | Meaning |
|---|---|---|
| `PORT` | `8080` | Port to listen on |
| `DATA_DIR` | `./data` | Where the code registry is saved. Use persistent storage |
| `TRUST_PROXY` | off | Set to `1` behind a proxy/load balancer so rate limits see real IPs |
| `VAPID_SEED` | none | Any long random text. Keeps security alerts working after the server restarts (on Render: add it and click **Generate**) |

A `Dockerfile` is included.

## Project layout

```
server/        connection server (Node.js)
public/        phone web app (HTML/CSS/JS, no build step)
public/js/protocol.js   encryption + message format, shared by everything
agent-windows/ Windows app (C#): Core = protocol, Agent = Windows service + setup window
android/       Android app (Kotlin): findcore = protocol (plain Kotlin), app = Android
tools/         reference PC agent logic + mock PC for testing
docs/          protocol spec
test/          automated tests
```
