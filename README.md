# 3DS TouchCentre V2

Forked from [Aniwyhy/3DS-TouchCentre](https://github.com/Aniwyhy/3DS-TouchCentre).

> **Note:** This is an upgraded fork using **Protocol v2** (encrypted and authenticated). Both the 3DS app and desktop companion app from this fork must be used together—it is not compatible with upstream v0.1.0.

Use a Nintendo 3DS or 2DS as an encrypted Wi-Fi macro deck, live keyboard, and motion-enabled game controller for Windows and macOS.

![The companion app](docs/screenshot-pc.png)

<details><summary>The console screens (rendered preview)</summary>

![Console screens](docs/screens-2ds.png)

</details>

- `3ds/`: the homebrew app (C, libctru, citro2d)
- `companion/`: the desktop app (.NET, Avalonia)
- `docs/protocol.md`: protocol specification

## What's new in V2

- **Redesigned 3-Mode Interface:** Streamlined flat UI with **Deck** (default), **Live Keyboard**, and a simplified **Controller** screen (L3, R3, and Guide).
- **Controller Mode & Motion on Windows and macOS:** Built-in Cemuhook DSU server (`127.0.0.1:26760`) delivering analog sticks, triggers, buttons, and 6-axis gyro/accelerometer data to emulators (Dolphin, Cemu, Ryujinx, Eden) on macOS, and alongside the virtual Xbox 360 controller on Windows.
- **Live On-Screen Keyboard:** Staggered 5-row mobile-style keyboard with 6 character pages (lowercase/uppercase with one-shot Shift and Caps Lock, numbers, two symbol/navigation pages, and accented/international characters) that types and deletes in real time, with hold-to-repeat on Backspace and arrow keys.
- **Multi-Page Decks & Auto-Switching Profiles:** Create custom profiles with 2 pages (24 buttons) each. Profiles auto-switch based on the active app on both macOS and Windows, or can be cycled directly from the console (**L/R** for pages, **ZL/ZR** for profiles) and pinned from the system tray.
- **Cross-Computer Profile Sync:** Automatically backs up and syncs your Deck layouts and profiles between macOS and Windows using the 3DS/2DS SD card.
- **Synchronized Light & Dark Mode:** Follows System, Light, or Dark appearance across both the companion app and the console, with an assignable **Toggle theme** deck button.
- **Multi-Computer Host Picker:** Lists all discovered computers on the network with per-computer saved pairing tokens, smart auto-connect when only one PC is running, and one-tap **Switch** / **Disconnect** controls.
- **Screen-Off & Auto-Sleep Mode:** Turn off both console screens on demand or automatically after being idle while keeping physical buttons and sticks active; tap anywhere on the bottom screen to wake without accidental inputs.
- **Encrypted & Authenticated Protocol:** Challenge-response authentication, encrypted initial PIN/token pairing, per-session encrypted TCP traffic, authenticated low-latency UDP input, and protected token storage at rest.
- **HOME Menu CIA Support:** Installable directly to the HOME Menu with clean suspend/restore handling so pressing the HOME button pauses and reconnects smoothly.

## What you need

- A 3DS, 2DS, New 3DS, or New 2DS that can run homebrew (Homebrew Launcher or custom firmware for `.cia`)
- Windows 10/11 or macOS 12+
- Both on the same local network (2.4 GHz Wi-Fi or phone hotspot)

## Install

Download the files from the [latest release](https://github.com/wopol1/3DS-TouchCentre-V2/releases/latest).

**3DS / 2DS:**
- **Homebrew Launcher:** Copy `3ds-touchcentre.3dsx` to the `/3ds/` folder on your SD card and launch it from the Homebrew Launcher.
- **HOME Menu:** Copy `3ds-touchcentre.cia` to your SD card and install it with FBI.

**Windows:**
- Unzip `TouchCentre-windows-x64.zip` and run `TouchCentre.exe`. It is not signed, so if SmartScreen appears choose *More info*, then *Run anyway*.
- When Windows Firewall asks, allow it on **Private** networks only.
- If the ViGEmBus driver is missing, TouchCentre will offer to download and install it automatically (with SHA-256 verification).

**macOS:**
- Unzip `TouchCentre-osx-arm64.zip` (Apple silicon) or `TouchCentre-osx-x64.zip` (Intel) and move `TouchCentre.app` to `/Applications`.
- It is not notarised, so allow it under **System Settings > Privacy & Security** on first launch.
- Grant permission under **Accessibility** (or **Device Control and Data Access** on newer macOS versions) and restart the app. TouchCentre shows a live banner with a shortcut button if this permission is missing.

## First connection

1. Start the companion app. It displays a 6-digit pairing PIN.
2. Start TouchCentre on the 3DS. It searches your local network automatically.
   - If one computer is found, it connects automatically.
   - If multiple computers are running TouchCentre, pick the one you want from the touchscreen list (or with D-pad + **A**).
3. Enter the 6-digit PIN on the 3DS. Each computer saves its own pairing token, so you only need to pair once per machine.

If automatic discovery finds nothing, press **X** (or tap **Enter IP address manually**) and type the IP address shown by the companion app (default port `41830`).

## Controls

The bottom screen has a persistent navigation bar to jump between **Deck**, **Keys** (live keyboard), **Pad** (controller), **Switch** (disconnect and open host picker), and **Sleep** (turn off both screens).

**In Deck mode:**
- **L / R:** Flip between Page 1 and Page 2 (24 touch buttons per profile)
- **ZL / ZR (New models):** Cycle through profiles (Auto, Default, and custom profiles)
- **Top screen:** Shows the connected computer, active profile and page, battery level, and Wi-Fi strength

Default console buttons (all configurable in the **Console buttons** tab):

| Button | Action | Button | Action |
| --- | --- | --- | --- |
| A, L | Left click | Y | Enter |
| B, R | Right click | D-pad | Arrow keys |
| X | Middle click | START | Esc |
| ZL / ZR | Back / Forward | SELECT | Play/Pause |

The Circle Pad moves the pointer and the C-Stick scrolls. Hold **START + SELECT** to quit (hold for 2 seconds in Controller mode).

## Controller mode (Windows & macOS)

On the console, tap **Pad** in the bottom bar to enter Controller mode.

- **Windows:** Exposes both a virtual **Xbox 360 controller** (via [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)) for Steam/PC games and a **Cemuhook DSU server** (`127.0.0.1:26760`) for 6-axis gyro/accelerometer motion controls in emulators.
  - *Emulator tip:* Bind buttons and sticks to **either** XInput or DSU (not both) to avoid double inputs, and bind Motion to DSU (`127.0.0.1:26760`, Slot 0).
- **macOS:** Runs the built-in **Cemuhook DSU server** (`127.0.0.1:26760`) for analog sticks, triggers, buttons, and 6-axis motion in emulators like Dolphin, Cemu, Ryujinx, and Eden—no extra drivers required.

| Console | Controller |
| --- | --- |
| Circle Pad | Left stick |
| C-Stick (New models) | Right stick |
| B, A, Y, X | A, B, X, Y (same positions as an Xbox pad) |
| L, R | LB, RB |
| ZL, ZR (New models) | LT, RT |
| START, SELECT, D-pad | Menu, View, D-pad |
| Touchscreen | L3, R3, Guide |
| Console motion sensors | 6-axis Gyro & Accelerometer (DSU) |

The companion app's **Controller** tab shows live DSU connection status, includes a **Zero / Calibrate Gyro** button, adjustable **Stick deadzone** and **Gyro sensitivity** sliders, and full button remapping.

## Configuring buttons & profiles

In the companion app's **Touch buttons** tab, create profiles, set an **App match** (e.g. `Code`, `Dolphin`, `Chrome`) for automatic switching, switch between Page 1 and Page 2, and customize each tile's label, full-tile color (16 swatches or custom `#RRGGBB` hex), and action. Changes save automatically, update the 3DS immediately, and sync to the console's SD card for use on other computers.

| Action type | Value |
| --- | --- |
| Keyboard shortcut | `mod+shift+s`, `alt+f4`, `playpause`, `nexttrack`, `prevtrack`. Or use **Record shortcut**. |
| Mouse button | `left`, `right`, `middle`, `back`, `forward` |
| Macro | One step per line, see below |
| Type text | Any text |
| Open app, file or URL | `https://example.com`, a file path, or an app name |
| Run shell command | Runs in `zsh` on macOS or `cmd.exe` on Windows |
| Toggle theme | Flips both TouchCentre and the 3DS between Light and Dark mode |

`mod` means Ctrl on Windows and Command on macOS.

```text
# lines starting with # are ignored
mod+l
wait 100
text example.com
enter
down shift
click left
up shift
open https://example.com
run osascript -e 'display notification "Hello from 3DS"'
```

Settings are stored in `%APPDATA%\3DS-TouchCentre` on Windows and `~/Library/Application Support/3DS-TouchCentre` (or `~/.config/3DS-TouchCentre`) on macOS. Use the **Open config folder** button in **Pointer and pairing** to open it directly.

## Security

- **Authenticated & Encrypted:** Reconnects use HMAC-SHA256 challenge-response authentication (`HELLO 2`), initial PIN pairing encrypts the issued token, all post-auth TCP traffic (including live typing and profile syncs) is encrypted and integrity-checked per frame, and UDP stick/motion packets are sequence-checked and HMAC-authenticated.
- **Protected Token Storage:** Saved pairing tokens are encrypted with Windows DPAPI on Windows, locked to owner-only (`0600`) permissions on macOS/Linux, and bound to console-unique obfuscation on the 3DS SD card.
- **Best Practices:** Only pair on trusted private networks or a personal hotspot, keep Windows Firewall scoped to Private networks, and click **Unpair all consoles** if a console or SD card is ever lost.

## Known limits

- The 3DS screen is single-touch, so there are no multi-finger gestures.
- Windows does not let a normal program control windows running as administrator.
- Windows' "Enhance pointer precision" applies on top of the app's acceleration. Set *Acceleration* to 0 if the pointer feels jumpy.
- On Windows, close other Cemuhook/DSU servers (such as DS4Windows or BetterJoy) if port `26760` is already in use.

## Build it yourself

3DS app, with [devkitPro](https://devkitpro.org/wiki/Getting_Started) (`3ds-dev` group) installed:

```sh
make -C 3ds
```

Companion app, with the .NET SDK:

```sh
dotnet test companion/TouchCentre.slnx
dotnet run --project companion/TouchCentre.App
```

Mac app bundle (for an intel Mac):

```sh
bash companion/packaging/build-mac.sh osx-x64
```

Mac app bundle (for Apple Silicon):

```sh
bash companion/packaging/build-mac.sh osx-arm64
```

Windows standalone executable (can be cross-compiled from macOS or Windows):

```sh
dotnet publish companion/TouchCentre.App/TouchCentre.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o companion/dist/win-x64
```


Co-authored-by: Gemini <noreply@google.com>
