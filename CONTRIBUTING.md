# Contributing / 参与贡献

Issues and pull requests are welcome. Please describe the platform, OS version,
steps to reproduce, expected and actual behavior. For input bugs, say whether
the result came from physical devices, a virtual machine, or simulated tests.
Never attach pairing codes, `sharecon.settings.json`, device secrets, or logs
containing them. For security reports, use [SECURITY.md](SECURITY.md).

提交问题或 PR 时请写明平台、系统版本、复现步骤、预期与实际结果，并区分实机与模拟测试。不要上传配对码、用户设置或密钥。安全问题请按 SECURITY.md 私下报告。

Build with .NET 10 SDK. Run Core, App, and Mac key mapping test projects before
submitting a PR. Keep source and documentation UTF-8; release binaries belong
in `artifacts/` and must not be committed. Changes to the wire protocol require
both platforms to use the same `ShareCon.Core.Protocol.Version`.

使用 .NET 10 SDK 构建。提交前运行三个测试项目。协议变更必须同步两端并更新升级说明。
