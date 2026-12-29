**Remote Helper v1.15.2**
- **修复 Orin Nano 自动准备不完整**：现在能识别与 NX 共用受管基线的 Jetson Orin Nano，自动准备会处理无屏显示、登录密钥环解锁、远程桌面服务与登录凭据，而不是把它当作普通 Ubuntu 主机跳过这些步骤。
- **修复重启后 RDP 凭据不可用**：开机解锁组件原先可能因 D-Bus 服务尚未就绪而退出，导致磁盘中的登录密钥环在重启后仍锁定。新组件等待主密钥环进程就绪，核对 D-Bus 持有者后再解锁；升级只替换精确匹配的旧受管文件，保留 root 专用的凭据副本与权限，失败时恢复备份，未知文件不覆盖。
- **验证与边界**：Windows 原生默认 92 项、正式前端 50 项、共享核心 8 项、早期原型 3 项与 Linux 后端 145 项（1 项可选真机会话默认跳过）通过。仅在获授权的测试设备上核对自动准备、重启后的解锁与 3389 监听，以及 FreeRDP NLA 认证；未据此宣称 Linux 原生界面或完整交互式桌面已人工验收。修复、恢复与发布证据见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
