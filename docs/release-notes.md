**Remote Helper v1.27.0**

- **Orin 也只要选一个 Wi‑Fi**：保存了用户名和密码的 Ubuntu RDP 连接，现在可以直接点「Wi‑Fi」。保持 NVIDIA USB 网卡连接，弹窗会通过 USB SSH 查看无线网络；已保存的网络直接点「连接」，新网络只输入一次密码。成功后显示新的局域网 IPv4，同时检查 SSH 端口与 TCP 可达性，不必先知道 Orin 的 IP。配网不会自动改写连接地址，也不会自动开启 SSH。
- **沿用 RK 的简单流程**：与 RK 共用同一个界面和弹窗节奏，不增加独立页面或安装板端软件。复用已保存的 RDP 登录账号和密码执行 SSH 与 sudo，设备需运行 NetworkManager、提供 `nmcli`；Linux 桌面需安装 `python3-paramiko`。只列出 WPA/WPA2 个人网络。Wi‑Fi 密码仅传给本次设备操作，不写入本机记录、日志或浏览器存储；登录失败、保存失败或无法获取 IPv4 时不会误报成功，失败会尝试恢复原网络并提示结果。
- **自动化与验证边界**：Windows 原生后台 132 项、正式生产前端 62 项、共享核心 8 项通过；Linux/WSL 后端运行 214 项，213 项通过、1 项需显式目标的可选真机会话默认跳过。覆盖探测、串行、凭据不落日志、密码校验、WPA/WPA2 支持、关联与 DHCP、回滚、SSH 检查、简洁弹窗、双语和紧凑布局。没有新增真实 Orin 配网、原生 GTK 人工验收或已发布安装包端到端测试；自动回滚为尽力尝试，如果原网络已经中断或恢复失败会明确提示。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
