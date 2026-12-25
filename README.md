# Remote Helper · 远程桌面工作台

[![Windows build](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/ayukyo/remote-helper?display_name=tag&sort=semver)](https://github.com/ayukyo/remote-helper/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Windows 10 / 11 x64 · Linux x64](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64%20%C2%B7%20Linux%20x64-0078D4)

> 记一次，以后一点就走。把常用主机记在本机，搜索或粘贴地址，一键连接远程桌面，也可通过 USB ADB 连接 RK 设备并在应用内预览。默认简体中文，可即时切换 English。Windows 版使用 `mstsc.exe`，Linux 版使用原生 GTK 界面与 FreeRDP；Ubuntu GNOME 设备还可以按需自动准备远程桌面。

[**下载最新正式版 `RemoteHelper.exe`**](https://github.com/ayukyo/remote-helper/releases/latest) · [全部版本](https://github.com/ayukyo/remote-helper/releases) · [反馈问题](https://github.com/ayukyo/remote-helper/issues)

![Remote Helper 工作台界面](docs/workspace-real.png)

> 截图为隔离演示数据下的界面预览，不代表真实网络连接。示例地址使用文档保留网段，不含真实设备或密码。

切换到 English 后，同一工作台、设备记录与语言偏好：[English interface](docs/workspace-en.png)。

## 立即使用（Windows 10 / 11 x64）

当前构建版本 **1.9.1** 是 **WinForms + WebView2 原生桌面应用**。界面、示例、noVNC 资源与 Windows ADB 工具已嵌入程序集，交付物只有一个自包含的 `RemoteHelper.exe`（内含 .NET 运行时）；自带 `mstsc.exe` 的 Windows 会沿用它。无需安装、无需 Node、无需自备 .NET，也不需要保留 `ui`、`seed.json` 或其他旁文件。

1. 打开 [GitHub Releases](https://github.com/ayukyo/remote-helper/releases/latest)，在最新正式版的 **Assets** 下载 `RemoteHelper.exe`。它是免安装单文件，不需要再解压；从源码构建时 EXE 生成在 `dist\RemoteHelper.exe`。
2. 把单独的 **`RemoteHelper.exe`** 放到任意本地文件夹并双击。首次启动从程序内置种子载入示例 `demo@192.0.2.47:3389`（「示例工作站」，无密码）；之后只从本机数据目录读取你保存的连接，升级替换 EXE 不会清空记录；
3. 点击卡片上的「连接」，工具将启动系统远程桌面客户端。未保存密码时，在 **Windows 安全提示**里输入密码；
4. 想免去每次输入：点卡片铅笔 → 填写「密码」→「仅保存」。修改已有连接时，只有明确点击「保存并连接」才会在保存后发起连接。密码只以 DPAPI 密文保存在本机。
5. 需要连接 Ubuntu 桌面时，编辑该连接，勾选「自动准备远程桌面」。首次连接可能安装软件包并配置 TLS；Jetson Orin NX 无屏基线还可能需要配置虚拟显示并重启图形会话，所需时间取决于设备网络。
6. 连接 RK 板卡时，点「新增连接」→选择 **「RK 远程桌面」**（副标题「USB ADB · 内置 VNC」）→填写板卡的 **ADB 序列号**（例如 `adb devices` 中显示的序列号；别名和 VNC 端口可选）→「保存并连接」。工具使用自带的 Windows ADB 校验设备并动态转发，内置 VNC 窗口直接显示 RK 端 Weston 的画面，并支持鼠标与键盘直接操作；默认 VNC 端口 `5900`。Windows 版连接全程通过应用内桥接完成，不开启本机监听端口，普通用户无需管理员权限或防火墙放行。RK 端需已启用 USB 调试并授权当前电脑，并运行了启用 VNC 后端的 Weston（常见为无认证的 5900 端口）；远程分辨率由 RK 端 Weston 配置决定，本工具不修改设备桌面设置。关闭远程桌面窗口会释放本次 ADB 转发；拔线或断连时在 RK 上重新执行 `adb devices` 并确认授权即可重试。
7. 如果不知道设备的 IP 或 ADB 序列号，可点工作台的 **「探索 USB 设备」**。工具会只读扫描 USB ADB 与已配置的 USB 网络接口，列出识别到的 RK3576、其他 Rockchip、NVIDIA Jetson USB 网络设备（包括 AGX Thor）或不支持的设备；RK3576 提供 ADB 序列号，可用的 USB 网络设备提供地址。已有卡片会标记并可直接定位，不会重复创建；「预填创建」只打开已填好地址、类型和可选别名的表单，仍需检查并点击保存或连接，不会猜测或填入用户名、密码。等待 USB 调试授权、接口尚无地址或远程桌面端口暂未响应时会给出对应提示，不阻止先保存。探索不建立远程会话、不修改设备，也不更改已有卡片或自动连接。

也可以在源码目录双击 **`RemoteHelper.cmd`**：如果已经发布过 `dist\win-x64\RemoteHelper.exe` 就直接启动；否则会检查 .NET 10 SDK，自动执行发布脚本再启动。只下载 Releases 里的 EXE 时不需要这一步。

**退出**：直接关闭窗口，或点击界面里的「退出应用」并再次点击确认。程序是单实例的；重复双击入口不会创建第二个后台服务。

### Linux 原生客户端

仓库同时包含适用于 Ubuntu 22.04 / 24.04 x86_64 的 GTK 3 + WebKit2GTK 原生客户端，使用系统 FreeRDP，界面和核心交互与 Windows 版共用。Windows 与 Linux 版都默认**不**自动配置设备；明确勾选后，Linux 版也能准备常规 Ubuntu GNOME 会话（含 Jetson AGX Thor），或固定基线内的 Jetson Orin NX / GNOME 42 / Xorg 无屏设备（虚拟显示与开机登录密钥环恢复）。Linux 端提供源码与便携归档，随同一正式版 Release 发布；从 [GitHub Releases](https://github.com/ayukyo/remote-helper/releases/latest) 的 Assets 下载 `RemoteHelper-linux-x64.tar.gz`，或在 Linux 中自行构建：

```bash
cd linux
python3 -m unittest discover -s tests -v
python3 tools/build_release.py     # linux/dist/RemoteHelper-linux-x64.tar.gz
tar -xzf dist/RemoteHelper-linux-x64.tar.gz && cd RemoteHelper-linux
./remote-helper                    # 直接运行；或 ./install.sh 安装到 ~/.local
```

依赖、安装、数据保护、无密码连接和自动准备边界见 [Linux 原生客户端说明](linux/README.md)。

### 版本更新说明

- **1.9.1**：适配 **Jetson AGX Thor T5000** 的常规远程桌面连接与自动准备（实机核验环境为 Ubuntu 24.04 / GNOME Remote Desktop 46 / Xorg）。Windows 与 Linux 通过设备树型号单独识别 Thor，沿用常规 Ubuntu GNOME 的检测、已就绪判断与配置路径；不再把 Thor 误当成 Jetson Orin NX，避免仅因版本号不同而进入 Orin NX / GNOME 42 的无屏分支并误报 GDM 基线不符。Thor 不会触发 GDM 自动登录、Xorg、`monitors.xml` 或登录密钥环改造；3389 已就绪时继续只读报告并直接连接。编辑已有连接时明确区分「仅保存」与「保存并连接」：仅保存只更新记录，不发起远程连接；需要立即连接时选择「保存并连接」。侧栏（紧凑窗口的顶栏）只保留语言切换，不再显示「Windows · mstsc」等运行平台标识；地址输入框示例改为更直观的 `用户名@192.0.2.47 或 用户名:密码@192.0.2.47`（英文界面为 `username@192.0.2.47 or username:password@192.0.2.47`）。保留 1.9.0 的 USB 设备探索与 1.8.4 的窗口、英文界面及 Linux 客户端改进。
- **1.9.0**：工作台新增「探索 USB 设备」，只读扫描 RK3576（ADB 序列号）与受支持的 NVIDIA USB 网络设备（RDP 地址），列出可创建、可先保存、已有卡片与不可用设备；支持定位已有卡片、预填创建表单、失败原因保留、重试、中英文界面与窄窗口。保留 1.8.4 的紧凑窗口、英文界面修正与 Linux FreeRDP 进程回收。
- **1.8.4**：改进紧凑窗口与英文界面：缩短表单辅助提示，连接类型和保存凭据标牌可自然换行，密码显示按钮固定在输入框内；英文冷启动时默认用户名取 Linux 当前用户，隐私说明中英文句间保留正确空格。每次新建或编辑表单都会重置上次展开的说明与滚动位置。Linux 端关闭 FreeRDP 窗口后在后台及时回收进程，不再等到下一次连接；关闭工作台仍不会强制断开已经打开的远程桌面，之后关闭该桌面也由系统正常回收。
- **1.8.3**：右侧 RK 连接类型同步改为「RK 远程桌面」，副标题保持「USB ADB · 内置 VNC」。内置 VNC 窗口标题、设备卡片标牌、连接成功通知与表单说明统一使用「远程桌面」称呼，并明确支持鼠标与键盘直接操作；中英文文案与回归测试同步更新。
- **1.8.2**：修正侧栏底部语言切换与平台选择器的排版：桌面布局下两者占满同一内容宽度、等高且左右边缘对齐，中英文按钮等宽，选中态更清晰；紧凑顶栏（≤840px）两个选择器保持等高水平居中。RDP 连接类型按协议改称「标准远程桌面」（副标题「RDP · 默认 3389」），避免暗示目标设备运行 Windows；连接成功通知同步改为「已启动远程桌面连接」。
- **1.8.1**：Windows 版 RK 设备（USB ADB）预览改为 WebView2 进程内桥接：预览页由进程内虚拟 HTTPS 源应答，画面与键鼠输入经 WebMessage ↔ VNC 桥接走本次 `adb forward`，应用不再开启本机 127.0.0.1 回环监听端口，普通用户无需管理员权限或防火墙放行；关闭预览仍自动释放转发。Linux 版保留带令牌保护的仅回环 WebSocket 桥接，中英文失败提示同步更新。
- **1.8.0**：新增「RK 设备（USB ADB）」连接类型：保存 ADB 序列号，一键校验并转发到 RK 端 VNC，在应用内打开预览窗口。Windows EXE 随包内置 Windows ADB 与 noVNC 资源，Linux 便携归档随包携带 Linux ADB；不需要系统预装 VNC Viewer。界面根据连接类型隐藏 RDP 专用的用户名、密码与自动准备选项，编辑时锁定连接类型，连接失败给出可操作原因。Windows 与 Linux 原生后端均支持，共用界面与中英文文案同步更新。
- **1.7.0**：新增「关于」对话框，显示版本号、项目主页与许可证；项目主页由本机默认浏览器打开，后台只接受固定的项目地址。精简界面文案，去掉冗余的引导语。
- **1.6.0**：Windows 与 Linux 共用界面新增英文，默认简体中文，可随时在左下角切换 English；语言偏好保存在本机并在下次启动时恢复，切换不丢失搜索、筛选、选中设备或正在编辑的表单。界面进一步精简：启动命令与自动准备说明默认收起，卡片突出设备名称、分组与连接状态。启用自定义蓝底指针应用图标：Windows EXE 与窗口、原生启动画面、浏览器标签与 Linux 桌面菜单保持一致。
- **1.5.0**：Linux 原生客户端补齐 Jetson Orin NX / GNOME 42 / Xorg 无屏自动准备，复用 Windows 版的受管脚本、备份与失败提示。原生 Linux 后端已在真机从原厂无屏基线完成端到端验证，并以 Linux FreeRDP 认证成功。
- **1.4.0**：兼容特定 Jetson Orin NX 无屏原厂基线（Ubuntu 22.04 / GNOME Remote Desktop 42 / Xorg）。在原有 RDP 配置之外，按需配置虚拟显示与仅 root 可读的开机登录密钥环恢复，增加原厂/受管文件校验、受限备份、失败分类和说明；常规 Ubuntu GNOME 路径保持原有行为。
- **1.3.0**：正式交付改为单个自包含 `RemoteHelper.exe`；界面脚本与首次示例直接内嵌到程序，不依赖 `ui` 文件夹、`seed.json` 或 ZIP；保留本机记录，并能直接替换旧 EXE。
- **1.2.x**：新增默认关闭的 Ubuntu GNOME 远程桌面自动准备、阶段进度与可操作失败提示；修复 SSH 登录横幅与分块输出导致的准备等待超时，并通过实际设备的连接回归。
- **1.1.1**：修复本机连接加载问题，并把初始窗口外框调整为主显示屏的 2/3。

### 运行条件

- Windows 10 / 11 **x64**；系统需有 **Microsoft Edge WebView2 Evergreen Runtime**（Windows 11 通常已自带，旧版 Win10 可能需要安装），缺失时程序会提示并写日志；
- `mstsc.exe`（远程桌面连接）与当前用户的 Windows 凭据管理器；
- RK USB ADB 预览需要 Windows 10/11 可正常加载随包的 ADB 驱动（即同一套 `adb.exe`、`AdbWinApi.dll`、`AdbWinUsbApi.dll`），RK 设备已授权当前电脑；首次连接可能需在设备端确认 USB 调试授权；
- 主工作台界面与 Windows RK 预览页面均来自程序内置资源，不访问外网、CDN 或远程字体；Windows 版 RK 预览不依赖本机回环网络，也不开启本机监听端口。

## 它能做什么

- **保存常用主机**：别名、主机/IP、端口、用户名、可选密码、分组、置顶；
- **一键连接**：以系统 `mstsc /v:主机[:端口]` 启动远程桌面客户端，不在应用内渲染远程画面；
- **探索 USB 设备**：在工作台点击「探索 USB 设备」，即可扫描支持的内置 VNC RK3576 设备（取得 ADB 序列号）和已配置的 NVIDIA Jetson USB 网络设备（含 AGX Thor，取得标准远程桌面地址与端口）。已有连接会直接关联，未授权、离线、无权限、暂无 IP 或远程桌面端口未响应的设备分别提示；ADB 与 USB 网络扫描相互独立，其中一项失败仍会显示另一项结果，并可重新扫描。预填表单不会自动保存或连接；
- **RK 远程桌面（USB ADB · 内置 VNC）**：连接类型选择「RK 远程桌面」，保存序列号与 VNC 端口（默认 5900）。连接时通过随包 ADB 执行设备状态校验、`adb forward` 动态端口转发，并在内置 VNC 窗口显示 RK 桌面、传递鼠标与键盘输入。Windows 版由进程内虚拟 HTTPS 源应答远程桌面页面，经 WebView2 WebMessage 与进程内 VNC 桥接访问本次 ADB 转发，应用自身不监听本机端口，不需要管理员权限或防火墙放行；Linux 版仍使用带一次性会话令牌与 Origin 校验的仅回环 WebSocket 桥接。断开远程桌面即移除转发；
- **密码保护**：密码用 Windows DPAPI（当前用户范围）加密后写入本机 `records.json`；界面和 API 只返回 `hasPassword`；
- **系统凭据集成**：连接时把凭据部署到当前用户的 Windows 凭据管理器 `TERMSRV/...`，不把密码放到 `mstsc` 命令行；仅启动成功后计数；首次启动失败清理本次新写入的凭据，已部署记录启动失败不会误删已有凭据；
- **新增 / 编辑 / 删除与撤销**：新增和编辑都提供「仅保存」与「保存并连接」，只有点击「保存并连接」才会在保存后发起连接。编辑留空密码表示保留，也可以勾选清除；更新主机、端口或密码会清理旧目标已部署凭据，删除可立即撤销但撤销后需重新部署凭据；
- **搜索、筛选、置顶、复制地址、快捷粘贴**：在搜索框粘贴 `用户名:密码@主机:端口` 或 `用户名@主机`，已有记录直接连接，新地址先保存再连接；
- **本地优先**：记录不写入浏览器存储、不上传云端；早期三套纯前端原型仍保留作设计参考，但不会连接远程桌面。
- **中英双语界面**：Windows 与 Linux 共用同一套界面脚本，默认简体中文，可在左下角切换 English，选择会在下次启动时保留。切换不会丢失当前搜索、选中设备或正在编辑的表单；设备别名、用户名和地址等输入内容保持原样，不写入记录的语言偏好只存在本机浏览器存储中。
- **合适的初始窗口**：启动时把窗口外框设为主显示屏分辨率的 **2/3** 并居中，在小屏幕上也不会被更大的最小尺寸撑破；标题栏、边框均计入外框，仍可手动调整窗口大小。
- **可选的远程桌面自动准备**：按连接保存的 Ubuntu 账号和密码经 SSH 检查并按需启用 GNOME 远程桌面；Jetson AGX Thor 走常规 Ubuntu GNOME 路径，Jetson Orin NX 特定无屏基线才额外准备虚拟显示与开机密钥环解锁。只有远程桌面确认就绪后才启动 `mstsc`；
- **可读的失败信息**：准备过程显示当前阶段；失败弹窗保留具体原因与处理建议，不把原始命令输出或密码带到界面、任务结果和日志。
- **原生启动画面**：WebView2 冷启动时先显示与工作台一致的品牌启动画面，使用与 EXE 图标相同的蓝底指针图形，页面取得本机连接并完成渲染标记后即切换，避免深色空窗口或短暂白屏。揭示前不再调用隐藏窗口的首帧预览截图，因为实测该调用会被合成器节流并阻塞两分钟以上。

## 自动准备 Ubuntu 远程桌面

在新增或编辑连接时勾选 **自动准备远程桌面**。该选项只适用于当前支持的 Ubuntu GNOME 桌面，使用连接记录中的设备用户名和密码，不会改用 Windows 登录账号，也不会在设备上另外创建用户。

| 项目 | 要求与行为 |
| --- | --- |
| 目标系统 | Ubuntu **22.04 / 24.04**，并且该账号已登录、仍处于活动的 GNOME 桌面会话。Jetson AGX Thor（已核验 Ubuntu 24.04 / GNOME Remote Desktop 46 / Xorg）作为常规 GNOME 目标支持；无屏适配仅额外支持下列 Jetson Orin NX 基线，不推广到其他 ARM 板或桌面版本 |
| 设备入口 | SSH **22** 端口允许该账号以密码登录；使用 sudo 时所需密码与连接保存的密码相同 |
| 远程桌面 | 固定使用 RDP **3389**；保存或编辑时要求已填写设备用户名和密码，密码不含换行符或空字符 |
| 连接前检查 | 先只探测目标 TCP 3389。若已有服务接受连接，就跳过 SSH 和系统修改，直接启动本机远程桌面客户端 |
| 未监听时 | 通过密码 SSH 登录；系统缺少 `gnome-remote-desktop` 时用 apt 安装；复用有效的 RDP 证书和私钥，否则生成自签名证书；开启 RDP、关闭仅查看模式，用该 Ubuntu 账号和已保存密码设置 GNOME RDP 凭据，再重启用户级远程桌面服务 |
| Jetson Orin NX 无屏基线 | 仅当设备树型号包含 **Jetson Orin NX**、系统为 Ubuntu 22.04、安装的 GNOME Remote Desktop 为主版本 **42**、该 Ubuntu 账号已设置 GDM 自动登录（`AutomaticLoginEnable=true`、`AutomaticLogin=该用户`、`WaylandEnable=false`）且 Xorg 正在运行时启用适配。Xorg 配置只匹配固定哈希的原厂基线或本程序受管版本；`xrandr` 读不到状态时停止，不先改配置 |
| Jetson AGX Thor | 设备树型号含 **Jetson Thor** 时单独识别为常规 Ubuntu GNOME 目标，不进入 Orin NX / GNOME 42 无屏分支。3389 已监听时只读报告「Jetson AGX Thor 的远程桌面已就绪，无需修改设备」；未监听时按通用流程安装/启用 GNOME 远程桌面、配置 RDP 与 TLS，不修改 GDM、Xorg、`monitors.xml` 或登录密钥环。若设备环境不满足常规路径要求，仍按对应的通用错误停止，不会尝试无屏改造 |
| 虚拟显示与密钥环 | 有可用显示输出但密钥环锁定或恢复组件缺失时，只安装并运行密钥环恢复组件。没有显示输出且 Xorg/`monitors.xml` 属于已知基线或本程序受管版本时，配置 1920×1080 虚拟显示、备份原厂配置、重启 `gdm3` 并等待 Xorg 和 GNOME 返回。恢复组件读取仅 root 可读的密钥环凭据副本，在 GDM 自动登录后解锁现有 Login Keyring，再按需重载已运行的 GNOME RDP 用户服务 |
| 何时启动客户端 | 服务重启后短时轮询 3389，确认接受连接后才写入本机 `TERMSRV` 凭据并启动 `mstsc`；启动成功才增加连接次数 |
| 指纹与重试 | 每次连接独立记录设备 SSH 指纹。指纹变化会停止准备，不会自动接受；确认重装后可删除该连接并重新添加。准备失败保留原记录和设置，不启动也不计数；待设备、网络或软件源恢复后可重试。 |

常规自动准备会修改目标设备的 GNOME 远程桌面配置，包括启用 RDP、TLS 配置、仅查看模式和 RDP 登录凭据；Jetson AGX Thor 只走这一常规路径，不修改 GDM、Xorg、显示布局或登录密钥环。仅 Jetson Orin NX 无屏分支还会修改 `/etc/X11/xorg.conf` 与桌面用户的 `~/.config/monitors.xml`（仅在没有显示输出且原来不存在该文件时），安装开机解锁组件并**重启 `gdm3`**，会中断当前图形会话；它不改变已有 GDM 自动登录设置。如果设备已经监听 3389，工具会在 SSH 检查前直接启动客户端，不会检查该监听者到底是哪一种服务，也不会验证凭据能否登录；后续仍由 `mstsc` 显示证书提示和登录结果。

密码不写入上传脚本、远端命令行或本机日志：SSH 密码由 SSH.NET 的认证通道发送；常规路径中供 sudo、GNOME 凭据使用的密码只经关闭回显的终端输入，临时脚本权限为仅当前用户可读写并在结束时尽力清理。**Jetson 无屏分支会把同一登录密码作为登录密钥环密码写入设备 `/etc/gnome-rdp/keyring-password`，权限为 `root:root 0600`，目录为 `0700`**，供 systemd 在开机后通过临时凭据目录交给解锁 helper。保存的密码必须与设备该账号的登录密钥环密码一致；这依赖设备密码的强度与 root 权限边界，请先确认符合你的安全要求再使用。设备端的 sudo、SSH、桌面会话、密钥环及系统日志仍受设备自身安全策略控制。自动准备可能只完成部分配置后失败，并非事务式回滚；密钥环首次安装失败会撤销本次新装组件，但已写入的显示配置不会自动还原。

无屏修改前的备份仅在 root 可读的 `/var/backups/remote-helper/headless-gnome42/`：原厂 Xorg 为 `xorg.conf.orig`，原先不存在的 `monitors.xml` 以 `monitors.xml.absent` 记录。程序没有自动卸载按钮；需要恢复时先停用并移除 `/etc/systemd/system/gnome-rdp-keyring-unlock.service` 与 `/usr/local/libexec/gnome-rdp-keyring-unlock`，确认不再需要开机解锁后移除 `/etc/gnome-rdp/keyring-password`，再按备份还原 Xorg/显示布局并重启图形会话。请先阅读设备文档并确保仍能访问设备。

## 地址写法与示例

| 写法 | 示例 |
| --- | --- |
| 主机（默认端口 3389） | `192.0.2.47` |
| 用户名@主机 | `demo@192.0.2.47` |
| 用户名:密码@主机 | `demo:你的密码@192.0.2.47` |
| 带端口 | `demo@192.0.2.47:3390` |
| 域名账号 | `DOMAIN\user@host` |
| IPv6 | `demo@[fe80::1]:3389` |
| 前缀 | `rdp://`、`ms-rd://`、`freerdp://` 会被识别为 RDP 地址 |

Windows 版用户名省略时默认为 `Administrator`，Linux 版回退到当前本机用户名；密码均可留空，由平台客户端在登录时询问。正式连接由各平台原生客户端负责：Windows 版是 `mstsc`，Linux 版是 `xfreerdp`（FreeRDP 2/3）；早期纯前端原型中的 `xfreerdp` 命令仍只是演示数据。

## 数据存在哪里

默认数据目录为 `%LOCALAPPDATA%\RemoteHelper`。可用 `RemoteHelper.exe --data-dir <目录>` 或环境变量 `REMOTE_HELPER_DATA_DIR` 指定隔离目录进行测试。

| 内容 | 位置 / 形式 |
| --- | --- |
| 主机记录与密码密文 | `records.json`；密码在 `passwordProtected` 字段中，为 DPAPI（CurrentUser）密文 |
| SSH 主机指纹 | `records.json` 中的 `sshHostKey`（仅自动准备使用；主机地址变化时清除，重新添加连接可重置） |
| 运行日志 | `logs\host.log`；进程极早失败时写 `launcher.log` |
| 第一次启动种子 | 仅当 `records.json` 不存在时读取程序内嵌的 `seed.json`；示例无密码，不要求 EXE 旁边存在种子文件 |
| WebView2 配置与缓存 | `WebView2\`（由系统运行时创建） |
| 随包 ADB 工具 | `tools\adb\37.0.1\`（首次使用 RK 预览时从 EXE 内嵌资源提取，仅当前用户可执行） |
| RK 预览日志 | 与主日志共用 `logs\host.log`；不记录 ADB 输出中的原始设备信息或画面数据 |
| 会话令牌 | 主工作台 API 令牌只在进程内存与初始页面 URL 的 `#` 片段中，页面读入内存后立刻从地址栏移除；Windows RK 预览不再使用本机 WebSocket 令牌 |
| 旧版遗留 | 启动时删除旧的 `runtime.json`，原生版不再生成 |

记录不会上传到云端，前端不把业务数据或令牌写入 `localStorage` / `sessionStorage`；这里只保存界面语言偏好。可以备份 `records.json`，但密文只对原始 Windows 用户可解；损坏的密文会被拒绝，不会导致秘密外泄。

## 架构与安全边界

```text
RemoteHelper.exe (WinForms，内置界面、种子与 .NET 运行时)
├─ 界面：https://remote-helper.local ← WebResourceRequested 进程内应答内嵌的 HTML / JS
├─ 后台 API：https://api.remote-helper.local ← WebResourceRequested 进程内应答
│    └─ Backend：记录校验 / DPAPI / Credential Manager / mstsc 与异步自动准备编排
│         └─ RemoteProvisioning：TCP 探测 / SSH.NET / Ubuntu GNOME RDP 准备与错误分类
├─ AdbVnc：随包 ADB 提取与转发 / VncBridge（单连接进程内桥接：WebView 消息 ↔ adb forward TCP）/ VncViewerForm（虚拟 HTTPS 资源与 WebMessage）
└─ 主工作台 API 与 Windows RK 预览均不监听本地 TCP 端口
```

- **进程内桥接**：主工作台界面和 API 都使用虚拟 HTTPS 源，不依赖本机回环网络，也不把本地文件夹映射给 WebView。界面只应答固定的内嵌资源、默认 HTML 与品牌图标，API 使用独立虚拟源；后台只接受该 API Host 与界面 Origin。RK 远程桌面另开受控的 VNC WebView 窗口，只加载内嵌 noVNC 页面：Windows 版通过虚拟 HTTPS 源（`vnc.remote-helper.local`，仅应答 GET）提供该页面的嵌入资源，页面经 WebView2 WebMessage（随机 bridge id、仅同一窗口、限制单条消息大小）与进程内 VNC 桥接交换数据，桥接按本次会话连接 `adb forward` 分配的本地转发端口（该端口由随包 `adb.exe` 监听，仅供本机出站连接）。应用自身不开启监听端口，不依赖本机回环入站放行，也不需要管理员权限。Linux 版继续使用带随机令牌的 `127.0.0.1` 回环 WebSocket 桥接。所有 WebView 都只放行自身允许的源并拒绝新窗口、权限请求；Windows 远程桌面窗口额外禁用右键菜单。跨源预检、实际请求和错误响应都限定对应视图源。
- **会话令牌**：每次启动用密码学随机数生成，除公开健康检查外的 API 都要求它；不写入磁盘，也不放到日志或 DOM 中。
- **静态数据保护**：DPAPI 保护密码不被直接读取，但同一 Windows 用户下已运行的程序仍可能在运行时调用解密；不能防范已控制该用户会话的恶意软件。请把数据目录和日志当作本机私密数据。
- **凭据管理器影响范围**：保存并连接会写入或覆盖当前用户同目标的 `TERMSRV/...` 凭据；修改端点/密码或删除会清理旧目标凭据。若之前手动保存过同一目标的凭据，请知悉可能被更新或移除。
- **自动准备的信任边界**：首次见到某连接记录的 SSH 指纹即保存并在后续准备时固定比对，不提供带外核验或人工确认。只对明确勾选自动准备的连接运行时准备；远端状态被其他工具修改后可能改变结果。Jetson 无屏适配还会在设备上保留仅 root 可读的登录密钥环密码副本，并安装由 systemd 开机调用的本地 helper；其影响范围高于常规用户级 RDP 配置。
- **RDP 本身**：`mstsc` 负责证书提示、会话加密与登录；工具不会自动接受 RDP 证书，也不在自身内解密或代理远程画面。
- **RK VNC 远程桌面**：ADB 转发目标由保存的设备 VNC 端口决定，默认连接设备 Weston 提供的 VNC 服务；该服务可能未启用认证或 TLS，仅应在受信任的本机 USB 调试环境使用。连接时 noVNC 画面停留在本机应用内，不写入记录或日志；ADB 可执行文件在首次连接时从 EXE 提取到用户数据目录，校验资源摘要后再使用。工具不会自动安装 USB 驱动，也不会自动打开设备端 VNC 或修改 Weston 参数。
- **Linux 原生客户端**：GTK/WebKit2GTK 通过受令牌保护的进程内桥接调用 Python 后端，主工作台不监听本地端口；只有 RK VNC 远程桌面连接期间会临时开启仅绑定回环地址的 WebSocket/VNC 桥接。保存密码使用系统密钥环保护的主密钥或回退的本机私有密钥文件（AES-256-GCM）；后一种模式的隔离强度受当前用户权限边界限制。FreeRDP 使用 `/cert:tofu` 处理远程证书，行为与 Windows `mstsc` 的证书提示不完全相同。详见 [Linux 说明](linux/README.md)。

## 构建、测试与验证范围

开发环境需要 .NET 10 SDK 与 Node 24（仅测试用；GitHub Windows Runner 已装）。浏览器界面测试使用本机 Edge 或 Chrome（可用 `EDGE_PATH` 指向可执行文件）。仓库已包含构建所需的矢量母版、PNG 与 ICO；只有重新生成品牌图标时才需要 Python Pillow 与本机 Edge/Chrome，运行 `scripts/build_icon.py` 即可。

```powershell
# 一次性运行核心解析、正式界面、原型界面、原生后端测试
npm run test:all

# 只发布自包含 win-x64 单文件 EXE，生成 dist\RemoteHelper.exe
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1 -Task Publish

# 或单独运行
node --test tests/remote-core.test.js   # 地址解析/排序等共享内核
npm run test:ui                         # 无头 Edge + DevTools pipe 驱动真实前端（模拟后台契约）
npm run test:ui:prototype               # 三套纯前端原型交互
npm run test:native                     # 原生后台：DPAPI、凭据生命周期、mstsc 编排、逐进程内 API

# Linux 后端测试，以及 Linux/WSL 本地打包（不依赖 .NET）
cd linux && python3 -m unittest discover -s tests -v && python3 tools/build_release.py
```

### 自动构建与 GitHub Release

- 每次推送到 `main`（或在 `main` 手动触发）都会运行 Windows 流水线：全部测试通过后才发布单文件 EXE，随后上传 14 天有效的 Actions 构建产物，并创建或更新 GitHub Release。Pull Request 只跑测试，不发布。
- 流水线先运行 Ubuntu 测试并构建 Linux 便携归档，Windows 作业随后运行原有测试和 Windows 发布；成功后 Release 同时提供 `RemoteHelper.exe` 与 `RemoteHelper-linux-x64.tar.gz`。Linux 作业只运行自动化测试和打包，不启动真实 GTK 窗口或修改远端设备。
- Release 标签取自 `package.json` 与项目文件的共同版本号，当前为 `v1.9.1`，页面直接提供可运行的 `RemoteHelper.exe`。同一版本再次成功构建会更新该 Release 的 EXE 与 Linux 归档；要发布新的版本标签，请同时提升两处版本号，流程会在两处不一致时失败。
- 维护者可查看 [构建记录](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml)；使用者只需从 [Releases](https://github.com/ayukyo/remote-helper/releases/latest) 下载，不需要登录 GitHub。

**已经验证的层次**

- 原生后台 **39 项**（`tests/native/Program.cs` 的 24 项、`tests/native/AdbVncTests.cs` 的 6 项与 `tests/native/UsbDiscoveryTests.cs` 的 9 项）：初始外框为主显示屏的 2/3（含向下取整、小屏下限和非法尺寸）；种子不带密码；内嵌的四个界面资源、默认 HTML 与默认示例可从程序集独立读取，数据目录不落地种子或 `ui` 文件夹；品牌资源可解码为多尺寸 ICO、透明 256px PNG，页面使用新版指针而不是旧白箭头；Host/Origin/令牌鉴权拒绝非法值；记录 CRUD、密码保留/更新/清除、输入校验不破坏旧数据；连接计划、非默认端口、IPv6、无密码；启动失败清理与不计数；已部署凭据保护；更新/删除清理旧凭据、撤销重新部署；损坏密文拒绝；退出标记；自动准备的输入约束、被拒绝的编辑不落盘、异步任务轮询与去重、运行中禁止修改删除、成功后启动计数、指纹固定与变化拒绝、已有监听跳过 SSH、失败保留与重试、桌面启动失败分类与清理；Jetson AGX Thor 检测为常规 GNOME 路径且即使出现 Orin 风格字段也不会触发无屏改造；Jetson 无屏配置与受管哈希核对、root 不在用户目录写文件、密钥环组件校验/回滚/凭据注入方式与检测脚本字段；关于页项目链接固定、需要会话令牌、只接受 POST、打开失败返回可读错误；真实 Windows 凭据临时写入/读回/删除（临时目标，不触碰 `TERMSRV`）；ADB/noVNC 内嵌资源完整性、RK 记录契约与类型不可变、ADB 状态/转发/失败分类与清理、VNC 预览资源白名单与虚拟 HTTPS 源、进程内 VNC 桥接（以内存双工流替代本机监听：双向字节保序并覆盖 512KB 随机载荷、远端正常断开上报 clean、连接被拒绝的可读原因与日志、连接中释放可取消、主动关闭只上报一次 clean 且释放底层流、重复释放幂等、关闭后拒绝发送、正常往返无错误日志）；USB 探索只读发现（ADB 物理 USB 行解析、拒绝 shell 样式的序列号、RK3576 与其他 Rockchip 分类、平台探测回退、未授权/离线/无权限状态；NVIDIA USB 与通用 USB 网卡、网关回退、RDP 端口不可达、普通/虚拟网卡与宿主自身地址过滤、ADB 与网络故障隔离；重复目标合并且不改写记录、创建/编辑/恢复唯一性约束、鉴权失败不启动进程、慢扫描不阻塞记录操作）。自动准备使用测试替身验证本机后台编排；PTY 标记解析器另行覆盖登录横幅、命令回显、分块、非零退出码与非法标记。生成脚本另行用 `bash -n` 与 Python AST 做语法检查，不替代真实设备验证。本机 Windows 验证环境会阻止未放行的程序在本机监听端口接受连接；1.8.0 时曾为 `RemoteHelper.exe`、原生测试程序与 WebView2 临时添加仅限 `127.0.0.1` 的入站允许规则。1.8.1 起 Windows RK 预览不再监听本机端口，原生后台 **39 项在当前环境无需任何防火墙规则即可全部通过**（上述临时规则均已移除）。Windows 预览页面与真实 RK 设备的端到端验证见下方验证边界；Linux 实现仍由 WSL 侧完整回环 WebSocket 测试覆盖。
- 正式前端 **25 项**（`tests/app-ui-smoke.mjs`）：启动令牌与 API 源、卡片/统计、新增解析保存连接、客户端校验、编辑密码逻辑、连接成功/失败、筛选快捷键、快捷粘贴、删除撤销、服务端错误、退出确认、自动准备成功与失败弹窗、关于对话框（版本号、固定项目链接、由后台打开、Tab 焦点循环与 Esc 关闭、英文完整）、RK 设备（USB ADB）创建/默认端口/连接/编辑锁定类型且不保存凭据、紧凑窗口（760×520）下长表单底栏/按钮可用、弹窗不溢出且报错可读、双语卡片底栏与表单不遮挡；默认简体中文、即时切换 English、刷新后保留语言偏好、切换保留搜索与表单草稿、英文启动和失败反馈及 Linux 密码说明可读、Linux 英文冷启动默认用户名、每次打开重置表单的说明与滚动位置、用户输入保留原样；编辑已有 RDP 与 RK 连接时「仅保存」可见且只更新记录、不发起连接，保留/清除密码的保存语义，「保存并连接」在更新成功后只连接一次，双语表单双操作可见、互不遮挡且位于紧凑窗口内；USB 探索按钮与对话框（RK3576、USB Orin、已有卡片、其他 Rockchip 与等待授权、可创建/可先保存/已有/不可用徽标、定位已有卡片不重复、预填不自动保存或连接、未知原因折叠保留、失败重试与空结果、取消旧请求竞态、Tab 焦点循环与 Escape 归还焦点、英文界面、760×520 与 360×640 窄窗入口）。`docs/workspace-real.png` 为模拟数据回归生成的预览，`docs/workspace-compact.png`、`docs/form-compact.png`、`docs/failure-compact.png` 为紧凑窗口截图。
- 三套设计原型（`tests/ui-smoke.mjs`）各自交互。
- 实际原生窗口冒烟（隔离数据目录）：1.7.0 单文件 EXE（52,882,255 字节）直接启动，窗口 `1920×1200`（主屏 `2880×1800` 的 2/3）；日志记录 `START version=1.7.0`、`WINDOW`、`SPLASH painted ms=326`、`HOST READY`、`BRIDGE preflight /api/bootstrap -> 204`、`UI READY marked=true wait-ms=62`、`UI SHOWN ms=2956`，无缺失界面资源记录。程序在外部临时数据目录创建 `records.json`、日志与 WebView2 缓存，不触碰用户记录；1.6.0 时已验证最终 EXE 的 16、32、48、256 px 图标可解码且为蓝底指针。此前 1.4.0 还验证过复制到**只含一个 `RemoteHelper.exe`** 的隔离目录可独立启动。
- 真实 Ubuntu 设备回归（隔离数据、手动端到端验证，不进入自动化测试套件）：在已安装 Ubuntu 22.04.5、GNOME 42.9 的设备上确认 3389 的基线连接直接启动；移除 `gnome-remote-desktop` 并停止残留用户服务后，连接先观察到明确的准备超时；修复 PTY 标记读取后重新构建，由实际应用经 SSH 完成软件包安装、TLS 配置、凭据设置与服务启动，任务报告成功并自动启动 RDP 客户端，目视确认进入桌面。回归后核对原证书与私钥未被覆盖、GDM/Xorg 配置未改、临时脚本已清理。该回归使用一次性移除的测试环境，事后已将 apt 因反向依赖一并移除的桌面控制中心及元包补回；这不是用户设备自动准备会执行的卸载操作。
- Jetson AGX Thor T5000 实机回归（2026-12-25，手动验证，不进入自动化测试套件）：在 Ubuntu 24.04 / GNOME Remote Desktop 46.3 / Xorg、3389 已监听的目标上，手工使用 Windows `mstsc.exe` 登录并显示真实桌面，验证后断开了自己的测试连接。随后将同一个已授权目标以标准 RDP 类型、3389 端口和用户名 `nvidia` 保存到 RemoteHelper 本机库，密码仅以 DPAPI 密文落盘；由当前 `RemoteProvisioner` 经只读 SSH 检查确认识别为 Jetson AGX Thor，输出「Jetson AGX Thor 的远程桌面已就绪，无需修改设备」，结果 `alreadyReady=True`、`installed=False`、`configured=False`、`serviceRestarted=False`、`credentialsUpdated=False`，未重启服务或执行远端配置。该次只读回归没有执行自动安装或自动重配；Thor 的常规路径、不触发 Orin NX 改造由 Windows 与 Linux 自动化替身覆盖，Linux 客户端未在 Thor 上做真机端到端验证。
- Jetson 无屏实机回归（手动端到端，不进入自动化测试套件）：在 Orin NX Super、Ubuntu 22.04.5、GNOME Remote Desktop 42.9、Xorg、已配置自动登录但无显示输出的设备上，由真实 `RemoteProvisioner` 完成密钥环恢复、虚拟显示、GDM 重启、RDP 配置与 3389 验证；实机确认出现 `DP-0 1920x1080`、密钥环已解锁、3389 监听，并由 Windows `mstsc.exe` 登录看到桌面。另核对受管 Xorg、`monitors.xml`、unit、helper 与仅 root 可读的凭据文件权限。该设备使用一次性测试凭据；适配不会在真实设备上无条件执行，也不代表其他镜像与板卡通过验证。测试设备随后实际重启：内核 boot id 改变、uptime 归零，开机解锁单元仍为 enabled 且 `Result=success`、`ExecMainStatus=0`，Login Keyring 处于未锁定状态，Xorg 仅列出 `DP-0 1920×1080`、3389 已监听，Windows `mstsc.exe` 重新登录并显示桌面。最终版本把用户布局写入改为桌面用户自行执行后，还在该设备的独立临时 HOME 实测首次写入（权限 0644、哈希匹配）与幂等复验，确认没有改动真实用户的布局文件并清理了临时目录。
- Linux 原生客户端测试（Ubuntu 22.04 / WSLg）：后端单元测试覆盖 API 鉴权、记录与撤销、无密码普通连接、FreeRDP 两种参数模式、保险库防篡改、主机指纹、准备任务回调/去重、3389 已就绪时跳过 SSH、Jetson AGX Thor 的常规路径隔离、只读已就绪报告与检测脚本字段、Jetson 无屏的检测/受管状态/脚本提取一致性；品牌回归验证 Linux 矢量图标与母版逐字节一致、ICO 含九种尺寸的透明帧并可从便携归档读取。手工在真实 GTK 窗口中添加、保存并连接了隔离演示记录，确认界面平台切换、Linux 命令回显、无密码由 FreeRDP 询问、启动命令提示与较矮窗口底栏。进一步以隔离测试记录和实机凭据由 Linux 原生界面连接两台实验设备：一台成功显示桌面并通过 FreeRDP 窗口打开 GNOME 概览、用文件管理器进入主目录；另一台成功登录并显示桌面。测试没有修改远端设备配置，报告、仓库和归档不含实机凭据。后续在 Orin NX Super / Ubuntu 22.04.5 / GNOME Remote Desktop 42.9 / Xorg 上做了 Linux 无屏自动准备回归：先受控恢复原厂无屏基线，再由 Linux `SshProvisioner` 实际完成密钥环恢复、虚拟显示、重启、RDP 默认登录凭据与 3389 验证；确认 `DP-0 1920x1080` 与用户 RDP 服务就绪，WSL 中 FreeRDP 对设备认证返回 0，第二次准备正确跳过。常规 Ubuntu 自动准备仍只由单元测试和替身覆盖，未对真实常规 Ubuntu 设备执行端到端 apt 安装回归。
- RK USB ADB 实机侧：在 RK3576 / Buildroot 测试板上确认 Weston VNC 后端监听设备 5900，`adb forward` 后读到 `RFB 003.008` 握手；按需求把该板 Weston 启动脚本的虚拟输出默认值改为 1920×1080 并重启 `S49weston`，日志确认启动参数包含 `--width=1920 --height=1080 --port=5900`，随后经 ADB 转发完成 RFB 握手实测 ServerInit framebuffer 为 **1920×1080**。RK 端没有安装任何新客户端软件。Windows 单文件 EXE 全链路实测通过（1.8.0，隔离数据目录，临时添加仅限 `127.0.0.1` 的回环允许规则）：由应用保存并连接 RK 卡，内置预览窗口进入 `已连接 · 1920×1080` 并显示 Weston 桌面；鼠标拖拽移动了设备端的 Wayland Terminal 窗口，键盘经预览向终端输入命令并在设备上生成预期文件；关闭预览后日志依次记录 WebSocket 关闭、`ADB-VNC forward removed` 与窗口关闭，`adb forward --list` 与本地临时端口均已清空。测试暂建的旧式终端与设备临时文件已删除，验证用防火墙规则已移除。**1.8.1 免管理员回归**（2026-12-24，同一台 Windows 验证机）：在不提权的普通用户会话（`whoami /groups` 为 Medium 完整性级别，`WindowsPrincipal.IsInRole(Administrator)=False`）中直接运行发布的 1.8.1 单文件 EXE，使用隔离数据目录，未设置 `REMOTE_HELPER_ADB`，并先核对系统防火墙中没有任何名称匹配 RemoteHelper / WebView2 / E2E / node.exe 的放行规则。由主界面打开已保存的 RK3576 记录后，日志依次记录 `START version=1.8.1`、进程内 `VNC bridge connecting serial=7998b76a812ea062 localPort=7992`、`VNC WINDOW ready`；预览窗口显示 `已连接 · 1920×1080` 与真实 Weston 桌面（OrbbecViewer、EGL Test、Glmark2 图标可见），独立 RFB 探针经同一 adb 转发完成握手并读到 1920×1080 的 ServerInit。连接期间核对监听套接字：`RemoteHelper` 进程没有任何监听端口，本机监听仅属于内置 `adb.exe`（`127.0.0.1:7992` 转发与 `5037` server）；关闭预览窗后日志记录 `ADB-VNC forward removed serial=7998b76a812ea062 localPort=7992 rc=0` 与 `VNC WINDOW closed`，`adb forward --list` 为空、`adb` 只剩 5037 端口、设备端 `weston` 仍在运行。整个回归没有添加或修改任何防火墙规则、管理员级配置或设备端配置。这一轮没有再对 1.8.1 预览做人工鼠标/键盘操作验证，但桌面首帧只有在页面经 WebMessage 桥接把 ClientInit、SetPixelFormat、SetEncodings、FramebufferUpdateRequest 发送到 VNC 后才可能出现，因此页面 → 宿主 → ADB 转发 → VNC 与反向像素回传两条方向都经过了实际链路；多字节写入顺序、512KB 随机载荷与异常关闭另由原生内存双工流测试覆盖。

**仍需你按场景验收的边界**

- 实际点击连接会写入真实 `TERMSRV/...`，自动化只验证到计划和隔离的 Credential API 调用，没有在测试中发起真实 RDP 登录；不同 Windows 版本对非默认端口目标的 `TERMSRV/host:port` 匹配可能不同，遇到仍弹密码框可先用默认 3389 或留空密码。
- RK 预览依赖设备端 Weston VNC 已运行且 ADB 调试授权有效；不同 RK 镜像的 Weston 参数、USB gadget/驱动和 VNC 认证策略可能不同。本工具按保存的端口转发并展示 noVNC 结果，不修改设备端 Weston 配置。Windows 1.8.1 的预览在应用内通过 WebView2 消息与进程内桥接完成，不监听本机端口，不需要管理员权限或防火墙规则；仅 Linux 便携版仍会临时开启只绑定回环地址的 WebSocket 桥接，其端口可能被本机安全策略阻止，需按现有策略处理或改用 Windows 客户端。应用启动时不会自动修改防火墙；设备端 Weston 也需已处于运行状态（本次排查时设备的 Weston 进程未运行，经其启动脚本重新启动后恢复）。
- 真实的远程桌面连通性、账号权限、证书提示和 Windows 安全提示输入由 `mstsc.exe` 处理；仓库不包含真实设备凭据，也不会自动登录真实目标。
- 自动准备只覆盖 Ubuntu 22.04/24.04 的活跃 GNOME 会话，不适用于 Windows、其他 Linux 发行版、KDE、未登录桌面或非 22 的 SSH 端口；Jetson 无屏增强只适用于文档列出的固定原厂基线，不支持任意自定义 Xorg、已有非受管 `monitors.xml`、其他 GNOME 版本或 Wayland 会话。常规自动化测试仍不执行真实远端 apt/配置，真实设备结果见上节单次回归，不代表覆盖所有镜像或网络；设备缺少软件源、受限网络、系统级策略禁用用户服务、密钥环不可用或保存密码与登录密钥环密码不一致等情况可能失败，需结合设备状态排查。若 3389 已监听，程序按既有规则跳过 SSH，不会修复已变更的密码、密钥环或显示布局。
- WebView2 的启动耗时依赖机器冷启动状态和磁盘缓存；15 秒仍未收到页面就绪标记时会显示页面并继续等待其自身初始化，不保证任何机器上都在固定毫秒内完成。机器休眠/锁屏、多显示器与 DPI 切换、长期驻留未做压力验证。
- 真实多显示器/Dpi、长期驻留、休眠锁屏、并发多实例等场景未做长期稳定性验证；同一会话仅允许一个实例。
- 本工具面向可信的个人桌面；没有 MSI 安装包、托盘、开机自启、自动更新或 macOS 客户端。Linux 版以源码及便携归档交付，不提供系统级服务化常驻；具体依赖和测试边界见 [Linux 说明](linux/README.md)。

## 目录结构

```text
remote-helper/
├─ RemoteHelper.cmd             仓库内的双击入口（预发布或 SDK 自动构建）
├─ app/
│  ├─ seed.json                 首次启动示例（仅演示地址，无密码；构建时嵌入 EXE）
│  └─ ui/                       正式版工作台源码 (index.html + app.js + i18n.js + remote-core.js；构建时嵌入 EXE)
│  └─ vnc/                      内嵌 noVNC 资源与 RK 预览页面 (viewer.html + viewer.js + core/ + vendor/)
├─ src/RemoteHelper/            原生应用：Program、HostForm/WebView2 桥接、Backend、AdbVnc/VncViewerForm、DPAPI/凭据、RemoteProvisioning、HeadlessGnome42Scripts
├─ vendor/adb-windows/          随 Windows EXE 内嵌的 Windows ADB 及其 DLL
├─ linux/                       Linux 原生客户端（GTK + WebKit2GTK + FreeRDP）、测试、打包与安装脚本
├─ tests/
│  ├─ remote-core.test.js       共享地址解析内核
│  ├─ app-ui-smoke.mjs          正式 UI（实际前端 + 模拟 fetch 契约）
│  ├─ ui-smoke.mjs              三套早期原型
│  └─ native/                   C# 原生后台与凭据测试
├─ scripts/build.ps1            Build / Test / Publish / All
├─ ui/                          早期三套设计原型（画廊为入口）
├─ docs/                        截图（演示数据）
├─ .github/workflows/build.yml  Windows 测试、单文件发布、Artifact 与 GitHub Release
└─ package.json                 Node 仅用于开发测试脚本
```

## 早期设计探索（不作为正式入口）

正式版采用「工作台」方案。`ui/index.html` 中的「聚光命令面板」「便签拨号盘」「工作台原型」保留供体验，使用浏览器 `localStorage` 的纯前端演示数据，不会连接本机后台或远程桌面；三套原型截图在 `docs/screenshots/`。

## License

MIT
