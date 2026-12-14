# SecondScreen — Minimal USB Second Monitor for Android

[![CI](https://github.com/bat1sta4751/SecondScreen/actions/workflows/ci.yml/badge.svg)](https://github.com/bat1sta4751/SecondScreen/actions/workflows/ci.yml)
[![CodeQL](https://github.com/bat1sta4751/SecondScreen/actions/workflows/codeql.yml/badge.svg)](https://github.com/bat1sta4751/SecondScreen/actions/workflows/codeql.yml)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)

Turn any Android tablet (or phone) into a crisp, low-latency **second monitor over USB** with automatic plug-in detection, auto-open, and automatic single-display revert on unplug.

## Downloads

Pre-built installers and APKs are published on the [GitHub Releases](https://github.com/bat1sta4751/SecondScreen/releases) page:

- **Windows Setup Installer (`SecondScreen-Setup.exe`)** — Installs SecondScreen, creates Start Menu & optional Desktop/Startup shortcuts, bundles `adb` and `SecondScreen.apk`, and launches the guided 4-step Setup Wizard.
- **Android Companion APK (`SecondScreen.apk`)** — Also bundled inside the Windows installer for one-click USB installation.

## Key Features

- **Guided 4-Step Setup Wizard** — Automatically runs on first launch (or anytime via the **Setup** button / tray menu):
  1. Choose **Extended Second Monitor** (with live [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) detection) or **Mirror** mode
  2. Live **USB Debugging** & tablet connection detector
  3. Live check & **1-click Android APK install** over USB
  4. Default framerate, quality preset, auto-open, auto-revert, and Windows startup preferences
- **Plug-and-Play Monitor Behavior** — Automatically extends your Windows desktop onto the virtual display when your tablet connects via Windows CCD APIs, and cleanly reverts back to your physical monitor(s) when unplugged, paused, or closed.
- **Low-Latency Hardware Pipeline** — DXGI Desktop Duplication (in-place cursor compositing, coarse-strip 64-bit BGRA→NV12 conversion, cached scale maps, 1 ms timer pacing) + Windows Media Foundation hardware **H.264 / HEVC** encoder with pooled frame buffers + Android hardware `MediaCodec` direct-to-`SurfaceView` zero-copy decoder.
- **Minimal Dark UI & System Tray** — Hot-apply resolution (*Match Tablet*, 720p–1600p, or *Custom*), framerate (`30`/`60`/`90`/`120` FPS), bitrate (`4–50 Mbps`), codec, and fit mode.
- **Tablet Quick-Hide Stats HUD** — Tap anywhere on the tablet screen to toggle live FPS, latency, bitrate, resolution, **Pin Stats**, orientation lock, and fit/fill/stretch.

## Security

SecondScreen is built with local-first security in mind (see [SECURITY.md](SECURITY.md) for the full threat model and vulnerability reporting instructions):

- **USB Loopback Only**: The desktop server binds exclusively to `127.0.0.1` and streams over an authorized `adb reverse` USB tunnel — nothing is exposed to Wi-Fi or your LAN.
- **Per-Session Authentication**: Each session generates a fresh 256-bit cryptographically random token verified in constant time before any video frames are transmitted or an active client can be displaced.
- **Hardened Process & Protocol Handling**: Safe `ArgumentList` ADB execution with strict device serial allowlisting, bounded packet sizes, sanitized inputs, `allowBackup="false"`, and zero telemetry.

## Building From Source

### Prerequisites
- **Windows Desktop App**: [.NET 10 SDK](https://dotnet.microsoft.com/download) (Windows x64)
- **Android Companion App**: JDK 17 + Android SDK (API 35)
- **Windows Installer (optional)**: [Inno Setup 6](https://jrsoftware.org/isinfo.php)
- **ADB Platform-Tools**: See [tools/README.md](tools/README.md)

### Build Commands

1. **Publish Windows Desktop App**:
   ```powershell
   dotnet publish desktop\SecondScreen.Desktop.csproj -c Release -o dist\SecondScreen
   ```
2. **Build Android Companion APK**:
   ```powershell
   cd android
   .\gradlew.bat assembleDebug
   Copy-Item app\build\outputs\apk\debug\app-debug.apk ..\dist\SecondScreen.apk
   Copy-Item app\build\outputs\apk\debug\app-debug.apk ..\dist\SecondScreen\SecondScreen.apk
   ```
3. **Bundle ADB (for standalone distribution)**:
   ```powershell
   New-Item -ItemType Directory -Force dist\SecondScreen\tools\platform-tools | Out-Null
   Copy-Item tools\platform-tools\adb.exe, tools\platform-tools\AdbWinApi.dll, tools\platform-tools\AdbWinUsbApi.dll dist\SecondScreen\tools\platform-tools\
   ```
4. **Build Windows Setup Installer**:
   ```powershell
   ISCC.exe installer\SecondScreen.iss
   ```
5. **Run Hardware Pipeline Self-Test**:
   ```powershell
   .\dist\SecondScreen\SecondScreen.exe --self-test
   ```

## License

SecondScreen is released under the [GNU General Public License v3.0 (GPL-3.0)](LICENSE). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for third-party library attributions.
