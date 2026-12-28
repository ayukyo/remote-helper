**Remote Helper v1.14.3**
- **修复全屏或拉高窗口后无法查看最后一张卡片**：用户反馈窗口最大化后，最后一行内容被裁切且主区不能滚动。本版让原生无边框窗口的主区始终可独立纵向滚动，可将最后一行卡片与底栏完整滚入视野；此前的卡片长名称换行和操作按钮布局不变，连接、凭据、远程设置及 SSH/SFTP 操作均未修改。
- **回归验证与边界**：正式生产前端全部回归通过，新增 1366×1000 原生最大化场景覆盖初始可见范围、滚动到底以及末行与底栏位置，并核对主区滚动与页面整体不溢出；Windows/Linux 其余回归与验证边界见验证记录。本补丁未对真机执行操作。已安装旧版的用户请重新下载本版。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
