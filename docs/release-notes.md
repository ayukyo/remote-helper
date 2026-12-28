**Remote Helper v1.14.2**
- **修复设备卡片名称显示不完整**：此前设备名称只能显示一行，右侧六个操作图标占用较多宽度，较长或稍宽的中英文名称会被省略号截断。现在名称使用标题区完整宽度并自动换行，操作图标移到名称下方右侧，与分组标签同一行；标签较多时同样可以换行，不再挤占名称。
- **两平台同时生效**：修复位于 Windows 与 Linux 共用的生产界面，按钮位置、点击功能、快捷键与无障碍名称保持兼容。不修改已有连接记录、密码、远程服务或设备设置，不需要重新保存凭据。
- **回归验证**：正式前端 45 项通过；新增用例在 1406、760、720 三种窗口宽度及中英文界面下，以短名称、长中英文名称和连续无空格名称检查文字完整换行、工具条不遮挡名称与标签、按钮保持可点击尺寸。其他平台回归与验证边界见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
