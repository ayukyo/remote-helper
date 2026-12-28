**Remote Helper v1.14.2**
- **修复全屏或拉高窗口后无法查看最后一张卡片**：用户反馈窗口最大化后，末行内容被截断且主区不能滚动。本版让原生无边框窗口的主区始终可独立纵向滚动，将最后一行卡片与底栏完整滚入视野；侧栏、窗口控制、卡片操作和窄小窗口布局保持不变。
- **回归验证与边界**：正式生产前端 45 项通过，新增 1366×1000 原生最大化场景覆盖初始不可见、滚动到底及最后一行与底栏完整可见，并核对主区滚动与页面整体不溢出；其他跨平台回归由发布流水线复跑。本补丁仅调整窗口布局与前端回归，不改连接、凭据、远程设置或 SSH/SFTP 操作，未对真机执行操作。已安装旧版的用户请重新下载本版。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
