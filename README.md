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
- **USB 设备探索**：只读发现受支持的 RK3576、NVIDIA Jetson USB 网络设备，已有卡片可定位，新设备可预填创建；不会自动保存、连接或填入凭据。
- **按需准备 Ubuntu 桌面**：先只读体检，再按计划配置常规 Ubuntu GNOME，或固定基线内的 Jetson Orin NX 无屏环境。默认关闭，不擅自修改设备。
- **检查更新**：启动或点击「检查更新」时查询最新正式版；有新版本才显示提醒，点击后由系统浏览器打开经过校验的固定 Release 页面，**不自动下载、不自动安装**。
- **本地优先**：记录存在本机，不依赖云端账号；中英文界面、紧凑窗口、搜索、分组、置顶与撤销删除。

## 快速开始

当前版本 **1.12.2**。Windows 10/11 x64 交付为单个自包含 `RemoteHelper.exe`（内含 .NET 运行时与界面资源），无需安装、Node 或额外 .NET。它仍需系统 WebView2 Runtime、`mstsc.exe` 和当前用户凭据管理器；从源码构建时 EXE 位于 `dist\RemoteHelper.exe`。

1. 从 [Releases](https://github.com/ayukyo/remote-helper/releases/latest) 下载 `RemoteHelper.exe` 放到本地可信文件夹后双击；从源码构建时 EXE 位于 `dist\RemoteHelper.exe`。
2. 首次启动载入无密码示例。点击「新增连接」保存地址、用户名和可选密码；已有记录可直接点卡片「连接」。
3. 未保存密码时，由原生远程桌面客户端提示输入。修改已有连接时，「仅保存」不会发起连接；只有点击「保存并连接」才会保存后连接。
4. RK 板卡选择 **「RK 远程桌面」**，填写 `adb devices` 显示的 ADB 序列号并保存。板端需启用 USB 调试、已授权当前电脑，并运行带 VNC 后端的 Weston；默认端口 `5900`。关闭预览会释放 ADB 转发。
5. 需要时点「探索 USB 设备」，或对保存了 Ubuntu 凭据的连接执行只读「远程桌面体检」。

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

## Ubuntu 远程桌面自动准备

此功能默认关闭，仅用于明确勾选「自动准备远程桌面」且已保存设备用户名与密码的连接。先只读体检，只执行计划选择的动作。

| 目标 | 支持与行为 |
| --- | --- |
| 常规 Ubuntu GNOME | Ubuntu 22.04/24.04，活跃登录的 GNOME 会话与 SSH 密码入口；按需安装 `gnome-remote-desktop`、配置 RDP/TLS/凭据并启用服务。Jetson AGX Thor 走此常规路径，不触发无屏改造。 |
| Jetson Orin NX 无屏基线 | 仅限受管或已识别的原厂 Ubuntu 22.04、GNOME Remote Desktop 42、Xorg/GDM 自动登录且无显示输出环境；配置虚拟显示、备份并重启图形会话，安装开机密钥环解锁组件。受保护或未知基线停止，不擅自修复。 |
| 就绪与启动 | 能力已就绪时不重复修改；确认本机 RDP 端口可达才启动客户端。远程可达不代表凭据或桌面会话正确。 |

> **安全提示**：自动准备会修改目标软件、远程登录配置或图形会话，Orin NX 无屏分支还会保存仅 root 可读的登录密钥环密码副本。它可能部分完成后失败，没有自动卸载或跨阶段事务回滚。仅在已授权且可恢复的设备上使用，先阅读 [配置边界与恢复说明](docs/verification.md#自动准备的边界与恢复)。

完整历史验证环境、覆盖范围与尚未验证的边界见 [验证与已知限制](docs/verification.md)。

## 数据与安全

- Windows 默认数据目录 `%LOCALAPPDATA%\RemoteHelper`，Linux 为 `~/.local/share/remote-helper`；测试可用 `REMOTE_HELPER_DATA_DIR` 或 `--data-dir <目录>` 隔离。
- Windows 密码使用当前用户 DPAPI 密文写入本机，Linux 使用系统密钥环保护的主密钥或权限 `0600` 私有密钥加 AES-GCM；接口不返回明文。能使用同一桌面用户的其他进程仍可能调用解密，请按本机私密数据保护。
- Windows 保存并连接会写入/覆盖该目标的 `TERMSRV/...`；端点、密码变化或删除会清理对应凭据。RDP 证书提示由原生客户端处理；Linux FreeRDP 使用 `/cert:tofu`，交互不同。
- 工作台主界面与 API 在 Windows 使用进程内虚拟 HTTPS 桥接，不监听本机端口；RK Windows 预览通过 WebView2 消息到进程内 VNC 桥接，仅随包 `adb.exe` 监听 ADB 服务/转发端口。Linux RK 预览会临时启用仅回环的带令牌 WebSocket；Linux 主工作台不监听端口。
- RK 设备 VNC 可能无认证或未加密，应仅在可信的本机 USB 调试环境使用。工具不自动安装 USB 驱动，不自动修改板端 Weston。
- 远端截图的原图保存在本机截图目录，不写入连接记录；请按屏幕内容的敏感程度保护本机数据目录。重启与截图只对所选设备生效，仍需目标设备已有的 SSH 或 ADB 授权。
- 自动准备的业务密码不进入命令行或日志，但会经 SSH 认证与远端受控配置使用。健康检查、更新查询分别只访问固定地址；应用不加载远程前端资源。

## 开发与验证

需要 .NET 10 SDK；Node 24 仅测试/打包脚本使用，浏览器界面回归使用本机 Edge/Chrome。

```powershell
npm run test:all                              # 共享核心、正式 UI、原型 UI、Windows 原生后台
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1 -Task Publish
cd linux; python3 -m unittest discover -s tests -v; python3 tools/build_release.py
```

本版本自动化：Windows 原生后台 **57** 项、正式前端 **33** 项、三套早期原型、Linux 后端 **78** 项；真实设备与界面人工验证单独记录在 [验证文档](docs/verification.md)。仅查看 EXE 成品并无需构建时不用安装上述开发依赖。

推送到 `main` 会触发 [构建流程](.github/workflows/build.yml)：Linux 与 Windows 测试、Linux 便携归档、Windows 单文件 EXE；全部通过后按两端一致版本号创建或更新 Release。请以通过测试的正式 Release 产物为准。

目录概览：`app/ui` 正式前端与 `app/vnc` 预览；`src/RemoteHelper` Windows 原生宿主、后端、更新检查与自动准备；`linux` 原生 Linux 客户端；`shared` 共用规则；`tests` 回归；`docs` 截图与验证记录；`ui` 是早期设计原型，不参与正式连接。

## License

MIT
