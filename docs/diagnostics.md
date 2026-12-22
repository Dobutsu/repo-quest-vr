# Diagnostics on the headset (no adb)

VR Settings - General (Quest builds only, `tools/RepoXR.Standalone/Diagnostics.cs`, settings from
`patches/repoxr/0049-diagnostics-settings.patch`):

- **Diagnostic Log: Recording / Off.** Every Unity log line (game, RepoXR, the port), RepoXR's debug lines,
  SteamKit2's own trace and Photon at INFO/Full level, written to `Download/REPO-VR/repo-vr-log-<date>-<time>.txt`
  (`/storage/emulated/0/Download/REPO-VR`; if shared storage refuses, the app folder
  `Android/data/<package>/files/diagnostics`). Stays on across launches (flag file `diagnostic-log.on` in the app
  folder, read before Steam starts), so a restart records the Steam login. 10 MB per file, then `-partN`; the folder is
  kept under 40 MB by deleting the oldest logs, never the current session's first part. Flushed every second and on
  errors.
- **Self-Test: Run.** About 20 s, results in a popup and in `Download/REPO-VR/repo-vr-selftest-<date>-<time>.txt`:
  network, DNS, Steam servers (ISteamDirectory/GetCMListForConnect + a WebSocket handshake with the first 3, as SteamKit connects), saved Steam login, Steam logon
  (waits 15 s, shows the last logon failure), Photon (TCP to ns.photonengine.io:443 and the game's Photon state),
  mic permission and level (voice chat's level meter in a game, otherwise 3 s of recording), RepoXR config
  read/write, diagnostic log state.

Masked before anything reaches a file (`DiagText.Mask`, tested on the Mac): JWTs (Steam refresh/access tokens),
`token/password/guard data/ticket/auth.../secret/cookie/machine id` key-value pairs, hex strings of 40+ characters,
base64 of 64+ characters, and the Steam account name (shortened to `ab***`). Steam IDs and IP addresses stay.

## Text for players

> **How to send us a log**
> 1. In the game: VR Settings - General - **Diagnostic Log: Recording**.
> 2. Quit the game completely and start it again (the log also records the Steam login at startup). Try what
>    fails (log in, join a friend).
> 3. VR Settings - General - **Self-Test: Run**, wait for the result (about 20 s, say something into the mic).
> 4. Turn **Diagnostic Log** back to **Off**.
> 5. Get the files from the headset folder **Download/REPO-VR**:
>    - PC: connect the headset by USB, put it on and allow file access, then open
>      `Quest 3 (or Quest 2/3S) - Internal shared storage - Download - REPO-VR` in Explorer.
>    - Mac: the same with the Android File Transfer or OpenMTP app.
> 6. Attach the newest `repo-vr-log-...txt` and `repo-vr-selftest-...txt` to your GitHub issue (or Discord message).
>
> Passwords and Steam tokens are masked in these files; your Steam ID and IP addresses are not.
