# 发布规则（对每次改动的代理生效）

本仓库由 Windows 与 Linux 客户端、三套历史原型、共享前端和后端测试组成。任何面向用户的改动完成前，按下面清单收尾；不要以“代码能编译”代替发布一致性检查。

## 版本与文档必须同步

1. 版本号唯一真源为根 [package.json](package.json) 的 `version`。同步修改 [RemoteHelper.csproj](src/RemoteHelper/RemoteHelper.csproj) 的 `Version`、`AssemblyVersion`、`FileVersion`、`InformationalVersion`，[Backend.cs](src/RemoteHelper/Backend.cs) 的 `AppVersion`，以及 [linux/remote_helper/__init__.py](linux/remote_helper/__init__.py) 的 `__version__`。
2. 每版必须更新：
   - [README.md](README.md)：「当前版本 **X.Y.Z**」、功能说明与限制、验证数量与命令；若入口或行为改变，同时写清适用范围（例如 SSH 仅标准 RDP，RK ADB/VNC 无 SSH 入口）。
   - [linux/README.md](linux/README.md)：`当前 Linux 客户端版本为 X.Y.Z` 与该版真实能力/差异。
   - [CHANGELOG.md](CHANGELOG.md)：新增 `## X.Y.Z — YYYY-MM-DD`，写清用户可见功能、安全边界、真实验证与未验收项。
   - [docs/verification.md](docs/verification.md)：新增对应版本的 `## X.Y.Z 验证与边界（YYYY-MM-DD）`，记录实际跑过的自动化、真机日期/设备与仍待人工验收的边界；历史结果不冒充当前结果。
   - [docs/release-notes.md](docs/release-notes.md)：Release 正文唯一来源，开头为 `**Remote Helper vX.Y.Z**`；不要只在 GitHub 网页手工修改而不回写此文件。
3. 同步 [docs/github-repository-description.txt](docs/github-repository-description.txt)（单行，`Remote Helper vX.Y.Z — ...`，覆盖 Windows/Linux、SSH、SFTP、RK、ADB 等实际能力），推送后用 GitHub REST API `PATCH /repos/<owner>/<repo>` 更新 `description`，再用 `npm run release:check:remote` 核对远端描述与 Release 正文。

## 截图必须来自真实生产界面

1. 主工作台各状态截图由 `tests/app-ui-smoke.mjs` 产生；SSH 工作台截图由 `tests/ssh-workspace-shot.mjs` 在无头 Edge 中驱动**共享生产前端**、注入隔离演示宿主产生。不得用旧版截图、手绘示意图或未接入生产代码的原型截图冒充新版本。
2. 功能、文案或主题可见变化后运行 `npm run test:shots`（Windows 需本机 Edge；必要时把 Node 加入 PATH）。逐张目视检查关键元素、文案、语言与信息量，禁止将真实设备地址、账号或凭据带入文档截图。
3. 确认截图后运行 `npm run release:manifest` 重写 [docs/screenshot-manifest.json](docs/screenshot-manifest.json)。清单校验每个 README 引用截图的 SHA-256 与 PNG 尺寸；截图改了却没更新清单会被门禁拦下。

## 提交、构建与线上核验

1. 先跑 `npm run release:check`。本地至少运行 Node 核心、正式前端、SSH 截图脚本、原型 UI 与 Windows 原生测试；Linux 后端在 WSL/Linux 中运行 `python3 -m unittest discover -s tests -v`。不提交测试临时输出、未使用的调试脚本或凭据。
2. 提交并推送到 `main` 后，由 [build.yml](.github/workflows/build.yml) 运行 Linux/Windows 测试、发布门禁、构建 `RemoteHelper.exe` 与 `RemoteHelper-linux-x64.tar.gz`，再据 `docs/release-notes.md` 发布。禁止把 Release 正文重新内联到工作流而绕过门禁。
3. 用 GitHub REST API 与 Actions 结果确认目标提交、`vX.Y.Z` Release、正文、仓库描述及两个平台产物的名称/大小，核对下载后的 SHA-256。流水线失败则修复并重跑，不宣称已发布。
4. 真机验证只操作明确授权的设备；不默认凭据，不扫描/切换其它 ADB 设备，不擅自重启或改写锁屏、显示和系统配置。报告必须区分自动化替身、真实后端、真实 GUI 与尚未验收的边界。

## 跨平台契约与回归分层

1. 交付到 SSH/Linux 目标的脚本文本必须经 [RemoteScript.cs](src/RemoteHelper/RemoteScript.cs) 规范化与编码，不在功能代码中自行拼 Base64、替换换行或直接信任 raw string literal。共享脚本仍以 `shared/` 为唯一源码；Windows/Linux 生成物由 `linux/tests/test_script_boundaries.py` 与原生边界测试核对。生成器的 Windows 载荷使用 ASCII Base64，不得恢复为依赖检出换行的裸多行脚本常量。
2. 修复缺陷时同时选择其边界层与相邻调用者的回归：例如脚本传输变更至少验证 CR/LF/CRLF、实际生成物和至少一个真实执行入口；仅证明某台机器本地源文件可运行不足以发布。不要把测试夹具的伪失败当成产品失败，也不要通过删除用例绕过。
3. CI 必须保留测试失败即阻断发布的规则；硬件只能在明确授权且网络可达时做可选真机验证，不能以跳过或伪造真机结果为通过。常规套件应离线、确定性运行；带凭据的 opt-in 用例不记录秘密，并核对唯一授权的目标。
