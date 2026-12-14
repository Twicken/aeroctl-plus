# Gigabyte firmware functions on the Aero 15 XC

Every Gigabyte function that Windows lists for this laptop, what the BIOS actually does with it, and whether AeroCtl Plus uses it. Checked on an AERO 15 XC (P75XC), BIOS FB03, on 11 December 2026.

## How it fits together

- Programs reach the firmware through two Windows WMI classes in `root\WMI`: `GB_WMIACPI_Get` (reads) and `GB_WMIACPI_Set` (writes). Each function has a number, for example 81 for `GetNvPowerConfig` and `SetNvPowerConfig`.
- The names and numbers come from Gigabyte's `acpimof.dll`. Windows loads it from the path in `HKLM\SYSTEM\CurrentControlSet\Services\WmiAcpi\MofImagePath` (here `C:\Windows\System32\acpimof.dll`, the same file the AeroCtl Plus installer carries). The file is generic: it lists functions for many Gigabyte models.
- What a number actually does is decided by the BIOS: the ACPI methods `WMBC` (reads) and `WMBD` (writes) in the DSDT table, which switch on the number. Most functions read or write one setting in the embedded controller (EC), named in brackets below.
- This BIOS implements 45 reads and 40 writes. Windows' list names all of them except five (see the end), and none of those five is needed.
- A function the BIOS doesn't have fails with "Invalid object". A function that is there but broken fails with "Generic failure".

In the tables, ✗ after a name means this BIOS doesn't have that half. **Now** is the value AeroCtl's firmware report read on 11 Dec 2026 (blank where there is nothing to read). **AeroCtl Plus**: "yes" = used; "report only" = only read for `firmware-report.txt`.

## Fans

| No. | Read | Write | Works here | What it does on this laptop | Now | AeroCtl Plus |
|---:|---|---|---|---|---|---|
| 70 | `GetCPUFanDuty` | *(no name)* | yes | CPU fan duty (speed setting). The write has no name in Windows' list (see below). | 57 | no |
| 71 | `GetGPUFanDuty` | `SetGPUFanDuty` | yes | GPU fan duty. Writing also sets the GPU fan. | 57 | yes (software fan) |
| 80 | `GetPEGorSG` | `SetPEGorSG` | no effect | Named "PEG or SG" (graphics mode), but on this BIOS both just read or write the CPU fan duty, like 70. It doesn't switch graphics modes. | 57 | no |
| 87 | `GetNvThermalTarget` | `SetNvThermalTarget` | yes | "Aggressive" thermal target (one controller bit, CRAF). Writing also leaves manual fan mode. | 0 | yes (thermal target) |
| 88 | `CheckHeavyLoading` | `SetSuperQuiet` | yes | Super-quiet bit (CCDM). Writing also leaves manual fan mode. | 0 | report only |
| 102 | — | `SetCurrentFanStep` | yes | Fan step used by step-fan mode (FLVL). |  | older models only |
| 103 | `GetStepFanStatus` | `SetStepFanStatus` | yes | Step-fan mode on/off (TENF). | 0 | yes |
| 104 | `GetFanIndexValue` | `SetFanIndexValue` | yes | One point of the firmware fan curve (read: index in, value out; write: index, temperature, value). |  | yes (fan curves) |
| 106 | `GetFixedFanStatus` | `SetFixedFanStatus` | yes | Fixed-speed fan mode on/off (ADJF). | 0 | yes |
| 107 | `GetFixedFanSpeed` | `SetFixedFanSpeed` | yes | Fixed fan speed (FAN1). | 229 | yes |
| 111 | `GetFanPWMStatus` | — | yes | Reads FAN1, the same value as 107. | 229 | yes |
| 112 | `GetFanAdjustStatus` | `SetFanAdjustStatus` | yes | Manual fans: turns fan boost off and sets both fans to the given duty. The read returns FAN1. | 229 | yes (software fan) |
| 113 | `GetAutoFanStatus` | `SetAutoFanStatus` | yes | Auto-fan bit (FANB). Writing also leaves manual fan mode. | 0 | yes |
| 125 | `GetFanSpeed` | `SetFanSpeed` | yes | Fan boost bit (TFAN). | 0 | older models only |
| 250 | `GetSmartCool` | `SetSmartCool` | no effect | Present in the BIOS but empty: does nothing, and the read fails. |  | older models only |
| 251 | `GetLightSensorVersion` | — | yes | Named "light sensor version", but returns the super-quiet bit (CCDM), like 88. | 0 | report only |

## GPU and power

