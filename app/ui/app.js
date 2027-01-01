/* Remote Helper · Windows 原生桌面工作台 */
(function () {
  'use strict';
  const RH = window.RemoteHelper;
  const I18n = window.RemoteHelperI18n;
  const esc = RH.escapeHTML;
  const $ = id => document.getElementById(id);
  const tr = text => I18n.t(text);
  // 启动令牌只在 URL 片段里；仅读入当前页面内存并从地址栏移除，不写入任何浏览器存储。
  let token = '';
  (function readToken() {
    try {
      const params = new URLSearchParams(location.hash.replace(/^#/, ''));
      token = params.get('token') || '';
      if (token) history.replaceState(null, '', location.pathname + location.search);
    } catch (e) { token = ''; }
  })();

  // 外观偏好属于本机界面状态，不随连接记录同步。原生或浏览器存储不可用时仍可临时切换。
  const THEME_KEY = 'remote-helper.theme';
  let memoryTheme = 'light';
  let currentTheme = 'light';
  let windowMaximized = false;
  function normalizeTheme(value) { return value === 'dark' ? 'dark' : 'light'; }
  function loadTheme() {
    try { return normalizeTheme(window.localStorage && window.localStorage.getItem(THEME_KEY)); }
    catch (e) { return memoryTheme; }
  }
  function updateAppearanceLabels() {
    const english = I18n && I18n.language === 'en';
    const themeGroup = document.querySelector('.theme-switch');
    if (themeGroup) themeGroup.setAttribute('aria-label', english ? 'Appearance theme' : '外观主题');
    document.querySelectorAll('[data-theme-choice]').forEach(btn => {
      const dark = btn.dataset.themeChoice === 'dark';
      const label = dark ? (english ? 'Dark' : '深色') : (english ? 'Light' : '浅色');
      const name = dark ? (english ? 'Dark theme' : '深色主题') : (english ? 'Light theme' : '浅色主题');
      btn.querySelector('[data-theme-label]').textContent = label;
      btn.setAttribute('aria-label', name);
      btn.setAttribute('title', name);
      btn.setAttribute('aria-pressed', btn.dataset.themeChoice === currentTheme ? 'true' : 'false');
    });
    const rail = document.querySelector('.window-rail');
    if (rail) rail.setAttribute('aria-label', english ? 'Window controls' : '窗口控制');
    const names = english
      ? { minimize: 'Minimize', maximize: windowMaximized ? 'Restore' : 'Maximize', close: 'Close' }
      : { minimize: '最小化', maximize: windowMaximized ? '还原' : '最大化', close: '关闭' };
    document.querySelectorAll('[data-window-action]').forEach(btn => {
      const action = btn.dataset.windowAction;
      const name = action === 'toggle-maximize' ? names.maximize : names[action];
      if (name) { btn.setAttribute('aria-label', name); btn.setAttribute('title', name); }
    });
  }
  function setTheme(value, persist) {
    currentTheme = normalizeTheme(value);
    memoryTheme = currentTheme;
    document.documentElement.dataset.theme = currentTheme;
    if (persist !== false) {
      try { if (window.localStorage) window.localStorage.setItem(THEME_KEY, currentTheme); } catch (e) { /* 仅在本次会话生效 */ }
    }
    updateAppearanceLabels();
    return currentTheme;
  }
  const desktopHost = (() => {
    try {
      const host = window.chrome && window.chrome.webview;
      return host && typeof host.postMessage === 'function' ? host : null;
    } catch (e) { return null; }
  })();
  if (desktopHost) document.documentElement.dataset.frameless = '1';
  document.querySelectorAll('[data-theme-choice]').forEach(btn => btn.addEventListener('click', () => {
    setTheme(btn.dataset.themeChoice, true);
  }));
  document.querySelectorAll('[data-window-action]').forEach(btn => btn.addEventListener('click', () => {
    if (!desktopHost) return;
    try { desktopHost.postMessage({ type: 'remote-helper-window', action: btn.dataset.windowAction }); }
    catch (e) { /* 窗口正在关闭或宿主已失效 */ }
  }));
  function sendWindowAction(action, extra) {
    if (!desktopHost) return;
    try { desktopHost.postMessage(Object.assign({ type: 'remote-helper-window', action }, extra || {})); }
    catch (e) { /* 窗口正在关闭或宿主已失效 */ }
  }
  // WebView2 的子窗口会先收到鼠标事件，原生窗框无法直接接管。由页面顶部拖动区
  // 和边缘六个 CSS 像素发起消息，宿主收到后再交给 Windows 的原生移动/缩放循环。
  if (desktopHost) {
    const rail = document.querySelector('.window-rail');
    if (rail) {
      rail.addEventListener('pointerdown', event => {
        if (event.button !== 0 || windowMaximized || event.target.closest('button')) return;
        event.preventDefault();
        sendWindowAction('begin-drag');
      });
      rail.addEventListener('dblclick', event => {
        if (event.button !== 0 || event.target.closest('button')) return;
        event.preventDefault();
        sendWindowAction('toggle-maximize');
      });
    }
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
  window.addEventListener('rh-window-state', event => {
    windowMaximized = !!(event.detail && event.detail.maximized);
    document.documentElement.dataset.windowMaximized = windowMaximized ? '1' : '0';
    updateAppearanceLabels();
  });

  const GROUP_COLORS = ['#2456f0', '#ff6a4d', '#109a6e', '#8b5cf6', '#e2a11a', '#2c9bc7'];
  const state = { records: [], query: '', filter: { type: 'all' }, selectedId: null, launchingId: null, preparingId: null, inspectingId: null, diagnosingId: null, infoId: null, form: null, ready: false, busy: false, fatal: false,
    ops: { screenshotId: null, rebootId: null, workspaceId: null, rebooting: false },
    update: { status: 'idle', latestVersion: '', releaseUrl: '', checking: false, opening: false, generation: 0 } };
  // Windows is the default; the native Linux shell supplies its default
  // username, credential vault and FreeRDP launch behaviour via platform=linux.
  const nativePlatform = { linux: false, defaultUsername: 'Administrator', vault: '', version: '' };
  function executableName() { return nativePlatform.linux ? 'Remote Helper' : 'RemoteHelper.exe'; }
  function clientFallback(record) {
    const target = hostForDisplay(record.host) + ':' + record.port;
    return nativePlatform.linux ? 'xfreerdp /v:' + target : 'mstsc /v:' + target;
  }
  function applyPlatform(data) {
    nativePlatform.version = data && data.version ? String(data.version) : '';
    if (!data || data.platform !== 'linux') return;
    nativePlatform.linux = true;
    nativePlatform.defaultUsername = data.defaultUsername || '当前用户';
    nativePlatform.vault = data.credentialVault || '本机加密存储';
    document.documentElement.dataset.platform = 'linux';
    // 始终写入中文源值；已记住的英文界面可能已把初始占位提示翻译成英文，
    // 不能用当前属性值判断平台是否已生效。语言观察器会把这里的改动再翻译。
    els.fUser.placeholder = '默认 ' + nativePlatform.defaultUsername;
    const auto = $('auto-prepare-copy');
    if (auto) auto.textContent = '通过 SSH 22 自动准备 Ubuntu 22.04 / 24.04 的 GNOME（RDP 3389）。常规桌面需已有活跃登录；Jetson Orin NX / Nano 无屏 / GNOME 42 / Xorg 基线还会按需配置虚拟显示与开机解锁密钥环，并重启图形会话，可能需要几分钟。';
    const privacy = $('privacy-copy');
    // 加粗句与后续文本是两个节点；保留空格以便英文分别翻译后仍按句子分隔。
    if (privacy) privacy.innerHTML = '<b>密码不会写进前端页面。</b> 保存后由' + esc(nativePlatform.vault) + '加密在本机私有数据目录；连接时仅由后台通过标准输入交给 FreeRDP，不出现在命令行中。自动准备会经 SSH 将账号密码用于设备 sudo 与 GNOME RDP；Jetson Orin NX / Nano 无屏适配另在设备 /etc/gnome-rdp/keyring-password 保存仅 root 可读的登录密钥环密码副本，用于开机恢复 RDP 凭据。不保存密码仍可普通连接。';
  }
  const els = {
    nav: $('nav'), grid: $('grid'), search: $('search'), clearBtn: $('clear-btn'), listTitle: $('list-title'), listCount: $('list-count'),
    quickSlot: $('quick-slot'),
    overlay: $('overlay'), form: $('form'), dlgTitle: $('dlg-title'), dlgSub: $('dlg-sub'),
    fAddress: $('f-address'), fAlias: $('f-alias'), fPort: $('f-port'), fUser: $('f-user'), fPassword: $('f-password'),
    parseRow: $('parse-row'), addressErr: $('address-err'), pwHint: $('pw-hint'), peek: $('peek'),
    formErr: $('form-err'), primaryLabel: $('primary-label'), saveOnly: $('save-only'), toastLayer: $('toast-layer'),
    primaryBtn: $('primary-btn'), cancelBtn: $('cancel-btn'), dlgClose: $('dlg-close'),
    clearPwRow: $('clear-pw-row'), clearPw: $('f-clear-password'), fAutoPrepare: $('f-auto-prepare'),
    sshKeyBox: $('ssh-key-box'), fSshKey: $('f-ssh-key'), fSshKeyPassphrase: $('f-ssh-key-passphrase'),
    clearSshKeyRow: $('clear-ssh-key-row'), clearSshKey: $('f-clear-ssh-key'), sshKeyHint: $('ssh-key-hint'), sshKeyHeading: $('ssh-key-heading'),
    sshJumpBox: $('ssh-jump-box'), sshJumpSelect: $('f-ssh-jump-select'), addSshJump: $('add-ssh-jump'),
    sshJumpList: $('ssh-jump-list'), sshJumpHint: $('ssh-jump-hint'),
    sshForwardBox: $('ssh-forward-box'), sshForwardHint: $('ssh-forward-hint'), sshForwardList: $('ssh-forward-list'),
    addSshForward: $('add-ssh-forward'), fSshForwardName: $('f-ssh-forward-name'), fSshForwardLocal: $('f-ssh-forward-local'),
    fSshForwardHost: $('f-ssh-forward-host'), fSshForwardPort: $('f-ssh-forward-port'),
    kindRdp: $('kind-rdp'), kindAdb: $('kind-adb-vnc'), kindHint: $('kind-hint'),
    fAddressLabel: $('f-address-label'), fAliasLabel: $('f-alias-label'), fPortLabel: $('f-port-label'),
    credRow: $('cred-row'), rdpDisplayBox: $('rdp-display-box'), fRdpScreen: $('f-rdp-screen'),
    fRdpMultiMonitor: $('f-rdp-multi-monitor'), rdpMultiLabel: $('rdp-multi-label'),
    autoPrepareBox: $('auto-prepare-box'), privacyBox: $('privacy-box'),
    failureLayer: $('failure-layer'), failureTitle: $('failure-title'), failureContext: $('failure-context'),
    failureReason: $('failure-reason'), failureHint: $('failure-hint'), failureCode: $('failure-code'),
    failureCopy: $('failure-copy'), failureClose: $('failure-close'), failureRetry: $('failure-retry'),
    aboutBtn: $('about-btn'), aboutLayer: $('about-layer'), aboutClose: $('about-close'),
    aboutProject: $('about-project'), aboutVersion: $('about-version'),
    overviewBtn: $('overview-btn'),
    configBtn: $('config-btn'), configLayer: $('config-layer'), configText: $('config-text'),
    configStatus: $('config-status'), configRefresh: $('config-refresh'), configClose: $('config-close'),
    configCopyBtn: $('config-copy-btn'), configImportBtn: $('config-import-btn'),
    backupBtn: $('backup-btn'), backupLayer: $('backup-layer'), backupPassphrase: $('backup-passphrase'),
    backupText: $('backup-text'), backupStatus: $('backup-status'), backupClose: $('backup-close'),
    backupExportBtn: $('backup-export-btn'), backupCopyBtn: $('backup-copy-btn'),
    backupPreviewBtn: $('backup-preview-btn'), backupConfirmBtn: $('backup-confirm-btn'),
    updateReminder: $('update-reminder'), updateReminderVersion: $('update-reminder-version'),
    rebootLayer: $('reboot-layer'), rebootTarget: $('reboot-target'), rebootCancel: $('reboot-cancel'), rebootConfirm: $('reboot-confirm'),
    screenshotLayer: $('screenshot-layer'), screenshotPreview: $('screenshot-preview'), screenshotMeta: $('screenshot-meta'),
    screenshotOpen: $('screenshot-open'), screenshotFolder: $('screenshot-folder'), screenshotClose: $('screenshot-close'), screenshotX: $('screenshot-x')
  };
  const wifiUi = { layer: $('wifi-layer'), body: $('wifi-body'), title: $('wifi-title'), sub: $('wifi-sub'), close: $('wifi-close'), closeX: $('wifi-close-x'), refresh: $('wifi-refresh') };
  const discover = {
    button: $('usb-discover-btn'), layer: $('discover-layer'), body: $('discover-body'),
    rescan: $('discover-rescan'), close: $('discover-close'), closeX: $('discover-close-x')
  };
  const discovery = { open: false, loading: false, data: null, error: null, generation: 0 };
  const lanLookup = { candidate: null, busy: false, error: '', username: '' };
  const report = { open: false, loading: false, exporting: false, record: null, mode: 'inspect', generation: 0, overview: null, layer: $('report-layer'), title: $('report-title'), body: $('report-body'), sub: $('report-sub'), close: $('report-close'), closeX: $('report-close-x'), retry: $('report-retry'), retryLabel: $('report-retry-label'), exportBtn: $('report-export') };
  // Wi-Fi 密码只存在于当前表单输入框和一次后台请求中，不进入记录或持久化。
  const wifi = { open: false, record: null, kind: 'rk', phase: 'loading', snapshot: null, selected: '', error: '', connecting: false, connectedNow: false, showList: false, generation: 0 };
  // 在线状态只做低频只读探测；首次结果返回前不把任何设备误标为离线。
  const STATUS_INTERVAL_MS = 60000;
  const presence = { byId: Object.create(null), timer: null, busy: false, attempted: false, lastAttemptAt: 0 };
  const PRESENCE_LABELS = { checking: '检测中', online: '在线', offline: '离线', unauthorized: '未授权', unknown: '状态未知' };
  function presenceHtml(record) {
    const saved = presence.byId[record.id];
    const status = saved || (presence.attempted ? 'unknown' : 'checking');
    const label = PRESENCE_LABELS[status] || PRESENCE_LABELS.unknown;
    const detail = isVncRecord(record)
      ? '每 60 秒读取一次 ADB 状态，不启动画面传输'
      : '每 60 秒探测一次远程桌面端口可达性，不登录设备';
    return '<span class="presence ' + esc(status) + '" data-presence="' + esc(status) + '" title="' + esc(tr(label) + ' · ' + tr(detail)) + '"><i></i>' + esc(tr(label)) + '</span>';
  }

  // 应用界面由只读虚拟目录提供；后台 API 位于独立的虚拟源，不监听 TCP 端口。
  const API_BASE = 'https://api.remote-helper.local';

  async function api(method, path, body, timeoutMs = 20000) {
    if (!token) {
      const e = new Error('缺少会话令牌，请关闭窗口后重新运行 ' + executableName() + '。');
      e.code = 'NO_TOKEN';
      throw e;
    }
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeoutMs);
    const options = {
      method: method,
      credentials: 'omit',
      cache: 'no-store',
      headers: { 'X-Remote-Helper-Token': token, 'Accept': 'application/json' },
      signal: controller.signal
    };
    if (body !== undefined) {
      options.headers['Content-Type'] = 'application/json';
      options.body = JSON.stringify(body);
    }
    let response;
    try {
      response = await fetch(API_BASE + path, options);
    } catch (cause) {
      clearTimeout(timer);
      const aborted = cause && cause.name === 'AbortError';
      const e = new Error(aborted ? '应用后台响应超时，请稍后重试。' : '无法连接到应用后台，请关闭窗口后重新运行 ' + executableName() + '。');
      e.code = aborted ? 'TIMEOUT' : 'NETWORK';
      throw e;
    }
    clearTimeout(timer);
    let text = '';
    try { text = await response.text(); } catch (e) { /* 下面按空响应处理 */ }
    let data = null;
    try { data = JSON.parse(text); } catch (e) { /* 下面按非 JSON 响应处理 */ }
    if (!response.ok || !data || data.ok === false) {
      const message = (data && data.error && data.error.message) || ('应用后台返回错误（HTTP ' + response.status + '）。');
      const e = new Error(message);
      e.code = (data && data.error && data.error.code) || ('HTTP_' + response.status);
      e.status = response.status;
      throw e;
    }
    return data;
  }

  function replaceRecord(record) {
    const index = state.records.findIndex(r => r.id === record.id);
    if (index === -1) state.records.push(record); else state.records[index] = record;
  }
  function getRecord(id) { return state.records.find(r => r.id === id) || null; }
  function sortedRecords() { return RH.sortRecords(state.records); }
  function hostForDisplay(host) { return String(host).includes(':') ? '[' + host + ']' : String(host); }
  function isVncRecord(record) { return !!record && record.kind === 'adb-vnc'; }
  const ADB_SERIAL = /^[A-Za-z0-9][A-Za-z0-9._:\-]{0,127}$/;

  // ── 图标（与原型共用线性图标语言）────────────────────
  const PATHS = {
    pin: '<path d="M12 17v5"/><path d="M9 10.8a2 2 0 0 1-1.1 1.8l-1.8.9A2 2 0 0 0 5 15.2V16h14v-.8a2 2 0 0 0-1.1-1.8l-1.8-.9a2 2 0 0 1-1.1-1.8V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1Z"/>',
    pinSmall: '<path d="M12 17v5"/><path d="M9 10.8a2 2 0 0 1-1.1 1.8l-1.8.9A2 2 0 0 0 5 15.2V16h14v-.8a2 2 0 0 0-1.1-1.8l-1.8-.9a2 2 0 0 1-1.1-1.8V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1Z"/>',
    copy: '<rect x="9" y="9" width="11" height="11" rx="2.4"/><path d="M5 15H4.5A1.5 1.5 0 0 1 3 13.5v-9A1.5 1.5 0 0 1 4.5 3h9A1.5 1.5 0 0 1 15 4.5V5"/>',
    edit: '<path d="M4 20h4.2l10-10a2.1 2.1 0 0 0 0-3l-1.2-1.2a2.1 2.1 0 0 0-3 0l-10 10V20Z"/><path d="m13.4 6.4 4.2 4.2"/>',
    trash: '<path d="M4 7h16M9.5 7V4.8A.8.8 0 0 1 10.3 4h3.4a.8.8 0 0 1 .8.8V7M6.5 7l.9 12.2a1 1 0 0 0 1 .8h7.2a1 1 0 0 0 1-.8L17.5 7"/><path d="M10 11v5M14 11v5"/>',
    arrow: '<path d="M5 12h13"/><path d="m13 6 6 6-6 6"/>',
    lock: '<rect x="4.5" y="10.5" width="15" height="10" rx="2.4"/><path d="M8 10.5V8a4 4 0 0 1 8 0v2.5"/>',
    key: '<circle cx="8" cy="15" r="4"/><path d="m11 12 8-8m-3 3 3 3m-6 0 2 2"/>',
    globe: '<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.6 2.6 3.8 5.7 3.8 9s-1.2 6.4-3.8 9c-2.6-2.6-3.8-5.7-3.8-9S9.4 5.6 12 3Z"/>',
    check: '<path d="m5 12.5 4.6 4.6L19 7.5"/>',
    layers: '<path d="m12 3 9 5-9 5-9-5 9-5Z"/><path d="m3 13 9 5 9-5"/>',
    monitor: '<rect x="3" y="4" width="18" height="13" rx="2.2"/><path d="M8 21h8M12 17v4"/>',
    usb: '<path d="M12 3v4M8 3v4M16 3v4"/><path d="M6 7h12v4a6 6 0 0 1-12 0V7Z"/><path d="M12 17v4M8 21h8"/>',
    activity: '<path d="M3 12h4l2.4-6 4.2 12 2.4-6h5"/>',
    camera: '<path d="M4 7h3l1.5-2h7L17 7h3a1.5 1.5 0 0 1 1.5 1.5v9A1.5 1.5 0 0 1 20 19H4a1.5 1.5 0 0 1-1.5-1.5v-9A1.5 1.5 0 0 1 4 7Z"/><circle cx="12" cy="13" r="3.5"/>',
    power: '<path d="M12 3v9"/><path d="M6.3 6.4a8 8 0 1 0 11.4 0"/>',
    terminal: '<rect x="3" y="4" width="18" height="16" rx="2.5"/><path d="m7 9 3 3-3 3M13 15h4"/>',
    report: '<path d="M7 3h7l4 4v14H7z"/><path d="M14 3v5h5M10 12h5M10 16h5"/>',
    wifi: '<path d="M3.5 9.5a12 12 0 0 1 17 0"/><path d="M6.5 12.8a8 8 0 0 1 11 0"/><path d="M9.5 16a3.5 3.5 0 0 1 5 0"/><circle cx="12" cy="19" r=".8" fill="currentColor" stroke="none"/>',
    info: '<circle cx="12" cy="12" r="9"/><path d="M12 11v6M12 7.3h.01"/>',
    close: '<path d="M6 6l12 12M18 6 6 18"/>'
  };
  const icon = (name, size = 16, stroke = 2) => '<svg width="' + size + '" height="' + size + '" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="' + stroke + '" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' + PATHS[name] + '</svg>';

  // ── 分组与筛选 ───────────────────────────────────────
  function groupsInUse(list) { return RH.GROUPS.filter(g => list.some(r => r.group === g)); }
  function getFiltered() {
    let list = sortedRecords();
    if (state.filter.type === 'pinned') list = list.filter(r => r.pinned);
    else if (state.filter.type === 'group') list = list.filter(r => r.group === state.filter.value);
    if (state.query.trim()) list = list.filter(r => RH.matchesQuery(r, state.query));
    return list;
  }
  function filterName() {
    if (state.filter.type === 'pinned') return '置顶常用';
    if (state.filter.type === 'group') return state.filter.value;
    return state.query.trim() ? '搜索结果' : '全部设备';
  }
  function getQuick() {
    const raw = state.query.trim();
    if (!raw) return null;
    const parsed = RH.parseAddress(raw);
    if (!parsed) return null;
    return { parsed: parsed, existing: RH.findExisting(sortedRecords(), parsed) };
  }
  function visibleList() { return getQuick() ? sortedRecords() : getFiltered(); }

  function renderNav() {
    const all = sortedRecords();
    const counts = {};
    all.forEach(r => { counts[r.group] = (counts[r.group] || 0) + 1; });
    const item = (type, value, label, count, extra) => {
      const active = state.filter.type === type && (type !== 'group' || state.filter.value === value);
      return '<button type="button" class="nav-item' + (active ? ' active' : '') + '" data-type="' + type + '"' + (value ? ' data-value="' + esc(value) + '"' : '') + '>' + extra + '<span>' + esc(label) + '</span><span class="count">' + count + '</span></button>';
    };
    let html = item('all', '', '全部设备', all.length, icon('layers', 16));
    html += item('pinned', '', '置顶常用', all.filter(r => r.pinned).length, '<span style="display:grid;place-items:center;width:16px">' + icon('pinSmall', 15) + '</span>');
    html += '<div class="nav-divider"></div>';
    groupsInUse(all).forEach(g => {
      html += item('group', g, g, counts[g], '<span class="group-dot" style="background:' + GROUP_COLORS[(RH.GROUPS.indexOf(g) + 2) % GROUP_COLORS.length] + '"></span>');
    });
    els.nav.innerHTML = html;
  }

  // ── 卡片 ─────────────────────────────────────────────
  // RK 走 ADB；已保存登录凭据的 RDP 记录可走 Orin 的 NVIDIA USB SSH。
  // 后者复用同一个配网弹窗，避免为两块板维护两套操作步骤。
  function wifiKind(record) {
    if (!record) return '';
    if (isVncRecord(record)) return 'rk';
    if ((record.kind || 'rdp') === 'rdp' && record.hasPassword && !!record.username) return 'orin';
    return '';
  }
  function cardHtml(r, entering) {
    const c = RH.hueIndex(r) % 6;
    const isVnc = isVncRecord(r);
    const hasCred = !!r.hasPassword;
    const active = r.id === state.selectedId;
    const launching = r.id === state.launchingId;
    const capturing = r.id === state.ops.screenshotId;
    const openingWorkspace = r.id === state.ops.workspaceId;
    const opsLocked = !!state.ops.screenshotId || state.ops.rebooting || !!state.ops.workspaceId;
    const port = r.port === RH.DEFAULT_PORT ? '' : ':' + r.port;
    const tags = [];
    if (isVnc) tags.push('<span class="tag vnc">RK 设备</span>');
    if (r.group && r.group !== '未分组') tags.push('<span class="tag' + (r.group === '开发板' ? ' blue' : '') + '">' + esc(r.group) + '</span>');
    if (!isVnc && r.autoPrepare) tags.push('<span class="tag blue" title="缺少远程桌面时自动经 SSH 准备">自动准备</span>');
    const tagRow = tags.length ? '<div class="tag-row">' + tags.join('') + '</div>' : '';
    return '<article role="listitem" tabindex="-1" class="card' + (active ? ' active' : '') + (r.pinned ? ' pinned' : '') + (entering ? ' entering' : '') + '" data-id="' + esc(r.id) + '" aria-label="' + esc(r.alias) + (I18n.language === 'en' ? ', ' : '，') + esc(r.host) + '">' +
      '<div class="card-top">' +
        '<div class="tile c' + c + '" aria-hidden="true" data-no-translate>' + esc(RH.monogram(r)) + '</div>' +
        '<div class="card-id"><div class="card-alias" data-no-translate>' + esc(r.alias) + '</div>' + tagRow +
        '<div class="card-actions">' +
          '<button type="button" class="icon-btn" data-action="info" data-id="' + esc(r.id) + '" title="设备信息" aria-label="设备信息 ' + esc(r.alias) + '"' + (r.id === state.infoId ? ' disabled' : '') + '>' + (r.id === state.infoId ? '<span class="spin"></span>' : icon('info', 14)) + '</button>' +
          '<button type="button" class="icon-btn' + (r.pinned ? ' on' : '') + '" data-action="pin" data-id="' + esc(r.id) + '" title="' + (r.pinned ? '取消置顶' : '置顶') + '" aria-label="' + (r.pinned ? '取消置顶 ' : '置顶 ') + esc(r.alias) + '" aria-pressed="' + (r.pinned ? 'true' : 'false') + '">' + icon('pin', 14) + '</button>' +
          '<button type="button" class="icon-btn" data-action="diagnose" data-id="' + esc(r.id) + '" title="连接诊断" aria-label="连接诊断 ' + esc(r.alias) + '"' + (r.id === state.diagnosingId ? ' disabled' : '') + '>' + (r.id === state.diagnosingId ? '<span class="spin"></span>' : icon('report', 14)) + '</button>' +
          (wifiKind(r) ? '<button type="button" class="icon-btn" data-action="wifi" data-id="' + esc(r.id) + '" title="Wi‑Fi 设置" aria-label="Wi‑Fi 设置 ' + esc(r.alias) + '">' + icon('wifi', 14) + '</button>' : '') +
          (isVnc ? '' : '<button type="button" class="icon-btn" data-action="inspect" data-id="' + esc(r.id) + '" title="远程桌面体检" aria-label="远程桌面体检 ' + esc(r.alias) + '"' + (r.id === state.inspectingId ? ' disabled' : '') + '>' + (r.id === state.inspectingId ? '<span class="spin"></span>' : icon('activity', 14)) + '</button>') +
          '<button type="button" class="icon-btn" data-action="copy" data-id="' + esc(r.id) + '" title="复制地址" aria-label="复制地址 ' + esc(r.host) + '">' + icon('copy', 14) + '</button>' +
          '<button type="button" class="icon-btn" data-action="edit" data-id="' + esc(r.id) + '" title="编辑" aria-label="编辑 ' + esc(r.alias) + '">' + icon('edit', 14) + '</button>' +
          '<button type="button" class="icon-btn danger" data-action="delete" data-id="' + esc(r.id) + '" title="删除" aria-label="删除 ' + esc(r.alias) + '">' + icon('trash', 14) + '</button>' +
        '</div>' +
        '</div>' +
      '</div>' +
      '<div class="card-addr">' + icon('globe', 14) + '<span class="card-host">' + esc(r.host) + '<span class="port">' + esc(port) + '</span></span>' + presenceHtml(r) + '</div>' +
      '<div class="card-meta">' + (isVnc ? '<span class="u">USB ADB</span><span class="dot"></span><span>内置 VNC · 跟随设备分辨率</span>' : '<span class="u">' + esc(r.username || (nativePlatform.linux ? nativePlatform.defaultUsername : 'Administrator')) + '</span>') + '</div>' +
      '<div class="card-ops">' +
        '<button type="button" class="op-btn reboot" data-action="reboot" data-id="' + esc(r.id) + '" title="重启远端设备（需要确认）" aria-label="重启远端设备 ' + esc(r.alias) + '"' + (opsLocked ? ' disabled' : '') + '>' + (r.id === state.ops.rebootId ? '<span class="spin"></span>' + (I18n.language === 'en' ? 'Restarting…' : '重启中…') : icon('power', 13) + tr('重启')) + '</button>' +
        '<button type="button" class="op-btn" data-action="screenshot" data-id="' + esc(r.id) + '" title="截取远端设备屏幕" aria-label="截取远端屏幕 ' + esc(r.alias) + '"' + (opsLocked ? ' disabled' : '') + '>' + (capturing ? '<span class="spin"></span>' + (I18n.language === 'en' ? 'Capturing…' : '截取中…') : icon('camera', 13) + tr('截图')) + '</button>' +
        '<button type="button" class="op-btn ssh" data-action="workspace" data-id="' + esc(r.id) + '" title="' + (isVnc ? '通过 USB ADB 打开终端与文件互传（无需 SSH 服务）' : 'SSH 终端与文件互传（需要已保存用户名和密码）') + '" aria-label="' + (isVnc ? '打开 ADB 终端与文件工作台 ' : '打开 SSH 工作台 ') + esc(r.alias) + '"' + ((!isVnc && (!hasCred || !r.username)) || opsLocked ? ' disabled' : '') + '>' + (openingWorkspace ? '<span class="spin"></span>' + (I18n.language === 'en' ? 'Opening…' : '打开中…') : icon('terminal', 13) + tr(isVnc ? '终端' : 'SSH')) + '</button>' +
      '</div>' +
      '<div class="card-foot">' +
        '<div class="foot-meta">' +
          (isVnc ? '<span class="cred adb">' + icon('monitor', 11) + 'VNC 桌面</span>' : '<span class="cred' + (hasCred ? '' : ' missing') + '">' + icon(hasCred ? 'lock' : 'key', 11) + (hasCred ? '已存密码' : '未存密码') + '</span>') +
          '<span class="when">' + esc(RH.relativeTime(r.lastConnectedAt, undefined, I18n.language)) + '</span>' +
        '</div>' +
        '<button type="button" class="connect-btn" data-action="connect" data-id="' + esc(r.id) + '"' + (launching ? ' disabled' : '') + '>' + (launching ? '<span class="spin"></span>' + (r.id === state.preparingId ? '准备中' : '启动中') : '连接' + icon('arrow', 14, 2.3)) + '</button>' +
      '</div>' +
    '</article>';
  }

  function render(opts) {
    if (!state.ready) return;
    const all = sortedRecords();
    const quick = getQuick();
    const filtered = quick ? all : getFiltered();
    els.listTitle.textContent = quick ? '全部设备' : filterName();
    els.listCount.textContent = filtered.length;
    els.search.value = state.query;
    els.clearBtn.style.display = state.query ? 'grid' : 'none';
    if (quick) {
      const p = quick.parsed;
      const who = esc(p.username || 'Administrator') + ' → ' + esc(p.host) + ':' + p.port;
      if (quick.existing) {
        els.quickSlot.innerHTML = '<button type="button" class="quick" id="quick-action"><span class="qtag gray">已有记录</span><span class="qtext"><b data-no-translate>' + esc(quick.existing.alias) + '</b> · 回车连接</span><span class="qenter"><kbd>Enter ↵</kbd></span></button>';
      } else if (p.password) {
        els.quickSlot.innerHTML = '<button type="button" class="quick" id="quick-action"><span class="qtag">新设备</span><span class="qtext mono">' + who + ' <span style="font-family:var(--sans)">· 存入本机并连接</span></span><span class="qenter"><kbd>Enter ↵</kbd></span></button>';
      } else {
        els.quickSlot.innerHTML = '<button type="button" class="quick" id="quick-action"><span class="qtag">新设备</span><span class="qtext mono">' + who + ' <span style="font-family:var(--sans)">· 回车完善信息</span></span><span class="qenter"><kbd>Enter ↵</kbd></span></button>';
      }
    } else {
      els.quickSlot.innerHTML = '';
    }
    if (state.selectedId && !filtered.some(r => r.id === state.selectedId)) state.selectedId = null;
    if (filtered.length && !state.selectedId) {
      const first = filtered.find(r => r.id === opts?.focusId) || filtered[0];
      state.selectedId = first.id;
    }
    if (!filtered.length) {
      const isSearch = state.query.trim();
      els.grid.innerHTML = '<div class="empty"><div class="orb">' + icon(isSearch ? 'globe' : 'layers', 24, 1.8) + '</div><b>' + (isSearch ? '没有找到匹配的设备' : '还没有设备') + '</b><span>' + (isSearch ? '换个关键词试试。' : '添加设备地址即可连接。') + '</span>' + (isSearch ? '<button type="button" data-action="clear-search">清空搜索</button>' : '<button type="button" data-action="new">新建连接</button>') + '</div>';
    } else {
      els.grid.innerHTML = filtered.map(r => cardHtml(r, r.id === opts?.focusId)).join('') +
        '<button type="button" class="add-tile" data-action="new" aria-label="添加设备"><span class="plus"><svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><path d="M12 5v14M5 12h14"/></svg></span><b>添加设备</b></button>';
    }
    renderNav();
      renderUpdateState();
  }

  function schedulePresence(delay = STATUS_INTERVAL_MS) {
    clearTimeout(presence.timer);
    presence.timer = null;
    if (!state.ready) return;
    presence.timer = setTimeout(pollPresence, delay);
  }

  async function pollPresence() {
    presence.timer = null;
    if (!state.ready) return;
    if (document.hidden || presence.busy) { schedulePresence(); return; }
    presence.busy = true;
    presence.lastAttemptAt = Date.now();
    try {
      const data = await api('GET', '/api/statuses', undefined, 8000);
      if (state.ready && data && Array.isArray(data.statuses)) {
        const valid = new Set(state.records.map(r => r.id));
        const next = Object.create(null);
        for (const item of data.statuses) {
          if (!item || !valid.has(item.id) || item.id in next) continue;
          next[item.id] = ['online', 'offline', 'unauthorized', 'unknown'].includes(item.status) ? item.status : 'unknown';
        }
        for (const id of valid) if (!(id in next)) next[id] = 'unknown';
        presence.byId = next;
        render();
      }
    } catch (err) {
      // 后台暂时不可达时保留最近一次成功结果；从未成功过才显示“状态未知”。
      if (!Object.keys(presence.byId).length && state.ready) { presence.attempted = true; render(); }
    } finally {
      presence.attempted = true;
      presence.busy = false;
      if (state.ready) schedulePresence();
    }
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) { clearTimeout(presence.timer); presence.timer = null; return; }
    if (state.ready && !presence.busy && Date.now() - presence.lastAttemptAt >= STATUS_INTERVAL_MS) schedulePresence(250);
  });

  function renderUnavailable(title, detail) {
    els.listTitle.textContent = '未连接';
    els.listCount.textContent = '0';
    els.quickSlot.innerHTML = '';
    els.nav.innerHTML = '';
    els.grid.innerHTML = '<div class="empty"><div class="orb">' + icon('globe', 24, 1.8) + '</div><b>' + esc(title) + '</b><span>' + esc(detail) + '</span></div>';
  }

  function select(id, scroll) {
    if (!id) return;
    state.selectedId = id;
    els.grid.querySelectorAll('.card').forEach(c => c.classList.toggle('active', c.dataset.id === id));
    if (scroll) {
      const el = els.grid.querySelector('.card[data-id="' + CSS.escape(id) + '"]');
      if (el) el.scrollIntoView({ block: 'nearest' });
    }
  }

  // ── 通知 ─────────────────────────────────────────────
  function dismissToast(el) {
    if (!el || !el.isConnected) return;
    el.classList.add('out');
    setTimeout(() => { if (el.isConnected) el.remove(); }, 190);
  }
  function simpleToast(html, ms) {
    const el = document.createElement('div');
    el.className = 'toast';
    el.innerHTML = html;
    els.toastLayer.appendChild(el);
    setTimeout(() => dismissToast(el), ms || 2600);
    return el;
  }
  function showError(err, title) {
    if (err && (err.code === 'UNAUTHORIZED' || err.code === 'NO_TOKEN')) {
      showFatal('连接会话已失效', err.message);
      return;
    }
    const message = err && err.message ? err.message : '发生未知错误，请重试。';
    simpleToast('<div class="toast-row"><div class="toast-ico danger">' + icon('close', 15, 2.2) + '</div><div class="toast-body"><div class="toast-title">' + esc(title || '操作失败') + '</div><div class="toast-sub">' + esc(message) + '</div></div><button type="button" class="toast-close" data-toast="close" aria-label="关闭通知">' + icon('close', 13, 2.2) + '</button></div>', 7000);
  }

  const failure = { recordId: null };
  function failureHint(code, title) {
    if (title === '环境准备失败') {
      if (code === 'SSH_AUTH_FAILED') return '请检查设备用户名、密码，以及设备是否允许该用户通过 SSH 登录。';
      if (code === 'SSH_UNREACHABLE') return '请检查设备是否开机、IP 是否正确、是否在同一网络，以及 SSH（22）是否可达。';
      if (code === 'SSH_HOST_KEY_CHANGED') return '设备指纹与首次记录不同。请先确认设备是否重装或更换；为安全起见本次没有继续连接。';
      if (code === 'UNSUPPORTED_RDP_PORT') return '自动准备仅使用默认 RDP 端口 3389。请恢复该端口，或关闭自动准备后连接。';
      if (code === 'MISSING_PASSWORD') return '自动准备需要保存设备密码。请编辑连接并补充密码后重试。';
      if (code === 'RDP_NOT_READY') return '设备的远程桌面服务还没有在 3389 端口就绪。请确认桌面已登录、防火墙放行 3389 后重试。';
      if (code === 'PREPARE_TIMEOUT') return '准备操作等待超时，设备可能仍在完成安装。请稍后再试，不要同时反复操作设备。';
      if (code === 'PREPARE_IN_PROGRESS') return '这台设备已经有一个准备任务在进行，请等待它结束，不要重复启动。';
      if (code === 'SSH_UNAVAILABLE') return '请安装发行版提供的 python3-paramiko 后重新启动客户端；也可以关闭自动准备，直接连接已开启远程桌面的设备。';
      if (code === 'UNSUPPORTED_DEVICE' || code === 'UNSUPPORTED_DESKTOP' || code === 'UNSUPPORTED_SYSTEM') return '自动准备仅支持 Ubuntu 22.04 / 24.04 的活跃 GNOME 桌面。也可以手动开启远程桌面后，用普通连接。';
      if (code === 'HEADLESS_GDM_UNSUPPORTED') return 'Jetson 无屏适配要求该 Ubuntu 账号已设置 GDM 自动登录并使用 Xorg。请先按设备基线核对登录设置，再重试。';
      if (code === 'HEADLESS_DISPLAY_UNSUPPORTED') return '设备没有可用显示输出，但已有自定义 Xorg 或显示布局。本程序不会覆盖它们，请先按设备文档核对或还原。';
      if (code === 'HEADLESS_DISPLAY_PROBE_FAILED' || code === 'KEYRING_UNAVAILABLE') return '请确认设备仍处于已登录的 Xorg 桌面，且该用户的 D-Bus 会话可用，再重试。';
      if (code === 'KEYRING_EXISTING_UNKNOWN') return '设备上已有未知或不完整的密钥环恢复组件，本程序没有覆盖。请先检查已有组件或权限后重试。';
      if (code === 'KEYRING_UNLOCK_FAILED' || code === 'KEYRING_RESTORE_FAILED') return '请确认保存的设备密码与该账号的登录密钥环密码一致，再重试。若设备已经重启或会话已重建，请先在设备上解锁桌面。';
      if (code === 'KEYRING_INSTALL_FAILED') return '请检查设备上的 systemd、python3、可用磁盘和 D-Bus 会话；首次安装失败会撤销本次组件，修正后可重试。';
      if (code === 'HEADLESS_DISPLAY_CONFIG_FAILED' || code === 'HEADLESS_MONITORS_CONFIG_FAILED') return '请检查设备的 Xorg 基线、显示布局与用户配置目录权限。本程序不会覆盖未知配置，修正后可重试。';
      if (code === 'DISPLAY_RESTART_FAILED' || code === 'DISPLAY_NOT_READY') return '显示配置已准备，但图形会话尚未就绪。请等待设备完成登录后重试；如需人工排查，原配置备份位于 /var/backups/remote-helper/headless-gnome42。';
      return '请根据失败原因处理设备后重试；本次没有自动打开远程桌面。';
    }
    if (code === 'CREDENTIAL_UNAVAILABLE') return nativePlatform.linux ? '请确认当前用户仍能访问密钥环或私有密钥文件（~/.local/share/remote-helper）；如果系统密钥环已更换，请重新保存该连接的密码。' : '请确认当前 Windows 用户可以保存凭据，然后重试；也可以清除已保存的密码，改由 Windows 安全提示输入。';
    if (code === 'LAUNCH_FAILED' || code === 'RDP_CLIENT_ERROR') return nativePlatform.linux ? '请确认已安装 FreeRDP 且当前是图形桌面会话（DISPLAY 或 WAYLAND_DISPLAY 可用），然后重试；也可查看 data 目录中的 logs/freerdp.log。' : '请确认这台电脑可以正常运行 Windows 远程桌面（mstsc.exe），然后重试。';
    if (code === 'ADB_UNAVAILABLE') return '内置 ADB 工具不可用。请重新安装完整客户端，或确认安全软件没有隔离程序文件。';
    if (code === 'ADB_DEVICE_NOT_FOUND') return '没有找到这台 RK 设备。请确认 USB 线已连接、设备已开启 USB 调试（或 ADB 网络调试），并且 adb devices 能看到该序列号。';
    if (code === 'ADB_UNAUTHORIZED') return 'RK 设备尚未授权这台电脑的 USB 调试。请在 RK 设备上确认授权弹窗，或检查设备 ADB 配置后重试。';
    if (code === 'ADB_OFFLINE') return 'RK 设备当前处于离线状态。请重新插拔 USB 线或重启设备的 ADB 服务后重试。';
    if (code === 'ADB_DEVICE_UNAVAILABLE') return '无法通过 ADB 连接这台 RK 设备。请确认设备在线、USB 调试已开启且 ADB 驱动正常，然后重试。';
    if (code === 'ADB_FORWARD_FAILED') return '无法创建到 RK 设备 VNC（5900）的 ADB 端口转发。请确认设备上的 Weston VNC 已启动并监听相应端口。';
    if (code === 'ADB_TIMEOUT') return 'ADB 命令执行超时，请检查 USB 连接后重试。';
    if (code === 'VNC_START_FAILED') {
      return nativePlatform.linux
        ? '本机 VNC 远程桌面服务启动失败。请检查本机 127.0.0.1 回环网络与防火墙后重试。'
        : '无法启动内置 VNC 远程桌面通道。请确认内置 ADB 工具可用、USB 连接正常后重试。';
    }
    if (code === 'VNC_VIEWER_FAILED') return '无法打开内置 VNC 远程桌面窗口。请确认本机 WebView 组件可用，并查看本机日志。';
    return '请检查设备是否开机、网络是否可达，以及远程桌面是否已开启，然后重试。';
  }
  function showConnectionFailure(err, title, record) {
    if (err && (err.code === 'UNAUTHORIZED' || err.code === 'NO_TOKEN')) {
      showFatal('连接会话已失效', err.message);
      return;
    }
    const code = (err && err.code) || 'UNKNOWN';
    const message = (err && err.message) || '发生未知错误，请重试。';
    failure.recordId = record ? record.id : null;
    els.failureTitle.textContent = title || '连接失败';
    els.failureContext.textContent = record ? (isVncRecord(record) ? record.alias + '  ·  USB ADB  ·  ' + hostForDisplay(record.host) + ':' + record.port : record.alias + '  ·  ' + (record.username || 'Administrator') + ' @ ' + hostForDisplay(record.host) + ':' + record.port) : '';
    els.failureReason.textContent = message;
    els.failureHint.textContent = failureHint(code, title);
    els.failureCode.textContent = '错误代码  ' + code;
    els.failureCopy.textContent = '复制原因';
    els.failureLayer.classList.add('open');
    els.failureLayer.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    setTimeout(() => { if (els.failureLayer.classList.contains('open')) els.failureRetry.focus(); }, 30);
  }
  function closeConnectionFailure(restoreFocus) {
    if (!els.failureLayer.classList.contains('open')) return;
    const recordId = failure.recordId;
    els.failureLayer.classList.remove('open');
    els.failureLayer.setAttribute('aria-hidden', 'true');
    document.body.style.overflow = els.overlay.classList.contains('open') ? 'hidden' : '';
    failure.recordId = null;
    if (restoreFocus && recordId && state.ready) {
      const btn = els.grid.querySelector('.card[data-id="' + CSS.escape(recordId) + '"] [data-action="connect"]');
      if (btn) btn.focus();
    }
  }

  // ── 通过 USB 探索设备 ─────────────────────────────────
  function discoveryErrorMessage(err) {
    const fallback = 'USB 设备探索失败，请检查 USB 连接后重试。';
    if (!err) return tr(fallback);
    if (err.code === 'TIMEOUT') return tr('探索超时，请检查 USB 连接后重新扫描。');
    const raw = err.message || '';
    const translated = tr(raw);
    if (I18n.language === 'en' && translated === raw && /[\u3400-\u9fff]/.test(raw)) return tr(fallback);
    return translated || tr(fallback);
  }

  function discoveryTitle(candidate) {
    const titles = {
      'rk3576': 'RK3576 设备', 'rk-other': 'Rockchip 设备', 'adb-pending': 'ADB 设备', 'adb-other': 'ADB 设备',
      'nvidia-usb': 'NVIDIA USB 设备', 'orin-usb': 'NVIDIA Orin USB 设备', 'usb-rdp': 'USB 网络设备', 'usb-network': 'USB 网络设备'
    };
    return tr(titles[candidate.device_type] || (candidate.kind === 'adb-vnc' ? 'ADB 设备' : 'USB 网络设备'));
  }

  function discoveryBadge(candidate, duplicate) {
    if (duplicate) return { label: tr('已有卡片'), cls: 'duplicate' };
    if (candidate.status === 'lan-address-required') return { label: tr('需读取地址'), cls: 'warn' };
    if (candidate.available) {
      return candidate.status === 'rdp-unreachable'
        ? { label: tr('可先保存'), cls: 'warn' }
        : { label: tr('可创建'), cls: 'ready' };
    }
    const labels = {
      'unauthorized': '等待授权', 'offline': '离线', 'no-permissions': '无设备访问权限', 'unrecognized': '未识别',
      'unsupported': '不自动创建', 'unsupported-state': '不自动创建'
    };
    const label = labels[candidate.status];
    return label ? { label: tr(label), cls: 'gray' } : { label: tr('不可用'), cls: 'gray' };
  }

  function discoveryHint(candidate, duplicate) {
    if (duplicate) return tr('已保存在卡片「{alias}」中。可直接使用已有卡片，不会重复创建。').replace('{alias}', duplicate.alias);
    if (candidate.status === 'lan-address-required') return tr('检测到 NVIDIA USB 设备。USB 直连地址不是局域网地址；请读取这台设备的可用局域网 IPv4 后再创建卡片。');
    if (candidate.available) {
      if (candidate.kind === 'adb-vnc') return tr('已识别为 RK3576，可通过 ADB 连接内置 VNC，无需填写 IP。');
      if (candidate.status === 'rdp-unreachable') return tr('已识别为支持远程桌面的 USB 网络设备，但远程桌面端口暂时未响应。可先保存地址，待远程桌面就绪后再连接。');
      return tr('已通过 USB 网络取得地址，远程桌面端口可达。');
    }
    const hints = {
      'unauthorized': '设备已枚举，但尚未允许这台电脑进行 USB 调试。请在设备上确认授权弹窗后重新扫描。',
      'offline': 'ADB 显示设备离线。请重新插拔 USB 线或检查设备后重新扫描。',
      'no-permissions': '系统拒绝了这台电脑的 USB 设备访问权限。请检查系统的 udev 权限规则后重新扫描。',
      'unsupported-state': 'ADB 当前状态无法用于连接，请检查设备后重新扫描。',
      'unrecognized': '检测到 USB 网络接口，但无法确认它是远程桌面设备。可查看设备网络配置，或手动添加地址。'
    };
    if (hints[candidate.status]) return tr(hints[candidate.status]);
    if (candidate.device_type === 'rk-other') return tr('检测到 Rockchip ADB 设备，但当前仅自动创建 RK3576 的内置 VNC 连接。');
    if (candidate.kind === 'adb-vnc') return tr('检测到 ADB 设备，但未能识别为支持的设备，暂不自动创建。');
    return tr('未能识别此设备的连接方式。');
  }

  function discoveryWarningsHtml(warnings) {
    if (!Array.isArray(warnings) || !warnings.length) return '';
    const generic = {
      'ADB_UNAVAILABLE': '内置 ADB 工具不可用，无法扫描 ADB 设备。',
      'ADB_TIMEOUT': 'ADB 扫描超时，ADB 设备信息可能不完整。',
      'ADB_DISCOVERY_FAILED': 'ADB 设备扫描失败，仍可查看 USB 网络设备。',
      'USB_NETWORK_ENUM_FAILED': '无法读取本机 USB 网络接口，仍可查看 ADB 设备。'
    };
    const items = warnings.map(warning => {
      if (!warning) return '';
      const raw = String(warning.message || '');
      const known = generic[warning.code];
      let message = known ? tr(known) : tr(raw);
      if (!known && I18n.language === 'en' && message === raw && /[\u3400-\u9fff]/.test(raw)) message = tr('USB 接口信息读取不完整，请重新扫描或查看本机日志。');
      const detail = known && raw && !/[\u3400-\u9fff]/.test(raw) ? '<span class="raw" data-no-translate>' + esc(raw) + '</span>' : '';
      return '<li>' + esc(message) + detail + '</li>';
    }).join('');
    if (!items) return '';
    return '<details class="discover-warnings"><summary>' + esc(tr('部分 USB 信息未能读取')) + '</summary><ul>' + items + '</ul></details>';
  }

  function discoveryDuplicate(candidate) {
    const ref = candidate.duplicateOf;
    if (!ref) return null;
    // Both backends return a snapshot {id, alias, host, port}. Accept an id-only
    // reference too so older fixtures remain readable.
    const id = typeof ref === 'object' ? ref.id : ref;
    if (typeof id !== 'string' || !id) return null;
    const local = getRecord(id);
    if (local) return local;
    return { id, alias: (typeof ref === 'object' && (ref.alias || ref.host)) || tr('已保存的连接') };
  }

  function discoveryItemHtml(candidate, index) {
    const duplicate = discoveryDuplicate(candidate);
    const badge = discoveryBadge(candidate, duplicate);
    const statusClass = duplicate ? 'duplicate' : candidate.available ? (candidate.status === 'rdp-unreachable' ? 'pending' : 'ready') : 'unavailable';
    const address = candidate.address || candidate.host || (candidate.status === 'lan-address-required' ? tr('读取后显示') : '');
    const addressLabel = candidate.kind === 'adb-vnc' ? tr('ADB 序列号') : tr('设备地址');
    const note = String(candidate.note || '').trim();
    let action = '';
    if (duplicate) {
      action = '<button type="button" class="discover-action existing" data-discovery-action="existing" data-id="' + esc(duplicate.id) + '">' + esc(tr('查看已有卡片')) + '</button>';
    } else if (candidate.available) {
      action = '<button type="button" class="discover-action create" data-discovery-action="create" data-candidate-index="' + index + '">' + esc(tr('预填创建卡片')) + '</button>';
    } else if (candidate.status === 'lan-address-required') {
      action = '<button type="button" class="discover-action create" data-discovery-action="lan" data-candidate-index="' + index + '">' + esc(tr('读取局域网地址')) + '</button>';
    }
    return '<li class="discover-item ' + statusClass + '" data-device-type="' + esc(candidate.device_type || '') + '" data-device-status="' + esc(candidate.status || '') + '">' +
      '<span class="discover-item-icon">' + icon(candidate.kind === 'adb-vnc' ? 'usb' : 'monitor', 18, 1.9) + '</span>' +
      '<div class="discover-main"><div class="discover-title-row"><span class="discover-title">' + esc(discoveryTitle(candidate)) + '</span><span class="discover-badge ' + badge.cls + '">' + esc(badge.label) + '</span></div>' +
      '<div class="discover-address"><b>' + esc(addressLabel) + '</b><code data-no-translate>' + esc(address) + '</code></div>' +
      '<p class="discover-hint">' + esc(discoveryHint(candidate, duplicate)) + '</p>' +
      (note ? '<p class="discover-note" title="' + esc(note) + '">' + '<span data-no-translate>' + esc(note) + '</span></p>' : '') + '</div>' + action + '</li>';
  }

  function renderDiscovery() {
    if (!discovery.open) return;
    discover.rescan.disabled = discovery.loading;
    if (discovery.loading) {
      discover.body.innerHTML = '<div class="discover-state" role="status"><div class="discover-spinner" aria-hidden="true"></div><b>' + esc(tr('正在探索 USB 设备')) + '</b><p>' + esc(tr('正在读取本机的 ADB 和 USB 网络接口，请稍候…')) + '</p></div>';
      return;
    }
    if (discovery.error) {
      discover.body.innerHTML = '<div class="discover-state"><div class="discover-state-icon warn">' + icon('usb', 23, 1.8) + '</div><b>' + esc(tr('无法探索 USB 设备')) + '</b><p>' + esc(discoveryErrorMessage(discovery.error)) + '</p><p>' + esc(tr('请确认 USB 线已连接，然后点击“重新扫描”。')) + '</p></div>';
      return;
    }
    const data = discovery.data || { devices: [], warnings: [] };
    const devices = Array.isArray(data.devices) ? data.devices : [];
    const warnings = discoveryWarningsHtml(data.warnings);
    if (!devices.length) {
      discover.body.innerHTML = warnings + '<div class="discover-state"><div class="discover-state-icon">' + icon('usb', 23, 1.8) + '</div><b>' + esc(tr('没有发现 USB 设备')) + '</b><p>' + esc(tr('请确认设备已通过 USB 连接，并且 USB 网络或 USB 调试已启用。')) + '</p></div>';
      return;
    }
    discover.body.innerHTML = warnings + discoveryLanFormHtml() + '<ul class="discover-list">' + devices.map(discoveryItemHtml).join('') + '</ul>';
  }

  function discoveryLanFormHtml() {
    if (!lanLookup.candidate) return '';
    const busy = lanLookup.busy;
    return '<form class="discover-lan-form" id="discover-lan-form" autocomplete="off" aria-busy="' + busy + '">' +
      '<div class="discover-lan-title"><b>' + esc(tr('读取 NVIDIA USB 设备的局域网地址')) + '</b></div>' +
      '<p>' + esc(tr('请输入这台设备的 SSH 用户名和密码。仅用于本次通过 USB 读取网络接口，不会保存到卡片。')) + '</p>' +
      '<label>' + esc(tr('SSH 用户名')) + '<input id="discover-lan-user" type="text" autocomplete="off" spellcheck="false" maxlength="128" value="' + esc(lanLookup.username) + '"' + (busy ? ' disabled' : '') + '></label>' +
      '<label>' + esc(tr('SSH 密码')) + '<input id="discover-lan-pass" type="password" autocomplete="off" maxlength="1024" value=""' + (busy ? ' disabled' : '') + '></label>' +
      (lanLookup.error ? '<p class="discover-lan-error" role="alert">' + esc(lanLookup.error) + '</p>' : '') +
      '<div class="discover-lan-actions"><button type="button" class="discover-action" data-discovery-action="lan-cancel"' + (busy ? ' disabled' : '') + '>' + esc(tr('取消')) + '</button>' +
      '<button type="submit" class="discover-action create"' + (busy ? ' disabled' : '') + '>' + esc(tr(busy ? '正在读取…' : '读取地址')) + '</button></div></form>';
  }

  async function resolveLanAddress() {
    if (!lanLookup.candidate || lanLookup.busy || !discovery.open) return;
    const userInput = $('discover-lan-user');
    const passInput = $('discover-lan-pass');
    const username = userInput ? userInput.value.trim() : '';
    const password = passInput ? passInput.value : '';
    lanLookup.username = username;
    if (!username || !password) {
      lanLookup.error = tr('请输入这台设备的用户名和密码。');
      renderDiscovery();
      return;
    }
    const generation = discovery.generation;
    const gateway = lanLookup.candidate.usbHost || '';
    lanLookup.busy = true;
    lanLookup.error = '';
    renderDiscovery();
    try {
      const data = await api('POST', '/api/usb-lan-address', { gateway, username, password }, 25000);
      if (!discovery.open || generation !== discovery.generation) return;
      const list = discovery.data && Array.isArray(discovery.data.devices) ? discovery.data.devices : [];
      const found = data && data.device;
      if (!found || !found.address) throw { code: 'USB_LAN_UNREADABLE', message: tr('设备未返回可用的局域网地址。') };
      const index = list.findIndex(item => item && item.id === found.id);
      if (index >= 0) list[index] = found; else list.push(found);
      lanLookup.candidate = null;
    } catch (err) {
      if (!discovery.open || generation !== discovery.generation) return;
      if (err && (err.code === 'UNAUTHORIZED' || err.code === 'NO_TOKEN')) {
        closeDiscovery(false);
        showFatal('连接会话已失效', err.message);
        return;
      }
      lanLookup.error = discoveryErrorMessage(err, '读取失败，请检查设备的用户名、密码和连接状态后重试。');
    } finally {
      if (discovery.open && generation === discovery.generation) {
        lanLookup.busy = false;
        renderDiscovery();
      }
    }
  }

  async function scanDiscovery() {
    if (!discovery.open) return;
    const generation = ++discovery.generation;
    discovery.loading = true;
    discovery.data = null;
    discovery.error = null;
    lanLookup.candidate = null;
    lanLookup.busy = false;
    lanLookup.error = '';
    lanLookup.username = '';
    renderDiscovery();
    try {
      const data = await api('POST', '/api/usb-discovery', {});
      if (!discovery.open || generation !== discovery.generation) return;
      discovery.data = { devices: Array.isArray(data.devices) ? data.devices : [], warnings: Array.isArray(data.warnings) ? data.warnings : [] };
    } catch (err) {
      if (!discovery.open || generation !== discovery.generation) return;
      if (err && (err.code === 'UNAUTHORIZED' || err.code === 'NO_TOKEN')) {
        closeDiscovery(false);
        showFatal('连接会话已失效', err.message);
        return;
      }
      discovery.error = err;
    } finally {
      if (discovery.open && generation === discovery.generation) {
        discovery.loading = false;
        renderDiscovery();
      }
    }
  }

  function openDiscovery() {
    if (!state.ready || state.fatal || state.busy || discovery.open) return;
    discovery.open = true;
    discover.layer.classList.add('open');
    discover.layer.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    discover.close.focus();
    scanDiscovery();
  }

  function closeDiscovery(restoreFocus = true) {
    if (!discovery.open) return;
    discovery.open = false;
    discovery.loading = false;
    discovery.data = null;
    discovery.error = null;
    lanLookup.candidate = null;
    lanLookup.busy = false;
    lanLookup.error = '';
    lanLookup.username = '';
    discovery.generation++;
    discover.layer.classList.remove('open');
    discover.layer.setAttribute('aria-hidden', 'true');
    document.body.style.overflow = els.overlay.classList.contains('open') || els.failureLayer.classList.contains('open') ? 'hidden' : '';
    if (restoreFocus && state.ready) discover.button.focus();
  }

  function focusDiscoveredRecord(id) {
    const record = getRecord(id);
    closeDiscovery(false);
    if (!record) {
      simpleToast('<div class="toast-row"><div class="toast-ico gray">' + icon('usb', 15, 1.9) + '</div><div class="toast-body"><div class="toast-title">' + esc(tr('原卡片已不存在，正在重新扫描…')) + '</div></div></div>', 2200);
      openDiscovery();
      return;
    }
    state.query = '';
    els.search.value = '';
    state.filter = { type: 'all' };
    state.selectedId = record.id;
    render({ focusId: record.id });
    const card = els.grid.querySelector('.card[data-id="' + CSS.escape(record.id) + '"]');
    if (card) {
      card.scrollIntoView({ block: 'center', behavior: 'smooth' });
      card.focus({ preventScroll: true });
    }
    simpleToast('<div class="toast-row"><div class="toast-ico">' + icon('check', 16, 2.3) + '</div><div class="toast-body"><div class="toast-title">' + esc(tr('已定位到已有卡片')) + '</div><div class="toast-sub" data-no-translate>' + esc(record.alias) + '</div></div></div>', 2400);
  }

  function prefillDiscoveryCandidate(candidate) {
    if (!candidate || !candidate.available || !state.ready || state.fatal || state.busy) return;
    if (candidate.kind !== 'adb-vnc' && candidate.kind !== 'rdp') return;
    const kind = candidate.kind === 'adb-vnc' ? 'adb-vnc' : 'rdp';
    const rawAlias = String(candidate.suggested_alias || '').trim();
    const alias = rawAlias ? tr(rawAlias) : discoveryTitle(candidate);
    closeDiscovery(false);
    openForm({
      mode: 'add', kind: kind,
      prefill: {
        host: candidate.host,
        port: kind === 'adb-vnc' ? 5900 : (Number(candidate.port) || 3389),
        alias: alias, username: '', password: ''
      }
    });
  }

  function copyText(text) {
    if (navigator.clipboard && navigator.clipboard.writeText) return navigator.clipboard.writeText(text).catch(() => fallbackCopy(text));
    return Promise.resolve(fallbackCopy(text));
  }
  function fallbackCopy(text) {
    try {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.style.cssText = 'position:fixed;opacity:0';
      document.body.appendChild(ta);
      ta.select();
      document.execCommand('copy');
      ta.remove();
    } catch (e) { /* ignore */ }
  }
  function toastCopied(text) {
    simpleToast('<div class="toast-row"><div class="toast-ico">' + icon('check', 16, 2.3) + '</div><div class="toast-body"><div class="toast-title">已复制</div><div class="toast-sub">' + esc(text) + '</div></div></div>', 2200);
  }

  function showFatal(title, detail) {
    state.fatal = true;
    state.ready = false;
    renderUnavailable('工作台不可用', detail);
    els.form.style.display = 'none';
    const old = document.getElementById('fatal-dialog');
    if (old) old.remove();
    const box = document.createElement('div');
    box.className = 'dialog';
    box.id = 'fatal-dialog';
    box.setAttribute('role', 'alertdialog');
    box.setAttribute('aria-modal', 'true');
    box.setAttribute('aria-labelledby', 'fatal-title');
    box.innerHTML = '<div class="dlg-top"><div><h3 id="fatal-title">' + esc(title) + '</h3></div></div>' +
      '<p class="fatal-note">' + esc(detail) + '</p>' +
      '<div class="dlg-foot"><span></span><div class="right"><button type="button" class="btn primary" id="fatal-reload">重新加载</button></div></div>';
    els.overlay.appendChild(box);
    els.overlay.classList.add('open');
    els.overlay.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    const btn = document.getElementById('fatal-reload');
    if (btn) btn.addEventListener('click', () => location.reload());
    if (btn) btn.focus();
  }

  // ── 连接：由应用后台交给系统远程桌面客户端 ───
  function launchToastHtml(record, command) {
    const isVnc = isVncRecord(record);
    const hint = isVnc ? '<div class="toast-sub">内置 VNC 远程桌面已打开；关闭窗口后将自动释放 ADB 端口转发。</div>' : (record.hasPassword ? '' : (nativePlatform.linux ? '<div class="toast-sub">未保存密码，请在 FreeRDP 登录窗口中输入凭据。</div>' : '<div class="toast-sub">未保存密码，请在 Windows 安全提示中输入凭据。</div>'));
    return '<div class="toast-row"><div class="toast-ico blue">' + icon('arrow', 16, 2.3) + '</div>' +
      '<div class="toast-body"><div class="toast-title">' + (isVnc ? '已打开 RK 远程桌面' : '已启动远程桌面连接') + '</div>' +
      '<div class="toast-sub" data-no-translate>' + esc(record.alias) + ' · ' + esc(record.host) + ':' + record.port + '</div>' + hint + '</div>' +
      '<button type="button" class="toast-close" data-toast="close" aria-label="关闭通知">' + icon('close', 13, 2.2) + '</button></div>' +
      '<details class="toast-details"><summary>启动命令</summary><div class="toast-cmd"><code>' + esc(command) + '</code><button type="button" data-copy-cmd="' + esc(command) + '">复制命令</button></div></details>';
  }
  function showLaunchToast(record, command) {
    const el = document.createElement('div');
    el.className = 'toast';
    el.dataset.kind = 'launch';
    el.innerHTML = launchToastHtml(record, command);
    els.toastLayer.appendChild(el);
    setTimeout(() => dismissToast(el), 9000);
    return el;
  }

  function showPrepareToast(record) {
    const el = document.createElement('div');
    el.className = 'toast';
    el.dataset.kind = 'prepare';
    el.innerHTML = '<div class="toast-row"><div class="toast-ico blue"><span class="spin"></span></div><div class="toast-body">' +
      '<div class="toast-title">正在准备远程桌面环境</div>' +
      '<div class="toast-sub" data-no-translate>' + esc(record.alias) + ' · ' + esc(record.host) + ':' + record.port + '</div>' +
      '<div class="toast-progress">正在连接设备并检查环境…</div></div></div>';
    els.toastLayer.appendChild(el);
    return el;
  }
  function updatePrepareToast(el, message) {
    if (!el || !el.isConnected || !message) return;
    const line = el.querySelector('.toast-progress');
    if (line && line.textContent !== message) line.textContent = message;
  }
  function wait(ms) { return new Promise(resolve => setTimeout(resolve, ms)); }

  async function connectRecord(record) {
    if (!record || state.launchingId || state.fatal) return;
    state.launchingId = record.id;
    state.preparingId = record.autoPrepare ? record.id : null;
    state.selectedId = record.id;
    render();
    let errorTitle = '连接失败';
    try {
      const connectBody = isVncRecord(record) ? { lang: I18n.language === 'en' ? 'en' : 'zh' } : {};
      const data = await api('POST', '/api/records/' + encodeURIComponent(record.id) + '/connect', connectBody);
      if (data.preparing) {
        errorTitle = '环境准备失败';
        const preparingToast = showPrepareToast(record);
        try {
          let job = null;
          for (;;) {
            const status = await api('GET', '/api/prepares/' + encodeURIComponent(data.jobId));
            job = status.job;
            if (!job) throw new Error('没有找到这次环境准备任务，请重试。');
            if (job.status === 'succeeded') break;
            if (job.status === 'failed') {
              const failure = new Error((job.error && job.error.message) || '设备环境准备失败，请稍后重试。');
              failure.code = (job.error && job.error.code) || 'PREPARE_FAILED';
              throw failure;
            }
            updatePrepareToast(preparingToast, job.message);
            await wait(700);
          }
          updatePrepareToast(preparingToast, job.message);
          dismissToast(preparingToast);
          if (!job.launch || !job.launch.record) throw new Error('后台准备已完成，但没有返回远程桌面启动结果，请重试。');
          const launched = job.launch.record;
          replaceRecord(launched);
          state.launchingId = null;
          state.preparingId = null;
          render();
          showLaunchToast(launched, job.launch.command || clientFallback(launched));
        } catch (err) {
          dismissToast(preparingToast);
          throw err;
        }
      } else {
        replaceRecord(data.record);
        state.launchingId = null;
        state.preparingId = null;
        render();
        showLaunchToast(data.record, data.command || clientFallback(record));
      }
    } catch (err) {
      state.launchingId = null;
      state.preparingId = null;
      if (state.ready) render();
      showConnectionFailure(err, errorTitle, record);
    }
  }

  // ── 粘贴地址的快捷动作 ───────────────────────────────
  async function handleQuick() {
    const quick = getQuick();
    if (!quick) return false;
    const parsed = quick.parsed;
    if (quick.existing) {
      state.query = '';
      els.search.value = '';
      state.selectedId = quick.existing.id;
      if (state.filter.type === 'pinned' || (state.filter.type === 'group' && state.filter.value !== quick.existing.group)) state.filter = { type: 'all' };
      render();
      await connectRecord(getRecord(quick.existing.id) || quick.existing);
      return true;
    }
    if (state.busy) return true;
    if (parsed.password) {
      state.busy = true;
      let created = null;
      try {
        const data = await api('POST', '/api/records', { alias: parsed.host, host: parsed.host, port: parsed.port, username: parsed.username, password: parsed.password, group: '未分组' });
        created = data.record;
        replaceRecord(created);
        state.query = '';
        els.search.value = '';
        state.filter = { type: 'all' };
        state.selectedId = created.id;
        render({ focusId: created.id });
      } catch (err) {
        showError(err, '保存失败');
      } finally {
        state.busy = false;
      }
      if (created && state.ready) await connectRecord(created);
      return true;
    }
    openForm({ mode: 'add', prefill: parsed });
    return true;
  }

  // ── 卡片动作 ─────────────────────────────────────────
  async function togglePin(id) {
    if (state.busy || state.fatal) return;
    const record = getRecord(id);
    if (!record) return;
    state.busy = true;
    try {
      const data = await api('PUT', '/api/records/' + encodeURIComponent(id), { pinned: !record.pinned });
      replaceRecord(data.record);
      render();
      const nowPinned = !!data.record.pinned;
      simpleToast('<div class="toast-row"><div class="toast-ico ' + (nowPinned ? 'blue' : 'gray') + '">' + icon('pin', 15, 1.9) + '</div><div class="toast-body"><div class="toast-title">' + (nowPinned ? '已置顶' : '已取消置顶') + '</div><div class="toast-sub" data-no-translate>' + esc(data.record.alias) + '</div></div></div>', 2000);
    } catch (err) {
      showError(err, '置顶失败');
    } finally {
      state.busy = false;
    }
  }

  async function deleteRecord(id) {
    if (state.busy || state.fatal) return;
    const record = getRecord(id);
    if (!record) return;
    state.busy = true;
    const card = els.grid.querySelector('.card[data-id="' + CSS.escape(id) + '"]');
    if (card) card.classList.add('leaving');
    await new Promise(resolve => setTimeout(resolve, 170));
    try {
      await api('DELETE', '/api/records/' + encodeURIComponent(id));
      state.records = state.records.filter(r => r.id !== id);
      if (state.selectedId === id) state.selectedId = null;
      render();
      const el = document.createElement('div');
      el.className = 'toast';
      el.innerHTML = '<div class="toast-row"><div class="toast-ico gray">' + icon('trash', 15, 1.9) + '</div><div class="toast-body"><div class="toast-title">已删除「' + esc(record.alias) + '」</div><div class="toast-sub">记录和已部署的登录凭据已从本机移除</div></div><button type="button" class="undo-btn" data-undo="' + esc(id) + '">撤销</button><button type="button" class="toast-close" data-toast="close" aria-label="关闭通知">' + icon('close', 13, 2.2) + '</button></div>';
      els.toastLayer.appendChild(el);
      setTimeout(() => dismissToast(el), 6500);
    } catch (err) {
      if (state.ready) render();
      showError(err, '删除失败');
    } finally {
      state.busy = false;
    }
  }

  async function restoreRecord(id, toastEl) {
    if (state.busy || state.fatal) return;
    state.busy = true;
    try {
      const data = await api('POST', '/api/records/' + encodeURIComponent(id) + '/restore', {});
      replaceRecord(data.record);
      state.selectedId = data.record.id;
      dismissToast(toastEl);
      render({ focusId: data.record.id });
    } catch (err) {
      if (err.code === 'NOTHING_TO_RESTORE') {
        dismissToast(toastEl);
        try {
          const boot = await api('GET', '/api/bootstrap');
          state.records = Array.isArray(boot.records) ? boot.records : [];
          if (state.ready) render();
        } catch (refreshErr) { /* 原始错误已足够说明问题 */ }
      }
      showError(err, '撤销失败');
    } finally {
      state.busy = false;
    }
  }

  // ── 远端操作：截图与确认重启 ─────────────────────────
  let pendingRebootId = null;
  function restoreOperationFocus(id, action) {
    if (!state.ready) return;
    const btn = els.grid.querySelector('.card[data-id="' + CSS.escape(id || '') + '"] [data-action="' + action + '"]');
    if (btn && !btn.disabled) btn.focus();
  }
  function closeScreenshot(restoreFocus = true) {
    if (!state.ops.shot) return;
    const id = state.ops.shot.id;
    state.ops.shot = null;
    els.screenshotPreview.replaceChildren();
    els.screenshotLayer.classList.remove('open');
    els.screenshotLayer.setAttribute('aria-hidden', 'true');
    render();
    if (restoreFocus) restoreOperationFocus(id, 'screenshot');
  }
  function closeReboot(restoreFocus = true) {
    if (state.ops.rebooting) return;
    const id = pendingRebootId;
    pendingRebootId = null;
    els.rebootLayer.classList.remove('open');
    els.rebootLayer.setAttribute('aria-hidden', 'true');
    if (restoreFocus) restoreOperationFocus(id, 'reboot');
  }
  function openRebootDialog(record) {
    if (!record || state.ops.screenshotId || state.ops.rebooting) return;
    pendingRebootId = record.id;
    els.rebootTarget.textContent = record.alias + ' · ' + record.host;
    els.rebootLayer.classList.add('open');
    els.rebootLayer.setAttribute('aria-hidden', 'false');
    els.rebootCancel.disabled = false;
    els.rebootConfirm.disabled = false;
    els.rebootCancel.focus();
  }
  async function openWorkspace(record) {
    if (!record || state.ops.workspaceId) return;
    const overAdb = isVncRecord(record);
    if (!overAdb && (!record.hasPassword || !record.username)) {
      showError({ message: 'SSH 终端和文件互传需要连接中已保存的用户名和密码。请编辑连接后重试。' }, '无法打开 SSH 工作台');
      return;
    }
    state.ops.workspaceId = record.id;
    render();
    try {
      await api('POST', '/api/records/' + encodeURIComponent(record.id) + '/ssh-workspace', {}, 30000);
    } catch (err) {
      showError(err, overAdb ? '无法打开 RK 终端与文件工作台' : '无法打开 SSH 工作台');
    } finally {
      state.ops.workspaceId = null;
      render();
      restoreOperationFocus(record.id, 'workspace');
    }
  }
  async function captureRecord(record) {
    if (!record || state.ops.screenshotId || state.ops.rebooting) return;
    state.ops.screenshotId = record.id;
    render();
    try {
      const shot = await api('POST', '/api/records/' + encodeURIComponent(record.id) + '/screenshot', {}, 75000);
      if (!shot || !shot.path) throw new Error(tr('后台没有返回截图文件。'));
      state.ops.screenshotId = null;
      state.ops.shot = Object.assign({ id: record.id }, shot);
      const preview = typeof shot.preview === 'string' && /^data:image\/png;base64,[A-Za-z0-9+/=]+$/.test(shot.preview) ? shot.preview : '';
      els.screenshotPreview.innerHTML = preview
        ? '<img src="' + esc(preview) + '" alt="远端桌面截图预览" draggable="false">'
        : '<p>' + esc(tr('预览不可用，请打开图片查看。')) + '</p>';
      const bytes = Number(shot.bytes) || 0;
      const size = bytes >= 1048576 ? (bytes / 1048576).toFixed(1) + ' MB' : Math.max(1, Math.round(bytes / 1024)) + ' KB';
      const filename = String(shot.path).split(/[\\/]/).pop();
      els.screenshotMeta.innerHTML = '<span>' + esc(Number(shot.width) + ' × ' + Number(shot.height) + ' · ' + size + ' · ' + tr('保存于本机截图目录')) + '</span><code data-no-translate>' + esc(filename) + '</code>';
      els.screenshotLayer.classList.add('open');
      els.screenshotLayer.setAttribute('aria-hidden', 'false');
      els.screenshotClose.focus();
      render();
    } catch (err) {
      state.ops.screenshotId = null;
      render();
      showError(err, '截图失败');
    }
  }
  async function confirmReboot() {
    if (!pendingRebootId || state.ops.rebooting) return;
    const record = getRecord(pendingRebootId);
    if (!record) { closeReboot(false); return; }
    const id = record.id;
    state.ops.rebooting = true;
    state.ops.rebootId = id;
    els.rebootCancel.disabled = true;
    els.rebootConfirm.disabled = true;
    render();
    try {
      await api('POST', '/api/records/' + encodeURIComponent(id) + '/reboot', { confirmed: true }, 45000);
      state.ops.rebooting = false;
      state.ops.rebootId = null;
      pendingRebootId = null;
      els.rebootLayer.classList.remove('open');
      els.rebootLayer.setAttribute('aria-hidden', 'true');
      render();
      simpleToast('<div class="toast-row"><div class="toast-ico">' + icon('check', 16, 2.3) + '</div><div class="toast-body"><div class="toast-title">已发送重启请求</div><div class="toast-sub" data-no-translate>' + esc(record.alias) + ' · ' + esc(record.host) + '</div></div></div>', 3200);
    } catch (err) {
      state.ops.rebooting = false;
      state.ops.rebootId = null;
      pendingRebootId = null;
      els.rebootLayer.classList.remove('open');
      els.rebootLayer.setAttribute('aria-hidden', 'true');
      render();
      showError(err, '重启失败');
    }
  }
  async function openScreenshotAsset(folder) {
    const shot = state.ops.shot;
    if (!shot) return;
    const button = folder ? els.screenshotFolder : els.screenshotOpen;
    if (button.disabled) return;
    button.disabled = true;
    try {
      await api('POST', '/api/screenshots/open', { path: shot.path, folder: !!folder }, 15000);
    } catch (err) {
      showError(err, folder ? '无法打开截图目录' : '无法打开截图');
    } finally {
      button.disabled = false;
    }
  }
  function onCardAction(action, id) {
    const record = getRecord(id);
    if (!record) return;
    if (action === 'connect') { connectRecord(record); return; }
    if (action === 'info') { infoRecord(record); return; }
    if (action === 'diagnose') { diagnoseRecord(record); return; }
    if (action === 'wifi') { openWifi(record); return; }
    if (action === 'inspect') { inspectRecord(record); return; }
    if (action === 'screenshot') { captureRecord(record); return; }
    if (action === 'workspace') { openWorkspace(record); return; }
    if (action === 'reboot') { openRebootDialog(record); return; }
    if (action === 'pin') { togglePin(id); return; }
    if (action === 'copy') {
      const text = hostForDisplay(record.host) + ':' + record.port;
      copyText(text);
      toastCopied(text + '  ' + record.username);
      return;
    }
    if (action === 'edit') { openForm({ mode: 'edit', recordId: id }); return; }
    if (action === 'delete') deleteRecord(id);
  }

  // ── USB 引导 Wi-Fi：RK 经 ADB，Orin RDP 经 NVIDIA USB SSH ──
  // 两种通道共用「选网 →（未保存时）输密码 → 获取 IP」的简单流程。
  function wifiErrorText(code, fallback) {
    const messages = {
      WIFI_ADB_ONLY: '通过 USB 配置 Wi‑Fi 仅适用于已保存的 RK ADB 连接。',
      WIFI_ADB_UNAVAILABLE: '无法通过 USB 读取无线网络，请检查数据线连接后重试。',
      WIFI_TIMEOUT: '设备响应超时，请稍后重试。',
      WIFI_UNSUPPORTED: '此设备暂时不支持通过 USB 配置 Wi‑Fi。',
      WIFI_PASSWORD_INVALID: 'Wi‑Fi 密码需为 8–63 位英文字符、数字或常用符号。',
      WIFI_PASSWORD_REQUIRED: '请输入 Wi‑Fi 密码。',
      WIFI_AUTH_FAILED: '无法加入该 Wi‑Fi，请检查密码是否正确后重试。',
      WIFI_PROFILE_EXISTS: '该 Wi‑Fi 已保存。如需更换密码，请先在设备上忘记该网络，再重新扫描。',
      WIFI_UNSUPPORTED_SECURITY: '暂不支持此加密方式，请选择 WPA/WPA2 个人网络。',
      WIFI_INVALID_NETWORK: '没有找到该 Wi‑Fi，请重新扫描后再试。',
      WIFI_INVALID_SSID: 'Wi‑Fi 名称无效，请重新扫描后选择网络。',
      WIFI_SCAN_FAILED: '暂时无法扫描附近的 Wi‑Fi，请稍后重试。',
      WIFI_SAVE_FAILED: '已恢复原网络，但设备无法保存 Wi‑Fi 配置。请稍后重试。',
      WIFI_DHCP_FAILED: '已恢复原网络，但新网络没有分配到 IP 地址。请检查路由器 DHCP 后重试。',
      WIFI_FAILED: '连接未成功，已恢复原网络。请稍后重试。',
      ORIN_WIFI_RDP_ONLY: '通过 NVIDIA USB 配置 Wi‑Fi 仅适用于已保存的 Orin RDP 连接。',
      ORIN_WIFI_LOGIN_UNAVAILABLE: '无法读取已保存的登录凭据，请编辑这台连接并重新保存密码后再试。',
      ORIN_WIFI_LOGIN_FAILED: 'USB SSH 登录失败，请检查已保存的用户名和密码。',
      ORIN_WIFI_SUDO_DENIED: '设备没有接受 sudo 认证，请检查已保存的用户名和密码。',
      ORIN_WIFI_USB_UNAVAILABLE: '未检测到 Orin 的 NVIDIA USB 网卡，请检查数据线和 USB 连接。',
      ORIN_WIFI_TIMEOUT: '设备响应超时，请稍后重试。',
      ORIN_WIFI_UNSUPPORTED: '设备未提供 NetworkManager，或当前没有可用的 Wi‑Fi 网卡。',
      ORIN_WIFI_UNSUPPORTED_SECURITY: '暂不支持此加密方式，请选择 WPA/WPA2 个人网络。',
      ORIN_WIFI_INVALID_NETWORK: '没有找到该 Wi‑Fi，请重新扫描后再试。',
      ORIN_WIFI_INVALID_SSID: 'Wi‑Fi 名称无效，请重新扫描后选择网络。',
      ORIN_WIFI_PASSWORD_INVALID: 'Wi‑Fi 密码需为 8–63 位英文字符、数字或常用符号。',
      ORIN_WIFI_DHCP_FAILED: '已连接到该 Wi‑Fi，但尚未获取到 IP 地址。请检查路由器 DHCP 后重试。',
      ORIN_WIFI_RESTORE_FAILED: '已尝试恢复原网络，但没有成功。请检查设备当前的 Wi‑Fi 连接。',
      ORIN_WIFI_FAILED: '无法加入该 Wi‑Fi，请检查密码、信号和路由器状态后重试。'
    };
    if (messages[code]) return messages[code];
    return '操作未完成，请稍后重试。';
  }
  function wifiConnected(snapshot) { return !!snapshot && snapshot.state === 'COMPLETED' && !!snapshot.ssid; }
  function wifiSignalLabel(dbm) {
    if (dbm >= -52) return tr('信号很强');
    if (dbm >= -62) return tr('信号良好');
    if (dbm >= -72) return tr('信号一般');
    return tr('信号较弱');
  }
  function wifiSummaryHtml(snapshot) {
    const connected = wifiConnected(snapshot);
    if (!connected) return '';
    const hasIp = !!snapshot.ipv4;
    const ssh = hasIp && snapshot.sshReachable;
    const sshText = ssh ? 'SSH 可连接' : (snapshot.sshListening ? 'SSH 未从当前电脑连通' : '未检测到 SSH 服务');
    return '<div class="wifi-summary' + (hasIp && ssh ? '' : ' warn') + '">' +
      '<div class="wifi-summary-icon">' + icon('wifi', 19) + '</div>' +
      '<div class="wifi-summary-main">' +
        '<div class="wifi-eyebrow">' + tr(wifi.connectedNow ? '连接成功，已保存到设备' : '当前已连接') + '</div>' +
        '<div class="wifi-ssid" data-no-translate>' + esc(snapshot.ssid) + '</div>' +
        '<div class="wifi-addr" data-no-translate>' + esc(hasIp ? snapshot.ipv4 : tr('尚未获取 IP 地址')) + '</div>' +
        (hasIp ? '<div class="wifi-ssh' + (ssh ? '' : ' warn') + '">' + icon(ssh ? 'check' : 'info', 12) + '<span>' + tr(sshText) + '</span></div>' : '') +
        '<button type="button" class="wifi-link" data-wifi-action="toggle-list">' + tr(wifi.showList ? '收起网络列表' : '切换网络') + '</button>' +
      '</div></div>';
  }
  function wifiNetworkListHtml() {
    if (!wifi.showList) return '';
    const networks = Array.isArray(wifi.snapshot && wifi.snapshot.networks) ? wifi.snapshot.networks.filter(item => item && item.supported) : [];
    let html = '<div class="wifi-section-head"><b>' + tr('可用网络') + '</b><small>' + tr('仅显示 WPA/WPA2 个人网络') + '</small></div>';
    if (!networks.length) return html + '<div class="wifi-empty">' + tr('没有发现可用的 Wi‑Fi，请移近路由器后重新扫描。') + '</div>';
    html += '<ul class="wifi-list">';
    networks.forEach(item => {
      const name = String(item.ssid || '');
      const meta = [item.security || 'WPA/WPA2', wifiSignalLabel(Number(item.dbm) || -100), item.saved ? tr('已保存') : ''].filter(Boolean).join(' · ');
      const iconHtml = icon('wifi', 16);
      let trailing;
      if (item.connected) trailing = '<span class="wifi-current">' + tr('已连接') + '</span>';
      else trailing = '<button type="button" class="btn subtle wifi-pick" data-wifi-action="' + (item.saved ? 'connect-saved' : 'pick') + '" data-ssid="' + esc(name) + '"' + (wifi.connecting ? ' disabled' : '') + '>' + tr(item.saved ? '连接' : '输入密码') + '</button>';
      html += '<li class="wifi-row' + (item.connected ? ' current' : '') + '"><span class="wifi-row-icon">' + iconHtml + '</span>' +
        '<div class="wifi-row-main"><div class="wifi-net-name" data-no-translate>' + esc(name) + '</div><div class="wifi-net-meta">' + esc(meta) + '</div></div>' + trailing + '</li>';
    });
    return html + '</ul>';
  }
  function wifiPasswordHtml(item) {
    return '<div class="wifi-selected"><span class="wifi-row-icon">' + icon('wifi', 16) + '</span><div class="wifi-row-main"><div class="wifi-net-name" data-no-translate>' + esc(item.ssid) + '</div><div class="wifi-net-meta">' + esc((item.security || 'WPA/WPA2') + ' · ' + wifiSignalLabel(Number(item.dbm) || -100)) + '</div></div></div>' +
      '<form id="wifi-form" novalidate>' +
        '<label class="config-label" for="wifi-password">' + tr('Wi‑Fi 密码') + '</label>' +
        '<input class="config-input" id="wifi-password" type="password" maxlength="63" spellcheck="false" autocomplete="off" autocapitalize="off" placeholder="' + esc(tr('输入 8–63 位 Wi‑Fi 密码')) + '" aria-describedby="wifi-password-hint">' +
        '<p class="wifi-hint" id="wifi-password-hint">' + tr(wifi.kind === 'orin' ? '密码只发送到这台 Orin 设备，不保存到本机。' : '密码只发送到这台 RK 设备，不保存到本机。') + '</p>' +
        '<p class="wifi-error" id="wifi-error" role="alert"' + (wifi.error ? '' : ' hidden') + '>' + esc(wifi.error ? tr(wifi.error) : '') + '</p>' +
        '<div class="wifi-actions"><button type="button" class="btn subtle" data-wifi-action="back">' + tr('返回') + '</button><button type="submit" class="btn primary" id="wifi-submit">' + tr('连接') + '</button></div>' +
      '</form>';
  }
  function renderWifi() {
    if (!wifi.open) return;
    wifiUi.title.textContent = tr('Wi‑Fi 设置');
    wifiUi.sub.innerHTML = '<span data-no-translate>' + esc(wifi.record ? wifi.record.alias : '') + '</span> · ' + (wifi.kind === 'orin' ? 'USB SSH' : 'USB ADB');
    let html = '';
    if (wifi.phase === 'loading') {
      html = '<div class="wifi-state"><span class="spin"></span><b>' + tr('正在查看无线网络…') + '</b><p>' + tr('通过 USB 读取设备状态，不会中断当前连接。') + '</p></div>';
    } else if (wifi.phase === 'error') {
      html = '<div class="wifi-state"><b>' + tr('无法读取 Wi‑Fi') + '</b><p>' + esc(tr(wifi.error || '操作未完成，请稍后重试。')) + '</p><button type="button" class="btn primary" data-wifi-action="retry">' + tr('重试') + '</button></div>';
    } else if (wifi.phase === 'connecting') {
      html = '<div class="wifi-state"><span class="spin"></span><b>' + tr('正在连接 Wi‑Fi…') + '</b><p><span data-no-translate>' + esc(wifi.selected) + '</span><br>' + tr('正在验证密码并获取 IP，通常需要几秒。请不要断开 USB。') + '</p><div class="wifi-busy-note">' + tr('连接失败会自动恢复原网络。') + '</div></div>';
    } else if (wifi.phase === 'password') {
      const item = wifi.snapshot && wifi.snapshot.networks ? wifi.snapshot.networks.find(net => net.ssid === wifi.selected) : null;
      html = item ? wifiPasswordHtml(item) : '<div class="wifi-state"><b>' + tr('无法读取 Wi‑Fi') + '</b><p>' + tr('没有找到该 Wi‑Fi，请重新扫描后再试。') + '</p><button type="button" class="btn primary" data-wifi-action="retry">' + tr('重试') + '</button></div>';
    } else {
      const connected = wifiConnected(wifi.snapshot);
      if (!wifi.showList && connected) wifi.showList = false;
      html = wifiSummaryHtml(wifi.snapshot) + wifiNetworkListHtml();
      if (wifi.error) html += '<p class="wifi-error" role="alert">' + esc(tr(wifi.error)) + '</p>';
    }
    wifiUi.body.innerHTML = html;
    wifiUi.body.setAttribute('aria-busy', wifi.phase === 'loading' || wifi.connecting ? 'true' : 'false');
    wifiUi.close.disabled = wifi.connecting;
    wifiUi.closeX.disabled = wifi.connecting;
    wifiUi.refresh.hidden = !(wifi.phase === 'list' && wifi.snapshot);
    wifiUi.refresh.disabled = wifi.connecting || wifi.phase === 'loading';
    wifiUi.refresh.textContent = tr('重新扫描');
    if (wifi.phase === 'password') {
      const input = $('wifi-password');
      if (input) input.focus();
    }
  }
  function closeWifi(restoreFocus = true) {
    if (!wifi.open || wifi.connecting) return;
    const record = wifi.record;
    wifi.open = false;
    wifi.generation++;
    wifi.connectedNow = false;
    wifi.error = '';
    wifiUi.layer.classList.remove('open');
    wifiUi.layer.setAttribute('aria-hidden', 'true');
    wifiUi.body.innerHTML = '';
    document.body.style.overflow = els.overlay.classList.contains('open') || els.failureLayer.classList.contains('open') ? 'hidden' : '';
    if (restoreFocus && state.ready && record) {
      const btn = els.grid.querySelector('.card[data-id="' + CSS.escape(record.id) + '"] [data-action="wifi"]');
      if (btn) btn.focus();
    }
  }
  async function loadWifi(keepList = false) {
    if (!wifi.open || !wifi.record) return;
    const generation = ++wifi.generation;
    wifi.phase = 'loading';
    wifi.error = '';
    wifi.connectedNow = false;
    wifi.showList = keepList;
    renderWifi();
    try {
      const endpoint = wifi.kind === 'orin' ? 'orin-wifi-probe' : 'wifi-probe';
      const snapshot = await api('POST', '/api/records/' + encodeURIComponent(wifi.record.id) + '/' + endpoint, undefined, 25000);
      if (!wifi.open || generation !== wifi.generation) return;
      wifi.snapshot = snapshot;
      wifi.phase = 'list';
      wifi.showList = keepList || !wifiConnected(snapshot);
      renderWifi();
    } catch (err) {
      if (!wifi.open || generation !== wifi.generation) return;
      wifi.error = wifiErrorText(err && err.code, err && err.message);
      wifi.phase = 'error';
      renderWifi();
    }
  }
  function openWifi(record) {
    const kind = wifiKind(record);
    if (!kind || wifi.open) return;
    wifi.open = true;
    wifi.record = record;
    wifi.kind = kind;
    wifi.snapshot = null;
    wifi.phase = 'loading';
    wifi.selected = '';
    wifi.error = '';
    wifi.connecting = false;
    wifi.connectedNow = false;
    wifi.showList = false;
    wifi.generation++;
    wifiUi.layer.classList.add('open');
    wifiUi.layer.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    wifiUi.closeX.focus();
    loadWifi(false);
  }
  async function connectWifi(ssid, password) {
    if (wifi.connecting || !wifi.open || !wifi.record) return;
    const generation = ++wifi.generation;
    wifi.selected = ssid;
    wifi.connecting = true;
    wifi.phase = 'connecting';
    wifi.error = '';
    wifi.connectedNow = false;
    renderWifi();
    try {
      const endpoint = wifi.kind === 'orin' ? 'orin-wifi-connect' : 'wifi-connect';
      const snapshot = await api('POST', '/api/records/' + encodeURIComponent(wifi.record.id) + '/' + endpoint, { ssid: ssid, password: password || '' }, 50000);
      if (!wifi.open || generation !== wifi.generation) return;
      wifi.snapshot = snapshot;
      wifi.connecting = false;
      wifi.phase = 'list';
      wifi.connectedNow = true;
      wifi.showList = false;
      renderWifi();
    } catch (err) {
      if (!wifi.open || generation !== wifi.generation) return;
      const code = err && err.code;
      wifi.connecting = false;
      wifi.error = wifiErrorText(code, err && err.message);
      // Orin 的加入失败没有独立认证错误码；既然用户刚输入了密码，就回到密码步骤便于改正。
      const passwordRetry = code === 'WIFI_AUTH_FAILED' || code === 'WIFI_PASSWORD_INVALID' || code === 'WIFI_PASSWORD_REQUIRED' || code === 'ORIN_WIFI_PASSWORD_INVALID' || (wifi.kind === 'orin' && code === 'ORIN_WIFI_FAILED');
      if (passwordRetry) {
        wifi.phase = 'password';
      } else {
        wifi.phase = 'list';
        wifi.showList = true;
      }
      renderWifi();
    }
  }
  function onWifiAction(action, ssid) {
    if (wifi.connecting) return;
    if (action === 'retry') { loadWifi(false); return; }
    if (!wifi.snapshot) return;
    const networks = Array.isArray(wifi.snapshot.networks) ? wifi.snapshot.networks : [];
    if (action === 'toggle-list') {
      wifi.showList = !wifi.showList;
      wifi.error = '';
      if (wifi.showList && !networks.length) { loadWifi(true); return; }
      renderWifi();
      return;
    }
    if (action === 'back') { wifi.phase = 'list'; wifi.showList = true; wifi.error = ''; renderWifi(); return; }
    const item = networks.find(net => net && net.supported && net.ssid === ssid);
    if (!item) { wifi.error = wifiErrorText('WIFI_INVALID_NETWORK'); renderWifi(); return; }
    if (action === 'pick') {
      if (item.saved) return;
      wifi.selected = item.ssid;
      wifi.phase = 'password';
      wifi.error = '';
      renderWifi();
    } else if (action === 'connect-saved' && item.saved) {
      connectWifi(item.ssid, '');
    }
  }

  // ── 只读环境体检与准备计划 ───────────────────────────
  const CAP_LABELS = {
    system: '操作系统与桌面', desktop: 'GNOME 桌面会话', package: '远程桌面软件包',
    'control-tool': 'grdctl 配置工具', tls: 'TLS 证书与密钥',
    'service-enabled': '远程桌面服务启用状态', 'service-active': '远程桌面服务运行状态',
    listener: '远端 3389 监听', display: '桌面显示输出', keyring: '登录密钥环'
  };
  const STATUS_LABELS = { ok: '正常', missing: '待准备', unknown: '未知', blocked: '已阻止' };
  const ACTION_LABELS = {
    install: ['安装远程桌面组件', '仅在软件包缺失时安装。', '软件包'],
    keyring: ['准备登录密钥环恢复', '仅适用于已确认的 Orin NX / Nano / GNOME 42 无屏基线。', '登录凭据'],
    display: ['配置虚拟显示', '仅适用于已确认的无屏基线，并可能重启图形会话。', '图形会话'],
    configure: ['配置远程桌面与 TLS', '确保证书、非“仅查看”模式和远程桌面启用。', '用户设置'],
    credentials: ['设置本次登录凭据', '密码只通过隐藏的 SSH 终端输入，不直接出现在本报告中。', '登录凭据'],
    start: ['启动远程桌面服务', '启用并重新加载用户级服务，使配置生效。', '用户服务']
  };

  function closeReport(restoreFocus = true) {
    if (!report.open) return;
    report.open = false;
    report.loading = false;
    report.exporting = false;
    report.generation++;
    report.layer.classList.remove('open');
    report.layer.setAttribute('aria-hidden', 'true');
    document.body.style.overflow = els.overlay.classList.contains('open') || els.failureLayer.classList.contains('open') ? 'hidden' : '';
    if (restoreFocus && state.ready && report.mode === 'overview') {
      if (els.overviewBtn) els.overviewBtn.focus();
      return;
    }
    if (restoreFocus && state.ready) {
      const action = report.mode === 'info' ? 'info' : report.mode === 'diagnose' ? 'diagnose' : 'inspect';
      const btn = els.grid.querySelector('.card[data-id="' + CSS.escape(report.record ? report.record.id : '') + '"] [data-action="' + action + '"]');
      if (btn) btn.focus();
    }
  }

  function inspectFailure(err) {
    const code = err && err.code;
    if (code === 'MISSING_PASSWORD') return tr('此连接没有已保存的密码。请编辑连接、保存密码后再体检。');
    if (code === 'MISSING_USERNAME') return tr('请先在此连接中填写用于 SSH 登录的用户名。');
    if (code === 'UNSUPPORTED_RDP_PORT') return tr('体检仅支持默认 RDP 端口 3389。');
    if (code === 'INSPECT_UNSUPPORTED') return tr('当前环境不支持只读体检。');
    if (code === 'SSH_UNAVAILABLE') return tr('当前客户端缺少 SSH 组件，无法体检。');
    return (err && err.message) ? err.message : tr('无法取得体检结果，请确认设备在线后重试。');
  }

  async function inspectRecord(record) {
    if (!record || state.inspectingId) return;
    const generation = ++report.generation;
    report.open = true;
    report.loading = true;
    report.record = record;
    report.mode = 'inspect';
    state.inspectingId = record.id;
    report.layer.classList.add('open');
    report.layer.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    report.title.textContent = '远程桌面体检';
    report.retryLabel.textContent = '重新体检';
    report.sub.textContent = record.alias + ' · ' + record.host + ':' + record.port;
    report.sub.setAttribute('data-no-translate', '');
    report.body.innerHTML = '<div class="report-state"><div class="discover-spinner"></div><b>' + esc(tr('正在读取设备状态')) + '</b><p>' + esc(tr('通过 SSH 只读检查系统、远程桌面组件、TLS、用户服务与 3389 可达性；不安装、不重启、不改设置。')) + '</p></div>';
    report.retry.disabled = true;
    render();
    report.close.focus();
    try {
      const data = await api('POST', '/api/records/' + encodeURIComponent(record.id) + '/inspect', undefined, 90000);
      if (!data || !data.report) throw new Error(tr('后台没有返回体检结果。'));
      if (report.open && generation === report.generation) renderReport(data.report);
    } catch (err) {
      if (report.open && generation === report.generation) {
        report.body.innerHTML = '<div class="report-state error"><div class="discover-state-icon warn">' + icon('activity', 22, 1.8) + '</div><b>' + esc(tr('体检未完成')) + '</b><p>' + esc(inspectFailure(err)) + '</p></div>';
      }
    } finally {
      // 关闭后可打开另一种只读报告；旧请求只清理自己的卡片锁，不借用新报告的 UI 状态。
      if (generation === report.generation) {
        report.loading = false;
        report.retry.disabled = false;
      }
      if (state.inspectingId === record.id) state.inspectingId = null;
      if (state.ready) render();
    }
  }

  // ── 连接诊断：只读检查 + 本机连接历史 ─────────────────
  const DIAG_CHECK_LABELS = { credentials: '已保存登录凭据', 'auto-prepare': '自动准备远程桌面', 'rdp-tcp': '远程桌面端口可达', 'ssh-tcp': 'SSH 端口可达', 'adb-device': 'USB ADB 设备状态' };
  const DIAG_STATUS_LABELS = { ok: '通过', warn: '需关注', warning: '需关注', error: '异常', info: '提示' };
  const DIAG_OUTCOME_LABELS = { success: '成功', failure: '失败' };
  const DIAG_MODE_LABELS = { direct: '直接连接', prepare: '自动准备', adb: 'ADB' };

  function diagnosticTime(ms) {
    const date = new Date(Number(ms));
    if (!Number.isFinite(date.getTime()) || date.getTime() <= 0) return '—';
    return date.toLocaleString(I18n.language === 'en' ? 'en-GB' : 'zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });
  }

  function renderDiagnosis(r) {
    const checks = Array.isArray(r.checks) ? r.checks : [];
    const history = Array.isArray(r.history) ? r.history : [];
    const summary = r.summary === 'ok' ? 'ok' : r.summary === 'error' ? 'error' : 'warn';
    const summaryText = summary === 'ok' ? '基础检查通过' : summary === 'error' ? '发现异常项目' : '有需要关注的项目';
    const summaryNote = summary === 'ok'
      ? (r.kind === 'adb-vnc' ? '当前状态检查通过。ADB 已就绪不代表 VNC 服务一定可用。' : '当前基础检查通过。端口可达不等同于远程登录成功。')
      : '以下结果来自本机当前探测。修改网络或设备环境后，可重新检查。';
    const rows = checks.map(c => {
      const status = ['ok', 'warn', 'error', 'info'].includes(c.status) ? c.status : 'warn';
      return '<li class="cap-row diag-row ' + status + '"><span class="cap-dot"></span><span class="cap-name">' + esc(tr(DIAG_CHECK_LABELS[c.id] || '未知检查项')) + '</span><span class="cap-status">' + esc(tr(DIAG_STATUS_LABELS[c.status] || '未知')) + '</span></li>';
    }).join('');
    const historyRows = history.map(item => {
      const success = item.outcome === 'success';
      const duration = Math.max(0, Number(item.durationMs) || 0);
      const details = (item.code ? '<code data-no-translate>' + esc(item.code) + '</code>' : '') + (item.stage ? '<small data-no-translate>' + esc(item.stage) + '</small>' : '');
      return '<li class="diag-history-item"><span class="diag-outcome ' + (success ? 'success' : 'failure') + '">' + esc(tr(success ? '成功' : '失败')) + '</span><div><b>' + esc(tr(DIAG_MODE_LABELS[item.mode] || '连接')) + ' · ' + esc(diagnosticTime(item.at)) + '</b><p>' + (details || '<span>' + esc(tr('未提供错误信息')) + '</span>') + '<em>' + esc(duration + ' ms') + '</em></p></div></li>';
    }).join('');
    report.body.innerHTML =
      '<div class="report-summary ' + summary + '">' + icon(summary === 'ok' ? 'check' : 'activity', 18, 2.2) + '<p><strong>' + esc(tr(summaryText)) + '</strong><br>' + esc(tr(summaryNote)) + '</p></div>' +
      '<section><h4>' + esc(tr('基础检查')) + '</h4><ul class="cap-list">' + rows + '</ul></section>' +
      '<section><h4>' + esc(tr('最近连接（最多 10 条）')) + '</h4>' + (history.length ? '<ul class="diag-history-list">' + historyRows + '</ul>' : '<p class="diag-empty">' + esc(tr('暂无连接记录。连接失败或自动准备结束后，结果会显示在这里。')) + '</p>') + '</section>' +
      '<div class="report-notes">' + esc(tr('诊断只读取状态与本机历史，不会重启、安装或修改远端设置。导出的报告会脱敏，不包含密码、私钥、令牌、完整地址或用户名。')) + '</div>';
  }

  async function diagnoseRecord(record) {
    if (!record || state.diagnosingId) return;
    const generation = ++report.generation;
    report.open = true;
    report.loading = true;
    report.exporting = false;
    report.record = record;
    report.mode = 'diagnose';
    state.diagnosingId = record.id;
    report.layer.classList.add('open');
    report.layer.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    report.title.textContent = tr('连接诊断');
    report.retryLabel.textContent = tr('重新检查');
    report.sub.textContent = record.alias + ' · ' + hostForDisplay(record.host) + ':' + record.port;
    report.sub.setAttribute('data-no-translate', '');
    report.body.innerHTML = '<div class="report-state"><div class="discover-spinner"></div><b>' + esc(tr('正在检查连接状态')) + '</b><p>' + esc(tr('读取已保存的配置、端口可达性与本机连接历史；不安装、不重启、不改设置。')) + '</p></div>';
    report.retry.disabled = true;
    report.exportBtn.hidden = true;
    report.exportBtn.disabled = true;
    render();
    report.close.focus();
    try {
      const data = await api('POST', '/api/records/' + encodeURIComponent(record.id) + '/diagnose', undefined, 15000);
      if (!data || !data.report) throw new Error(tr('后台没有返回诊断结果。'));
      if (report.open && generation === report.generation) {
        renderDiagnosis(data.report);
        report.exportBtn.hidden = false;
        report.exportBtn.disabled = false;
      }
    } catch (err) {
      if (report.open && generation === report.generation) {
        report.body.innerHTML = '<div class="report-state error"><div class="discover-state-icon warn">' + icon('report', 22, 1.8) + '</div><b>' + esc(tr('诊断未完成')) + '</b><p>' + esc((err && err.message) || tr('无法读取诊断结果，请确认设备在线后重试。')) + '</p></div>';
      }
    } finally {
      if (generation === report.generation) {
        report.loading = false;
        report.retry.disabled = false;
      }
      if (state.diagnosingId === record.id) state.diagnosingId = null;
      if (state.ready) render();
    }
  }

  // ── 多设备只读总览：复用逐条诊断接口，限制并发，不新增连接状态或历史 ─────────────────
  const OVERVIEW_CONCURRENCY = 4;

  function overviewCounts(items) {
    const counts = { ok: 0, warn: 0, error: 0, failed: 0 };
    for (const item of items) if (Object.prototype.hasOwnProperty.call(counts, item.status)) counts[item.status]++;
    return counts;
  }

  function renderOverview() {
    const overview = report.overview;
    if (!overview) return;
    const items = overview.items;
    const total = items.length;
    const finished = items.filter(item => item.status !== 'pending' && item.status !== 'running').length;
    report.sub.textContent = total
      ? tr('共') + ' ' + total + ' ' + tr('台设备 · 已完成') + ' ' + finished + ' / ' + total + ' ' + tr('· 只读探测，不登录、不改设置')
      : tr('共 0 台设备 · 只读探测，不登录、不改设置');
    if (!total) {
      report.body.innerHTML = '<div class="report-state"><div class="discover-state-icon">' + icon('activity', 22, 1.8) + '</div><b>' + esc(tr('还没有可检查的设备')) + '</b><p>' + esc(tr('先添加连接，再回来查看只读总览。')) + '</p></div>';
      return;
    }
    const counts = overviewCounts(items);
    const countChips = ['ok', 'warn', 'error', 'failed'].filter(key => counts[key]).map(key =>
      '<span class="overview-count ' + key + '">' + esc(tr(key === 'ok' ? '通过' : key === 'warn' ? '需关注' : key === 'error' ? '异常' : '未完成')) + ' ' + counts[key] + '</span>').join('');
    const rows = items.map(item => {
      const record = item.record;
      const reportData = item.report;
      const pending = item.status === 'pending' || item.status === 'running';
      const statusKey = pending ? 'pending' : item.status;
      const statusText = pending ? '正在检查' : item.status === 'ok' ? '通过' : item.status === 'warn' ? '需关注' : item.status === 'error' ? '异常' : '未完成';
      const checks = reportData && Array.isArray(reportData.checks) ? reportData.checks : [];
      const checkHtml = checks.map(check => {
        const status = ['ok', 'warn', 'warning', 'error', 'info'].includes(check.status) ? check.status : 'warn';
        return '<span class="overview-check ' + status + '" title="' + esc(tr(DIAG_STATUS_LABELS[check.status] || '未知')) + '"><i></i>' + esc(tr(DIAG_CHECK_LABELS[check.id] || '未知检查项')) + '</span>';
      }).join('');
      return '<li class="overview-item ' + statusKey + '" data-overview-id="' + esc(record.id) + '">' +
        '<div class="overview-copy"><div class="overview-heading"><b class="overview-alias" data-no-translate>' + esc(record.alias) + '</b><span class="overview-kind" data-no-translate>' + (record.kind === 'adb-vnc' ? 'RK · ADB VNC' : 'RDP') + '</span></div>' +
        '<div class="overview-target" data-no-translate>' + esc(hostForDisplay(record.host)) + ':' + esc(String(record.port)) + '</div>' +
        '<div class="overview-result"><span class="overview-status ' + statusKey + '">' + esc(pending && item.status === 'running' ? tr('正在检查') : tr(statusText)) + '</span>' + checkHtml + '</div>' +
        (item.error ? '<p class="overview-error" data-no-translate>' + esc(item.error) + '</p>' : '') +
        '</div>' +
        (pending ? '' : '<button type="button" class="overview-detail" data-overview-detail="' + esc(record.id) + '"' + (reportData ? '' : ' disabled') + '>' + esc(tr('查看明细')) + '</button>') +
        '</li>';
    }).join('');
    const previousScroll = report.body.scrollTop;
    report.body.innerHTML = (finished > 0 ? '<div class="overview-summary">' + countChips + '</div>' : '') +
      '<ul class="overview-list">' + rows + '</ul>' +
      '<div class="report-notes">' + esc(tr('只读探测：不登录、不安装、不修改设备或配置，也不新增连接历史。点击“查看明细”只展开本次结果。')) + '</div>';
    report.body.scrollTop = previousScroll;
  }

  async function openOverview() {
    if (report.loading && report.open) return;
    const records = state.records.slice();
    const generation = ++report.generation;
    const overview = { items: records.map(record => ({ record, status: 'pending', report: null, error: null })) };
    report.open = true;
    report.loading = records.length > 0;
    report.exporting = false;
    report.record = null;
    report.mode = 'overview';
    report.overview = overview;
    report.layer.classList.add('open');
    report.layer.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    report.title.textContent = tr('设备只读总览');
    report.sub.removeAttribute('data-no-translate');
    report.retryLabel.textContent = tr('重新探测');
    report.retry.disabled = records.length > 0;
    report.exportBtn.hidden = true;
    report.exportBtn.disabled = true;
    renderOverview();
    report.close.focus();
    if (!records.length) return;
    let cursor = 0;
    const worker = async () => {
      while (report.open && generation === report.generation && report.mode === 'overview') {
        const index = cursor++;
        if (index >= overview.items.length) return;
        const item = overview.items[index];
        item.status = 'running';
        renderOverview();
        try {
          const data = await api('POST', '/api/records/' + encodeURIComponent(item.record.id) + '/diagnose', undefined, 15000);
          if (!data || !data.report) throw new Error(tr('后台没有返回诊断结果。'));
          item.report = data.report;
          item.status = data.report.summary === 'ok' ? 'ok' : data.report.summary === 'error' ? 'error' : 'warn';
        } catch (err) {
          item.error = (err && err.message) || tr('无法读取诊断结果，请确认设备在线后重试。');
          item.status = 'failed';
        }
        if (report.open && generation === report.generation && report.mode === 'overview') renderOverview();
      }
    };
    try {
      await Promise.all(Array.from({ length: Math.min(OVERVIEW_CONCURRENCY, records.length) }, () => worker()));
    } finally {
      if (generation === report.generation && report.mode === 'overview') {
        report.loading = false;
        report.retry.disabled = false;
        renderOverview();
      }
    }
  }

  function showOverviewDetail(recordId) {
    if (!report.open || report.mode !== 'overview' || !report.overview) return;
    const item = report.overview.items.find(entry => entry.record.id === recordId);
    if (!item || !item.report) return;
    report.generation++;
    report.loading = false;
    report.record = item.record;
    report.mode = 'diagnose';
    report.title.textContent = tr('连接诊断');
    report.retryLabel.textContent = tr('重新检查');
    report.sub.textContent = item.record.alias + ' · ' + hostForDisplay(item.record.host) + ':' + item.record.port;
    report.sub.setAttribute('data-no-translate', '');
    report.retry.disabled = false;
    report.exportBtn.hidden = false;
    report.exportBtn.disabled = false;
    renderDiagnosis(item.report);
  }

  async function exportDiagnosis() {
    if (!report.open || report.mode !== 'diagnose' || report.loading || report.exporting || !report.record) return;
    const generation = report.generation;
    report.exporting = true;
    report.exportBtn.disabled = true;
    try {
      const data = await api('POST', '/api/records/' + encodeURIComponent(report.record.id) + '/diagnostic-export', undefined, 20000);
      if (!data || !data.path || typeof data.text !== 'string') throw new Error(tr('后台没有返回诊断报告。'));
      if (report.open && report.mode === 'diagnose' && generation === report.generation) {
        await copyText(data.text);
        simpleToast('<div class="toast-row"><div class="toast-ico">' + icon('check', 16, 2.3) + '</div><div class="toast-body"><div class="toast-title">' + esc(tr('已导出并复制脱敏报告')) + '</div><div class="toast-sub" data-no-translate>' + esc(data.path) + '</div></div></div>', 3800);
      }
    } catch (err) {
      showError(err, '导出诊断报告失败');
    } finally {
      report.exporting = false;
      if (report.open && report.mode === 'diagnose') report.exportBtn.disabled = false;
    }
  }

  // ── 设备信息：独立于体检的只读查询 ─────────────────────
  const INFO_SECTION_LABELS = { identity: '设备标识', system: '系统', hardware: '硬件资源', network: '网络', connection: '读取连接' };
  const INFO_ITEM_LABELS = {
    model: '设备型号', board: '硬件平台', os: '操作系统', kernel: '内核版本', arch: '系统架构', l4t: 'Jetson Linux',
    hostname: '主机名', uptime: '已运行', cpu: '处理器', memory: '内存', storage: '根分区', ip: '设备 IP',
    transport: '读取通道', endpoint: '连接目标'
  };
  const INFO_WARNING_LABELS = {
    SSH_CREDENTIALS_MISSING: '没有可用的已保存密码，以下信息通过同一地址的 ADB 只读获取。',
    SSH_READ_FAILED: 'SSH 只读查询未完成，以下信息通过同一地址的 ADB 只读获取。',
    SSH_TIMEOUT: 'SSH 只读查询超时，以下信息通过同一地址的 ADB 只读获取。',
    DEVICE_INFO_SSH_FAILED: 'SSH 只读查询未完成，以下信息通过同一地址的 ADB 只读获取。'
  };

  function infoFailure(err) {
    return (err && err.message) ? tr(String(err.message)) : tr('无法读取设备信息，请确认设备在线后重试。');
  }

  function infoTime(value) {
    const date = new Date(value);
    if (!value || Number.isNaN(date.getTime())) return '';
    try {
      return date.toLocaleString(I18n.language === 'en' ? 'en-US' : 'zh-CN', {
        year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false
      });
    } catch (e) { return String(value); }
  }

  function renderDeviceInfo(info) {
    const sections = Array.isArray(info && info.sections) ? info.sections : [];
    const warnings = Array.isArray(info && info.warnings) ? info.warnings : [];
    const blocks = sections.map(section => {
      const title = INFO_SECTION_LABELS[section && section.id];
      if (!title || !Array.isArray(section.items)) return '';
      const rows = section.items.map(item => {
        const label = INFO_ITEM_LABELS[item && item.id];
        const value = item && typeof item.value === 'string' ? item.value.trim() : '';
        if (!label || !value) return '';
        return '<div class="info-row"><dt>' + esc(tr(label)) + '</dt><dd data-no-translate>' + esc(value) + '</dd></div>';
      }).join('');
      return rows ? '<section class="info-section"><h4>' + esc(tr(title)) + '</h4><dl class="info-list">' + rows + '</dl></section>' : '';
    }).join('');
    if (!blocks) throw new Error(tr('设备没有返回可展示的信息，请稍后重试。'));
    const warningHtml = warnings.length ? '<div class="report-notes warnings" role="status"><strong>' + esc(tr('读取说明')) + '</strong>' +
      warnings.map(code => '<p>' + esc(tr(INFO_WARNING_LABELS[code] || '部分信息未能通过首选通道读取，已使用只读替代方式。')) + '</p>').join('') + '</div>' : '';
    const time = infoTime(info && info.collectedAt);
    report.body.innerHTML = warningHtml + '<div class="info-sections">' + blocks + '</div>' +
      '<div class="info-meta"><span>' + icon('info', 13) + esc(tr('只读查询，不修改设备设置')) + '</span>' +
      (time ? '<time data-no-translate datetime="' + esc(info.collectedAt) + '">' + esc(time) + '</time>' : '') + '</div>';
  }

  async function infoRecord(record) {
    if (!record || state.infoId) return;
    const generation = ++report.generation;
    report.open = true;
    report.loading = true;
    report.record = record;
    report.mode = 'info';
    state.infoId = record.id;
    report.layer.classList.add('open');
    report.layer.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    report.title.textContent = '设备信息';
    report.retryLabel.textContent = '刷新信息';
    report.sub.textContent = record.alias + ' · ' + record.host + (isVncRecord(record) ? '' : ':' + record.port);
    report.sub.setAttribute('data-no-translate', '');
    report.body.innerHTML = '<div class="report-state"><div class="discover-spinner"></div><b>' + esc(tr('正在读取设备信息')) + '</b><p>' + esc(tr('只读查询设备型号、系统、处理器、内存、存储与网络信息；不安装软件、不重启、不改设置。')) + '</p></div>';
    report.retry.disabled = true;
    render();
    report.close.focus();
    try {
      const data = await api('POST', '/api/records/' + encodeURIComponent(record.id) + '/device-info', undefined, 75000);
      if (!data || !data.info) throw new Error(tr('后台没有返回设备信息。'));
      if (report.open && generation === report.generation) renderDeviceInfo(data.info);
    } catch (err) {
      if (report.open && generation === report.generation) {
        report.body.innerHTML = '<div class="report-state error"><div class="discover-state-icon warn">' + icon('info', 22, 1.8) + '</div><b>' + esc(tr('信息读取未完成')) + '</b><p>' + esc(infoFailure(err)) + '</p></div>';
      }
    } finally {
      if (generation === report.generation) {
        report.loading = false;
        report.retry.disabled = false;
      }
      if (state.infoId === record.id) state.infoId = null;
      if (state.ready) render();
    }
  }

  function renderReport(r) {
    const caps = Array.isArray(r.capabilities) ? r.capabilities : [];
    const actions = Array.isArray(r.actions) ? r.actions : [];
    const warnings = Array.isArray(r.warnings) ? r.warnings.filter(Boolean) : [];
    const unknown = caps.some(c => c.status === 'unknown');
    const tone = r.ready ? 'ok' : 'warn';
    const fallback = !r.supported ? '当前设备不在已知支持基线内。本次只读取状态，未修改设备。'
      : r.ready ? '远端服务能力与 3389 端口可达性均通过；这只是登录前检查，RDP 认证、证书与桌面会话仍由客户端验证。'
      : r.remoteReady && r.portReachable === false ? '远端服务已就绪，但本机无法连接 3389。请检查设备网络、防火墙或端口转发；不要反复重新配置设备。'
      : '尚未就绪。以下为只读体检结果与按需准备计划；本次体检没有执行这些动作。';
    const summary = tr(r.summary || fallback);
    const capRows = caps.map(c => '<li class="cap-row ' + esc(c.status || 'unknown') + '"><span class="cap-dot"></span><span class="cap-name">' + esc(tr(CAP_LABELS[c.id] || c.id)) + '</span>' + (c.value ? '<code data-no-translate>' + esc(c.value) + '</code>' : '') + '<span class="cap-status">' + esc(tr(STATUS_LABELS[c.status] || c.status || '未知')) + '</span></li>').join('');
    const actionRows = actions.map(a => {
      const labels = ACTION_LABELS[a.id] || [a.id, '', ''];
      return '<li class="plan-row' + (a.selected ? ' selected' : '') + '"><span class="plan-mark">' + (a.selected ? icon('check', 13, 2.4) : '—') + '</span><div><div class="plan-title"><b>' + esc(tr(labels[0])) + '</b><span class="plan-badge">' + (a.selected ? esc(tr('将执行')) : esc(tr('本次跳过'))) + '</span></div><p>' + esc(tr(labels[1])) + '</p><small>' + esc(tr(labels[2])) + (a.requiresSudo ? ' · ' + esc(tr('可能需要设备 sudo')) : '') + '</small></div></li>';
    }).join('');
    const notices = [];
    if (unknown) notices.push(tr('存在未知项，自动准备不会越过这些条件；请先确认设备基线与桌面、密钥环状态。'));
    if (r.supported && r.remoteReady && r.portReachable === false) notices.push(tr('网络可达性是本机到设备 TCP 3389 的探测，不等同于 RDP 协议握手。'));
    if (r.supported && actions.some(a => a.selected)) notices.push(tr('确认计划后，可为该连接开启“自动准备远程桌面”，再点击连接执行。'));
    report.body.innerHTML =
      '<div class="report-summary ' + tone + '">' + icon(tone === 'ok' ? 'check' : 'activity', 18, 2.2) + '<p>' + esc(summary) + '</p></div>' +
      (warnings.length ? '<div class="report-notes warnings" role="status"><strong>' + esc(tr('需要注意')) + '</strong>' + warnings.map(w => '<p>' + esc(tr(w)) + '</p>').join('') + '</div>' : '') +
      '<section><h4>' + esc(tr('能力')) + '</h4><ul class="cap-list">' + capRows + '</ul></section>' +
      '<section><h4>' + esc(tr('准备计划')) + '</h4><ul class="plan-list">' + actionRows + '</ul></section>' +
      (notices.length ? '<div class="report-notes">' + notices.map(n => '<p>' + esc(n) + '</p>').join('') + '</div>' : '');
  }

  // ── 新建 / 编辑弹窗 ──────────────────────────────────
  function addressFor(record, withUsername) {
    const host = hostForDisplay(record.host);
    const user = withUsername !== false && record.username ? record.username + '@' : '';
    return user + host + ':' + record.port;
  }
  function syncRdpDisplay() {
    const vnc = !state.form || state.form.kind === 'adb-vnc';
    const multi = !vnc && els.fRdpScreen.value === 'fullscreen';
    els.rdpDisplayBox.hidden = vnc;
    els.fRdpMultiMonitor.disabled = !multi;
    if (!multi) els.fRdpMultiMonitor.checked = false;
    els.rdpMultiLabel.classList.toggle('disabled', !multi);
  }
  function setFormKind(kind, locked) {
    const vnc = kind === 'adb-vnc';
    if (state.form) state.form.kind = vnc ? 'adb-vnc' : 'rdp';
    els.kindRdp.classList.toggle('active', !vnc);
    els.kindAdb.classList.toggle('active', vnc);
    els.kindRdp.setAttribute('aria-pressed', String(!vnc));
    els.kindAdb.setAttribute('aria-pressed', String(vnc));
    els.kindRdp.disabled = !!locked;
    els.kindAdb.disabled = !!locked;
    els.credRow.hidden = vnc;
    syncRdpDisplay();
    els.sshKeyBox.hidden = vnc;
    els.sshKeyHeading.textContent = nativePlatform.linux ? 'SSH 密钥与转发' : 'SSH 密钥登录';
    els.sshJumpBox.hidden = vnc || !nativePlatform.linux;
    els.sshForwardBox.hidden = vnc || !nativePlatform.linux;
    els.autoPrepareBox.hidden = vnc;
    els.privacyBox.hidden = vnc;
    if (vnc) { els.clearPwRow.classList.remove('show'); els.clearSshKeyRow.classList.remove('show'); }
    els.fAddressLabel.textContent = vnc ? 'ADB 序列号' : '设备地址';
    els.fAddress.placeholder = vnc ? '例如 0123456789ABCDEF' : '用户名@192.0.2.47 或 用户名:密码@192.0.2.47';
    els.fPortLabel.textContent = vnc ? 'VNC 端口' : '端口';
    els.fPort.placeholder = vnc ? '5900' : '3389';
    els.fAlias.placeholder = vnc ? '例如 RK 调试板' : '留空则用地址';
    els.kindHint.textContent = vnc ? 'USB ADB 直连：填写 RK 板卡的 ADB 序列号。连接时自动通过本机 ADB 转发，并打开内置 VNC 远程桌面，支持鼠标与键盘直接操作；画面分辨率跟随 RK 端 Weston 设置，无需在 RK 上安装客户端。' : '';
    els.kindHint.classList.toggle('show', vnc);
    if (state.form && state.form.mode === 'add') {
      els.dlgSub.hidden = false;
      els.dlgSub.textContent = vnc ? '通过 USB ADB 连接 RK 设备，并打开内置 VNC 远程桌面。' : '填写设备地址，其他项可选填。';
    }
  }
  function switchFormKind(kind) {
    if (!state.form || state.form.mode !== 'add' || state.busy || state.form.kind === kind) return;
    setFormKind(kind, false);
    els.formErr.textContent = '';
    els.addressErr.classList.remove('show');
    els.fAddress.classList.remove('invalid');
    els.fPort.classList.remove('invalid');
    els.fAddress.value = '';
    els.fPort.value = '';
    els.fUser.value = '';
    els.fPassword.value = '';
    els.fSshKey.value = '';
    els.fSshKeyPassphrase.value = '';
    els.clearSshKey.checked = false;
    els.fAutoPrepare.checked = false;
    els.fRdpScreen.value = 'default';
    els.fRdpMultiMonitor.checked = false;
    syncRdpDisplay();
    els.fPassword.type = 'password';
    els.peek.textContent = '显示';
    parsePreview();
    els.fAddress.focus();
  }
  function parsePreview(options) {
    const sync = !!options && options.sync === true;
    const raw = els.fAddress.value.trim();
    const isVnc = !!(state.form && state.form.kind === 'adb-vnc');
    els.fAddress.classList.remove('invalid');
    els.addressErr.classList.remove('show');
    if (!raw) {
      els.parseRow.innerHTML = '';
      return null;
    }
    if (isVnc) {
      if (!ADB_SERIAL.test(raw)) {
        els.parseRow.innerHTML = '<span class="hint" style="color:#cf3b22">ADB 序列号包含不支持的字符。</span>';
        return null;
      }
      const portText = els.fPort.value.trim() || '5900';
      els.parseRow.innerHTML = '<span class="chip mono"><b>序列号</b>' + esc(raw) + '</span><span class="chip"><b>VNC 端口</b>' + esc(portText) + '</span>';
      return { host: raw, port: Number(portText) || 5900, username: '', password: '' };
    }
    const parsed = raw ? RH.parseAddress(raw) : null;
    if (!parsed) {
      els.parseRow.innerHTML = '<span class="hint" style="color:#cf3b22">无法识别这个地址。格式：用户@主机。</span>';
      return null;
    }
    if (sync) {
      if (els.fPort.value !== String(parsed.port)) els.fPort.value = String(parsed.port);
      if (parsed.username) els.fUser.value = parsed.username;
    }
    let chips = '<span class="chip"><b>用户</b>' + esc(els.fUser.value || '—') + '</span><span class="chip mono"><b>主机</b>' + esc(parsed.host) + '</span><span class="chip"><b>端口</b>' + parsed.port + '</span>';
    if (parsed.password) chips += '<span class="chip good">' + icon('check', 11, 2.4) + '密码已包含</span>';
    els.parseRow.innerHTML = chips;
    return parsed;
  }

  function setFormBusy(busy) {
    els.primaryBtn.disabled = busy;
    els.saveOnly.disabled = busy;
    els.cancelBtn.disabled = busy;
    els.dlgClose.disabled = busy;
    els.fSshKey.disabled = busy;
    els.fSshKeyPassphrase.disabled = busy;
    els.clearSshKey.disabled = busy;
    for (const input of [els.fSshForwardName, els.fSshForwardLocal, els.fSshForwardHost, els.fSshForwardPort]) input.disabled = busy;
    els.addSshForward.disabled = busy || !!(state.form && state.form.sshForwards.length >= 16);
    els.primaryLabel.textContent = busy ? '处理中…' : els.primaryLabel.dataset.idle || '保存';
  }

  function renderSshJumps() {
    const form = state.form;
    if (!form) return;
    if (!nativePlatform.linux) {
      els.sshJumpList.replaceChildren();
      return;
    }
    const ids = Array.isArray(form.sshJumpHostIds) ? form.sshJumpHostIds : [];
    const candidates = state.records.filter(r => r.kind !== 'adb-vnc' && r.id !== form.recordId
      && !ids.includes(r.id) && r.username && (r.hasPassword || r.hasSshKey));
    els.sshJumpSelect.replaceChildren();
    const placeholder = document.createElement('option');
    placeholder.value = '';
    placeholder.textContent = candidates.length ? '选择已保存的连接…' : '没有可添加的已保存连接';
    els.sshJumpSelect.append(placeholder);
    for (const record of candidates) {
      const option = document.createElement('option');
      option.value = record.id;
      option.textContent = record.alias + ' · ' + record.username + '@' + hostForDisplay(record.host) + ':' + record.port;
      option.setAttribute('data-no-translate', '');
      els.sshJumpSelect.append(option);
    }
    els.sshJumpSelect.disabled = !candidates.length || ids.length >= 8;
    els.addSshJump.disabled = els.sshJumpSelect.disabled;
    els.sshJumpHint.textContent = ids.length ? ids.length + ' 台 · 按顺序' : '可选 · 按顺序';
    els.sshJumpList.replaceChildren();
    ids.forEach((id, index) => {
      const record = getRecord(id);
      const item = document.createElement('li');
      item.className = 'ssh-jump-item';
      const order = document.createElement('span');
      order.className = 'ssh-jump-order';
      order.textContent = String(index + 1);
      const name = document.createElement('span');
      name.className = 'ssh-jump-name';
      name.setAttribute('data-no-translate', '');
      name.append(document.createTextNode(record ? record.alias : id));
      const detail = document.createElement('small');
      detail.textContent = record ? record.username + '@' + hostForDisplay(record.host) : '记录不可用';
      name.append(detail);
      const actions = document.createElement('span');
      actions.className = 'ssh-jump-actions';
      const addButton = (label, text, disabled, action) => {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'ssh-jump-btn';
        button.textContent = text;
        button.title = label;
        button.setAttribute('aria-label', label);
        button.disabled = disabled;
        button.addEventListener('click', action);
        actions.append(button);
      };
      addButton('上移跳板机', '↑', index === 0, () => {
        [ids[index - 1], ids[index]] = [ids[index], ids[index - 1]];
        renderSshJumps();
      });
      addButton('下移跳板机', '↓', index === ids.length - 1, () => {
        [ids[index + 1], ids[index]] = [ids[index], ids[index + 1]];
        renderSshJumps();
      });
      addButton('移除跳板机', '×', false, () => {
        ids.splice(index, 1);
        renderSshJumps();
      });
      item.append(order, name, actions);
      els.sshJumpList.append(item);
    });
  }

  function renderSshForwards() {
    const form = state.form;
    if (!form) return;
    const forwards = Array.isArray(form.sshForwards) ? form.sshForwards : [];
    els.sshForwardHint.textContent = forwards.length ? forwards.length + ' 条 · 仅本机' : '可选 · 仅本机';
    els.addSshForward.disabled = !!state.busy || forwards.length >= 16;
    els.sshForwardList.replaceChildren();
    forwards.forEach((item, index) => {
      const row = document.createElement('li');
      row.className = 'ssh-forward-item';
      const name = document.createElement('span');
      name.className = 'ssh-forward-name';
      name.setAttribute('data-no-translate', '');
      name.append(document.createTextNode(item.name));
      const detail = document.createElement('small');
      detail.textContent = '127.0.0.1:' + item.localPort + ' → ' + item.remoteHost + ':' + item.remotePort;
      detail.setAttribute('data-no-translate', '');
      name.append(detail);
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'ssh-jump-btn';
      remove.textContent = '×';
      remove.title = '移除转发';
      remove.setAttribute('aria-label', '移除转发');
      remove.addEventListener('click', () => {
        forwards.splice(index, 1);
        state.form.sshForwardsTouched = true;
        renderSshForwards();
      });
      row.append(name, remove);
      els.sshForwardList.append(row);
    });
  }

  function openForm(opts) {
    if (!state.ready || state.fatal || state.busy) return;
    const mode = opts.mode || 'add';
    const recordId = opts.recordId || null;
    const rec = recordId ? getRecord(recordId) : null;
    if (mode === 'edit' && !rec) return;
    const initialKind = mode === 'edit' && rec ? (isVncRecord(rec) ? 'adb-vnc' : 'rdp') : (opts.kind === 'adb-vnc' ? 'adb-vnc' : 'rdp');
    state.form = {
      mode: mode, recordId: recordId, kind: initialKind,
      sshJumpHostIds: mode === 'edit' && rec && Array.isArray(rec.sshJumpHostIds) ? rec.sshJumpHostIds.slice() : [],
      sshForwards: mode === 'edit' && rec && Array.isArray(rec.sshForwards) ? rec.sshForwards.map(item => ({ ...item })) : [],
      sshForwardsTouched: false,
    };
    // 每次打开都是独立表单：不沿用上次展开的帮助说明或滚动位置。
    els.form.querySelectorAll('details').forEach(details => { details.open = false; });
    els.form.scrollTop = 0;
    els.formErr.textContent = '';
    els.fAddress.classList.remove('invalid');
    els.fAlias.classList.remove('invalid');
    els.fPort.classList.remove('invalid');
    els.fPassword.classList.remove('invalid');
    els.fPassword.type = 'password';
    els.peek.textContent = '显示';
    els.fPassword.value = '';
    els.clearPw.checked = false;
    els.clearPwRow.classList.remove('show');
    els.fSshKey.value = '';
    els.fSshKeyPassphrase.value = '';
    els.clearSshKey.checked = false;
    els.clearSshKeyRow.classList.remove('show');
    for (const input of [els.fSshForwardName, els.fSshForwardLocal, els.fSshForwardHost, els.fSshForwardPort]) input.value = '';
    els.sshKeyHint.textContent = '可选';
    renderSshJumps();
    renderSshForwards();
    els.fAutoPrepare.checked = false;
    const screenModes = ['default', '1280x800', '1600x900', '1920x1080', 'fullscreen'];
    els.fRdpScreen.value = mode === 'edit' && rec && screenModes.includes(rec.rdpScreen) ? rec.rdpScreen : 'default';
    els.fRdpMultiMonitor.checked = mode === 'edit' && !!rec && els.fRdpScreen.value === 'fullscreen' && rec.rdpMultiMonitor === true;
    setFormKind(initialKind, mode === 'edit');
    if (mode === 'edit' && rec) {
      els.dlgTitle.textContent = '编辑连接';
      els.dlgSub.hidden = true;
      els.fAddress.value = isVncRecord(rec) ? rec.host : addressFor(rec);
      els.fAlias.value = rec.alias;
      els.fPort.value = rec.port;
      els.fUser.value = rec.username || '';
      els.pwHint.textContent = rec.hasPassword ? '已加密保存' : '';
      els.fPassword.placeholder = rec.hasPassword ? '留空保持不变' : '可留空';
      els.clearPwRow.classList.toggle('show', !isVncRecord(rec) && !!rec.hasPassword);
      els.clearSshKeyRow.classList.toggle('show', !isVncRecord(rec) && !!rec.hasSshKey);
      els.sshKeyHint.textContent = !isVncRecord(rec) && rec.hasSshKey ? '已加密保存' : '可选';
      els.fAutoPrepare.checked = !!rec.autoPrepare;
      els.primaryLabel.dataset.idle = '保存并连接';
      els.saveOnly.style.display = '';
    } else {
      const pre = opts.prefill;
      els.dlgTitle.textContent = '添加设备';
      els.dlgSub.hidden = false;
      els.dlgSub.textContent = '填写设备地址，其他项可选填。';
      els.fAddress.value = pre ? (initialKind === 'adb-vnc' ? pre.host : addressFor(pre, true)) : '';
      els.fAlias.value = pre && pre.alias ? pre.alias : '';
      els.fPort.value = initialKind === 'adb-vnc' ? '' : (pre ? pre.port : '');
      els.fUser.value = initialKind === 'adb-vnc' ? '' : (pre ? (pre.username || '') : '');
      els.fPassword.value = initialKind === 'adb-vnc' ? '' : (pre && pre.password ? pre.password : '');
      els.pwHint.textContent = '';
      els.fPassword.placeholder = '可留空';
      els.primaryLabel.dataset.idle = '保存并连接';
      els.saveOnly.style.display = '';
    }
    setFormBusy(false);
    parsePreview();
    els.overlay.classList.add('open');
    els.overlay.setAttribute('aria-hidden', 'false');
    document.body.style.overflow = 'hidden';
    setTimeout(() => {
      if (!state.form) return;
      if (state.form.mode === 'edit') els.fAlias.focus();
      else els.fAddress.focus();
    }, 30);
  }

  function closeForm(force) {
    if (state.fatal || (state.busy && force !== true)) return;
    state.form = null;
    els.fSshKey.value = '';
    els.fSshKeyPassphrase.value = '';
    els.clearSshKey.checked = false;
    for (const input of [els.fSshForwardName, els.fSshForwardLocal, els.fSshForwardHost, els.fSshForwardPort]) input.value = '';
    els.overlay.classList.remove('open');
    els.overlay.setAttribute('aria-hidden', 'true');
    document.body.style.overflow = els.failureLayer.classList.contains('open') ? 'hidden' : '';
  }

  async function submitForm(connectAfter) {
    if (!state.form || state.busy || !state.ready || state.fatal) return;
    const mode = state.form.mode;
    const recordId = state.form.recordId;
    const kind = state.form.kind === 'adb-vnc' ? 'adb-vnc' : 'rdp';
    const vnc = kind === 'adb-vnc';
    const raw = els.fAddress.value.trim();
    if (!raw) {
      els.fAddress.classList.add('invalid');
      els.addressErr.textContent = vnc ? '请填写 ADB 序列号' : '请填写设备地址';
      els.addressErr.classList.add('show');
      els.fAddress.focus();
      return;
    }
    let parsed;
    if (vnc) {
      if (!ADB_SERIAL.test(raw)) {
        els.fAddress.classList.add('invalid');
        els.addressErr.textContent = 'ADB 序列号包含不支持的字符。示例：0123456789ABCDEF';
        els.addressErr.classList.add('show');
        els.fAddress.focus();
        return;
      }
      parsed = { host: raw, port: 5900, username: '', password: '' };
    } else {
      parsed = RH.parseAddress(raw);
    }
    if (!parsed) {
      els.fAddress.classList.add('invalid');
      els.addressErr.textContent = '无法识别这个地址。示例：demo@192.0.2.47';
      els.addressErr.classList.add('show');
      els.fAddress.focus();
      return;
    }
    const portRaw = els.fPort.value.trim();
    let port = vnc ? 5900 : parsed.port;
    if (portRaw !== '') {
      if (!/^\d{1,5}$/.test(portRaw) || Number(portRaw) < 1 || Number(portRaw) > 65535) {
        els.fPort.classList.add('invalid');
        els.formErr.textContent = '端口需要是 1–65535 之间的数字';
        els.fPort.focus();
        return;
      }
      port = Number(portRaw);
    }
    const password = vnc ? '' : (els.fPassword.value || parsed.password || '');
    const alias = els.fAlias.value.trim();
    const username = vnc ? '' : els.fUser.value.trim();
    const autoPrepare = vnc ? false : els.fAutoPrepare.checked;
    const rdpScreen = vnc ? 'default' : els.fRdpScreen.value;
    const rdpMultiMonitor = !vnc && rdpScreen === 'fullscreen' && els.fRdpMultiMonitor.checked;
    const existing = mode === 'edit' ? getRecord(recordId) : null;
    if (mode === 'edit' && !existing) { closeForm(); return; }
    const sshKeyFile = vnc ? null : (els.fSshKey.files && els.fSshKey.files[0]);
    const sshKeyPassphrase = vnc ? '' : els.fSshKeyPassphrase.value;
    const clearSshKey = vnc ? false : els.clearSshKey.checked;
    const jumpEditable = !vnc && nativePlatform.linux;
    const sshJumpHostIds = jumpEditable && state.form && Array.isArray(state.form.sshJumpHostIds) ? state.form.sshJumpHostIds.slice() : [];
    const forwardEditable = !vnc && nativePlatform.linux;
    const sshForwards = forwardEditable && state.form && Array.isArray(state.form.sshForwards) ? state.form.sshForwards.map(item => ({ ...item })) : [];
    if (!vnc) {
      if (sshKeyPassphrase.length > 1024) { els.formErr.textContent = 'SSH 私钥口令过长'; els.fSshKeyPassphrase.focus(); return; }
      if (sshKeyFile && sshKeyFile.size > 65536) { els.formErr.textContent = 'SSH 私钥文件不能超过 64 KiB'; els.fSshKey.focus(); return; }
      if (clearSshKey && sshKeyFile) { els.formErr.textContent = '请二选一：移除已保存的私钥，或选择新私钥文件'; els.fSshKey.focus(); return; }
      if (sshKeyPassphrase && !sshKeyFile && !(mode === 'edit' && existing && existing.hasSshKey && existing.hasSshKeyPassphrase)) {
        els.formErr.textContent = mode === 'edit' && existing && existing.hasSshKey
          ? '当前保存的 SSH 私钥未设置口令，请重新选择私钥文件并填写口令'
          : '填写私钥口令时，请同时选择私钥文件'; els.fSshKey.focus(); return;
      }
    }
    if (autoPrepare) {
      const hasPasswordAfter = !!password || (mode === 'edit' && !!existing && existing.hasPassword && !els.clearPw.checked);
      if (!username) {
        els.formErr.textContent = '自动准备需要通过 SSH 登录设备，请先填写用户名';
        els.fUser.focus();
        return;
      }
      if (!hasPasswordAfter) {
        els.formErr.textContent = '自动准备需要保存设备密码，请填写密码后重试';
        els.fPassword.focus();
        return;
      }
      if (port !== 3389) {
        els.formErr.textContent = '自动准备仅支持默认 RDP 端口 3389。请改用 3389，或关闭自动准备后连接';
        els.fPort.focus();
        return;
      }
    }

    state.busy = true;
    els.formErr.textContent = '';
    setFormBusy(true);
    let saved = null;
    let sshPrivateKey = '';
    if (sshKeyFile) {
      try {
        sshPrivateKey = await sshKeyFile.text();
        if (!sshPrivateKey.trim()) throw new Error('SSH 私钥文件为空');
      } catch (err) {
        state.busy = false;
        setFormBusy(false);
        els.formErr.textContent = err && err.message ? err.message : '无法读取 SSH 私钥文件';
        els.fSshKey.focus();
        return;
      }
    }
    try {
      if (mode === 'edit') {
        const patch = vnc
          ? { alias: alias || parsed.host, host: parsed.host, port: port }
          : { alias: alias || parsed.host, host: parsed.host, port: port, username: username, autoPrepare: autoPrepare, rdpScreen: rdpScreen, rdpMultiMonitor: rdpMultiMonitor };
        if (!vnc) {
          if (jumpEditable) patch.sshJumpHostIds = sshJumpHostIds;
          if (forwardEditable && (mode === 'add' || state.form.sshForwardsTouched)) patch.sshForwards = sshForwards;
          if (password) patch.password = password;
          else if (els.clearPw.checked && existing.hasPassword) patch.password = '';
          if (sshKeyFile) { patch.sshPrivateKey = sshPrivateKey; patch.sshKeyPassphrase = sshKeyPassphrase; }
          else if (clearSshKey && existing.hasSshKey) patch.sshPrivateKey = '';
          else if (sshKeyPassphrase && existing.hasSshKey) patch.sshKeyPassphrase = sshKeyPassphrase;
        }
        const data = await api('PUT', '/api/records/' + encodeURIComponent(recordId), patch);
        saved = data.record;
        replaceRecord(saved);
        closeForm(true);
        render();
        simpleToast('<div class="toast-row"><div class="toast-ico">' + icon('check', 16, 2.3) + '</div><div class="toast-body"><div class="toast-title">修改已保存</div><div class="toast-sub" data-no-translate>' + esc(saved.alias) + ' · ' + esc(saved.host) + ':' + saved.port + '</div></div></div>', 2400);
      } else {
        const body = { alias: alias || parsed.host, host: parsed.host, port: port, kind: kind, username: username, password: password, group: '未分组', autoPrepare: autoPrepare };
        if (!vnc) { body.rdpScreen = rdpScreen; body.rdpMultiMonitor = rdpMultiMonitor; }
        if (jumpEditable) body.sshJumpHostIds = sshJumpHostIds;
        if (forwardEditable) body.sshForwards = sshForwards;
        if (sshKeyFile) { body.sshPrivateKey = sshPrivateKey; body.sshKeyPassphrase = sshKeyPassphrase; }
        const data = await api('POST', '/api/records', body);
        saved = data.record;
        replaceRecord(saved);
        state.query = '';
        els.search.value = '';
        if (state.filter.type !== 'all' && !(state.filter.type === 'group' && state.filter.value === saved.group)) state.filter = { type: 'all' };
        closeForm(true);
        render({ focusId: saved.id });
        if (!connectAfter) {
          simpleToast('<div class="toast-row"><div class="toast-ico">' + icon('check', 16, 2.3) + '</div><div class="toast-body"><div class="toast-title">已保存到本机</div><div class="toast-sub" data-no-translate>' + esc(saved.alias) + ' · ' + esc(saved.host) + ':' + saved.port + '</div></div></div>', 2600);
        }
      }
    } catch (err) {
      if (state.ready) {
        els.formErr.textContent = err.message;
        if (err.code === 'UNAUTHORIZED') { state.busy = false; showError(err, '保存失败'); return; }
      }
      saved = null;
    } finally {
      state.busy = false;
      setFormBusy(false);
      if (state.ready) els.primaryLabel.textContent = els.primaryLabel.dataset.idle || '保存';
      else els.primaryLabel.textContent = '保存并连接';
    }
    if (connectAfter && saved && state.ready) await connectRecord(saved);
  }

  // ── 事件绑定 ─────────────────────────────────────────
  els.grid.addEventListener('click', e => {
    const actionEl = e.target.closest('[data-action]');
    if (actionEl) {
      const action = actionEl.dataset.action;
      if (action === 'clear-search') { els.search.value = ''; state.query = ''; state.selectedId = null; render(); els.search.focus(); return; }
      if (action === 'new') { openForm({ mode: 'add' }); return; }
      onCardAction(action, actionEl.dataset.id);
      return;
    }
    const card = e.target.closest('.card');
    if (card) select(card.dataset.id, false);
  });
  els.grid.addEventListener('dblclick', e => {
    if (e.target.closest('[data-action]')) return;
    const card = e.target.closest('.card');
    if (card) connectRecord(getRecord(card.dataset.id));
  });
  els.nav.addEventListener('click', e => {
    const btn = e.target.closest('.nav-item');
    if (!btn || !state.ready) return;
    const type = btn.dataset.type;
    state.filter = type === 'group' ? { type: type, value: btn.dataset.value } : type === 'pinned' ? { type: 'pinned' } : { type: 'all' };
    state.selectedId = null;
    render();
  });
  els.quickSlot.addEventListener('click', e => { if (e.target.closest('#quick-action')) handleQuick(); });
  els.search.addEventListener('input', () => { state.query = els.search.value; state.selectedId = null; render(); });
  els.fRdpScreen.addEventListener('change', syncRdpDisplay);
  els.clearBtn.addEventListener('click', () => { els.search.value = ''; state.query = ''; state.selectedId = null; render(); els.search.focus(); });
  $('new-btn').addEventListener('click', () => openForm({ mode: 'add' }));
  els.kindRdp.addEventListener('click', () => switchFormKind('rdp'));
  els.kindAdb.addEventListener('click', () => switchFormKind('adb-vnc'));
  els.fAddress.addEventListener('input', () => parsePreview({ sync: true }));
  els.addSshJump.addEventListener('click', () => {
    const form = state.form;
    const id = els.sshJumpSelect.value;
    if (!form || !id || form.sshJumpHostIds.includes(id) || form.sshJumpHostIds.length >= 8) return;
    form.sshJumpHostIds.push(id);
    renderSshJumps();
  });
  els.addSshForward.addEventListener('click', () => {
    const form = state.form;
    if (!form || state.busy) return;
    const name = els.fSshForwardName.value.trim();
    const host = els.fSshForwardHost.value.trim();
    const localRaw = els.fSshForwardLocal.value.trim();
    const remoteRaw = els.fSshForwardPort.value.trim();
    const localPort = /^\d{1,5}$/.test(localRaw) ? Number(localRaw) : NaN;
    const remotePort = /^\d{1,5}$/.test(remoteRaw) ? Number(remoteRaw) : NaN;
    let invalid = '';
    if (!name || name.length > 40) invalid = '请填写 1–40 个字符的转发名称';
    else if (form.sshForwards.some(item => item.name.toLowerCase() === name.toLowerCase())) invalid = '转发名称不能重复';
    else if (!Number.isInteger(localPort) || localPort < 1 || localPort > 65535) invalid = '本机端口必须是 1–65535 的整数';
    else if (form.sshForwards.some(item => item.localPort === localPort)) invalid = '本机端口不能重复';
    else if (!host || host.length > 253) invalid = '请填写目标设备可访问的地址';
    else if (!Number.isInteger(remotePort) || remotePort < 1 || remotePort > 65535) invalid = '目标端口必须是 1–65535 的整数';
    else if (form.sshForwards.length >= 16) invalid = '本地转发最多支持 16 条';
    if (invalid) { els.formErr.textContent = invalid; return; }
    form.sshForwards.push({ name: name, localPort: localPort, remoteHost: host, remotePort: remotePort });
    form.sshForwardsTouched = true;
    els.formErr.textContent = '';
    for (const input of [els.fSshForwardName, els.fSshForwardLocal, els.fSshForwardHost, els.fSshForwardPort]) input.value = '';
    renderSshForwards();
    els.fSshForwardName.focus();
  });
  els.peek.addEventListener('click', () => {
    const show = els.fPassword.type === 'password';
    els.fPassword.type = show ? 'text' : 'password';
    els.peek.textContent = show ? '隐藏' : '显示';
  });
  els.dlgClose.addEventListener('click', closeForm);
  els.cancelBtn.addEventListener('click', closeForm);
  els.overlay.addEventListener('mousedown', e => { if (e.target === els.overlay) closeForm(); });
  els.form.addEventListener('submit', e => { e.preventDefault(); submitForm(true); });
  els.saveOnly.addEventListener('click', e => { e.preventDefault(); submitForm(false); });
  els.failureClose.addEventListener('click', () => closeConnectionFailure(true));
  els.failureLayer.addEventListener('mousedown', e => { if (e.target === els.failureLayer) closeConnectionFailure(true); });
  els.failureRetry.addEventListener('click', () => {
    const id = failure.recordId;
    const record = id ? getRecord(id) : null;
    closeConnectionFailure(false);
    if (record) connectRecord(record);
    else showError(new Error('这条连接记录已不存在，请刷新后重新选择设备。'), '无法重试');
  });
  els.failureCopy.addEventListener('click', async () => {
    const details = [els.failureTitle.textContent, els.failureContext.textContent, I18n.t('失败原因：') + els.failureReason.textContent, I18n.t('处理建议：') + els.failureHint.textContent, els.failureCode.textContent].filter(Boolean).join('\n');
    await copyText(details);
    els.failureCopy.textContent = '已复制';
    setTimeout(() => { els.failureCopy.textContent = '复制原因'; }, 1600);
  });

  els.toastLayer.addEventListener('click', e => {
    const close = e.target.closest('[data-toast="close"]');
    if (close) { dismissToast(close.closest('.toast')); return; }
    const copy = e.target.closest('[data-copy-cmd]');
    if (copy) { copyText(copy.dataset.copyCmd); copy.textContent = '已复制'; setTimeout(() => { if (copy.isConnected) copy.textContent = '复制命令'; }, 1500); return; }
    const undo = e.target.closest('[data-undo]');
    if (undo) restoreRecord(undo.dataset.undo, undo.closest('.toast'));
  });

  function openAbout() {
    if (!state.ready) return;
    els.aboutVersion.textContent = nativePlatform.version || '未知';
    els.aboutLayer.classList.add('open');
    els.aboutLayer.setAttribute('aria-hidden', 'false');
    els.aboutClose.focus();
  }
  const portableConfig = { busy: false, opened: 0 };
  function setConfigStatus(message, isError) {
    els.configStatus.textContent = message;
    els.configStatus.classList.toggle('error', !!isError);
  }
  function setPortableConfigBusy(busy) {
    portableConfig.busy = busy;
    els.configRefresh.disabled = busy;
    els.configCopyBtn.disabled = busy;
    els.configImportBtn.disabled = busy;
    els.configText.readOnly = busy;
  }
  function openConfigDialog() {
    if (!state.ready) return;
    els.configLayer.classList.add('open');
    els.configLayer.setAttribute('aria-hidden', 'false');
    els.configClose.focus();
    loadPortableConfig();
  }
  function closeConfigDialog() {
    if (!els.configLayer.classList.contains('open')) return;
    els.configLayer.classList.remove('open');
    els.configLayer.setAttribute('aria-hidden', 'true');
    els.configBtn.focus();
  }
  async function loadPortableConfig() {
    if (portableConfig.busy) return;
    const requestId = ++portableConfig.opened;
    setPortableConfigBusy(true);
    els.configText.value = '';
    setConfigStatus(tr('正在读取本机无密配置…'), false);
    try {
      const data = await api('GET', '/api/config/export', undefined, 15000);
      if (requestId !== portableConfig.opened) return;
      const config = data && data.config;
      if (!config || !Array.isArray(config.records)) throw new Error(tr('后台没有返回有效的无密配置。'));
      els.configText.value = JSON.stringify(config, null, 2);
      setConfigStatus(tr('已读取 ') + config.records.length + tr(' 条连接。配置不含凭据，可复制保存或带到另一台电脑导入。'), false);
    } catch (err) {
      if (requestId !== portableConfig.opened) return;
      setConfigStatus(tr(err && err.message ? err.message : '无法读取无密配置。'), true);
    } finally {
      if (requestId === portableConfig.opened) setPortableConfigBusy(false);
    }
  }
  async function copyPortableConfig() {
    const text = els.configText.value.trim();
    if (!text) {
      setConfigStatus(tr('没有可复制的配置，请先重新读取或粘贴配置。'), true);
      els.configText.focus();
      return;
    }
    try {
      await copyText(text);
      toastCopied('无密配置 JSON');
      setConfigStatus(tr('已复制到剪贴板。配置不含密码、私钥、口令或主机指纹。'), false);
    } catch (err) {
      els.configText.focus();
      setConfigStatus(tr('无法自动复制，请在文本框中全选后按 Ctrl+C。'), true);
    }
  }
  async function importPortableConfig() {
    if (portableConfig.busy) return;
    const raw = els.configText.value;
    if (!raw.trim()) {
      setConfigStatus(tr('请粘贴要导入的 Remote Helper 配置。'), true);
      els.configText.focus();
      return;
    }
    setPortableConfigBusy(true);
    setConfigStatus(tr('正在校验并导入配置…'), false);
    try {
      const data = await api('POST', '/api/config/import', { config: raw }, 20000);
      if (!data || !Array.isArray(data.records)) throw new Error(tr('后台没有返回导入结果。'));
      state.records = data.records;
      render();
      setConfigStatus(tr('导入完成：新增 ') + data.added + tr(' 条，跳过 ') + data.skipped + tr(' 条已有或重复连接。新卡片不含凭据，连接前请编辑并填写密码或密钥。'), false);
    } catch (err) {
      setConfigStatus(tr(err && err.message ? err.message : '导入配置失败，本机原有配置未更改。'), true);
    } finally {
      setPortableConfigBusy(false);
    }
  }
  const credentialBackup = { busy: false, opened: 0, preview: null };
  function setBackupStatus(message, isError) {
    els.backupStatus.textContent = message;
    els.backupStatus.classList.toggle('error', !!isError);
  }
  function updateBackupActions() {
    const busy = credentialBackup.busy;
    els.backupExportBtn.disabled = busy;
    els.backupCopyBtn.disabled = busy;
    els.backupPreviewBtn.disabled = busy;
    els.backupConfirmBtn.disabled = busy || !credentialBackup.preview || credentialBackup.preview.willAdd <= 0;
    els.backupClose.disabled = busy;
    els.backupPassphrase.disabled = busy;
    els.backupText.readOnly = busy;
  }
  function invalidateBackupPreview() {
    if (!credentialBackup.preview) return;
    credentialBackup.preview = null;
    updateBackupActions();
    setBackupStatus(tr('口令或备份已更改，请重新校验后再恢复。'), false);
  }
  function clearCredentialBackup() {
    credentialBackup.preview = null;
    els.backupPassphrase.value = '';
    els.backupText.value = '';
    updateBackupActions();
  }
  function backupPassphrase() {
    const passphrase = els.backupPassphrase.value;
    const length = Array.from(passphrase).length;
    if (!length) { setBackupStatus(tr('请先输入备份口令。'), true); els.backupPassphrase.focus(); return null; }
    if (length < 12) { setBackupStatus(tr('备份口令至少需要 12 个字符。'), true); els.backupPassphrase.focus(); return null; }
    if (length > 1024) { setBackupStatus(tr('备份口令过长，请控制在 1024 个字符以内。'), true); els.backupPassphrase.focus(); return null; }
    return passphrase;
  }
  function openBackupDialog() {
    if (!state.ready) return;
    clearCredentialBackup();
    setBackupStatus('', false);
    els.backupLayer.classList.add('open');
    els.backupLayer.setAttribute('aria-hidden', 'false');
    els.backupPassphrase.focus();
  }
  function closeBackupDialog() {
    if (credentialBackup.busy || !els.backupLayer.classList.contains('open')) return;
    els.backupLayer.classList.remove('open');
    els.backupLayer.setAttribute('aria-hidden', 'true');
    clearCredentialBackup();
    setBackupStatus('', false);
    els.backupBtn.focus();
  }
  async function exportCredentialBackup() {
    if (credentialBackup.busy) return;
    const passphrase = backupPassphrase();
    if (passphrase === null) return;
    const requestId = ++credentialBackup.opened;
    credentialBackup.busy = true;
    credentialBackup.preview = null;
    updateBackupActions();
    setBackupStatus(tr('正在加密本机凭据…'), false);
    try {
      const data = await api('POST', '/api/backup/export', { passphrase }, 45000);
      if (requestId !== credentialBackup.opened) return;
      if (!data || !data.backup || typeof data.backup !== 'object') throw new Error(tr('后台没有返回有效的加密备份。'));
      els.backupText.value = JSON.stringify(data.backup);
      setBackupStatus(tr('备份已生成。请复制密文并妥善保存；口令不会随备份保存，丢失后无法恢复。'), false);
    } catch (err) {
      if (requestId !== credentialBackup.opened) return;
      setBackupStatus(tr(err && err.message ? err.message : '无法加密备份。'), true);
    } finally {
      if (requestId === credentialBackup.opened) { credentialBackup.busy = false; updateBackupActions(); }
    }
  }
  async function copyCredentialBackup() {
    const text = els.backupText.value.trim();
    if (!text) { setBackupStatus(tr('没有可复制的备份，请先生成密文或粘贴已有备份。'), true); els.backupText.focus(); return; }
    try {
      await copyText(text);
      toastCopied('加密凭据备份');
      setBackupStatus(tr('已复制加密备份。它仍受口令保护，请妥善保管。'), false);
    } catch (err) {
      els.backupText.focus();
      setBackupStatus(tr('无法自动复制，请在文本框中全选后按 Ctrl+C。'), true);
    }
  }
  async function previewCredentialBackup() {
    if (credentialBackup.busy) return;
    const passphrase = backupPassphrase();
    if (passphrase === null) return;
    const raw = els.backupText.value.trim();
    if (!raw) { setBackupStatus(tr('请粘贴或生成加密备份 JSON。'), true); els.backupText.focus(); return; }
    const requestId = ++credentialBackup.opened;
    credentialBackup.busy = true;
    credentialBackup.preview = null;
    updateBackupActions();
    setBackupStatus(tr('正在校验备份并预览…'), false);
    try {
      const data = await api('POST', '/api/backup/restore', { backup: raw, passphrase, confirmed: false }, 45000);
      if (requestId !== credentialBackup.opened) return;
      if (!data || typeof data.willAdd !== 'number' || typeof data.skipped !== 'number') throw new Error(tr('后台没有返回有效的恢复预览。'));
      if (data.willAdd > 0) {
        credentialBackup.preview = { raw, passphrase, willAdd: data.willAdd };
        setBackupStatus(tr('校验通过：将新增 ' + data.willAdd + ' 条，跳过 ' + data.skipped + ' 条已有或重复连接。确认后才会写入本机。'), false);
      } else {
        setBackupStatus(tr('校验通过，但没有可新增的连接；已有或重复的连接不会被覆盖。'), false);
      }
    } catch (err) {
      if (requestId !== credentialBackup.opened) return;
      setBackupStatus(tr(err && err.message ? err.message : '无法校验或解密备份，本机配置未更改。'), true);
    } finally {
      if (requestId === credentialBackup.opened) { credentialBackup.busy = false; updateBackupActions(); }
    }
  }
  async function confirmCredentialBackup() {
    if (credentialBackup.busy || !credentialBackup.preview) return;
    const { raw, passphrase } = credentialBackup.preview;
    if (els.backupText.value.trim() !== raw || els.backupPassphrase.value !== passphrase) { invalidateBackupPreview(); return; }
    const requestId = credentialBackup.opened;
    credentialBackup.busy = true;
    updateBackupActions();
    setBackupStatus(tr('正在写入本机凭据…'), false);
    try {
      const data = await api('POST', '/api/backup/restore', { backup: raw, passphrase, confirmed: true }, 45000);
      if (requestId !== credentialBackup.opened) return;
      if (!data || !Array.isArray(data.records) || typeof data.added !== 'number' || typeof data.skipped !== 'number') throw new Error(tr('后台没有返回有效的恢复结果。'));
      state.records = data.records;
      render();
      clearCredentialBackup();
      setBackupStatus(tr('恢复完成：新增 ' + data.added + ' 条，跳过 ' + data.skipped + ' 条已有或重复连接。原有连接未被覆盖或删除，敏感输入已从界面清除。'), false);
    } catch (err) {
      if (requestId !== credentialBackup.opened) return;
      credentialBackup.preview = null;
      setBackupStatus(tr(err && err.message ? err.message : '恢复失败，请重新校验备份后再试。'), true);
    } finally {
      if (requestId === credentialBackup.opened) { credentialBackup.busy = false; updateBackupActions(); }
    }
  }
  function closeAbout() {
    if (!els.aboutLayer.classList.contains('open')) return;
    els.aboutLayer.classList.remove('open');
    els.aboutLayer.setAttribute('aria-hidden', 'true');
    els.aboutBtn.focus();
  }
  async function openProject() {
    try { await api('POST', '/api/open-project'); }
    catch (err) { showError(err, '打开项目主页失败'); }
  }
  // Metadata-only update check. The release page is opened by the backend
  // after it verifies the tag; this UI never downloads or installs an asset.
  async function checkForUpdates() {
    const update = state.update;
    if (update.checking || !state.ready) return;
    const generation = ++update.generation;
    update.checking = true;
    update.status = 'checking';
    renderUpdateState();
    let status = 'unavailable', latestVersion = '', releaseUrl = '';
    try {
      const data = await api('GET', '/api/update-check', undefined, 12000);
      if (data && ['available', 'up_to_date', 'unavailable'].includes(data.status)) {
        status = data.status;
        if (status === 'available' && data.latestVersion && typeof data.releaseUrl === 'string' &&
            /^https:\/\/github\.com\/ayukyo\/remote-helper\/releases\/tag\/[A-Za-z0-9._-]+$/.test(data.releaseUrl)) {
          latestVersion = String(data.latestVersion).replace(/^v/i, '');
          releaseUrl = data.releaseUrl;
        } else if (status !== 'up_to_date') {
          status = 'unavailable';
        }
      }
    } catch (err) {
      // Offline or rate-limited checks stay non-blocking; the About dialog
      // reports the unavailable state without interrupting the workspace.
    }
    if (generation !== update.generation) return;
    update.status = status;
    update.latestVersion = status === 'available' ? latestVersion : '';
    update.releaseUrl = status === 'available' ? releaseUrl : '';
    update.checking = false;
    renderUpdateState();
  }
  function renderUpdateState() {
    const update = state.update;
    const available = update.status === 'available' && !!update.releaseUrl;
    els.updateReminder.hidden = !available;
    els.updateReminder.disabled = update.opening;
    els.updateReminderVersion.textContent = available ? 'v' + update.latestVersion : '';
  }
  async function openRelease() {
    const update = state.update;
    if (update.status !== 'available' || !update.releaseUrl || update.opening) return;
    update.opening = true;
    renderUpdateState();
    try { await api('POST', '/api/open-release', {}, 12000); }
    catch (err) { showError(err, '打开 Release 页面失败'); }
    finally { update.opening = false; renderUpdateState(); }
  }
  els.aboutBtn.addEventListener('click', openAbout);
  els.aboutClose.addEventListener('click', closeAbout);
  els.aboutLayer.addEventListener('mousedown', e => { if (e.target === els.aboutLayer) closeAbout(); });
  els.aboutProject.addEventListener('click', openProject);
  els.overviewBtn.addEventListener('click', openOverview);
  els.configBtn.addEventListener('click', openConfigDialog);
  els.configClose.addEventListener('click', closeConfigDialog);
  els.configRefresh.addEventListener('click', loadPortableConfig);
  els.configCopyBtn.addEventListener('click', copyPortableConfig);
  els.configImportBtn.addEventListener('click', importPortableConfig);
  els.configLayer.addEventListener('mousedown', e => { if (e.target === els.configLayer) closeConfigDialog(); });
  els.backupBtn.addEventListener('click', openBackupDialog);
  els.backupClose.addEventListener('click', closeBackupDialog);
  els.backupExportBtn.addEventListener('click', exportCredentialBackup);
  els.backupCopyBtn.addEventListener('click', copyCredentialBackup);
  els.backupPreviewBtn.addEventListener('click', previewCredentialBackup);
  els.backupConfirmBtn.addEventListener('click', confirmCredentialBackup);
  els.backupPassphrase.addEventListener('input', invalidateBackupPreview);
  els.backupText.addEventListener('input', invalidateBackupPreview);
  els.backupLayer.addEventListener('mousedown', e => { if (e.target === els.backupLayer) closeBackupDialog(); });
  wifiUi.close.addEventListener('click', () => closeWifi(true));
  wifiUi.closeX.addEventListener('click', () => closeWifi(true));
  wifiUi.refresh.addEventListener('click', () => { if (!wifi.connecting && wifi.phase === 'list') loadWifi(wifi.showList); });
  wifiUi.layer.addEventListener('mousedown', e => { if (e.target === wifiUi.layer) closeWifi(true); });
  wifiUi.body.addEventListener('click', e => {
    const action = e.target.closest('[data-wifi-action]');
    if (!action || !wifi.open) return;
    onWifiAction(action.getAttribute('data-wifi-action'), action.getAttribute('data-ssid') || '');
  });
  wifiUi.body.addEventListener('input', e => {
    if (e.target && e.target.id === 'wifi-password' && wifi.error) {
      wifi.error = '';
      const error = $('wifi-error');
      if (error) { error.hidden = true; error.textContent = ''; }
    }
  });
  wifiUi.body.addEventListener('submit', e => {
    if (!e.target || e.target.id !== 'wifi-form') return;
    e.preventDefault();
    if (wifi.connecting || wifi.phase !== 'password') return;
    const input = $('wifi-password');
    const password = input ? input.value : '';
    if (password.length < 8 || password.length > 63 || Array.from(password).some(ch => ch.charCodeAt(0) < 32 || ch.charCodeAt(0) > 126)) {
      wifi.error = wifiErrorText('WIFI_PASSWORD_INVALID');
      const error = $('wifi-error');
      if (error) { error.hidden = false; error.textContent = tr(wifi.error); }
      if (input) input.focus();
      return;
    }
    if (input) input.value = '';
    connectWifi(wifi.selected, password);
  });
  els.updateReminder.addEventListener('click', openRelease);
  discover.button.addEventListener('click', openDiscovery);
  discover.close.addEventListener('click', () => closeDiscovery(true));
  discover.closeX.addEventListener('click', () => closeDiscovery(true));
  discover.rescan.addEventListener('click', () => { if (!discovery.loading) scanDiscovery(); });
  report.close.addEventListener('click', () => closeReport(true));
  report.closeX.addEventListener('click', () => closeReport(true));
    report.retry.addEventListener('click', () => {
      if (report.loading) return;
      if (report.mode === 'overview') { openOverview(); return; }
      if (!report.record) return;
      if (report.mode === 'info') infoRecord(report.record); else if (report.mode === 'diagnose') diagnoseRecord(report.record); else inspectRecord(report.record);
    });
    report.exportBtn.addEventListener('click', exportDiagnosis);
    report.body.addEventListener('click', e => {
      const detail = e.target.closest('[data-overview-detail]');
      if (detail) showOverviewDetail(detail.getAttribute('data-overview-detail'));
    });
  discover.layer.addEventListener('mousedown', e => { if (e.target === discover.layer) closeDiscovery(true); });
  discover.body.addEventListener('click', e => {
    const action = e.target.closest('[data-discovery-action]');
    if (!action || !discovery.open || discovery.loading) return;
    if (action.dataset.discoveryAction === 'existing') {
      focusDiscoveredRecord(action.dataset.id);
      return;
    }
    if (action.dataset.discoveryAction === 'create') {
      const devices = discovery.data && Array.isArray(discovery.data.devices) ? discovery.data.devices : [];
      prefillDiscoveryCandidate(devices[Number(action.dataset.candidateIndex)]);
      return;
    }
    if (action.dataset.discoveryAction === 'lan') {
      const devices = discovery.data && Array.isArray(discovery.data.devices) ? discovery.data.devices : [];
      const candidate = devices[Number(action.dataset.candidateIndex)];
      if (!candidate || candidate.status !== 'lan-address-required') return;
      lanLookup.candidate = candidate;
      lanLookup.error = '';
      lanLookup.username = '';
      renderDiscovery();
      const input = $('discover-lan-user');
      if (input) input.focus();
      return;
    }
    if (action.dataset.discoveryAction === 'lan-cancel') {
      if (lanLookup.busy) return;
      lanLookup.candidate = null;
      lanLookup.error = '';
      renderDiscovery();
    }
  });
  discover.body.addEventListener('submit', e => {
    if (e.target && e.target.id === 'discover-lan-form') {
      e.preventDefault();
      resolveLanAddress();
    }
  });
  els.rebootCancel.addEventListener('click', () => closeReboot(true));
  els.rebootConfirm.addEventListener('click', confirmReboot);
  els.rebootLayer.addEventListener('mousedown', e => { if (e.target === els.rebootLayer) closeReboot(true); });
  els.screenshotClose.addEventListener('click', () => closeScreenshot(true));
  els.screenshotX.addEventListener('click', () => closeScreenshot(true));
  els.screenshotOpen.addEventListener('click', () => openScreenshotAsset(false));
  els.screenshotFolder.addEventListener('click', () => openScreenshotAsset(true));
  els.screenshotLayer.addEventListener('mousedown', e => { if (e.target === els.screenshotLayer) closeScreenshot(true); });

  document.addEventListener('keydown', async e => {
    if (els.rebootLayer.classList.contains('open')) {
      if (e.key === 'Escape' && !state.ops.rebooting) { e.preventDefault(); closeReboot(true); return; }
      if (e.key === 'Tab') {
        const items = Array.from(els.rebootLayer.querySelectorAll('button:not([disabled])'));
        if (!items.length) return;
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        items[next].focus();
      }
      return;
    }
    if (els.screenshotLayer.classList.contains('open')) {
      if (e.key === 'Escape') { e.preventDefault(); closeScreenshot(true); return; }
      if (e.key === 'Tab') {
        const items = Array.from(els.screenshotLayer.querySelectorAll('button:not([disabled])'));
        if (!items.length) return;
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        items[next].focus();
      }
      return;
    }
    if (els.aboutLayer.classList.contains('open')) {
      if (e.key === 'Escape') { e.preventDefault(); closeAbout(); return; }
      if (e.key === 'Tab') {
        const items = Array.from(els.aboutLayer.querySelectorAll('button')).filter(el => !el.disabled && !el.hidden);
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        items[next].focus();
      }
      return;
    }
    if (els.configLayer.classList.contains('open')) {
      if (e.key === 'Escape') { e.preventDefault(); closeConfigDialog(); return; }
      if (e.key === 'Tab') {
        const items = Array.from(els.configLayer.querySelectorAll('button, textarea')).filter(el => !el.disabled && !el.hidden);
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        items[next].focus();
      }
      return;
    }
    if (els.backupLayer.classList.contains('open')) {
      if (e.key === 'Escape') { e.preventDefault(); closeBackupDialog(); return; }
      if (e.key === 'Tab') {
        const items = Array.from(els.backupLayer.querySelectorAll('input, textarea, button')).filter(el => !el.disabled && !el.hidden);
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        items[next].focus();
      }
      return;
    }
    if (wifi.open) {
      if (e.key === 'Escape') { e.preventDefault(); if (!wifi.connecting) closeWifi(true); return; }
      if (e.key === 'Tab') {
        const items = Array.from(wifiUi.layer.querySelectorAll('button:not([disabled]):not([hidden]), input:not([disabled]):not([hidden])'));
        if (!items.length) { e.preventDefault(); return; }
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        items[next].focus();
      }
      return;
    }
    if (discovery.open) {
      if (e.key === 'Escape') { e.preventDefault(); closeDiscovery(true); return; }
      if (e.key === 'Tab') {
        const items = Array.from(discover.layer.querySelectorAll('input:not([disabled]), button:not([disabled]), summary'));
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        if (items[next]) items[next].focus();
      }
      return;
    }
    if (report.open) {
      if (e.key === 'Escape') { e.preventDefault(); closeReport(true); return; }
      if (e.key === 'Tab') {
        const items = Array.from(report.layer.querySelectorAll('button:not([disabled])'));
        if (!items.length) return;
        const i = items.indexOf(document.activeElement);
        const next = e.shiftKey ? (i <= 0 ? items.length - 1 : i - 1) : (i === -1 || i === items.length - 1 ? 0 : i + 1);
        e.preventDefault();
        items[next].focus();
      }
      return;
    }
    if (els.failureLayer.classList.contains('open')) {
      if (e.key === 'Escape') { e.preventDefault(); closeConnectionFailure(true); }
      return;
    }
    if (els.overlay.classList.contains('open')) {
      if (e.key === 'Escape' && !state.fatal) { e.preventDefault(); closeForm(); }
      return;
    }
    if (!state.ready) return;
    const typing = /^(INPUT|TEXTAREA|SELECT)$/.test(e.target.tagName);
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); els.search.focus(); els.search.select(); return; }
    if (typing) {
      if (e.key === 'Escape') { els.search.value = ''; state.query = ''; state.selectedId = null; render(); els.search.blur(); }
      if (e.key === 'Enter' && !e.isComposing) {
        e.preventDefault();
        if (await handleQuick()) return;
        const list = visibleList();
        if (list.length && state.selectedId) connectRecord(list.find(r => r.id === state.selectedId) || list[0]);
      }
      return;
    }
    if (e.key === '/') { e.preventDefault(); els.search.focus(); return; }
    if (e.key.toLowerCase() === 'n' && !e.ctrlKey && !e.metaKey && !e.altKey) { e.preventDefault(); openForm({ mode: 'add' }); return; }
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      const list = visibleList();
      if (!list.length) return;
      e.preventDefault();
      let i = list.findIndex(r => r.id === state.selectedId);
      i = e.key === 'ArrowDown' ? (i + 1 + list.length) % list.length : (i - 1 + list.length) % list.length;
      select(list[i].id, true);
    }
    if (e.key === 'Enter') {
      const list = visibleList();
      const r = list.find(x => x.id === state.selectedId);
      if (r) { e.preventDefault(); connectRecord(r); }
    }
  });

  document.querySelectorAll('[data-language]').forEach(btn => btn.addEventListener('click', () => {
    const next = I18n.normalize(btn.dataset.language);
    if (next === I18n.language) return;
    I18n.setLanguage(next, true);
    updateAppearanceLabels();
    if (state.ready) render();
    renderDiscovery();
    if (wifi.open) renderWifi();
  }));

  (async function init() {
    function markReady() { document.documentElement.dataset.rhReady = '1'; }
    setTheme(loadTheme(), false);
    I18n.init();
    I18n.setLanguage(I18n.language, false);
    updateAppearanceLabels();
    render();
    if (!token) {
      const message = '请关闭此窗口，重新运行 ' + executableName() + ' 打开桌面应用。';
      els.grid.innerHTML = '<div class="empty"><div class="orb">' + icon('globe', 24, 1.8) + '</div><b>正在等待应用会话</b><span>' + esc(message) + '</span></div>';
      showFatal('未找到应用会话令牌', message);
      markReady();
      return;
    }
    try {
      const data = await api('GET', '/api/bootstrap');
      applyPlatform(data);
      state.records = Array.isArray(data.records) ? data.records : [];
      state.ready = true;
      render();
      markReady();
      checkForUpdates().catch(() => {});
      schedulePresence(1200);
    } catch (err) {
      showFatal('无法读取本机连接', err.message);
      markReady();
    }
  })();
})();
