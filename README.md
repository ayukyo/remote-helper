# Remote Helper · 远程桌面工作台

[![Windows build](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml) [![Latest release](https://img.shields.io/github/v/release/ayukyo/remote-helper?display_name=tag&sort=semver)](https://github.com/ayukyo/remote-helper/releases/latest) [![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**记一次，以后一键连接。** Remote Helper 是一个本地优先的远程桌面工作台，支持 Windows 与 Linux。默认简体中文，可即时切换 English。

[**下载最新正式版**](https://github.com/ayukyo/remote-helper/releases/latest) · [更新记录](CHANGELOG.md) · [反馈问题](https://github.com/ayukyo/remote-helper/issues)

![Remote Helper 工作台界面](docs/workspace-real.png)

> 截图为隔离演示数据；示例地址不指向真实设备，不含真实凭据。

## 亮点

- **标准远程桌面**：保存主机与账号，一键调用 Windows `mstsc.exe` 或 Linux FreeRDP；密码交由系统凭据或平台安全存储保护。
- **RK 远程桌面**：通过 USB ADB 连接 RK3576，内置 VNC 预览并支持鼠标、键盘操作；Windows 普通用户无需管理员权限或防火墙放行。
- **远端截图与重启**：标准 RDP 和 RK 卡片都支持截取远端当前屏幕到本机；重启必须先弹窗明确确认，取消或 Esc 不会发送请求。
- **SSH 终端与文件互传**：Windows 与 Linux 均提供内置分栏工作台，在同一连接中同时使用交互式终端和 SFTP 文件管理，不需要另装终端客户端。「上传」与「新建文件夹」位于文件工具栏两侧，右键文件或文件夹即可下载、重命名、删除、压缩或解压；支持递归下载文件夹与 ZIP / TAR / TAR.GZ 归档。入口仅出现在已保存用户名和密码的标准 RDP 连接上，使用独立的 SSH 22 会话；RK 远程桌面（ADB/VNC）不提供 SSH 与 SFTP。
- **桌面锁屏自动解锁**：标准 RDP 连接保存了密码，且目标为 Ubuntu GNOME X11 锁屏界面时，连接前会先经 SSH 尝试解锁桌面，再交给 `mstsc.exe` 或 FreeRDP；Wayland、未保存密码或 SSH 不可达时安静跳过，不改变原流程。
- **只读设备信息**：卡片上的信息按钮可按需读取设备型号、系统、处理器、内存、存储与网络等快照，仅在弹窗展示；不安装软件、不重启、不修改设备设置。
- **USB 设备探索**：只读发现受支持的 RK3576、NVIDIA Jetson USB 网络设备，已有卡片可定位，新设备可预填创建；不会自动保存、连接或填入凭据。NVIDIA USB 直连地址不是局域网地址，需显式输入该设备临时 SSH 凭据读取可用的局域网 IPv4 后才能创建卡片；这些凭据不保存到卡片。
- **按需准备 Ubuntu 桌面**：先只读体检，再按计划配置常规 Ubuntu GNOME，或固定基线内的 Jetson Orin NX / Nano 无屏环境。默认关闭，不擅自修改设备。
- **检查更新**：启动或点击「检查更新」时查询最新正式版；有新版本才显示提醒，点击后由系统浏览器打开经过校验的固定 Release 页面，**不自动下载、不自动安装**。
- **本地优先**：记录存在本机，不依赖云端账号；中英文界面、紧凑窗口、搜索、分组、置顶与撤销删除。最大化或拉高窗口后，工作台主区可独立滚动查看最后一张卡片，不必退回较小窗口。

## 快速开始

当前版本 **1.15.5**。Windows 10/11 x64 交付为单个自包含 `RemoteHelper.exe`（内含 .NET 运行时与界面资源），无需安装、Node 或额外 .NET。它仍需系统 WebView2 Runtime、`mstsc.exe` 和当前用户凭据管理器；从源码构建时 EXE 位于 `dist\RemoteHelper.exe`。本版修复 Orin NX / Nano 原厂显示布局下拔除 HDMI 后仍被误判为有实体屏的问题：热拔出后内核连接器可能残留 `connected`，但 Xorg 已没有可用输出。检测现区分内核原始状态与可用物理输出，对非受管布局用成功的 RandR 查询核实实际输出；这样无屏时可按已知基线恢复虚拟桌面，同时保留接入实体显示器时的受管布局恢复能力。

1. 从 [Releases](https://github.com/ayukyo/remote-helper/releases/latest) 下载 `RemoteHelper.exe` 放到本地可信文件夹后双击；从源码构建时 EXE 位于 `dist\RemoteHelper.exe`。
2. 首次启动载入无密码示例。点击「新增连接」保存地址、用户名和可选密码；已有记录可直接点卡片「连接」。
3. 未保存密码时，由原生远程桌面客户端提示输入。修改已有连接时，「仅保存」不会发起连接；只有点击「保存并连接」才会保存后连接。保存了密码的标准 RDP 连接在点击「连接」时会先尝试下面的锁屏自动解锁步骤；未保存密码的连接保持原生流程。
4. RK 板卡选择 **「RK 远程桌面」**，填写 `adb devices` 显示的 ADB 序列号并保存。板端需启用 USB 调试、已授权当前电脑，并运行带 VNC 后端的 Weston；默认端口 `5900`。关闭预览会释放 ADB 转发。
5. 需要时点「探索 USB 设备」，或对保存了 Ubuntu 凭据的连接执行只读「远程桌面体检」。
6. 标准连接保存了用户名和密码后，卡片上的「SSH」可打开终端与文件互传工作台；它使用独立的 SSH 22 连接，不要求远程桌面正在运行。RK 远程桌面卡片没有这个入口。
7. 卡片上的信息按钮可查看只读设备信息；仅在你点击后查询，不会随在线状态探测或连接自动执行。

Linux 原生客户端使用 GTK 3 + WebKit2GTK + FreeRDP，从同一 Release 下载 `RemoteHelper-linux-x64.tar.gz`：

```bash
tar -xzf RemoteHelper-linux-x64.tar.gz && cd RemoteHelper-linux
./remote-helper                 # 免安装运行；./install.sh 可安装到 ~/.local
```

依赖、Wayland/WSLg、密钥环与打包见 [Linux 客户端说明](linux/README.md)。

## 自动检查更新

- 仅查询固定仓库 `ayukyo/remote-helper` 的最新正式 Release；忽略草稿和预发布，按语义化版本只提醒**严格更新**的版本。
- 发布页地址由本机根据经过校验的版本标签生成，不跟随 API 返回的下载或外部链接；携带令牌、页面 HTML 和下载指令都不会被执行。
- 点击提醒只调用系统浏览器打开该 Release 页面；工具本身没有下载、替换程序或自更新逻辑。检查失败或离线时保持安静，不影响连接。
- 检查不写入连接记录、不上传本机数据。新版本提醒只在主页侧栏显示；「关于」不重复提供更新入口。

## 卡片在线状态

- 卡片地址右侧显示只读检测结果，约每 60 秒一次；窗口隐藏时暂停，上次检查未结束时不叠发。
- 标准 RDP 卡片仅探测所填端口是否接受 TCP 连接，不尝试登录，也不代表桌面会话或账号可用；RK 卡片仅执行 `adb get-state`，不创建转发或启动 VNC。两者都不会唤醒远程画面或写入设备配置。
- 「未授权」表示 ADB 等待设备端确认；「状态未知」表示暂时无法取得结果。检测失败保留最近一次结果，不误报离线。

## 远端截图与重启

- **截图**：每张 RDP 或 RK 卡片都有「截图」按钮，截取的是远端设备的当前屏幕而非本机桌面。RDP 通过 SSH 在远端桌面会话取图；RK 通过 USB ADB 临时转发读取设备现有 Weston VNC 服务提供的远端画面，不要求先打开应用内预览，也不会主动断开或改为截取本机桌面。RK 截图依赖设备已运行的 VNC 服务及 ADB 授权。
- 成功后在弹窗中预览本机已保存的 PNG，并可「打开图片」或「打开截图目录」。文件位于应用数据目录的 `screenshots` 子目录（Windows 默认 `%LOCALAPPDATA%\RemoteHelper\screenshots`，Linux 默认 `~/.local/share/remote-helper/screenshots`）。预览不可用时可打开原图查看。
- **重启**：点击「重启」仅打开确认弹窗；取消、Esc 或点击遮罩都不发送请求。只有明确点击「确认重启」才向当前设备发出一次重启请求，等待时不能重复操作或关闭弹窗，失败后可重试。RDP 走 SSH 管理通道，RK 走 ADB，均不修改已保存的连接记录或凭据。
- 重启请求成功仅代表设备管理通道已接收；设备可能暂时离线，工具不会自动重连、重试或判断何时恢复。截图和重启的结果依赖远端权限、桌面会话或 ADB 授权状态，失败会在界面提示原因，不会向其他设备发送。

## 只读设备信息

- 在任意连接卡片上点击信息按钮即可读取一次设备快照：型号/板卡、操作系统与内核、架构、CPU、内存、存储、主机名、运行时间与网络地址等。结果只在弹窗内展示并带采集时间，不写入连接记录，也不会在后台定时刷新。
- 标准 RDP 连接优先使用已保存的用户名和密码经 SSH 22 读取，主机密钥沿用首次信任后固定比对的规则；指纹变化会拒绝本次查询。SSH 不可用或该连接未保存密码时，只会尝试同一地址的 ADB（通常是 `地址:5555`），不会枚举或切换到其他 ADB 设备。RK 远程桌面卡片按其保存的 ADB 序列号读取。
- 查询是只读的系统命令快照：不安装软件、不重启、不修改远程设置、不写入设备配置；读取失败只影响本次弹窗，并给出可读原因。

## RDP 连接前自动解锁锁屏

- 适用范围：Windows 与 Linux 客户端的标准 RDP 连接，已保存用户名和密码，且目标为 Ubuntu GNOME **X11** 会话的锁屏界面。常见场景是设备空闲自动锁屏导致 GNOME Remote Desktop 拒绝建立会话（`Session creation inhibited`）；此时工具会先经 SSH 在本机锁屏界面输入密码解锁，再照常启动 `mstsc.exe` 或 FreeRDP。
- 解锁是尽力而为的兼容步骤：SSH 22 不可达、未保存密码、端口不是标准 RDP、Wayland 会话、锁屏界面不受支持或解锁失败时安静跳过，仍继续启动原生 RDP 客户端，由其显示自己的证书与登录提示。工具不会为解锁修改 GDM、Xorg、显示布局或自动锁定设置，也不会重试其他凭据。
- 部分 NVIDIA 镜像的 `~/.xsessionrc` 含有会被 `xrdp` 以 `sh` 读取的 Bash 数组语法。解锁前若原文件**仅**包含已知的 NVIDIA 应用列表块，会在同目录留有权限 `0600` 的原始备份，把该块改为 POSIX `sh` 与 Bash 均可解析的等价写法，通过 `/bin/sh -n` 且确认文件未被并发修改后才替换；已兼容的文件不重复修改，未知的自定义内容不处理。此兼容步骤只针对已知块，不代表任意登录脚本都受支持。
- 密码仅由后台经 SSH 标准输入交给远端解锁脚本，不出现在命令行、界面或日志中；日志只记录结果标识（例如 `UNLOCKED`、`ALREADY_UNLOCKED` 或跳过原因）。远端需要 `python3`、`loginctl`、`gdbus` 与 X11 库（`libX11.so.6`、`libXtst.so.6`），解锁脚本按常见的美式键盘布局向本机 X11 锁屏界面输入密码；脚本兼容性有边界，非 GNOME X11 环境不会强制解锁。
- 解锁成功后再由原生 RDP 客户端建立会话；若账户启用了与登录密码不同的密钥环密码、屏幕被其他锁定机制保护，或设备尚未就绪，远程桌面仍可能提示输入密码或失败，请按设备实际策略处理。

## SSH 终端与文件互传

- 适用对象：**仅标准 RDP 连接**，且需要先保存用户名和密码；卡片上的「SSH」按钮才会出现并可用。RK 远程桌面（ADB/VNC）没有 SSH 入口，本工具也不会为其启动 SSH/SFTP 服务。SSH 使用独立的 22 端口会话，与当前是否打开 RDP、VNC 预览无关。
- 在已保存用户名和密码的标准连接卡片点击「SSH」。工作台是独立的原生窗口：左侧为交互式 SSH 终端，右侧为 SFTP 文件区；可拖动中间分隔条调整宽度，终端支持清屏和随窗口调整行列。关闭工作台只结束本次 SSH 会话，不会修改连接记录或远程桌面状态。
- 文件区可刷新、输入路径跳转、返回上级或主目录。文件工具栏左侧是「上传」、最右是「新建文件夹」，新建目录直接作用于当前路径，不依赖列表选中项，不放在右键菜单。在具体文件或文件夹上右键可下载、重命名、压缩、解压或删除，空白处不弹菜单。双击文件夹进入，双击文件下载；也可用键盘菜单键 / Shift+F10 打开右键菜单，方向键选择，Esc 关闭。菜单与双击只作用于所点的条目，工具栏和菜单会在未连接、未加载或正在传输时禁用不安全的操作。
- 下载支持单个文件或整个文件夹（保留目录结构并在你选择的本机位置创建）。压缩支持 ZIP、TAR 与 TAR.GZ，可选择归档名称，不会静默覆盖同名归档；解压仅接受 `.zip`、`.tar`、`.tgz`、`.tar.gz` 文件，并在目标目录下新建不重名的子文件夹后展开。归档不加密、不保留特殊文件；对链接、绝对路径、`..` 路径穿越、重复名称、异常膨胀与超大内容有安全限制，无法安全展开时报告原因并清理未完成的临时内容。压缩与解压均由本机应用处理，不在远端额外安装工具。
- 删除非空目录需要确认；上传不覆盖远端同名文件。原先的单个文件上传、下载仍先写随机命名的临时文件，完整关闭后才发布为正式文件（下载成功时以完整内容替换目标）；文件夹与归档也使用独立暂存位置，失败或取消不会把半成品显示为成功。进度卡显示当前阶段并可取消，完成或失败后刷新状态。
- SSH 工作台复用本机已保存的凭据，但密码只由后台用于建立会话，不返回前端或出现在终端命令行。首次连接时记录并信任设备主机指纹，之后固定比对，指纹变化时拒绝连接；需要重装或更换主机密钥时，应按设备安全要求清理对应的本机 SSH 指纹记录。
- Windows 使用 .NET 原生 SSH/SFTP 组件；Linux 需要系统提供 `python3-paramiko`（部分发行版把该库拆成单独软件包）。终端使用进程内消息桥接，不需要启用系统的 Telnet/SSH 服务，也不会把远端文件同步到本机应用目录，除非你主动下载。
- SSH 文件操作以登录账号的权限为准；下载内容保存在你选择的本机位置。请只在已授权设备上使用，并在传输或删除前核对当前主机、路径与文件名。

![Remote Helper SSH 工作台：左侧交互式终端，右侧 SFTP 文件互传](docs/ssh-workspace-real.png)

> 截图为真实生产 SSH 工作台前端，在无头 Edge 中由隔离演示宿主数据驱动；示例地址 `192.0.2.47` 与文件名均为文档演示，不含真实凭据。

## Ubuntu 远程桌面自动准备

此功能默认关闭，仅用于明确勾选「自动准备远程桌面」且已保存设备用户名与密码的连接。先只读体检，只执行计划选择的动作。

| 目标 | 支持与行为 |
| --- | --- |
| 常规 Ubuntu GNOME | Ubuntu 22.04/24.04，活跃登录的 GNOME 会话与 SSH 密码入口；按需安装 `gnome-remote-desktop`、配置 RDP/TLS/凭据并启用服务。Jetson AGX Thor 走此常规路径，不触发无屏改造。 |
| Jetson Orin NX / Nano 无屏基线 | 仅限受管或已识别的原厂 Ubuntu 22.04、GNOME Remote Desktop 42、Xorg/GDM 自动登录环境；无物理连接时配置并备份虚拟显示，检测到实体显示器接入且当前仍是本程序写入的受管配置时，恢复原厂 Xorg 与显示布局。两种情况都会重启图形会话并确认真实桌面输出，按需安装开机密钥环解锁组件。受保护、未知或自定义基线停止，不擅自覆盖。 |
| 就绪与启动 | 能力已就绪时不重复修改；确认本机 RDP 端口可达才启动客户端。远程可达不代表凭据或桌面会话正确。 |

> **安全提示**：自动准备会修改目标软件、远程登录配置或图形会话，Orin NX / Nano 无屏分支还会保存仅 root 可读的登录密钥环密码副本。它可能部分完成后失败，没有自动卸载或跨阶段事务回滚。仅在已授权且可恢复的设备上使用，先阅读 [配置边界与恢复说明](docs/verification.md#自动准备的边界与恢复)。

Windows 客户端在自动准备成功后先释放记录锁，再执行本机凭据写入和原生客户端启动，因此界面可继续查询准备进度。首次连接仍由 Windows 决定是否显示自签名 RDP 证书确认；本工具不自动信任证书或关闭 TLS 校验，Linux FreeRDP 继续使用 `/cert:tofu`。

完整历史验证环境、覆盖范围与尚未验证的边界见 [验证与已知限制](docs/verification.md)。

## 数据与安全

- Windows 默认数据目录 `%LOCALAPPDATA%\RemoteHelper`，Linux 为 `~/.local/share/remote-helper`；测试可用 `REMOTE_HELPER_DATA_DIR` 或 `--data-dir <目录>` 隔离。
- Windows 密码使用当前用户 DPAPI 密文写入本机，Linux 使用系统密钥环保护的主密钥或权限 `0600` 私有密钥加 AES-GCM；接口不返回明文。能使用同一桌面用户的其他进程仍可能调用解密，请按本机私密数据保护。
- Windows 保存并连接会写入/覆盖该目标的 `TERMSRV/...`；端点、密码变化或删除会清理对应凭据。RDP 证书提示由原生客户端处理；Linux FreeRDP 使用 `/cert:tofu`，交互不同。
- 工作台主界面与 API 在 Windows 使用进程内虚拟 HTTPS 桥接，不监听本机端口；RK Windows 预览通过 WebView2 消息到进程内 VNC 桥接，仅随包 `adb.exe` 监听 ADB 服务/转发端口。Linux RK 预览会临时启用仅回环的带令牌 WebSocket；Linux 主工作台不监听端口。
- RK 设备 VNC 可能无认证或未加密，应仅在可信的本机 USB 调试环境使用。工具不自动安装 USB 驱动，不自动修改板端 Weston。
- SSH 会话使用连接中保存的凭据，无需也不应在终端里再次输入密码；不同主机的主机指纹分别保存在本机测试/应用数据目录，不随连接记录导出。文件传输与终端输出可能包含敏感内容，请保护本机屏幕与录屏。
- 远端截图的原图保存在本机截图目录，不写入连接记录；请按屏幕内容的敏感程度保护本机数据目录。重启与截图只对所选设备生效，仍需目标设备已有的 SSH 或 ADB 授权。
- 自动准备的业务密码不进入命令行或日志，但会经 SSH 认证与远端受控配置使用。健康检查、更新查询分别只访问固定地址；应用不加载远程前端资源。

## 开发与验证

需要 .NET 10 SDK；Node 24 仅测试/打包脚本使用，浏览器界面回归使用本机 Edge/Chrome。

```powershell
npm run test:all                              # 共享核心、正式 UI、原型 UI、Windows 原生后台
npm run release:manifest                      # 重新生成截图清单（仅在确认截图已更新后）
npm run release:check                         # 发布前检查版本、说明、截图与仓库描述是否一致
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1 -Task Publish
cd linux; python3 -m unittest discover -s tests -v; python3 tools/build_release.py
```

`npm run test:shots` 用生产前端重新生成文档截图：`tests/app-ui-smoke.mjs` 产出主工作台各状态，`tests/ssh-workspace-shot.mjs` 产出 SSH 工作台。截图使用隔离演示数据，不代表真实连接。

本版本自动化：Windows 原生后台默认 **93** 项（设置显式真机开关后另含真实设备用例）、正式前端 **50** 项、共享核心 **8** 项、SSH 工作台真实截图脚本、三套早期原型、Linux 后端 **145** 项（其中可选真机会话用例默认跳过）；真实设备与界面人工验证单独记录在 [验证文档](docs/verification.md)。仅查看 EXE 成品并无需构建时不用安装上述开发依赖。

推送到 `main` 会触发 [构建流程](.github/workflows/build.yml)：Linux 与 Windows 测试、发布前产物一致性检查、Linux 便携归档、Windows 单文件 EXE；全部通过后按两端一致版本号创建或更新 Release。Release 正文来自经过检查的 [发布说明](docs/release-notes.md)，不再内联在流水线中。每次发布必须同步 README、GitHub 仓库描述、Release 说明、截图与截图清单；规则见 [AGENTS.md](AGENTS.md)，检查器为 `scripts/release-gate.mjs`。请以通过测试的正式 Release 产物为准。

目录概览：`app/ui` 正式前端、`app/vnc` 预览与 `app/ssh` SSH 工作台；`src/RemoteHelper` Windows 原生宿主、后端、更新检查与自动准备；`linux` 原生 Linux 客户端；`shared` 共用规则；`tests` 回归；`docs` 截图与验证记录；`ui` 是早期设计原型，不参与正式连接。

## License

MIT
