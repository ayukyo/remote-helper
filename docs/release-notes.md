**Remote Helper v1.20.0**

- **无凭据配置迁移**：侧栏底部新增「配置迁移」。选择「读取无密配置」可把当前连接清单读入文本框并一键复制；在另一台电脑或另一平台粘贴后导入，只新增缺失的连接。配置只含连接类型、别名、主机、端口、用户名、分组和置顶标记，不读取或导出密码、私钥、口令、密文字段、主机指纹、跳板机引用、本地转发、自动准备开关或运行历史。
- **导入安全边界**：要求正确的格式与版本，整批最多 500 条且配置文本不超过 512 KiB；仅接受白名单字段，两端都明确拒绝真实密文字段名，不把被拒内容写入错误或日志。按连接类型、忽略大小写的目标和端口跳过已有项，不覆盖本机设置；任一条无效或保存失败时，沿用原配置且不保留新增项。导入后的连接需要重新填写凭据、按需开启自动准备，并重新确认目标主机信任；RK USB ADB/VNC 连接同样可迁移。
- **验证与范围**：Windows 原生后台 110 项通过，正式生产前端 57 项通过，Linux 后端运行 173 项（172 项通过、1 项需显式目标的可选默认真机会话跳过）。界面与后端使用隔离演示数据和自动化替身，未执行新的真机操作、原生 GTK 人工验收或人工跨机迁移。便携配置是明文连接清单，并非加密凭据备份；请通过可信方式传递。加密凭据备份、多设备只读总览、SFTP 大文件增强与 RDP 每连接选项不在本版范围。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
