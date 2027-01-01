**Remote Helper v1.28.0**

- **Orin 的已保存 Wi‑Fi，现在点一下就能连**：修复了在 Orin「Wi‑Fi」弹窗中点击已保存网络「连接」时仍被要求密码的问题。无需改界面、重新部署或增加步骤；已保存的 WPA/WPA2 个人网络会直接连接，成功后仍显示新 IPv4 与 SSH 可达性。
- **新网络仍是一次密码输入**：只有尚未保存的网络或重新输入密码时才需要填写密码。已连接且获得 IPv4 时保持原状态；激活失败会尝试恢复原网络，并给出重试提示。Linux 侧也修复了同一问题，并保留 sudo 权限不足、缺少 `nmcli` 时的明确提示。功能仍通过 NVIDIA USB SSH 工作，不自动改写连接地址、不开启 SSH，也不安装板端软件。
- **自动化与验证边界**：Windows 原生后台 133 项、正式生产前端 62 项、共享核心 8 项通过；Linux/WSL 后端运行 217 项，216 项通过、1 项需显式目标的可选真机会话默认跳过。新增覆盖已保存网络免密激活、幂等、失败恢复、sudo 拒绝和界面一键请求契约。测试使用设备/传输替身，未执行真实 Orin 配网、原生 GTK 人工验收或已发布安装包端到端测试。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
