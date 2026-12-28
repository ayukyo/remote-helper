**Remote Helper v1.14.1**
- **修复「设备信息读取失败」**：此前版本在 Windows CI 检出源码时把 C# raw string literal 换成 CRLF，探针脚本未规范换行就交给 Linux `sh`，导致合法字段被静默丢弃并触发快照不完整。本版同时在传输边界统一 LF/UTF-8，并让生成的生产脚本常量不再受源码检出换行影响；这同时修复只读设备信息的 SSH 探针和 RDP 锁屏唤醒脚本，正常已有连接、密码与远程设置无需重新配置。
- **跨平台脚本编码收口**：新增 `RemoteScript` 作为 SSH 目标脚本的唯一传输边界，集中处理 LF 规范化、无 BOM UTF-8 编码与 Base64；设备信息、锁屏唤醒和自动准备统一使用。两个共享脚本生成器将 Windows 载荷写为 ASCII Base64 常量，消除 raw literal 对检出设置的隐式依赖；`.gitattributes` 固定文本文件为 LF。
- **回归验证与边界**：Windows 原生默认 87 项、额外显式开启的真机只读探针 1 项、正式前端 44 项、Node 核心 8 项、Linux 后端 130 项通过。新增 CR/LF/CRLF、BOM、NUL、UTF-8 往返、生成器 CRLF 源和 Windows/Linux 同源合同测试；在授权的 Jetson 设备上以生产 SSH 探针读取成功。RDP 锁屏自动解锁的 Wayland、键盘布局与其它发行版边界见验证记录；本轮未在其他设备执行测试。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
