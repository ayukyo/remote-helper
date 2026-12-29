**Remote Helper v1.15.3**
- **修复自动准备成功后连接卡住**：Windows 客户端准备完远程桌面后，原先仍持有连接记录锁去写本机凭据并启动 `mstsc.exe`；启动须回到界面线程，而界面正在等待同一把锁查询准备进度，最终卡在「正在连接设备并检查环境」直到关闭窗口。现在后台先取得连接快照，再在锁外执行凭据写入和原生客户端启动，完成后重新核对记录并保存结果。真实设备实测已从工作台启动 `mstsc.exe` 并登录显示桌面。
- **保留安全边界**：失败不误记连接成功，旧已部署凭据不误删；记录在启动期间被修改时不会保存过期的启动结果。首次连接仍由 Windows 原生客户端显示自签名 RDP 证书确认，本工具不自动信任证书或关闭 TLS 校验。
- **验证与范围**：Windows 原生默认 93 项、正式前端 50 项、共享核心 8 项、早期原型 3 项与 Linux 后端 145 项（1 项可选真机会话默认跳过）通过。授权真机实测仅在获准的一台 Jetson Orin Nano 上执行；未改远端配置，Linux 后端未做行为修改。修复、实测日志依据与发布证据见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
