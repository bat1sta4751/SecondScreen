# External Tools

To keep the Git repository clean and free of third-party binaries, **Android SDK Platform-Tools (`adb.exe`)** is not committed to source control.

## Obtaining `adb`

SecondScreen automatically checks:
1. `tools/platform-tools/adb.exe` (relative to the app or repository root)
2. `%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe`
3. Your system `PATH`

To bundle `adb` locally for development or packaging the Windows installer:
1. Download the official **Android SDK Platform-Tools for Windows** from Google:
   https://developer.android.com/tools/releases/platform-tools
2. Extract `adb.exe`, `AdbWinApi.dll`, and `AdbWinUsbApi.dll` into:
   ```
   tools/platform-tools/
   ```
