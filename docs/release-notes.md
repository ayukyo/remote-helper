**Remote Helper v1.17.0**
- **SSH 独立私钥登录**：在连接表单默认折叠的「SSH 密钥登录」区导入 PEM / OpenSSH 私钥（RSA、ECDSA、Ed25519）和可选口令。配置后端到端只使用私钥认证，可仅保存用户名与私钥、把桌面密码留空；RDP 与自动准备仍使用原有密码，不受影响。支持加密保存、仅更新口令、选择新文件替换以及清除私钥和口令，界面与公开接口不回显敏感内容。
- **Windows 与 Linux 统一实现**：Windows 使用当前用户 DPAPI；Linux 使用系统密钥库或私有文件主密钥加 AES-256-GCM。保存前校验私钥与口令，仅密钥连接也可打开 SSH 终端与 SFTP；原有密码连接、文件上传下载、归档与连接诊断保持兼容。
- **验证与范围**：Windows 原生后台默认 105 项、正式生产前端 52 项、共享核心 8 项、早期原型 3 项通过；Linux 后端 164 项中 163 项通过，1 项需显式目标的可选真机会话默认跳过。新增私钥/口令校验、加密存储、仅密钥路由、不回显、口令更新、替换与清除回归。无头界面的文件选择为测试替身，本轮未用真实私钥新建远端会话，Linux GTK 界面未在真机验收；详细边界见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
