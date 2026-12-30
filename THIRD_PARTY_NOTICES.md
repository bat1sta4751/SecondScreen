# Third-Party Notices

SecondScreen uses the following open-source libraries and interacts with optional third-party tools. Each component remains subject to its respective license.

## Desktop (.NET) Dependencies

- **Vortice.Direct3D11**, **Vortice.DXGI**, **Vortice.MediaFoundation**, **Vortice.Mathematics**
  - Project: https://github.com/amerkoleci/Vortice.Windows
  - License: MIT License

- **SharpGen.Runtime** / **SharpGen.Runtime.COM**
  - Project: https://github.com/SharpGenTools/SharpGenTools
  - License: MIT License

## Android Dependencies

- **AndroidX Core KTX (`androidx.core:core-ktx`)** & **AndroidX AppCompat (`androidx.appcompat:appcompat`)**
  - Project: https://developer.android.com/jetpack/androidx
  - License: Apache License 2.0

## Optional / Bundled External Tools

- **Android SDK Platform-Tools (`adb`)**
  - Source: https://developer.android.com/tools/releases/platform-tools
  - License: Apache License 2.0 / Android SDK License
  - Note: Platform-Tools binaries are excluded from this Git repository and downloaded/bundled separately when packaging installers.

- **Virtual Display Driver (Optional, user-installed for Extended Monitor mode)**
  - Project: https://github.com/VirtualDrivers/Virtual-Display-Driver
  - License: MIT License
  - Note: The Windows installer can optionally download the official MIT-licensed `VirtualDriverControl` installer directly from upstream GitHub Releases with pinned SHA-256 verification; it is not bundled in this repository or inside `SecondScreen-Setup.exe`.
