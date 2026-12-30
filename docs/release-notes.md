**Remote Helper v1.18.0**
- **Linux SSH 有序跳板机**：在连接表单默认折叠的「SSH 密钥与跳板机」区，按顺序选择最多 8 条已保存连接作为跳板机，可上移、下移或移除。SSH 终端与 SFTP 逐跳使用各连接自己的用户名、密码或私钥及固定主机指纹；RDP 仍直连目标。被引用的跳板记录不能直接删除，失败或关闭会话会清理已建立的隧道。
- **Windows 保持稳定边界**：本机受管策略可能阻止跳板所需的回环隧道监听，Windows 界面不显示跳板配置；旧记录如含引用，打开 SSH 会收到明确提示，可改用 Linux 客户端或移除引用后直连。两端独立私钥登录保持可用。
- **验证与范围**：Windows 原生后台默认 106 项、正式前端 54 项、共享核心 8 项、早期原型 3 项通过；Linux 后端 166 项运行，165 项通过、1 项需显式目标的可选真机会话默认跳过。仅在获授权单台设备上用 Linux 实际 SSH 验证一跳及 SFTP，未验证多台设备串联或 GTK 人工端到端；Windows 跳板未启用。详见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
