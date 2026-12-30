**Remote Helper v1.15.5**
- **修复拔掉 HDMI 后的无屏连接失败**：Orin NX / Nano 原厂布局热拔出 HDMI 后，内核 DRM 连接器可能残留 `connected` 而 Xorg 已无可用输出。旧检测把它当成实体显示器接入，阻断无屏虚拟显示准备。现在区分内核原始状态与实际输出，对非受管布局用成功的 RandR 查询核实物理连接，避免误判；受管布局、查询失败和未知状态保持保守处理。
- **保留实体屏恢复与安全边界**：实体显示器接入且仍在受管虚拟布局时，继续只还原哈希匹配的本工具备份；未知或自定义配置不覆盖，不自动信任 RDP 证书，也不改变凭据处理。准备无屏环境仍可能重启图形会话并短暂中断当前显示，请先保存工作并确保设备能恢复访问。
- **验证与范围**：Windows 原生默认 95 项、正式前端 50 项、共享核心 8 项、早期原型 3 项通过；Linux 后端 150 项中 149 项通过、1 项可选默认真机会话跳过。新增受控执行回归覆盖两端检测脚本的残留连接器、实际输出、受管布局与查询失败。唯一授权 Orin Nano 真机由生产编排候选准备成功，FreeRDP NLA 登录并取得真实 GNOME 桌面；未在真机重新接入 HDMI，Linux 原生界面未做真机验收。详细证据与边界见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
