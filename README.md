# AeroCtl Plus

**AeroCtl Plus** is a fork of [AeroCtl by wtwrp](https://gitlab.com/wtwrp/aeroctl): everything the original does, plus what I was missing most on my **Aero 15 XC**: gaming without thermal throttling. It replaces Gigabyte Control Center. Like the original it is free software under the GPLv3 (see `LICENSE`); the original copyright notices and history are kept.

Developed and tested on a Gigabyte Aero 15 XC (SKU P75XC, Core i7-10870H, GeForce RTX 3070 Laptop GPU, BIOS FB03), December 2026. The basics should keep working on the other Aero models listed further down, but the new GPU, power and keyboard features have only been tested on the XC.

> **Disclaimer – use at your own risk.** AeroCtl Plus changes your laptop's fan, power, clock and firmware settings. I'm not responsible for any damage to your device, lost data or anything else that happens from using it. It has only been tested on my own Aero 15 XC so far, and your experience may be completely different from mine.

![AeroCtl Plus 1.1 in dark mode, with a profile per game as tabs](docs/screenshot.png)

## Why

**I couldn't play games on my Aero 15 XC without it throttling, and I had no way of seeing what was actually happening.** The XC is thin, and its CPU and GPU share one set of heat pipes and fans. In games the GPU kept running into NVIDIA's own 87 °C limit, where the driver drops its clock to about 450 MHz in an instant: big, sudden frame drops. Gigabyte's answer is the "aggressive thermal target", which simply holds the CPU at about 14 W all the time. That helps GPU-heavy games, but it chokes games that need CPU speed.

**Gigabyte's official Control Center for the XC doesn't work on Windows 11**, so I was left without a working control panel at all. The original AeroCtl had already replaced Control Center's basics (fans, battery, Fn keys), so I built on that and added what I needed:

* the part that actually decides how a game runs on this laptop: choosing, second by second, whether the CPU or the GPU gets the shared cooling, and keeping the GPU just below NVIDIA's limit instead of letting it slam into it;
* monitoring, so I can see what's going on: temperatures, clocks, throttling, power and the frame rate, live and in a log;
* profiles, because one setup doesn't suit every game: a tab per profile, switched automatically when a game starts;
* a dark mode;
* a fix for the tray icon not showing up after Windows starts;
* the keyboard lighting effects back, plus a few new ones.

**It's also about not creating e-waste.** New laptops are expensive right now, and a 2020 laptop with an RTX 3070 is still very capable once its cooling is managed properly. If AeroCtl Plus helps you keep your Aero going a few more years instead of replacing it, it has done its job.

## What difference it made

Measured with the fork's own frame counter and log (the "before" figures are from what I saw in game before the counter existed).

| Game | Before | After |
|---|---|---|
| **Rocket League** (174 Hz VRR monitor, 174 fps cap) | Swung between about 110 and 175 fps and looked choppy; the GPU sat at NVIDIA's limit and the CPU ran at about 4 GHz, 35–40 W | **172–173 fps average, below 165 fps in under 2% of seconds**, NVIDIA's limit hit in 0–1% of seconds; CPU about 3.4 GHz, 26–30 W; whole laptop about 125 W |
| **Path of Exile 2** (3440×1440) | Frame rate jumping around whenever the GPU hit NVIDIA's limit (in one test where that limit was left to do the job it was hit 95% of the time and fps bounced between 49 and 60) | **About 61–64 fps average (1% low 42–47) at native resolution**, NVIDIA's limit hit in only 1–2% of seconds; about 100 fps with a 77% render scale |

In Path of Exile 2 the average is set by how much heat the cooler can move, so the gain there is steadiness rather than a higher average. In Rocket League (limited by one CPU thread and the frame cap) the gain is both: a steady 174 fps, with less heat and power.

## Install

1. Download the latest **`AeroCtlPlus-Setup-….exe`** from [Releases](https://github.com/Twicken/aeroctl-plus/releases).
2. If Gigabyte Control Center or an older AeroCtl is running, close it.
3. Run the setup. It isn't code-signed, so Windows SmartScreen may warn about it: choose *More info → Run anyway*.
4. Restart Windows if the setup asks you to (only needed the first time, when it adds Gigabyte's WMI driver file).

That's all: you don't need Gigabyte Control Center, Intel XTU or the .NET runtime. The setup installs:

* AeroCtl Plus itself, with .NET built in, into `C:\Program Files\AeroCtl Plus`, plus a Start menu shortcut;
* Gigabyte's ACPI WMI driver file (`acpimof.dll`, from Gigabyte Control Center), only if it isn't set up already;
* optionally, a scheduled task that starts AeroCtl Plus at sign-in with administrator rights and no prompt. If an older AeroCtl (e.g. from [AeroMinimal](https://github.com/Ghioaga/AeroMinimal), which inspired this setup) also starts at sign-in, that one is turned off so the two don't fight over the fans.

To update, run the newer setup: it replaces the old version and keeps your settings and profiles. Uninstall it from *Settings → Apps*. Your settings and logs (`%LOCALAPPDATA%\AeroCtl`) and Gigabyte's driver file are left in place.

## Which laptops it works on

Everything the original AeroCtl does (fans, battery, Fn keys, display, keyboard lighting) uses the original code, so it should work on the same laptops as the original (see *Supported devices* below). The new features need:

* **Nothing special** – profiles, auto game mode, the frame rate counter, the power readout, CPU speed and temperature limits and CPU power saving use plain Windows features.
* **An NVIDIA GPU and a recent NVIDIA driver** – the GPU speed and temperature limits, the GPU side of auto balance, and the GPU undervolt.
* **Gigabyte's thermal target setting** (the 2019 Aero/Aorus P7x models and newer) – automatic thermal target. Without it the option is hidden.

Some starting values were tuned on the XC's RTX 3070 Laptop GPU (e.g. a normal top speed of 1740 MHz, which AeroCtl Plus learns for other GPUs while the undervolt is off). It has only been tested on the Aero 15 XC so far, so reports from other models are welcome.

AeroCtl Plus keeps the original's settings folder (`%LOCALAPPDATA%\AeroCtl`) and program name (`AeroCtl.UI.exe`), so it can replace an existing AeroCtl in place.

## Improvements over Control Center and the original AeroCtl

| | Gigabyte Control Center | AeroCtl (original) | AeroCtl Plus |
|---|---|---|---|
| Fan modes, Fn keys, battery charge limit, display settings | ✓ | ✓ | ✓ |
| Lightweight, no Intel XTU, no background services | ✗ | ✓ | ✓ |
| Fan curves | firmware curve | software fan controller | ✓ separate gaming and desktop curves, quiet fan-stop preset, fewer firmware calls |
| Keyboard lighting | ✓ | in code only | ✓ built-in and custom effects |
| Profiles with their own copy of every setting | ✗ | ✗ | ✓ a tab each, switched automatically per game or app |
| Switches settings automatically when a game starts | ✗ | ✗ | ✓ auto game mode |
| Shares the cooling between CPU and GPU while gaming | ✗ | ✗ | ✓ auto balance |
| Keeps the GPU below NVIDIA's 87 °C limit | ✗ | ✗ | ✓ eases its clock gradually |
| Max temperature for the CPU and GPU (normally and while gaming) | ✗ | ✗ | ✓ |
| Aggressive thermal target | manual | manual | ✓ automatic, only when the GPU is the bottleneck |
| GPU undervolt | ✗ | ✗ | ✓ with a crash watchdog that steps it down |
| CPU idles down outside games on Gigabyte's power plan | ✗ | ✗ | ✓ |
| Frame rate counter, power readout, throttle monitor, logs | ✗ | ✗ | ✓ |

## What AeroCtl Plus adds

### Profiles

* **A tab per profile** at the top of the window. Each profile has its own copy of every setting: performance limits, game mode, fans, keyboard lighting, display and battery (only Status and System are shared). Click a tab and its settings are used straight away.
* **Switched automatically per game or app** – give a profile a list of games and apps ("Use it for"). When one of them starts, AeroCtl switches to that profile and turns game mode on. A game that isn't in any profile uses the Default profile, and when the game closes AeroCtl goes back to Default (or, if you untick that, to the tab you last picked). An app can only be in one profile.
* **New profiles** start as a copy of the settings in use: pick a running game or app (the profile is named after it and used for it), or a blank profile to pick by hand. The Default profile can't be renamed or deleted.

### Gaming without thermal throttling

* **Auto game mode** – detects games (from GPU use, your own list of games, or full-screen apps) and switches the fan profile and Gigabyte's "aggressive thermal target" while they run, then puts everything back.
* **Auto balance** – while gaming, shares the cooling between CPU and GPU:
  * runs the CPU only as fast as the game needs (less heat in the shared heat pipes, more power for the GPU) and speeds it up again when the GPU starts waiting for it;
  * eases the GPU's clock to stay under its max temperature (83 °C works well on the XC) instead of letting it run into NVIDIA's 87 °C limit;
  * when the GPU has spare capacity (the CPU or a frame cap sets the frame rate, e.g. Rocket League at 174 fps), slowing the GPU saves no power, so it keeps the GPU's clock up and trims the CPU instead, since the GPU's heat then mostly comes from the CPU through the shared heat pipes;
  * turns the aggressive thermal target on as a last resort, only while the GPU is the bottleneck and the fans are already at full;
  * a five-step slider decides who gets the cooling (hover over a notch to see what it does): **CPU first** never slows the CPU for the GPU (for CPU-heavy games with uncapped frame rates, e.g. CS2), then mostly CPU, even, mostly GPU, and **GPU first**, where the CPU gives way fastest (for GPU-heavy and frame-capped games, e.g. Path of Exile 2 and Rocket League).
* **CPU saver** (optional, off by default) – in games where heat holds the GPU back and the GPU is the bottleneck, slows the CPU further (down to 1.6 GHz) as long as no CPU core is near busy, so its heat goes to the GPU; it does nothing elsewhere. Limits below the CPU's base speed use the power plan's processor state, tuned from the measured speed, since the frequency setting can't go that low.
* **GPU undervolt while gaming** – applies an NVIDIA clock offset with the GPU held at or below its normal top speed, so it runs the same clocks at a lower voltage (less heat, which auto balance turns into more speed). It watches the Windows logs for display driver resets, NVIDIA driver errors, blue screens, unexpected shutdowns and game crashes, and steps itself down automatically. +200 MHz is stable on my XC.
* **CPU and GPU limits**, normally and while gaming: a max speed and a max temperature for each. AeroCtl eases the speed a little at a time to stay under the temperature; *No limit* leaves it to Intel's (100 °C) and NVIDIA's (87 °C) own limits.
* **CPU power saving outside games** – Gigabyte's power plan keeps the CPU at full speed even when it's idle (about 20 W on the XC). AeroCtl lets it slow down when it isn't busy and puts the full-speed settings back while a game runs (only Windows power plan settings are changed, and they're restored on exit).
* **Smarter software fan** – separate curves for gaming and for the rest of the time (with a quiet preset that keeps the fans off until about 55 °C), smoothing, look-ahead, full speed just before throttling, and a keepalive so the firmware can't quietly take the fans back. Fan speed changes are only sent to the firmware when they matter, to avoid stutters in games.
* **Simpler fan settings** – one drop-down each for normally, while gaming and the Fn fan key; each choice shows its own settings (speed, adjustment or curve) right under it.

### Monitoring

* **Frame rate counter** – the game's frame rate, 1% low and slowest frame while game mode is on, from Windows' own graphics events (the same source PresentMon and NVIDIA FrameView use). Nothing is injected into the game, so it works with the game on another monitor and with anti-cheat. DirectX 9–12, and Vulkan/OpenGL games the NVIDIA driver presents through DXGI.
* **Throttle monitor** – temperature, use and clock for the CPU, the NVIDIA GPU and the Intel graphics, and whether (and why) each one is being throttled. The NVIDIA GPU is only queried while it's awake and busy, so it can still go to sleep, and the connection to the driver is re-made automatically after a display driver reset.
* **Power readout** – CPU package watts (Intel's own measurement), GPU watts, and the whole laptop's draw (exact on battery, estimated when plugged in) with the peak over the last 5 minutes.
* **Performance log** (`%LOCALAPPDATA%\AeroCtl\performance-log.csv`, one line a second with temperatures, clocks, power, frame rate and limits) and an events log (`events.log`).
* **Temperature tray icon** showing CPU/GPU temperatures.

### Interface

* Dark mode (default) and light mode, profile tabs with the selected profile's settings on the page under its tab, a two-column layout, section icons, new app icon, single instance, tray menu.
* The tray icon now reliably appears when AeroCtl Plus starts with Windows (it could go missing before, when it started before the taskbar was ready).
* Gigabyte's factory settings are marked with a "G" badge.
* The thermal target choice is remembered and put back after fan profile changes, sleep and startup.
* The display's refresh rate settings only ever change the laptop's own screen. In the original they changed the main display, which can be an external monitor (and could leave it showing a scrambled picture).
* **Keyboard lighting**: the keyboard's built-in effects plus custom ones (solid colour, gradient, rainbow, colour by temperature) and a WASD highlight.

## Settings that work well on the Aero 15 XC

* Fans: normally *Custom (software)* with the quiet preset; while gaming *Custom (software)* with the anti-throttle preset.
* Default profile (most games, including Rocket League and Path of Exile 2): auto game mode and auto balance on, more cooling for **GPU first**, max temperature while gaming CPU 80 °C and GPU 83 °C, aggressive thermal target as a last resort on.
* CPU-heavy games with uncapped frame rates (e.g. CS2): a profile for the game with the slider on **CPU first**.
* GPU undervolt: start at +100 MHz and go up 25 at a time once it has been stable for a few hours of gaming (+200 MHz on mine).
* In GPU-heavy games, upscaling (DLSS or FSR) or a lower render scale is the biggest single frame-rate gain, because heat caps how much work the GPU can do each second.

## Requirements

* A Gigabyte Aero laptop (see *Supported devices*; this fork was developed on the Aero 15 XC).
* Windows 10 or 11, 64-bit.
* The NVIDIA driver, for the GPU features.
* Administrator rights (AeroCtl Plus asks for them when it starts, unless it was started by the setup's sign-in task).
* Don't run Gigabyte Control Center at the same time: both control the fans.

The setup takes care of the rest. Without it (e.g. running a build of your own) you also need the [.NET 8.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) and Gigabyte's ACPI WMI provider (see the original *Installation* instructions further down).

## Building

Install the .NET 8 SDK, then from the repository folder:

```
dotnet publish AeroCtl.UI -c Release -o out
```

This produces `out\AeroCtl.UI.exe` (needs the .NET 8 Desktop Runtime to run).

To build the setup, publish a self-contained version, then compile `installer\AeroCtlPlus.nsi` with [NSIS](https://nsis.sourceforge.io/) 3:

```
dotnet publish AeroCtl.UI -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o out-sc
copy out-sc\AeroCtl.UI.exe installer\AeroCtlPlus.exe
copy LICENSE installer\LICENSE.txt
copy AeroCtl.UI\Main.ico installer\AeroCtlPlus.ico
makensis installer\AeroCtlPlus.nsi
```

`installer\acpimof.dll` isn't in the repository (it's Gigabyte's): copy it from a Gigabyte Control Center or SmartManager setup, or from `C:\Windows\System32` on a laptop where Control Center was installed.

---

*The original README follows (installation and supported devices still apply).*

# AeroCtl

This is a replacement for the Gigabyte "SmartManager" and/or "ControlCenter" found on the Gigabyte AERO series of notebooks. These apps can not simply be uninstalled without losing some functionality, such as Fn key support (Wifi toggle, display brightness, ...). Since these programs contain a lot of bloat and even require Intel XTU to be running at all times, and are generally pretty bad (how did they even pass QA with typos all over the place?), there was a need to replace them with something minimalist that covers everything not already covered by either standard Windows settings or dedicated tools like ThrottleStop, HWiNFO, etc. It currently implements:

* Querying system information such as Model/SKU strings, BIOS/firmware versions and CPU/GPU temperature.
* Changing display brightness.
* Querying battery information and setting the charging policy / charge stop.
* Fan info and control, including all hardware modes present in the ControlCenter and a fully customizable software fan controller.
* Handling all the non-standard Fn keys such as wifi, touchpad and fan toggle.
* Keyboard RGB LED control (this fork adds a UI for it; see `Samples` folder if you're interested in making a custom effect).
* GPU boost settings on the 2019 AERO (SKU P75*) and newer.

It does not do:
* CPU overclocking/undervolting. Use Intel XTU or ThrottleStop. (This fork can undervolt the NVIDIA GPU while gaming.)
* Managing power plans, just use the Windows UI.
* Whatever that "Azure AI" nonsense is.
* Updating BIOS, keyboard controller firmware or any other driver. You can actually download these yourself (the ControlCenter does nothing else anyway), they contain a standard setup executable that can be run standalone.
* Applying display color management profiles. Again, you can do this yourself by installing the `.icc` files for your model found in the ControlCenter installation directory via the standard Windows color management tool. It even shows them all in a handy dropdown in the usual Windows display settings.

Beware, this tool talks to various APIs, most of them proprietary and undocumented, so use at your own risk. As of now, it has been tested on an AERO 15Xv8 and AERO 15-SA. Their APIs differ in some areas such as fan control and GPU settings, but I doubt the other AERO models will be much different. From what I can tell Aorus is also very similar, but someone will need to verify this.

This program likely will not run on a clean Windows installation as it depends on the Gigabyte ACPI WMI driver. I believe the only thing you need is `C:\Windows\SysWOW64\acpimof.dll` and its respective registry entry (see the "Installation" part [here](https://github.com/microsoft/Windows-driver-samples/tree/master/wmi/wmiacpi#installation)), but I have not tested this. The easiest way is to just install the Gigabyte app and disable all its autostarts and services.

## Installation using the official ControlCenter/SmartManager

1. Install Gigabyte ControlCenter or SmartManager if it isn't already.
2. Install the [Microsoft .NET 8.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) if it isn't already.
3. Quit CC/SM and disable its autostart (e.g. via Task Manager's Autostart tab)
4. Reboot
5. Download the latest release of AeroCtl Plus from https://github.com/Twicken/aeroctl-plus/releases.
    * The original version is at https://gitlab.com/wtwrp/aeroctl/-/releases.
6. Run `AeroCtl.UI.exe` as administrator. It isn't code-signed, so Windows SmartScreen may warn about it: choose *More info → Run anyway*.
7. (Optional) Use Windows' task scheduler to add a task to autostart AeroCtl as Administrator on logon.

## Manual Installation

It is also possible to skip installation of the official ControlCenter by doing the minimum steps necessary to get the WMI provider installed.

1. Download the Gigabyte ControlCenter or SmartManager.
2. Extract the setup (e.g. using 7-Zip).
3. Locate `acpimof.dll` and copy it to `C:\Windows\SysWOW64`.
4. Open `regedit` and go to `HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\WmiAcpi`.
5. Create a string value called `MofImagePath` (if it does not exist already) and set it to `C:\Windows\SysWOW64\acpimof.dll`.
6. Reboot
7. Follow steps 5 to 7 of the other installation method.

## Supported devices

### Fully tested

These laptops have been fully tested by the development team.

* Aero 15-SA
* Aero 15Xv8

### Positive feedback

Reports by users having a good experience.

* Aero 15-YA, -YB, -KB, -KD (#27), -XD (#67), -X9 (#40)
* Aero 16-YE5 (#81), -XE4 (#56)
* Aero 17-SA (#71)
* Aorus 15P (#49), -XD (#85)

### Negative feedback

Laptops with open issues or other reports of limited functionality.

* Aorus 15-SA, -X9 (#46)
* Aorus 15G-YB, -KB, -WB (#4)
* Aorus 15 XE5 (#82)
* Aorus 17G-KD (#26)

## License

[GPLv3](https://gitlab.com/wtwrp/aeroctl/-/blob/master/LICENSE)
