# BlobbyMouse

A glass mouse pointer overlay for Windows, made to fix the **missing pointer in Parsec streams** on hosts
where Parsec's own cursor capture doesn't work.

BlobbyMouse draws its own pointer in a click-through, always-on-top layered window that follows the real
cursor. Parsec captures the desktop including that window, so the guest sees a pointer again. While a
Parsec guest is connected it draws automatically; the rest of the time it stays out of the way.

![The glass pointer over different backgrounds, zoomed 2x (last one is mid-swipe, showing the jelly bend)](docs/glass-zoom.png)

![The same at 1:1 on a 4K / 200% display](docs/backgrounds.png)

## Features

- **Glass pointer**: the real cursor shape (arrow, I-beam, hand, ...) rendered as a solid glass lens
  that refracts whatever is underneath it, with an optional tint.
- **Frost, bevel and outline**: a frosted blur of the background, an adjustable bevel (flat slab to
  fully domed) and a light inner / dark outer rim so it stays readable on any background.
- **Soft drop shadow**.
- **Jelly bend**: the pointer body lags and wobbles behind fast motion on a spring; the tip always stays
  exactly on the hotspot, so clicking is unaffected.
- **Pointy mode** (off by default): the arrow behaves as if it's towed by its tip. The body swings
  round behind the motion with a little overshoot, so it points where it's going. You can tune:
  - swing speed, wobble, how far it turns, a maximum angle, a minimum speed and direction smoothing;
  - whether the tip or the tail leads (weather-vane style);
  - whether the link hand turns too.

  It either holds its last angle or eases back upright after a delay. I-beams, resize cursors and
  the rest never turn.
- **Drips** (off by default): liquid drips form under the pointer, fall and splat.
- **Ctrl+Alt+M** (configurable) toggles manual mode: the glass pointer is drawn whether or not Parsec
  is connected, and the normal Windows pointer is hidden. Press again to go back to automatic.
- **Tray icon and settings window** with a live preview; every setting applies instantly.
- Settings live in an ini file, which is **reloaded live** when saved (hand edits are kept).
- Per-monitor DPI aware; low overhead (well under 1% of a core when idle, a few % while moving).

## How it works

- **Parsec detection**: tails the Parsec host log (`%ProgramData%\Parsec\log.txt`) for
  "connected / disconnected" and periodic FPS lines. A session counts as active while it has seen recent
  activity newer than the last disconnect.
- **Overlay**: a `WS_EX_LAYERED | TRANSPARENT | TOPMOST | NOACTIVATE` window updated with
  `UpdateLayeredWindow` from a premultiplied DIB, polled at ~120 Hz on a high-resolution waitable timer.
- **Refraction**: the background under the pointer is captured with the Magnification API with the
  overlay's own windows excluded (so the glass never sees itself), on a background thread. The overlay is
  *not* excluded from screen capture (`SetWindowDisplayAffinity` is deliberately not used) because Parsec
  has to see it.
- **Hiding the Windows pointer** (manual mode) uses `SetSystemCursor` with blank cursors, and is undone
  with `SystemParametersInfo(SPI_SETCURSORS)`.

## Why uiAccess, signing and Program Files

Normal topmost windows sit *below* the Windows shell's own pop-ups: Start, the volume and network
flyouts, notifications, Task View and Alt+Tab. Without help, the glass pointer would vanish whenever one
of those is open, which is exactly when you need to see it.

The app's manifest therefore asks for **`uiAccess="true"`**, which puts its windows in a higher z-order
band than the shell pop-ups. Windows only grants uiAccess when **all** of these hold:

1. the exe is **Authenticode-signed** by a certificate that chains to a **trusted root** on the machine;
2. it runs from a **secure location**, such as `C:\Program Files\`;
3. it is started through `ShellExecute` (Explorer, a shortcut, `Start-Process`), not plain `CreateProcess`.

`build.ps1` takes care of all three with a self-signed certificate that only your machine trusts.

## Building and installing

Requirements: Windows 10/11 with .NET Framework 4.x (in the box; `csc.exe` from
`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319` is used, so there's nothing to install).
`signtool.exe` from the Windows SDK is used if present, otherwise `Set-AuthenticodeSignature`.

```powershell
git clone https://github.com/madninjaskillz/BlobbyMouse
cd BlobbyMouse
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

On the first run `build.ps1`:

1. compiles `BlobbyMouse.cs`, `Renderer.cs` and `Ui.cs` (with the uiAccess manifest and `BlobbyMouse.ico`),
   and the small `BlobbyMouseLauncher.cs`;
2. creates a code-signing certificate **"CN=BlobbyMouse Local Code Signing"** in your personal store
   (`Cert:\CurrentUser\My`, 10 years, private key **non-exportable**) and signs the exe with it
   (timestamped when the timestamp server is reachable);
