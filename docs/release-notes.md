**Remote Helper v1.23.0**

- **每连接 RDP 远程显示选项**：标准 RDP 连接表单新增「远程显示」，可为每张卡片保存默认（跟随客户端）、1280 × 800、1600 × 900、1920 × 1080 或全屏；全屏时可勾选「使用全部显示器」。设置随记录保存并在下一次连接及自动准备完成后的客户端启动中生效，仅保存修改不会主动连接。旧记录与未设置的新记录保持原有默认显示行为；RK 远程桌面与其他连接类型不显示这些选项。
- **原生客户端映射**：Windows `mstsc.exe` 使用 `/w:宽 /h:高`、`/f` 与 `/multimon`；Linux FreeRDP 使用 `/size:宽x高`、`/f` 与 `/multimon`。默认模式在 Windows 不附加尺寸或全屏参数，在 Linux 保持 1280 × 800。非全屏时会丢弃多显示器标记；这些是客户端显示参数，不修改远端系统显示配置。
- **验证与范围**：Windows 原生后台 114 项、正式生产前端 60 项、共享核心 8 项通过；Linux 后端运行 177 项（176 项通过、1 项需显式目标的可选默认真机会话跳过）。覆盖选项保存与旧记录默认值、双端命令参数、全屏与多显示器互斥、编辑回显、紧凑表单和中英文界面；紧凑表单间距调整避免弹窗底部按钮产生页面滚动。未新增真机连接、多显示器人工布局验收或 Linux GTK 人工验收。SFTP 大文件可靠性和可选校验增强不在本版范围。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
