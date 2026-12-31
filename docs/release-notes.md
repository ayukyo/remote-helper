**Remote Helper v1.25.0**

- **RK3576 USB ADB 终端与文件工作台**：RK 卡片新增「终端」入口，无需 SSH/SFTP 或在设备上安装新组件。复用原生工作台界面，在 ADB 强制 PTY 中提供交互终端；以 `/userdata` 起始目录浏览、建目录、重命名、删除及上传下载普通文件。共享同一 ADB 连接路径，不启动监听端口。
- **可靠传输**：可选整文件 SHA-256 校验（默认关闭），push/pull 先写入同目录隐藏暂存文件，完整写入并按需校验不一致则不替换目标；取消或断开时终止 ADB 子进程并清理暂存。ADB 是 USB 调试通道，不提供 SSH/SFTP 加密。当前不支持目录打包/解压、目录下载、断点续传或终端动态重设尺寸；SFTP 既有流程不变。
- **兼容与验证**：Windows 原生后台 115 项、正式生产前端 60 项、共享核心 8 项通过；新增 Windows 真机探测在授权 RK3576 经内置 ADB 完成目录、上传/下载 1 MiB+37 字节、SHA-256、重复目标拒绝、终端和递归清理。Linux ADB 列表经真机验证；跨平台桌面人工终端/全流程及 .50 回归尚无本轮新增证据，见验证边界。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
