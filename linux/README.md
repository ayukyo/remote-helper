# Remote Helper Linux 原生客户端

Linux 版与 Windows 版共用工作台界面、地址解析和后端 JSON 契约，但直接使用系统 **GTK 3 + WebKit2GTK + FreeRDP**，不是把 Windows EXE 放进兼容层。它有自己的本机记录格式，不能直接读取 Windows 的 DPAPI 记录，也不会改动 Windows 数据。

> 当前 Linux 客户端版本为 1.25.0，与 Windows 共用默认简体中文、可即时切换的 English 界面。1.24.0 为 SSH 工作台单文件上传和下载新增默认关闭的可选 SHA-256 校验：写入暂存后、发布前比较两端摘要，不一致保留目标并报告错误；未勾选或旧请求保持原流程，文件夹与归档不新增逐文件校验，不提供断点续传。偏好保存在当前工作台本机，不写入连接记录或备份；两端自动化与传输替身回归覆盖成功/失败与清理，未新增真机操作或人工 GTK/大文件验收。1.23.0 为每张标准 RDP 连接新增可保存的远程显示选项：默认（保持原有 FreeRDP 1280 × 800）、固定 1280 × 800 / 1600 × 900 / 1920 × 1080、或全屏；全屏时可勾选「使用全部显示器」。固定尺寸使用 `/size:宽x高`，全屏与多显示器分别使用 `/f` 与 `/multimon`；设置只影响下一次连接或自动准备后启动的原生 FreeRDP 客户端，RK 远程桌面、默认显示行为、凭据与其他 SSH/配置功能保持不变。1.22.0 新增「加密凭据备份」：侧栏底部用独立口令将连接基本信息、自动准备开关、密码、SSH 私钥及私钥口令封装为 PBKDF2-HMAC-SHA256（600000 次）与 AES-256-GCM 保护的 JSON 密文；口令不保存且丢失不可找回，备份不含跳板机、端口转发、已固定的主机指纹或历史。粘贴密文后先校验预览、再确认恢复；只新增本机缺少的目标，不覆盖已有凭据、设置或删除记录，失败不改动现有记录。信封格式与 Windows 一致，本轮以固定跨语言向量和两端各自的隔离恢复回归验证，未做人工跨机传输验收。1.21.0 增加「设备总览」，对当前连接清单逐台发起已有只读诊断，最多同时检查 4 台；单台失败不影响其余结果，关闭后停止领取后续设备，不修改记录、设置或远端。1.20.0 增加与 Windows 互通的无凭据配置迁移：侧栏底部「配置迁移」复制的是连接清单，不包含密码、私钥、口令、指纹或平台专属设置；粘贴导入只新增并按类型、主机和端口跳过已有项，失败整批回滚。1.19.0 为 SSH 工作台增加最多 16 条命名本地端口转发模板，只监听 `127.0.0.1`，经已认证 SSH 连接转发；1.18.0 增加最多 8 台有序跳板机；1.17.0 增加独立私钥登录；1.16.0 增加只读连接诊断与脱敏报告。此前版本还支持正式版更新检查、USB 设备探索、按需自动准备常规 Ubuntu 与固定基线 Orin NX/Nano 无屏桌面，以及 RK 板卡的 USB ADB/VNC 预览。便携归档由本仓库的 Linux 测试与打包脚本生成，随正式版 GitHub Release 一同发布。

> 1.25.0 为 RK 连接的 USB ADB 工作台新增终端与普通文件上传下载：Linux 原生客户端调用系统 ADB，通过 `adb shell`、`adb push`、`adb pull` 与远端 `sha256sum` 工作，不需要设备运行 SSH/SFTP；支持可选整文件校验、暂存发布和取消清理。压缩/解压与文件夹打包未开放，ADB 通道不提供 SSH 加密。Windows 与 Linux 共用界面，真机证据分别见验证记录。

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

SSH 工作台的跳板机入口位于连接表单默认折叠的「SSH 密钥与跳板机」区。可依次从已保存的标准 RDP 连接中选择最多 8 台跳板机，用上移、下移、移除调整顺序；每条被引用连接分别使用其保存的密码或私钥，并固定核验各自主机指纹。SSH 终端与 SFTP 经这些跳板机的 `direct-tcpip` 隧道转发，RDP 仍直接连接目标。跳板引用不会递归应用其他记录中的跳板设置；仍被引用的记录不能删除。Windows 客户端不提供该入口，打开含旧引用的记录时会明确提示不支持；需要关闭会话后改用 Linux 或先移除引用。

