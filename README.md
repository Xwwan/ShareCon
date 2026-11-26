# ShareCon

[English guide](README.en.md) · [v0.1.0-beta.1 预发布说明](docs/release-notes-v0.1.0-beta.1.md) · [MIT 许可证](LICENSE)

**当前版本是 beta。Mac 输入捕获与注入尚未经过 Mac 实机验收。** 发布附件应包括 Windows 安装程序、Intel 与 Apple Silicon 两份 DMG 及 SHA-256 校验文件；Mac DMG 未使用开发者证书签名，也未公证。

ShareCon 让接在任意一台 Windows 11 或 macOS 设备上的键鼠控制同一局域网内的其他设备。每台设备仍显示自己的桌面。配对并设置相邻屏幕后，鼠标越过边缘时，指针和键盘输入转到目标设备；同一套键鼠越过反向边缘时返回本机原先的边缘附近。没有固定主控或从属设备：两端都能用各自的物理键鼠发起控制。单台设备可连接多台已配对设备；六设备（两台 macOS、四台 Windows）的模拟集成测试已覆盖逐台切换。

首版包括鼠标移动、五键点击、拖拽、横纵滚轮、常见键盘按键与 Ctrl/Command 快捷键转换、不同分辨率与缩放映射、断线重连、按键释放、紧急切回，以及浏览器中的局域网发现、配对、布局、权限和状态界面。文本输入法合成和触摸能力在协议中声明为 **不支持**。

> 当前仓库已在 Windows 11 的非交互工具会话完成构建与自动化测试。该会话无法访问桌面输入，且没有 Mac 实机；真实键鼠控制和 Mac 运行仍须按下文两机步骤验收。[实际验证记录](docs/验证与选型.md)

## Windows 11 构建与运行

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。在仓库根目录运行：

```powershell
dotnet publish ShareCon.App/ShareCon.App.csproj -c Release -r win-x64 --self-contained false -o artifacts/win-x64 --source .
./artifacts/win-x64/ShareCon.App.exe
```

也可运行 `powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/build.ps1` 构建。首次运行会在浏览器打开 `http://127.0.0.1:43821`。输入通信使用 TCP 43822，设备发现使用 UDP 43823；Windows 防火墙应允许该程序在**专用网络**接受这两个端口的连接。请从已登录的交互桌面运行，不要作为 Windows 服务运行。高权限窗口、UAC 安全桌面及锁屏界面不受支持。

Windows 安装包运行 `powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/build-setup.ps1`，得到 `artifacts/ShareCon-0.1.0-beta.1-win-x64-setup.exe`。它安装到当前用户的 `%LOCALAPPDATA%\Programs\ShareCon`，创建开始菜单入口和卸载项；升级和卸载保留 `%APPDATA%\ShareCon` 用户配置。安装器和应用均需 .NET 10 ASP.NET Core Runtime 或 SDK。升级前先从管理页关闭旧进程。源码目录运行时，仍需复制整个发布目录，不能只替换 EXE。

## macOS 构建与运行

在 macOS 14 或更新版本安装 .NET 10 SDK，在仓库根目录运行：

```bash
dotnet publish ShareCon.App/ShareCon.App.csproj -c Release -r osx-arm64 --self-contained false -o artifacts/osx-arm64 --source .
./artifacts/osx-arm64/ShareCon.App
```

Intel Mac 把 RID 改成 `osx-x64`。`bash packaging/macos/build.sh` 可在 Mac 本机签名 `.app` 并用 `hdiutil` 生成、校验 DMG。首次启动后，在“系统设置 → 隐私与安全性”中允许实际运行的 ShareCon 程序使用“输入监控”和“辅助功能”；macOS 15 起还需允许“本地网络”（[Apple 说明](https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy)）。授权后可能需要重启。管理页有权限检查与引导。换路径、重新签名或重新打包可能需要重新授权。对外分发需要开发者签名和公证；本仓库不包含签名密钥。

