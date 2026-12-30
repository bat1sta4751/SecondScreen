# Code Signing & Antivirus Reputation Guide

This guide documents the heuristic hardening already applied to SecondScreen Windows binaries and how to sign official releases to eliminate Windows SmartScreen and antivirus reputation warnings (e.g., Norton `WS.Reputation.1`).

## Hardening Already Applied

The following measures are built into `desktop/` and `installer/SecondScreen.iss`:

- **Full PE version metadata** on both `SecondScreen.exe` and `SecondScreen-Setup.exe` (`CompanyName`, `ProductName`, `ProductVersion`, `FileVersion`, `FileDescription`, `LegalCopyright`).
- **Standard compression** (`Compression=lzma2`, `SolidCompression=no`) instead of `lzma2/ultra64` solid archives, reducing aggressive-packer heuristic flags.
- **Native Inno Setup upgrade flow** using `AppMutex=SecondScreen_Desktop_SingleInstance_v1`, `CloseApplications=yes`, and `CloseApplicationsFilter=*.exe`.
- **No hidden forced kills or nested silent uninstallers** (removed hidden `taskkill.exe /F` calls and silent `unins000.exe /VERYSILENT` execution from `PrepareToInstall`).
- **No bundled third-party driver binaries** — the optional Virtual Display Driver installer is downloaded at install time via Inno Setup's native `CreateDownloadPage` and verified against a pinned SHA-256 hash.
- **Custom application icon** embedded via `SetupIconFile=..\desktop\Assets\SecondScreen.ico`.

## Signing Releases with `ISCC.exe`

`installer/SecondScreen.iss` supports optional Authenticode signing when the `SignTool` preprocessor define is supplied:

```iss
#ifdef SignTool
SignTool=signtool
SignedUninstaller=yes
#endif
```

Pass the `signtool` command to Inno Setup 6 (`ISCC.exe`):

```powershell
# Example using a local certificate or HSM-backed signing tool
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" `
  /DSignTool `
  "/Ssigntool=signtool.exe sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /d SecondScreen /du https://github.com/bat1sta4751/SecondScreen $f" `
  installer\SecondScreen.iss
```

> **Note:** Also sign `dist\SecondScreen\SecondScreen.exe` (and `SecondScreen.dll` if desired) before running `ISCC.exe` so the installed app binary carries the same verified publisher signature as the setup executable.

## Recommended Signing Options

### SignPath.io (Free for Open-Source GPL-3.0 Projects)

- [SignPath Foundation](https://signpath.org/) provides free Authenticode code signing certificates and GitHub Actions integration for approved open-source projects under OSI licenses such as **GPL-3.0**.
- Signing runs inside isolated build environments directly from verified GitHub releases/tags without storing private keys on local machines.

### Microsoft Trusted Signing

- [Microsoft Trusted Signing](https://azure.microsoft.com/en-us/products/trusted-signing/) is a cloud-managed signing service with low monthly cost and built-in `signtool.exe` / GitHub Actions support.
- Recommended for commercial builds or if SignPath onboarding is not desired.

## Submitting Unsigned Builds for False-Positive Review

If a release is distributed unsigned and triggers a false-positive or low-reputation alert, submit the exact release file (`SecondScreen-Setup.exe` or `SecondScreen.exe`) along with its SHA-256 from `SHA256SUMS.txt`:

- **Microsoft Security Intelligence (Defender / SmartScreen):** <https://www.microsoft.com/en-us/wdsi/filesubmission>
- **Norton / Gen Digital False Positive Portal:** <https://submit.norton.com/>

Include the GitHub repository URL (`https://github.com/bat1sta4751/SecondScreen`) and release tag in the submission notes.
