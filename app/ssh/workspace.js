(function () {
  'use strict';

  const $ = (id) => document.getElementById(id);
  const I18N = {
    zh: {
      appTitle: 'SSH 工作台', connecting: '正在连接…', connected: '已连接', closing: '正在断开…', disconnected: '连接已断开', failed: '连接失败',
      terminalTitle: '终端', clearTitle: '清空终端视图', clear: '清屏', filesTitle: '文件互传', refreshTitle: '刷新文件列表',
      upTitle: '上一级目录', homeTitle: '主目录', goTitle: '转到路径', upload: '上传', download: '下载', newFolder: '新建文件夹', rename: '重命名', delete: '删除', compress: '压缩…', extract: '解压到当前目录',
      uploading: '正在上传', downloading: '正在下载', compressing: '正在压缩', extracting: '正在解压', uploadDone: '上传完成', downloadDone: '下载完成', compressDone: '压缩完成', extractDone: '解压完成', skipped: '已跳过 {n} 个符号链接', canceled: '已取消', canceling: '正在取消…', failedShort: '操作失败',
      verifyChecksum: 'SHA-256', verifying: '正在校验 SHA-256', verifiedSuffix: '已校验 SHA-256', verifyTitle: '传输后比较本地与远端 SHA-256。仅对单个文件上传或下载生效；校验不一致时不会替换目标文件。',
      cancel: '取消', dismiss: '关闭', colName: '名称', colSize: '大小', colModified: '修改时间', loadingFiles: '正在读取远端目录…', encrypted: 'SFTP 加密传输',
      openingTitle: '正在打开 SSH 会话', openingText: '通过加密通道连接终端…', openingMore: '正在启动交互式 Shell 与 SFTP 服务…',
      emptyTitle: '此文件夹为空', emptyHint: '上传文件，或在左侧终端中创建内容', loadMore: '显示更多项目（还有 {n} 项）',
      count: '{n} 个项目', countOne: '1 个项目', pathLabel: '远端路径', filesLabel: '远端文件',
      newFolderTitle: '新建文件夹', newFolderMsg: '在当前目录中创建一个新文件夹。', newFolderPlaceholder: '文件夹名称', newFolderLabel: '文件夹名称', create: '创建',
      renameTitle: '重命名', renameMsg: '为所选项目输入一个新名称。', renamePlaceholder: '新名称', renameLabel: '新名称', save: '保存',
      deleteFileTitle: '删除文件？', deleteFileMsg: '将永久删除文件 “{name}”。此操作无法撤销。', deleteFolderTitle: '删除文件夹？', deleteFolderMsg: '将永久删除文件夹 “{name}” 及其中所有内容。此操作无法撤销。', deleteAction: '删除',
      cancelModal: '取消', nameRequired: '名称不能为空。', ready: '连接成功',
      folderCreated: '已创建文件夹', renamed: '已重命名', deleted: '已删除', listFailedTitle: '无法读取此目录', retryHint: '检查路径或连接后重试',
      uploadPickTitle: '选择要上传到的位置', noSelection: '请先选择一个文件或文件夹。', selectFileDownload: '请选择一个文件进行下载。', folderDownloadHint: '文件夹不能直接下载，请进入后选择文件。',
      selectionReleased: '会话已断开，文件操作不可用。', terminalClosed: '远端 Shell 已退出。可以关闭本窗口后重新连接。', terminalFailed: 'SSH 会话遇到错误。',
      contextMenuLabel: '文件操作', compressTitle: '压缩为归档', compressMsg: '将 “{name}” 打包并上传到当前目录。输入压缩包名称，扩展名将自动补充：', compressLabel: '压缩包名称', compressFormat: '压缩格式', compressPlaceholder: '压缩包名称（不含扩展名）', compressAction: '开始压缩', compressNameRequired: '请输入压缩包名称。',
      extractTitle: '解压到当前目录？', extractMsg: '将 “{name}” 解压到当前目录下新建的 “{folder}” 文件夹。不会覆盖已有文件或文件夹。', extractAction: '开始解压',
      errArchiveInvalid: '压缩包已损坏、包含重复条目或格式无效，无法解压。', errArchiveUnsupported: '不支持此类型、符号链接或特殊文件。', errArchiveUnsafe: '归档包含不安全的路径、链接或重复名称，已拒绝处理。', errArchiveUnsafeName: '名称包含当前系统不支持的字符，或存在仅大小写不同的同名项目。', errArchiveTooLarge: '文件数量、总大小或可用空间超出安全限制。', errArchiveFormat: '不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。', errLocalIo: '本地暂存或保存失败，请检查磁盘空间、权限或同名已打开文件。', errNotDirectory: '所选项目不是文件夹。', errTransferBusy: '已有文件正在处理，请等待完成或先取消。',
      copyHint: 'SSH 终端', languageTitle: '切换界面语言',
      windowControls: '窗口控制', minimize: '最小化', maximize: '最大化', restore: '还原', close: '关闭',
      errCredentials: 'SSH 终端和文件互传需要连接中已保存的用户名和密码。请返回编辑连接后重试。',
      errAuth: 'SSH 登录失败，请检查用户名和密码。', errConnect: '无法连接设备的 SSH 服务，请检查网络或稍后重试。',
      errHostKey: '设备的 SSH 主机密钥发生变化，已拒绝连接。请先核实设备身份。', errUnavailable: '当前平台暂不支持 SSH 工作台。', errUi: '无法打开 SSH 工作台，请检查 WebView2 运行环境。',
      errSftp: '设备未开放 SFTP 文件服务，终端仍可使用。', errTerminal: '终端组件初始化失败，请重新打开 SSH 工作台。',
      errInvalidPath: '远端路径无效，请输入以 / 或 ~ 开头的绝对路径。', errInvalidName: '名称不能为空、不能是 . 或 ..，也不能包含 /。',
      errProtected: '系统目录及主目录本身受到保护，不能删除或重命名。', errNotFound: '远端路径不存在或已被移除。', errExists: '目标位置已存在同名文件或文件夹。',
      errRemoteExists: '远端已存在同名文件，请先重命名或删除它。', errPermission: '远端没有权限执行该操作。', errIsDirectory: '不能直接下载文件夹，请选择其中的文件。',
      errBusy: '已有文件正在传输，请等待完成或先取消。', errRecursive: '删除文件夹需要确认同时删除其中的内容。', errTooLarge: '终端输入片段过大。',
      errSftpFailed: '远端文件操作失败。', errTransfer: '传输失败，请检查远端连接与本地文件权限。', errCanceled: '传输已取消。', errGeneric: '操作未能完成，请重试。', errChecksum: '传输后的 SHA-256 校验不一致，未替换目标文件。',
      dirMissing: '目录不可用。'
    },
    en: {
      appTitle: 'SSH Workspace', connecting: 'Connecting…', connected: 'Connected', closing: 'Disconnecting…', disconnected: 'Disconnected', failed: 'Connection failed',
      terminalTitle: 'Terminal', clearTitle: 'Clear terminal viewport', clear: 'Clear', filesTitle: 'File Transfer', refreshTitle: 'Refresh file list',
      upTitle: 'Parent folder', homeTitle: 'Home folder', goTitle: 'Go to path', upload: 'Upload', download: 'Download', newFolder: 'New folder', rename: 'Rename', delete: 'Delete', compress: 'Compress…', extract: 'Extract to this folder',
      uploading: 'Uploading', downloading: 'Downloading', compressing: 'Compressing', extracting: 'Extracting', uploadDone: 'Upload complete', downloadDone: 'Download complete', compressDone: 'Compression complete', extractDone: 'Extraction complete', skipped: '{n} symbolic links skipped', canceled: 'Canceled', canceling: 'Canceling…', failedShort: 'Operation failed',
      verifyChecksum: 'SHA-256', verifying: 'Verifying SHA-256', verifiedSuffix: 'SHA-256 verified', verifyTitle: 'Compare local and remote SHA-256 after transferring each single file. The target is not replaced if verification fails.',
      cancel: 'Cancel', dismiss: 'Dismiss', colName: 'Name', colSize: 'Size', colModified: 'Modified', loadingFiles: 'Reading remote directory…', encrypted: 'Encrypted SFTP',
      openingTitle: 'Opening SSH session', openingText: 'Connecting over an encrypted channel…', openingMore: 'Starting the interactive shell and SFTP service…',
      emptyTitle: 'This folder is empty', emptyHint: 'Upload a file or create content in the terminal', loadMore: 'Show more items ({n} remaining)',
      count: '{n} items', countOne: '1 item', pathLabel: 'Remote path', filesLabel: 'Remote files',
      newFolderTitle: 'New folder', newFolderMsg: 'Create a folder in the current remote directory.', newFolderPlaceholder: 'Folder name', newFolderLabel: 'Folder name', create: 'Create',
      renameTitle: 'Rename', renameMsg: 'Enter a new name for the selected item.', renamePlaceholder: 'New name', renameLabel: 'New name', save: 'Save',
      deleteFileTitle: 'Delete file?', deleteFileMsg: 'The file “{name}” will be permanently deleted. This cannot be undone.', deleteFolderTitle: 'Delete folder?', deleteFolderMsg: 'The folder “{name}” and everything inside it will be permanently deleted. This cannot be undone.', deleteAction: 'Delete',
      cancelModal: 'Cancel', nameRequired: 'A name is required.', ready: 'Connected',
      folderCreated: 'Folder created', renamed: 'Renamed', deleted: 'Deleted', listFailedTitle: 'Could not read this directory', retryHint: 'Check the path or connection and try again',
      uploadPickTitle: 'Choose a destination', noSelection: 'Select a file or folder first.', selectFileDownload: 'Select a file to download.', folderDownloadHint: 'Folders cannot be downloaded directly. Open it and select a file.',
      selectionReleased: 'The session is disconnected; file operations are unavailable.', terminalClosed: 'The remote shell has exited. Close this window to reconnect.', terminalFailed: 'The SSH session encountered an error.',
      contextMenuLabel: 'File actions', compressTitle: 'Compress to archive', compressMsg: 'Pack “{name}” and upload it to this folder. Enter a name; the extension is added automatically:', compressLabel: 'Archive name', compressFormat: 'Archive format', compressPlaceholder: 'Archive name (without extension)', compressAction: 'Compress', compressNameRequired: 'Enter an archive name.',
      extractTitle: 'Extract into this folder?', extractMsg: '“{name}” will be extracted into a new “{folder}” folder here. Existing files and folders will not be overwritten.', extractAction: 'Extract',
      errArchiveInvalid: 'This archive is damaged, has duplicate entries, or is not a valid archive.', errArchiveUnsupported: 'This type, symbolic link, or special file is not supported.', errArchiveUnsafe: 'The archive contains an unsafe path, link, or duplicate name and was rejected.', errArchiveUnsafeName: 'A name is not supported on this system, or two items differ only by letter case.', errArchiveTooLarge: 'The file count, total size, or free space exceeds the safety limit.', errArchiveFormat: 'Unsupported archive format. Use ZIP, TAR, or TAR.GZ.', errLocalIo: 'Could not write local staging files. Check free space, permissions, or open files.', errNotDirectory: 'The selected item is not a folder.', errTransferBusy: 'Another file operation is in progress. Wait or cancel it first.',
      copyHint: 'SSH Terminal', languageTitle: 'Switch interface language',
      windowControls: 'Window controls', minimize: 'Minimize', maximize: 'Maximize', restore: 'Restore', close: 'Close',
      errCredentials: 'SSH terminal and file transfer need a saved username and password. Edit the connection and try again.',
      errAuth: 'SSH sign-in failed. Check the username and password.', errConnect: 'Could not connect to the SSH service. Check the network or try again.',
      errHostKey: 'The device SSH host key changed. The connection was refused for safety. Verify the device first.', errUnavailable: 'SSH Workspace is not available on this platform.', errUi: 'Could not open the SSH workspace. Check that WebView2 is available.',
      errSftp: 'The device does not offer SFTP. The terminal is still available.', errTerminal: 'Could not initialize the terminal component. Reopen the SSH workspace.',
      errInvalidPath: 'Invalid remote path. Enter an absolute path starting with / or ~.', errInvalidName: 'Names cannot be empty, "." or "..", or contain a slash.',
      errProtected: 'System directories and the home directory itself are protected from deletion or renaming.', errNotFound: 'The remote path does not exist or was removed.', errExists: 'An item with that name already exists here.',
      errRemoteExists: 'A remote file with the same name already exists. Rename or remove it first.', errPermission: 'The remote account does not have permission for this action.', errIsDirectory: 'Folders cannot be downloaded directly. Select a file inside.',
      errBusy: 'Another transfer is already running. Wait for it to finish or cancel it first.', errRecursive: 'Deleting a folder requires confirming that its contents will be deleted too.', errTooLarge: 'The terminal input chunk is too large.',
      errSftpFailed: 'The remote file operation failed.', errTransfer: 'The transfer failed. Check the remote connection and local file permissions.', errCanceled: 'The transfer was canceled.', errGeneric: 'The operation could not be completed. Try again.', errChecksum: 'The transferred SHA-256 checksum did not match. The target file was not replaced.',
      dirMissing: 'The directory is unavailable.'
    }
  };

  let lang = 'zh';
  try { const saved = localStorage.getItem('rh.ssh.lang'); if (saved === 'en' || saved === 'zh') lang = saved; } catch (_) { /* storage may be disabled */ }

  function t(key, arg, arg2) {
    const table = I18N[lang] || I18N.zh;
    let value = table[key];
    if (value === undefined) value = I18N.zh[key];
    if (value === undefined) return key;
    if (arg !== undefined) value = value.replace('{n}', String(arg)).replace('{name}', String(arg));
    if (arg2 !== undefined) value = value.replace('{folder}', String(arg2));
    return value;
  }

  const ERROR_KEYS = {
    SSH_CREDENTIALS_MISSING: 'errCredentials', SSH_AUTH_FAILED: 'errAuth', SSH_CONNECT_FAILED: 'errConnect', SSH_HOST_KEY_CHANGED: 'errHostKey',
    SSH_UI_UNAVAILABLE: 'errUi', SFTP_CONNECT_FAILED: 'errSftp', INVALID_PATH: 'errInvalidPath', INVALID_NAME: 'errInvalidName',
    PROTECTED_PATH: 'errProtected', PATH_NOT_FOUND: 'errNotFound', PATH_EXISTS: 'errExists', REMOTE_EXISTS: 'errRemoteExists',
    PERMISSION_DENIED: 'errPermission', IS_DIRECTORY: 'errIsDirectory', TRANSFER_BUSY: 'errBusy', DIRECTORY_DELETE_CONFIRMATION: 'errRecursive',
    INPUT_TOO_LARGE: 'errTooLarge', SFTP_FAILED: 'errSftpFailed', SSH_OPERATION_FAILED: 'errGeneric', TERMINAL_NOT_READY: 'errGeneric',
    TRANSFER_FAILED: 'errTransfer', TRANSFER_CANCELED: 'errCanceled', ARCHIVE_INVALID: 'errArchiveInvalid', ARCHIVE_UNSUPPORTED: 'errArchiveUnsupported',
    ARCHIVE_UNSAFE: 'errArchiveUnsafe', ARCHIVE_UNSAFE_NAME: 'errArchiveUnsafeName', ARCHIVE_TOO_LARGE: 'errArchiveTooLarge', UNSUPPORTED_ARCHIVE: 'errArchiveFormat',
    LOCAL_IO_FAILED: 'errLocalIo', NOT_DIRECTORY: 'errNotDirectory', TRANSFER_CHECKSUM_MISMATCH: 'errChecksum'
  };

  function errorText(err) {
    const key = err && ERROR_KEYS[err.code];
    if (lang === 'en' && key) return t(key);
    if (err && typeof err.message === 'string' && err.message.trim() && (lang === 'zh' || !key)) return err.message;
    return t(key || 'errGeneric');
  }

  const dom = {
    split: $('split'), filesPane: document.querySelector('.files-pane'), terminalHost: $('terminalHost'), overlay: $('terminalOverlay'), overlayIcon: $('overlayIcon'), overlayTitle: $('overlayTitle'), overlayText: $('overlayText'),
    statusDot: $('statusDot'), targetLabel: $('targetLabel'), headerState: $('headerState'), termFootDot: $('termFootDot'), termFootText: $('termFootText'), dimensions: $('termDimensions'), protocolPill: $('protocolPill'), securityLabel: $('securityLabel'),
    langBtn: $('langBtn'), windowControls: $('windowControls'), clearBtn: $('clearBtn'), refreshBtn: $('refreshBtn'), upBtn: $('upBtn'), homeBtn: $('homeBtn'), pathForm: $('pathForm'), pathInput: $('pathInput'),
    uploadBtn: $('uploadBtn'), newFolderBtn: $('newFolderBtn'), verifyChecksum: $('verifyChecksum'), fileContextMenu: $('fileContextMenu'),
    transferCard: $('transferCard'), transferKind: $('transferKind'), transferPercent: $('transferPercent'), transferName: $('transferName'), transferTrack: $('progressTrack'), transferBar: $('progressBar'), transferBytes: $('transferBytes'), transferSpeed: $('transferSpeed'), transferCancel: $('transferCancel'),
    fileList: $('fileList'), itemCount: $('itemCount'), loadMoreWrap: $('loadMoreWrap'), loadMoreBtn: $('loadMoreBtn'), resizer: $('resizer'),
    modal: $('modal'), modalTitle: $('modalTitle'), modalMessage: $('modalMessage'), modalInput: $('modalInput'), modalLabel: $('modalLabel'), modalSelect: $('modalSelect'), modalSelectLabel: $('modalSelectLabel'), modalCancel: $('modalCancel'), modalConfirm: $('modalConfirm'), toastRegion: $('toastRegion')
  };

  let sessionState = 'connecting';
  let sessionInfo = { host: '', alias: '', username: '', home: '' };
  let failureMessage = '';
  let terminal = null;
  let fitAddon = null;
  let terminalInitialized = false;
  let fitPending = 0;
  let requestSeq = 0;
  const pending = new Map();
  const encoder = new TextEncoder();
  const PAGE_SIZE = 300;
  let modalState = null;
  let contextEntry = null;
  let transfer = null;
  let verifyPref = false;
  try { verifyPref = localStorage.getItem('rh.ssh.verify') === '1'; } catch (_) { /* storage may be disabled */ }
  let transferTimer = 0;
  let windowMaximized = false;
  const finishedTransfers = new Set();
  const files = { path: '', home: '', parent: '/', entries: [], selected: '', loaded: false, loading: false, token: 0, limit: PAGE_SIZE };

  // ── Native bridge ──────────────────────────────────────
  function sendRaw(message) {
    try {
      if (typeof window.__rhSshPost === 'function') window.__rhSshPost(JSON.stringify(message));
      else if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage(message);
    } catch (_) { /* the native window may be closing */ }
  }

  function request(kind, payload) {
    return new Promise((resolve, reject) => {
      const id = 'req-' + (++requestSeq);
      pending.set(id, { resolve, reject });
      sendRaw(Object.assign({ t: kind, id }, payload || {}));
    });
  }

  function dispatch(message) {
    if (!message || typeof message !== 'object') return;
    switch (message.t) {
      case 'ready':
        sessionInfo = { host: message.host || '', alias: message.alias || '', username: message.username || '', home: message.home || '', transport: message.transport || 'ssh' };
        files.home = sessionInfo.home;
        if (typeof message.maximized === 'boolean') setWindowMaximized(message.maximized);
        applyTransportLabels();
        updateTarget();
        startFiles();
        return;
      case 'window':
        if (typeof message.maximized === 'boolean') setWindowMaximized(message.maximized);
        return;
      case 'output': writeTerminal(message.d); return;
      case 'shell': handleShell(message.state, message.message); return;
      case 'reply': {
        const entry = pending.get(message.id);
        if (!entry) return;
        pending.delete(message.id);
        if (message.ok) entry.resolve(message.result || {});
        else entry.reject(message.error || { code: 'SSH_OPERATION_FAILED', message: '' });
        return;
      }
      case 'transfer': handleTransfer(message); return;
      default: return;
    }
  }
  window.__rhSshReceive = function (payload) {
    try { dispatch(typeof payload === 'string' ? JSON.parse(payload) : payload); }
    catch (_) { /* ignore malformed host messages */ }
  };
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (event) => {
      try { dispatch(typeof event.data === 'string' ? JSON.parse(event.data) : event.data); }
      catch (_) { /* ignore malformed host messages */ }
    });
  }

  // ── Integrated window controls (native desktop only) ───
  const nativeHost = !!(window.chrome && window.chrome.webview);
  if (nativeHost) document.documentElement.dataset.frameless = '1';

  function setWindowMaximized(value) {
    windowMaximized = value === true;
    document.documentElement.dataset.windowMaximized = windowMaximized ? '1' : '0';
    updateWindowLabels();
  }

  function updateWindowLabels() {
    if (!dom.windowControls) return;
    dom.windowControls.setAttribute('aria-label', t('windowControls'));
    document.querySelectorAll('[data-window-action]').forEach(btn => {
      const action = btn.dataset.windowAction;
      const name = action === 'toggle-maximize' ? t(windowMaximized ? 'restore' : 'maximize') : t(action);
      btn.setAttribute('aria-label', name);
      btn.setAttribute('title', name);
    });
  }

  if (nativeHost) {
    const sendWindowAction = (action, extra) => sendRaw(Object.assign({ t: 'window', action }, extra || {}));
    document.querySelectorAll('[data-window-action]').forEach(btn => btn.addEventListener('click', () => sendWindowAction(btn.dataset.windowAction)));
    // WebView2 receives pointer input before the native window frame. Forward
    // caption gestures explicitly so the painted title bar can drag the window.
    const titlebar = document.querySelector('.titlebar');
    if (titlebar) {
      titlebar.addEventListener('pointerdown', event => {
        if (event.button !== 0 || windowMaximized || event.target.closest('button, input, a, [role="button"]')) return;
        event.preventDefault();
        sendWindowAction('begin-drag');
      });
      titlebar.addEventListener('dblclick', event => {
        if (event.button !== 0 || event.target.closest('button, input, a, [role="button"]')) return;
        event.preventDefault();
        sendWindowAction('toggle-maximize');
      });
    }
    // WebView2 receives pointer input before the native window frame. Forward
    // the six CSS pixel resize border to the host's native resize loop.
    document.addEventListener('pointerdown', event => {
      if (event.button !== 0 || windowMaximized) return;
      const edge = 6;
      const width = document.documentElement.clientWidth, height = document.documentElement.clientHeight;
      const left = event.clientX <= edge, right = event.clientX >= width - edge;
      const top = event.clientY <= edge, bottom = event.clientY >= height - edge;
      if (!left && !right && !top && !bottom) return;
      const vertical = top ? 'top' : bottom ? 'bottom' : '';
      const horizontal = left ? 'left' : right ? 'right' : '';
      const name = vertical && horizontal ? vertical + '-' + horizontal : vertical || horizontal;
      event.preventDefault();
      event.stopPropagation();
      sendWindowAction('begin-resize', { edge: name });
    }, true);
  }
  window.addEventListener('rh-window-state', event => setWindowMaximized(!!(event.detail && event.detail.maximized)));

  // ── Terminal ───────────────────────────────────────────
  function bytesToBase64(bytes) {
    let binary = '';
    const block = 0x8000;
    for (let i = 0; i < bytes.length; i += block) binary += String.fromCharCode.apply(null, bytes.subarray(i, i + block));
    return btoa(binary);
  }

  function base64ToBytes(text) {
    const binary = atob(text);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    return bytes;
  }

  function createTerminal() {
    if (typeof Terminal !== 'function' || !window.FitAddon || typeof FitAddon.FitAddon !== 'function') {
      handleShell('error', 'xterm'); return;
    }
    terminal = new Terminal({
      cursorBlink: true, cursorStyle: 'bar', cursorWidth: 1, fontFamily: '"Cascadia Mono", "JetBrains Mono", "SFMono-Regular", Consolas, "Liberation Mono", monospace',
      fontSize: 13.5, lineHeight: 1.22, letterSpacing: 0, scrollback: 12000, allowProposedApi: false, convertEol: false, disableStdin: true,
      theme: { background: '#0d141d', foreground: '#d7e2ed', cursor: '#f2ad6a', cursorAccent: '#0d141d', selectionBackground: '#2d4b65', selectionInactiveBackground: '#22384c',
        black: '#202b37', red: '#ee8484', green: '#7fca9f', yellow: '#e7bf7a', blue: '#82b4ec', magenta: '#c599e8', cyan: '#72c7cf', white: '#d7e2ed',
        brightBlack: '#697b8e', brightRed: '#ff9f9f', brightGreen: '#9de4b9', brightYellow: '#ffe09a', brightBlue: '#a2caf7', brightMagenta: '#dcb4f5', brightCyan: '#95e1e8', brightWhite: '#f2f6fa' }
    });
    fitAddon = new FitAddon.FitAddon();
    terminal.loadAddon(fitAddon);
    terminal.open(dom.terminalHost);
    terminal.onData((data) => {
      if (sessionState !== 'connected') return;
      const bytes = encoder.encode(data);
      if (bytes.length && bytes.length <= 131072) sendRaw({ t: 'input', d: bytesToBase64(bytes) });
    });
    terminal.onResize(({ cols, rows }) => {
      dom.dimensions.textContent = cols + ' × ' + rows;
      if (terminalInitialized) sendRaw({ t: 'resize', cols, rows });
    });
    const fit = () => {
      cancelAnimationFrame(fitPending);
      fitPending = requestAnimationFrame(() => {
        if (!terminal || !dom.terminalHost.clientWidth) return;
        try { fitAddon.fit(); dom.dimensions.textContent = terminal.cols + ' × ' + terminal.rows; } catch (_) { /* hidden or closing */ }
      });
    };
    if (typeof ResizeObserver === 'function') new ResizeObserver(fit).observe(dom.terminalHost);
    window.addEventListener('resize', fit);
    if (document.fonts && document.fonts.ready) document.fonts.ready.then(fit).catch(() => {});
    fit();
    requestAnimationFrame(() => {
      fitAddon.fit();
      dom.dimensions.textContent = terminal.cols + ' × ' + terminal.rows;
      terminalInitialized = true;
      sendRaw({ t: 'init', cols: terminal.cols, rows: terminal.rows });
    });
  }

  function writeTerminal(base64) {
    if (!terminal || typeof base64 !== 'string' || !base64) return;
    try { terminal.write(base64ToBytes(base64)); } catch (_) { /* ignore truncated final output */ }
  }

  function handleShell(state, message) {
    if (!state) return;
    if (state === 'open') { failureMessage = ''; setSessionState('connected'); return; }
    if (state === 'closed') { setSessionState('closed'); return; }
    failureMessage = message === 'xterm' ? t('errTerminal') : (message || '');
    setSessionState('failed');
  }

  function setSessionState(state) {
    sessionState = state;
    if (terminal) {
      try { terminal.options.disableStdin = state !== 'connected'; } catch (_) { /* ignore */ }
    }
    updateSessionUi();
    syncToolbar();
    if (state === 'closed' || state === 'failed') {
      files.loading = false;
      syncToolbar();
    }
  }

  function updateTarget() {
    if (!sessionInfo.host) { dom.targetLabel.textContent = (isAdbSession() ? 'ADB' : 'SSH') + ' · ' + (lang === 'zh' ? (isAdbSession() ? 'USB 设备会话' : '安全远程会话') : 'secure remote session'); return; }
    dom.targetLabel.textContent = sessionInfo.username + '@' + sessionInfo.host
      + (sessionInfo.alias && sessionInfo.alias !== sessionInfo.host ? '  /  ' + sessionInfo.alias : '');
    dom.targetLabel.title = dom.targetLabel.textContent;
  }

  function isAdbSession() { return sessionInfo.transport === 'adb'; }

  function applyTransportLabels() {
    if (!isAdbSession()) return;
    const title = document.querySelector('.brand-title [data-i18n="appTitle"]');
    if (title) title.textContent = lang === 'zh' ? 'RK 终端与文件' : 'RK Terminal & Files';
    dom.protocolPill.textContent = 'USB ADB · Shell + cat';
    dom.securityLabel.textContent = lang === 'zh' ? 'USB ADB · 无需 SSH 服务' : 'USB ADB · no SSH service required';
  }

  function updateSessionUi() {
    const dotClass = sessionState === 'connected' ? 'connected' : (sessionState === 'failed' ? 'failed' : sessionState);
    dom.statusDot.className = 'target-dot ' + dotClass;
    dom.termFootDot.className = 'pulse-dot ' + dotClass;
    dom.headerState.className = 'session-state ' + (sessionState === 'connecting' ? '' : sessionState);
    dom.termFootText.className = sessionState === 'connecting' ? '' : dotClass;
    const label = sessionState === 'connected' ? t('connected') : sessionState === 'failed' ? t('failed') : sessionState === 'closed' ? t('disconnected') : t('connecting');
    dom.headerState.lastElementChild.textContent = label;
    dom.termFootText.textContent = label;
    dom.overlay.classList.toggle('hidden', sessionState === 'connected');
    dom.overlay.classList.toggle('error', sessionState === 'failed');
    dom.overlay.classList.toggle('closed', sessionState === 'closed');
    if (sessionState === 'failed' || sessionState === 'closed') {
      const glyph = sessionState === 'failed'
        ? '<span class="error-glyph"><svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v6M12 16.5v.2"/></svg></span>'
        : '<span class="closed-glyph"><svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="M5 7l7 5-7 5M13 17h6"/></svg></span>';
      dom.overlayIcon.innerHTML = glyph;
      dom.overlayTitle.textContent = sessionState === 'failed' ? t('failed') : t('disconnected');
      dom.overlayText.textContent = sessionState === 'failed' ? (failureMessage || t('terminalFailed')) : t('terminalClosed');
    } else if (sessionState === 'connecting') {
      dom.overlayIcon.innerHTML = '<span class="spinner"></span>';
      dom.overlayTitle.textContent = sessionInfo.host ? t('openingMore') : t('openingTitle');
      dom.overlayText.textContent = sessionInfo.host ? dom.targetLabel.textContent : t('openingText');
    }
  }

  // ── Files ──────────────────────────────────────────────
  function startFiles() {
    if (!sessionInfo.home) return;
    navigate(sessionInfo.home || '/');
  }

  async function navigate(path) {
    const token = ++files.token;
    files.loading = true;
    renderFiles();
    syncToolbar();
    try {
      const result = await request('list', { path: path || '' });
      if (token !== files.token) return;
      files.path = result.path || '/';
      files.parent = result.parent || '/';
      files.home = result.home || files.home || '/';
      files.entries = Array.isArray(result.entries) ? result.entries : [];
      files.limit = PAGE_SIZE;
      files.loaded = true;
      files.loading = false;
      if (!files.entries.some((entry) => entry.path === files.selected)) files.selected = '';
      dom.pathInput.value = files.path;
    } catch (err) {
      if (token !== files.token) return;
      files.loading = false;
      files.loaded = false;
      files.entries = [];
      files.selected = '';
      const key = err && ERROR_KEYS[err.code];
      files.listError = lang === 'en' && key ? t(key) : ((err && err.message) || t('errGeneric'));
      dom.pathInput.value = files.path || files.home || '';
      showToast(errorText(err), 'error');
    }
    renderFiles();
    syncToolbar();
  }

  function refreshFiles() {
    if (!files.path) { startFiles(); return; }
    navigate(files.path);
  }

  function formatBytes(value) {
    const number = Number(value) || 0;
    if (number < 1024) return number + ' B';
    const units = ['KB', 'MB', 'GB', 'TB'];
    let size = number / 1024;
    let index = 0;
    while (size >= 1024 && index < units.length - 1) { size /= 1024; index++; }
    return (size >= 100 ? size.toFixed(0) : size >= 10 ? size.toFixed(1) : size.toFixed(2)) + ' ' + units[index];
  }

  function formatTime(seconds) {
    const value = Number(seconds) || 0;
    if (value <= 0) return '—';
    const date = new Date(value * 1000);
    if (Number.isNaN(date.getTime())) return '—';
    try {
      return new Intl.DateTimeFormat(lang === 'zh' ? 'zh-CN' : 'en-GB', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false }).format(date).replace(',', '');
    } catch (_) { return date.toLocaleString(); }
  }

  const FOLDER_ICON = '<svg width="17" height="17" viewBox="0 0 24 24" fill="currentColor" fill-opacity=".18" stroke="currentColor" stroke-width="1.65" stroke-linejoin="round"><path d="M3.5 7.5a2 2 0 0 1 2-2h4l2 2h7a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2Z"/></svg>';
  const FILE_ICON = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.55" stroke-linejoin="round" stroke-linecap="round"><path d="M6 3.5h7l5 5v12H6Z"/><path d="M13 3.5v5h5M9 13h6M9 16.5h4"/></svg>';
  const LINK_MARK = '<svg width="11" height="11" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1" stroke-linecap="round"><path d="M10 14a4 4 0 0 0 5.7 0l2.8-2.8a4 4 0 0 0-5.7-5.7L11.5 6.8M14 10a4 4 0 0 0-5.7 0l-2.8 2.8a4 4 0 0 0 5.7 5.7l1.3-1.3"/></svg>';
  const ERROR_ART = '<span class="empty-art"><svg width="23" height="23" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round"><circle cx="12" cy="12" r="8.5"/><path d="M12 7.5V13M12 16.3v.2"/></svg></span>';
  const EMPTY_ART = '<span class="empty-art"><svg width="23" height="23" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linejoin="round" stroke-linecap="round"><path d="M3.5 7.5a2 2 0 0 1 2-2h4l2 2h7a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2Z"/><path d="M8.5 13h7"/></svg></span>';

  function placeholder(html, text) {
    dom.fileList.replaceChildren();
    const wrap = document.createElement('div');
    wrap.className = 'files-placeholder' + (html.indexOf('spinner') >= 0 ? '' : ' empty');
    wrap.innerHTML = html;
    const label = document.createElement('span');
    label.textContent = text;
    wrap.appendChild(label);
    dom.fileList.appendChild(wrap);
  }

  function renderFiles() {
    hideContextMenu();
    const previousScroll = dom.fileList.scrollTop;
    if (files.loading && !files.loaded) {
      placeholder('<span class="spinner"></span>', t('loadingFiles'));
      dom.loadMoreWrap.hidden = true;
      dom.itemCount.textContent = '—';
      return;
    }
    if (!files.loaded) {
      placeholder(ERROR_ART, files.listError || t('errGeneric'));
      dom.loadMoreWrap.hidden = true;
      dom.itemCount.textContent = '—';
      return;
    }
    dom.loadMoreWrap.hidden = true;
    if (!files.entries.length) {
      placeholder(EMPTY_ART + '<span class="placeholder-title"></span><span class="placeholder-hint"></span>', '');
      const holder = dom.fileList.querySelector('.files-placeholder');
      holder.querySelector('.placeholder-title').textContent = t('emptyTitle');
      holder.querySelector('.placeholder-hint').textContent = t('emptyHint');
    } else {
      const fragment = document.createDocumentFragment();
      const visible = files.entries.slice(0, files.limit);
      visible.forEach((entry, index) => {
        const row = document.createElement('div');
        row.className = 'file-row' + (entry.path === files.selected ? ' selected' : '');
        row.setAttribute('role', 'option');
        row.setAttribute('aria-selected', entry.path === files.selected ? 'true' : 'false');
        row.dataset.index = String(index);
        const nameCell = document.createElement('span');
        nameCell.className = 'file-name-cell';
        const icon = document.createElement('span');
        icon.className = 'entry-icon' + (entry.isDir ? ' folder' : '');
        icon.innerHTML = entry.isDir ? FOLDER_ICON : FILE_ICON;
        const name = document.createElement('span');
        name.className = 'entry-name';
        name.textContent = entry.name;
        name.title = entry.name;
        nameCell.append(icon, name);
        if (entry.isSymlink) {
          const link = document.createElement('span');
          link.className = 'link-mark'; link.title = 'Symbolic link'; link.innerHTML = LINK_MARK;
          nameCell.appendChild(link);
        }
        const size = document.createElement('span');
        size.className = 'file-size'; size.textContent = entry.isDir ? '—' : formatBytes(entry.size);
        const modified = document.createElement('span');
        modified.className = 'file-modified'; modified.textContent = formatTime(entry.modified);
        row.append(nameCell, size, modified);
        fragment.appendChild(row);
      });
      dom.fileList.replaceChildren(fragment);
      if (files.entries.length > files.limit) {
        dom.loadMoreWrap.hidden = false;
        dom.loadMoreBtn.textContent = t('loadMore', files.entries.length - files.limit);
      }
      const selectedRow = dom.fileList.querySelector('.file-row.selected');
      if (selectedRow) selectedRow.scrollIntoView({ block: 'nearest' });
      else dom.fileList.scrollTop = previousScroll;
    }
    const total = files.entries.length;
    dom.itemCount.textContent = total === 1 ? t('countOne') : t('count', total);
    dom.itemCount.title = files.path;
  }

  function selectedEntry() {
    return files.entries.find((entry) => entry.path === files.selected) || null;
  }

  function selectFile(path) {
    if (files.selected === path) return;
    files.selected = path;
    for (const row of dom.fileList.querySelectorAll('.file-row')) {
      const entry = files.entries[Number(row.dataset.index)];
      const selected = !!entry && entry.path === path;
      row.classList.toggle('selected', selected);
      row.setAttribute('aria-selected', selected ? 'true' : 'false');
    }
    syncToolbar();
  }

  function transferBusy() {
    return !!transfer && ['started', 'progress', 'running', 'verifying'].includes(transfer.state);
  }

  function syncToolbar() {
    const live = sessionState === 'connected';
    const ready = live && files.loaded && !files.loading;
    const mutable = ready && !transferBusy();
    const selected = selectedEntry();
    dom.refreshBtn.disabled = !live;
    dom.upBtn.disabled = !ready || files.path === '/' || !files.path;
    dom.homeBtn.disabled = !ready || !files.home;
    dom.pathInput.disabled = !live;
    dom.pathForm.querySelector('.go-btn').disabled = !live;
    dom.uploadBtn.disabled = !mutable;
    dom.newFolderBtn.disabled = !mutable;
    dom.verifyChecksum.checked = verifyPref;
    dom.verifyChecksum.disabled = !mutable;
    dom.clearBtn.disabled = !terminal;
    if (!dom.fileContextMenu.hidden) syncContextMenu();
  }

  // ── Dialogs & toasts ───────────────────────────────────
  function openModal(options) {
    if (modalState) closeModal(null);
    return new Promise((resolve) => {
      modalState = { resolve, input: !!options.input, select: options.select || null, danger: !!options.danger, title: options.title, message: options.message };
      dom.modalTitle.textContent = options.title || '';
      dom.modalMessage.textContent = options.message || '';
      dom.modalInput.hidden = !options.input;
      dom.modalLabel.hidden = !options.input;
      dom.modalLabel.textContent = options.label || '';
      dom.modalInput.value = options.value || '';
      dom.modalInput.placeholder = options.placeholder || '';
      dom.modalInput.setAttribute('aria-label', options.label || '');
      dom.modalSelect.hidden = !options.select;
      dom.modalSelectLabel.hidden = !options.select;
      dom.modalSelectLabel.textContent = options.selectLabel || '';
      dom.modalSelect.replaceChildren();
      if (options.select) {
        for (const item of options.select) {
          const option = document.createElement('option');
          option.value = item.value;
          option.textContent = item.label;
          dom.modalSelect.appendChild(option);
        }
        dom.modalSelect.value = options.selectValue || options.select[0].value;
      }
      dom.modalCancel.textContent = options.cancelText || t('cancelModal');
      dom.modalConfirm.textContent = options.confirmText || t('save');
      dom.modalConfirm.className = 'modal-btn ' + (options.danger ? 'danger' : 'primary');
      dom.modal.hidden = false;
      requestAnimationFrame(() => {
        if (options.input) { dom.modalInput.focus(); dom.modalInput.select(); }
        else if (options.select) dom.modalSelect.focus();
        else dom.modalConfirm.focus();
      });
    });
  }

  function closeModal(value) {
    if (!modalState) return;
    const resolve = modalState.resolve;
    modalState = null;
    dom.modal.hidden = true;
    dom.modalSelect.replaceChildren();
    resolve(value);
  }

  function submitModal() {
    if (!modalState) return;
    if (modalState.select) {
      const name = modalState.input ? dom.modalInput.value.trim() : '';
      if (modalState.input && !name) { showToast(t('compressNameRequired'), 'error'); dom.modalInput.focus(); return; }
      closeModal({ name, format: dom.modalSelect.value });
    } else if (modalState.input) {
      const value = dom.modalInput.value.trim();
      if (!value) { showToast(t('nameRequired'), 'error'); dom.modalInput.focus(); return; }
      closeModal(value);
    } else closeModal(true);
  }

  dom.modalCancel.addEventListener('click', () => closeModal(null));
  dom.modalConfirm.addEventListener('click', submitModal);
  dom.modal.addEventListener('mousedown', (event) => { if (event.target === dom.modal) closeModal(null); });
  document.addEventListener('keydown', (event) => {
    if (dom.modal.hidden) return;
    if (event.key === 'Escape') { event.preventDefault(); closeModal(null); }
    else if (event.key === 'Enter' && event.target === dom.modalSelect) { event.preventDefault(); submitModal(); }
    else if (event.key === 'Enter' && !event.isComposing && (modalState && modalState.input || modalState && !modalState.danger)) { event.preventDefault(); submitModal(); }
  });

  function showToast(message, kind) {
    while (dom.toastRegion.children.length >= 3) dom.toastRegion.firstElementChild.remove();
    const toast = document.createElement('div');
    toast.className = 'toast ' + (kind || '');
    toast.setAttribute('role', kind === 'error' ? 'alert' : 'status');
    toast.textContent = message;
    dom.toastRegion.appendChild(toast);
    setTimeout(() => {
      toast.classList.add('leaving');
      setTimeout(() => toast.remove(), 220);
    }, kind === 'error' ? 5200 : 3200);
  }

  // ── File operations ────────────────────────────────────
  const ARCHIVE_PATTERN = /\.(zip|tar|tgz|tar\.gz)$/i;
  function archiveFolder(name) {
    return name.replace(/\.(tar\.gz|tgz|zip|tar)$/i, '');
  }

  function canOperate(entry) {
    return sessionState === 'connected' && files.loaded && !files.loading && !transferBusy() && !!entry
      && files.entries.some((item) => item.path === entry.path);
  }

  function hideContextMenu() {
    dom.fileContextMenu.hidden = true;
    contextEntry = null;
  }

  function syncContextMenu() {
    if (dom.fileContextMenu.hidden) return;
    const entry = contextEntry;
    if (!entry || !canOperate(entry)) { hideContextMenu(); return; }
    for (const button of dom.fileContextMenu.querySelectorAll('button[data-action]')) {
      const action = button.dataset.action;
      if (isAdbSession() && (action === 'compress' || action === 'extract')) { button.hidden = true; continue; }
      button.disabled = (action === 'extract' && (entry.isDir || !ARCHIVE_PATTERN.test(entry.name)))
        || (isAdbSession() && action === 'download' && entry.isDir);
    }
  }

  function openContextMenu(entry, x, y) {
    if (!canOperate(entry)) return;
    hideContextMenu();
    selectFile(entry.path);
    contextEntry = entry;
    dom.fileContextMenu.hidden = false;
    dom.fileContextMenu.style.left = '0px';
    dom.fileContextMenu.style.top = '0px';
    syncContextMenu();
    const rect = dom.fileContextMenu.getBoundingClientRect();
    const margin = 8;
    const left = Math.max(margin, Math.min(x, window.innerWidth - rect.width - margin));
    const top = Math.max(margin, Math.min(y, window.innerHeight - rect.height - margin));
    dom.fileContextMenu.style.left = left + 'px';
    dom.fileContextMenu.style.top = top + 'px';
    const first = dom.fileContextMenu.querySelector('button:not(:disabled)');
    if (first) first.focus({ preventScroll: true });
  }

  async function createFolder() {
    if (sessionState !== 'connected' || !files.loaded || files.loading || transferBusy()) return;
    const name = await openModal({ title: t('newFolderTitle'), message: files.path, input: true, label: t('newFolderLabel'), placeholder: t('newFolderPlaceholder'), confirmText: t('create') });
    if (!name) return;
    try {
      await request('mkdir', { path: files.path, name });
      files.selected = files.path === '/' ? '/' + name : files.path + '/' + name;
      showToast(t('folderCreated'), 'success');
      await navigate(files.path);
    } catch (err) { showToast(errorText(err), 'error'); }
  }

  async function renameEntry(entry) {
    if (!canOperate(entry)) return;
    const value = await openModal({ title: t('renameTitle'), message: entry.name, input: true, value: entry.name, label: t('renameLabel'), placeholder: t('renamePlaceholder'), confirmText: t('save') });
    if (!value || value === entry.name) return;
    try {
      await request('rename', { path: entry.path, newName: value });
      files.selected = files.path === '/' ? '/' + value : files.path + '/' + value;
      showToast(t('renamed'), 'success');
      await navigate(files.path);
    } catch (err) { showToast(errorText(err), 'error'); }
  }

  async function deleteEntry(entry) {
    if (!canOperate(entry)) return;
    const title = t(entry.isDir ? 'deleteFolderTitle' : 'deleteFileTitle');
    const message = t(entry.isDir ? 'deleteFolderMsg' : 'deleteFileMsg', entry.name);
    const accepted = await openModal({ title, message, confirmText: t('deleteAction'), danger: true });
    if (!accepted) return;
    try {
      await request('delete', { path: entry.path, recursive: !!entry.isDir });
      files.selected = '';
      showToast(t('deleted'), 'success');
      await navigate(files.path);
    } catch (err) { showToast(errorText(err), 'error'); }
  }

  async function uploadFiles() {
    if (dom.uploadBtn.disabled) return;
    try {
      const result = await request('upload', { path: files.path, lang, verify: verifyPref });
      if (result && result.canceled === false) dom.transferCancel.focus({ preventScroll: true });
    } catch (err) { showToast(errorText(err), 'error'); }
    syncToolbar();
  }

  async function downloadEntry(entry) {
    if (!canOperate(entry)) return;
    if (isAdbSession() && entry.isDir) { showToast(lang === 'zh' ? 'RK 文件夹打包下载暂未开放，请下载文件或进入目录逐个选择。' : 'Folder download is not available over ADB yet. Open the folder and select files individually.', 'info'); return; }
    try {
      const result = await request('download', { path: entry.path, lang, isDir: !!entry.isDir, verify: verifyPref && !entry.isDir });
      if (result && result.canceled === false) dom.transferCancel.focus({ preventScroll: true });
    } catch (err) { showToast(errorText(err), 'error'); }
    syncToolbar();
  }

  async function compressEntry(entry) {
    if (!canOperate(entry)) return;
    if (isAdbSession()) return;
    const choice = await openModal({
      title: t('compressTitle'), message: t('compressMsg', entry.name), input: true, label: t('compressLabel'),
      placeholder: t('compressPlaceholder'), value: entry.isDir ? entry.name : archiveFolder(entry.name),
      confirmText: t('compressAction'), selectLabel: t('compressFormat'), selectValue: 'zip',
      select: [{ value: 'zip', label: 'ZIP (.zip)' }, { value: 'tar', label: 'TAR (.tar)' }, { value: 'tar.gz', label: 'TAR.GZ (.tar.gz)' }]
    });
    if (!choice) return;
    const extension = choice.format === 'zip' ? '.zip' : choice.format === 'tar' ? '.tar' : '.tar.gz';
    let archiveName = choice.name;
    if (!archiveName.toLowerCase().endsWith(extension)) archiveName += extension;
    if (!entry.isDir && archiveName.toLowerCase() === entry.name.toLowerCase()) {
      archiveName = choice.name + '-copy';
      if (!archiveName.toLowerCase().endsWith(extension)) archiveName += extension;
    }
    try {
      const result = await request('compress', { path: entry.path, name: archiveName, format: choice.format });
      if (result && result.started) dom.transferCancel.focus({ preventScroll: true });
    } catch (err) { showToast(errorText(err), 'error'); }
    syncToolbar();
  }

  async function extractEntry(entry) {
    if (!canOperate(entry) || entry.isDir || !ARCHIVE_PATTERN.test(entry.name)) return;
    const folder = archiveFolder(entry.name);
    const accepted = await openModal({
      title: t('extractTitle'), message: t('extractMsg', entry.name, folder),
      confirmText: t('extractAction'), danger: false
    });
    if (!accepted) return;
    try {
      const result = await request('extract', { path: entry.path, lang });
      if (result && result.started) dom.transferCancel.focus({ preventScroll: true });
    } catch (err) { showToast(errorText(err), 'error'); }
    syncToolbar();
  }

  dom.uploadBtn.addEventListener('click', uploadFiles);
  dom.newFolderBtn.addEventListener('click', createFolder);

  dom.fileContextMenu.addEventListener('click', (event) => {
    const button = event.target.closest('button[data-action]');
    if (!button || button.disabled) return;
    const entry = contextEntry;
    const action = button.dataset.action;
    hideContextMenu();
    if (action === 'download') downloadEntry(entry);
    else if (action === 'rename') renameEntry(entry);
    else if (action === 'compress') compressEntry(entry);
    else if (action === 'extract') extractEntry(entry);
    else if (action === 'delete') deleteEntry(entry);
  });
  document.addEventListener('pointerdown', (event) => {
    if (!dom.fileContextMenu.hidden && !dom.fileContextMenu.contains(event.target)) hideContextMenu();
  }, true);
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && !dom.fileContextMenu.hidden && dom.modal.hidden) {
      event.preventDefault();
      hideContextMenu();
      dom.fileList.focus({ preventScroll: true });
    }
  });
  dom.fileList.addEventListener('scroll', hideContextMenu);
  dom.fileContextMenu.addEventListener('keydown', (event) => {
    if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return;
    const items = [...dom.fileContextMenu.querySelectorAll('button[data-action]:not(:disabled)')];
    if (!items.length) return;
    event.preventDefault();
    let index = items.indexOf(document.activeElement);
    if (event.key === 'Home') index = 0;
    else if (event.key === 'End') index = items.length - 1;
    else index = (index + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length;
    items[index].focus();
  });

  dom.fileList.addEventListener('click', (event) => {
    if (event.target.closest('.files-placeholder')) return;
    const row = event.target.closest('.file-row');
    selectFile(row ? (files.entries[Number(row.dataset.index)] || {}).path || '' : '');
  });
  dom.fileList.addEventListener('contextmenu', (event) => {
    const row = event.target.closest('.file-row');
    if (!row || !dom.fileList.contains(row)) return;
    const entry = files.entries[Number(row.dataset.index)];
    if (!entry || !canOperate(entry)) return;
    event.preventDefault();
    openContextMenu(entry, event.clientX, event.clientY);
  });
  dom.fileList.addEventListener('dblclick', (event) => {
    const row = event.target.closest('.file-row');
    if (!row) return;
    const entry = files.entries[Number(row.dataset.index)];
    if (!entry) return;
    if (entry.isDir) navigate(entry.path);
    else { selectFile(entry.path); downloadEntry(entry); }
  });
  dom.fileList.addEventListener('keydown', (event) => {
    if (!files.loaded || !files.entries.length || event.ctrlKey || event.altKey || event.metaKey) return;
    const visible = files.entries.slice(0, files.limit);
    let index = visible.findIndex((entry) => entry.path === files.selected);
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      index = event.key === 'ArrowDown' ? Math.min(index + 1, visible.length - 1) : Math.max(index - 1, 0);
      if (index < 0) index = 0;
      selectFile(visible[index].path);
      const row = dom.fileList.querySelector('.file-row.selected');
      if (row) row.scrollIntoView({ block: 'nearest' });
    } else if (event.key === 'Home' && index < 0) { event.preventDefault(); selectFile(visible[0].path); }
    else if (event.key === 'End' && index < 0) { event.preventDefault(); selectFile(visible[visible.length - 1].path); }
    else if (event.key === 'Enter') {
      const entry = selectedEntry();
      if (!entry) return;
      event.preventDefault();
      if (entry.isDir) navigate(entry.path); else downloadEntry(entry);
    } else if (event.key === 'Backspace') { event.preventDefault(); if (!dom.upBtn.disabled) navigate(files.parent); }
    else if (event.key === 'F2') { event.preventDefault(); renameEntry(selectedEntry()); }
    else if (event.key === 'Delete') { event.preventDefault(); deleteEntry(selectedEntry()); }
    else if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) {
      const entry = selectedEntry();
      const row = dom.fileList.querySelector('.file-row.selected');
      if (!entry || !row) return;
      event.preventDefault();
      const rect = row.getBoundingClientRect();
      openContextMenu(entry, rect.left + 24, rect.bottom);
    }
    else if (event.key === 'F5') { event.preventDefault(); refreshFiles(); }
  });

  dom.loadMoreBtn.addEventListener('click', () => { files.limit += PAGE_SIZE; renderFiles(); });
  dom.refreshBtn.addEventListener('click', refreshFiles);
  dom.upBtn.addEventListener('click', () => { if (!dom.upBtn.disabled) navigate(files.parent); });
  dom.homeBtn.addEventListener('click', () => { if (!dom.homeBtn.disabled) navigate(files.home); });
  dom.pathForm.addEventListener('submit', (event) => {
    event.preventDefault();
    const desired = dom.pathInput.value.trim();
    if (!desired) { dom.pathInput.value = files.path; return; }
    navigate(desired);
  });
  dom.pathInput.addEventListener('keydown', (event) => { if (event.key === 'Escape') { dom.pathInput.value = files.path; dom.pathInput.blur(); } });

  // ── Transfers ──────────────────────────────────────────
  function transferDoneKey(direction) {
    return direction === 'upload' ? 'uploadDone' : direction === 'compress' ? 'compressDone' : direction === 'extract' ? 'extractDone' : 'downloadDone';
  }

  function transferActiveKey(direction) {
    return direction === 'upload' ? 'uploading' : direction === 'compress' ? 'compressing' : direction === 'extract' ? 'extracting' : 'downloading';
  }

  function handleTransfer(message) {
    const id = message.id || '';
    if (!id || finishedTransfers.has(id)) return;
    const terminal = message.state === 'completed' || message.state === 'failed' || message.state === 'canceled';
    const now = performance.now();
    if (!transfer || transfer.id !== id) {
      clearTimeout(transferTimer);
      transfer = { id, direction: message.direction || 'upload', state: message.state || 'started', name: message.name || '', total: Number(message.total) || 0, done: Number(message.done) || 0, skipped: Number(message.skipped) || 0, verified: !!message.verified, message: message.message || '', percent: 0, speed: 0, sampleDone: Number(message.done) || 0, sampleAt: now, canceling: false };
    } else {
      transfer.state = message.state || transfer.state;
      transfer.name = message.name || transfer.name;
      transfer.total = Math.max(Number(message.total) || 0, Number(message.done) || 0, transfer.total);
      transfer.done = Number(message.done) || 0;
      transfer.skipped = Math.max(transfer.skipped, Number(message.skipped) || 0);
      if (typeof message.verified === 'boolean') transfer.verified = message.verified;
      if (message.message) transfer.message = message.message;
    }
    if (transfer.state === 'completed') { transfer.done = transfer.total || transfer.done; transfer.percent = 100; }
    else if (transfer.total > 0) transfer.percent = Math.max(0, Math.min(99, Math.floor(transfer.done * 100 / transfer.total)));
    const elapsed = now - transfer.sampleAt;
    if (!terminal && elapsed >= 220 && transfer.done >= transfer.sampleDone) {
      const instant = (transfer.done - transfer.sampleDone) * 1000 / elapsed;
      transfer.speed = transfer.speed > 0 ? transfer.speed * 0.55 + instant * 0.45 : instant;
      transfer.sampleDone = transfer.done; transfer.sampleAt = now;
    }
    if (terminal) {
      finishedTransfers.add(id);
      transfer.canceling = false;
      if (transfer.state === 'completed') showToast(t(transferDoneKey(transfer.direction)) + ' · ' + transfer.name + (transfer.skipped > 0 ? ' · ' + t('skipped', transfer.skipped) : '') + (transfer.verified ? ' · ' + t('verifiedSuffix') : ''), 'success');
      else if (transfer.state === 'failed') showToast(transfer.message || t('errTransfer'), 'error');
      else showToast(t('canceled'), 'info');
      clearTimeout(transferTimer);
      transferTimer = setTimeout(() => { if (transfer && transfer.id === id) { transfer = null; renderTransfer(); syncToolbar(); } }, transfer.state === 'failed' ? 5200 : 3600);
      if (transfer.state === 'completed' && ['upload', 'compress', 'extract'].includes(transfer.direction)) refreshAfterTransfer();
    }
    renderTransfer();
    syncToolbar();
  }

  async function refreshAfterTransfer() {
    if (sessionState !== 'connected' || !files.loaded) return;
    try {
      const result = await request('list', { path: files.path });
      if (sessionState !== 'connected') return;
      files.path = result.path || files.path;
      files.parent = result.parent || files.parent;
      files.entries = Array.isArray(result.entries) ? result.entries : [];
      if (!files.entries.some((entry) => entry.path === files.selected)) files.selected = '';
      dom.pathInput.value = files.path;
      renderFiles();
      syncToolbar();
    } catch (_) { /* listing after a transfer is best-effort */ }
  }

  function renderTransfer() {
    if (!transfer) { dom.transferCard.hidden = true; return; }
    dom.transferCard.hidden = false;
    const direction = transfer.direction;
    const upload = direction === 'upload';
    const archive = direction === 'compress' || direction === 'extract';
    const busy = ['started', 'progress', 'running', 'verifying'].includes(transfer.state);
    const stateClass = busy ? '' : (transfer.state === 'completed' ? 'completed' : transfer.state === 'canceled' ? '' : 'failed');
    dom.transferCard.className = 'transfer-card ' + stateClass;
    dom.transferKind.innerHTML = '<span class="transfer-arrow">' + (archive ? '◇' : upload ? '↑' : '↓') + '</span><span></span>';
    dom.transferKind.lastElementChild.textContent = transfer.state === 'completed' ? t(transferDoneKey(direction)) + (transfer.verified ? ' · ' + t('verifiedSuffix') : '') : transfer.state === 'failed' ? t('failedShort') : transfer.state === 'canceled' ? t('canceled') : transfer.canceling ? t('canceling') : transfer.state === 'verifying' ? t('verifying') : t(transferActiveKey(direction));
    dom.transferName.textContent = transfer.name || transfer.remotePath || '';
    dom.transferName.title = dom.transferName.textContent;
    dom.transferPercent.textContent = busy && transfer.total <= 0 ? '—' : transfer.percent + '%';
    dom.transferTrack.classList.toggle('indeterminate', busy && transfer.total <= 0);
    dom.transferBar.style.width = busy && transfer.total <= 0 ? '' : Math.max(0, Math.min(100, transfer.percent)) + '%';
    dom.transferBytes.textContent = formatBytes(transfer.done) + (transfer.total > 0 ? ' / ' + formatBytes(transfer.total) : '');
    dom.transferSpeed.textContent = busy ? (transfer.state === 'verifying' ? 'SHA-256' : transfer.speed > 0 ? formatBytes(transfer.speed) + '/s' : '') : (transfer.state === 'failed' ? (transfer.message || '') : '');
    dom.transferSpeed.title = dom.transferSpeed.textContent;
    dom.transferCancel.textContent = busy ? t('cancel') : t('dismiss');
    dom.transferCancel.disabled = !!transfer.canceling;
    dom.transferCancel.title = busy ? t('cancel') : t('dismiss');
  }

  dom.transferCancel.addEventListener('click', () => {
    if (!transfer) return;
    if (transferBusy()) {
      if (transfer.canceling) return;
      transfer.canceling = true;
      renderTransfer();
      request('cancel-transfer', {}).catch(() => { if (transfer) { transfer.canceling = false; renderTransfer(); } });
    } else {
      clearTimeout(transferTimer);
      transfer = null;
      renderTransfer();
      syncToolbar();
    }
  });

  // ── Language, controls & split layout ──────────────────
  function applyLanguage() {
    hideContextMenu();
    document.documentElement.lang = lang === 'zh' ? 'zh-CN' : 'en';
    for (const element of document.querySelectorAll('[data-i18n]')) {
      const key = element.getAttribute('data-i18n');
      if (I18N[lang][key] !== undefined) element.textContent = t(key);
    }
    for (const element of document.querySelectorAll('[data-i18n-title]')) {
      const key = element.getAttribute('data-i18n-title');
      if (I18N[lang][key] !== undefined) { element.title = t(key); element.setAttribute('aria-label', t(key)); }
    }
    dom.langBtn.textContent = lang === 'zh' ? 'EN' : '中文';
    dom.langBtn.title = t('languageTitle');
    dom.langBtn.setAttribute('aria-label', t('languageTitle'));
    updateWindowLabels();
    dom.pathInput.setAttribute('aria-label', t('pathLabel'));
    dom.fileList.setAttribute('aria-label', t('filesLabel'));
    dom.fileContextMenu.setAttribute('aria-label', t('contextMenuLabel'));
    dom.terminalHost.setAttribute('aria-label', t('copyHint'));
    dom.itemCount.title = files.path;
    applyTransportLabels();
    updateTarget();
    updateSessionUi();
    renderTransfer();
    if (files.loaded || files.loading) renderFiles(); else syncToolbar();
  }

  dom.langBtn.addEventListener('click', () => {
    lang = lang === 'zh' ? 'en' : 'zh';
    try { localStorage.setItem('rh.ssh.lang', lang); } catch (_) { /* storage may be disabled */ }
    applyLanguage();
    syncToolbar();
  });
  dom.verifyChecksum.addEventListener('change', () => {
    verifyPref = dom.verifyChecksum.checked;
    try { localStorage.setItem('rh.ssh.verify', verifyPref ? '1' : '0'); } catch (_) { /* storage may be disabled */ }
    syncToolbar();
  });

  dom.clearBtn.addEventListener('click', () => { if (terminal) terminal.clear(); });

  let drag = false;
  function setFileWidth(width) {
    const total = dom.split.getBoundingClientRect().width;
    const max = Math.max(280, total - 330);
    const clamped = Math.max(280, Math.min(max, width));
    dom.split.style.setProperty('--files-width', clamped + 'px');
  }
  dom.resizer.addEventListener('pointerdown', (event) => {
    if (event.button !== 0) return;
    drag = true;
    dom.resizer.classList.add('dragging');
    document.body.classList.add('resizing');
    dom.resizer.setPointerCapture(event.pointerId);
    event.preventDefault();
  });
  dom.resizer.addEventListener('pointermove', (event) => {
    if (!drag) return;
    setFileWidth(dom.split.getBoundingClientRect().right - event.clientX);
  });
  const endDrag = (event) => {
    if (!drag) return;
    drag = false;
    dom.resizer.classList.remove('dragging');
    document.body.classList.remove('resizing');
    try { dom.resizer.releasePointerCapture(event.pointerId); } catch (_) { /* already released */ }
    window.dispatchEvent(new Event('resize'));
  };
  dom.resizer.addEventListener('pointerup', endDrag);
  dom.resizer.addEventListener('pointercancel', endDrag);
  dom.resizer.addEventListener('dblclick', () => { dom.split.style.removeProperty('--files-width'); window.dispatchEvent(new Event('resize')); });
  dom.resizer.addEventListener('keydown', (event) => {
    const current = dom.filesPane.getBoundingClientRect().width;
    if (event.key === 'ArrowLeft') { event.preventDefault(); setFileWidth(current + 24); }
    if (event.key === 'ArrowRight') { event.preventDefault(); setFileWidth(current - 24); }
    if (event.key === 'Home') { event.preventDefault(); dom.split.style.removeProperty('--files-width'); }
    if (event.key === 'ArrowLeft' || event.key === 'ArrowRight' || event.key === 'Home') window.dispatchEvent(new Event('resize'));
  });

  function updateCompact() {
    hideContextMenu();
    dom.filesPane.classList.toggle('compact', dom.filesPane.getBoundingClientRect().width < 455);
  }
  if (typeof ResizeObserver === 'function') new ResizeObserver(updateCompact).observe(dom.filesPane);
  window.addEventListener('resize', updateCompact);
  updateCompact();
  applyLanguage();
  updateTarget();
  updateSessionUi();
  createTerminal();
  updateSessionUi();
  syncToolbar();
})();
