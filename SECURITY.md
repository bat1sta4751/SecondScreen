# Security Policy

## Supported Versions

| Version | Supported |
| ------- | --------- |
| 1.0.x   | Yes       |

## Reporting a Vulnerability

If you discover a security vulnerability in SecondScreen, please **do not** open a public GitHub issue.

Instead, report it privately using GitHub Security Advisories:
- https://github.com/bat1sta4751/SecondScreen/security/advisories/new

Please include:
- A clear description of the vulnerability and its potential impact
- Steps to reproduce or a minimal proof of concept
- The affected component (`desktop`, `android`, or `installer`) and version

You can expect an initial acknowledgment within **72 hours** and a coordinated disclosure timeline once a fix is verified.

---

## Security Architecture & Threat Model

SecondScreen is designed to stream your Windows desktop exclusively over USB to your own Android device with minimal attack surface:

1. **Loopback-Only Transport (`127.0.0.1`)**
   - The Windows desktop streaming server binds strictly to `IPAddress.Loopback` (`127.0.0.1`), never `0.0.0.0`.
   - Traffic travels over an authorized USB debugging tunnel (`adb reverse tcp:<port> tcp:<port>`), keeping the stream off Wi-Fi and LAN interfaces.

2. **Per-Session Loopback Authentication**
   - On every startup, `StreamServer` generates a fresh 256-bit cryptographically random session token (`System.Security.Cryptography.RandomNumberGenerator`).
   - The token is delivered directly to the companion Android activity via ADB (`am start`) and kept in memory only (never written to disk or backups).
   - Incoming TCP connections must complete an authenticated `ClientHello` handshake within 3 seconds using constant-time token verification (`CryptographicOperations.FixedTimeEquals`) **before** any video frames are sent or an active session can be replaced.
   - Unauthenticated handshake concurrency is bounded to mitigate local connection-flood DoS.

3. **Safe Process & Input Handling**
   - All `adb` and Windows shell invocations use `ProcessStartInfo.ArgumentList` (no shell interpolation) combined with strict device serial allowlisting (`^[A-Za-z0-9._:\-]{1,128}$`) and port range clamping (`1024–65535`).
   - Wire protocol control packets are capped at 64 KB and video packets at 16 MB; all JSON fields (`width`, `height`, `fps`, `bitrateKbps`, `model`, `codec`, `scaleMode`) are sanitized and bounds-checked on both desktop and Android.
   - Settings are saved atomically via temporary file replacement.

4. **Android Companion Hardening**
   - `android:allowBackup="false"` prevents extraction of app state via ADB backup.
   - `android:usesCleartextTraffic="false"` blocks unintended plaintext HTTP traffic.
   - Zero telemetry, zero analytics, and zero outbound internet connections.

5. **Automated Security Checks**
   - GitHub CodeQL static analysis runs on C# and Kotlin code on every push, pull request, and weekly schedule.
   - Dependabot monitors NuGet, Gradle, and GitHub Actions dependencies for known vulnerabilities.

6. **Installer & Release Integrity**
   - The Windows installer uses per-user installation (`PrivilegesRequired=lowest`) and `desktop/app.manifest` declares `requestedExecutionLevel level="asInvoker"` — no unnecessary elevation, hidden `taskkill` invocations, or silent nested uninstallers are used.
   - The optional Virtual Display Driver task downloads the official upstream installer (`VirtualDriverControl-2.0.1-x64.exe`) via Inno Setup's native `CreateDownloadPage` with **pinned SHA-256 verification** before launching it (no third-party driver binaries are bundled in `SecondScreen-Setup.exe`).
   - Every GitHub Release publishes `SHA256SUMS.txt` for verifying downloaded artifacts; optional Authenticode signing support is built into `installer/SecondScreen.iss` (see [`installer/SIGNING.md`](installer/SIGNING.md)).