本地端口转发位于同一高级区内的「本地端口转发」，默认收起。每条模板包含名称、本机端口、目标设备可访问的远端地址与远端端口，最多 16 条，名称与本机端口分别不能重复。打开 SSH 工作台时会为每条模板监听 `127.0.0.1:<本机端口>`，不会绑定 `0.0.0.0` 或其他网卡；例如远端地址 `127.0.0.1` 的 `8000` 代表**目标设备自己**的 8000 端口，不是运行客户端的电脑。配置了跳板机时，转发的目标仍由最终登录的远端设备解析并访问。所有模板随工作台打开而启动、随工作台关闭而停止；任一监听端口被占用会使本次工作台报告失败并清理已启动的监听，不会只启用其中一部分。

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
- **SSH 终端与文件互传**：保存了用户名和密码或 SSH 私钥的标准连接卡片提供「SSH」入口。独立工作台左侧是终端，右侧是 SFTP 文件区，可拖动分隔条、调整终端行列、清屏、浏览/跳转目录、上传、下载、新建、重命名和删除；删除非空目录需确认。上传/下载通过随机命名的临时文件完成后再发布，支持进度和取消；远端同名上传会被拒绝，下载成功时以完整内容替换目标。单个文件可选择在发布前比较两端 SHA-256，默认关闭；不一致时保留目标并报告错误，文件夹和归档不新增此校验。连接表单可导入 PEM / OpenSSH 私钥（RSA、ECDSA、Ed25519）与可选口令；配置私钥后终端和 SFTP 仅用密钥认证，可在只保存用户名与私钥时使用，RDP 与自动准备仍使用上方密码。密码、私钥和口令只由本机后台解密用于建立会话，不返回前端或出现在终端命令行；首次信任的主机指纹保存在数据目录 `ssh_host_keys.json`（权限 `0600`），之后变化即拒绝。详细边界见仓库根的 README。
- **只读连接诊断**：卡片可查看凭据、自动准备、RDP 与 SSH 的状态和建议；本机历史保存直接连接、自动准备与 ADB 的尝试结果、固定错误码及耗时（每条记录最多 10 条），显式导出脱敏 Markdown 报告到本机 `diagnostics` 子目录。不登录远端、不改配置、不自动上传。
- **普通连接支持不保存密码**：已保存密码时仅经 `stdin` 交给 FreeRDP，不出现在命令行；未保存密码时不启用 `/from-stdin:force`，由 FreeRDP 在登录时询问。参数包括 `/cert:tofu`（首次使用即信任远程证书），因此与 Windows `mstsc.exe` 的证书交互不同。
- 保存的密码、SSH 私钥与私钥口令在 Linux 数据目录以 AES-256-GCM 密文保存；前端和公开 API 只返回 `hasPassword`、`hasSshKey` 与 `hasSshKeyPassphrase` 等布尔状态，命令回显不含敏感值。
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

Linux 单元测试覆盖本机 API 鉴权、记录 CRUD 与撤销、无凭据配置白名单导入导出与整批回滚、可选密码普通连接、自动准备输入约束、只读能力体检与准备计划、未知能力与受保护基线的阻断、固定 Release 元数据校验与只读更新检查、主机指纹固定、准备任务与脚本边界、Jetson 无屏基线检测与拒绝分支、FreeRDP 与保险库。还覆盖 RK USB ADB/VNC、USB 设备探索、SSH 私钥认证、有序跳板机、仅回环本机转发、终端及 SFTP 传输与归档清理，单文件可选 SHA-256 校验的成功、旧请求兼容、错误摘要拒绝与暂存清理，以及 RDP 远程显示选项保存与 FreeRDP 尺寸、全屏、多显示器命令参数。当前全套 179 项运行，178 项通过，1 项需显式目标的可选真机会话默认跳过。更新测试只使用网络/系统 opener 替身；真实 GTK 窗口人工验收与硬件行为仍需独立验证，不把契约回归当作真机验收。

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
