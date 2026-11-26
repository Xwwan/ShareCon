# ShareCon

ShareCon lets a keyboard and mouse connected to a Windows 11 or macOS computer
control a paired computer on the same trusted LAN. Each device keeps its own
desktop. Move the pointer across an adjacent screen edge to switch control.
Either device can initiate control. This is **v0.1.0-beta.1**: Mac physical
input is still awaiting hardware acceptance testing.

## Install and use

On Windows 11 x64, install the .NET 10 ASP.NET Core Runtime or SDK, run the beta `setup.exe`
from your signed-in desktop, and launch ShareCon from the Start menu. The
installer registers a per-user uninstall entry in Windows Settings. Exit from
the management page before upgrading or uninstalling. User settings remain in
`%APPDATA%\ShareCon\sharecon.settings.json`.

On macOS 14+, select the Intel x64 or Apple Silicon arm64 DMG, copy
`ShareCon.app` to `~/Applications`, and run from the user session. The DMGs
are unsigned and unnotarized. Check the SHA-256 file, then follow the Mac
ad-hoc signing steps in [Chinese README](README.md) if needed. Grant Input
Monitoring and Accessibility, plus Local Network on macOS 15+. Mac hardware
behavior is not yet verified.

The management page opens at `http://127.0.0.1:43821`. Allow TCP 43822 and
UDP 43823 on your private LAN. On one device, generate a five-digit pairing
code; enter it on the other. Place paired device cards side by side in the
layout. Move the pointer over a shared edge to switch. Use the management
page's emergency return or Ctrl+Alt+Shift+F12 (Windows) / Command+Option+Shift+Escape
(Mac) to return. Close the app with **Close ShareCon** in the management page.

Both peers must run protocol v2. Upgrade both together. Pairing secrets and
settings are preserved, but changing the Mac app path/signature can require
new permission grants.

## Build and test

Install .NET 10 SDK. On Windows 11, from the repository root:

```powershell
dotnet run --project ShareCon.Core.Tests -c Release
dotnet run --project ShareCon.Platform.Mac.Tests -c Release
dotnet run --project ShareCon.App.Tests -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/build-setup.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/test-setup.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/build-dmg.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File packaging/release.ps1
```

`build-dmg.ps1` needs Go 1.24+ or downloads a pinned Go toolchain. It also
needs macOS .NET runtime packs from NuGet. `release.ps1` produces the three
release assets and `SHA256SUMS.txt` in ignored `artifacts/`. On Mac, use
`bash packaging/macos/build.sh osx-arm64` or `osx-x64` to build and validate
a local DMG with `hdiutil`. Do not describe Windows cross-built DMGs as Mac
runtime tested.

After reviewing the assets and explicitly approving publication, run
`powershell -NoProfile -ExecutionPolicy Bypass -File packaging/publish.ps1
-ConfirmPublish`. The script checks the clean release branch and hashes,
pushes it to the new repository's `main` and release branches over SSH, and
creates a GitHub prerelease with all four assets. Git push uses the SSH key;
GitHub CLI (`gh`) needs its own API authentication for Release creation. To
push branches over SSH without creating a Release, add `-PushOnly`.

See [release notes](docs/release-notes-v0.1.0-beta.1.md),
[test results](docs/验证与选型.md), [architecture](docs/架构与协议.md),
[contribution guide](CONTRIBUTING.md), and [security policy](SECURITY.md).
