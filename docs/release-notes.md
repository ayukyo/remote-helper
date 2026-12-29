**Remote Helper v1.15.0**
- **SFTP 右键操作与文件夹传输**：文件区保留「上传」，其余操作集中到具体文件或文件夹的右键菜单（也支持菜单键 / Shift+F10），空白处不弹出。可下载单个文件或整个文件夹、新建目录、重命名、删除，并新增 ZIP、TAR、TAR.GZ 压缩与解压；同名归档不会被静默覆盖，解压到新建的不重名子目录。压缩包不加密，对路径穿越、链接、重复条目和异常大小设有防护；操作显示阶段和进度，支持取消与清理未完成内容。Windows 与 Linux 共用界面，两端后端分别实现。
- **USB 设备探索与远程连接修正**：NVIDIA Jetson USB 网卡只提供直连地址时，不再把它当作可用的局域网 RDP 地址；可通过显式输入该设备临时 SSH 凭据经 USB 读取可用局域网 IPv4，再预填创建卡片，临时密码不保存到卡片。修正休眠/副屏最大化窗口位置、RDP 锁屏解锁对已知 NVIDIA `.xsessionrc` 的 shell 兼容性问题，并让部分后台信息读取不阻塞工作台界面。
- **验证与边界**：Windows 原生默认 91 项、正式前端 50 项（新增 3 项 LAN 读取与凭据不落卡回归）、共享核心 8 项、Linux 后端 144 项（1 项可选真机会话默认跳过）和共享工作台截图脚本通过。真机验证仅针对用户授权的 Jetson 设备；Linux 真实 GTK / 归档窗口、RDP 兼容改写与所有设备固件仍未逐机人工验收，详见验证记录。已安装旧版的用户请重新下载本版。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