也可以在 Windows 上构建两种 Mac 架构的自包含 DMG，无需在目标 Mac 安装 .NET：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/build-dmg.ps1
```

产物位于 `artifacts/ShareCon-macOS-Intel-x64.dmg` 和 `artifacts/ShareCon-macOS-AppleSilicon-arm64.dmg`。Windows 构建的 `.app` 尚未签名；在对应架构的 Mac 上挂载 DMG，将 `ShareCon.app` 复制到用户的“应用程序”文件夹后，在终端运行：

```bash
mkdir -p ~/Applications
ditto /Volumes/ShareCon/ShareCon.app ~/Applications/ShareCon.app
codesign --force --deep --sign - --entitlements ~/Applications/ShareCon.app/Contents/ShareCon.entitlements ~/Applications/ShareCon.app
codesign --verify --deep --strict ~/Applications/ShareCon.app
~/Applications/ShareCon.app/Contents/MacOS/ShareCon.App
```

首次启动若被 macOS 拦截，在尝试打开后到“系统设置 → 隐私与安全性”选择“仍要打开”；仅在确认文件来自自己构建的产物时操作，详见 [Apple 的说明](https://support.apple.com/en-us/102445)。本机临时签名不等于开发者签名或公证。这里生成的是未经 Mac 实机运行验证的本地 DMG；ZIP 备份仍由 `build-macos.ps1` 同时生成。Mac 上的签名、权限授权与实际输入验收仍须在 Mac 本机完成；对外分发还需开发者签名和公证。Windows 上的 DMG 生成器使用固定版本的 [纯 Go HFS+/UDIF 库](https://pkg.go.dev/github.com/leaanthony/dmg)，并为 Mac 启动文件明确写入可执行权限。首次构建需要联网下载对应架构的 .NET 运行时包；未安装 Go 1.24 或更新版本时脚本会下载校验过的 Go 工具链。

更新 Mac 端时也要先退出旧进程，再复制、签名并启动新 `.app`。本轮配对协议已升为 v2，Windows 与 Mac 都必须使用本轮构建；已配对设备在两端升级后可沿用原有共享密钥。更换应用路径或签名后，重新检查 macOS 权限。

## 配对和使用

1. 将设备接入同一可互访的 IPv4 局域网，分别启动 ShareCon。管理页的“局域网设备”列表会显示检测到的在线设备；默认使用 UDP 43823 发现、TCP 43822 配对和传输。路由器若隔离客户端或阻止广播/组播，可在下方手动输入 IP。
2. 对未配对设备点“配对”，在目标设备管理页生成配对码，再把该 5 位数字码填到控制端。配对码五分钟有效、成功使用后失效；每个码最多尝试五次，耗尽后在目标设备重新生成。设备发现公告未经认证，仅作为地址提示，不会自动建立信任。已配对设备可直接从列表连接，IP 变化时仅在认证重连成功后更新保存的地址。
3. 一台设备管理两台 Mac、四台 Windows 时，让这台设备分别与另外五台配对，再拖动五张设备卡片，使屏幕边缘按实际位置相接。每对已配对设备的相对布局会通过认证加密连接同步：若 A 把 B 放在右侧，B 会把 A 显示在左侧，因为两端都以本机为原点。离线修改在重连后同步。只同步这一对设备；若其他设备也要直接控制某台目标，它们之间还需单独配对并安排相邻屏幕。屏幕尺寸按物理像素与系统缩放换算。
4. 从当前使用的物理键鼠把鼠标移过边缘，即由这台设备控制目标。顶部状态显示“正在控制某设备”或“正由某设备控制本机”；同一时刻接收端只接受一台控制者。被远端控制期间，接收端自己的物理键鼠暂时被抑制，其他设备会显示“对端忙碌”并退回。要在接收端恢复本机操作，让控制者反向越界，或在接收端按紧急快捷键、点击“紧急切回”。已连接设备列表还显示这一条连接实际协商出的鼠标和键盘控制能力；若显示“控制受限”，检查本机输入捕获、对端输入注入权限，并等待权限变更后的自动重连。反向越界返回时，本机指针落在返回边缘附近。连接断开后最多约十秒检测并切回本机，随后自动重连；“暂时断开”也会自动重连，重新连接不会自动抢走本机输入。
5. 紧急切回：Windows 按 **Ctrl+Alt+Shift+F12**，macOS 按 **Command+Option+Shift+Escape**，或点管理页“紧急切回”。该操作断开会话、释放 ShareCon 注入的按键，并将本机指针放回上次离开本机的边缘附近。
6. 结束程序：点管理页右上角“关闭 ShareCon”并确认。程序先断开连接、释放已按下的键鼠状态，再结束本机服务；只关闭浏览器标签页不会退出程序。

配对后的共享密钥只保存在各设备用户配置目录内，不写入仓库。Windows 位于 `%APPDATA%\ShareCon\sharecon.settings.json`；macOS 位于当前用户应用数据目录下的 `ShareCon/sharecon.settings.json`，文件权限限制为用户读写。不要把该文件复制到公共位置。

## 自动化测试

```powershell
dotnet run --project ShareCon.Core.Tests -c Release
dotnet run --project ShareCon.Platform.Mac.Tests -c Release
dotnet run --project ShareCon.App.Tests -c Release
dotnet run --project ShareCon.Core.Tests -c Release -- --benchmark
powershell -NoProfile -ExecutionPolicy Bypass -File packaging/windows/test-shutdown.ps1 -Executable ShareCon.App/bin/Release/net10.0/ShareCon.App.exe
```

第一组验证协议、短码认证加密、能力协商、坐标、四方向边缘与返回状态机及 UDP 发现；第二组验证 Mac HID 映射纯函数；第三组用实际 TCP 服务和模拟输入平台验证两机及六机配对、双向控制、Retina 光标被边缘钳住时的四方向切换、权限变化后的能力重新协商、拖拽、滚轮、快捷键、断线、紧急切回、控制权争用与释放、五次试码上限，以及双向、离线重连和并发编辑的布局同步。关闭脚本验证未带本机令牌时返回 403，带令牌时进程正常退出。基准只测本机加密 TCP 回环，**不能当作两机键鼠输入延迟**。

## 两机验收

1. 使用一台 Windows 11 与一台 macOS 设备，分别在交互登录会话中启动，确认两端权限均为“已就绪/已允许”，设备列表显示“已连接”，并确认 Mac→Windows 这一方向的鼠标与键盘能力为可用；记录系统版本、分辨率、缩放、网络与构建命令。若列表为空，检查 UDP 43823、防火墙及 Mac 本地网络权限，再用手动地址配对。
2. 从 Windows 控制 Mac：把 Mac 放在 Windows 右侧，确认 Mac 管理页自动显示 Windows 在左侧。测试连续移动、左/右/中键、拖拽窗口、纵横滚轮、字母数字、Shift/Alt、Ctrl+C/V/A/Z；确认 Mac 上分别表现为 Command 快捷键。用同一套 Windows 键鼠沿反向边缘返回，检查 Windows 指针出现在边缘附近，而不是屏幕中央。
3. 使用 Mac 自己的物理键鼠越过左侧边缘控制 Windows，重复上一步，确认 Command+C/V/A/Z 转为 Windows Ctrl 快捷键；观察 Mac 本机光标是否固定在离开边缘，Windows 光标是否独立移动。此时推动 Windows 自己的鼠标，确认不会和 Mac 控制相互争抢；按 Windows 紧急快捷键应立即恢复 Windows 本机键鼠。再从 Mac 越界并反向返回 Mac。然后在 Mac 管理页把 Windows 卡片贴到 Mac 右侧并点“保存布局”，确认两端布局更新且已连接、可控制，持续向右推动 Mac 鼠标越过屏幕最右端；到边缘后再推动几次，确认 Windows 收到移动、点击和按键。改动任一端的这对屏幕布局，检查另一端以相反方向更新。
4. 将两端设置为不同分辨率与缩放（例如 Retina 200% 和 Windows 1920×1080 100%），从 Mac 右侧相邻边缘的上、中、下三个位置往返，确认光标能越过物理边界且坐标没有明显跳跃；多显示器场景另测。可先在权限未就绪时配对，再授权，检查连接自动重建并显示可控制，而不必重新配对。
5. 远端按住按键及拖拽时断开 Wi-Fi、退出对端进程，再恢复网络。确认本机输入返回原边缘附近、远端没有卡住的键/鼠标键、自动重连后再次越界可用。离线时调整一端布局，重连后检查另一端同步；再分别用热键和管理页紧急切回。
6. 真实输入延迟应以同一台高速摄影设备同时拍到物理按键/鼠标与目标响应，采样至少 100 次并报告 p50/p95；同时用任务管理器和活动监视器记录空闲及持续移动时的 CPU/内存。不要用两机未同步的系统时间相减。

六机验收时再启动第二台 Mac 与另外三台 Windows（合计两台 Mac、四台 Windows）。确认控制端能发现五台目标，逐台配对后保持五条连接；把六张屏幕按相邻关系排列，从本机依次越界到每台目标并反向返回，每到一台测试滚轮与按键只作用于当前目标。然后依次关闭和恢复多台目标，检查仍在线设备可切换、掉线目标不会卡住按键，重连后能继续使用。五条连接仅同步各自配对的一对相对位置，不会让其余五台自动获得完整六机拓扑或互相的控制权限。**此步骤尚未在六台物理机器上完成。**

技术边界、协议和未来平台接口见 [架构说明](docs/架构与协议.md)。
