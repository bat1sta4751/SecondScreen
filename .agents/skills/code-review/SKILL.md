---
name: code-review
description: >-
  Review local changes, commits, or pull requests in SecondScreen (.NET 10
  Windows desktop + Android Kotlin/Gradle USB second monitor). Use whenever the
  user asks for a code review, PR review, security check, or pre-release audit.
---

# SecondScreen Code Review

## 1. Gather Scope
- Local changes: `git status -sb` and `git diff` (plus `git diff --cached` if staged).
- GitHub PR: `gh pr view <NUMBER> --json title,body,files,statusCheckRollup` and `gh pr diff <NUMBER>`.

## 2. Project-Specific Checks
- **Desktop graphics & DPI:** Audit DXGI screen capture, staging texture matching, `PerMonitorV2` DPI awareness, resource disposal, and `--warnaserror` cleanliness.
- **Android / Gradle:** Check `compileSdk`, AGP, Kotlin, and AAR metadata compatibility (e.g., `androidx.core:core-ktx` SDK requirements).
- **Security invariants:** Preserve USB loopback-only (`127.0.0.1`) binding, constant-time 256-bit session token checks, safe `ArgumentList` ADB execution with device serial allowlisting, bounded packet sizes, and `allowBackup="false"`.
- **Installer & hygiene:** Check Inno Setup (`installer/SecondScreen.iss`) upgrade detection, GPL-3.0 & `THIRD_PARTY_NOTICES.md` consistency, no secrets, no hardcoded local paths, and no committed build artifacts.

## 3. Verify
```powershell
dotnet build desktop/SecondScreen.Desktop.csproj -c Release --warnaserror
# In android/:
.\gradlew.bat assembleDebug assembleRelease --no-daemon
```
Report exact pass/fail evidence.

## 4. Output Format
Rank findings **Critical / High / Medium / Low** with file path, line number, impact, and concrete fix, followed by a verdict (**Approve / Request Changes / Needs Follow-up**).
