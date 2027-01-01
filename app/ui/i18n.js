/* Remote Helper · 中英文界面。
 * 业务代码继续输出简体中文作为基线；这里只负责把可见文字和提示属性映射到当前语言。
 * 用户填写的名称、地址、用户名不经过翻译。 */
(function (global) {
  'use strict';
  const STORAGE_KEY = 'remote-helper.language';
  const EN = {
    // 外壳与侧栏
    'Remote Helper · 远程桌面工作台': 'Remote Helper · Remote Desktop',
    '侧边栏': 'Sidebar',
    '新建连接': 'New connection',
    '我的连接': 'My connections',
    '连接分类': 'Connection groups',
    '记录与密码仅保存在本机': 'Records and passwords stay on this device',
    '搜索名称、地址或用户名…': 'Search by name, address, or username…',
    '搜索设备': 'Search devices',
    '清空搜索': 'Clear search',
    '添加设备': 'Add device',
    '全部设备': 'All devices',
    '置顶优先 · 最近使用在前': 'Pinned first · Recently used first',
    '选择': 'Select',
    '连接所选': 'Connect selected',
    '搜索': 'Search',
    '新建': 'New',

    // 卡片、分组与空状态
    '全部': 'All',
    '置顶常用': 'Pinned',
    '搜索结果': 'Search results',
    '未分组': 'Ungrouped',
    '开发板': 'Dev boards',
    '实验室': 'Lab',
    '构建机': 'Build machines',
    '直连': 'Direct',
    '未连接': 'Unavailable',
    '检测中': 'Checking',
    '在线': 'Online',
    '离线': 'Offline',
    '未授权': 'Not authorized',
    '状态未知': 'Status unknown',
    '每 60 秒读取一次 ADB 状态，不启动画面传输': 'Reads the ADB state once every 60 seconds without starting a screen stream',
    '每 60 秒探测一次远程桌面端口可达性，不登录设备': 'Checks remote desktop port reachability once every 60 seconds without signing in',
    '取消置顶': 'Unpin',
    '置顶': 'Pin',
    '复制地址': 'Copy address',
    '编辑': 'Edit',
    '删除': 'Delete',
    '缺少远程桌面时自动经 SSH 准备': 'Set up over SSH when Remote Desktop is unavailable',
    '自动准备': 'Auto setup',
    '已存密码': 'Password saved',
    '未存密码': 'No saved password',
    '准备中': 'Preparing',
    '启动中': 'Starting',
    '连接': 'Connect',
    '已有记录': 'Saved',
    '· 回车连接': '· Enter to connect',
    '· 存入本机并连接': '· Save & connect',
    '· 回车完善信息': '· Enter for details',
    '新设备': 'New device',
    '没有找到匹配的设备': 'No matching devices',
    '还没有设备': 'No devices yet',
    '换个关键词试试。': 'Try another search.',
    '添加设备地址即可连接。': 'Add a device address to connect.',
    '添加地址': 'Add an address',
    '回车连接': 'Enter to connect',
    '回车完善信息': 'Enter for details',
    '存入本机并连接': 'Save & connect',

    // 通知、连接与失败说明
    '关闭通知': 'Dismiss notification',
    '操作失败': 'Action failed',
    '发生未知错误，请重试。': 'Something went wrong. Please try again.',
    '已复制': 'Copied',
    '保存失败': 'Couldn’t save',
    '置顶失败': 'Couldn’t update pin',
    '已置顶': 'Pinned',
    '已取消置顶': 'Unpinned',
    '删除失败': 'Couldn’t delete',
    '撤销失败': 'Couldn’t undo',
    '撤销': 'Undo',
    '记录和已部署的登录凭据已从本机移除': 'The connection and any deployed sign-in credentials were removed from this device',
    '修改已保存': 'Changes saved',
    '已保存到本机': 'Saved on this device',
    '正在准备远程桌面环境': 'Preparing Remote Desktop',
    '正在连接设备并检查环境…': 'Connecting to the device and checking its environment…',
    '正在通过 SSH 检查系统与远程桌面状态…': 'Checking the system and Remote Desktop status over SSH…',
    '远程桌面端口已就绪': 'Remote Desktop port is ready',
    '远程桌面端口已就绪，无需修改设备': 'Remote Desktop is ready; no device changes needed',
    '正在安装 GNOME 远程桌面，可能需要几分钟…': 'Installing GNOME Remote Desktop; this may take a few minutes…',
    '正在准备并解锁设备登录密钥环…': 'Preparing and unlocking the device login keyring…',
    '正在配置 Jetson 虚拟显示，准备重启图形会话…': 'Configuring the Jetson virtual display and preparing to restart the graphical session…',
    '无屏显示配置已写入，正在重启图形会话并等待虚拟显示就绪…': 'Headless display settings saved. Restarting the graphical session and waiting for the virtual display…',
    '正在为新图形会话恢复登录密钥环…': 'Restoring the login keyring for the new graphical session…',
    '正在配置远程桌面登录与 TLS…': 'Configuring Remote Desktop sign-in and TLS…',
    '正在启用远程桌面、保护连接并设置登录账户…': 'Enabling Remote Desktop, securing the connection, and setting up the sign-in account…',
    '正在启动远程桌面服务…': 'Starting the Remote Desktop service…',
    '正在确认远程桌面端口已就绪…': 'Checking that the Remote Desktop port is ready…',
    'Windows 远程桌面': 'Windows Remote Desktop',
    'Linux 远程桌面': 'Linux Remote Desktop',
    '标准远程桌面': 'Standard Remote Desktop',
    'RDP · 默认 3389': 'RDP · Default port 3389',
    '已启动远程桌面连接': 'Remote desktop connection started',
    '未保存密码，请在 FreeRDP 登录窗口中输入凭据。': 'No saved password. Enter your credentials in the FreeRDP sign-in window.',
    '未保存密码，请在 Windows 安全提示中输入凭据。': 'No saved password. Enter your credentials in the Windows Security prompt.',
    '启动命令': 'Launch command',
    '复制命令': 'Copy command',
    '连接失败': 'Connection failed',
    '环境准备失败': 'Setup failed',
    '原因': 'Reason',
    '复制原因': 'Copy details',
    '关闭': 'Close',
    '重新尝试': 'Try again',
    '失败原因：': 'Reason: ',
    '处理建议：': 'How to fix: ',
    '连接会话已失效': 'Session expired',
    '工作台不可用': 'Workspace unavailable',
    '重新加载': 'Reload',
    '未找到应用会话令牌': 'App session token not found',
    '正在等待应用会话': 'Waiting for the app session',
    '无法读取本机连接': 'Couldn’t load local connections',
    '无法重试': 'Couldn’t retry',
    '这条连接记录已不存在，请刷新后重新选择设备。': 'This connection no longer exists. Refresh and choose a device again.',
    '这条连接已不存在，未启动远程桌面。': 'This connection no longer exists. Remote Desktop was not launched.',
    'Windows 远程桌面启动失败。': 'Couldn’t launch Windows Remote Desktop.',
    '准备或启动远程桌面时发生内部错误，请稍后重试。': 'An internal error occurred while preparing or launching Remote Desktop. Please try again later.',
    '应用后台响应超时，请稍后重试。': 'The app backend timed out. Please try again.',
    '应用后台返回错误（HTTP ': 'The app backend returned an error (HTTP ',
    '没有找到这次环境准备任务，请重试。': 'Couldn’t find this setup job. Please try again.',
    '设备环境准备失败，请稍后重试。': 'Device setup failed. Please try again later.',
    '后台准备已完成，但没有返回远程桌面启动结果，请重试。': 'Setup finished, but no Remote Desktop launch result was returned. Please try again.',
    '会话令牌无效，请重新打开 RemoteHelper。': 'The session token is invalid. Reopen RemoteHelper.',
    '后台处理请求时发生内部错误，请查看本机日志。': 'The backend encountered an internal error. Check the local log.',
    '不支持这个请求方法。': 'This request method is not supported.',
    '找不到这次环境准备任务。': 'Setup job not found.',
    '没有这个接口或连接记录。': 'API endpoint or connection not found.',
    '后台未初始化': 'The backend is not ready yet.',
    '后台内部错误': 'Backend internal error.',

    // 连接失败的处理建议
    '请检查设备用户名、密码，以及设备是否允许该用户通过 SSH 登录。': 'Check the device username and password, and make sure the device allows this user to sign in over SSH.',
    '请检查设备是否开机、IP 是否正确、是否在同一网络，以及 SSH（22）是否可达。': 'Check that the device is on and reachable over SSH (port 22), and confirm its IP address and network.',
    '设备指纹与首次记录不同。请先确认设备是否重装或更换；为安全起见本次没有继续连接。': 'The device fingerprint differs from the saved one. Confirm that it wasn’t reinstalled or replaced. For your security, the connection was stopped.',
    '自动准备仅使用默认 RDP 端口 3389。请恢复该端口，或关闭自动准备后连接。': 'Automatic setup only supports the default RDP port, 3389. Restore that port or turn off automatic setup before connecting.',
    '自动准备需要保存设备密码。请编辑连接并补充密码后重试。': 'Automatic setup requires a saved device password. Edit this connection, add the password, and try again.',
    '设备的远程桌面服务还没有在 3389 端口就绪。请确认桌面已登录、防火墙放行 3389 后重试。': 'Remote Desktop isn’t ready on port 3389 yet. Make sure the desktop is signed in and the firewall allows port 3389, then try again.',
    '准备操作等待超时，设备可能仍在完成安装。请稍后再试，不要同时反复操作设备。': 'Setup timed out. The device may still be installing. Wait before trying again, and don’t start another setup at the same time.',
    '这台设备已经有一个准备任务在进行，请等待它结束，不要重复启动。': 'This device already has a setup job in progress. Wait for it to finish instead of starting another.',
    '请安装发行版提供的 python3-paramiko 后重新启动客户端；也可以关闭自动准备，直接连接已开启远程桌面的设备。': 'Install python3-paramiko from your distribution and restart the client. Alternatively, turn off automatic setup and connect if Remote Desktop is already enabled.',
    '自动准备仅支持 Ubuntu 22.04 / 24.04 的活跃 GNOME 桌面。也可以手动开启远程桌面后，用普通连接。': 'Automatic setup only supports an active GNOME desktop on Ubuntu 22.04 or 24.04. You can also enable Remote Desktop manually and use a regular connection.',
    'Jetson 无屏适配要求该 Ubuntu 账号已设置 GDM 自动登录并使用 Xorg。请先按设备基线核对登录设置，再重试。': 'Headless setup on Jetson requires GDM automatic sign-in for this Ubuntu account and Xorg. Check the sign-in settings against the device baseline, then try again.',
    '设备没有可用显示输出，但已有自定义 Xorg 或显示布局。本程序不会覆盖它们，请先按设备文档核对或还原。': 'No display output is available, but custom Xorg or display settings already exist. Remote Helper won’t overwrite them. Check or restore them according to the device documentation first.',
    '请确认设备仍处于已登录的 Xorg 桌面，且该用户的 D-Bus 会话可用，再重试。': 'Confirm that the device is still in a signed-in Xorg desktop and that the user’s D-Bus session is available, then try again.',
    '设备上已有未知或不完整的密钥环恢复组件，本程序没有覆盖。请先检查已有组件或权限后重试。': 'An unknown or incomplete keyring recovery component already exists on the device. Remote Helper did not overwrite it. Check the existing component and permissions before trying again.',
    '请确认保存的设备密码与该账号的登录密钥环密码一致，再重试。若设备已经重启或会话已重建，请先在设备上解锁桌面。': 'Confirm that the saved device password matches this account’s login keyring password, then try again. If the device rebooted or the session was rebuilt, unlock the desktop on the device first.',
    '请检查设备上的 systemd、python3、可用磁盘和 D-Bus 会话；首次安装失败会撤销本次组件，修正后可重试。': 'Check systemd, python3, free disk space, and the D-Bus session on the device. A failed first install rolls back the new component; fix the issue and try again.',
    '请检查设备的 Xorg 基线、显示布局与用户配置目录权限。本程序不会覆盖未知配置，修正后可重试。': 'Check the device’s Xorg baseline, display layout, and permissions on the user’s config directory. Remote Helper won’t overwrite unknown settings. Try again after fixing them.',
    '显示配置已准备，但图形会话尚未就绪。请等待设备完成登录后重试；如需人工排查，原配置备份位于 /var/backups/remote-helper/headless-gnome42。': 'Display settings are ready, but the graphical session isn’t ready yet. Wait for the device to finish signing in, then try again. For manual troubleshooting, the original config backup is at /var/backups/remote-helper/headless-gnome42.',
    '请根据失败原因处理设备后重试；本次没有自动打开远程桌面。': 'Resolve the issue on the device and try again. Remote Desktop was not opened automatically.',
    '请确认当前用户仍能访问密钥环或私有密钥文件（~/.local/share/remote-helper）；如果系统密钥环已更换，请重新保存该连接的密码。': 'Make sure the current user can still access the keyring or private key file (~/.local/share/remote-helper). If the system keyring changed, save this connection’s password again.',
    '请确认当前 Windows 用户可以保存凭据，然后重试；也可以清除已保存的密码，改由 Windows 安全提示输入。': 'Make sure the current Windows user can save credentials, then try again. You can also clear the saved password and enter it in the Windows Security prompt instead.',
    '请确认已安装 FreeRDP 且当前是图形桌面会话（DISPLAY 或 WAYLAND_DISPLAY 可用），然后重试；也可查看 data 目录中的 logs/freerdp.log。': 'Confirm that FreeRDP is installed and you’re in a graphical desktop session (DISPLAY or WAYLAND_DISPLAY is available), then try again. You can also check logs/freerdp.log in the data directory.',
    '请确认这台电脑可以正常运行 Windows 远程桌面（mstsc.exe），然后重试。': 'Make sure Windows Remote Desktop (mstsc.exe) can run on this PC, then try again.',
    '请检查设备是否开机、网络是否可达，以及远程桌面是否已开启，然后重试。': 'Check that the device is on and reachable on the network, and that Remote Desktop is enabled, then try again.',

    // 新建 / 编辑连接
    '填写设备地址，其他项可选填。': 'Enter a device address. Everything else is optional.',
    '设备地址': 'Device address',
    '用户名@192.0.2.47 或 用户名:密码@192.0.2.47': 'username@192.0.2.47 or username:password@192.0.2.47',
    '名称': 'Name',
    '留空则用地址': 'Leave blank to use the address',
    '端口': 'Port',
    '用户名': 'Username',
    '默认 Administrator': 'Default: Administrator',
    '密码': 'Password',
    '可留空': 'Optional',
    '显示': 'Show',
    '隐藏': 'Hide',
    '清除已保存的密码': 'Clear saved password',
    'SSH 密钥登录': 'SSH key sign-in',
    'SSH 密钥与转发': 'SSH keys & forwarding',
    'SSH 密钥与跳板机': 'SSH key sign-in & jump hosts',
    'SSH 跳板机': 'SSH jump hosts',
    '可选 · 按顺序': 'Optional · in order',
    'SSH 终端与 SFTP 会依次经已保存的连接登录目标设备；每台跳板机使用自己的凭据与主机指纹。': 'SSH terminal and SFTP sign in to the target through the saved connections in order; each jump host uses its own credentials and host fingerprint.',
    '选择已保存的连接…': 'Choose a saved connection…',
    '没有可添加的已保存连接': 'No saved connection available to add',
    '仅影响 SSH 会话，RDP 仍直连目标设备。最多 8 台；被引用的跳板机记录需先从此处移除才能删除。': 'Affects SSH sessions only; RDP still connects directly to the target. Up to 8 jump hosts. A referenced jump-host record must be removed here before it can be deleted.',
    '选择已保存的跳板机': 'Choose a saved jump host',
    '添加': 'Add',
    '上移跳板机': 'Move jump host up',
    '下移跳板机': 'Move jump host down',
    '移除跳板机': 'Remove jump host',
    '记录不可用': 'Record unavailable',
    '本地端口转发': 'Local port forwarding',
    '可选 · 仅本机': 'Optional · loopback only',
    '条 · 仅本机': 'rules · loopback only',
    '打开 SSH 工作台时，把本机 127.0.0.1 的端口转发到目标设备可访问的地址；RDP 不受影响，关闭会话即停止。': 'When an SSH workspace opens, forward a port on local 127.0.0.1 to an address reachable from the target device. RDP is unaffected and forwarding stops when the session closes.',
    '转发名称': 'Rule name',
    '例如 Web 调试': 'For example, Web debug',
    '本机端口': 'Local port',
    '例如 8080': 'For example, 8080',
    '目标地址': 'Target host',
    '例如 127.0.0.1': 'For example, 127.0.0.1',
    '目标端口': 'Target port',
    '例如 80': 'For example, 80',
    '添加转发': 'Add forward',
    '最多 16 条，仅监听本机回环地址': 'Up to 16 rules, listening on loopback only',
    '模板随连接保存，打开 SSH 工作台时启动并绑定 127.0.0.1；名称和本机端口不能重复，端口被占用时不会打开会话。': 'Rules are saved with the connection and start on 127.0.0.1 when the SSH workspace opens. Names and local ports must be unique; if a port is in use, the session will not open.',
    '移除转发': 'Remove forward',
    '可选': 'Optional',
    '用于 SSH 终端与 SFTP。配置密钥后无需再向设备发送密码；RDP 与自动准备仍使用上方密码。': 'Used for the SSH terminal and SFTP. With a key configured, no password is sent to the device for these sessions; RDP and automatic setup still use the password above.',
    '私钥文件': 'Private key file',
    'PEM / OpenSSH': 'PEM / OpenSSH',
    '私钥口令': 'Key passphrase',
    '仅加密私钥需要': 'Only for encrypted keys',
    '没有口令可留空': 'Leave blank if none',
    '移除已保存的 SSH 私钥与口令': 'Remove saved SSH key and passphrase',
    '私钥和口令经加密保存在本机，界面不会回显。每次编辑如重新选择文件，将以新私钥及口令替换已保存内容。': 'The key and passphrase are encrypted on this device and never shown again. Selecting a file while editing replaces the saved key and passphrase.',
    'SSH 私钥口令过长': 'The SSH key passphrase is too long',
    'SSH 私钥文件不能超过 64 KiB': 'The SSH private key file cannot exceed 64 KiB',
    '请二选一：移除已保存的私钥，或选择新私钥文件': 'Choose one: remove the saved key, or select a new key file',
    '填写私钥口令时，请同时选择私钥文件': 'Select a private key file when entering a passphrase',
    '当前保存的 SSH 私钥未设置口令，请重新选择私钥文件并填写口令': 'The saved SSH key has no passphrase; select the key file again and enter its passphrase',
    'SSH 私钥文件为空': 'The SSH private key file is empty',
    '无法读取 SSH 私钥文件': 'Could not read the SSH private key file',
    '自动准备远程桌面': 'Set up Remote Desktop automatically',
    '需要时通过 SSH 自动配置，可能要几分钟。': 'Configures it over SSH when needed; may take a few minutes.',
    '支持范围与注意事项': 'Supported systems & notes',
    '密码与权限说明': 'Password & permissions',
    '密码不会写进前端页面。': 'Passwords never go into the front-end page.',
    '保存后用 Windows DPAPI 加密在本机；连接时由后台写入 Windows 凭据管理器。自动准备会经 SSH 将账号密码用于设备 sudo 与 GNOME RDP；Jetson Orin NX / Nano 无屏适配另在设备 /etc/gnome-rdp/keyring-password 保存仅 root 可读的登录密钥环密码副本，用于开机恢复 RDP 凭据。不保存密码仍可普通连接。': 'Saved passwords are encrypted on this device with Windows DPAPI; when connecting, the backend copies them to Windows Credential Manager. Automatic setup uses the account and password over SSH for sudo and GNOME RDP. The Jetson Orin NX / Nano headless adapter also keeps a root-only login keyring password copy at /etc/gnome-rdp/keyring-password to restore RDP credentials after boot. Regular connections work without saving a password.',
    '通过 SSH 22 准备 Ubuntu 22.04 / 24.04 的活跃 GNOME（RDP 3389）。一般仅配置用户级远程桌面；Jetson Orin NX / Nano 无屏原厂基线还会配置虚拟显示与开机解锁密钥环，并重启图形会话，可能需要几分钟。': 'Prepares an active GNOME desktop on Ubuntu 22.04 / 24.04 over SSH port 22 (RDP 3389). Usually only user-level Remote Desktop is configured. On a headless Jetson Orin NX / Nano factory baseline, it also sets up a virtual display and boot-time keyring unlock, then restarts the graphical session; this may take several minutes.',
    '通过 SSH 22 自动准备 Ubuntu 22.04 / 24.04 的 GNOME（RDP 3389）。常规桌面需已有活跃登录；Jetson Orin NX / Nano 无屏 / GNOME 42 / Xorg 基线还会按需配置虚拟显示与开机解锁密钥环，并重启图形会话，可能需要几分钟。': 'Sets up GNOME Remote Desktop on Ubuntu 22.04 / 24.04 over SSH port 22 (RDP 3389). A regular desktop needs an active sign-in. A headless Jetson Orin NX / Nano / GNOME 42 / Xorg baseline also gets a virtual display and boot-time keyring unlock when needed, followed by a graphical session restart; this may take several minutes.',
    '密码不会写进前端页面。保存后用 Windows DPAPI 加密在本机；连接时由后台写入 Windows 凭据管理器。自动准备会经 SSH 将账号密码用于设备 sudo 与 GNOME RDP；Jetson Orin NX / Nano 无屏适配另在设备 /etc/gnome-rdp/keyring-password 保存仅 root 可读的登录密钥环密码副本，用于开机恢复 RDP 凭据。不保存密码仍可普通连接。': 'Passwords never go into the front-end page. Saved passwords are encrypted on this device with Windows DPAPI; when connecting, the backend copies them to Windows Credential Manager. Automatic setup uses the account and password over SSH for sudo and GNOME RDP. The Jetson Orin NX / Nano headless adapter also keeps a root-only login keyring password copy at /etc/gnome-rdp/keyring-password to restore RDP credentials after boot. Regular connections work without saving a password.',
    '系统密钥库 + AES-256-GCM': 'System keyring + AES-256-GCM',
    '本机 0600 密钥文件 + AES-256-GCM': 'local 0600 key file + AES-256-GCM',
    '本机加密存储': 'local encrypted storage',
    '当前用户': 'Current user',
    '编辑连接': 'Edit connection',
    '已加密保存': 'Saved encrypted',
    '留空保持不变': 'Keep current',
    '仅保存': 'Save only',
    '取消': 'Cancel',
    '保存并连接': 'Save & connect',
    '保存修改': 'Save changes',
    '保存': 'Save',
    '处理中…': 'Working…',
    '无法识别这个地址。格式：用户@主机。': 'Couldn’t read that address. Format: user@host.',
    '用户': 'User',
    '主机': 'Host',
    '密码已包含': 'Password included',
    '请填写设备地址': 'Enter a device address',
    '无法识别这个地址。示例：demo@192.0.2.47': 'Couldn’t read that address. Example: demo@192.0.2.47',
    '端口需要是 1–65535 之间的数字': 'Enter a port number from 1 to 65535',
    '自动准备需要通过 SSH 登录设备，请先填写用户名': 'Automatic setup needs SSH access to the device. Enter a username first.',
    '自动准备需要保存设备密码，请填写密码后重试': 'Automatic setup requires a saved device password. Enter the password and try again.',
    '自动准备仅支持默认 RDP 端口 3389。请改用 3389，或关闭自动准备后连接': 'Automatic setup only supports the default RDP port 3389. Use 3389 or turn off automatic setup.',

    // 关于与更新
    '关于': 'About',
    '远程桌面连接管理工具。': 'Remote desktop connection manager.',
    '版本': 'Version',
    '项目主页': 'Project',
    '许可证': 'License',
    '未知': 'Unknown',
    '打开项目主页失败': 'Couldn’t open the project page',
    '发现新版本': 'Update available',
    '点击前往 GitHub Release': 'View release on GitHub',
    '打开 Release 页面失败': 'Couldn’t open the release page',
    '当前没有可用的新版本发布页，请先检查更新。': 'No new release page is available. Check for updates first.',

    // 便携配置迁移
    '配置迁移': 'Move config',
    '远程显示': 'Remote display',
    '默认（跟随客户端）': 'Default (follow client)',
    '全屏（填满窗口）': 'Full screen (fit window)',
    '使用全部显示器': 'Use all monitors',
    '需全屏': 'requires full screen',
    '设备总览': 'Overview',
    '设备只读总览': 'Read-only device overview',
    '共': '',
    '台设备 · 已完成': 'devices · completed',
    '· 只读探测，不登录、不改设置': '· read-only checks, no sign-in or changes',
    '共 0 台设备 · 只读探测，不登录、不改设置': '0 devices · read-only checks, no sign-in or changes',
    '还没有可检查的设备': 'No devices to check yet',
    '先添加连接，再回来查看只读总览。': 'Add a connection, then return to the read-only overview.',
    '正在检查': 'Checking',
    '未完成': 'Incomplete',
    '重新探测': 'Check again',
    '查看明细': 'View details',
    '只读探测：不登录、不安装、不修改设备或配置，也不新增连接历史。点击“查看明细”只展开本次结果。': 'Read-only checks: no sign-in, installation, device or configuration changes, or new connection history. View details opens only the current result.',
    '便携配置迁移': 'Portable configuration',
    '仅包含连接名称、地址、端口、用户名、分组和置顶设置。密码、私钥、口令、自动准备、跳板机、端口转发和主机指纹均不会导出。导入只新增卡片，不覆盖或删除本机已有配置。': 'Includes only connection names, addresses, ports, usernames, groups, and pin settings. Passwords, private keys, passphrases, automatic setup, jump hosts, port forwards, and host fingerprints are never exported. Import only adds cards; existing local configuration is not overwritten or deleted.',
    '无密配置 JSON（可复制到其他电脑，或粘贴后导入）': 'Credential-free JSON (copy to another computer, or paste to import)',
    '点击“重新读取”导出本机配置，或粘贴从另一台电脑复制的无密配置。': 'Choose Reload to export this computer’s configuration, or paste a credential-free configuration from another computer.',
    '重新读取': 'Reload',
    '复制配置': 'Copy configuration',
    '导入粘贴内容': 'Import pasted configuration',
    '正在读取本机无密配置…': 'Reading this computer’s credential-free configuration…',
    '后台没有返回有效的无密配置。': 'The backend did not return a valid credential-free configuration.',
    '已读取 ': 'Loaded ',
    ' 条连接。配置不含凭据，可复制保存或带到另一台电脑导入。': ' connections. This configuration contains no credentials and can be copied or imported on another computer.',
    '无法读取无密配置。': 'Couldn’t read the credential-free configuration.',
    '没有可复制的配置，请先重新读取或粘贴配置。': 'There is no configuration to copy. Reload or paste a configuration first.',
    '无密配置 JSON': 'Credential-free JSON configuration',
    '已复制到剪贴板。配置不含密码、私钥、口令或主机指纹。': 'Copied to clipboard. The configuration contains no passwords, private keys, passphrases, or host fingerprints.',
    '无法自动复制，请在文本框中全选后按 Ctrl+C。': 'Couldn’t copy automatically. Select all text in the box and press Ctrl+C.',
    // 加密凭据备份
    '凭据备份': 'Credential backup',
    '加密凭据备份': 'Encrypted credential backup',
    '使用独立口令加密本机连接基本信息、自动准备开关、密码、SSH 私钥和密钥口令，采用 PBKDF2-HMAC-SHA256（600000 次）与 AES-256-GCM。口令不会保存，丢失后无法恢复。不包含跳板机、端口转发表和已固定的主机指纹。恢复只新增本机没有的连接目标，不覆盖或删除已有配置，也不会复活旧凭据。': 'Encrypt basic connection details, automatic setup settings, passwords, SSH private keys, and key passphrases with a separate passphrase using PBKDF2-HMAC-SHA256 (600,000 iterations) and AES-256-GCM. The passphrase is never saved and cannot be recovered if lost. Jump hosts, forwarding rules, and pinned host fingerprints are not included. Restore only adds connection targets missing on this computer; it never overwrites or deletes existing configuration or restores previously removed credentials.',
    '备份口令（至少 12 个字符，不会保存）': 'Backup passphrase (at least 12 characters; never saved)',
    '输入独立口令…': 'Enter a separate passphrase…',
    '加密备份 JSON（含密文，可粘贴到本机或另一台电脑恢复）': 'Encrypted backup JSON (contains ciphertext; restore on this or another computer)',
    '点击“导出加密备份”生成密文，或粘贴已有备份后校验。': 'Choose Export encrypted backup to generate ciphertext, or paste an existing backup and validate it.',
    '导出加密备份': 'Export encrypted backup',
    '复制备份': 'Copy backup',
    '校验并预览': 'Validate and preview',
    '确认恢复': 'Restore now',
    '口令或备份已更改，请重新校验后再恢复。': 'The passphrase or backup changed. Validate it again before restoring.',
    '请先输入备份口令。': 'Enter the backup passphrase first.',
    '备份口令至少需要 12 个字符。': 'The backup passphrase must be at least 12 characters.',
    '备份口令过长。': 'The backup passphrase is too long.',
    '备份口令过长，请控制在 1024 个字符以内。': 'The backup passphrase is too long. Use no more than 1,024 characters.',
    '加密备份内容为空或超过 20 MiB 上限。': 'The encrypted backup payload is empty or exceeds the 20 MiB limit.',
    '备份加密参数长度不正确。': 'The backup encryption parameters have an invalid length.',
    '备份超过 32 MiB 上限，请减少需要备份的连接或私钥后再试。': 'The backup exceeds the 32 MiB limit. Reduce the number of connections or private keys and try again.',
    '正在加密本机凭据…': 'Encrypting local credentials…',
    '后台没有返回有效的加密备份。': 'The backend did not return a valid encrypted backup.',
    '备份已生成。请复制密文并妥善保存；口令不会随备份保存，丢失后无法恢复。': 'Backup created. Copy and store the ciphertext safely. The passphrase is not saved with it and cannot be recovered if lost.',
    '无法加密备份。': 'Couldn’t encrypt the backup.',
    '无法解密备份：口令不正确，或备份内容不完整、已被修改。': 'Couldn’t decrypt the backup: the passphrase is incorrect or the backup is incomplete or has been modified.',
    '有连接的本机凭据无法由当前账户解密，请重新保存对应凭据后再导出。': 'Local credentials for a connection cannot be decrypted by the current account. Save the affected credentials again before exporting.',
    '有连接的本机凭据无法由当前密钥解密，请重新保存对应凭据后再导出。': 'Local credentials for a connection cannot be decrypted with the current key. Save the affected credentials again before exporting.',
    '没有可复制的备份，请先生成密文或粘贴已有备份。': 'There is no backup to copy. Generate ciphertext or paste an existing backup first.',
    '已复制加密备份。它仍受口令保护，请妥善保管。': 'Encrypted backup copied. It is still protected by the passphrase; store it safely.',
    '请粘贴或生成加密备份 JSON。': 'Paste or generate encrypted backup JSON first.',
    '正在校验备份并预览…': 'Validating the backup and building a preview…',
    '后台没有返回有效的恢复预览。': 'The backend did not return a valid restore preview.',
    '校验通过：将新增 ': 'Validated: will add ',
    ' 条已有或重复连接。确认后才会写入本机。': ' existing or duplicate connections. Nothing is written until you confirm.',
    '校验通过，但没有可新增的连接；已有或重复的连接不会被覆盖。': 'Validated, but there are no new connections to add. Existing or duplicate connections are not overwritten.',
    '无法校验或解密备份，本机配置未更改。': 'Couldn’t validate or decrypt the backup. Local configuration was not changed.',
    '正在写入本机凭据…': 'Writing local credentials…',
    '后台没有返回有效的恢复结果。': 'The backend did not return a valid restore result.',
    '恢复完成：新增 ': 'Restore complete: added ',
    ' 条已有或重复连接。原有连接未被覆盖或删除，敏感输入已从界面清除。': ' existing or duplicate connections. Existing connections were not overwritten or deleted, and sensitive input was cleared from the interface.',
    '恢复失败，请重新校验备份后再试。': 'Restore failed. Validate the backup again and retry.',
    '请粘贴要导入的 Remote Helper 配置。': 'Paste a Remote Helper configuration to import.',
    '正在校验并导入配置…': 'Validating and importing configuration…',
    '后台没有返回导入结果。': 'The backend did not return an import result.',
    '导入完成：新增 ': 'Import complete: added ',
    ' 条，跳过 ': '; skipped ',
    ' 条已有或重复连接。新卡片不含凭据，连接前请编辑并填写密码或密钥。': ' existing or duplicate connections. New cards contain no credentials; edit them and enter a password or key before connecting.',
    '导入配置失败，本机原有配置未更改。': 'Couldn’t import the configuration. Existing local configuration was not changed.',
    '配置文本不是有效的 JSON。': 'The configuration text is not valid JSON.',
    '配置文本不能超过 512 KB。': 'The configuration text cannot exceed 512 KB.',
    '配置文本不能超过 512 KiB。': 'The configuration text cannot exceed 512 KiB.',
    '这不是受支持的 Remote Helper 无凭据配置（format=remote-helper-config, version=1）。': 'This is not a supported credential-free Remote Helper configuration (format=remote-helper-config, version=1).',
    '便携配置导入只接受不含密码、私钥或口令的文本。': 'Portable import accepts only text without passwords, private keys, or passphrases.',
    '配置缺少 records 列表。': 'The configuration is missing its records list.',
    '一次最多导入 500 条连接配置。': 'Up to 500 connection entries can be imported at once.',
    '只接受无凭据配置，请先移除敏感字段。': 'Only credential-free configuration is accepted. Remove sensitive fields first.',
    '必须是对象。': 'Each entry must be an object.',
    '端口必须是 1–65535 的整数。': 'The port must be an integer from 1 to 65535.',
    '主机地址不能为空，且不能超过 253 个字符。': 'The host address cannot be empty or longer than 253 characters.',
    '主机地址包含不支持的字符。': 'The host address contains unsupported characters.',
    'ADB 设备标识（序列号）格式不正确：仅支持字母、数字以及 . _ : -，且必须以字母或数字开头。': 'The ADB serial is invalid. Use only letters, digits, and . _ : -, starting with a letter or digit.',
    '连接名称过长。': 'The connection name is too long.',
    '用户名过长。': 'The username is too long.',
    '分组过长。': 'The group name is too long.',
    '连接名称包含控制字符。': 'The connection name contains control characters.',
    '用户名包含控制字符。': 'The username contains control characters.',
    '分组包含控制字符。': 'The group name contains control characters.',

    // 后台返回的原因（保留诊断信息，不改写用户名、路径或错误代码）
    'Windows 远程桌面启动失败（模拟）。': 'Windows Remote Desktop failed to start (simulated).',
    'FreeRDP 启动失败（模拟）。': 'FreeRDP failed to start (simulated).',
    '找不到这条连接。': 'This connection no longer exists.',
    '服务内部错误，请查看日志。': 'Internal service error. Check the logs.',
    '找不到 Windows 远程桌面程序 mstsc.exe。': 'Windows Remote Desktop (mstsc.exe) was not found.',
    '无法启动 Windows 远程桌面程序 mstsc.exe。': 'Couldn’t start Windows Remote Desktop (mstsc.exe).',
    '已保存的密码无法用当前 Windows 账户解密（可能换了用户或电脑）。请编辑该连接并重新输入密码。': 'The saved password can’t be decrypted with the current Windows account (the user or computer may have changed). Edit this connection and enter the password again.',
    'device store unavailable': 'Device store unavailable',
    '找不到 Remote Helper 的界面资源（app/ui）。': 'Remote Helper interface resources (app/ui) were not found.',
    'Remote Helper 无法启动': 'Remote Helper couldn’t start',
    '无法读取本机连接记录；请检查 records.json 是否损坏或权限不足。': 'Couldn’t read local connection records. Check whether records.json is damaged or the permissions are insufficient.',
    '远程桌面客户端启动失败。': 'Couldn’t start the Remote Desktop client.',
    '没有检测到设备上已登录的 GNOME 桌面会话。请先登录 Ubuntu 桌面，再重试连接。': 'No signed-in GNOME desktop session was detected on the device. Sign in to the Ubuntu desktop, then try again.',
    'SSH 登录失败。请检查设备的用户名和已保存密码，并确认设备允许密码方式登录 22 端口。': 'SSH sign-in failed. Check the device username and saved password, and confirm that password sign-in is allowed on port 22.',
    '无法通过 SSH 连接到设备（22 端口）。请确认设备在线、网络可达且 SSH 服务已开启。': 'Couldn’t connect to the device over SSH (port 22). Confirm that the device is on, reachable on the network, and running SSH.',
    '无法识别设备当前的桌面环境，未做任何修改。': 'Couldn’t identify the device’s current desktop. No changes were made.',
    '无法检查设备当前的桌面环境，未做任何修改。': 'Couldn’t inspect the device’s current desktop. No changes were made.',
    '无法识别设备当前的桌面环境，未修改设备。': 'Couldn’t identify the device’s current desktop. No changes were made.',
    '无法检查设备当前的桌面环境，未修改设备。': 'Couldn’t inspect the device’s current desktop. No changes were made.',
    '与设备的 SSH 会话意外中断，请确认设备仍在线后重试。': 'The SSH session ended unexpectedly. Confirm that the device is still online and try again.',
    '体检远程桌面时发生错误，未修改设备。': 'An error occurred while checking Remote Desktop. No changes were made.',
    '设备已安装远程桌面组件，但缺少 grdctl 配置工具，无法自动准备。': 'Remote Desktop is installed, but the grdctl configuration tool is missing, so automatic setup can’t continue.',
    '无法确认 Jetson 上的桌面用户，未做任何修改。': 'Couldn’t identify the desktop user on the Jetson. No changes were made.',
    '无法读取 Jetson 的登录密钥环状态，未做任何修改。请确认桌面已登录且用户会话总线可用后重试。': 'Couldn’t read the Jetson login keyring status. No changes were made. Confirm that the desktop is signed in and the user session bus is available, then try again.',
    '无法读取 Jetson 的 xrandr 显示输出状态，未做任何修改。请确认当前是已登录的 Xorg 桌面会话。': 'Couldn’t read the Jetson xrandr display outputs. No changes were made. Confirm that this is a signed-in Xorg desktop session.',
    '检测到 Jetson 无可用显示输出，但 Xorg 或 monitors.xml 不是已知基线，未做任何修改。仅自动处理原厂 Xorg 且原先没有 monitors.xml 的无屏设备。': 'The Jetson has no available display output, but its Xorg or monitors.xml isn’t a known baseline. No changes were made. Automatic setup only handles headless devices with the stock Xorg and no existing monitors.xml.',
    '无法为远端凭据输入关闭终端回显，已停止自动准备。': 'Couldn’t disable terminal echo for remote credential input. Automatic setup stopped.',
    '无法取得设备的 sudo 权限。请检查该用户的 sudo 权限和已保存密码。': 'Couldn’t obtain sudo access on the device. Check this user’s sudo permissions and saved password.',
    'GNOME 远程桌面组件安装失败。请确认设备有可用的 Ubuntu 软件源，或稍后重试。': 'Couldn’t install GNOME Remote Desktop. Confirm that the device has working Ubuntu package sources, or try again later.',
    '无屏显示配置已写入，但重启 GDM 失败。备份位于 /var/backups/remote-helper/headless-gnome42，请检查设备图形会话后重试。': 'Headless display settings were saved, but GDM couldn’t be restarted. The backup is at /var/backups/remote-helper/headless-gnome42. Check the device’s graphical session and try again.',
    '无屏显示配置已写入，但自动登录后的图形会话或虚拟显示未就绪。请等待设备完成登录后重试；原配置备份位于 /var/backups/remote-helper/headless-gnome42。': 'Headless display settings were saved, but the graphical session or virtual display isn’t ready after automatic sign-in. Wait for the device to finish signing in and try again. The original configuration backup is at /var/backups/remote-helper/headless-gnome42.',
    '远程桌面服务启动失败。设备的桌面会话可能已退出，请重新登录桌面后再试。': 'Couldn’t start the Remote Desktop service. The device’s desktop session may have ended; sign in to the desktop again and retry.',
    '准备远程桌面时发生错误，设备可能只完成了部分配置。请查看本机日志后重试。': 'An error occurred while preparing Remote Desktop, and the device may be only partially configured. Check the local logs and try again.',
    '无法上传远程准备脚本，未修改设备。': 'Couldn’t upload the remote setup script. No changes were made to the device.',
    '设备执行准备步骤超时或 SSH 会话中断，请确认设备网络和桌面会话正常后重试。': 'The setup steps timed out or the SSH session disconnected. Confirm that the device’s network and desktop session are working, then try again.',
    '准备远程桌面时发生错误，设备可能只完成了部分配置。请稍后重试。': 'An error occurred while preparing Remote Desktop, and the device may be only partially configured. Try again later.',
    '找不到 FreeRDP。请安装 freerdp2-x11（Ubuntu 22.04）或 freerdp3-x11（Ubuntu 24.04）后重试。': 'FreeRDP wasn’t found. Install freerdp2-x11 (Ubuntu 22.04) or freerdp3-x11 (Ubuntu 24.04), then try again.',
    '没有检测到图形桌面（DISPLAY）。请在 Linux 图形会话或 WSLg 中运行 RemoteHelper。': 'No graphical desktop (DISPLAY) was detected. Run RemoteHelper in a Linux graphical session or WSLg.',
    '系统密钥库不可用，无法按要求保存密码。': 'The system keyring is unavailable, so the password can’t be saved as requested.',
    '本机密钥文件已损坏，原连接记录中的密码无法解密。': 'The local key file is damaged, so the password in the saved connection can’t be decrypted.',
    '无法加密并保存设备密码。': 'Couldn’t encrypt and save the device password.',
    '这条连接没有保存密码。': 'This connection has no saved password.',
    '加密这条记录所用的系统密钥库当前不可用。': 'The system keyring used to encrypt this connection is currently unavailable.',
    '保存的密码无法解密；可能密钥库被重置或文件已更换。请编辑连接后重新保存密码。': 'The saved password can’t be decrypted; the keyring may have been reset or the file replaced. Edit this connection and save the password again.',

    // RK 设备（USB ADB · 内置 VNC）
    '连接类型': 'Connection type',
    'RK 远程桌面': 'RK Remote Desktop',
    'USB ADB · 内置 VNC': 'USB ADB · Built-in VNC',
    'RK 设备': 'RK device',
    '内置 VNC · 跟随设备分辨率': 'Built-in VNC · Device resolution',
    'VNC 桌面': 'VNC desktop',
    '已打开 RK 远程桌面': 'RK Remote Desktop opened',
    '内置 VNC 远程桌面已打开；关闭窗口后将自动释放 ADB 端口转发。': 'Built-in VNC remote desktop opened. Closing the window releases the ADB port forward automatically.',
    'ADB 序列号': 'ADB serial',
    'VNC 端口': 'VNC port',
    '序列号': 'Serial',
    '例如 0123456789ABCDEF': 'e.g. 0123456789ABCDEF',
    '例如 RK 调试板': 'e.g. RK dev board',
    '通过 USB ADB 连接 RK 设备，并打开内置 VNC 远程桌面。': 'Connect to an RK device over USB ADB and open the built-in VNC remote desktop.',
    'USB ADB 直连：填写 RK 板卡的 ADB 序列号。连接时自动通过本机 ADB 转发，并打开内置 VNC 远程桌面，支持鼠标与键盘直接操作；画面分辨率跟随 RK 端 Weston 设置，无需在 RK 上安装客户端。': 'Direct USB ADB: enter the RK board’s ADB serial. Remote Helper creates a local ADB port forward and opens the built-in VNC remote desktop with direct mouse and keyboard input, at the resolution configured on the RK device (Weston); no client is needed on the RK device.',
    'ADB 序列号包含不支持的字符。': 'The ADB serial contains unsupported characters.',
    'ADB 序列号包含不支持的字符。示例：0123456789ABCDEF': 'The ADB serial contains unsupported characters. Example: 0123456789ABCDEF',
    '请填写 ADB 序列号': 'Enter the ADB serial',
    '内置 ADB 工具不可用。请重新安装完整客户端，或确认安全软件没有隔离程序文件。': 'The built-in ADB tool is unavailable. Reinstall the full client, or check that security software has not quarantined app files.',
    '没有找到这台 RK 设备。请确认 USB 线已连接、设备已开启 USB 调试（或 ADB 网络调试），并且 adb devices 能看到该序列号。': 'This RK device wasn’t found. Check the USB cable, that USB debugging (or ADB over network) is enabled, and that adb devices lists this serial.',
    'RK 设备尚未授权这台电脑的 USB 调试。请在 RK 设备上确认授权弹窗，或检查设备 ADB 配置后重试。': 'The RK device hasn’t authorized USB debugging for this PC. Accept the authorization prompt on the device, or check its ADB settings, then try again.',
    'RK 设备当前处于离线状态。请重新插拔 USB 线或重启设备的 ADB 服务后重试。': 'The RK device is offline. Reconnect the USB cable or restart ADB on the device, then try again.',
    '无法通过 ADB 连接这台 RK 设备。请确认设备在线、USB 调试已开启且 ADB 驱动正常，然后重试。': 'Couldn’t connect to this RK device over ADB. Confirm that it is online, USB debugging is enabled, and the ADB driver works, then try again.',
    '无法创建到 RK 设备 VNC（5900）的 ADB 端口转发。请确认设备上的 Weston VNC 已启动并监听相应端口。': 'Couldn’t create an ADB port forward to the RK device’s VNC service (5900). Check that Weston VNC is running and listening on that port.',
    'ADB 命令执行超时，请检查 USB 连接后重试。': 'The ADB command timed out. Check the USB connection and try again.',
    '本机 VNC 远程桌面服务启动失败。请检查本机 127.0.0.1 回环网络与防火墙后重试。': 'The local VNC remote desktop service couldn’t start. Check the local 127.0.0.1 loopback network and firewall, then try again.',
    '无法启动内置 VNC 远程桌面通道。请确认内置 ADB 工具可用、USB 连接正常后重试。': 'Couldn’t start the built-in VNC remote desktop channel. Make sure the bundled ADB tool is available and the USB connection works, then try again.',
    '无法打开内置 VNC 远程桌面窗口。请确认本机 WebView 组件可用，并查看本机日志。': 'Couldn’t open the built-in VNC remote desktop window. Make sure the local WebView component is available and check the local logs.',

    // 通过 USB 探索设备
    '通过 USB 查找设备的 IP 地址或 ADB 序列号': 'Find a device’s IP address or ADB serial over USB',
    '探索 USB 设备': 'Discover USB devices',
    '连接 USB 设备': 'Connect USB device',
    '通过 USB 查找设备，并取得下一步需要的 IP 地址或 ADB 序列号。': 'Find connected devices over USB and get the IP address or ADB serial you need next.',
    '重新扫描': 'Scan again',
    'USB 设备探索失败，请检查 USB 连接后重试。': 'USB device discovery failed. Check the USB connection and try again.',
    '探索超时，请检查 USB 连接后重新扫描。': 'Discovery timed out. Check the USB connection and scan again.',
    'RK3576 设备': 'RK3576 device',
    'Rockchip 设备': 'Rockchip device',
    'ADB 设备': 'ADB device',
    'NVIDIA Orin USB 设备': 'NVIDIA Orin USB device',
    'NVIDIA USB 设备': 'NVIDIA USB device',
    '需读取地址': 'Address needed',
    '读取后显示': 'Read to show',
    '读取局域网地址': 'Read LAN address',
    '读取 NVIDIA USB 设备的局域网地址': 'Read the NVIDIA USB device’s LAN address',
    '请输入这台设备的 SSH 用户名和密码。仅用于本次通过 USB 读取网络接口，不会保存到卡片。': 'Enter this device’s SSH username and password. They are used only for this USB network lookup and are not saved to the card.',
    'SSH 用户名': 'SSH username',
    'SSH 密码': 'SSH password',
    '正在读取…': 'Reading…',
    '读取地址': 'Read address',
    '检测到 NVIDIA USB 设备。USB 直连地址不是局域网地址；请读取这台设备的可用局域网 IPv4 后再创建卡片。': 'An NVIDIA USB device was detected. Its direct USB address is not a LAN address. Read the device’s available LAN IPv4 before adding a card.',
    '请输入这台设备的用户名和密码。': 'Enter this device’s username and password.',
    '读取失败，请检查设备的用户名、密码和连接状态后重试。': 'Could not read the address. Check the device’s username, password, and connection, then try again.',
    '设备未返回可用的局域网地址。': 'The device did not return a usable LAN address.',
    '无法登录 USB 设备，请检查这台设备的用户名和密码。': 'Could not sign in to the USB device. Check its username and password.',
    '无法通过 USB 连接设备，请检查数据线和设备状态后重试。': 'Could not reach the device over USB. Check the cable and device, then try again.',
    '已连接 USB，但设备没有可用的局域网 IPv4 地址。请先为设备配置 Wi-Fi 或以太网。': 'USB is connected, but the device has no usable LAN IPv4 address. Configure Wi-Fi or Ethernet first.',
    'USB 网络设备': 'USB network device',
    '已有卡片': 'Already saved',
    '已保存的连接': 'Saved connection',
    '可创建': 'Ready to add',
    '可先保存': 'Can save now',
    '等待授权': 'Awaiting authorization',
    '无设备访问权限': 'No USB device permission',
    '离线': 'Offline',
    '未识别': 'Unrecognized',
    '不自动创建': 'Not auto-created',
    '不可用': 'Unavailable',
    '已保存在卡片「{alias}」中。可直接使用已有卡片，不会重复创建。': 'Already saved in the card “{alias}”. Use the existing card; no duplicate will be created.',
    '已识别为 RK3576，可通过 ADB 连接内置 VNC，无需填写 IP。': 'Detected as RK3576. You can connect to its built-in VNC over ADB without entering an IP address.',
    '已识别为支持远程桌面的 USB 网络设备，但远程桌面端口暂时未响应。可先保存地址，待远程桌面就绪后再连接。': 'Detected a USB network device that supports Remote Desktop, but its Remote Desktop port isn’t responding yet. You can save the address and connect once Remote Desktop is ready.',
    '已通过 USB 网络取得地址，远程桌面端口可达。': 'Got the address over the USB network, and the Remote Desktop port is reachable.',
    '设备已枚举，但尚未允许这台电脑进行 USB 调试。请在设备上确认授权弹窗后重新扫描。': 'The device is detected but hasn’t allowed USB debugging from this PC. Accept the authorization prompt on the device, then scan again.',
    'ADB 显示设备离线。请重新插拔 USB 线或检查设备后重新扫描。': 'ADB reports the device as offline. Reconnect the USB cable or check the device, then scan again.',
    '系统拒绝了这台电脑的 USB 设备访问权限。请检查系统的 udev 权限规则后重新扫描。': 'The system denied this PC access to the USB device. Check the system’s udev permission rules, then scan again.',
    'ADB 当前状态无法用于连接，请检查设备后重新扫描。': 'ADB is in a state that can’t be used for a connection. Check the device and scan again.',
    '检测到 USB 网络接口，但无法确认它是远程桌面设备。可查看设备网络配置，或手动添加地址。': 'A USB network interface was detected, but it couldn’t be confirmed as a Remote Desktop device. Check the device’s network configuration or add its address manually.',
    '检测到 Rockchip ADB 设备，但当前仅自动创建 RK3576 的内置 VNC 连接。': 'A Rockchip ADB device was detected, but only RK3576 built-in VNC connections are offered automatically.',
    '检测到 ADB 设备，但未能识别为支持的设备，暂不自动创建。': 'An ADB device was detected but not recognized as supported, so it won’t be added automatically.',
    '未能识别此设备的连接方式。': 'This device’s connection type couldn’t be recognized.',
    '内置 ADB 工具不可用，无法扫描 ADB 设备。': 'The built-in ADB tool is unavailable, so ADB devices can’t be scanned.',
    'ADB 扫描超时，ADB 设备信息可能不完整。': 'The ADB scan timed out; ADB device information may be incomplete.',
    'ADB 设备扫描失败，仍可查看 USB 网络设备。': 'ADB device scanning failed. USB network devices are still shown.',
    '无法读取本机 USB 网络接口，仍可查看 ADB 设备。': 'Couldn’t read the local USB network interfaces. ADB devices are still shown.',
    'USB 接口信息读取不完整，请重新扫描或查看本机日志。': 'Some USB interface information couldn’t be read. Scan again or check the local logs.',
    '部分 USB 信息未能读取': 'Some USB information couldn’t be read',
    '查看已有卡片': 'View saved card',
    '预填创建卡片': 'Add card with details filled in',
    '正在探索 USB 设备': 'Discovering USB devices',
    '正在读取本机的 ADB 和 USB 网络接口，请稍候…': 'Reading this PC’s ADB and USB network interfaces. Please wait…',
    '无法探索 USB 设备': 'Couldn’t discover USB devices',
    '请确认 USB 线已连接，然后点击“重新扫描”。': 'Make sure the USB cable is connected, then select “Scan again”.',
    '没有发现 USB 设备': 'No USB devices found',
    '请确认设备已通过 USB 连接，并且 USB 网络或 USB 调试已启用。': 'Make sure the device is connected over USB and that USB networking or USB debugging is enabled.',
    '原卡片已不存在，正在重新扫描…': 'The saved card no longer exists. Scanning again…',
    '已定位到已有卡片': 'Located the saved card',

    // 只读体检与准备计划
    '远程桌面体检': 'Remote Desktop health check',
    '正在读取设备状态': 'Reading device status',
    '通过 SSH 只读检查系统、远程桌面组件、TLS、用户服务与 3389 可达性；不安装、不重启、不改设置。': 'Checks the operating system, Remote Desktop components, TLS, user services, and TCP 3389 reachability over SSH in read-only mode. Nothing is installed, restarted, or changed.',
    '后台没有返回体检结果。': 'The backend did not return a health report.',
    '体检未完成': 'Health check incomplete',
    '此连接没有已保存的密码。请编辑连接、保存密码后再体检。': 'This connection has no saved password. Edit the connection, save its password, and check again.',
    '请先在此连接中填写用于 SSH 登录的用户名。': 'Enter a username for SSH on this connection first.',
    '体检仅支持默认 RDP 端口 3389。': 'The health check supports only the default RDP port, 3389.',
    '当前环境不支持只读体检。': 'Read-only health checks are not supported in this environment.',
    '当前客户端缺少 SSH 组件，无法体检。': 'This client lacks the SSH component required for a health check.',
    '无法取得体检结果，请确认设备在线后重试。': 'Couldn’t get the health report. Confirm the device is online and try again.',
    '当前设备不在已知支持基线内。本次只读取状态，未修改设备。': 'This device is outside the known supported baseline. Only status was read; nothing was changed.',
    '远端服务能力与 3389 端口可达性均通过；这只是登录前检查，RDP 认证、证书与桌面会话仍由客户端验证。': 'Remote service checks and TCP 3389 reachability passed. This is a pre-login check only; the RDP client still verifies authentication, certificates, and the desktop session.',
    '远端服务已就绪，但本机无法连接 3389。请检查设备网络、防火墙或端口转发；不要反复重新配置设备。': 'The remote service is ready, but this PC cannot connect to TCP 3389. Check the device network, firewall, or port forwarding instead of reconfiguring the device repeatedly.',
    '尚未就绪。以下为只读体检结果与按需准备计划；本次体检没有执行这些动作。': 'Not ready yet. Below are the read-only results and an on-demand setup plan. The health check did not execute any of these actions.',
    '需要注意': 'Attention',
    '当前系统或桌面尚未被策略支持，未修改设备。': 'This operating system or desktop is not yet supported by the setup policy. No changes were made.',
    '自动准备目前仅支持 Ubuntu 22.04 / 24.04 的 GNOME 桌面。': 'Automatic setup currently supports only the GNOME desktop on Ubuntu 22.04 / 24.04.',
    '无法识别设备当前的桌面环境，未修改设备。': 'The current desktop environment could not be identified. No changes were made.',
    '设备本地能力已就绪，但本机无法连接 3389。请检查网络、防火墙或端口映射；重复准备不会修改设备。': 'The device’s local capabilities are ready, but this PC cannot connect to TCP 3389. Check the network, firewall, or port forwarding; running setup again will not change the device.',
    '远端服务、TLS、监听及所需显示/密钥环检查通过；本机 3389 端口可达。尚需 RDP 客户端完成登录握手。': 'Remote service, TLS, listener, and required display/keyring checks passed; TCP 3389 is reachable from this PC. The RDP client still needs to complete the sign-in handshake.',
    '远端服务、TLS、监听及所需显示/密钥环检查通过；尚需确认本机到 3389 的网络可达性，并由 RDP 客户端完成登录握手。': 'Remote service, TLS, listener, and required display/keyring checks passed. This PC still needs to confirm TCP 3389 reachability and complete the RDP sign-in handshake.',
    '存在自动准备不会越过的阻断项，请先处理警告后重新体检。': 'There are blockers automatic setup will not bypass. Resolve the warnings, then run the health check again.',
    '发现未满足的能力；仅准备计划中标记的动作，不重新执行已确认可跳过的动作。': 'Some capabilities are not met. Only actions marked in the plan will run; actions already confirmed as unnecessary are skipped.',
    '显示配置不在已知基线，自动准备会停止且不会重启图形会话。': 'The display configuration is outside the known baseline. Automatic setup will stop without restarting the graphical session.',
    '无法读取显示输出数，自动准备会停止且不会修改显示配置。': 'The display output count could not be read. Automatic setup will stop without changing the display configuration.',
    '无法确认登录密钥环状态，自动准备会停止。': 'The login keyring state could not be confirmed. Automatic setup will stop.',
    '远程桌面软件包已安装，但缺少 grdctl 配置工具；自动准备不会重装或修改该软件包，请先修复软件源中的组件。': 'The Remote Desktop package is installed but the grdctl tool is missing. Automatic setup will not reinstall or modify the package; repair the component from its software source first.',
    '存在无法读取的远程桌面能力；重新体检并确认状态前不会执行准备动作。': 'Some Remote Desktop capabilities could not be read. Setup actions will not run until a new health check confirms their state.',
    '远端服务已就绪，但本机无法连接 3389；TCP 探测不等同于 RDP 握手，请检查网络、防火墙或端口转发。': 'The remote service is ready, but this PC cannot connect to TCP 3389. A TCP probe is not an RDP handshake; check the network, firewall, or port forwarding.',
    '操作系统与桌面': 'Operating system & desktop',
    'GNOME 桌面会话': 'GNOME desktop session',
    '远程桌面软件包': 'Remote Desktop package',
    'grdctl 配置工具': 'grdctl configuration tool',
    'TLS 证书与密钥': 'TLS certificate & key',
    '远程桌面服务启用状态': 'Remote Desktop service enabled',
    '远程桌面服务运行状态': 'Remote Desktop service running',
    '远端 3389 监听': 'Remote listener on 3389',
    '桌面显示输出': 'Desktop display output',
    '登录密钥环': 'Login keyring',
    '正常': 'OK', '待准备': 'Needs setup', '未知': 'Unknown', '已阻止': 'Blocked',
    '能力': 'Capabilities', '准备计划': 'Setup plan',
    '将执行': 'Will run', '本次跳过': 'Skipped', '可能需要设备 sudo': 'Device sudo may be required',
    '安装远程桌面组件': 'Install Remote Desktop components',
    '仅在软件包缺失时安装。': 'Install only when the Remote Desktop package is missing.',
    '软件包': 'Package',
    '准备登录密钥环恢复': 'Prepare login keyring recovery',
    '仅适用于已确认的 Orin NX / Nano / GNOME 42 无屏基线。': 'Only for a confirmed headless Orin NX / Nano / GNOME 42 baseline.',
    '登录凭据': 'Sign-in credentials',
    '配置虚拟显示': 'Configure virtual display',
    '仅适用于已确认的无屏基线，并可能重启图形会话。': 'Only for a confirmed headless baseline; may restart the graphical session.',
    '图形会话': 'Graphical session',
    '配置远程桌面与 TLS': 'Configure Remote Desktop & TLS',
    '确保证书、非“仅查看”模式和远程桌面启用。': 'Ensure TLS, view-only mode off, and Remote Desktop enabled.',
    '用户设置': 'User settings',
    '设置本次登录凭据': 'Set sign-in credentials for this connection',
    '密码只通过隐藏的 SSH 终端输入，不直接出现在本报告中。': 'The password is entered only in a hidden SSH terminal and never appears in this report.',
    '启动远程桌面服务': 'Start Remote Desktop service',
    '启用并重新加载用户级服务，使配置生效。': 'Enable and reload the user service so the settings take effect.',
    '用户服务': 'User service',
    '存在未知项，自动准备不会越过这些条件；请先确认设备基线与桌面、密钥环状态。': 'Some items are unknown. Automatic setup will not bypass them; confirm the device baseline, desktop, and keyring state first.',
    '网络可达性是本机到设备 TCP 3389 的探测，不等同于 RDP 协议握手。': 'Reachability is a TCP 3389 probe from this PC, not an RDP protocol handshake.',
    '确认计划后，可为该连接开启“自动准备远程桌面”，再点击连接执行。': 'To execute this plan, enable “Set up Remote Desktop automatically” on the connection, then select Connect.',
    '重新体检': 'Check again',

    // 设备信息：独立于体检的只读硬件/系统快照
    '设备信息': 'Device information',
    '刷新信息': 'Refresh information',
    '正在读取设备信息': 'Reading device information',
    '只读查询设备型号、系统、处理器、内存、存储与网络信息；不安装软件、不重启、不改设置。': 'Reads the device model, operating system, processor, memory, storage, and network information in read-only mode. Nothing is installed, restarted, or changed.',
    '后台没有返回设备信息。': 'The backend did not return any device information.',
    '信息读取未完成': 'Device information unavailable',
    '无法读取设备信息，请确认设备在线后重试。': 'Couldn’t read device information. Confirm the device is online and try again.',
    '无法读取设备信息，请确认设备在线、用户名和密码正确后重试。': 'Couldn’t read device information. Confirm the device is online and the username and password are correct, then try again.',
    '无法读取设备信息。此连接没有可用的已保存密码，且未能通过同一地址的 ADB 读取；请检查连接信息后重试。': 'Couldn’t read device information. This connection has no usable saved password, and ADB at the same address was unavailable. Check the connection and try again.',
    '无法通过 ADB 读取设备信息，请确认设备在线且 ADB 已授权后重试。': 'Couldn’t read device information over ADB. Confirm the device is online and ADB is authorized, then try again.',
    '设备未接受只读信息查询，请确认设备在线且 ADB 已授权后重试。': 'The device did not accept the read-only information query. Confirm it is online and ADB is authorized, then try again.',
    '设备 SSH 主机密钥发生变化，已拒绝读取设备信息。请先核实设备身份。': 'The device’s SSH host key changed, so the information request was rejected. Verify the device identity first.',
    '设备没有返回可展示的信息，请稍后重试。': 'The device did not return any information to display. Try again later.',
    '设备没有返回完整的只读信息，请稍后重试。': 'The device did not return a complete read-only snapshot. Try again later.',
    '设备没有返回足够的系统信息，请稍后重试。': 'The device did not return enough system information. Try again later.',
    '设备没有提供可校验的 SSH 主机密钥，已拒绝读取设备信息。': 'The device did not provide a verifiable SSH host key, so the information request was rejected.',
    'SSH 已连接，但设备没有完成只读信息查询，请稍后重试。': 'SSH connected, but the device did not complete the read-only information query. Try again later.',
    '无法通过 SSH 读取设备信息，请确认设备在线、用户名和密码正确后重试。': 'Couldn’t read device information over SSH. Confirm the device is online and the username and password are correct, then try again.',
    '读取设备信息时发生内部错误，请稍后重试。': 'An internal error occurred while reading device information. Try again later.',
    '读取说明': 'Read-only notice',
    '部分信息未能通过首选通道读取，已使用只读替代方式。': 'Some information could not be read over the preferred transport; a read-only alternative was used.',
    '没有可用的已保存密码，以下信息通过同一地址的 ADB 只读获取。': 'No usable saved password is available. The information below was read over ADB at the same address.',
    'SSH 只读查询未完成，以下信息通过同一地址的 ADB 只读获取。': 'The read-only SSH query did not complete. The information below was read over ADB at the same address.',
    'SSH 只读查询超时，以下信息通过同一地址的 ADB 只读获取。': 'The read-only SSH query timed out. The information below was read over ADB at the same address.',
    '只读查询，不修改设备设置': 'Read-only query · no device settings changed',
    '设备标识': 'Device',
    '系统': 'System',
    '硬件资源': 'Hardware resources',
    '网络': 'Network',
    '读取连接': 'Query transport',
    '设备型号': 'Device model',
    '硬件平台': 'Hardware platform',
    '操作系统': 'Operating system',
    '内核版本': 'Kernel version',
    '系统架构': 'Architecture',
    'Jetson Linux': 'Jetson Linux',
    '主机名': 'Hostname',
    '已运行': 'Uptime',
    '处理器': 'Processor',
    '内存': 'Memory',
    '根分区': 'Root filesystem',
    '设备 IP': 'Device IP',
    '读取通道': 'Transport',
    '连接目标': 'Endpoint',
    '截取远端设备屏幕': 'Capture the remote screen',
    '截图': 'Screenshot',
    'SSH': 'SSH',
    '终端': 'Terminal',
    'SSH 终端与文件互传（需要已保存用户名和密码）': 'SSH terminal and file transfer (requires a saved username and password)',
    '无法打开 SSH 工作台': 'Could not open SSH Workspace',
    'SSH 终端和文件互传需要连接中已保存的用户名和密码。请编辑连接后重试。': 'SSH terminal and file transfer need a saved username and password. Edit the connection and try again.',
    '打开中…': 'Opening…',
    '重启远端设备（需要确认）': 'Restart the remote device (confirmation required)',
    '重启': 'Restart',
    '后台没有返回截图文件。': 'The backend did not return a screenshot file.',
    '预览不可用，请打开图片查看。': 'Preview unavailable. Open the image to view it.',
    '保存于本机截图目录': 'Saved in the local screenshot folder',
    '截图失败': 'Screenshot failed',
    '已发送重启请求': 'Restart request sent',
    '重启失败': 'Restart failed',
    '无法打开截图目录': 'Couldn’t open the screenshot folder',
    '无法打开截图': 'Couldn’t open the screenshot',
    '远端桌面截图预览': 'Remote desktop screenshot preview',
    '重启远端设备？': 'Restart the remote device?',
    '请确认要重启的设备。': 'Confirm which device you want to restart.',
    '将向这台远端设备发送重启指令。远程桌面连接和正在运行的任务会中断，其他连接也可能暂时掉线。': 'This sends a restart command to the remote device. Remote sessions and running tasks will be interrupted, and other connections may drop temporarily.',
    '适用于 RDP 与 RK 连接。重启后请等待设备重新上线；只有点击“确认重启”后才会执行。': 'Applies to RDP and RK connections. Wait for the device to come back online. Nothing happens unless you select “Confirm restart”.',
    '确认重启': 'Confirm restart',
    '远端屏幕截图': 'Remote screen capture',
    '已取得远端设备当前屏幕，并保存到本机。': 'Captured the current remote screen and saved it on this PC.',
    '打开截图目录': 'Open screenshot folder',
    '打开图片': 'Open image',
    // 连接诊断：只读检查、历史与脱敏导出
    '连接诊断': 'Connection diagnostics', '重新检查': 'Check again', '正在检查连接状态': 'Checking connection status', '读取已保存的配置、端口可达性与本机连接历史；不安装、不重启、不改设置。': 'Reads the saved configuration, port reachability, and local connection history. Nothing is installed, restarted, or changed.', '后台没有返回诊断结果。': 'The backend did not return a diagnostic result.', '诊断未完成': 'Diagnostics incomplete', '无法读取诊断结果，请确认设备在线后重试。': 'Couldn’t read diagnostics. Confirm the device is online and try again.', '导出脱敏报告': 'Export redacted report', '已导出并复制脱敏报告': 'Redacted report exported and copied', '导出诊断报告失败': 'Couldn’t export diagnostic report', '后台没有返回诊断报告。': 'The backend did not return a diagnostic report.', '基础检查': 'Basic checks', '未知检查项': 'Unknown check', '通过': 'Passed', '需关注': 'Attention', '异常': 'Issue', '提示': 'Info', '已保存登录凭据': 'Saved sign-in credentials', '远程桌面端口可达': 'Remote Desktop port reachable', 'SSH 端口可达': 'SSH port reachable', 'USB ADB 设备状态': 'USB ADB device status', '基础检查通过': 'Basic checks passed', '发现异常项目': 'An issue was found', '有需要关注的项目': 'Some checks need attention', '当前状态检查通过。ADB 已就绪不代表 VNC 服务一定可用。': 'Current status checks passed. An available ADB device does not guarantee that the VNC service is working.', '当前基础检查通过。端口可达不等同于远程登录成功。': 'Basic checks passed. A reachable port does not mean the remote sign-in succeeded.', '以下结果来自本机当前探测。修改网络或设备环境后，可重新检查。': 'These results come from the current local checks. Check again after changing the network or device environment.', '最近连接（最多 10 条）': 'Recent connections (up to 10)', '暂无连接记录。连接失败或自动准备结束后，结果会显示在这里。': 'No connection records yet. Results appear here after a connection fails or automatic setup finishes.', '诊断只读取状态与本机历史，不会重启、安装或修改远端设置。导出的报告会脱敏，不包含密码、私钥、令牌、完整地址或用户名。': 'Diagnostics only read status and local history; they do not restart, install, or change remote settings. Exported reports are redacted and omit passwords, private keys, tokens, full addresses, and usernames.', '未提供错误信息': 'No error details provided', '直接连接': 'Direct connection', '成功': 'Success', '失败': 'Failed',
    // RK USB 引导 Wi-Fi
    'Wi‑Fi 设置': 'Wi‑Fi settings',
    'Wi‑Fi 密码': 'Wi‑Fi password',
    '输入 8–63 位 Wi‑Fi 密码': 'Enter the 8–63 character Wi‑Fi password',
    '仅显示 WPA/WPA2 个人网络': 'WPA/WPA2 Personal networks only',
    '可用网络': 'Available networks',
    '当前已连接': 'Currently connected',
    '连接成功，已保存到设备': 'Connected and saved on this device',
    '已连接': 'Connected',
    '已保存': 'Saved',
    '尚未获取 IP 地址': 'No IP address yet',
    'SSH 可连接': 'SSH reachable',
    'SSH 未从当前电脑连通': 'SSH not reachable from this computer',
    '未检测到 SSH 服务': 'SSH service not detected',
    '收起网络列表': 'Hide networks',
    '切换网络': 'Switch network',
    '输入密码': 'Enter password',
    '信号很强': 'Excellent signal',
    '信号良好': 'Good signal',
    '信号一般': 'Fair signal',
    '信号较弱': 'Weak signal',
    '正在查看无线网络…': 'Reading wireless networks…',
    '正在连接 Wi‑Fi…': 'Connecting to Wi‑Fi…',
    '正在验证密码并获取 IP，通常需要几秒。请不要断开 USB。': 'Verifying the password and requesting an IP address. This usually takes a few seconds. Keep the USB cable connected.',
    '连接失败会自动恢复原网络。': 'If the connection fails, the original network will be restored automatically.',
    '通过 USB 读取设备状态，不会中断当前连接。': 'Reads device status over USB without interrupting the current connection.',
    '密码只发送到这台 RK 设备，不保存到本机。': 'The password is sent only to this RK device and is not saved on this computer.',
    '无法读取 Wi‑Fi': 'Couldn’t read Wi‑Fi',
    '没有发现可用的 Wi‑Fi，请移近路由器后重新扫描。': 'No available Wi‑Fi found. Move closer to the router and scan again.',
    '没有找到该 Wi‑Fi，请重新扫描后再试。': 'That Wi‑Fi network wasn’t found. Scan again and retry.',
    '返回': 'Back',
    '重试': 'Retry',
    '操作未完成，请稍后重试。': 'The operation didn’t finish. Try again shortly.',
    '通过 USB 配置 Wi‑Fi 仅适用于已保存的 RK ADB 连接。': 'Wi‑Fi over USB is available only for saved RK ADB connections.',
    '无法通过 USB 读取无线网络，请检查数据线连接后重试。': 'Couldn’t read wireless networks over USB. Check the cable and try again.',
    '设备响应超时，请稍后重试。': 'The device didn’t respond in time. Try again shortly.',
    '此设备暂时不支持通过 USB 配置 Wi‑Fi。': 'This device doesn’t yet support Wi‑Fi setup over USB.',
    'Wi‑Fi 密码需为 8–63 位英文字符、数字或常用符号。': 'Use 8–63 English letters, digits, or common symbols for the Wi‑Fi password.',
    '请输入 Wi‑Fi 密码。': 'Enter the Wi‑Fi password.',
    '无法加入该 Wi‑Fi，请检查密码是否正确后重试。': 'Couldn’t join that Wi‑Fi network. Check the password and try again.',
    '该 Wi‑Fi 已保存。如需更换密码，请先在设备上忘记该网络，再重新扫描。': 'This network is already saved. To change its password, first forget it on the device, then scan again.',
    '暂不支持此加密方式，请选择 WPA/WPA2 个人网络。': 'This security type isn’t supported. Choose a WPA/WPA2 Personal network.',
    'Wi‑Fi 名称无效，请重新扫描后选择网络。': 'The Wi‑Fi name is invalid. Scan again and choose a network.',
    '暂时无法扫描附近的 Wi‑Fi，请稍后重试。': 'Couldn’t scan nearby Wi‑Fi networks. Try again shortly.',
    '已恢复原网络，但设备无法保存 Wi‑Fi 配置。请稍后重试。': 'The original network was restored, but the device couldn’t save the Wi‑Fi profile. Try again shortly.',
    '已恢复原网络，但新网络没有分配到 IP 地址。请检查路由器 DHCP 后重试。': 'The original network was restored, but the new network didn’t provide an IP address. Check the router’s DHCP service and try again.',
    '连接未成功，已恢复原网络。请稍后重试。': 'The connection failed and the original network was restored. Try again shortly.'
  };

  const patterns = [
    [/^第 (\d+) 条配置无效：(.+)$/, (m) => 'Invalid configuration entry ' + m[1] + ': ' + core(m[2])],
    [/^不支持的连接类型：(.+)$/, (m) => 'Unsupported connection type: ' + m[1]],
    [/^已读取 (\d+) 条连接。配置不含凭据，可复制保存或带到另一台电脑导入。$/, (m) => 'Loaded ' + m[1] + (m[1] === '1' ? ' connection' : ' connections') + '. This configuration contains no credentials and can be copied or imported on another computer.'],
    [/^导入完成：新增 (\d+) 条，跳过 (\d+) 条已有或重复连接。新卡片不含凭据，连接前请编辑并填写密码或密钥。$/, (m) => 'Import complete: added ' + m[1] + '; skipped ' + m[2] + '. New cards contain no credentials; edit them and enter a password or key before connecting.'],
    [/^校验通过：将新增 (\d+) 条，跳过 (\d+) 条已有或重复连接。确认后才会写入本机。$/, (m) => 'Validated: will add ' + m[1] + (m[1] === '1' ? ' connection' : ' connections') + '; skipped ' + m[2] + ' existing or duplicate ' + (m[2] === '1' ? 'connection' : 'connections') + '. Nothing is written until you confirm.'],
    [/^恢复完成：新增 (\d+) 条，跳过 (\d+) 条已有或重复连接。原有连接未被覆盖或删除，敏感输入已从界面清除。$/, (m) => 'Restore complete: added ' + m[1] + (m[1] === '1' ? ' connection' : ' connections') + '; skipped ' + m[2] + ' existing or duplicate ' + (m[2] === '1' ? 'connection' : 'connections') + '. Existing connections were not overwritten or deleted, and sensitive input was cleared from the interface.'],
    [/^(\d+) 台 · 按顺序$/, (m) => m[1] + (m[1] === '1' ? ' jump host · in order' : ' jump hosts · in order')],
    [/^(\d+) 条 · 仅本机$/, (m) => m[1] + (m[1] === '1' ? ' rule · loopback only' : ' rules · loopback only')],
    [/^截取远端屏幕 (.+)$/, (m) => 'Capture screen for ' + m[1]],
    [/^重启远端设备 (.+)$/, (m) => 'Restart remote device ' + m[1]],
    [/^打开 SSH 工作台 (.+)$/, (m) => 'Open SSH Workspace for ' + m[1]],
    [/^发现新版本 v(.+)$/, (m) => 'Update available: v' + m[1]],
    [/^已启动 (.+)$/, (m) => 'Started ' + (EN[m[1]] || m[1])],
    [/^已删除「(.+)」$/, (m) => 'Deleted “' + m[1] + '”'],
    [/^默认 (.+)$/, (m) => 'Default: ' + (EN[m[1]] || m[1])],
    [/^无法启动 FreeRDP：(.+)$/, (m) => 'Couldn’t start FreeRDP: ' + m[1]],
    [/^无法初始化本机密码保护：(.+)$/, (m) => 'Couldn’t initialize local password protection: ' + m[1]],
    [/^取消置顶 (.+)$/, (m) => 'Unpin ' + m[1]],
    [/^置顶 (.+)$/, (m) => 'Pin ' + m[1]],
    [/^复制地址 (.+)$/, (m) => 'Copy address ' + m[1]],
    [/^编辑 (.+)$/, (m) => 'Edit ' + m[1]],
    [/^删除 (.+)$/, (m) => 'Delete ' + m[1]],
    [/^错误代码  (.+)$/, (m) => 'Error code  ' + m[1]],
    [/^缺少会话令牌，请关闭窗口后重新运行 (.+?)。$/, (m) => 'Missing session token. Close this window and reopen ' + m[1] + '.'],
    [/^无法连接到应用后台，请关闭窗口后重新运行 (.+?)。$/, (m) => 'Couldn’t reach the app backend. Close this window and reopen ' + m[1] + '.'],
    [/^请关闭此窗口，重新运行 (.+?) 打开桌面应用。$/, (m) => 'Close this window and reopen ' + m[1] + ' to start the desktop app.'],
    [/^需要再次连接时，重新运行 (.+?)。$/, (m) => 'To connect again, reopen ' + m[1] + '.'],
    [/^这台设备已经保存在卡片「(.+)」中，请直接使用已有卡片。$/, (m) => 'This device is already saved in the card “' + m[1] + '”. Use the existing card.'],
    [/^无法读取 ADB 设备 (.+) 的板卡平台信息：(.+)$/, (m) => 'Couldn’t read the board platform for ADB device ' + m[1] + ': ' + m[2]],
    [/^USB 网络接口 (.+?) 尚无可用设备地址。$/, (m) => 'The USB network interface ' + m[1] + ' doesn’t have a usable device address yet.'],
    [/^检测到 (\d+) 个 USB 网络接口指向 (.+?)，无法据此区分物理设备；请一次只连接一台。$/, (m) => m[1] + ' USB network interfaces point to ' + m[2] + ', so the physical devices can’t be distinguished this way. Connect only one at a time.'],
    [/^USB 接口信息读取不完整，请重新扫描或查看本机日志。$/, () => 'Some USB interface information couldn’t be read. Scan again or check the local logs.'],
    [/^应用后台返回错误（HTTP (\d+)）。$/, (m) => 'The app backend returned an error (HTTP ' + m[1] + ').'],
    [/^无法打开项目主页，请在浏览器中访问 (.+)。$/, (m) => 'Couldn’t open the project page. Open ' + m[1] + ' in your browser.'],
    [/^无法打开浏览器，请手动访问 (.+)。$/, (m) => 'Couldn’t open the browser. Visit ' + m[1] + ' manually.'],
    [/^保存后由(.+?)加密在本机私有数据目录；连接时仅由后台通过标准输入交给 FreeRDP，不出现在命令行中。自动准备会经 SSH 将账号密码用于设备 sudo 与 GNOME RDP；Jetson Orin NX \/ Nano 无屏适配另在设备 \/etc\/gnome-rdp\/keyring-password 保存仅 root 可读的登录密钥环密码副本，用于开机恢复 RDP 凭据。不保存密码仍可普通连接。$/, (m) => 'Saved passwords are encrypted in the private local data directory by ' + (EN[m[1]] || m[1]) + '; when connecting, only the backend passes them to FreeRDP over standard input, never on the command line. Automatic setup uses the account and password over SSH for sudo and GNOME RDP. The Jetson Orin NX / Nano headless adapter also keeps a root-only login keyring password copy at /etc/gnome-rdp/keyring-password to restore RDP credentials after boot. Regular connections work without saving a password.']
  ];

  let memoryLanguage = 'zh';
  let current = 'zh';
  let observer = null;
  const origins = new WeakMap();

  function normalize(lang) { return lang === 'en' ? 'en' : 'zh'; }
  function loadLanguage() {
    try { return normalize(global.localStorage && global.localStorage.getItem(STORAGE_KEY)); }
    catch (e) { return memoryLanguage; }
  }
  function saveLanguage(lang) {
    memoryLanguage = lang;
    try { if (global.localStorage) global.localStorage.setItem(STORAGE_KEY, lang); } catch (e) { /* 存储被禁用时仅在本次会话生效 */ }
  }
  function core(text) {
    if (Object.prototype.hasOwnProperty.call(EN, text)) return EN[text];
    for (const [pattern, format] of patterns) {
      const match = text.match(pattern);
      if (match) return format(match);
    }
    return text;
  }
  function translate(raw) {
    if (current !== 'en' || !raw || !/[\u3400-\u9fff]/.test(raw)) return raw;
    const match = raw.match(/^(\s*)([\s\S]*?)(\s*)$/);
    const translated = core(match[2]);
    return translated === match[2] ? raw : match[1] + translated + match[3];
  }
  function skipElement(el) {
    return !el || el.nodeType !== 1 ? false : !!el.closest('[data-no-translate]');
  }
  function textNode(node) {
    const entry = origins.get(node);
    if (current === 'zh') {
      if (!entry) return;
      const value = node.nodeValue;
      const original = value === entry.rendered ? entry.source : value;
      if (value !== entry.rendered) origins.delete(node);
      if (original !== null && node.nodeValue !== original) node.nodeValue = original;
      return;
    }
    if (entry && node.nodeValue === entry.rendered) return;
    const source = node.nodeValue;
    const rendered = translate(source);
    if (rendered === source) { origins.delete(node); return; }
    origins.set(node, { source: source, rendered: rendered });
    node.nodeValue = rendered;
  }
  const ATTRIBUTES = ['placeholder', 'title', 'aria-label'];
  function attribute(el, name) {
    if (!el.hasAttribute(name)) return;
    let entries = origins.get(el);
    const key = '@' + name;
    const entry = entries && entries[key];
    if (current === 'zh') {
      if (!entry) return;
      if (el.getAttribute(name) === entry.rendered) el.setAttribute(name, entry.source);
      else { delete entries[key]; if (!Object.keys(entries).length) origins.delete(el); }
      return;
    }
    if (entry && el.getAttribute(name) === entry.rendered) return;
    const source = el.getAttribute(name);
    const rendered = translate(source);
    if (rendered === source) {
      if (entries) { delete entries[key]; if (!Object.keys(entries).length) origins.delete(el); }
      return;
    }
    entries = entries || {};
    entries[key] = { source: source, rendered: rendered };
    origins.set(el, entries);
    el.setAttribute(name, rendered);
  }
  function walk(root) {
    if (!root) return;
    if (root.nodeType === 3) { if (!skipElement(root.parentElement)) textNode(root); return; }
    if (root.nodeType !== 1 && root.nodeType !== 9 && root.nodeType !== 11) return;
    if (root.nodeType === 1 && skipElement(root)) return;
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT, {
      acceptNode(node) {
        if (node.nodeType === 1) return skipElement(node) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_ACCEPT;
        const parent = node.parentElement;
        if (!parent || /^(SCRIPT|STYLE|NOSCRIPT)$/.test(parent.tagName)) return NodeFilter.FILTER_REJECT;
        return NodeFilter.FILTER_ACCEPT;
      }
    });
    let node = walker.currentNode;
    while (node) {
      if (node.nodeType === 3) textNode(node);
      else ATTRIBUTES.forEach(name => attribute(node, name));
      node = walker.nextNode();
    }
  }
  function buttons() {
    document.querySelectorAll('[data-language]').forEach(btn => {
      btn.setAttribute('aria-pressed', btn.dataset.language === current ? 'true' : 'false');
    });
  }
  function setLanguage(lang, persist) {
    current = normalize(lang);
    if (persist !== false) saveLanguage(current);
    document.documentElement.lang = current === 'en' ? 'en' : 'zh-CN';
    document.documentElement.dataset.language = current;
    if (!observer) walk(document);
    else {
      // 切换时先恢复/应用已有节点；之后业务重绘出的中文由观察器接管。
      walk(document.body || document.documentElement);
      const title = document.querySelector('title');
      if (title) walk(title);
    }
    buttons();
    return current;
  }
  function init() {
    if (observer) return current;
    current = loadLanguage();
    observer = new MutationObserver(records => {
      for (const record of records) {
        if (record.type === 'childList') record.addedNodes.forEach(walk);
        else if (record.type === 'characterData') {
          if (record.target.nodeType === 3 && !skipElement(record.target.parentElement)) textNode(record.target);
        } else if (record.type === 'attributes') {
          if (!skipElement(record.target)) attribute(record.target, record.attributeName);
        }
      }
    });
    observer.observe(document.documentElement, {
      subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ATTRIBUTES
    });
    document.documentElement.lang = current === 'en' ? 'en' : 'zh-CN';
    document.documentElement.dataset.language = current;
    buttons();
    return current;
  }

  global.RemoteHelperI18n = {
    init: init,
    setLanguage: setLanguage,
    normalize: normalize,
    t: text => translate(text),
    get language() { return current; },
    storageKey: STORAGE_KEY
  };
})(window);
