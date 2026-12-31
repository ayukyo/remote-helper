**Remote Helper v1.24.0**

- **可选端到端 SHA-256 校验**：SSH 工作台文件工具栏新增「SHA-256」复选框，默认关闭。勾选后仅对单个文件的上传或下载启用；在暂存文件完整写入后、发布或替换目标前，分别读取两端整文件并比较摘要。界面在「正在校验 SHA-256」阶段保持传输控件互斥，可取消；完成后进度卡与提示显示「已校验 SHA-256」。
- **不一致时不发布**：摘要不一致时报告「传输后的 SHA-256 校验不一致，未替换目标文件。」，保留原有远端文件或本机目标并清理本次暂存。未勾选或旧请求保持原传输流程；文件夹、压缩、解压不新增逐文件校验。开启校验会增加两端读取时间和 I/O，不实现断点续传或分片并发。
- **兼容与验证**：偏好保存在当前工作台本机，不随连接记录或配置备份导出。Windows 原生后台 115 项、正式生产前端 60 项、共享核心 8 项通过；Linux/WSL 后端运行 179 项（178 项通过、1 项需显式目标的可选默认真机会话跳过）。覆盖上传/下载校验与旧请求兼容、摘要一致性单元测试、Linux 传输替身的错误字节拒绝与目标保留、前端状态/失败恢复/双语。未新增真机操作、断点续传或人工 GTK/大文件验收。

使用与限制见 [README](https://github.com/ayukyo/remote-helper/blob/main/README.md)，完整历史见 [CHANGELOG](https://github.com/ayukyo/remote-helper/blob/main/CHANGELOG.md)，环境与验证边界见 [验证记录](https://github.com/ayukyo/remote-helper/blob/main/docs/verification.md)。

**下载**：Windows 10/11 x64 单文件自包含 `RemoteHelper.exe`，下载后双击；Linux x86_64 下载 `RemoteHelper-linux-x64.tar.gz`，解压运行 `./remote-helper`，依赖与限制见 Linux 说明。
