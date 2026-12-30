**Remote Helper v1.16.0**
- **新增只读连接诊断与脱敏报告**：每张 RDP 与 RK 卡片都可以查看凭据、自动准备及管理通道、RDP/SSH TCP 端口的状态、耗时与排查建议。报告只在点击后生成，不连接或修改远端，不准备桌面、不自动重试；加载、失败恢复与中英文界面均已覆盖。最近摘要仅保留在本机，显式点击才复制或导出不含完整地址、用户名、别名、密码、密文和令牌的 Markdown 报告，也可打开本机报告目录。
- **补充连接尝试历史**：本机按记录保留最多 10 条最近连接尝试，覆盖直接连接、自动准备与 ADB，记录成功或失败、固定错误码、阶段与耗时。历史写入失败不影响连接；保留记录锁释放后的启动顺序、原生 RDP 证书提示及自动准备的安全边界。
- **验证与范围**：Windows 原生默认 103 项、正式生产前端 51 项、共享核心 8 项、早期原型 3 项通过；Linux 后端 162 项中 161 项通过，1 项需显式目标的可选真机会话默认跳过。唯一授权的 Orin Nano 设备经生产 Windows 后端只读诊断，四项结果为 ok，并核对脱敏报告与日志；未修改远端配置或启动远程桌面。Linux GTK 界面未在真机执行端到端人工验收，详细证据与限制见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
