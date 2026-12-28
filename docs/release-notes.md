**Remote Helper v1.14.0**
- **RDP 连接前自动解锁锁屏**：标准 RDP 连接保存了用户名和密码，且目标为 Ubuntu GNOME X11 锁屏界面时，Windows 与 Linux 客户端会先经 SSH 在本机锁屏界面输入密码解锁，再启动原生 RDP 客户端，解决空闲锁屏导致 GNOME Remote Desktop 拒绝建立会话的问题。Wayland、未保存密码、SSH 不可达或解锁失败时安静跳过并保持原流程，不修改设备锁屏或显示配置；密码只经 SSH 标准输入传递，日志仅记录结果标识。
- **只读设备信息**：卡片新增信息按钮，按需读取型号/板卡、系统与内核、架构、CPU、内存、存储、主机名、运行时间与网络地址等快照，仅在弹窗展示。标准 RDP 连接优先使用已保存凭据经 SSH 22 读取并固定比对主机密钥，仅在不可用时尝试同一地址的 ADB；RK 卡片使用已保存的 ADB 序列号。不安装软件、不重启、不修改远程设置、不写入连接记录。
- **SSH 工作台边界与窗口**：SSH/SFTP 入口仅适用于保存了用户名和密码的标准 RDP 连接，使用独立 SSH 22 会话与原生分栏窗口；RK 远程桌面（ADB/VNC）没有该入口。修正标题栏与八方向边缘缩放交互，新增真实生产前端的 SSH 工作台截图（隔离演示数据，非真实连接）。
- **发布流程**：发布说明改由受版本控制的 `docs/release-notes.md` 提供，新增 `scripts/release-gate.mjs` 发布前检查版本、文档、截图、仓库描述文本与工作流，并在仓库内写入持久发布规则 `AGENTS.md`。
- **验证**：Windows 原生默认 83 项、正式前端 44 项、Node 核心 8 项、Linux 后端 128 项通过；在授权的 Jetson 上验证了真实 X11 锁屏自动解锁路径、只读设备信息，以及 RDP/SSH/SFTP 与窗口交互。Linux 真实 GTK 窗口手工交互、Wayland 与其它发行版尚未逐一验收，边界见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
