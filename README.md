# Remote Helper · 远程桌面工作台

> 记一次，以后一点就走。把常用的 Windows 远程桌面记在本机，搜索或粘贴地址，一键唤起 `mstsc.exe`。

![Remote Helper 工作台界面](docs/workspace-real.png)

> 截图为隔离演示数据下的界面预览，不代表真实网络连接。示例地址使用文档保留网段，不含真实设备或密码。

## 立即使用（Windows 10 / 11 x64）

当前正式版是 **WinForms + WebView2 原生桌面应用**，发布包已包含 .NET 运行时，自带 `mstsc.exe` 的 Windows 会沿用它。无需安装、无需 Node、无需自备 .NET。

1. 从 [GitHub Actions 的 Windows 构建](https://github.com/ayukyo/remote-helper/actions/workflows/build.yml)下载最新一次成功运行的产物 **`RemoteHelper-win-x64`**，解压出 `RemoteHelper-win-x64.zip` 后再完整解压；
2. 双击同目录的 **`RemoteHelper.exe`**。首次启动会读取随包的种子，载入示例 `demo@192.0.2.47:3389`（「示例工作站」，无密码）；
3. 点击卡片上的「连接」，工具将启动系统远程桌面客户端。未保存密码时，在 **Windows 安全提示**里输入密码；
4. 想免去每次输入：点卡片铅笔 → 填写「密码」→「保存修改」。密码只以 DPAPI 密文保存在本机。

也可以在源码目录双击 **`RemoteHelper.cmd`**：如果已经发布过 `dist\win-x64\RemoteHelper.exe` 就直接启动；否则会检查 .NET 10 SDK，自动执行发布脚本再启动。只下载 CI 产物时不需要这一步。

**退出**：直接关闭窗口，或点击界面里的「退出应用」并再次点击确认。程序是单实例的；重复双击入口不会创建第二个后台服务。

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
| 运行日志 | `logs\host.log`；进程极早失败时写 `launcher.log` |
| 第一次启动种子 | 仅当 `records.json` 不存在时读取随包的 `seed.json`；示例无密码 |
| WebView2 配置与缓存 | `WebView2\`（由系统运行时创建） |
| 会话令牌 | 只在进程内存与初始页面 URL 的 `#` 片段中，页面读入内存后立刻从地址栏移除 |
| 旧版遗留 | 启动时删除旧的 `runtime.json`，原生版不再生成 |

记录不会上传到云端，前端不把业务数据或令牌写入 `localStorage` / `sessionStorage`。可以备份 `records.json`，但密文只对原始 Windows 用户可解；损坏的密文会被拒绝，不会导致秘密外泄。

## 架构与安全边界

```text
RemoteHelper.exe (WinForms)
├─ 界面：WebView2 加载 https://remote-helper.local ← 只读虚拟目录映射 (app/ui)
├─ 后台 API：https://api.remote-helper.local ← WebResourceRequested 进程内应答
│    └─ Backend：记录校验 / DPAPI / Credential Manager / mstsc 编排
└─ 不开启 HTTP 服务，不监听本地 TCP 端口
```

- **进程内桥接**：界面和 API 都使用虚拟 HTTPS 源，不依赖本机回环网络。API 使用独立且未做目录映射的虚拟源；后台只接受该 API Host 与界面 Origin，WebView2 只放行界面源的顶层导航并拒绝新窗口、权限请求。跨源预检、实际请求和错误响应都限定同一视图源。
- **会话令牌**：每次启动用密码学随机数生成，除公开健康检查外的 API 都要求它；不写入磁盘，也不放到日志或 DOM 中。
- **静态数据保护**：DPAPI 保护密码不被直接读取，但同一 Windows 用户下已运行的程序仍可能在运行时调用解密；不能防范已控制该用户会话的恶意软件。请把数据目录和日志当作本机私密数据。
- **凭据管理器影响范围**：保存并连接会写入或覆盖当前用户同目标的 `TERMSRV/...` 凭据；修改端点/密码或删除会清理旧目标凭据。若之前手动保存过同一目标的凭据，请知悉可能被更新或移除。
- **RDP 本身**：`mstsc` 负责证书提示、会话加密与登录；工具不降低 RDP 安全设置，也不在自身内解密或代理远程画面。

## 构建、测试与验证范围

开发环境需要 .NET 10 SDK 与 Node 24（仅测试用；GitHub Windows Runner 已装）。浏览器界面测试使用本机 Edge 或 Chrome（可用 `EDGE_PATH` 指向可执行文件）。

```powershell
# 一次性运行核心解析、正式界面、原型界面、原生后端测试
npm run test:all

# 只发布自包含 win-x64 单文件包，生成 dist\RemoteHelper-win-x64.zip
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1 -Task Publish

# 或单独运行
node --test tests/remote-core.test.js   # 地址解析/排序等共享内核
npm run test:ui                         # 无头 Edge + DevTools pipe 驱动真实前端（模拟后台契约）
npm run test:ui:prototype               # 三套纯前端原型交互
npm run test:native                     # 原生后台：DPAPI、凭据生命周期、mstsc 编排、逐进程内 API
```

**已经验证的层次**

- 原生后台 12 项（`tests/native/Program.cs`）：初始外框为主显示屏的 2/3（含向下取整、小屏下限和非法尺寸）；种子不带密码；Host/Origin/令牌鉴权拒绝非法值；记录 CRUD、密码保留/更新/清除、输入校验不破坏旧数据；连接计划、非默认端口、IPv6、无密码；启动失败清理与不计数；已部署凭据保护；更新/删除清理旧凭据、撤销重新部署；损坏密文拒绝；退出标记；真实 Windows 凭据临时写入/读回/删除（临时目标，不触碰 `TERMSRV`）。
- 正式前端 11 项（`tests/app-ui-smoke.mjs`）：启动令牌与 API 源、卡片/统计、新增解析保存连接、客户端校验、编辑密码逻辑、连接成功/失败、筛选快捷键、快捷粘贴、删除撤销、服务端错误、退出确认；`docs/workspace-real.png` 为这条模拟数据回归生成的预览。
- 三套设计原型（`tests/ui-smoke.mjs`）各自交互。
- 实际原生窗口冒烟：启动编译后的 WinForms/WebView2，观察 `BRIDGE preflight … -> 204` 与随后从进程内 API 加载出的示例连接卡片。该验证证明界面资源加载、跨源预检与 `GET /api/bootstrap` 实际桥接成功。

**仍需你按场景验收的边界**

- 实际点击连接会写入真实 `TERMSRV/...`，自动化只验证到计划和隔离的 Credential API 调用，没有在测试中发起真实 RDP 登录；不同 Windows 版本对非默认端口目标的 `TERMSRV/host:port` 匹配可能不同，遇到仍弹密码框可先用默认 3389 或留空密码。
- 真实的远程桌面连通性、账号权限、证书提示和 Windows 安全提示输入由 `mstsc.exe` 处理；仓库不包含真实设备凭据，也不会自动登录真实目标。
- 真实多显示器/Dpi、长期驻留、休眠锁屏、并发多实例等场景未做长期稳定性验证；同一会话仅允许一个实例。
- 本工具面向可信的个人 Windows 桌面；没有 MSI 安装包、托盘、开机自启、自动更新或 Linux/macOS 客户端。

## 目录结构

```text
remote-helper/
├─ RemoteHelper.cmd             仓库内的双击入口（预发布或 SDK 自动构建）
├─ app/
│  ├─ seed.json                 首次启动示例（仅演示地址，无密码）
│  └─ ui/                       正式版工作台 (index.html + remote-core.js + app.js)
├─ src/RemoteHelper/            原生应用：Program、HostForm/WebView2 桥接、Backend、DPAPI/凭据
├─ tests/
│  ├─ remote-core.test.js       共享地址解析内核
│  ├─ app-ui-smoke.mjs          正式 UI（实际前端 + 模拟 fetch 契约）
│  ├─ ui-smoke.mjs              三套早期原型
│  └─ native/                   C# 原生后台与凭据测试
├─ scripts/build.ps1            Build / Test / Publish / All
├─ ui/                          早期三套设计原型（画廊为入口）
├─ docs/                        截图（演示数据）
├─ .github/workflows/build.yml  Windows 测试、发布与产物上传
└─ package.json                 Node 仅用于开发测试脚本
```

## 早期设计探索（不作为正式入口）

正式版采用「工作台」方案。`ui/index.html` 中的「聚光命令面板」「便签拨号盘」「工作台原型」保留供体验，使用浏览器 `localStorage` 的纯前端演示数据，不会连接本机后台或远程桌面；三套原型截图在 `docs/screenshots/`。

## License

MIT
