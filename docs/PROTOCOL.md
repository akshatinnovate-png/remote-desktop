# Protocol (version 1)

How the phone, the server and the PC talk to each other. The JavaScript
reference implementation is `public/js/protocol.js` (shared), `public/js/session.js`
(phone) and `tools/agent-core.js` (PC). The Windows agent must match this exactly.

## Parties

- **Agent**: the PC. Has a permanent 9-digit **code**, a long-term **identity key**
  (ECDSA P-256) and a **password key** (PBKDF2 of the owner's password).
- **Phone**: the web app. Knows the code and the password.
- **Server**: relays bytes. Never learns the password or anything inside a session.

## Server endpoints (WebSocket)

| Path | Who | Purpose |
|---|---|---|
| `/ws/agent` | agent | Control socket, kept open permanently |
| `/ws/phone?code=482913557` | phone | One per connection attempt |
| `/ws/relay?sid=…&token=…` | agent | One per phone session, piped to the phone socket |

All control messages are JSON text frames.

### Agent registration (`/ws/agent`)

1. Server → agent: `{"t":"challenge","v":1,"nonce":"<b64 32 bytes>"}`
2. Agent → server: `{"t":"register","code":"482913557","idKey":"<b64 65-byte raw P-256 public key>","sig":"<b64 64-byte r||s>"}`
   where `sig = ECDSA-SHA256(identity, "prd-register-v1" || nonce || ascii(code))`.
3. Server → agent: `{"t":"registered","code":"…"}` or
   `{"t":"register-failed","reason":"code-taken"|"bad-signature"|"rate-limited"}`.

The first key to register a code owns it (stored in `DATA_DIR/registry.json`).
A newer connection with the same key replaces the older one.

Codes are 9 digits and never start with 0.

### Starting a session

1. Phone opens `/ws/phone?code=…`. Server replies with one of:
   `{"srv":"waiting"}` (PC asked to connect), `{"srv":"offline"}`, `{"srv":"bad-code"}`,
   `{"srv":"busy"}` (3 sessions already), then closes in all but the first case.
2. Server → agent control socket: `{"t":"session","sid":"<hex>","token":"<hex>","ip":"<phone ip>"}`.
   The agent may decline with `{"t":"reject","sid":"…","reason":"busy"}`.
3. Agent opens `/ws/relay?sid=…&token=…` within 15 s (otherwise phone gets `{"srv":"timeout"}`).
4. Server → phone: `{"srv":"ready"}`. From now on the server pipes every frame
   unchanged in both directions and sends nothing else on these sockets.

## Inside the pipe

### Handshake (JSON text)

1. Agent → phone:
   ```json
   {"t":"hello","v":1,"name":"DESKTOP-1234","idKey":"<b64>","eph":"<b64 65 bytes>",
    "nonce":"<b64 32 bytes>","salt":"<b64 16 bytes>","iterations":310000,"sig":"<b64 64 bytes>"}
   ```
   - `eph`: fresh ECDH P-256 public key (uncompressed raw, 65 bytes) for this session.
   - `salt`, `iterations`: PBKDF2 parameters of the stored password key.
   - `sig = ECDSA-SHA256(identity, "prd-hello-v1" || eph || nonce || salt || u32be(iterations))`.
2. Phone checks:
   - `sig` verifies against `idKey`.
   - If the phone has a pinned `idKey` for this code and it differs, abort ("identity changed").
   - If there is no pinned key, show the fingerprint and wait for the user to confirm.
     Fingerprint = first 8 bytes of `SHA-256(idKey)` as upper-case hex in groups of 4
     (`0F17 B129 D027 4872`). The PC app shows the same string.
3. Both sides compute:
   ```
   pwKey  = PBKDF2-HMAC-SHA256(NFC(password), salt, iterations, 32 bytes)
   shared = ECDH(own ephemeral private, other ephemeral public)      (32-byte x-coordinate)
   key    = HKDF-SHA256(ikm = shared || pwKey, salt = nonce,
                        info = "prd-session-v1" || agentEph || phoneEph, 32 bytes)  -> AES-256-GCM
   ```
   The agent stores only `salt`, `iterations` and `pwKey`, never the password.
4. Phone → agent: `{"t":"auth","eph":"<b64 phone ephemeral>","proof":"<b64 record>"}`
   where `proof` is the phone's first encrypted record (counter 0) containing the
   JSON message `{"t":"auth","proof":"prd-auth-v1"}`.
5. Agent decrypts `proof`. On failure it sends plaintext
   `{"t":"denied","reason":"password","retryAfter":<seconds or 0>}` and closes.
   During a lockout it sends `{"t":"denied","reason":"locked-out","retryAfter":N}`
   without checking. Lockout: 5 free failures, then 30 s doubling per further
   failure, capped at 1 hour; reset on success. Counted per agent, not per phone.
6. On success the agent sends its first encrypted record (counter 0): a `welcome` message.

### Encrypted records (binary frames)

```
record = IV (12 bytes) || AES-256-GCM(key, IV, plaintext) (ciphertext || 16-byte tag)
IV     = [direction][0][0][0][counter: u64 big-endian]
direction: 1 = phone→agent, 2 = agent→phone
```
Each side counts its own records from 0. The receiver rejects any record whose IV
is not exactly `[peer direction, 0,0,0, next expected counter]`, which stops replay,
reordering and reflection. Any failure closes the session.

### Plaintext messages

First byte is the type:

| Byte | Type | Layout |
|---|---|---|
| 1 | JSON | UTF-8 JSON object |
| 2 | Frame | `id u32, streamW u16, streamH u16, x u16, y u16, w u16, h u16`, then JPEG bytes (all big-endian) |
| 3 | File chunk | `rid u32`, then raw bytes |
| 4 | Frame (changed areas) | `id u32, streamW u16, streamH u16, count u16`, then per rectangle `x u16, y u16, w u16, h u16, len u32` and `len` JPEG bytes |
| 5 | Media | `channel u8, seq u32, flags u8`, then the payload: channel 1 = a camera JPEG, channel 2 = one H.264 access unit (Annex B; flags bit 0 = key frame, which carries SPS/PPS) |

A frame's JPEG covers the rectangle `(x, y, w, h)` of a `streamW × streamH` image
of the current monitor. Type 4 carries only the rectangles that changed since the
previous update (the Windows agent compares 64×64 tiles); the phone decodes them all,
draws them together and acknowledges the update once. Agents send the whole image when
the picture size changes, when asked to (`view`), or when most of the screen changed.
Phones accept both type 2 and type 4.

### Phone → agent JSON

| Message | Meaning |
|---|---|
| `{"t":"view","screen":0,"maxW":1600,"quality":0.6}` | Pick monitor, max stream width (320–3840), JPEG quality (0.1–0.95) |
| `{"t":"ack","id":17}` | Frame drawn. The agent keeps at most 3 frames un-acknowledged |
| `{"t":"ping","ts":1234.5}` | Latency check; the agent answers `{"t":"pong","ts":…}` with the same value |
| `{"t":"mouse","k":"move"\|"down"\|"up","x":0.5,"y":0.25,"b":0}` | `x`,`y` are 0–1 on the current monitor; `b` 0 left, 1 middle, 2 right |
| `{"t":"wheel","dx":0,"dy":120}` | Scroll, in phone CSS pixels. Positive `dy` scrolls down. Agent maps ~40 px to one wheel notch |
| `{"t":"text","s":"hello"}` | Type Unicode text (≤ 4096 chars) |
| `{"t":"key","key":"c","mods":["ctrl"]}` | Press and release a key with modifiers (`ctrl`,`alt`,`shift`,`win`). Key names follow `KeyboardEvent.key`: `Enter`, `Backspace`, `Tab`, `Escape`, `Delete`, `Home`, `End`, `PageUp`, `PageDown`, `ArrowLeft`/`Right`/`Up`/`Down`, `F1`–`F12`, `PrintScreen`, or a single character |
| `{"t":"sas"}` | Ctrl+Alt+Del (secure attention sequence) |
| `{"t":"fs-drives","rid":1}` | List drives |
| `{"t":"fs-list","rid":2,"path":"C:\\Users"}` | List a folder |
| `{"t":"fs-get","rid":3,"path":"C:\\Users\\me\\a.pdf"}` | Download a file |
| `{"t":"fs-ack","rid":3}` | One file chunk received. The agent keeps at most 8 chunks (256 KB each) un-acknowledged |
| `{"t":"fs-cancel","rid":3}` | Stop a download |

Agents ignore message types they do not know.

### Agent → phone JSON

| Message | Meaning |
|---|---|
| `{"t":"welcome","v":1,"name":"…","screens":[{"w":1920,"h":1080,"primary":true,"name":"…"}],"status":{…}}` | Session open |
| `{"t":"status","desktop":"normal"\|"locked"\|"login"\|"secure"}` | What Windows is showing (sent when it changes) |
| `{"t":"fs","rid":1,"ok":true,"path":null,"parent":null,"entries":[{"n":"C:","d":true,"path":"C:\\","free":123}]}` | Drives (each has `path`) |
| `{"t":"fs","rid":2,"ok":true,"path":"C:\\Users","parent":"C:\\","sep":"\\","entries":[{"n":"me","d":true,"s":0,"m":1700000000000}]}` | Folder listing. `parent` is `null` at a drive root |
| `{"t":"fs","rid":2,"ok":false,"error":"Access denied"}` | Listing failed |
| `{"t":"file-start","rid":3,"name":"a.pdf","size":12345}` | Download begins; chunks follow as type-3 records |
| `{"t":"file-end","rid":3}` / `{"t":"file-error","rid":3,"error":"…"}` | Download finished / failed |

### Dashboard, files, assistant, sharing (owner only)

The `welcome` message also carries `role` (`owner`/`guest`), `perm` (`view`/`control`),
`features` (what this PC app supports), `ai` (assistant available) and `alerts` (this
phone gets alerts). The phone sends `device` (a random id) inside the auth proof.
Guests authenticate with `{"t":"auth", …, "guest":"<id>"}` and use
`SHA-256(secret)` instead of the password key; they may only view (and with `control`,
use mouse and keyboard).

| Phone → PC | PC → phone |
|---|---|
| `{"t":"stream","on":false}` pause screen updates while the screen isn't shown | |
| `{"t":"action","rid","name"}` lock, sleep, restart, shutdown, vol-up, vol-down, mute, play-pause, next, prev, alarm-start, alarm-stop | `{"t":"result","rid","ok","error"?}` |
| `{"t":"sysinfo","rid"}` | `{"t":"sysinfo","rid","ok","battery":{percent,charging}\|null,"cpu","memory":{used,total},"disks":[…],"uptime","user","os","volume","alarm"}` |
| `{"t":"apps","rid"}` / `{"t":"app-close","rid","pid"}` | `{"t":"apps","rid","apps":[{pid,name,title,mem}]}` / `result` |
| `{"t":"clip-get","rid"}` / `{"t":"clip-set","rid","text"}` | `{"t":"clip","rid","text"}` / `result` |
| `{"t":"fs-search","rid","q"}` / `{"t":"fs-search-cancel","rid"}` | `{"t":"fs-hits","rid","items":[{n,path,d,s,m}],"done"?,"partial"?}` (streamed) |
| `{"t":"up-start","rid","name","size","folder"?}`, then type-3 chunks (≤ 8 unacknowledged), `{"t":"up-end","rid"}` or `up-cancel` | `{"t":"up-ready","rid","path","window"}`, `{"t":"up-ack","rid"}` per chunk, `{"t":"up-done","rid","path"}` / `{"t":"up-error","rid","error"}` |
| `{"t":"ai","rid","text"}`, `{"t":"ai-confirm","cid","ok"}`, `{"t":"ai-reset"}` | `{"t":"ai-step","rid","label"}`, `{"t":"ai-ask","rid","cid","text"}`, `{"t":"ai-reply","rid","text"}` / `{"t":"ai-error","rid","error"}`, `{"t":"file-offer","rid","name"}` then a normal download with that rid |
| `{"t":"guest-create","rid","label","hours","perm"}`, `guest-list`, `guest-revoke` | `{"t":"guest","rid","id","secret","perm","label","expires"}`, `{"t":"guests","rid","guests":[…]}`, `result` |
| `{"t":"alerts","rid","sub":<PushSubscription JSON>\|null}` | `result` |

Guest link: `https://<server>/#g=<code>.<id>.<secret>.<first 8 hex of fingerprint>`.

Security alerts: the PC sends `{"t":"notify","sub","title","body"}` on its control socket;
the server delivers it with Web Push (VAPID) and answers `{"t":"notify-gone","endpoint"}`
when a subscription has expired. `GET /api/push-key` returns the VAPID public key.


### Extra features (owner only, Windows app 0.7+)

`welcome` lists the supported operations in `ops`. The phone calls one with
`{"t":"x","rid","op","args":{…}}` and gets `{"t":"x","rid","op","ok":true,…reply}` or
`{"t":"x","rid","op","ok":false,"error":"…"}`. Long-running ones push
`{"t":"xs","op",…}` messages. The PC may ask a yes/no question with
`{"t":"x-ask","cid","title","text"}`; the phone answers `{"t":"ai-confirm","cid","ok"}`.

| op | args → reply |
|---|---|
| `curtain` | `{on}` → `{on}`: black cover on the PC's monitors (left out of capture) and local input blocked; off when the phone disconnects |
| `open` / `print` | `{target}` (http(s) URL or path) / `{path}`; run as the signed-in user |
| `keyx` | `{key, down}` hold or release a key (game pad); `{key:"*release"}` releases all |
| `term-start` | `{admin}` → `{id}`; output arrives as `xs` `{op:"term",id,data}`, `{done,cwd}` after each command, `{exit}` |
| `term-in` / `term-break` / `term-stop` | `{id, cmd}` / `{id}` → `{id}` (fresh shell) / `{id}` |
| `macro-list` | → `{macros, running, presets}` |
| `macro-save` / `macro-delete` | `{macro:{id?,name,steps:[{kind:"action"\|"open"\|"ps"\|"keys"\|"text"\|"wait",…}]}}` / `{id}` |
| `macro-run` / `macro-cancel` | `{id}` → `{run}`; `xs` `{op:"macro",run,done,error?}` when finished / `{run}` |
| `sched-list` | → `{schedules:[{id,name,time,days,action,macro,enabled}], limits:[{id,app,from,to}]}` |
| `sched-save` / `sched-delete` | `{schedule}` / `{id}` |
| `limit-save` / `limit-delete` | `{limit:{app,from?,to?}}` / `{id}` |
| `activity` | `{count}` → `{events:[{at,kind,text}], alerts:{usb,signin,installs,limits,intruder,wrongpw}}` |
| `alert-settings` | `{usb?,signin?,…}` → `{alerts}` |
| `cam-list` | → `{cameras:[{id,name}], cctv, sensitivity}` |
| `cam-start` / `cam-stop` | `{id?, fps}` → `{w,h}`; pictures arrive as media channel 1 |
| `cam-snap` | → `{id, jpeg}` (base64) |
| `cctv` | `{on, sensitivity 1–5}` → `{on}`: motion alarm, photo + alert on movement |
| `captures` / `capture-get` / `capture-delete` | → `{items:[{id,kind,at,size}]}` / `{id}` → `{jpeg}` / `{id\|"all"}` |
| `locate` | → `{lat,lon,acc,source,at,city?,note?}` (Windows location, else the internet connection's area) |
| `lost` | `{on, message, alarm}` → `{on}`: locks and shows the message on the sign-in screen |
| `video-start` | `{screen,maxW,fps,kbps}` → `{w,h,codec,fps}`; H.264 on media channel 2; the phone sends `{"t":"vack","seq"}` as it decodes |
| `video-stop` / `video-key` | stop / ask for a key frame |
| `prox` / `phones` | `{on?, seconds?}` → `{prox}` / → `{linked, prox, phones:[{code,name,near,seen,rssi}]}` |
| `ui-snapshot` | → `{text}`: the screen as the assistant sees it |

Assistant: `{"t":"ai","rid","text","agent":true}` lets it operate the screen (UI Automation
tools); `{"t":"ai-voice","rid","audio":<base64>,"mime","agent"?}` transcribes first (Whisper on
Groq) and answers `{"t":"ai-heard","rid","text"}`; `{"t":"ai-stop"}` stops the current answer.
