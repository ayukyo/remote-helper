**Remote Helper v1.15.1**
- **新建文件夹移至文件工具栏**：SSH 工作台中，「新建文件夹」现在与「上传」位于文件区工具栏的同一行，靠右对齐，直接为当前目录创建。无需先选中文件，右键菜单只保留针对所点文件或文件夹的下载、重命名、压缩、解压和删除。Windows 与 Linux 共用此界面，中英文文案同步；传输期间按钮禁用，取消或结束后恢复。
- **保留的 SFTP 能力**：可递归下载文件夹并保留目录结构，创建、重命名、删除目录，以及压缩为 ZIP / TAR / TAR.GZ、解压到不重名的新子目录；归档有路径与大小安全限制，操作支持进度和取消，Windows 与 Linux 后端继续使用进程内归档。
- **验证与边界**：以无头 Edge 驱动共享生产前端，核对布局、中英文、禁用/恢复以及工具栏创建请求和取消行为，并更新演示截图。本补丁不改后端和连接协议，未对远程设备执行操作；完整回归与发布核验见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
