# Find my phone

The Android **Phone Finder** app (`android/`) lets your PC ring your phone and see
where it is. Reference code: `server/device-crypto.js` (JS), `PhoneLink.cs` (PC),
`android/findcore` (phone), `tools/fake-phone.js` (test phone).

## What it can and can't do

- **Ring:** plays a siren on the *alarm* audio channel at full volume. Silent and
  vibrate mode don't mute alarms. With "Do Not Disturb access" granted it also lifts DND
  while ringing. Turning the volume down doesn't help: it's set back to full every second.
  It stops after 5 minutes or with Stop, on the PC or on the phone.
- **Locate:** a fresh fix (fused/GPS/network, up to 20 s) with accuracy and battery.
  Android does not let apps turn location on. If it's off, the phone says so and sends
  the last position it knew.
- **Last seen:** every 30 minutes the phone leaves an encrypted location report with
  the server, so the PC can show where it was if it goes offline (battery dead, no signal).
- iPhones are not supported: iOS doesn't allow other apps to do any of this.

## Parties and keys

- **Phone:** signing key `S` (P-256 ECDSA) and box key `B` (P-256 ECDH), created on first
  start. Pairing code = first 60 bits of `SHA-256(S.pub)` as 12 Crockford base32
  characters (`0-9 A-Z` without `I L O U`), shown as `ABCD-EFGH-JKLM`.
- **PC:** its existing identity key `I` (the one that owns its 9-digit code), plus a
  report key `R` (P-256 ECDH) kept in its config.

## Server

Phone, `/ws/device`:
1. server → `{"t":"challenge","nonce"}`
2. phone → `{"t":"register","signPub","boxPub","name","sig"}`,
   `sig = ECDSA(S, "prd-device-v1" ‖ nonce ‖ boxPub ‖ utf8(name))`
3. server → `{"t":"registered","code"}`
4. server → `{"t":"cmd","req","from","idKey","blob","sig"}`; phone → `{"t":"reply","req","blob"}`
5. phone → `{"t":"report","blob"}` (kept as the latest report for that phone)

PC setup app, `/ws/owner`:
1. server → `{"t":"challenge","nonce"}`
2. PC → `{"t":"auth","code","idKey","sig"}`, `sig = ECDSA(I, "prd-owner-v1" ‖ nonce ‖ code)`;
   `idKey` must be the key registered for `code`.
3. `{"t":"lookup","req","device"}` → `{"t":"device","req","code","signPub","boxPub","name","regNonce","regSig"}`.
   The PC checks `code == pairingCode(signPub)` and the registration signature, so the
   server can't substitute a phone.
4. `{"t":"cmd","req","device","blob","sig","idKey"}` → `{"t":"reply","req","blob"}` or
   `{"t":"error","req","error":"offline"|"timeout"|"rate-limited","last":{blob,at}|null}`
5. `{"t":"last","req","device"}` → `{"t":"last","req","blob","at","online"}`

## Encryption

Command (PC → phone): fresh ECDH key `E`;
`k = HKDF-SHA256(ECDH(E, B.pub), salt = E.pub, info = "prd-cmd-v1")`,
`blob = E.pub(65) ‖ iv(12) ‖ AES-256-GCM(k, iv, json)`,
`sig = ECDSA(I, "prd-cmd-sig-v1" ‖ blob)`.

Reply (phone → PC): `k' = HKDF(same secret, salt = E.pub, info = "prd-reply-v1")`,
`blob = iv ‖ AES-GCM(k', iv, json)`.

Report (phone → PC, via the server): fresh `E2`;
`k = HKDF(ECDH(E2, R.pub), salt = E2.pub, info = "prd-report-v1")`,
`blob = E2.pub ‖ iv ‖ AES-GCM(k, iv, json)`. `R.pub` is only ever sent inside an
encrypted `pair` command, so the server can't read or forge reports.

Command JSON: `{"op","ts","nonce", …}`. The phone refuses a command if the signature
doesn't verify, `ts` is more than 10 minutes off, the nonce was seen before, or (once
paired) `idKey` isn't its PC's key. Before pairing it only accepts `pair`.

| op | extra fields | reply |
|---|---|---|
| `pair` | `pcName`, `pcBox` (= `R.pub`) | `{ok, name, model}` |
| `ring` | `message` (optional, shown on screen) | `{ok}` |
| `stop` | | `{ok}` |
| `locate` | | `{ok, lat, lon, acc, at, provider, locOn, battery, charging, last?}` |
| `unpair` | | `{ok}` |
| `screen` | `action`: `start` / `stop` | `{ok, w, h}` or `{ok:false, error:"no-screen"}` |
| `tap` | `x`, `y` (0..1) | `{ok}` |
| `swipe` | `x1`, `y1`, `x2`, `y2`, `ms` | `{ok}` |
| `global` | `key`: back, home, recents, notifications, lock | `{ok}` |
| `wake` | | `{ok}`: display on for ~30 s (the lock screen stays) |

Errors: `{ok:false, error:"bad-signature"|"stale"|"not-paired"|"unknown-op"|"refused"}`
(`refused`: Android rejected the gesture or button, e.g. screen sharing was switched off).

## Screen sharing

Optional, Android 11+. The user switches on **Phone Finder screen sharing** once in
Settings → Accessibility. An accessibility service can take screenshots and perform
gestures without the "Start now" prompt screen recording normally needs; Android rate-limits
these screenshots, so the view is a few frames a second, not video. Windows that block
capture (banking apps, password fields) appear black.

1. PC → server `{"t":"watch","device"}`: route that phone's frames to this connection
   (one viewer per phone; routing alone grants nothing).
2. PC → phone: signed `screen` / `start` command. The phone and PC both derive
   `screenKey = HKDF(command's ECDH secret, salt = E.pub, info = "prd-screen-v1")`.
3. Phone → server `{"t":"frame","blob"}`, `blob = iv ‖ AES-GCM(screenKey, iv, w u16 ‖ h u16 ‖ jpeg)`;
   the server forwards `{"t":"frame","blob"}` to the watching PC. Unchanged screens are
   skipped (one frame at least every 5 s); frames are dropped if the connection is backed up.
   Instead of a picture the phone may send a **status note**: `w = h = 0`, then UTF-8 text:
   `screen-off` (nothing to capture; the PC offers **Wake screen**), `locked` / `unlocked`
   (lock-screen state changed), `secure` (the app on screen blocks capture), `error:<code>`.
   A picture clears `screen-off`, `secure` and `error`; `locked` lasts until `unlocked`.
4. Taps, swipes, buttons and `wake` are ordinary signed commands.
5. PC: `screen` / `stop`, then `{"t":"unwatch","device"}`. The phone also stops when its
   connection drops or after 15 minutes, and the user can stop it from the notification
   that shows the whole time it is shared.

