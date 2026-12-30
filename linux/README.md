# Remote Helper Linux 原生客户端

Linux 版与 Windows 版共用工作台界面、地址解析和后端 JSON 契约，但直接使用系统 **GTK 3 + WebKit2GTK + FreeRDP**，不是把 Windows EXE 放进兼容层。它有自己的本机记录格式，不能直接读取 Windows 的 DPAPI 记录，也不会改动 Windows 数据。

> 当前 Linux 客户端版本为 1.15.5，与 Windows 共用默认简体中文、可即时切换的 English 界面。1.15.5 同步修正 HDMI 热拔出后的物理连接判断：原厂布局下内核连接器可能仍报告 `connected`，但 Xorg/RandR 已无实际输出；检测仅在内核报告有连接且布局未受本工具管理时，以成功的 RandR 查询核实，受管布局与查询失败保留原判断，避免无屏时误报有屏并阻断虚拟显示准备。Linux 后端与生成脚本有自动化覆盖，本轮真机仍来自 Windows 生产编排，不代表 Linux 原生界面已在设备执行端到端验收。1.15.4 同步实体显示器接入后的自动显示恢复：检测到物理显示连接且当前 Xorg 或桌面布局仍由本工具管理时，恢复原厂备份并确认实体输出，不覆盖自定义配置；Linux 后端与生成脚本有自动化覆盖，真机实测来自 Windows 生产编排，不代表 Linux 原生界面已在 Nano 真机验收。1.15.3 修复 Windows 自动准备成功后的连接启动死锁，Linux 后端随版本号同步。1.15.2 将 `Jetson Orin Nano` 纳入与 NX 相同的受管 GNOME 42 / Xorg 无屏准备分支，修复开机解锁组件的 D-Bus 就绪竞态，并只升级精确匹配的旧受管文件；持久性实测来自 Windows 生产编排，Linux 端有共同生成的脚本与后端回归，不代表 Linux 原生界面已在 Nano 真机验收。1.15.1 把「新建文件夹」放在文件区工具栏最右，与左侧「上传」同一行、直接为当前目录创建；右键菜单只保留下载、重命名、压缩、解压、删除等针对具体条目的操作。1.15.0 支持文件夹递归下载、ZIP/TAR/TAR.GZ 压缩与解压到新子目录；Windows 与 Linux 的可用范围、归档限制及验证边界见根目录说明和验证记录。支持启动自动检查正式版更新：有新版本才在主页侧栏显示提醒，点击由系统浏览器打开本机校验后的 Release 页面，不自动下载或安装；「关于」只保留版本与项目信息。可在工作台点击「探索 USB 设备」查找已连接的 RK3576（ADB 序列号）和 Jetson Orin USB 网络设备（RDP 地址），查看是否已有卡片并预填创建；只识别支持的 USB 设备，需先在本机配置 USB 网络或 adb 权限。支持只读「远程桌面体检」与按需自动准备常规 Ubuntu GNOME 桌面和固定基线内的 Jetson Orin NX / Nano / GNOME 42 / Xorg 无屏桌面；体检不修改设备，未知能力、受保护基线与无法自动修复的问题会阻断准备。Jetson AGX Thor（已在 Windows 侧核验 Ubuntu 24.04 / GNOME Remote Desktop 46 / Xorg）作为常规 GNOME 目标单独识别，不进入 Orin NX 无屏分支，也不修改 GDM、Xorg、显示布局或登录密钥环。还可通过 USB ADB 连接 RK 板卡，在应用内 VNC 窗口中直接使用鼠标与键盘操作远程桌面。便携归档由本仓库的 Linux 测试与打包脚本生成，随正式版 GitHub Release 一同发布；Linux 的 Thor 回归目前为单元测试替身，未在真机执行 Linux 客户端端到端验证。1.14.0 新增只读「设备信息」快照：标准连接经 SSH 使用已保存凭据读取，失败时仅尝试同一地址的 ADB，RK 卡片经其 ADB 序列号读取；不安装软件、不重启、不修改设备。标准 RDP 连接保存了密码且目标是 Ubuntu GNOME X11 锁屏界面时，启动 FreeRDP 前会先经 SSH 尽力解锁桌面（Wayland、SSH 不可达或解锁失败时安静跳过）；SSH 工作台、远端截图与重启等原有功能不变。1.13.0 增加共用前端的 SSH 工作台：标准连接保存用户名和密码后，可同时使用交互式终端与 SFTP 文件互传；Linux 后端使用真实的 paramiko/Python 会话。1.12.2 精简「关于」弹窗，移除重复的更新入口，保留侧栏新版本提醒。1.12.1 修复 Windows 与 Linux 的 RK USB 远端截图：经 ADB 临时转发读取已有 Weston VNC 的当前画面，结束后清理转发；Linux 的新截图路径以自动化替身验证为主。1.12.0 为 RDP 与 RK 卡片增加远端截图和需明确确认的重启，截图保存本机 `screenshots` 子目录，重启请求不自动重试。1.11.2 的圆角外壳与胶囊滚动条来自共用 Web 界面；Windows 另外使用原生圆角裁切，Linux 保留桌面环境自身的窗口边框。

