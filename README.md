# Remote Helper · 远程桌面工作台

[![Windows build](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/ayukyo/remote-helper?display_name=tag&sort=semver)](https://github.com/ayukyo/remote-helper/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Windows 10 / 11 x64](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078D4)

> 记一次，以后一点就走。把常用主机记在本机，搜索或粘贴地址，一键唤起 `mstsc.exe`；Ubuntu GNOME 设备还可以自动准备远程桌面。

[**下载最新正式版 `RemoteHelper.exe`**](https://github.com/ayukyo/remote-helper/releases/latest) · [全部版本](https://github.com/ayukyo/remote-helper/releases) · [反馈问题](https://github.com/ayukyo/remote-helper/issues)

![Remote Helper 工作台界面](docs/workspace-real.png)

> 截图为隔离演示数据下的界面预览，不代表真实网络连接。示例地址使用文档保留网段，不含真实设备或密码。

## 立即使用（Windows 10 / 11 x64）

当前正式版 **1.3.0** 是 **WinForms + WebView2 原生桌面应用**。界面和示例已嵌入程序集，交付物只有一个自包含的 `RemoteHelper.exe`（内含 .NET 运行时）；自带 `mstsc.exe` 的 Windows 会沿用它。无需安装、无需 Node、无需自备 .NET，也不需要保留 `ui`、`seed.json` 或其他旁文件。

1. 打开 [GitHub Releases](https://github.com/ayukyo/remote-helper/releases/latest)，在最新正式版的 **Assets** 下载 `RemoteHelper.exe`。它是免安装单文件，不需要再解压；从源码构建时 EXE 生成在 `dist\RemoteHelper.exe`。
2. 把单独的 **`RemoteHelper.exe`** 放到任意本地文件夹并双击。首次启动从程序内置种子载入示例 `demo@192.0.2.47:3389`（「示例工作站」，无密码）；之后只从本机数据目录读取你保存的连接，升级替换 EXE 不会清空记录；
3. 点击卡片上的「连接」，工具将启动系统远程桌面客户端。未保存密码时，在 **Windows 安全提示**里输入密码；
4. 想免去每次输入：点卡片铅笔 → 填写「密码」→「保存修改」。密码只以 DPAPI 密文保存在本机。
5. 需要连接 Ubuntu 桌面时，编辑该连接，勾选「自动准备远程桌面」。首次连接可能安装软件包并配置 TLS，所需时间取决于设备网络。

也可以在源码目录双击 **`RemoteHelper.cmd`**：如果已经发布过 `dist\win-x64\RemoteHelper.exe` 就直接启动；否则会检查 .NET 10 SDK，自动执行发布脚本再启动。只下载 Releases 里的 EXE 时不需要这一步。

**退出**：直接关闭窗口，或点击界面里的「退出应用」并再次点击确认。程序是单实例的；重复双击入口不会创建第二个后台服务。

### 版本更新说明

- **1.3.0**：正式交付改为单个自包含 `RemoteHelper.exe`；界面脚本与首次示例直接内嵌到程序，不依赖 `ui` 文件夹、`seed.json` 或 ZIP；保留本机记录，并能直接替换旧 EXE。
- **1.2.x**：新增默认关闭的 Ubuntu GNOME 远程桌面自动准备、阶段进度与可操作失败提示；修复 SSH 登录横幅与分块输出导致的准备等待超时，并通过实际设备的连接回归。
- **1.1.1**：修复本机连接加载问题，并把初始窗口外框调整为主显示屏的 2/3。

### 运行条件

- Windows 10 / 11 **x64**；系统需有 **Microsoft Edge WebView2 Evergreen Runtime**（Windows 11 通常已自带，旧版 Win10 可能需要安装），缺失时程序会提示并写日志；
- `mstsc.exe`（远程桌面连接）与当前用户的 Windows 凭据管理器；
- 界面完全来自程序内置资源，不访问外网、CDN 或远程字体。

## 它能做什么

- **保存常用主机**：别名、主机/IP、端口、用户名、可选密码、分组、置顶；
- **一键连接**：以系统 `mstsc /v:主机[:端口]` 启动远程桌面客户端，不在应用内渲染远程画面；
- **密码保护**：密码用 Windows DPAPI（当前用户范围）加密后写入本机 `records.json`；界面和 API 只返回 `hasPassword`；
- **系统凭据集成**：连接时把凭据部署到当前用户的 Windows 凭据管理器 `TERMSRV/...`，不把密码放到 `mstsc` 命令行；仅启动成功后计数；首次启动失败清理本次新写入的凭据，已部署记录启动失败不会误删已有凭据；
- **新增 / 编辑 / 删除与撤销**：新增可「保存并连接」；编辑留空密码表示保留，也可以勾选清除；更新主机、端口或密码会清理旧目标已部署凭据，删除可立即撤销但撤销后需重新部署凭据；
- **搜索、筛选、置顶、复制地址、快捷粘贴**：在搜索框粘贴 `用户名:密码@主机:端口` 或 `用户名@主机`，已有记录直接连接，新地址先保存再连接；
- **本地优先**：记录不写入浏览器存储、不上传云端；早期三套纯前端原型仍保留作设计参考，但不会连接远程桌面。
- **合适的初始窗口**：启动时把窗口外框设为主显示屏分辨率的 **2/3** 并居中，在小屏幕上也不会被更大的最小尺寸撑破；标题栏、边框均计入外框，仍可手动调整窗口大小。
- **可选的远程桌面自动准备**：按连接保存的 Ubuntu 账号和密码经 SSH 检查并按需启用 GNOME 远程桌面；只有远程桌面确认就绪后才启动 `mstsc`；
- **可读的失败信息**：准备过程显示当前阶段；失败弹窗保留具体原因与处理建议，不把原始命令输出或密码带到界面、任务结果和日志。
- **原生启动画面**：WebView2 冷启动时先显示与工作台一致的品牌启动画面，页面取得本机连接并完成渲染标记后即切换，避免深色空窗口或短暂白屏。揭示前不再调用隐藏窗口的首帧预览截图，因为实测该调用会被合成器节流并阻塞两分钟以上。

## 自动准备 Ubuntu 远程桌面

在新增或编辑连接时勾选 **自动准备远程桌面**。该选项只适用于当前支持的 Ubuntu GNOME 桌面，使用连接记录中的设备用户名和密码，不会改用 Windows 登录账号，也不会在设备上另外创建用户。

| 项目 | 要求与行为 |
| --- | --- |
| 目标系统 | Ubuntu **22.04 / 24.04**，并且该账号已登录、仍处于活动的 GNOME 桌面会话 |
| 设备入口 | SSH **22** 端口允许该账号以密码登录；使用 sudo 时所需密码与连接保存的密码相同 |
| 远程桌面 | 固定使用 RDP **3389**；保存或编辑时要求已填写设备用户名和密码，密码不含换行符或空字符 |
| 连接前检查 | 先只探测目标 TCP 3389。若已有服务接受连接，就跳过 SSH 和系统修改，直接启动本机远程桌面客户端 |
| 未监听时 | 通过密码 SSH 登录；系统缺少 `gnome-remote-desktop` 时用 apt 安装；复用有效的 RDP 证书和私钥，否则生成自签名证书；开启 RDP、关闭仅查看模式，用该 Ubuntu 账号和已保存密码设置 GNOME RDP 凭据，再重启用户级远程桌面服务 |
| 何时启动客户端 | 服务重启后短时轮询 3389，确认接受连接后才写入本机 `TERMSRV` 凭据并启动 `mstsc`；启动成功才增加连接次数 |
| 指纹与重试 | 每次连接独立记录设备 SSH 指纹。指纹变化会停止准备，不会自动接受；确认重装后可删除该连接并重新添加。准备失败保留原记录和设置，不启动也不计数；待设备、网络或软件源恢复后可重试。 |

自动准备会修改目标设备的 GNOME 远程桌面配置，包括启用 RDP、TLS 配置、仅查看模式和 RDP 登录凭据；它不修改 GDM、Xorg 或桌面自动登录设置。如果设备已经监听 3389，工具不会检查该监听者到底是哪一种服务，也不会验证凭据能否登录；后续仍由 `mstsc` 显示证书提示和登录结果。

密码不写入上传脚本、远端命令行或本机日志：SSH 密码由 SSH.NET 的认证通道发送；需要供 sudo、GNOME 凭据使用的密码经关闭回显的终端输入，临时脚本权限为仅当前用户可读写并在结束时尽力清理。设备端的 sudo、SSH、桌面会话、密钥环及系统日志仍受设备自身安全策略控制。自动准备可能只完成部分配置后失败，并非事务式回滚。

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

用户名省略时默认为 `Administrator`；密码可留空，由 Windows 安全提示询问。正式连接路径只支持 **Windows 目标**（`mstsc`）；Linux `xfreerdp` 仅出现在早期原型的演示数据中。

## 数据存在哪里

默认数据目录为 `%LOCALAPPDATA%\RemoteHelper`。可用 `RemoteHelper.exe --data-dir <目录>` 或环境变量 `REMOTE_HELPER_DATA_DIR` 指定隔离目录进行测试。

| 内容 | 位置 / 形式 |
| --- | --- |
| 主机记录与密码密文 | `records.json`；密码在 `passwordProtected` 字段中，为 DPAPI（CurrentUser）密文 |
| SSH 主机指纹 | `records.json` 中的 `sshHostKey`（仅自动准备使用；主机地址变化时清除，重新添加连接可重置） |
| 运行日志 | `logs\host.log`；进程极早失败时写 `launcher.log` |
| 第一次启动种子 | 仅当 `records.json` 不存在时读取程序内嵌的 `seed.json`；示例无密码，不要求 EXE 旁边存在种子文件 |
| WebView2 配置与缓存 | `WebView2\`（由系统运行时创建） |
| 会话令牌 | 只在进程内存与初始页面 URL 的 `#` 片段中，页面读入内存后立刻从地址栏移除 |
| 旧版遗留 | 启动时删除旧的 `runtime.json`，原生版不再生成 |

记录不会上传到云端，前端不把业务数据或令牌写入 `localStorage` / `sessionStorage`。可以备份 `records.json`，但密文只对原始 Windows 用户可解；损坏的密文会被拒绝，不会导致秘密外泄。

## 架构与安全边界

```text
RemoteHelper.exe (WinForms，内置界面、种子与 .NET 运行时)
├─ 界面：https://remote-helper.local ← WebResourceRequested 进程内应答内嵌的 HTML / JS
├─ 后台 API：https://api.remote-helper.local ← WebResourceRequested 进程内应答
│    └─ Backend：记录校验 / DPAPI / Credential Manager / mstsc 与异步自动准备编排
│         └─ RemoteProvisioning：TCP 探测 / SSH.NET / Ubuntu GNOME RDP 准备与错误分类
└─ 不开启 HTTP 服务，不监听本地 TCP 端口
```

- **进程内桥接**：界面和 API 都使用虚拟 HTTPS 源，不依赖本机回环网络，也不把本地文件夹映射给 WebView。界面只应答固定的三个内嵌资源和默认 HTML，API 使用独立虚拟源；后台只接受该 API Host 与界面 Origin，WebView2 只放行界面源的顶层导航并拒绝新窗口、权限请求。跨源预检、实际请求和错误响应都限定同一视图源。
- **会话令牌**：每次启动用密码学随机数生成，除公开健康检查外的 API 都要求它；不写入磁盘，也不放到日志或 DOM 中。
- **静态数据保护**：DPAPI 保护密码不被直接读取，但同一 Windows 用户下已运行的程序仍可能在运行时调用解密；不能防范已控制该用户会话的恶意软件。请把数据目录和日志当作本机私密数据。
- **凭据管理器影响范围**：保存并连接会写入或覆盖当前用户同目标的 `TERMSRV/...` 凭据；修改端点/密码或删除会清理旧目标凭据。若之前手动保存过同一目标的凭据，请知悉可能被更新或移除。
- **自动准备的信任边界**：首次见到某连接记录的 SSH 指纹即保存并在后续准备时固定比对，不提供带外核验或人工确认。只对明确勾选自动准备的连接运行时准备；远端状态被其他工具修改后可能改变结果。
- **RDP 本身**：`mstsc` 负责证书提示、会话加密与登录；工具不会自动接受 RDP 证书，也不在自身内解密或代理远程画面。

## 构建、测试与验证范围

开发环境需要 .NET 10 SDK 与 Node 24（仅测试用；GitHub Windows Runner 已装）。浏览器界面测试使用本机 Edge 或 Chrome（可用 `EDGE_PATH` 指向可执行文件）。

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
```

### 自动构建与 GitHub Release

- 每次推送到 `main`（或在 `main` 手动触发）都会运行 Windows 流水线：全部测试通过后才发布单文件 EXE，随后上传 14 天有效的 Actions 构建产物，并创建或更新 GitHub Release。Pull Request 只跑测试，不发布。
- Release 标签取自 `package.json` 与项目文件的共同版本号，当前为 `v1.3.0`，页面直接提供可运行的 `RemoteHelper.exe`。同一版本再次成功构建会更新该 Release 的 EXE；要发布新的版本标签，请同时提升两处版本号，流程会在两处不一致时失败。
- 维护者可查看 [构建记录](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml)；使用者只需从 [Releases](https://github.com/ayukyo/remote-helper/releases/latest) 下载，不需要登录 GitHub。

**已经验证的层次**

- 原生后台 **19 项**（`tests/native/Program.cs`）：初始外框为主显示屏的 2/3（含向下取整、小屏下限和非法尺寸）；种子不带密码；内嵌的三个界面资源、默认 HTML 与默认示例可从程序集独立读取，数据目录不落地种子或 `ui` 文件夹；Host/Origin/令牌鉴权拒绝非法值；记录 CRUD、密码保留/更新/清除、输入校验不破坏旧数据；连接计划、非默认端口、IPv6、无密码；启动失败清理与不计数；已部署凭据保护；更新/删除清理旧凭据、撤销重新部署；损坏密文拒绝；退出标记；自动准备的输入约束、被拒绝的编辑不落盘、异步任务轮询与去重、运行中禁止修改删除、成功后启动计数、指纹固定与变化拒绝、已有监听跳过 SSH、失败保留与重试、桌面启动失败分类与清理；真实 Windows 凭据临时写入/读回/删除（临时目标，不触碰 `TERMSRV`）。自动准备使用测试替身验证本机后台编排；PTY 标记解析器另行覆盖登录横幅、命令回显、分块、非零退出码与非法标记。
- 正式前端 **14 项**（`tests/app-ui-smoke.mjs`）：启动令牌与 API 源、卡片/统计、新增解析保存连接、客户端校验、编辑密码逻辑、连接成功/失败、筛选快捷键、快捷粘贴、删除撤销、服务端错误、退出确认、自动准备成功与失败弹窗、紧凑窗口（760×520）下长表单底栏/按钮可用、弹窗不溢出且报错可读；`docs/workspace-real.png` 为模拟数据回归生成的预览，`docs/workspace-compact.png`、`docs/form-compact.png`、`docs/failure-compact.png` 为紧凑窗口截图。
- 三套设计原型（`tests/ui-smoke.mjs`）各自交互。
- 实际原生窗口冒烟（隔离数据目录）：1.3.0 最终 EXE 复制到**只含一个 `RemoteHelper.exe`** 的空文件夹启动；窗口 `1920×1200`（主屏 `2880×1800` 的 2/3）、`WINDOW`/`SPLASH` 与 `HOST READY` 正常，日志依次出现 `BRIDGE preflight /api/bootstrap -> 204`、`UI READY marked=true wait-ms=87`、`UI SHOWN ms=2792`，没有缺失界面资源记录。截图确认示例连接卡片真实可见，启动前后应用文件夹都只有该 EXE；数据目录由程序在外部隔离路径创建 `records.json`、日志和 WebView2 缓存。旧版 1.2.0 的同窗口冒烟及 1.2.1 的真实连接回归见上文历史实现；自动准备与本次界面打包改动无关。
- 真实 Ubuntu 设备回归（隔离数据、手动端到端验证，不进入自动化测试套件）：在已安装 Ubuntu 22.04.5、GNOME 42.9 的设备上确认 3389 的基线连接直接启动；移除 `gnome-remote-desktop` 并停止残留用户服务后，连接先观察到明确的准备超时；修复 PTY 标记读取后重新构建，由实际应用经 SSH 完成软件包安装、TLS 配置、凭据设置与服务启动，任务报告成功并自动启动 RDP 客户端，目视确认进入桌面。回归后核对原证书与私钥未被覆盖、GDM/Xorg 配置未改、临时脚本已清理。该回归使用一次性移除的测试环境，事后已将 apt 因反向依赖一并移除的桌面控制中心及元包补回；这不是用户设备自动准备会执行的卸载操作。

**仍需你按场景验收的边界**

- 实际点击连接会写入真实 `TERMSRV/...`，自动化只验证到计划和隔离的 Credential API 调用，没有在测试中发起真实 RDP 登录；不同 Windows 版本对非默认端口目标的 `TERMSRV/host:port` 匹配可能不同，遇到仍弹密码框可先用默认 3389 或留空密码。
- 真实的远程桌面连通性、账号权限、证书提示和 Windows 安全提示输入由 `mstsc.exe` 处理；仓库不包含真实设备凭据，也不会自动登录真实目标。
- 自动准备只覆盖 Ubuntu 22.04/24.04 的活跃 GNOME 会话，不适用于 Windows、其他 Linux 发行版、KDE、未登录桌面或非 22 的 SSH 端口。常规自动化测试仍不执行真实远端 apt/配置，真实设备结果见上节单次回归，不代表覆盖所有镜像或网络；设备缺少软件源、受限网络、系统级策略禁用用户服务、密钥环不可用等情况可能失败，需结合设备状态排查。
- WebView2 的启动耗时依赖机器冷启动状态和磁盘缓存；15 秒仍未收到页面就绪标记时会显示页面并继续等待其自身初始化，不保证任何机器上都在固定毫秒内完成。机器休眠/锁屏、多显示器与 DPI 切换、长期驻留未做压力验证。
- 真实多显示器/Dpi、长期驻留、休眠锁屏、并发多实例等场景未做长期稳定性验证；同一会话仅允许一个实例。
- 本工具面向可信的个人 Windows 桌面；没有 MSI 安装包、托盘、开机自启、自动更新或 Linux/macOS 客户端。

## 目录结构

```text
remote-helper/
├─ RemoteHelper.cmd             仓库内的双击入口（预发布或 SDK 自动构建）
├─ app/
│  ├─ seed.json                 首次启动示例（仅演示地址，无密码；构建时嵌入 EXE）
│  └─ ui/                       正式版工作台源码 (index.html + remote-core.js + app.js；构建时嵌入 EXE)
├─ src/RemoteHelper/            原生应用：Program、HostForm/WebView2 桥接、Backend、DPAPI/凭据、RemoteProvisioning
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