| No. | Read | Write | Works here | What it does on this laptop | Now | AeroCtl Plus |
|---:|---|---|---|---|---|---|
| 81 | `GetNvPowerConfig` | `SetNvPowerConfig` | write only | Control Center's GPU bar. Write 0 = normal ("Maximum"), 1 = Turbo: NVIDIA power limit +10 W (tested 11 Dec 2026: 95 W → 105 W with Dynamic Boost). 2 and 3 are meant to turn Dynamic Boost off and on, but set a value nothing reads, so they do nothing. The read points at a value that doesn't exist (TEMQ), so it always fails. Forgotten at every restart. | fails | yes, from 1.4 (GPU Turbo) |
| 119 | — | `IsPowerSaving` | yes | Tells the controller whether Windows is power saving (controller command 0xB3). |  | no |
| 128 | *(no name)* | `SetChargeMode` | yes | One controller bit called PL3E, also kept in CMOS. Control Center calls it "charge mode"; the name hints at a power limit. What it does isn't visible. The read has no name in Windows' list. |  | no |
| 129 | `GetAIBoostStatus` | `SetAIBoostStatus` | yes | "AI Boost": one controller bit (FESC). What the controller does with it isn't visible. Control Center never turns it on for this model. | 0 | yes ("GPU boost / OC") |

## Battery and charging

| No. | Read | Write | Works here | What it does on this laptop | Now | AeroCtl Plus |
|---:|---|---|---|---|---|---|
| 72 | `GetBatteryCount` ✗ | *(no name)* | no effect | The read isn't in this BIOS. The write (no name in Windows' list) only reads the cycle count back. |  | no |
| 73 | `GetMaxCharge` | `SetMaxCharge` | yes | Max-charge bit (MAXC), also kept in CMOS. | 0 | report only |
| 97 | `GetBatteryHealth` | *(no name)* | yes | Asks the controller for battery health (command 0x90). The write (no name) only reads it back. | 1 | yes |
| 100 | `GetChargePolicy` | `SetChargePolicy` | yes | Charging mode (BCPS), also kept in CMOS. | 4 | yes |
| 101 | `GetChargeStop` | `SetChargeStop` | yes | Charge-stop percentage (BCPC), also kept in CMOS. | 65 | yes |
| 109 | `getBattCyc1` | — | yes | Battery cycle count, high byte (CYC2). |  | yes |
| 110 | `getBattCyc` | — | yes | Battery cycle count, low byte (CYC1). |  | yes |
| 122 | `GetSleepUSBCharge` | `SetSleepUSBCharge` | yes | USB charging while asleep (S3UC). | 0 | yes |
| 123 | `GetHibernationUSBCharge` | `SetHibernationUSBCharge` | yes | USB charging while hibernating or off (S4UC). | 0 | yes |
| 208 | `GetSmartCharge` | `SetSmartCharge` | yes | Smart charge (USBC; controller command 0xE7). | 1 | yes |
| 209 | `CheckSmartCharge` | — | yes | Whether smart charge is available (inverted SCEN). | 1 | report only |

## Devices, keys and lights

