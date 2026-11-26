# Third-party dependencies / 第三方依赖

| Component | Used for | License |
| --- | --- | --- |
| .NET 10 / ASP.NET Core | Runtime and management UI | MIT; see [dotnet/runtime](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) and [aspnetcore](https://github.com/dotnet/aspnetcore/blob/main/LICENSE.txt) |
| Go standard library | Build-time DMG helper | BSD-3-Clause; see [Go LICENSE](https://go.dev/LICENSE) |
| `github.com/leaanthony/dmg` at `3d3581c3dfa3` | Build-time HFS+/UDIF DMG generation | MIT, copyright 2023 Lea Anthony; see [upstream LICENSE](https://github.com/leaanthony/dmg/blob/master/LICENSE) |

The Go helper dependency is pinned in `packaging/dmgpack/go.mod` and `go.sum`.
No third-party NuGet package is referenced by the application. Microsoft and
Apple operating-system APIs are called via platform interfaces.

Go DMG 构建依赖已锁定版本；应用本身不引用第三方 NuGet 包。
