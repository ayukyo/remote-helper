**Remote Helper v1.26.0**

- **RK3576：插着 USB 就能配 Wi‑Fi**：在已保存的 RK 卡片上点「Wi‑Fi」，弹窗先显示当前网络；切换时选一个网络，新网络输入一次密码，点「连接」即可。已保存的网络无需再次输入。成功后显示新的 IPv4，并自动检查这台电脑能否经 SSH 连通新地址；没有显示 IP 或 SSH 未连通时不会误报成功。配网不需要先知道 RK 的 IP，也不会自动改你已保存的连接地址。
- **简单、可恢复**：只展示支持的 WPA/WPA2 个人网络；连接前保留原网络配置，保存、连接或获取 IP 失败时自动尝试恢复原网络。密码只在本次操作中经 USB 发给 RK，不保存到本机或连接记录。保持 USB 连接并等弹窗显示结果即可。该功能仅适用于已保存的 RK ADB 连接，不安装板端软件、不启用 SSH、不编辑固定 IP。
- **实现与验证边界**：Windows、Linux 共用一个界面，两端独立实现并经 ADB/系统命令替身测试（Windows 原生 124 项、正式 UI 61 项、核心 8 项；Linux 187 项、1 项可选真机会话跳过）。本轮没有真实 RK 的 Wi‑Fi 切换实测，也没有人工 GTK 验收；下一阶段再接入 Orin 的 NVIDIA USB SSH 配网。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
