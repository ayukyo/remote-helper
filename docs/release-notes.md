**Remote Helper v1.15.4**
- **接入 HDMI 后恢复实体桌面输出**：Orin NX / Nano 先前按无屏基线写入的虚拟显示布局，会在实体显示器接入后继续抢占桌面输出。现在体检同时识别内核 DRM 连接器的物理连接状态；检测到实体显示器且当前仍为本工具的受管配置时，自动准备恢复原厂 Xorg、清理本工具写入的显示布局并重启图形会话，确认实体输出就绪后继续恢复登录密钥环与远程桌面。
- **保留自定义配置与安全边界**：只恢复精确匹配受管基线的 Xorg 与布局，原厂备份内容再次校验后才写入；未知、自定义或受保护配置会阻断显示操作，不覆盖也不自动信任 RDP 证书。仍可能重启图形会话并中断设备上的当前显示；先保存工作，确保设备可恢复访问。
- **验证与范围**：Windows 原生默认 95 项、正式前端 50 项、共享核心 8 项、早期原型 3 项与 Linux 后端 149 项（1 项可选默认真机会话默认跳过）通过。唯一授权 Orin Nano 真机实测自动从虚拟输出恢复原厂显示布局，真实 RDP 会话可见桌面和相机画面，鼠标点击与键盘输入均送达；Linux 原生界面未做真机验收。详细证据与边界见验证记录。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
