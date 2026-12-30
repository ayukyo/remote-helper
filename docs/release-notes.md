**Remote Helper v1.19.0**
- **Linux SSH 命名本地端口转发**：在连接表单默认折叠的高级区添加最多 16 条「本地端口转发」，填写名称、本机端口以及目标设备可访问的远端地址与端口。打开 SSH 工作台时仅监听本机回环地址，经已认证 SSH 连接（可叠加有序跳板机）进入远端服务；端口冲突会清理已启动监听并明确失败，关闭或连接失败会释放监听及活动连接。名称、端口与数量均经前后端校验，旧记录未触碰时不改模板字段。
- **Windows 保持稳定边界**：真实受管环境连普通回环 TCP 连接也被策略阻断，所以 Windows 仅保留「SSH 密钥登录」，隐藏跳板机与本地转发入口；含旧引用的记录打开 SSH 时明确返回不支持，不静默直连。Linux 仍支持最多 8 台有序跳板机和本地转发；RK 连接不显示 SSH 增强设置。
- **验证与范围**：Windows 原生后台默认 107 项、正式前端 55 项、共享核心 8 项、早期原型 3 项通过；Linux 后端 170 项运行，169 项通过、1 项需显式目标的可选默认真机会话跳过。仅在获授权单台设备上用 Linux 实际 SSH 验证回环监听、双向数据与关闭清理，并用同端口冲突验证清理；未验证跨多台设备转发、真实 GUI 人工操作或 Windows 本地转发可用性。详见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
