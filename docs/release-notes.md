**Remote Helper v1.21.0**

- **多设备只读总览**：侧栏底部新增「设备总览」，逐台复用已有只读连接诊断，最多同时检查 4 台设备，汇总正常、需关注、异常、未完成与失败数量。可逐条查看每项检查与本次完整明细，或重新探测；单台失败不阻塞其他设备。总览不登录远端、不修改连接设置或诊断历史，关闭后停止启动排队中的后续检查。
- **边界明确**：总览只调用既有诊断接口，不代表桌面会话、文件传输或真实巡检结果。上一版的跨平台无凭据配置迁移仍为明文连接清单，不包含密码、私钥或口令；加密凭据备份、SFTP 大文件增强与 RDP 每连接选项不在本版范围。
- **验证与范围**：Windows 原生后台 110 项、正式生产前端 58 项通过，共享核心与旧版原型回归通过；Linux 后端运行 173 项（172 项通过、1 项需显式目标的可选默认真机会话跳过）。总览以无头浏览器、隔离演示数据和自动化替身验证并发、容错、缓存明细、重试与取消；本轮无新的真机操作、原生 GTK 人工验收或人工多设备巡检。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
