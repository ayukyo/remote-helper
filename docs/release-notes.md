**Remote Helper v1.22.0**

- **加密凭据备份**：侧栏底部「加密凭据备份」使用独立口令（12–1024 个字符，不保存）保护连接基本信息、自动准备开关、密码、SSH 私钥及私钥口令。采用 PBKDF2-HMAC-SHA256（600000 次）与 AES-256-GCM，每次导出生成新的随机盐值和随机数，得到可复制的 JSON 密文。口令丢失后无法找回；备份不包含跳板机、端口转发、已固定的主机指纹或历史。
- **先预览，再只增恢复**：粘贴密文后先「校验并预览」，再「确认恢复」。恢复只新增本机缺少的目标，按连接类型、主机与端口跳过已有项，不覆盖现有凭据或设置，不删除记录；错误口令、受损密文或任一无效项不会写入。恢复后凭据由本机 DPAPI 或 Linux vault 加密保存，不通过公开接口回显。Windows 另修复无凭据配置导入丢失非默认端口的问题。
- **验证与范围**：Windows 原生后台 112 项、正式生产前端 59 项、共享核心 8 项通过；Linux 后端运行 175 项（174 项通过、1 项需显式目标的可选默认真机会话跳过）。加密与恢复以跨语言固定向量、隔离后端和自动化替身验证；本轮无新的真机操作、人工跨机器恢复或 Linux GTK 人工验收。SFTP 大文件新增强与 RDP 每连接选项不在本版范围。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