| No. | Read | Write | Works here | What it does on this laptop | Now | AeroCtl Plus |
|---:|---|---|---|---|---|---|
| 108 | `IsDeviceExist` | — | yes | A "device exists" bit (NTEX); which device isn't clear. | 0 | report only |
| 115 | — | `SetBluetoothLED` | yes | Bluetooth light (controller command 0x66). |  | yes |
| 116 | — | `SetWiFiLED` | yes | Wi-Fi light (controller command 0x65). |  | no |
| 120 | — | `DisableBTFnKey` | yes | Turns the Bluetooth Fn key off or on (BTKY). |  | no |
| 193 | `GetBluetooth` | `SetBluetooth` | yes | Bluetooth radio (BTON). | 1 | yes |
| 194 | `GetWiFi` | `SetWiFi` | yes | Wi-Fi radio (WNON). | 1 | report only |
| 195 | `GetW35G` | `SetW35G` | yes | Mobile broadband power (P2ON; command 0xE2). This laptop has no modem. | 0 | no |
| 196 | `GetBirightnessOff` | `SetBrightnessOff` | yes | Screen backlight off (LCDO; command 0x95). | 0 | yes |
| 197 | `GetCamera` | `SetCamera` | yes | Webcam power (CDON; command 0xE4). | 1 | yes |
| 199 | *(no name)* | `WMISetMuteStatus` | yes | Mute state (MUTE). The read has no name in Windows' list. |  | no |
| 202 | `GetTouchPad` | `SetTouchPad` | yes | Touchpad (PSON). | 1 | no (uses Windows' touchpad setting) |
| 203 | `GetWinkeyBlocking` ✗ | `BlockWinkey` | yes | Windows-key lock (WINK). Only the write is in this BIOS. |  | no |
| 239 | `GetLid1Status` | — | yes | Lid open or closed (LSTE). | 1 | yes |
| 246 | `GetKeyBoardBackLight` | `SetKeyBoardBackLight` | yes | Keyboard backlight level (KBLL). | 0 | no (talks to the keyboard over USB) |
| 247 | `QueryLightSensor` | — | yes | Ambient light sensor (LUX); reads 0 here. | 0 | report only |

## Sensors

| No. | Read | Write | Works here | What it does on this laptop | Now | AeroCtl Plus |
|---:|---|---|---|---|---|---|
| 225 | `getCpuTemp` | — | yes | CPU temperature (TCPU). | 48 | yes |
| 226 | `getGpuTemp1` | — | yes | GPU temperature (TGP1). | 42 | yes |
| 227 | `getGpuTemp2` | — | yes | Second GPU temperature (TGP2); reads 0 here. | 0 | yes |
| 228 | `getRpm1` | — | yes | Fan 1 speed in RPM. |  | yes |
| 229 | `getRpm2` | — | yes | Fan 2 speed in RPM. |  | yes |

## Dates kept in CMOS

| No. | Read | Write | Works here | What it does on this laptop | Now | AeroCtl Plus |
|---:|---|---|---|---|---|---|
| 99 | `GetPowerOnTime` | `SavePowerOnTime` | yes | A date and time kept in CMOS (bytes 0x32–0x36); Control Center's "power-on time". |  | report only |
| 130 | `GetFirstDate` ✗ | `SaveFirstDate` | yes | Another date kept in CMOS (bytes 0x37–0x41). Only the write is in this BIOS. |  | report only |

## Listed by Windows but not in this BIOS

These fail with "Invalid object" on this laptop (other Gigabyte models may have them):

- 82: `SetNvD1`
- 83: `SetNvD2`
- 84: `SetNvD3`
- 85: `SetNvD4`
- 86: `GetThermalData`, `SetNvD5`
- 89: `GetLightBar`, `SetLightBar`
- 96: `GetDeepFan`, `SetDeepFan`
- 98: `GetFanHealth`
- 105: `GetVRStatus`, `SetVRStatus`
- 117: `TurnOffFan`
- 118: `ControlSLIMode`
- 121: `DisableCommFnKey`
- 124: `CheckUCFSupport`
- 126: `GetCamera2`, `SetCamera2`
- 127: `GetTouchScreenSupport`
- 131: `SetRGBLed`
- 132: `GetEcValueBoostStatus`, `SetEcValueBoostStatus`
- 133: `GetWhisperMode`, `SetWhisperMode`
- 192: `GetBrightness`, `SetBrightness`
- 204: `DecreaseBrigtness`
- 205: `IncreaseBrightness`
- 206: `GetTurboMode`, `SetTurboMode`
- 207: `NotifyInWindows`
- 210: `CheckSmartTurbo`
- 211: `GetUSB30`
- 212: `SetUSB30`
- 213: `CheckUSB30`
- 214: `GetDockingStatus`
- 215: `GetTouchScreen`
- 216: `SetTouchScreen`
- 219: `GetSmartTurbo`
- 220: `SetSmartTurbo`
- 230: `GetPEG2orSG2`, `SetPEG2orSG2`
- 231: `GetDynamicBoostStatus`, `SetDynamicBoostStatus`
- 240: `SetKeyboardMatrix`
- 241: `GetKeyboardMatrix`
- 242: `GetSmartTurboStatus`, `SmartTurboControl`
- 243: `GetGSensorStatus`, `SetGSensorStatus`
- 244: `GetOnboardLANStatus`, `SetOnboardLANStatus`
- 245: `CheckDocking`, `NotifyHDMIStatus`
- 249: `QueryThermalSensor`
- 252: `CheckBIOSMode`
- 253: `ToggleRotationLock`
- 254: `Check3GModule`, `NotifyEC3GDevice`

## In this BIOS but not named by Windows

A program can only call a function that has a name, so these five can't be reached through WMI. None of them is needed:

- Write 70: sets the CPU fan duty (the fans are already controlled through 112 and 107).
- Write 72: only reads the battery cycle count back.
- Write 97: only reads battery health back.
- Read 128: the PL3E bit that `SetChargeMode` writes.
- Read 199: the mute state that `WMISetMuteStatus` writes.

## Things that are not firmware functions

- **NVIDIA Dynamic Boost** (up to +15 W for the GPU when the CPU is light) is run by NVIDIA's driver through the "NVIDIA Platform Controllers and Framework" device (`ACPI\NVDA0820\NPCF`). The BIOS gives it fixed numbers (+15 W / −15 W). It has no working firmware switch, and the driver refuses power-limit changes on this laptop (NVML "not supported").
- **CPU power limits** (Control Center's ECO / Normal / Sport / Sport+ / Boost: 38 / 45 / 52 / 58 / 62 W long-term, 107 W short-term) were set through Intel XTU, not through these functions.

## How this was checked

- Function names and numbers: the `GB_WMIACPI_Get` and `GB_WMIACPI_Set` classes as Windows reports them (`WmiMethodId`).
- What each does: the laptop's ACPI tables (from `HKLM\HARDWARE\ACPI`), decompiled with `iasl`, `WMBC` and `WMBD` methods; the NVIDIA settings in the `NPCF` device of the Optimus SSDT.
- Values: AeroCtl Plus's `firmware-report.txt`.
- GPU Turbo: tested with `SetNvPowerConfig` 1 and 0 while reading NVIDIA's enforced power limit (95 W → 105 W → 95 W).