## 运行条件

以 Ubuntu 22.04 / 24.04 x86_64 桌面为目标；已在 Ubuntu 22.04 的 WSLg 环境实际运行。

```bash
# Ubuntu 22.04
sudo apt install python3 python3-gi gir1.2-gtk-3.0 gir1.2-webkit2-4.0 freerdp2-x11
# Ubuntu 24.04（WebKit 4.1 与 FreeRDP 3）
sudo apt install python3 python3-gi gir1.2-gtk-3.0 gir1.2-webkit2-4.1 freerdp3-x11
# SSH 工作台与“自动准备远程桌面”的 SSH 路径需要
sudo apt install python3-paramiko
```

需要 X11 或 Wayland 图形会话；WSLg 可直接使用。在 Wayland 会话和 WSLg 中直接运行 `./remote-helper`，GTK 会优先选择原生 Wayland 后端，窗口按系统缩放渲染，高 DPI 下文字和图标保持清晰；外部脚本若强制设置 `GDK_BACKEND=x11`，WSLg 会把整窗放大而显得模糊，遇到这种情况去掉该变量（`env -u GDK_BACKEND ./remote-helper`）。连接后的远程桌面由系统 FreeRDP（`xfreerdp`）单独开窗。系统 Secret Service 密钥环可用时使用它保护本机主密钥；不可用或未运行密钥环服务时，回退到数据目录内权限 `0600` 的私有主密钥文件加 AES-256-GCM。后者只提供当前 Linux 用户权限边界，不等同于 Windows DPAPI。可通过 `REMOTE_HELPER_VAULT=file` 或 `secret:...` 明确选择模式，详见 `vault.py`。RK USB ADB 远程桌面随包携带 `platform-tools` 的 `adb`；若系统 ADB 版本与服务端冲突可自行替换打包的 ADB。设备需已开启 USB 调试并授权本机指纹，RK 端需已运行带 VNC 后端的 Weston（例如默认的 5900 端口、1920×1080 虚拟输出）。本工具不修改 RK 端 Weston 配置，也不支持任意串口或网络 ADB。

## 从本地构建包安装或直接运行

```bash
tar -xzf RemoteHelper-linux-x64.tar.gz
cd RemoteHelper-linux
./install.sh                 # 默认安装到 ~/.local，不修改现有连接记录
remote-helper                # 若 ~/.local/bin 已在 PATH；也可用 ~/.local/bin/remote-helper
```

安装脚本复制应用到 `~/.local/lib/remote-helper`，创建 `~/.local/bin/remote-helper` 入口，并写入当前用户的应用菜单项与蓝底指针应用图标。菜单图标与 Windows 版共用同一份矢量母版；它不会调用 `sudo`，不会安装系统软件包。`./install.sh --prefix /绝对路径` 可更改当前用户安装前缀。更新时重跑脚本即可；旧应用目录被原子替换，连接记录与密钥位于独立数据目录，不随之删除。