3. asks for **one UAC prompt** to copy the exe to `C:\Program Files\BlobbyMouse\` and to trust the
   certificate's public half in `LocalMachine\Root` and `LocalMachine\TrustedPublisher`;
4. puts the launcher in `%LOCALAPPDATA%\BlobbyMouse\`, adds a shortcut to your Startup folder, and
   starts the app.

Later runs find the certificate by its subject and only need the one UAC prompt to copy the new exe.

| Option | Meaning |
|---|---|
| `-NoInstall` | compile and sign only (output in `.\build\`) |
| `-Trust` | (re)trust the certificate machine-wide during the install elevation |
| `-CertSubject "CN=..."` | use or create a different certificate |

Trusting a self-signed root means anything signed with that key would be trusted on your machine. The
key never leaves your user's certificate store and can't be exported, but if you'd rather not keep it,
delete the certificate from `CurrentUser\My`, `LocalMachine\Root` and `LocalMachine\TrustedPublisher`
after building. The installed exe keeps working until you rebuild.

**Uninstall:** run `"C:\Program Files\BlobbyMouse\BlobbyMouse.exe" --exit`, then delete
`C:\Program Files\BlobbyMouse`, `%LOCALAPPDATA%\BlobbyMouse` and the `BlobbyMouse` shortcut in
`shell:startup`. Remove the certificate as above.

## Usage

| Command | |
|---|---|
| `BlobbyMouse.exe` | run (single instance); draws only while a Parsec guest is connected |
| `BlobbyMouse.exe --always` | draw regardless of Parsec (testing) |
| `BlobbyMouse.exe --exit` | close the running instance |
| `%LOCALAPPDATA%\BlobbyMouse\BlobbyMouse.exe --restore` | **emergency: bring the Windows pointer back** |
| `BlobbyMouse.exe --settings` | open the settings window (of the running instance) |
| **Ctrl+Alt+M** | toggle manual mode (glass pointer on and Windows pointer hidden / back to automatic) |

The launcher in `%LOCALAPPDATA%\BlobbyMouse\` is a tiny unsigned helper: `--restore` and `--watchdog`
are handled by it directly, and anything else is forwarded to the installed app.

A uiAccess process runs at a higher integrity level, so Task Manager or `Stop-Process` from a normal
(non-admin) session gets "Access is denied". Use `--exit`, or end it as administrator.

## Safety nets

Hiding the system pointer is the one thing that could leave you stuck, so it is undone in every way
we could think of:

- when manual mode is toggled off, on exit, on `WM_ENDSESSION` and on an unhandled exception;
- at startup (in case a previous run died with the pointer hidden);
- whenever the overlay can't draw (e.g. the cursor is hidden by an app, or rendering fails);
- on the secure desktop (UAC prompts, Ctrl+Alt+Del, lock screen);
- a separate **watchdog** process restores the pointer if the main process is killed;
- `--restore` from the launcher, which doesn't depend on the main app at all.

If the hotkey is already registered by another app, BlobbyMouse falls back to a low-level keyboard hook
for it (logged in `BlobbyMouse.log`).

## Tray icon and settings window

![Settings window (dark theme)](docs/settings.png)

The tray icon's tooltip shows the state: *automatic (Parsec idle)*, *automatic (Parsec connected)*
or *manual (glass pointer on)*.

- **Left-click** toggles manual mode (same as the hotkey). **Double-click** opens Settings.
- **Right-click** menu:
  - *Glass pointer on (manual)* and *Automatic (Parsec) mode*;
  - *Pointy mode*;
  - *Settings…*, *Open settings file* and *Restore Windows pointer*;
  - *Start with Windows*, which adds or removes the Startup-folder shortcut;
  - *About / GitHub* and *Exit*. Exit restores the Windows pointer.

Windows 11 puts new tray icons in the hidden overflow (^). Drag it onto the taskbar, or switch it on
under *Settings > Personalization > Taskbar > Other system tray icons*.

The **settings window** (`BlobbyMouse.exe --settings`, or from the tray):

- Every ini key is grouped into General, Glass, Shadow, Motion, Pointy mode and Drips, each with a
  *Reset* link, plus *Reset all to defaults*.
- Sliders show their value and apply immediately. Dependent controls are disabled while their feature
  is off.
- **Hotkey recorder**: click the box and press a combination. It needs at least one of Ctrl, Alt, Shift
  or Win, and Esc cancels. If another app has already registered that combination, the window says so.
  BlobbyMouse then catches it with a low-level keyboard hook before that app does, so it overrides it.
- **Live preview**: the real renderer draws the current style over a sample background. It moves in
  a loop of a circle, a zig-zag with sharp corners and a wiggle, then pauses. That shows bend, the
  Pointy-mode swing and wobble, smoothing and the still glass.
- It follows the Windows light/dark app theme, including a dark title bar.
- It edits only the keys you change and keeps your comments and hand edits. Edits made to the file
  while the window is open show up in it.
- It's a normal window. The overlay uses the uiAccess band, but the settings window doesn't sit above
  other apps.

![Pointy mode mid-motion in eight directions (rendered by the real renderer at 200%)](docs/pointy.png)

![Moving right with the default settings, follow amount 0.5, max turn 45° and tail leads](docs/pointy-controls.png)

## Settings

`%LOCALAPPDATA%\BlobbyMouse\BlobbyMouse.ini` is created with defaults on first run (see
[`BlobbyMouse.ini`](BlobbyMouse.ini)) and re-read within ~0.1 s of being saved.

| Key | Default | |
|---|---|---|
| `Hotkey` | `Ctrl+Alt+M` | toggles manual mode |
| `HideSystemCursorInParsec` | `0` | also hide the Windows pointer automatically during Parsec sessions |
| `PointerScale` | `2.0` | size relative to the real Windows pointer as it appears on screen (1 = same size) |
| `Glass` | `1` | solid refracting glass (0 = plain cursor image) |
| `GlassStrength` | `2.2` | refraction, 0 (flat) .. 3 (very thick lens) |
| `GlassOutline` | `0.35` | rim darkness, 0 .. 1 |
| `GlassBevel` | `0.35` | how far in the glass curves, 0.1 (flat slab) .. 1 (fully domed) |
| `GlassFrost` | `0.6` | frosted blur, 0 (clear) .. 3 (heavily frosted) |
| `GlassTint`, `GlassTintAmount` | `#D8F0FF`, `0.08` | tint colour and strength (0 .. 1) |
| `Shadow` | `1` | soft drop shadow |
| `ShadowOpacity`, `ShadowBlur`, `ShadowOffset` | `0.35`, `4`, `3` | darkness, blur radius, offset (100%-scale px) |
| `Bend` | `1` | jelly bend on motion |
| `BendStrength` | `1.0` | 0.2 (subtle) .. 2 (very floppy) |
| `Pointy` | `0` | Pointy mode: the arrow is towed by its tip and points where it's going |
| `PointyStiffness` | `1.0` | swing speed: how quickly it turns to face the motion, 0.2 (lazy) .. 3 (snappy) |
| `PointyWobble` | `0.45` | overshoot: 0 = settles straight away .. 1 = springy pendulum |
| `PointyAmount` | `1.0` | how far it turns towards the motion: 1 = points along it, 0.5 = halfway from upright |
| `PointyMaxAngle` | `180` | most it may rotate away from upright, in degrees |
| `PointyMinSpeed` | `150` | ignore movement slower than this (px/s at 100% scale), so jitter doesn't turn it |
| `PointySmoothing` | `0` | average the direction over recent movement (0 .. 1), so wiggly paths don't flip it |
| `PointyTip` | `tip` | `tip` leads (points where it's going) or `tail` leads (weather vane: points back where it came from) |
| `PointyShapes` | `arrow` | `arrow`, or `arrow+hand` to turn the link hand too |
| `PointyReturn`, `PointyReturnSeconds` | `0`, `0.8` | ease back upright this many seconds after stopping (0 = hold the last angle) |
| `Drips` | `0` | liquid drips |
| `DripColor`, `DripOpacity` | `#B0001A`, `0.85` | colour (`#RRGGBB` or a name) and opacity |
| `DripRate`, `DripSize` | `1.0`, `1.0` | drips per second, size multiplier |
| `IdleDripSeconds`, `MaxDrips` | `4`, `10` | keep dripping after stopping; most alive at once |

Set `BLOBBYMOUSE_DUMP=<folder>` before starting to save the captured background once a second (for
debugging the refraction capture).

## Limitations

- `PointerScale` is measured against the size Windows draws its own pointer: your pointer-size setting
  (`CursorBaseSize`, 32 by default) times the monitor scale. For example, at 4K/200% `PointerScale = 1`
  gives a 64 px pointer cell and `2` gives 128 px. If you watch through a Parsec client whose window is
  smaller than the host's resolution, everything on the host, this pointer included, is shrunk to fit.
  It can then look smaller than your local pointer.
- The settings window is laid out for the DPI of the monitor it opens on. Moving it to a monitor with
  a different scale doesn't re-layout it.
- Parsec detection relies on the wording of Parsec's host log; a Parsec update that changes it would
  stop automatic mode (manual mode with Ctrl+Alt+M still works).
- The pointer is not drawn on the secure desktop (UAC / lock screen); Windows doesn't allow it.
- Fullscreen exclusive games can cover any overlay.
- The magnifier-based capture adds a few milliseconds of latency to what the glass shows; the pointer
  position itself is updated every tick.
- Windows only; needs a certificate trusted on the machine for the "above the shell" part. An exe whose
  manifest asks for uiAccess but isn't trusted-signed in a secure folder **won't start at all** ("A
  referral was returned from the server"). If you don't want that, set `uiAccess="false"` in
  `BlobbyMouse.manifest`: it then runs from anywhere unsigned, just underneath the Start menu and flyouts.

## License

MIT, see [LICENSE](LICENSE).
