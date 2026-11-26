# ShareCon v0.1.0-beta.1 (prerelease / 预发布)

ShareCon shares mouse and keyboard input between paired Windows 11 and macOS
desktops on a trusted local network. This is a beta because macOS physical
input has not been accepted on Mac hardware. Do not use it for critical work.

ShareCon 可让局域网内已配对的 Windows 11 与 macOS 桌面共享键鼠。本次为 beta：Mac
物理输入尚未经过实机验收。

## Assets / 附件

- `ShareCon-0.1.0-beta.1-win-x64-setup.exe`: per-user Windows installer;
  requires .NET 10 ASP.NET Core Runtime or .NET 10 SDK. Run from an
  interactive signed-in desktop. Close ShareCon in its management page before
  installing, upgrading, or uninstalling.
- `ShareCon-macOS-Intel-x64.dmg`: Intel x64 macOS 14+ application.
- `ShareCon-macOS-AppleSilicon-arm64.dmg`: Apple Silicon arm64 macOS 14+ application.
- `SHA256SUMS.txt`: SHA-256 checksums for the three assets.

The Mac DMGs are **unsigned and unnotarized**. They were built on Windows and
statically checked there, not mounted or run on a Mac. Users may need to
ad-hoc sign locally and grant Input Monitoring, Accessibility, and on macOS 15+
Local Network permission. Check the source and checksum before bypassing
Gatekeeper. Developer signing and notarization are pending credentials.

Mac DMG **未使用开发者证书签名，也未公证**。本轮只在 Windows 上完成静态检查，没有
在 Mac 上挂载或启动。首次运行需要输入监控、辅助功能权限，macOS 15 起还需本地网络权限。

## Upgrade / 升级

Both peers must upgrade together: this release uses wire protocol **v2** and
does not interoperate with older versions. Close the running app first.
Pairing secrets and settings remain in the user's application data directory;
the Windows installer preserves them on upgrade and uninstall. On Mac, replace
the entire `.app` and recheck permissions if its path or signature changed.

两端都必须升级至协议 v2；旧版无法互通。更新前退出程序。用户配置与配对密钥保留在用户
配置目录，Windows 升级和卸载不会删除。Mac 更换应用路径或签名后须重新检查权限。

## Known limits / 已知限制

- Mac event tap capture, injection, edge switching, inbound suppression,
  keyboard shortcut behavior, permission prompts, and resource use have **not**
  been verified on Mac hardware.
- Windows physical input capture and injection were not exercised in the
  non-interactive build session. Automated App tests use simulated platforms.
- LAN discovery was not verified across physical machines. A private network
  and firewall access to TCP 43822 and UDP 43823 are required.
- Text composition, clipboard sync, touch, elevated/UAC desktop input, and
  independent per-monitor layout are unsupported. Cryptography has not been
  independently audited.

See `docs/验证与选型.md` for actual test and resource measurements.