也可以完全不安装，在解压后的目录执行 `./remote-helper`。需要从源码重新构建分发包时，在 Linux 或 WSL 中运行：

```bash
cd linux
python3 tools/build_release.py      # 输出 linux/dist/RemoteHelper-linux-x64.tar.gz
```

归档显式记录启动器、安装脚本与远端脚本的权限，避免在 Windows NTFS 上打包时丢失可执行位。手动卸载默认安装：删除 `~/.local/lib/remote-helper`、`~/.local/bin/remote-helper`、`~/.local/share/applications/remote-helper.desktop` 与 `~/.local/share/icons/hicolor/scalable/apps/remote-helper.svg`；需要同时清除连接记录时自行删除单独的 `~/.local/share/remote-helper` 数据目录。

## 已实现的行为

- 工作台与 Windows 共用前端：卡片、搜索、分组、置顶、快捷格式化、编辑、删除与撤销、平台切换。
- 本机后端在同一个 Python 进程内被 WebKitGTK 调用，使用随机会话令牌；不启动 HTTP 服务，不监听端口。
- **RK 远程桌面（USB ADB · 内置 VNC）**：新增连接时选择「RK 远程桌面」，填写 ADB 序列号即可。连接时先校验设备状态，再动态转发到设备的 VNC 端口（默认 5900），在内置窗口中显示画面并传递鼠标与键盘输入；关闭远程桌面会移除本次转发。该路径使用仅绑定 `127.0.0.1` 的临时 VNC/WebSocket 桥接端口（随机端口、随机令牌、校验会话 Origin），与主工作台 API 的进程内桥接分开；不需要在 RK 上安装任何客户端，也不依赖系统 VNC Viewer。
- **SSH 终端与文件互传**：保存了用户名和密码的标准连接卡片提供「SSH」入口。独立工作台左侧是终端，右侧是 SFTP 文件区，可拖动分隔条、调整终端行列、清屏、浏览/跳转目录、上传、下载、新建、重命名和删除；删除非空目录需确认。上传/下载通过随机命名的临时文件完成后再发布，支持进度和取消；远端同名上传会被拒绝，下载成功时以完整内容替换目标。密码只由本机后台用于建立会话，不返回前端或出现在终端命令行；首次信任的主机指纹保存在数据目录 `ssh_host_keys.json`（权限 `0600`），之后变化即拒绝。详细边界见仓库根的 README。
- **普通连接支持不保存密码**：已保存密码时仅经 `stdin` 交给 FreeRDP，不出现在命令行；未保存密码时不启用 `/from-stdin:force`，由 FreeRDP 在登录时询问。参数包括 `/cert:tofu`（首次使用即信任远程证书），因此与 Windows `mstsc.exe` 的证书交互不同。
- 保存密码在 Linux 数据目录以 AES-256-GCM 密文保存；前端和公开 API 只返回 `hasPassword`，命令回显不含密码。
- 启动时按主显示工作区的 2/3 选择窗口外框并居中，小屏按可用空间收缩。工作台在较矮窗口中保持底栏可见，启动命令提示分行显示，不挤压标题。窗口最大化或拉高后，工作台主区可独立纵向滚动查看最后一行卡片与底栏，侧栏保持可见。
- 默认数据目录 `~/.local/share/remote-helper`，可用 `REMOTE_HELPER_DATA_DIR` 指定隔离目录；界面资源可用 `REMOTE_HELPER_UI_DIR` 指定。

## “自动准备远程桌面”的边界

