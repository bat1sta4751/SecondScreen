# SecondScreen — Workspace Rules

Minimal, low-latency USB second monitor for Android tablets & phones on Windows (`.NET 10` desktop + Android Kotlin/Gradle companion) licensed under **GPL-3.0**.

## Orientation
- Read `README.md`, `SECURITY.md`, `desktop/SecondScreen.Desktop.csproj`, `android/`, and `installer/SecondScreen.iss` before making changes.
- Use `.agents/skills/code-review/SKILL.md` for code reviews and PR audits.

## Verification Commands
```powershell
dotnet build desktop/SecondScreen.Desktop.csproj -c Release --warnaserror
# Android companion (from android/):
.\gradlew.bat assembleDebug assembleRelease --no-daemon
```

## Security & Repo Rules
- Keep desktop server bound to USB loopback **`127.0.0.1`** only (never expose to Wi-Fi/LAN).
- Preserve per-session 256-bit auth token validation, safe `ArgumentList` ADB execution with serial allowlisting, and `allowBackup="false"`.
- Preserve **GPL-3.0** license consistency and keep `THIRD_PARTY_NOTICES.md` accurate.
- Never commit secrets, build outputs (`bin/`, `obj/`, APKs, installers), or hardcoded local machine paths.
- **Local Handoff (Private / Never Commit):** If a local `HANDOFF.md` exists in the repo root (git-excluded via `.git/info/exclude`), keep it updated after major code changes, PR merges, or releases — and **never** stage or commit `HANDOFF.md` to this public repository.