连接表单中的该选项**默认关闭**，仅在明确勾选时运行。Linux 版与 Windows 版使用同一份远端脚本和 `shared/provisioning/policy.json` 能力判定规则；常规路径使用 `detect.sh`、`install.sh`、`configure.sh`、`credentials.sh`、`start.sh`，固定基线内的 Jetson 无屏路径另使用显示与密钥环准备脚本。提取的脚本须与 Windows 来源一致，并由 `tools/extract_scripts.py --check` 校验。

| 阶段 | 行为 |
| --- | --- |
| 输入约束 | 必须保存设备用户名和密码，端口必须为 3389；密码不能包含换行符或 NUL。只保存普通连接时密码仍可留空。 |
| 体检与准备前 | 体检要求已保存用户名和密码且端口为 3389；只读查询远端系统、桌面会话、远程桌面服务、显示与登录密钥环，给出能力状态、准备动作与警告，不安装、不写入、不重启服务。自动准备先依据体检结果选择动作；未知能力、受保护基线或无法自动修复的缺失在修改前停止。 |
| SSH 入口 | 端口 22，密码认证；主机密钥采用首次信任并固定，变化即拒绝。 |
| 常规桌面 | 目标需为 Ubuntu 22.04 / 24.04 且该账号有活跃 GNOME 会话；缺组件时 apt 安装 `gnome-remote-desktop`，启用 RDP、设置 TLS 与登录凭据并重启用户服务。 |
| Jetson 无屏基线 | 仅对固定支持的原厂/受管基线生效：检测到 Jetson、GNOME Remote Desktop 主版本 42、Xorg 正在运行且没有可用显示输出时，在明确勾选自动准备并完成身份/版本/文件校验后，准备用户密钥环、虚拟显示、GDM 重启、RDP 默认登录凭据及 3389。其余 Jetson 无屏或自定义 Xorg 基线仍明确拒绝。 |

**自动准备会改变目标设备的软件包、显示配置、登录密钥环恢复组件和桌面凭据设置；仅在已授权且可恢复的设备上使用。** Jetson 无屏适配会在设备 `/etc/gnome-rdp/` 保留仅 root 可读的凭据副本，并启用开机解锁组件；其影响范围高于普通用户级 RDP 配置。部分写入脚本会保护已有未知配置，并在自身校验失败时清理自己创建的文件或恢复原文件；编排层尚未提供跨阶段的整体事务回滚，若先完成的阶段成功、后续阶段失败，需按错误提示与 `/var/backups/remote-helper/headless-gnome42` 中的受限备份处理，不能替代设备本身的可恢复性。3389 接受连接不等于能力已就绪：程序会按体检结果只运行计划选中的动作；远端能力满足后仍确认本机 3389 可达，网络不可达时提示排查而不重复修改设备。

常规 Ubuntu 自动准备由单元测试和替身覆盖编排、错误分类与脚本提取，**没有对真实常规 Ubuntu 设备执行端到端 apt 安装回归**。Jetson 无屏增强的 Windows 路径已完成包含重启持久性和 `mstsc.exe` 桌面显示的实机回归；Linux 路径另在 Orin NX Super / Ubuntu 22.04.5 / GNOME Remote Desktop 42.9 / Xorg 上，从受控恢复的原厂无屏基线由真实 `SshProvisioner` 完成全链路，确认虚拟显示 `DP-0 1920x1080`、密钥环恢复、用户 RDP 服务与 3389 就绪，并由 WSL 中 FreeRDP 实际认证成功；再次准备正确跳过。该 Linux 真机回归由后端编排脚本执行，不等同于从 GTK 按钮点击的界面回归，也不代表其他镜像或板卡通过验证。

## 测试与验证层次

```bash
# Linux 后端与脚本契约，不需要 GTK、FreeRDP 或 paramiko 才能运行
cd linux
python3 -m unittest discover -s tests -v

# 共享前端与 Windows 原有回归在仓库根目录
npm run test:ui
node --test tests/remote-core.test.js
```

Linux 单元测试覆盖本机 API 鉴权、记录 CRUD 与撤销、可选密码普通连接、自动准备输入约束（含编辑时打开开关沿用旧密码的校验）、只读能力体检与准备计划、未知能力与受保护基线的阻断、按需动作选择、固定 Release 元数据校验与只读更新检查/打开页面、主机指纹固定、准备任务去重与回调、脚本提取一致性、Jetson 无屏基线检测/受管状态/复用与拒绝分支、FreeRDP 有无密码两种参数与立即退出错误、文件保险库防篡改，以及品牌矢量母版、多尺寸 ICO、便携归档中的图标与前端标记一致性。RK USB ADB 测试另行覆盖 ADB 状态分类与动态转发、失败清理、`adb forward --remove` 幂等、RK 记录契约、本机回环静态白名单、令牌/Origin 校验与 WebSocket/VNC 双向分片帧、拒绝与关闭；USB 探索测试覆盖只读 ADB/USB 网络识别、RK3576 与其他设备分类、NVIDIA 地址、RDP 可达性提示、重复卡片、鉴权拒绝不扫描、并发保存映射与慢扫描不阻塞记录接口。SSH 工作台单元测试覆盖凭据边界、连接与错误脱敏、终端尺寸与输入、主机指纹固定、目录浏览与新建、重命名、递归删除确认、受保护路径、上传/下载暂存、取消、失败与旧目标保留、并发传输拒绝及关闭；完整 110 项在当前 WSL 环境通过。更新测试只使用网络/系统 opener 替身，真实 GitHub API 与桌面浏览器需在目标环境验收。真实 USB 设备的自动枚举和 Windows 应用界面仍需独立实机验证，不把模拟设备契约当作硬件验收。真实 GTK 窗口内的 SSH 工作台与 RK 预览点击尚未做人工目视回归；当前仓库的 Windows 原生构建也共用同一前端与协议契约。另已在 WSL 中用未经模拟的 `PythonSshWorkspace` 对授权 Jetson 验证真实终端响应、上传与下载 SHA-256、重名拒绝、重命名和递归删除清理；这不等同于 Linux GTK 界面人工验收。Windows 前端回归另覆盖共享界面。

WSLg 手工回归覆盖真实 GTK 窗口、添加并保存带密码与不带密码记录、默认与调整后的窗口布局、启动命令提示和主机日志；已保存密码模式由运行中进程确认使用标准输入参数且命令行无密码，无密码分支的进程参数由单元测试确认。另在隔离数据目录装入两台实验设备的测试记录，通过 Linux 原生界面的连接按钮实际登录：一台通过 FreeRDP 窗口打开 GNOME 概览、启动文件管理器并进入主目录，另一台登录后显示远端桌面。凭据来自本机测试数据，未写入仓库、归档或测试截图；这些是单次手工回归，不替代其他发行版、证书提示或桌面环境的验收。系统 Secret Service 分支与真实常规 Ubuntu GNOME 自动准备不在已执行清单内；真实 Jetson 无屏自动准备的后端回归见上文。

## 源码结构

- `remote_helper/app.py`：GTK/WebKit2GTK 窗口、进程内桥接与导航限制；
- `remote_helper/backend.py`：记录与准备任务 API；
- `remote_helper/rdp.py`：FreeRDP 启动器与无密码交互分支；
- `remote_helper/vault.py`：系统密钥库/私有密钥文件与 AES-GCM；
- `remote_helper/provisioner.py`：SSH 自动准备编排、进度与失败分类、快照校验及端口就绪跳过；
- `remote_helper/headless.py`：固定 Jetson GNOME 42 / Xorg 无屏基线的检测解析、受管文件及脚本流程；
- `remote_helper/ssh_workspace.py`：独立 SSH/SFTP 工作台会话、终端尺寸与输入、受保护目录、暂存传输与取消；
- `remote_helper/scripts/`：由 `tools/extract_scripts.py --check` 校验与 Windows 来源一致的远端脚本；
- `tools/build_release.py`、`install.sh`、`remote-helper`、`packaging/`：构建、当前用户安装、入口与菜单资源。
