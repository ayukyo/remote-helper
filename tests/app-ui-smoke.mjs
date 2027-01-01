// Real-workspace UI regression: drives the production app/ui files in headless Edge
// over the DevTools Protocol (pipe transport, no ports or npm dependencies).
// The native WebView bridge is replaced with an in-page mock of the backend's JSON contract,
// so this checks UI state transitions and rendered results without opening RDP.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync, mkdirSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const edge = process.env.EDGE_PATH || 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe';
if (!existsSync(edge)) { console.error('SKIP: browser not found at ' + edge + ' (set EDGE_PATH)'); process.exit(0); }
const sleep = ms => new Promise(r => setTimeout(r, ms));
const base = pathToFileURL(path.join(root, 'app', 'ui')).href;
const sshBase = pathToFileURL(path.join(root, 'app', 'ssh')).href;
const TOKEN = 'test-token-4f9a';

// The SSH workspace normally runs in WebView2. Capture its native messages so
// the production page can be tested without opening a real remote session.
function mockWorkspaceHost() {
  const posted = [];
  const listeners = [];
  const host = {
    postMessage(message) { posted.push(typeof message === 'string' ? JSON.parse(message) : message); },
    addEventListener(type, listener) { if (type === 'message') listeners.push(listener); }
  };
  window.__rhWindowMessages = posted;
  window.__rhSendHost = message => {
    for (const listener of listeners) listener({ data: typeof message === 'string' ? message : JSON.stringify(message) });
  };
  Object.defineProperty(window, 'chrome', { value: { webview: host }, configurable: true });
}

// Injected before app.js runs. Keeps only the public record fields the real API returns.
function mockServer(expectedToken, platform = 'windows', options = {}) {
  const isLinux = platform === 'linux';
  const minute = 60000, hour = 60 * minute, day = 24 * hour, now = Date.now();
  const store = {
    nextId: 1, nextJob: 1, jobs: {}, trash: {}, calls: [], statusCalls: [], actionCalls: [], shotDelay: 0, shotFail: null, rebootDelay: 0, rebootFail: null, shotOpenFail: false, sshDelay: 0, sshFail: null, infoDelay: 0, infoFail: null, infoReport: null, diagnoseDelay: 0, diagnoseFail: null, diagnoseReport: null, diagnoseByRecord: null, diagnoseActive: 0, diagnoseMaxActive: 0, exportFail: null, failNext: null, roundTripDelay: 20, opened: [], failOpen: false,
    configDelay: 0, configImportDelay: 0, configFail: null, configImportFail: null, configExportCalls: 0, configImportCalls: 0,
    backupExportDelay: 0, backupRestoreDelay: 0, backupExportCalls: 0, backupRestoreCalls: [], backupRestoreRecords: null,
    statusMap: { ...(options.statusMap || {}) }, failStatuses: !!options.failStatuses,
    update: options.update || 'up_to_date', updateDelay: options.updateDelay || 0, updateCheckFail: !!options.updateCheckFail, updateCompleted: 0,
    releaseFail: !!options.releaseFail, releaseDelay: options.releaseDelay || 0, releaseUrl: options.releaseUrl || '',
    discovery: { devices: [], warnings: [] }, discoveryCalls: 0, failDiscovery: null, discoveryDelay: 0,
    lanCalls: 0, lanDelay: 0, failLan: null, lanDevice: null,
    wifiProbeCalls: 0, wifiConnectCalls: [], wifiDelay: 0, wifiConnectDelay: 0, wifiProbeFail: null, wifiConnectFail: null, wifiResult: null,
    orinWifiProbeCalls: 0, orinWifiConnectCalls: [], orinWifiDelay: 0, orinWifiConnectDelay: 0, orinWifiProbeFail: null, orinWifiConnectFail: null, orinWifiResult: null, orinWifiSnapshot: null,
    wifiSnapshot: { ok: true, changed: false, iface: 'wlan0', state: 'DISCONNECTED', ssid: '', ipv4: '', sshListening: true, sshReachable: false,
      networks: [
        { ssid: 'Lab Board 5G', dbm: -43, signal: 100, security: 'WPA2', saved: false, connected: false, supported: true },
        { ssid: 'Lab Board 2.4G', dbm: -62, signal: 76, security: 'WPA2/WPA3', saved: false, connected: false, supported: true },
        { ssid: 'Guest', dbm: -70, signal: 60, security: 'WPA2', saved: true, connected: false, supported: true }
      ] },
    records: [
      { id: 'seed-orin-nx', alias: 'Orin NX · 工位', host: '192.0.2.47', port: 3389, username: 'demo', group: '开发板', pinned: true, hasPassword: true, lastConnectedAt: now - 8 * minute, createdAt: now - 9 * day },
      { id: 'seed-perception', alias: '感知算法机', host: '192.0.2.82', port: 3389, username: 'ops', group: '实验室', pinned: true, hasPassword: true, lastConnectedAt: now - 3 * hour, createdAt: now - 6 * day },
      { id: 'seed-win-build', alias: 'Windows 构建机', host: '192.0.2.12', port: 3389, username: 'builder', group: '构建机', pinned: false, hasPassword: true, lastConnectedAt: now - 26 * hour, createdAt: now - 12 * day },
      { id: 'seed-agx-eval', alias: 'Orin AGX · 评估', host: '192.0.2.31', port: 3389, username: 'evaluator', group: '开发板', pinned: false, hasPassword: false, lastConnectedAt: now - 3 * day, createdAt: now - 4 * day },
      { id: 'seed-usb-direct', alias: 'USB 直连备份机', host: '203.0.113.1', port: 3389, username: 'demo', group: '直连', pinned: false, hasPassword: true, lastConnectedAt: null, createdAt: now - day },
      ...(options.records || [])
    ]
  };
  if (options.aliases) {
    for (const record of store.records) {
      if (Object.prototype.hasOwnProperty.call(options.aliases, record.id)) record.alias = options.aliases[record.id];
    }
  }
  window.__mock = store;
  const clone = v => JSON.parse(JSON.stringify(v));
  const commandFor = record => {
    if (record.kind === 'adb-vnc') return 'adb -s ' + record.host + ' forward tcp:0 tcp:' + record.port;
    const host = record.host.includes(':') ? '[' + record.host + ']' : record.host;
    return (isLinux ? 'xfreerdp /v:' : 'mstsc /v:') + host + ':' + record.port;
  };
  const reply = (status, payload) => new Promise(resolve => setTimeout(() => resolve({ ok: status >= 200 && status < 300, status, text: () => Promise.resolve(JSON.stringify(payload)) }), store.roundTripDelay));
  const fail = (status, code, message) => reply(status, { ok: false, error: { code: code, message: message } });
  window.fetch = async function (requestUrl, options) {
    const method = (options && options.method) || 'GET';
    const headers = (options && options.headers) || {};
    const rawUrl = String(requestUrl);
    let url = rawUrl;
    try {
      const parsed = new URL(rawUrl, 'https://remote-helper.local/');
      if (parsed.origin !== 'https://api.remote-helper.local') return fail(404, 'WRONG_API_ORIGIN', 'API 必须使用受信任的虚拟源。');
      url = parsed.pathname;
    } catch (e) { return fail(404, 'WRONG_API_ORIGIN', 'API 地址无效。'); }
    let body = null;
    try { body = options && options.body ? JSON.parse(options.body) : null; } catch (e) { body = null; }
    const call = { method, url, requestUrl: rawUrl, body: clone(body), token: headers['X-Remote-Helper-Token'] || '', credentials: options && options.credentials, cache: options && options.cache };
    if (url === '/api/statuses') store.statusCalls.push(call); else store.calls.push(call);
    if (headers['X-Remote-Helper-Token'] !== expectedToken) return fail(401, 'UNAUTHORIZED', '会话令牌无效，请重新运行 RemoteHelper.exe。');
    if (store.failNext && store.failNext.method === method && new RegExp(store.failNext.pattern).test(String(url))) {
      const f = store.failNext; store.failNext = null;
      return fail(f.status || 500, f.code || 'ERROR', f.message || '模拟错误');
    }
    let m;
    m = /^\/api\/records\/([^/]+)\/orin-wifi-(probe|connect)$/.exec(url);
    if (method === 'POST' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      if ((record.kind || 'rdp') !== 'rdp') return fail(409, 'ORIN_WIFI_RDP_ONLY', '通过 NVIDIA USB 配置 Wi‑Fi 仅适用于已保存的 RDP 连接。');
      if (!record.username || !record.hasPassword) return fail(409, 'ORIN_WIFI_LOGIN_UNAVAILABLE', '请先在这台连接中保存用于 USB SSH 的用户名和密码。');
      const snapshot = store.orinWifiSnapshot || store.wifiSnapshot;
      if (m[2] === 'probe') {
        store.orinWifiProbeCalls++;
        if (store.orinWifiDelay) await new Promise(resolve => setTimeout(resolve, store.orinWifiDelay));
        if (store.orinWifiProbeFail) return fail(store.orinWifiProbeFail.status || 502, store.orinWifiProbeFail.code || 'ORIN_WIFI_USB_UNAVAILABLE', store.orinWifiProbeFail.message || '模拟 Orin USB SSH 探测失败。');
        return reply(200, clone(snapshot));
      }
      store.orinWifiConnectCalls.push(clone(body));
      if (store.orinWifiConnectDelay) await new Promise(resolve => setTimeout(resolve, store.orinWifiConnectDelay));
      if (store.orinWifiConnectFail) return fail(store.orinWifiConnectFail.status || 502, store.orinWifiConnectFail.code || 'ORIN_WIFI_FAILED', store.orinWifiConnectFail.message || '模拟 Orin 配网失败。');
      return reply(200, Object.assign({}, clone(snapshot), { ok: true, changed: true, state: 'COMPLETED', ssid: body.ssid, ipv4: '192.168.60.21', sshListening: true, sshReachable: true, networks: [] }, clone(store.orinWifiResult || {})));
    }
    m = /^\/api\/records\/([^/]+)\/wifi-(probe|connect)$/.exec(url);
    if (method === 'POST' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      if (record.kind !== 'adb-vnc') return fail(409, 'WIFI_ADB_ONLY', '通过 USB 配置 Wi‑Fi 仅适用于已保存的 RK ADB 连接。');
      if (m[2] === 'probe') {
        store.wifiProbeCalls++;
        if (store.wifiDelay) await new Promise(resolve => setTimeout(resolve, store.wifiDelay));
        if (store.wifiProbeFail) return fail(store.wifiProbeFail.status || 502, store.wifiProbeFail.code || 'WIFI_ADB_UNAVAILABLE', store.wifiProbeFail.message || '未能读取 RK 的无线状态。');
        return reply(200, clone(store.wifiSnapshot));
      }
      store.wifiConnectCalls.push(clone(body));
      if (store.wifiConnectDelay) await new Promise(resolve => setTimeout(resolve, store.wifiConnectDelay));
      if (store.wifiConnectFail) return fail(store.wifiConnectFail.status || 502, store.wifiConnectFail.code || 'WIFI_AUTH_FAILED', store.wifiConnectFail.message || '无法加入网络，请检查 Wi‑Fi 密码后重试。');
      return reply(200, Object.assign({}, clone(store.wifiSnapshot), { ok: true, changed: true, state: 'COMPLETED', ssid: body.ssid, ipv4: '192.168.50.20', sshListening: true, sshReachable: true, networks: [] }, clone(store.wifiResult || {})));
    }
    m = /^\/api\/records\/([^/]+)\/inspect$/.exec(url);
    if (method === 'POST' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      if (!record.hasPassword) return fail(409, 'MISSING_PASSWORD', '自动准备需要保存设备密码');
      if (store.inspectDelay) await new Promise(resolve => setTimeout(resolve, store.inspectDelay));
      if (store.failInspect) return fail(502, store.failInspect.code || 'SSH_CONNECTION_FAILED', store.failInspect.message || '无法连接设备 SSH。');
      const caps = [
        ['system', 'ok', 'ubuntu 24.04'], ['desktop', 'ok', 'gnome'], ['package', 'ok', '1'], ['control-tool', 'ok', '1'],
        ['tls', 'missing', '0'], ['service-enabled', 'missing', '0'], ['service-active', 'missing', '0'], ['listener', 'missing', '0'],
        ['display', 'ok', ''], ['keyring', 'ok', '']
      ].map(([id, status, value]) => ({ id, status, value }));
      const actions = [
        ['install', false, true], ['keyring', false, true], ['display', false, true],
        ['configure', true, false], ['credentials', true, false], ['start', true, false]
      ].map(([id, selected, requiresSudo]) => ({ id, selected, requiresSudo }));
      return reply(200, { ok: true, report: clone(store.inspectReport || { supported: true, remoteReady: false, ready: false, portReachable: false, capabilities: caps, actions }) });
    }
    m = /^\/api\/records\/([^/]+)\/diagnose$/.exec(url);
    if (method === 'POST' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      const hook = store.diagnoseByRecord && store.diagnoseByRecord[record.id];
      store.diagnoseActive++;
      store.diagnoseMaxActive = Math.max(store.diagnoseMaxActive, store.diagnoseActive);
      try {
        const delay = hook && hook.delay !== undefined ? hook.delay : store.diagnoseDelay;
        if (delay) await new Promise(resolve => setTimeout(resolve, delay));
        const failure = (hook && hook.fail) || store.diagnoseFail;
        if (failure) return await fail(failure.status || 503, failure.code || 'DIAGNOSE_FAILED', failure.message || '诊断服务暂时不可用');
        return await reply(200, { ok: true, report: clone((hook && hook.report) || store.diagnoseReport || {
          recordId: record.id, generatedAt: now, kind: record.kind || 'rdp', summary: 'warning',
          checks: [{ id: 'credentials', status: 'warn' }, { id: 'auto-prepare', status: 'info' }, { id: 'rdp-tcp', status: 'ok' }, { id: 'ssh-tcp', status: 'warn' }],
          history: [
            { at: now - 120000, outcome: 'failure', mode: 'prepare', code: 'LAUNCH_FAILED', stage: 'launch', durationMs: 4200 },
            { at: now - 3600000, outcome: 'success', mode: 'direct', code: '', stage: '', durationMs: 850 }
          ]
        }) });
      } finally {
        store.diagnoseActive--;
      }
    }
    m = /^\/api\/records\/([^/]+)\/diagnostic-export$/.exec(url);
    if (method === 'POST' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      if (store.exportFail) return fail(store.exportFail.status || 500, store.exportFail.code || 'DIAGNOSTIC_EXPORT_FAILED', store.exportFail.message || '无法保存诊断报告');
      const reportPath = 'C:\\Users\\demo\\AppData\\Local\\RemoteHelper\\diagnostics\\diagnostic-20261231-012500-a1b2c3.md';
      return reply(200, { ok: true, path: reportPath, text: '# Remote Helper 连接诊断报告（脱敏）\n\n- 设备别名：O***\n- 目标：192.0.2.*:3389\n- 用户名：d***\n' });
    }
    if (method === 'POST' && url === '/api/diagnostics/open') {
      store.actionCalls.push({ method, url, body: clone(body) });
      return reply(200, { ok: true });
    }
    if (method === 'GET' && url === '/api/bootstrap') return reply(200, {
      ok: true,
      version: '1.12.2',
      ...(isLinux ? { platform: 'linux', engine: 'FreeRDP', credentialVault: '系统密钥库 + AES-256-GCM', defaultUsername: 'nvidia' } : {}),
      records: clone(store.records)
    });
    if (method === 'GET' && url === '/api/config/export') {
      store.configExportCalls++;
      if (store.configDelay) await new Promise(resolve => setTimeout(resolve, store.configDelay));
      if (store.configFail) return fail(store.configFail.status || 500, store.configFail.code || 'EXPORT_FAILED', store.configFail.message || '无法读取无密配置。');
      return reply(200, { ok: true, config: { format: 'remote-helper-config', version: 1, exportedAt: '2026-12-30T22:20:00Z', containsSecrets: false,
        records: store.records.map(r => ({ kind: r.kind || 'rdp', alias: r.alias, host: r.host, port: r.port, username: r.kind === 'adb-vnc' ? '' : (r.username || ''), group: r.group || '未分组', pinned: !!r.pinned })) } });
    }
    if (method === 'POST' && url === '/api/config/import') {
      store.configImportCalls++;
      store.actionCalls.push({ method, url, body: clone(body) });
      if (store.configImportDelay) await new Promise(resolve => setTimeout(resolve, store.configImportDelay));
      if (store.configImportFail) return fail(store.configImportFail.status || 400, store.configImportFail.code || 'INVALID_ARGUMENT', store.configImportFail.message || '第 1 条配置无效：主机地址包含不支持的字符。');
      let config;
      try { config = JSON.parse(body.config); } catch { return fail(400, 'INVALID_ARGUMENT', '配置文本不是有效的 JSON。'); }
      let added = 0, skipped = 0;
      if (!config || config.format !== 'remote-helper-config' || config.version !== 1 || !Array.isArray(config.records)) return fail(400, 'INVALID_ARGUMENT', '这不是受支持的 Remote Helper 无凭据配置（format=remote-helper-config, version=1）。');
      for (const item of config.records) {
        const kind = item.kind === 'adb-vnc' ? 'adb-vnc' : 'rdp';
        const host = String(item.host || '').trim();
        const port = Number(item.port) || (kind === 'adb-vnc' ? 5900 : 3389);
        if (!host || /[\s/]/.test(host) || config.records.length > 500) return fail(400, 'INVALID_ARGUMENT', '配置包含无效的主机地址。');
        if (store.records.some(r => (r.kind || 'rdp') === kind && r.host.toLowerCase() === host.toLowerCase() && r.port === port)) { skipped++; continue; }
        store.records.push({ id: 'imported-' + (store.nextId++), alias: item.alias || host, host, port, kind, username: kind === 'adb-vnc' ? '' : (item.username || ''), group: item.group || '未分组', pinned: !!item.pinned, autoPrepare: false, hasPassword: false, hasSshKey: false, hasSshKeyPassphrase: false, sshJumpHostIds: [], sshForwards: [], lastConnectedAt: null, createdAt: Date.now() });
        added++;
      }
      return reply(200, { ok: true, added, skipped, records: clone(store.records) });
    }
    if (method === 'POST' && url === '/api/backup/export') {
      store.backupExportCalls++;
      if (store.backupExportDelay) await new Promise(resolve => setTimeout(resolve, store.backupExportDelay));
      if (!body || typeof body.passphrase !== 'string') return fail(400, 'INVALID_ARGUMENT', '请输入备份口令。');
      return reply(200, { ok: true, backup: { format: 'remote-helper-backup', version: 1, kdf: 'pbkdf2-sha256', iterations: 600000, cipher: 'aes-256-gcm', salt: 'c2FsdHNhbHRzYWx0c2FsdA==', nonce: 'bm9uY2Vub25jZQ==', ciphertext: 'bW9jay1lbmNyeXB0ZWQtc2VjcmV0' } });
    }
    if (method === 'POST' && url === '/api/backup/restore') {
      store.backupRestoreCalls.push({ confirmed: !!(body && body.confirmed) });
      if (store.backupRestoreDelay) await new Promise(resolve => setTimeout(resolve, store.backupRestoreDelay));
      if (!body || body.passphrase !== 'correct-horse-backup') return fail(400, 'INVALID_ARGUMENT', '无法解密备份：口令不正确，或备份内容不完整、已被修改。');
      let backup;
      try { backup = JSON.parse(body.backup); } catch { return fail(400, 'INVALID_ARGUMENT', '备份文本不是有效的 JSON。'); }
      if (!backup || backup.format !== 'remote-helper-backup' || backup.version !== 1) return fail(400, 'INVALID_ARGUMENT', '这不是受支持的加密凭据备份。');
      const source = store.backupRestoreRecords || [
        { kind: 'rdp', alias: '加密恢复的 Orin', host: '192.0.2.140', port: 3391, username: 'restore', group: 'restored', pinned: false, hasPassword: true },
        { kind: 'rdp', alias: '重复的工位', host: '192.0.2.47', port: 3389, username: 'other', group: '其他', pinned: false, hasPassword: true }
      ];
      const fresh = source.filter(item => !store.records.some(r => (r.kind || 'rdp') === (item.kind || 'rdp') && r.host.toLowerCase() === item.host.toLowerCase() && r.port === item.port));
      const skipped = source.length - fresh.length;
      if (!body.confirmed) return reply(200, { ok: true, confirmed: false, total: source.length, willAdd: fresh.length, added: 0, skipped, records: null });
      for (const item of fresh) store.records.push({ autoPrepare: false, hasSshKey: false, hasSshKeyPassphrase: false, sshJumpHostIds: [], sshForwards: [], lastConnectedAt: null, createdAt: Date.now(), ...clone(item), id: 'restored-' + (store.nextId++) });
      return reply(200, { ok: true, confirmed: true, total: source.length, willAdd: fresh.length, added: fresh.length, skipped, records: clone(store.records) });
    }
    if (method === 'GET' && url === '/api/update-check') {
      if (store.updateDelay) await new Promise(resolve => setTimeout(resolve, store.updateDelay));
      let result;
      if (store.updateCheckFail) result = await fail(503, 'UPDATE_CHECK_FAILED', '更新服务暂时不可用。');
      else if (store.update === 'available') result = await reply(200, { ok: true, status: 'available', currentVersion: '1.12.2', latestVersion: '1.13.0', releaseUrl: 'https://github.com/ayukyo/remote-helper/releases/tag/v1.13.0' });
      else if (store.update === 'invalid-url') result = await reply(200, { ok: true, status: 'available', currentVersion: '1.12.2', latestVersion: '9.9.9', releaseUrl: 'https://example.com/not-a-release' });
      else if (store.update === 'unavailable') result = await reply(200, { ok: true, status: 'unavailable', currentVersion: '1.12.2', latestVersion: null, releaseUrl: null });
      else result = await reply(200, { ok: true, status: 'up_to_date', currentVersion: '1.12.2', latestVersion: '1.12.2', releaseUrl: null });
      store.updateCompleted++;
      return result;
    }
    if (method === 'GET' && url === '/api/statuses') {
      if (store.failStatuses) return fail(503, 'STATUS_UNAVAILABLE', '状态检查暂时不可用');
      return reply(200, { ok: true, intervalSeconds: 60, statuses: store.records.map(r => ({ id: r.id, status: store.statusMap[r.id] || 'online' })) });
    }
    m = /^\/api\/records\/([^/]+)\/device-info$/.exec(url);
    if (method === 'POST' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      if (store.infoDelay) await new Promise(resolve => setTimeout(resolve, store.infoDelay));
      if (store.infoFail) return fail(store.infoFail.status || 502, store.infoFail.code || 'DEVICE_INFO_UNAVAILABLE', store.infoFail.message || '无法读取设备信息（模拟）');
      return reply(200, { ok: true, info: clone(store.infoReport || {
        collectedAt: '2026-12-28T05:30:45.0000000+00:00', transport: 'SSH', kind: record.kind || 'rdp', warnings: [],
        sections: [
          { id: 'identity', items: [{ id: 'model', value: 'Jetson Orin NX Engineering Reference Developer Kit' }, { id: 'board', value: 'Orin NX · p3767-0000' }] },
          { id: 'system', items: [{ id: 'os', value: 'Ubuntu 22.04.4 LTS' }, { id: 'kernel', value: '5.15.148-tegra' }, { id: 'arch', value: 'aarch64' }, { id: 'l4t', value: 'R35 (release), REVISION: 6.0' }, { id: 'hostname', value: 'orin-nx-47' }, { id: 'uptime', value: '1d 01:01:01' }] },
          { id: 'hardware', items: [{ id: 'cpu', value: '8 × ARMv8 Processor rev 1 (v8l)' }, { id: 'memory', value: '15.6 GiB' }, { id: 'storage', value: '45.4 / 113.5 GiB (40%)' }] },
          { id: 'network', items: [{ id: 'ip', value: '192.0.2.47/24' }] },
          { id: 'connection', items: [{ id: 'transport', value: 'SSH' }, { id: 'endpoint', value: 'orbbec@192.0.2.47:22' }] }
        ]
      }) });
    }
    m = /^\/api\/records\/([^/]+)\/ssh-workspace$/.exec(url);
    if (method === 'POST' && m) {
      const id = decodeURIComponent(m[1]);
      const record = store.records.find(r => r.id === id);
      store.actionCalls.push({ method, url, id, action: 'workspace', body: clone(body) });
      if (!record) return fail(404, 'NOT_FOUND', 'No such record');
      if (record.kind === 'adb-vnc') return fail(409, 'SSH_RDP_ONLY', 'SSH workspace is for RDP records');
      if (!record.username || (!record.hasPassword && !record.hasSshKey)) return fail(409, 'SSH_CREDENTIALS_MISSING', 'Saved SSH credentials required');
      if (store.sshDelay) await new Promise(resolve => setTimeout(resolve, store.sshDelay));
      if (store.sshFail) return fail(store.sshFail.status || 502, store.sshFail.code || 'SSH_AUTH_FAILED', store.sshFail.message || 'SSH sign-in failed (mock)');
      return reply(200, { ok: true });
    }
    m = /^\/api\/records\/([^/]+)\/(screenshot|reboot)$/.exec(url);
    if (method === 'POST' && m) {
      const id = decodeURIComponent(m[1]);
      const action = m[2];
      const record = store.records.find(r => r.id === id);
      store.actionCalls.push({ method, url, id, action, body: clone(body) });
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      if (action === 'screenshot') {
        if (store.shotDelay) await new Promise(resolve => setTimeout(resolve, store.shotDelay));
        if (store.shotFail) return fail(store.shotFail.status || 504, store.shotFail.code || 'SCREENSHOT_FAILED', store.shotFail.message || '远端截图失败（模拟）');
        return reply(200, {
          ok: true, path: 'C:\\Users\\demo\\AppData\\Local\\RemoteHelper\\screenshots\\remote-' + id + '.png', bytes: 24576, width: 1920, height: 1080,
          preview: 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='
        });
      }
      if (body?.confirmed !== true) return fail(409, 'REBOOT_CONFIRMATION_REQUIRED', '需要明确确认后才能重启远端设备');
      if (store.rebootDelay) await new Promise(resolve => setTimeout(resolve, store.rebootDelay));
      if (store.rebootFail) return fail(store.rebootFail.status || 504, store.rebootFail.code || 'REBOOT_FAILED', store.rebootFail.message || '重启请求失败（模拟）');
      return reply(200, { ok: true, message: '已发送重启请求' });
    }
    if (method === 'POST' && url === '/api/screenshots/open') {
      store.actionCalls.push({ method, url, body: clone(body) });
      if (store.shotOpenFail) return fail(500, 'OPEN_SCREENSHOT_FAILED', '无法打开截图（模拟）');
      return reply(200, { ok: true });
    }
    if (method === 'POST' && url === '/api/records') {
      const kind = body.kind === 'adb-vnc' ? 'adb-vnc' : 'rdp';
      const rdpScreen = kind === 'rdp' && ['default', '1280x800', '1600x900', '1920x1080', 'fullscreen'].includes(body.rdpScreen) ? body.rdpScreen : 'default';
      const record = { id: 'new-' + (store.nextId++), alias: body.alias || body.host, host: body.host, port: body.port, kind: kind, username: body.username || '', group: body.group || '未分组', pinned: false, autoPrepare: !!body.autoPrepare, rdpScreen: rdpScreen, rdpMultiMonitor: rdpScreen === 'fullscreen' && body.rdpMultiMonitor === true, hasPassword: !!body.password, hasSshKey: !!body.sshPrivateKey, hasSshKeyPassphrase: !!body.sshPrivateKey && !!body.sshKeyPassphrase, sshJumpHostIds: Array.isArray(body.sshJumpHostIds) ? body.sshJumpHostIds.slice() : [], sshForwards: Array.isArray(body.sshForwards) ? clone(body.sshForwards) : [], lastConnectedAt: null, createdAt: Date.now() };
      store.records.push(record);
      return reply(200, { ok: true, record: clone(record) });
    }
    m = /^\/api\/records\/([^/]+)\/connect$/.exec(url);
    if (method === 'POST' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      if (store.failConnect) return fail(500, record.kind === 'adb-vnc' ? 'ADB_FORWARD_FAILED' : 'LAUNCH_FAILED', record.kind === 'adb-vnc' ? '无法建立测试用 ADB 端口转发。' : (isLinux ? 'FreeRDP 启动失败（模拟）。' : 'Windows 远程桌面启动失败（模拟）。'));
      if (record.autoPrepare) {
        const job = { id: 'prepare-' + (store.nextJob++), recordId: record.id, status: 'preparing', message: '正在连接设备并检查环境…', polls: 0 };
        store.jobs[job.id] = job;
        return reply(202, { ok: true, preparing: true, jobId: job.id, record: clone(record) });
      }
      record.lastConnectedAt = Date.now();
      record.useCount = (record.useCount || 0) + 1;
      return reply(200, { ok: true, record: clone(record), command: commandFor(record), target: record.kind === 'adb-vnc' ? record.host : record.host + ':' + record.port });
    }
    m = /^\/api\/prepares\/([^/]+)$/.exec(url);
    if (method === 'GET' && m) {
      const job = store.jobs[decodeURIComponent(m[1])];
      if (!job) return fail(404, 'NOT_FOUND', '没有找到这次环境准备任务');
      const record = store.records.find(r => r.id === job.recordId);
      if (!record) return fail(404, 'NOT_FOUND', '连接记录不存在');
      job.polls++;
      if (store.failPrepare) {
        return reply(200, { ok: true, job: { id: job.id, recordId: job.recordId, status: 'failed', message: '环境准备失败', error: clone(store.failPrepare) } });
      }
      if (job.polls < 2) return reply(200, { ok: true, job: { id: job.id, recordId: job.recordId, status: 'preparing', message: '正在检查并配置远程桌面…' } });
      if (store.failConnectOnLaunch) return reply(200, { ok: true, job: { id: job.id, recordId: job.recordId, status: 'failed', message: '远程桌面启动失败', error: { code: 'LAUNCH_FAILED', message: isLinux ? '环境已就绪，但 FreeRDP 启动失败（模拟）。' : '环境已就绪，但 Windows 远程桌面启动失败（模拟）。' } } });
      record.lastConnectedAt = Date.now();
      record.useCount = (record.useCount || 0) + 1;
      return reply(200, { ok: true, job: { id: job.id, recordId: job.recordId, status: 'succeeded', message: '远程桌面已就绪', launch: { ok: true, record: clone(record), command: commandFor(record) } } });
    }
    m = /^\/api\/records\/([^/]+)\/restore$/.exec(url);
    if (method === 'POST' && m) {
      const id = decodeURIComponent(m[1]);
      if (!store.trash[id]) return fail(404, 'NOTHING_TO_RESTORE', '这条记录已经无法撤销删除。');
      const record = store.trash[id]; delete store.trash[id]; store.records.push(record);
      return reply(200, { ok: true, record: clone(record) });
    }
    m = /^\/api\/records\/([^/]+)$/.exec(url);
    if (method === 'PUT' && m) {
      const record = store.records.find(r => r.id === decodeURIComponent(m[1]));
      if (!record) return fail(404, 'NOT_FOUND', '连接不存在');
      ['alias', 'host', 'port', 'username', 'group', 'pinned', 'autoPrepare'].forEach(k => { if (Object.prototype.hasOwnProperty.call(body, k)) record[k] = body[k]; });
      if (Object.prototype.hasOwnProperty.call(body, 'rdpScreen') && ['default', '1280x800', '1600x900', '1920x1080', 'fullscreen'].includes(body.rdpScreen)) {
        record.rdpScreen = body.rdpScreen;
        record.rdpMultiMonitor = body.rdpScreen === 'fullscreen' && body.rdpMultiMonitor === true;
      }
      if (Array.isArray(body.sshJumpHostIds)) record.sshJumpHostIds = body.sshJumpHostIds.slice();
      if (Array.isArray(body.sshForwards)) record.sshForwards = clone(body.sshForwards);
      if (Object.prototype.hasOwnProperty.call(body, 'password')) record.hasPassword = body.password !== '';
      if (Object.prototype.hasOwnProperty.call(body, 'sshPrivateKey')) {
        record.hasSshKey = body.sshPrivateKey !== '';
        if (record.hasSshKey) record.hasSshKeyPassphrase = !!body.sshKeyPassphrase; else record.hasSshKeyPassphrase = false;
      } else if (Object.prototype.hasOwnProperty.call(body, 'sshKeyPassphrase') && record.hasSshKey) {
        record.hasSshKeyPassphrase = body.sshKeyPassphrase !== '';
      }
      return reply(200, { ok: true, record: clone(record) });
    }
    if (method === 'DELETE' && m) {
      const id = decodeURIComponent(m[1]);
      const i = store.records.findIndex(r => r.id === id);
      if (i === -1) return fail(404, 'NOT_FOUND', '连接不存在');
      store.trash[id] = store.records.splice(i, 1)[0];
      return reply(200, { ok: true });
    }
    if (method === 'POST' && url === '/api/shutdown') { store.stopped = true; return reply(200, { ok: true }); }
    if (method === 'POST' && url === '/api/usb-discovery') {
      store.discoveryCalls++;
      if (store.failDiscovery) return fail(store.failDiscovery.status || 500, store.failDiscovery.code || 'DISCOVERY_FAILED', store.failDiscovery.message || 'USB 设备探索失败，请检查 USB 连接后重试。');
      if (store.discoveryDelay) await new Promise(resolve => setTimeout(resolve, store.discoveryDelay));
      return reply(200, { ok: true, ...clone(store.discovery) });
    }
    if (method === 'POST' && url === '/api/usb-lan-address') {
      store.lanCalls++;
      if (store.lanDelay) await new Promise(resolve => setTimeout(resolve, store.lanDelay));
      if (store.failLan) return fail(store.failLan.status || 502, store.failLan.code || 'USB_LAN_UNAVAILABLE', store.failLan.message || '无法通过 USB 连接设备（模拟）。');
      const device = store.lanDevice || {
        id: 'usb-net:' + body.gateway, transport: 'usb-network', kind: 'rdp', device_type: 'nvidia-usb',
        usbHost: body.gateway, host: '10.9.150.47', address: '10.9.150.47', port: 3389,
        available: true, reachable: true, status: 'ready', suggested_alias: 'NVIDIA USB 设备',
        note: 'wlan0 · 10.9.150.47/24 · 默认路由'
      };
      return reply(200, { ok: true, device: clone(device) });
    }
    if (method === 'POST' && url === '/api/open-project') {
      if (store.failOpen) return fail(500, 'OPEN_FAILED', '无法打开项目主页，请在浏览器中访问 https://github.com/ayukyo/remote-helper。');
      store.opened.push('https://github.com/ayukyo/remote-helper');
      return reply(200, { ok: true, url: 'https://github.com/ayukyo/remote-helper' });
    }
    if (method === 'POST' && url === '/api/open-release') {
      if (store.releaseDelay) await new Promise(resolve => setTimeout(resolve, store.releaseDelay));
      if (store.releaseFail) return fail(500, 'OPEN_RELEASE_FAILED', '无法打开浏览器，请手动访问 Release 页面。');
      const releaseUrl = store.releaseUrl || 'https://github.com/ayukyo/remote-helper/releases/tag/v1.13.0';
      store.opened.push(releaseUrl);
      return reply(200, { ok: true, url: releaseUrl });
    }
    return fail(404, 'NOT_FOUND', '未知路由');
  };
}

// ── Browser + CDP pipe plumbing ───────────────────────────────────────
const profile = mkdtempSync(path.join(tmpdir(), 'rh-app-ui-'));
const env = {};
for (const [k, v] of Object.entries(process.env)) {
  if (/^(no_proxy|http_proxy|https_proxy|all_proxy)$/i.test(k)) continue;
  env[k] = v;
}
env.NO_PROXY = '127.0.0.1,localhost';
let browserLog = '';
const browser = spawn(edge, ['--headless=new', '--remote-debugging-pipe', '--remote-allow-origins=*', '--user-data-dir=' + profile,
  '--no-first-run', '--disable-gpu', '--disable-extensions', '--hide-scrollbars', '--window-size=1440,1000', 'about:blank'], { stdio: ['ignore', 'ignore', 'pipe', 'pipe', 'pipe'], env });
browser.on('error', err => { browserLog += ' [spawn error: ' + err.message + ']'; });
browser.stderr.on('data', d => { browserLog = (browserLog + d).slice(-6000); });
const cmdIn = browser.stdio[3];
const evtOut = browser.stdio[4];
const pipe = { id: 0, pending: new Map(), problems: [], buffer: '' };
browser.on('exit', (code, signal) => {
  for (const p of pipe.pending.values()) p.reject(new Error('browser exited: code=' + code + ' signal=' + signal + ' ' + browserLog.slice(-400)));
  pipe.pending.clear();
});
evtOut.on('data', chunk => {
  pipe.buffer += chunk.toString('utf8');
  let idx;
  while ((idx = pipe.buffer.indexOf('\0')) >= 0) {
    const raw = pipe.buffer.slice(0, idx); pipe.buffer = pipe.buffer.slice(idx + 1);
    if (!raw.trim()) continue;
    let msg; try { msg = JSON.parse(raw); } catch (err) { browserLog += ' [bad CDP frame: ' + raw.slice(0, 120) + ']'; continue; }
    if (msg.id) { const p = pipe.pending.get(msg.id); if (!p) continue; pipe.pending.delete(msg.id); msg.error ? p.reject(new Error(msg.error.message)) : p.resolve(msg.result); continue; }
    if (msg.method === 'Runtime.exceptionThrown') { const d = msg.params.exceptionDetails; pipe.problems.push('uncaught: ' + (d.exception?.description || d.text)); }
    if (msg.method === 'Runtime.consoleAPICalled' && msg.params.type === 'error') { pipe.problems.push('console.error: ' + msg.params.args.map(a => a.value ?? a.description).join(' ')); }
  }
});
function sendPipe(method, params = {}, sessionId) {
  return new Promise((resolve, reject) => {
    const id = ++pipe.id; pipe.pending.set(id, { resolve, reject });
    const msg = { id, method, params }; if (sessionId) msg.sessionId = sessionId;
    cmdIn.write(JSON.stringify(msg) + '\0');
  });
}
class Page {
  constructor(targetId, sessionId) { this.targetId = targetId; this.sessionId = sessionId; }
  send(method, params = {}) { return sendPipe(method, params, this.sessionId); }
  close() { sendPipe('Target.closeTarget', { targetId: this.targetId }).catch(() => {}); }
}
async function ev(c, expression) {
  const r = await c.send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
  if (r.exceptionDetails) throw new Error('evaluate failed: ' + (r.exceptionDetails.exception?.description || r.exceptionDetails.text) + '\n  while: ' + expression.slice(0, 220));
  return r.result.value;
}
const q = s => JSON.stringify(s);
const text = (c, sel) => ev(c, `(document.querySelector(${q(sel)})?.textContent || '').trim()`);
const count = (c, sel) => ev(c, `document.querySelectorAll(${q(sel)}).length`);
const click = (c, sel) => ev(c, `(() => { const el = document.querySelector(${q(sel)}); if (!el) throw new Error('missing click target: ' + ${q(sel)}); if (el.disabled) throw new Error('click target is disabled: ' + ${q(sel)}); el.click(); return true; })()`);
const setInput = (c, sel, value) => ev(c, `(() => { const el = document.querySelector(${q(sel)}); if (!el) throw new Error('missing input: ' + ${q(sel)}); el.focus(); el.value = ${q(value)}; el.dispatchEvent(new Event('input', { bubbles: true })); return el.value; })()`);
const pressOn = (c, sel, key) => ev(c, `(() => { const el = document.querySelector(${q(sel)}); if (!el) throw new Error('missing key target: ' + ${q(sel)}); el.dispatchEvent(new KeyboardEvent('keydown', { key: ${q(key)}, bubbles: true, cancelable: true })); return true; })()`);
async function pressKey(c, key, code, vk, modifiers = 0) {
  await c.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key, code, windowsVirtualKeyCode: vk, nativeVirtualKeyCode: vk, modifiers });
  await c.send('Input.dispatchKeyEvent', { type: 'keyUp', key, code, windowsVirtualKeyCode: vk, nativeVirtualKeyCode: vk, modifiers });
}
const activeId = c => ev(c, 'document.activeElement && document.activeElement.id');
const switchLanguage = async (c, lang) => {
  await click(c, `[data-language="${lang}"]`);
  await waitFor(c, `document.documentElement.lang === ${q(lang === 'en' ? 'en' : 'zh-CN')}`, 'language ' + lang);
  await waitMs(c, 120);
};
const calls = c => ev(c, 'window.__mock.calls');
const mockRecords = c => ev(c, 'window.__mock.records');
const near = (a, b, tolerance = 0.6) => Math.abs(a - b) <= tolerance;
const sidebarControls = c => ev(c, `(() => {
  const rect = el => { const r = el.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height, cy: r.top + r.height / 2 }; };
  const box = document.querySelector('.platform-box');
  return { box: rect(box), langSwitch: rect(box.querySelector('.lang-switch')), langButtons: Array.from(box.querySelectorAll('.lang-switch button')).map(rect),
    themeSwitch: rect(box.querySelector('.theme-switch')), themeButtons: Array.from(box.querySelectorAll('.theme-switch button')).map(rect) };
})()`);
async function waitMs(c, ms) {
  await ev(c, `new Promise(r => setTimeout(r, ${Number(ms)}))`);
}
async function waitFor(c, expr, label, timeout = 5000) {
  const start = Date.now(); let last;
  while (Date.now() - start < timeout) {
    try { last = await ev(c, `Boolean(${expr})`); if (last) return; } catch (e) { last = e.message; }
    await sleep(50);
  }
  throw new Error('timeout waiting for ' + (label || expr) + ' (last=' + last + ')\nproblems: ' + pipe.problems.join('\n'));
}
async function openPage(options = {}) {
  const { token = TOKEN, hash = true, mock = true, platform = 'windows', mockOptions = {}, nativeHost = false } = options;
  const { targetId } = await sendPipe('Target.createTarget', { url: 'about:blank' });
  const { sessionId } = await sendPipe('Target.attachToTarget', { targetId, flatten: true });
  const c = new Page(targetId, sessionId);
  await c.send('Runtime.enable'); await c.send('Page.enable');
  if (mock) await c.send('Page.addScriptToEvaluateOnNewDocument', { source: '(' + mockServer.toString() + ')(' + [TOKEN, platform, mockOptions].map(JSON.stringify).join(',') + ');' });
  if (nativeHost) await c.send('Page.addScriptToEvaluateOnNewDocument', { source: '(' + mockWorkspaceHost.toString() + ')();' });
  await c.send('Page.navigate', { url: base + '/index.html' + (hash && token ? '#token=' + encodeURIComponent(token) : '') });
  let ready = false;
  for (let i = 0; i < 80; i++) { await sleep(100); try { if (await ev(c, 'document.readyState') === 'complete') { ready = true; break; } } catch {} }
  if (!ready) throw new Error('page did not load: ' + base + '/index.html log: ' + browserLog.slice(-500));
  await waitMs(c, 120);
  return c;
}

async function openWorkspacePage() {
  const { targetId } = await sendPipe('Target.createTarget', { url: 'about:blank' });
  const { sessionId } = await sendPipe('Target.attachToTarget', { targetId, flatten: true });
  const c = new Page(targetId, sessionId);
  await c.send('Runtime.enable'); await c.send('Page.enable');
  await c.send('Page.addScriptToEvaluateOnNewDocument', { source: '(' + mockWorkspaceHost.toString() + ')();' });
  await c.send('Page.navigate', { url: sshBase + '/index.html' });
  await waitFor(c, `document.readyState === 'complete' && document.documentElement.dataset.frameless === '1' && Array.isArray(window.__rhWindowMessages)`, 'SSH workspace ready');
  await waitMs(c, 120);
  return c;
}

const results = [];
async function scenario(name, fn) {
  if (process.argv[2] && !name.includes(process.argv[2])) return;
  const problemsBefore = pipe.problems.length;
  let c = null;
  try {
    await fn(async opts => { c = await openPage(opts); return c; });
    const fresh = pipe.problems.slice(problemsBefore);
    if (fresh.length) throw new Error('browser reported problems:\n' + fresh.join('\n'));
    results.push({ name, ok: true });
    console.log('PASS ' + name);
  } catch (err) {
    results.push({ name, ok: false, error: err });
    console.log('FAIL ' + name + '\n  ' + String(err && err.stack || err).split('\n').slice(0, 18).join('\n  '));
  } finally {
    if (c) c.close();
  }
}

async function main() {
  await scenario('启动：令牌认证、卡片/导航/列表计数来自后台，页面保持简洁', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, '5 cards');
    assert.equal(await ev(c, 'location.hash'), '');
    assert.equal(await ev(c, "sessionStorage.getItem('remote-helper.session.token')"), null, '令牌不写入 sessionStorage');
    assert.equal(await ev(c, 'document.documentElement.innerHTML.includes(' + q(TOKEN) + ')'), false, '令牌不出现在页面 DOM');
    assert.equal(await text(c, '#list-count'), '5');
    assert.equal(await text(c, '#list-title'), '全部设备');
    assert.equal(await count(c, '#nav .nav-item'), 6, '全部+置顶+四个已用分组');
    assert.equal(await count(c, '.hero-stat, #date-chip, #platform-foot, #hero-platform, #dlg-eyebrow, .dlg-eyebrow'), 0, '不展示统计栏、日期或英文眉题');
    assert.match(await text(c, '#cache-copy'), /记录与密码仅保存在本机/);
    assert.equal(await count(c, '.hero, .platform-box .cap'), 0, '不展示顶部提示块和“本机客户端”文案');
    assert.equal(await ev(c, "document.body.innerText.includes('想连哪台设备') || document.body.innerText.includes('本机客户端')"), false);
    const call = (await calls(c))[0];
    assert.deepEqual(call, { method: 'GET', url: '/api/bootstrap', requestUrl: 'https://api.remote-helper.local/api/bootstrap', body: null, token: TOKEN, credentials: 'omit', cache: 'no-store' });
    assert.equal(await ev(c, "document.body.innerHTML.includes('demo-only-1')"), false, '公共数据中不应有原型明文密码');
    assert.equal(await count(c, '.seg, #platform-button, .platform-box button:not([data-language]):not([data-theme-choice])'), 0, '侧栏不展示运行平台标识');
    assert.equal(await ev(c, "/Windows|Linux|FreeRDP|mstsc/.test(document.querySelector('.platform-box').innerText)"), false, '平台选择器文字已移除，仅保留语言切换');
    assert.equal(await count(c, '#reset-btn, [data-action="shutdown"]'), 0, '不提供与窗口关闭按钮重复的退出入口');
    assert.deepEqual(await ev(c, "Array.from(document.querySelectorAll('.ghost-foot button')).map(button => button.textContent)"), ['设备总览', '配置迁移', '凭据备份', '关于']);
    assert.equal(await ev(c, "typeof localStorage.getItem"), 'function');
    assert.equal(await ev(c, "Object.keys(localStorage).filter(k => k.startsWith('remote-helper')).length"), 0, '业务数据不写 localStorage');
    assert.equal(await ev(c, "document.querySelector('#grid .card.active')?.dataset.id"), 'seed-orin-nx', '默认选中列表第一项');
  });

  await scenario('外观：iOS 风格圆润外壳与静默胶囊滚动条，滚动时短暂显现', async open => {
    const source = readFileSync(path.join(root, 'app', 'ui', 'index.html'), 'utf8');
    assert.match(source, /::-webkit-scrollbar-thumb\s*\{[^}]*border-radius:\s*999px;[^}]*background-clip:\s*content-box;/s, '滚动条滑块使用无轨道圆胶囊');
    assert.match(source, /\*::-webkit-scrollbar-button,\s*\*::-webkit-scrollbar-corner\s*\{[^}]*display:\s*none;/, '隐藏系统箭头与方块角');
    assert.match(source, /\.rh-scroll-active::-webkit-scrollbar-thumb\s*\{[^}]*rgba\(60,\s*60,\s*67,\s*\.46\)/, '滚动期间显示更清晰的指示条');
    assert.doesNotMatch(source, /\.main\s*\{[^}]*scrollbar-width:\s*thin/, '标准属性不得覆盖 WebKit 胶囊样式');
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'appearance cards');
    const look = await ev(c, `(() => {
      const radius = selector => parseFloat(getComputedStyle(document.querySelector(selector)).borderRadius);
      const main = document.querySelector('.main');
      main.dispatchEvent(new Event('scroll'));
      const active = main.classList.contains('rh-scroll-active');
      const shell = getComputedStyle(document.querySelector('.shell'));
      return { desktop: radius('.shell'), active, radiusValue: radius('.shell'), clip: shell.overflow, borderColor: shell.borderTopColor, borderWidth: shell.borderTopWidth, supports: CSS.supports('selector(::-webkit-scrollbar)') };
    })()`);
    assert.equal(look.supports, true, '内嵌 Chromium 支持胶囊滚动条伪元素');
    assert.ok(look.desktop >= 34, '主工作台四角采用更圆润的 34px 曲率');
    assert.equal(look.active, true, '滚动事件立即显现指示条');
    assert.equal(look.clip, 'hidden', '圆角外壳裁切内部滚动内容');
    assert.equal(look.borderWidth, '1px', '外壳以细线勾边');
    assert.match(look.borderColor, /^rgba?\(99, 144, 255/, '浅色外壳采用更柔和的浅蓝边框，不压过主操作');
    await sleep(1050);
    assert.equal(await ev(c, "document.querySelector('.main').classList.contains('rh-scroll-active')"), false, '停止滚动后指示条静默淡出');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 760, height: 520, deviceScaleFactor: 1, mobile: false });
    await sleep(120);
    const compact = await ev(c, "parseFloat(getComputedStyle(document.querySelector('.shell')).borderRadius)");
    assert.ok(compact >= 26, '窄窗口仍保留圆润四边，不退回直角');
    await c.send('Emulation.clearDeviceMetricsOverride');
  });

  await scenario('外观主题：浅色/深色即时切换、持久化、英文标注与无效偏好回退', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'theme cards');
    const appearance = () => ev(c, `(() => {
      const root = document.documentElement, style = getComputedStyle(root), shell = getComputedStyle(document.querySelector('.shell'));
      const button = choice => { const b = document.querySelector('[data-theme-choice="' + choice + '"]'); return { label: b.innerText.trim(), pressed: b.getAttribute('aria-pressed'), aria: b.getAttribute('aria-label') }; };
      return { theme: root.dataset.theme, stored: localStorage.getItem('remote-helper.theme'), bg: style.getPropertyValue('--bg').trim(), card: style.getPropertyValue('--card').trim(), rebootColor: getComputedStyle(document.querySelector('.card [data-action="reboot"]')).color,
        color: style.color, border: shell.borderTopColor, light: button('light'), dark: button('dark'), group: document.querySelector('.theme-switch').getAttribute('aria-label') };
    })()`);
    let a = await appearance();
    assert.equal(a.theme, 'light', '首次启动默认浅色，不依赖系统主题');
    assert.equal(a.stored, null, '未切换时不写入偏好');
    assert.equal(a.light.pressed, 'true');
    assert.equal(a.dark.pressed, 'false');
    assert.equal(a.light.label, '浅色');
    assert.equal(a.dark.label, '深色');
    assert.equal(a.rebootColor, 'rgb(200, 57, 46)', '浅色主题的重启按钮文字为红色');
    await click(c, '[data-theme-choice="dark"]');
    await sleep(180);
    a = await appearance();
    assert.equal(a.theme, 'dark', '点击深色立即应用到根元素');
    assert.equal(a.stored, 'dark', '用户选择只持久化外观偏好');
    assert.equal(a.dark.pressed, 'true');
    assert.equal(a.bg, '#0c1118');
    assert.equal(a.card, '#1c2634');
    assert.equal(a.rebootColor, 'rgb(255, 143, 130)', '深色主题的重启按钮文字也保持红色');
    assert.equal(a.border, 'rgb(107, 151, 255)', '深色主题同步使用高对比的蓝色外框');
    await click(c, '[data-language="en"]');
    a = await appearance();
    assert.equal(a.light.label, 'Light');
    assert.equal(a.dark.label, 'Dark');
    assert.equal(a.dark.aria, 'Dark theme');
    assert.equal(a.group, 'Appearance theme', '主题按钮随语言切换更新可访问名称');
    const themeUrl = base + '/index.html#token=' + encodeURIComponent(TOKEN);
    await c.send('Page.navigate', { url: themeUrl });
    await sleep(150);
    await waitFor(c, `document.documentElement.dataset.rhReady === '1' && document.querySelectorAll('#grid .card').length === 5`, 'theme reload');
    a = await appearance();
    assert.equal(a.theme, 'dark', '重新载入后保留深色');
    assert.equal(a.dark.label, 'Dark', '重新载入后保留英文');
    await click(c, '[data-theme-choice="light"]');
    a = await appearance();
    assert.equal(a.theme, 'light');
    assert.equal(a.stored, 'light');
    assert.equal(a.border, 'rgb(99, 144, 255)', '切回浅色后恢复柔和的浅蓝外框');
    await click(c, '[data-language="zh"]');
    await ev(c, `localStorage.setItem('remote-helper.theme', 'sepia')`);
    await c.send('Page.navigate', { url: themeUrl });
    await sleep(150);
    await waitFor(c, `document.documentElement.dataset.rhReady === '1' && document.querySelectorAll('#grid .card').length === 5`, 'theme fallback');
    a = await appearance();
    assert.equal(a.theme, 'light', '未知偏好值安全回退到浅色');
    assert.equal(a.light.label, '浅色');
    await ev(c, `localStorage.removeItem('remote-helper.theme'); localStorage.removeItem('remote-helper.language')`);
  });

  await scenario('侧栏底部：语言切换对齐且无平台标识，紧凑顶栏居中', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'layout cards');
    const centered = (outer, inner, tolerance = 1) => {
      assert.ok(near(inner.left - outer.left, outer.right - inner.right, tolerance), '左右留白对称');
      assert.ok(near(inner.top - outer.top, outer.bottom - inner.bottom, tolerance), '上下留白对称');
    };
    let g = await sidebarControls(c);
    assert.ok(near(g.langSwitch.left, g.box.left + 13, 1) && near(g.langSwitch.right, g.box.right - 13, 1), '桌面侧栏语言切换填满卡片内容区');
    assert.ok(g.themeSwitch.top > g.langSwitch.bottom, '外观主题位于语言切换下方');
    assert.ok(near(g.themeSwitch.left, g.box.left + 13, 1) && near(g.themeSwitch.right, g.box.right - 13, 1), '主题切换与语言切换等宽对齐');
    centered(g.box, { left: g.langSwitch.left, right: g.langSwitch.right, top: g.langSwitch.top, bottom: g.themeSwitch.bottom });
    assert.ok(near(g.langButtons[0].width, g.langButtons[1].width), '中英文按钮等宽');
    assert.ok(near(g.themeButtons[0].width, g.themeButtons[1].width), '浅色深色按钮等宽');
    assert.ok(g.langButtons[0].right <= g.langSwitch.right && g.langButtons[1].right <= g.langSwitch.right, '语言按钮不溢出卡片');
    assert.equal(await ev(c, "document.querySelector('.platform-box').scrollWidth <= document.querySelector('.platform-box').clientWidth"), true, '桌面侧栏卡片无横向溢出');

    await c.send('Emulation.setDeviceMetricsOverride', { width: 760, height: 520, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 120);
    g = await sidebarControls(c);
    centered(g.box, { left: g.langSwitch.left, right: g.langSwitch.right, top: g.langSwitch.top, bottom: g.themeSwitch.bottom });
    assert.ok(g.langSwitch.left >= g.box.left && g.langSwitch.right <= g.box.right, '紧凑顶栏语言切换收在底框内');
    assert.ok(near(g.langSwitch.height, 36), '紧凑顶栏保留 36px 语言切换高度');
    assert.equal(await ev(c, 'document.documentElement.scrollWidth <= document.documentElement.clientWidth'), true, '紧凑顶栏无横向滚动');

    await c.send('Emulation.setDeviceMetricsOverride', { width: 900, height: 700, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 120);
    g = await sidebarControls(c);
    assert.ok(near(g.langSwitch.left, g.box.left + 13, 1) && near(g.langSwitch.right, g.box.right - 13, 1), '窄桌面侧栏语言切换同样填满卡片内容区');
    centered(g.box, { left: g.langSwitch.left, right: g.langSwitch.right, top: g.langSwitch.top, bottom: g.themeSwitch.bottom });
    assert.equal(await ev(c, "document.querySelector('.platform-box').scrollWidth <= document.querySelector('.platform-box').clientWidth"), true, '窄桌面侧栏卡片无横向溢出');
  });

  await scenario('卡片名称：中英文短长别名完整显示，工具条不遮挡名称、标签或卡片操作', async open => {
    const aliases = {
      'seed-orin-nx': 'Nano-顺德',
      'seed-perception': '研发中心 Orin NX · 感知算法验证机',
      'seed-win-build': 'this-is-a-very-long-unbroken-device-name-that-must-wrap-without-being-cut-off',
      'seed-agx-eval': 'Jetson AGX Orin / Perception Lab',
      'seed-usb-direct': 'USB 直连备份机（二楼实验室）'
    };
    // 别名来自后台记录，让真实渲染负责编码和后续状态刷新；直接改 DOM
    // 会被定时状态探测的合法重绘覆盖，不能稳定测到界面布局。
    const c = await open({ mockOptions: { aliases } });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5 && Array.from(document.querySelectorAll('#grid .card')).every(card => card.querySelector('.card-alias').textContent === ${JSON.stringify(aliases)}[card.dataset.id])`, 'alias cards');
    for (const width of [1406, 760, 720]) {
      await c.send('Emulation.setDeviceMetricsOverride', { width, height: 903, deviceScaleFactor: 1, mobile: false });
      await waitMs(c, 100);
      for (const lang of ['zh', 'en']) {
        await switchLanguage(c, lang);
        await waitMs(c, 40);
        const layout = await ev(c, `(() => {
          const rect = el => { const r = el.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height }; };
          const apart = (a, b) => a.right <= b.left + 0.6 || b.right <= a.left + 0.6 || a.bottom <= b.top + 0.6 || b.bottom <= a.top + 0.6;
          return { noX: document.documentElement.scrollWidth <= document.documentElement.clientWidth, cards: Array.from(document.querySelectorAll('#grid .card')).map(card => {
            const alias = card.querySelector('.card-alias'), actions = card.querySelector('.card-actions'), tagRow = card.querySelector('.tag-row');
            const range = document.createRange(); range.selectNodeContents(alias);
            const textRects = Array.from(range.getClientRects()).filter(r => r.width > 0 && r.height > 0).map(r => ({ left: r.left, right: r.right, top: r.top, bottom: r.bottom }));
            const a = rect(alias), act = rect(actions), tag = tagRow ? rect(tagRow) : null, addr = rect(card.querySelector('.card-addr')), box = rect(card);
            return { id: card.dataset.id, alias: alias.textContent, textRects, aliasBox: a, aliasActionsApart: apart(a, act), tagActionsApart: !tag || apart(tag, act),
              aliasInsideCard: a.left >= box.left - 0.6 && a.right <= box.right + 0.6 && a.top >= box.top - 0.6 && a.bottom <= box.bottom + 0.6,
              actionsInsideCard: act.left >= box.left - 0.6 && act.right <= box.right + 0.6 && act.bottom <= box.bottom + 0.6,
              headerAboveAddress: a.bottom <= addr.top + 0.6 && act.bottom <= addr.top + 0.6,
              buttons: Array.from(actions.querySelectorAll('button')).map(btn => { const r = rect(btn); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height }; }) };
          }) };
        })()`);
        assert.equal(layout.noX, true, `${width} ${lang}: 工作台无横向滚动`);
        assert.deepEqual(layout.cards.map(card => card.id), Object.keys(aliases), '设备卡片全部可见');
        for (const card of layout.cards) {
          const where = `${width} ${lang} ${card.id}`;
          assert.equal(card.alias, aliases[card.id], where + ': 别名原样完整保留');
          assert.ok(card.textRects.length > 0, where + ': 别名实际渲染');
          assert.ok(card.textRects.every(r => r.left >= card.aliasBox.left - 0.6 && r.right <= card.aliasBox.right + 0.6 && r.top >= card.aliasBox.top - 0.6 && r.bottom <= card.aliasBox.bottom + 0.6), where + ': 别名换行而非截断');
          assert.equal(card.aliasActionsApart, true, where + ': 工具条不遮挡别名');
          assert.equal(card.tagActionsApart, true, where + ': 工具条不遮挡分组标签');
          assert.equal(card.aliasInsideCard && card.actionsInsideCard, true, where + ': 名称与工具条保持在卡片内');
          assert.equal(card.headerAboveAddress, true, where + ': 标题工具条不压住地址行');
          assert.ok(card.buttons.length >= 5 && card.buttons.every(btn => btn.width >= 28 && btn.height >= 28), where + ': 每个卡片操作按钮保持可点击尺寸');
        }
      }
    }
    await switchLanguage(c, 'zh');
  });

  await scenario('设备入口：新建连接下方是连接 USB 设备，右上角不再重复添加或探索', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'entry cards');
    assert.equal(await count(c, '#add-btn'), 0, '右上角添加设备按钮已移除');
    assert.equal(await count(c, '.toolbar > button, .toolbar .add-btn, .toolbar .usb-discover-btn'), 0, '右上工具栏只保留搜索，不再重复放置设备入口');
    assert.equal(await ev(c, "document.querySelector('#new-btn').parentElement.classList.contains('side-actions') && document.querySelector('#new-btn').nextElementSibling.id === 'usb-discover-btn'"), true, '连接 USB 设备紧跟左侧新建连接');
    assert.equal(await ev(c, "document.querySelector('#usb-discover-btn').closest('aside') !== null"), true);
    assert.equal(await text(c, '#new-btn'), '新建连接');
    assert.equal(await text(c, '#usb-discover-btn'), '连接 USB 设备');
    const layout = await ev(c, `(() => {
      const n = document.querySelector('#new-btn').getBoundingClientRect(), u = document.querySelector('#usb-discover-btn').getBoundingClientRect();
      const s = document.querySelector('.side-actions').getBoundingClientRect(), b = document.querySelector('#usb-discover-btn');
      return { nLeft: n.left, nRight: n.right, nBottom: n.bottom, uLeft: u.left, uRight: u.right, uTop: u.top, uBottom: u.bottom, uWidth: u.width,
        gap: u.top - n.bottom, sLeft: s.left, sRight: s.right, uHeight: u.height, iconVisible: !!b.querySelector('svg').getClientRects().length,
        within: u.left >= s.left && u.right <= s.right, hit: b.contains(document.elementFromPoint(u.left + u.width / 2, u.top + u.height / 2)) };
    })()`);
    assert.ok(near(layout.uLeft, layout.nLeft, 1) && near(layout.uRight, layout.nRight, 1), '两个入口等宽且左对齐');
    assert.ok(near(layout.nLeft, layout.sLeft, 1) && near(layout.nRight, layout.sRight, 1), '入口填满左侧边栏内容区');
    assert.ok(layout.gap >= 7 && layout.gap <= 10, '连接 USB 设备紧挨在新建连接下方');
    assert.equal(layout.within, true, '按钮不超出侧栏');
    assert.equal(layout.iconVisible, true, '连接 USB 设备保留图标');
    assert.equal(layout.uHeight >= 36, true, '连接 USB 设备有足够点击高度');
    assert.equal(layout.hit, true, '连接 USB 设备未被遮挡');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 760, height: 520, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 120);
    const compact = await ev(c, `(() => {
      const n = document.querySelector('#new-btn'), u = document.querySelector('#usb-discover-btn');
      const nr = n.getBoundingClientRect(), ur = u.getBoundingClientRect();
      return { newH: nr.height, usbH: ur.height, newW: nr.width, usbW: ur.width,
        bothFit: nr.left >= 0 && ur.right <= innerWidth && nr.top >= 0 && ur.top >= 0,
        noX: document.documentElement.scrollWidth <= document.documentElement.clientWidth,
        newTextNoClip: n.scrollWidth <= n.clientWidth + 1, usbTextNoClip: u.scrollWidth <= u.clientWidth + 1,
        usbInline: getComputedStyle(u.querySelector('span')).display !== 'none', sameRow: Math.abs((nr.top + nr.bottom) / 2 - (ur.top + ur.bottom) / 2) <= 1 };
    })()`);
    assert.ok(compact.newH >= 36 && compact.newH <= 40 && compact.newW >= 90, '紧凑顶栏的新建连接保持单行且不缩成窄条');
    assert.ok(compact.usbH >= 36 && compact.usbH <= 40 && compact.usbW >= 110, '紧凑顶栏的连接 USB 设备保持单行');
    assert.equal(compact.newTextNoClip && compact.usbTextNoClip, true, '紧凑顶栏两个入口的文案均未被裁切');
    assert.equal(compact.bothFit && compact.noX, true, '紧凑顶栏入口均在窗口内且无横向滚动');
    assert.equal(compact.usbInline && compact.sameRow, true, '760px 宽时保留图标和文案并与新建连接同排对齐');
    await c.send('Emulation.clearDeviceMetricsOverride');
    await waitMs(c, 120);
    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelector('#discover-layer').classList.contains('open')`, 'USB entry opens discovery');
    await click(c, '#discover-close');
    await waitFor(c, `!document.querySelector('#discover-layer').classList.contains('open')`, 'discovery closed');
    assert.equal(await activeId(c), 'usb-discover-btn', '关闭后焦点回到左侧入口');
    await switchLanguage(c, 'en');
    assert.equal(await text(c, '#usb-discover-btn'), 'Connect USB device');
    assert.equal(await ev(c, "document.querySelector('#new-btn').nextElementSibling.id === 'usb-discover-btn'"), true, '英文仍保持左侧入口顺序');
    assert.deepEqual(await untranslated(c), [], '新入口英文无遗漏');
    await ev(c, "localStorage.removeItem('remote-helper.language')");
  });

  await scenario('新增：粘贴地址同步字段，保存后连接，卡片增加且无明文密码', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    assert.equal(await text(c, '#dlg-title'), '添加设备');
    assert.equal(await text(c, '#dlg-sub'), '填写设备地址，其他项可选填。');
    assert.equal(await ev(c, "document.querySelector('#f-address').placeholder"), '用户名@192.0.2.47 或 用户名:密码@192.0.2.47', '地址示例使用清晰的用户名占位');
    assert.equal(await text(c, '#pw-hint'), '');
    assert.equal(await text(c, '#primary-label'), '保存并连接');
    await setInput(c, '#f-address', 'demo@192.0.2.47:3400');
    assert.equal(await ev(c, "document.querySelector('#f-user').value"), 'demo');
    assert.equal(await ev(c, "document.querySelector('#f-port').value"), '3400');
    assert.match(await text(c, '#parse-row'), /demo[\s\S]*192\.0\.2\.47[\s\S]*3400/);
    await setInput(c, '#f-alias', '现场演示机');
    await setInput(c, '#f-password', 'demo-secret-42');
    await ev(c, "document.querySelector('#f-clear-password').click()");
    await click(c, '#peek');
    assert.equal(await ev(c, "document.querySelector('#f-password').type"), 'text');
    await click(c, '#peek');
    assert.equal(await ev(c, "document.querySelector('#f-password').type"), 'password');
    await click(c, '#primary-btn');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 6`, 'card added');
    await waitFor(c, `document.querySelector('.toast[data-kind="launch"]') !== null`, 'launch toast');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'dialog closed');
    const log = (await calls(c)).filter(x => x.url !== '/api/update-check');
    assert.deepEqual(log.map(x => x.method + ' ' + x.url), ['GET /api/bootstrap', 'POST /api/records', 'POST /api/records/new-1/connect']);
    const created = log[1].body;
    assert.equal(created.host, '192.0.2.47');
    assert.equal(created.port, 3400);
    assert.equal(created.username, 'demo');
    assert.equal(created.alias, '现场演示机');
    assert.equal(created.password, 'demo-secret-42');
    assert.equal(created.group, '未分组');
    assert.equal(created.autoPrepare, false, '默认不开启自动准备');
    assert.equal((await mockRecords(c))[5].hasPassword, true);
    assert.match(await text(c, '.toast[data-kind="launch"]'), /已启动远程桌面连接[\s\S]*现场演示机[\s\S]*192\.0\.2\.47:3400/);
    assert.equal(await ev(c, "document.querySelector('.toast[data-kind=\"launch\"] .toast-details').open"), false, '启动命令默认收起');
    assert.equal(await ev(c, "document.body.innerText.includes('demo-secret-42')"), false, '页面不显示密码');
    assert.equal(await ev(c, "document.querySelector('#grid').innerText.includes('demo-secret-42')"), false);
    assert.equal(await text(c, '.card[data-id="new-1"] .card-cred, .card[data-id="new-1"] .cred'), '已存密码');
    assert.equal(await text(c, '#list-count'), '6');
    assert.equal(await text(c, '#grid .add-tile b'), '添加设备');
    assert.equal(await count(c, '.card[data-id="new-1"] .tag-row'), 0, '未分组且未开自动准备时不额外占一行');
  });

  await scenario('RK 设备：ADB 序列号保存并连接、默认 5900、编辑锁定类型且不保存凭据', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    assert.equal(await text(c, '#kind-rdp b'), '标准远程桌面', 'RDP 按连接协议命名，不暗示目标系统');
    assert.equal(await text(c, '#kind-rdp small'), 'RDP · 默认 3389');
    assert.equal(await ev(c, "document.querySelector('#kind-rdp').classList.contains('active')"), true, '默认仍是 RDP');
    await click(c, '#kind-adb-vnc');
    assert.equal(await ev(c, "document.querySelector('#kind-adb-vnc').classList.contains('active')"), true);
    assert.equal(await text(c, '#kind-adb-vnc b'), 'RK 远程桌面');
    assert.equal(await text(c, '#kind-adb-vnc small'), 'USB ADB · 内置 VNC');
    assert.equal(await ev(c, "document.querySelector('#kind-rdp').disabled"), false, '新增时可切换类型');
    assert.equal(await text(c, '#f-address-label'), 'ADB 序列号');
    assert.equal(await text(c, '#f-port-label'), 'VNC 端口');
    assert.equal(await ev(c, "document.querySelector('#f-address').placeholder"), '例如 0123456789ABCDEF');
    assert.equal(await ev(c, "document.querySelector('#cred-row').hidden && document.querySelector('#auto-prepare-box').hidden && document.querySelector('#privacy-box').hidden"), true, 'RK 表单隐藏凭据与自动准备');
    assert.match(await text(c, '#kind-hint'), /跟随 RK 端 Weston/);
    await setInput(c, '#f-address', 'rk board');
    await click(c, '#primary-btn');
    await waitFor(c, `document.querySelector('#address-err').classList.contains('show')`, 'serial rejected');
    assert.match(await text(c, '#address-err'), /ADB 序列号包含不支持的字符/);
    assert.equal((await calls(c)).filter(x => x.method === 'POST').length, 0, '非法序列号不发请求');

    await setInput(c, '#f-address', '0123456789ABCDEF');
    await setInput(c, '#f-alias', 'RK 调试板');
    await waitFor(c, `document.querySelector('#parse-row').textContent.includes('0123456789ABCDEF')`, 'serial preview');
    assert.match(await text(c, '#parse-row'), /序列号[\s\S]*0123456789ABCDEF[\s\S]*VNC 端口[\s\S]*5900/);
    await click(c, '#primary-btn');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 6`, 'RK card added');
    await waitFor(c, `document.querySelector('.toast[data-kind="launch"]') !== null`, 'RK launch toast');
    const createdLog = await calls(c);
    const post = createdLog.find(x => x.method === 'POST' && x.url === '/api/records');
    assert.ok(post, '应保存 RK 记录');
    assert.deepEqual(post.body, { alias: 'RK 调试板', host: '0123456789ABCDEF', port: 5900, kind: 'adb-vnc', username: '', password: '', group: '未分组', autoPrepare: false });
    const connect = createdLog.find(x => x.method === 'POST' && x.url === '/api/records/new-1/connect');
    assert.deepEqual(connect.body, { lang: 'zh' }, '连接时仅传语言，不传凭据');
    const created = (await mockRecords(c)).find(r => r.id === 'new-1');
    assert.equal(created.kind, 'adb-vnc');
    assert.equal(created.hasPassword, false);
    assert.equal(created.autoPrepare, false);
    assert.equal(await text(c, '.card[data-id="new-1"] .tag.vnc'), 'RK 设备');
    assert.equal(await text(c, '.card[data-id="new-1"] .card-cred, .card[data-id="new-1"] .cred'), 'VNC 桌面');
    assert.match(await text(c, '.card[data-id="new-1"] .card-meta'), /USB ADB[\s\S]*内置 VNC · 跟随设备分辨率/);
    assert.match(await text(c, '.toast[data-kind="launch"]'), /已打开 RK 远程桌面[\s\S]*内置 VNC 远程桌面已打开；关闭窗口后将自动释放 ADB 端口转发[\s\S]*adb -s 0123456789ABCDEF forward tcp:0 tcp:5900/);
    assert.equal(await ev(c, "document.body.innerText.includes('undefined')"), false, '不渲染缺失字段');

    await waitMs(c, 80);
    await click(c, '[data-action="edit"][data-id="new-1"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit dialog open');
    assert.equal(await ev(c, "document.querySelector('#kind-rdp').disabled && document.querySelector('#kind-adb-vnc').disabled"), true, '编辑时类型不可切换');
    assert.equal(await ev(c, "document.querySelector('#kind-adb-vnc').classList.contains('active')"), true);
    assert.equal(await ev(c, "document.querySelector('#f-address').value"), '0123456789ABCDEF');
    assert.equal(await ev(c, "document.querySelector('#f-port').value"), '5900');
    assert.equal(await ev(c, "document.querySelector('#f-password').value"), '');
    assert.equal(await text(c, '#primary-label'), '保存并连接');
    assert.equal(await text(c, '#save-only'), '仅保存');
    assert.equal(await ev(c, "getComputedStyle(document.querySelector('#save-only')).display !== 'none'"), true, '编辑 RK 时也可以仅保存');
    await setInput(c, '#f-alias', 'RK 板卡');
    await setInput(c, '#f-port', '5901');
    await click(c, '#save-only');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'RK edit saved');
    const savedLog = await calls(c);
    const put = savedLog.find(x => x.method === 'PUT');
    assert.deepEqual(put.body, { alias: 'RK 板卡', host: '0123456789ABCDEF', port: 5901 }, '编辑只提交序列号、端口与别名');
    assert.equal(savedLog.filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, createdLog.filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 'RK 仅保存不得再次连接');
    assert.equal((await mockRecords(c)).find(r => r.id === 'new-1').port, 5901);
    assert.equal(await text(c, '.card[data-id="new-1"] .card-alias'), 'RK 板卡');
  });

  await scenario('新增校验：非法地址与端口在客户端被拦下，不发写入请求', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '#new-btn');
    await setInput(c, '#f-address', 'not an address');
    await click(c, '#primary-btn');
    assert.equal(await ev(c, "document.querySelector('#address-err').classList.contains('show')"), true);
    assert.equal(await ev(c, "document.querySelector('#overlay').classList.contains('open')"), true);
    assert.equal((await calls(c)).filter(x => x.url !== '/api/update-check').length, 1, '校验失败不应发业务 API 请求');
    await setInput(c, '#f-address', '192.0.2.47');
    assert.equal(await ev(c, "document.querySelector('#f-port').value"), '3389', '省略端口自动填默认 3389');
    await setInput(c, '#f-port', '70000');
    await click(c, '#primary-btn');
    assert.match(await text(c, '#form-err'), /1–65535/);
    assert.equal((await calls(c)).filter(x => x.url !== '/api/update-check').length, 1);
    await click(c, '#cancel-btn');
    assert.equal(await ev(c, "document.querySelector('#overlay').classList.contains('open')"), false);
  });

  await scenario('RDP 显示选项：默认兼容、按连接保存，多显示器仅全屏启用，ADB 不提供选项', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    const chooseScreen = value => ev(c, `(() => { const select = document.querySelector('#f-rdp-screen'); select.value = ${q(value)}; select.dispatchEvent(new Event('change', { bubbles: true })); return select.value; })()`);
    const displayState = () => ev(c, `(() => { const box = document.querySelector('#rdp-display-box'), multi = document.querySelector('#f-rdp-multi-monitor'); return { hidden: box.hidden, screen: document.querySelector('#f-rdp-screen').value, disabled: multi.disabled, checked: multi.checked, faded: document.querySelector('#rdp-multi-label').classList.contains('disabled') }; })()`);
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    assert.deepEqual(await displayState(), { hidden: false, screen: 'default', disabled: true, checked: false, faded: true }, '新增默认沿用客户端显示，多显示器未启用');
    await setInput(c, '#f-address', 'orin@192.0.2.27');
    assert.equal(await chooseScreen('1920x1080'), '1920x1080');
    assert.deepEqual(await displayState(), { hidden: false, screen: '1920x1080', disabled: true, checked: false, faded: true }, '固定窗口尺寸不可勾选多显示器');
    await click(c, '#save-only');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'dialog closed after save');
    let created = (await calls(c)).filter(x => x.method === 'POST' && x.url === '/api/records').slice(-1)[0].body;
    assert.equal(created.rdpScreen, '1920x1080');
    assert.equal(created.rdpMultiMonitor, false);

    await click(c, '[data-action="edit"][data-id="new-1"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit dialog open');
    assert.deepEqual(await displayState(), { hidden: false, screen: '1920x1080', disabled: true, checked: false, faded: true }, '编辑恢复已保存的高清窗口模式');
    await chooseScreen('fullscreen');
    assert.deepEqual(await displayState(), { hidden: false, screen: 'fullscreen', disabled: false, checked: false, faded: false }, '全屏后启用多显示器');
    await ev(c, "document.querySelector('#f-rdp-multi-monitor').click()");
    assert.equal(await ev(c, "document.querySelector('#f-rdp-multi-monitor').checked"), true);
    await click(c, '#save-only');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'closed after fullscreen save');
    let put = (await calls(c)).filter(x => x.method === 'PUT').slice(-1)[0].body;
    assert.equal(put.rdpScreen, 'fullscreen');
    assert.equal(put.rdpMultiMonitor, true);

    await click(c, '[data-action="edit"][data-id="new-1"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit dialog reopen');
    assert.deepEqual(await displayState(), { hidden: false, screen: 'fullscreen', disabled: false, checked: true, faded: false }, '编辑保留全屏与全部显示器选项');
    await chooseScreen('1600x900');
    assert.deepEqual(await displayState(), { hidden: false, screen: '1600x900', disabled: true, checked: false, faded: true }, '改回固定尺寸自动取消并禁用多显示器');
    await click(c, '#save-only');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'closed after resized save');
    put = (await calls(c)).filter(x => x.method === 'PUT').slice(-1)[0].body;
    assert.equal(put.rdpScreen, '1600x900');
    assert.equal(put.rdpMultiMonitor, false);

    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'add dialog for ADB');
    await click(c, '#kind-adb-vnc');
    assert.equal((await displayState()).hidden, true, 'RK ADB 不显示 RDP 显示选项');
    await click(c, '#kind-rdp');
    assert.deepEqual(await displayState(), { hidden: false, screen: 'default', disabled: true, checked: false, faded: true }, '切换回标准远程桌面重置显示选项');
    await click(c, '#dlg-close');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'dialog closed');

    await switchLanguage(c, 'en');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'English add dialog');
    assert.equal(await text(c, 'label[for="f-rdp-screen"]'), 'Remote display');
    assert.equal(await text(c, '#rdp-multi-label'), 'Use all monitorsrequires full screen');
    assert.equal(await ev(c, "document.querySelector('#f-rdp-screen option').textContent"), 'Default (follow client)');
    assert.deepEqual(await untranslated(c), [], '显示选项英文完整');
    await click(c, '#dlg-close');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'English dialog closed');
    await ev(c, "localStorage.removeItem('remote-helper.language')");
  });

  await scenario('编辑：留空密码保持原密码，勾选清除才发送空密码', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '[data-action="edit"][data-id="seed-orin-nx"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    assert.equal(await text(c, '#dlg-title'), '编辑连接');
    assert.equal(await ev(c, "document.querySelector('#f-password').value"), '', '编辑不回显密码');
    assert.equal(await ev(c, "document.querySelector('#f-address').value"), 'demo@192.0.2.47:3389');
    assert.equal(await ev(c, "document.querySelector('#clear-pw-row').classList.contains('show')"), true);
    assert.equal(await text(c, '#pw-hint'), '已加密保存');
    assert.equal(await text(c, '#primary-label'), '保存并连接');
    assert.equal(await text(c, '#save-only'), '仅保存');
    assert.equal(await ev(c, "getComputedStyle(document.querySelector('#save-only')).display !== 'none'"), true, '编辑已有连接时也可以仅保存');
    await setInput(c, '#f-alias', 'Orin NX · 新工位');
    await click(c, '#save-only');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'dialog closed after save');
    let log = await calls(c);
    const firstPut = log.find(x => x.method === 'PUT');
    assert.ok(firstPut, '应发出 PUT');
    assert.equal(log.filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 0, '仅保存不得连接或自动准备');
    assert.equal(Object.prototype.hasOwnProperty.call(firstPut.body, 'password'), false, '留空不发 password');
    assert.equal(firstPut.body.alias, 'Orin NX · 新工位');
    assert.equal(firstPut.body.host, '192.0.2.47');
    assert.equal(firstPut.body.autoPrepare, false);
    assert.equal((await mockRecords(c)).find(r => r.id === 'seed-orin-nx').hasPassword, true);
    assert.equal(await text(c, '.card[data-id="seed-orin-nx"] .card-alias'), 'Orin NX · 新工位');
    assert.equal(await text(c, '.toast:not([data-kind]) .toast-title'), '修改已保存');

    await waitMs(c, 80);
    await click(c, '[data-action="edit"][data-id="seed-orin-nx"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open again');
    await ev(c, "document.querySelector('#f-clear-password').click()");
    await click(c, '#save-only');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'dialog closed after clear');
    log = await calls(c);
    const puts = log.filter(x => x.method === 'PUT');
    assert.equal(puts.length, 2);
    assert.equal(puts[1].body.password, '', '勾选清除才发送空密码');
    assert.equal(log.filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 0, '清除密码后仅保存也不得连接');
    assert.equal((await mockRecords(c)).find(r => r.id === 'seed-orin-nx').hasPassword, false);
    assert.match(await text(c, '.card[data-id="seed-orin-nx"] .cred'), /未存密码/);

    const beforeConnect = (await mockRecords(c)).find(r => r.id === 'seed-orin-nx').lastConnectedAt;
    await waitMs(c, 80);
    await click(c, '[data-action="edit"][data-id="seed-orin-nx"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open for save and connect');
    await setInput(c, '#f-alias', 'Orin NX · 修改后连接');
    await click(c, '#primary-btn');
    await waitFor(c, `window.__mock.calls.some(x => x.method === 'POST' && x.url === '/api/records/seed-orin-nx/connect')`, 'edit save and connect requested');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'dialog closed after save and connect');
    log = await calls(c);
    const thirdPutAt = log.findIndex(x => x.method === 'PUT' && x.body.alias === 'Orin NX · 修改后连接');
    const editConnectAt = log.findIndex(x => x.method === 'POST' && x.url === '/api/records/seed-orin-nx/connect');
    assert.ok(thirdPutAt >= 0, '保存并连接应先保存修改');
    assert.ok(editConnectAt > thirdPutAt, '更新成功后才有一次显式连接');
    assert.equal(log.filter(x => x.method === 'PUT').length, 3);
    assert.equal(log.filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 1);
    const connected = (await mockRecords(c)).find(r => r.id === 'seed-orin-nx');
    assert.equal(connected.alias, 'Orin NX · 修改后连接');
    assert.ok(connected.lastConnectedAt > beforeConnect, '显式保存并连接成功后才更新时间');
    assert.match(await text(c, '.toast[data-kind="launch"]'), /Orin NX · 修改后连接/);
  });

  await scenario('SSH 密钥：仅经加密接口保存、英文界面、不回显，支持替换口令与清除', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    const firstKey = '-----BEGIN OPENSSH PRIVATE KEY-----\nui-test-key-first\n-----END OPENSSH PRIVATE KEY-----\n';
    const secondKey = '-----BEGIN OPENSSH PRIVATE KEY-----\nui-test-key-second\n-----END OPENSSH PRIVATE KEY-----\n';
    const selectKey = async text => ev(c, `(() => {
      const transfer = new DataTransfer();
      transfer.items.add(new File([${JSON.stringify(text)}], 'id_test_key', { type: 'text/plain' }));
      const input = document.querySelector('#f-ssh-key');
      input.files = transfer.files;
      input.dispatchEvent(new Event('change', { bubbles: true }));
      return input.files[0].size;
    })()`);
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    await setInput(c, '#f-address', 'orbbec@192.0.2.61');
    assert.equal(await ev(c, `document.querySelector('#ssh-key-box').open`), false, '密钥区默认折叠，不干扰普通密码连接');
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    assert.equal(await ev(c, `document.querySelector('#ssh-key-box').open`), true, '可展开密钥区');
    await setInput(c, '#f-ssh-key-passphrase', 'key phrase');
    await click(c, '#save-only');
    assert.match(await text(c, '#form-err'), /同时选择私钥文件/);
    assert.equal((await calls(c)).filter(x => x.method === 'POST' && x.url === '/api/records').length, 0, '缺少私钥文件时不保存');

    await switchLanguage(c, 'en');
    assert.match(await text(c, '#ssh-key-box > summary'), /SSH key sign-in[\s\S]*Optional/);
    assert.match(await text(c, '#ssh-key-box'), /Private key file[\s\S]*PEM \/ OpenSSH[\s\S]*Key passphrase[\s\S]*Only for encrypted keys/);
    assert.deepEqual(await untranslated(c), [], 'SSH 密钥表单英文无遗漏');
    await switchLanguage(c, 'zh');

    assert.ok(await selectKey(firstKey) > 0);
    await click(c, '#save-only');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'key-only record saved');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 6`, 'card added');
    const post = (await calls(c)).find(x => x.method === 'POST' && x.url === '/api/records');
    assert.equal(post.body.host, '192.0.2.61');
    assert.equal(post.body.username, 'orbbec');
    assert.equal(post.body.password, '', '仅密钥记录不伪造密码');
    assert.equal(post.body.sshPrivateKey, firstKey, '私钥原文只随保存接口发送');
    assert.equal(post.body.sshKeyPassphrase, 'key phrase');
    let record = (await mockRecords(c)).find(r => r.id === 'new-1');
    assert.equal(record.hasSshKey && record.hasSshKeyPassphrase && !record.hasPassword, true);
    assert.equal(await ev(c, `document.body.innerText.includes('BEGIN OPENSSH PRIVATE KEY') || document.body.innerText.includes('key phrase')`), false, '页面不显示私钥或口令');
    assert.equal(await ev(c, `document.querySelector('#f-ssh-key').value === '' && document.querySelector('#f-ssh-key-passphrase').value === ''`), true, '保存关闭后清空文件选择与口令');

    const edit = async () => {
      await click(c, '[data-action="edit"][data-id="new-1"]');
      await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit dialog');
    };
    await edit();
    assert.equal(await ev(c, `document.querySelector('#ssh-key-box').open`), false, '再次编辑时不沿用展开状态');
    assert.match(await text(c, '#ssh-key-hint'), /已加密保存/);
    assert.equal(await ev(c, `document.querySelector('#clear-ssh-key-row').classList.contains('show')`), true);
    assert.equal(await ev(c, `document.querySelector('#f-ssh-key').files.length === 0 && document.querySelector('#f-ssh-key-passphrase').value === ''`), true, '编辑不回显私钥和口令');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'unchanged edit saved');
    let puts = (await calls(c)).filter(x => x.method === 'PUT');
    assert.equal(Object.prototype.hasOwnProperty.call(puts.at(-1).body, 'sshPrivateKey') || Object.prototype.hasOwnProperty.call(puts.at(-1).body, 'sshKeyPassphrase'), false, '未操作密钥时不提交密钥字段');

    await waitMs(c, 80);
    await edit();
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    await setInput(c, '#f-ssh-key-passphrase', 'rotated phrase');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'passphrase updated');
    puts = (await calls(c)).filter(x => x.method === 'PUT');
    assert.deepEqual(puts.at(-1).body.sshKeyPassphrase, 'rotated phrase', '已有的加密私钥可只更新口令');
    assert.equal(Object.prototype.hasOwnProperty.call(puts.at(-1).body, 'sshPrivateKey'), false);
    assert.equal((await mockRecords(c)).find(r => r.id === 'new-1').hasSshKey, true);

    await waitMs(c, 80);
    await edit();
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    await selectKey(secondKey);
    assert.equal(await ev(c, `document.querySelector('#f-ssh-key-passphrase').value`), '', '新私钥不会继承旧口令输入');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'private key replaced');
    puts = (await calls(c)).filter(x => x.method === 'PUT');
    assert.equal(puts.at(-1).body.sshPrivateKey, secondKey, '重新选择文件才替换私钥');
    assert.equal(puts.at(-1).body.sshKeyPassphrase, '', '不填口令会清除旧口令，不错误复用');
    record = (await mockRecords(c)).find(r => r.id === 'new-1');
    assert.equal(record.hasSshKey && !record.hasSshKeyPassphrase, true);

    await waitMs(c, 80);
    await edit();
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    await setInput(c, '#f-ssh-key-passphrase', 'phrase without encrypted key');
    const putsBefore = (await calls(c)).filter(x => x.method === 'PUT').length;
    await click(c, '#save-only');
    assert.match(await text(c, '#form-err'), /未设置口令/);
    assert.equal((await calls(c)).filter(x => x.method === 'PUT').length, putsBefore, '给无口令私钥单独填口令时前端阻止提交');
    await setInput(c, '#f-ssh-key-passphrase', '');
    await ev(c, `document.querySelector('#f-clear-ssh-key').click()`);
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'key cleared');
    puts = (await calls(c)).filter(x => x.method === 'PUT');
    assert.equal(puts.at(-1).body.sshPrivateKey, '', '勾选清除才发送空私钥');
    record = (await mockRecords(c)).find(r => r.id === 'new-1');
    assert.equal(record.hasSshKey || record.hasSshKeyPassphrase, false);
    assert.equal(JSON.stringify(await calls(c)).includes(firstKey.replace(/\n/g, '\\n')), true, '密钥只存在请求体，不写入列表或本地记录对象');
    assert.equal(JSON.stringify(await mockRecords(c)).includes('PRIVATE KEY') || JSON.stringify(await mockRecords(c)).includes('key phrase'), false, '前端状态与公开记录永不保存密钥明文');

    await click(c, '#new-btn');
    await ev(c, `document.querySelector('#kind-adb-vnc').click()`);
    assert.equal(await ev(c, `document.querySelector('#ssh-key-box').hidden`), true, 'RK 连接不显示不适用的 SSH 密钥字段');
    await click(c, '#cancel-btn');
  });

  await scenario('SSH 跳板机：只选可用已存连接，按顺序调整并随记录保存', async open => {
    const c = await open({ platform: 'linux' });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    await setInput(c, '#f-address', 'target@192.0.2.70');
    await setInput(c, '#f-password', 'target-ui-password');
    assert.equal(await ev(c, `document.querySelector('#ssh-jump-box').open`), false, '跳板区默认收起');
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    assert.equal(await ev(c, `document.querySelector('#ssh-jump-box').open`), false, '展开高级登录后跳板区仍默认收起');
    await ev(c, `document.querySelector('#ssh-jump-box > summary').click()`);
    const candidateIds = await ev(c, `Array.from(document.querySelectorAll('#f-ssh-jump-select option')).map(o => o.value)`);
    assert.deepEqual(candidateIds, ['', 'seed-orin-nx', 'seed-perception', 'seed-win-build', 'seed-usb-direct'], '只列出有凭据的其他 RDP 连接');
    assert.match(await text(c, '#f-ssh-jump-select option:last-child'), /USB 直连备份机/);

    await ev(c, `document.querySelector('#f-ssh-jump-select').value = 'seed-orin-nx'; document.querySelector('#add-ssh-jump').click()`);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('#ssh-jump-list .ssh-jump-item')).map(li => li.querySelector('.ssh-jump-name').childNodes[0].nodeValue.trim())`), ['Orin NX · 工位'], '添加第一台跳板机');
    assert.equal(await ev(c, `Array.from(document.querySelectorAll('#f-ssh-jump-select option')).some(o => o.value === 'seed-orin-nx')`), false, '已选跳板机不再出现在候选');
    await ev(c, `document.querySelector('#f-ssh-jump-select').value = 'seed-perception'; document.querySelector('#add-ssh-jump').click()`);
    assert.equal(await ev(c, `document.querySelectorAll('#ssh-jump-list .ssh-jump-item').length`), 2, '可添加第二台跳板机');
    assert.match(await text(c, '#ssh-jump-hint'), /2 台 · 按顺序/);
    await ev(c, `document.querySelector('#ssh-jump-list .ssh-jump-item:first-child button[title="下移跳板机"]').click()`);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('#ssh-jump-list .ssh-jump-name')).map(n => n.childNodes[0].nodeValue.trim())`), ['感知算法机', 'Orin NX · 工位'], '下移按钮调整跳转顺序');
    assert.equal(await ev(c, `document.querySelector('#ssh-jump-list .ssh-jump-item:first-child .ssh-jump-order').textContent`), '1', '顺序编号随调整更新');
    await ev(c, `document.querySelector('#ssh-jump-list .ssh-jump-item:last-child button[title="上移跳板机"]').click()`);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('#ssh-jump-list .ssh-jump-name')).map(n => n.childNodes[0].nodeValue.trim())`), ['Orin NX · 工位', '感知算法机'], '上移按钮调整跳转顺序');
    await switchLanguage(c, 'en');
    assert.match(await text(c, '#ssh-jump-box > summary'), /SSH jump hosts[\s\S]*2 jump hosts · in order/);
    assert.equal(await ev(c, `document.querySelector('#ssh-jump-list .ssh-jump-item:first-child button[title="Move jump host down"]') !== null`), true, '跳板操作在英文界面有可读标题');
    assert.deepEqual(await untranslated(c), [], '跳板机表单英文无遗漏');
    await switchLanguage(c, 'zh');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'record with jump hosts saved');
    const post = (await calls(c)).find(x => x.method === 'POST' && x.url === '/api/records');
    assert.deepEqual(post.body.sshJumpHostIds, ['seed-orin-nx', 'seed-perception'], '按界面顺序只提交跳板机记录标识');
    assert.equal(post.body.password, 'target-ui-password');
    let record = (await mockRecords(c)).find(r => r.id === 'new-1');
    assert.deepEqual(record.sshJumpHostIds, ['seed-orin-nx', 'seed-perception']);

    await waitMs(c, 60);
    await click(c, '[data-action="edit"][data-id="new-1"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit saved jumps');
    assert.equal(await ev(c, `document.querySelector('#ssh-key-box').open || document.querySelector('#ssh-jump-box').open`), false, '再次编辑时跳板区随高级区默认收起');
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('#ssh-jump-list .ssh-jump-name')).map(n => n.childNodes[0].nodeValue.trim())`), ['Orin NX · 工位', '感知算法机'], '编辑时恢复保存的顺序');
    await ev(c, `document.querySelector('#ssh-jump-list .ssh-jump-item:first-child button[title="移除跳板机"]').click()`);
    await ev(c, `document.querySelector('#ssh-jump-list .ssh-jump-item:first-child button[title="移除跳板机"]').click()`);
    assert.equal(await ev(c, `document.querySelectorAll('#ssh-jump-list .ssh-jump-item').length`), 0, '可逐一移除跳板机');
    assert.match(await text(c, '#ssh-jump-hint'), /可选 · 按顺序/);
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'jumps cleared');
    const put = (await calls(c)).filter(x => x.method === 'PUT').at(-1);
    assert.deepEqual(put.body.sshJumpHostIds, [], '清空跳板机时显式提交空列表');
    record = (await mockRecords(c)).find(r => r.id === 'new-1');
    assert.deepEqual(record.sshJumpHostIds, []);
    await click(c, '#new-btn');
    await ev(c, `document.querySelector('#kind-adb-vnc').click()`);
    assert.equal(await ev(c, `document.querySelector('#ssh-jump-box').hidden`), true, 'RK 连接不显示跳板机设置');
    await click(c, '#cancel-btn');
  });

  await scenario('SSH 跳板机：Windows 界面隐藏，编辑旧记录不会误清空或提交顺序', async open => {
    const c = await open({ mockOptions: { records: [
      { id: 'legacy-jumps', alias: '旧跨网记录', host: '192.0.2.71', port: 3389, username: 'ops', group: '实验室',
        pinned: false, hasPassword: true, hasSshKey: false, sshJumpHostIds: ['seed-orin-nx'], lastConnectedAt: null, createdAt: 1 }
    ] } });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 6`, 'cards with legacy jumps');
    await click(c, '#new-btn');
    await ev(c, "document.querySelector('#kind-rdp').click()");
    assert.equal(await ev(c, `document.querySelector('#ssh-jump-box').hidden`), true, 'Windows 不展示尚未支持的跳板机设置');
    await click(c, '#cancel-btn');
    await ev(c, `document.querySelector('[data-action="edit"][data-id="legacy-jumps"]').click()`);
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'legacy record edit open');
    assert.equal(await ev(c, `document.querySelector('#ssh-jump-box').hidden`), true, 'Windows 编辑带历史引用的记录仍隐藏跳板机设置');
    await setInput(c, '#f-alias', '旧跨网记录 · 已修改');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'legacy record saved');
    const put = (await calls(c)).filter(x => x.method === 'PUT').at(-1);
    assert.equal(Object.prototype.hasOwnProperty.call(put.body, 'sshJumpHostIds'), false, 'Windows 保存编辑不提交跳板机字段');
    const record = (await mockRecords(c)).find(r => r.id === 'legacy-jumps');
    assert.deepEqual(record.sshJumpHostIds, ['seed-orin-nx'], '已有跳板机引用不会被 Windows 界面静默清空');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'new Windows record');
    await setInput(c, '#f-address', 'plain@192.0.2.72');
    await setInput(c, '#f-password', 'pw');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'new Windows record saved');
    const post = (await calls(c)).filter(x => x.method === 'POST' && x.url === '/api/records').at(-1);
    assert.equal(Object.prototype.hasOwnProperty.call(post.body, 'sshJumpHostIds'), false, 'Windows 新建记录不提交跳板机字段');
  });

  await scenario('SSH 本地端口转发：Linux 命名模板校验、保存恢复、清空与 Windows 明确隐藏', async open => {
    const c = await open({ platform: 'linux' });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'linux cards');
    await click(c, '#new-btn');
    await setInput(c, '#f-address', 'ops@192.0.2.74');
    await setInput(c, '#f-password', 'pw');
    assert.equal(await ev(c, `document.querySelector('#ssh-key-box').open || document.querySelector('#ssh-forward-box').open`), false, '转发区随高级区默认收起');
    assert.equal(await ev(c, `document.querySelector('#ssh-forward-box').hidden === false && document.querySelector('#ssh-forward-box').closest('#ssh-key-box') !== null`), true, 'Linux 在 SSH 高级区显示转发设置');
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    assert.equal(await ev(c, `document.querySelector('#ssh-forward-box').open`), false, '展开高级区不会自动展开转发设置');
    await ev(c, `document.querySelector('#ssh-forward-box > summary').click()`);
    assert.match(await text(c, '#ssh-forward-hint'), /^可选 · 仅本机$/);
    assert.match(await text(c, '.ssh-forward-details .ssh-key-note'), /127\.0\.0\.1[\s\S]*端口被占用/);

    await click(c, '#add-ssh-forward');
    assert.match(await text(c, '#form-err'), /转发名称/);
    await setInput(c, '#f-ssh-forward-name', 'Web 调试');
    await setInput(c, '#f-ssh-forward-local', '70000');
    await setInput(c, '#f-ssh-forward-host', '127.0.0.1');
    await setInput(c, '#f-ssh-forward-port', '80');
    await click(c, '#add-ssh-forward');
    assert.match(await text(c, '#form-err'), /本机端口.*65535/);
    await setInput(c, '#f-ssh-forward-local', '8080');
    await setInput(c, '#f-ssh-forward-host', ' ');
    await click(c, '#add-ssh-forward');
    assert.match(await text(c, '#form-err'), /目标设备可访问的地址/);
    await setInput(c, '#f-ssh-forward-host', '127.0.0.1');
    await click(c, '#add-ssh-forward');
    assert.equal(await count(c, '#ssh-forward-list .ssh-forward-item'), 1, '合法命名模板添加一条');
    assert.match(await text(c, '#ssh-forward-hint'), /^1 条 · 仅本机$/);
    assert.match(await text(c, '#ssh-forward-list .ssh-forward-name small'), /127\.0\.0\.1:8080 → 127\.0\.0\.1:80/);
    assert.equal(await ev(c, `['f-ssh-forward-name','f-ssh-forward-local','f-ssh-forward-host','f-ssh-forward-port'].every(id => document.getElementById(id).value === '')`), true, '添加后清空录入框');
    assert.equal(await text(c, '#form-err'), '', '添加成功后清除旧错误');

    await setInput(c, '#f-ssh-forward-name', 'web 调试');
    await setInput(c, '#f-ssh-forward-local', '8081');
    await setInput(c, '#f-ssh-forward-host', '127.0.0.1');
    await setInput(c, '#f-ssh-forward-port', '3000');
    await click(c, '#add-ssh-forward');
    assert.match(await text(c, '#form-err'), /名称不能重复/);
    await setInput(c, '#f-ssh-forward-name', '状态页');
    await click(c, '#add-ssh-forward');
    assert.equal(await count(c, '#ssh-forward-list .ssh-forward-item'), 2, '同一模板校验失败后可修正添加');
    await setInput(c, '#f-ssh-forward-name', '另一个规则');
    await setInput(c, '#f-ssh-forward-local', '8080');
    await setInput(c, '#f-ssh-forward-host', 'localhost');
    await setInput(c, '#f-ssh-forward-port', '8081');
    await click(c, '#add-ssh-forward');
    assert.match(await text(c, '#form-err'), /本机端口不能重复/);
    assert.equal(await count(c, '#ssh-forward-list .ssh-forward-item'), 2, '重复本机端口不会加入列表');

    await ev(c, `document.querySelector('#ssh-forward-list .ssh-forward-item:first-child button[title="移除转发"]').click()`);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('#ssh-forward-list .ssh-forward-name')).map(n => n.childNodes[0].nodeValue.trim())`), ['状态页']);
    await setInput(c, '#f-ssh-forward-name', 'Web 调试');
    await setInput(c, '#f-ssh-forward-local', '8080');
    await setInput(c, '#f-ssh-forward-host', '10.0.0.2');
    await setInput(c, '#f-ssh-forward-port', '8000');
    await click(c, '#add-ssh-forward');
    assert.equal(await count(c, '#ssh-forward-list .ssh-forward-item'), 2);

    await switchLanguage(c, 'en');
    assert.match(await text(c, '#ssh-key-heading'), /^SSH keys & forwarding$/);
    assert.match(await text(c, '#ssh-forward-hint'), /^2 rules · loopback only$/);
    assert.match(await text(c, '#ssh-forward-box > summary'), /Local port forwarding/);
    assert.equal(await text(c, '#add-ssh-forward'), 'Add forward');
    assert.equal(await text(c, 'label[for="f-ssh-forward-local"]'), 'Local port');
    assert.match(await text(c, '.ssh-forward-details .ssh-key-note'), /127\.0\.0\.1[\s\S]*ports must be unique/);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('#ssh-forward-list .ssh-forward-name')).map(n => n.childNodes[0].nodeValue.trim())`), ['状态页', 'Web 调试'], '英文界面保留用户命名');
    await switchLanguage(c, 'zh');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'forward templates saved');
    let post = (await calls(c)).filter(x => x.method === 'POST' && x.url === '/api/records').at(-1);
    assert.deepEqual(post.body.sshForwards, [
      { name: '状态页', localPort: 8081, remoteHost: '127.0.0.1', remotePort: 3000 },
      { name: 'Web 调试', localPort: 8080, remoteHost: '10.0.0.2', remotePort: 8000 }
    ], '新增请求只提交规范化模板，不含隐私凭据之外的多余字段');
    assert.equal(await ev(c, `typeof window.__mock.records.find(r => r.id === 'new-1').sshForwards[0].localPort`), 'number', '端口以数值模板保存');

    await click(c, '[data-action="edit"][data-id="new-1"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit forward templates');
    assert.equal(await ev(c, `document.querySelector('#ssh-key-box').open || document.querySelector('#ssh-forward-box').open`), false, '再次编辑时转发区默认收起');
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    await ev(c, `document.querySelector('#ssh-forward-box > summary').click()`);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('#ssh-forward-list .ssh-forward-name small')).map(n => n.textContent.trim())`), ['127.0.0.1:8081 → 127.0.0.1:3000', '127.0.0.1:8080 → 10.0.0.2:8000'], '编辑恢复已保存的模板顺序与目标');
    await ev(c, `document.querySelector('#ssh-forward-list .ssh-forward-item:first-child button[title="移除转发"]').click()`);
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'one forward kept');
    let put = (await calls(c)).filter(x => x.method === 'PUT').at(-1);
    assert.deepEqual(put.body.sshForwards, [{ name: 'Web 调试', localPort: 8080, remoteHost: '10.0.0.2', remotePort: 8000 }], '编辑提交保留的模板');
    assert.deepEqual((await mockRecords(c)).find(r => r.id === 'new-1').sshForwards.map(f => f.name), ['Web 调试']);
    await click(c, '[data-action="edit"][data-id="new-1"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit clear forward templates');
    await ev(c, `document.querySelector('#ssh-key-box > summary').click()`);
    await ev(c, `document.querySelector('#ssh-forward-box > summary').click()`);
    await ev(c, `document.querySelector('#ssh-forward-list .ssh-forward-item:first-child button[title="移除转发"]').click()`);
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'forwards cleared');
    put = (await calls(c)).filter(x => x.method === 'PUT').at(-1);
    assert.deepEqual(put.body.sshForwards, [], '清空转发时显式提交空列表');
    assert.deepEqual((await mockRecords(c)).find(r => r.id === 'new-1').sshForwards, []);

    await click(c, '#new-btn');
    await ev(c, `document.querySelector('#kind-adb-vnc').click()`);
    assert.equal(await ev(c, `document.querySelector('#ssh-forward-box').hidden`), true, 'RK 连接不显示端口转发设置');
    await click(c, '#cancel-btn');
    c.close();

    const w = await open({ platform: 'windows', mockOptions: { records: [
      { id: 'legacy-no-forwards', alias: '旧版无转发', host: '192.0.2.75', port: 3389, username: 'ops', group: '实验室', pinned: false, hasPassword: true, lastConnectedAt: null, createdAt: 1 }
    ] } });
    await waitFor(w, `document.querySelectorAll('#grid .card').length === 6`, 'windows cards');
    await click(w, '[data-action="edit"][data-id="legacy-no-forwards"]');
    await waitFor(w, `document.querySelector('#overlay').classList.contains('open')`, 'legacy edit');
    assert.equal(await ev(w, `document.querySelector('#ssh-jump-box').hidden`), true, 'Windows 仍隐藏跳板机入口');
    assert.equal(await ev(w, `document.querySelector('#ssh-forward-box').hidden`), true, 'Windows 隐藏本地转发入口，不提供不可用的回环监听');
    assert.match(await text(w, '#ssh-key-heading'), /^SSH 密钥登录$/);
    await setInput(w, '#f-alias', '旧版无转发 · 已修改');
    await click(w, '#save-only');
    await waitFor(w, `!document.querySelector('#overlay').classList.contains('open')`, 'legacy saved without touching forwards');
    let legacyPut = (await calls(w)).filter(x => x.method === 'PUT').at(-1);
    assert.equal(Object.prototype.hasOwnProperty.call(legacyPut.body, 'sshForwards'), false, '未编辑转发时不改变旧记录字段');
    assert.equal(Object.prototype.hasOwnProperty.call(legacyPut.body, 'sshJumpHostIds'), false, 'Windows 保存仍不提交跳板机字段');
    await click(w, '#new-btn');
    await setInput(w, '#f-address', 'ops@192.0.2.76');
    await setInput(w, '#f-password', 'pw');
    assert.equal(await ev(w, `document.querySelector('#ssh-forward-box').hidden`), true, 'Windows 新建也隐藏本地转发');
    await click(w, '#save-only');
    await waitFor(w, `!document.querySelector('#overlay').classList.contains('open')`, 'windows record saved');
    post = (await calls(w)).filter(x => x.method === 'POST' && x.url === '/api/records').at(-1);
    assert.equal(Object.prototype.hasOwnProperty.call(post.body, 'sshForwards'), false, 'Windows 新建不提交本地转发设置');
    assert.equal(Object.prototype.hasOwnProperty.call(post.body, 'sshJumpHostIds'), false, 'Windows 仍不提交跳板机设置');
  });

  await scenario('自动准备：保存选项，先校验凭据与端口，再轮询到 RDP 启动成功', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '#new-btn');
    await setInput(c, '#f-address', 'ob@192.0.2.50');
    await ev(c, "document.querySelector('#f-auto-prepare').click()");
    assert.equal(await ev(c, "document.querySelector('#f-auto-prepare').checked"), true);
    await click(c, '#primary-btn');
    assert.match(await text(c, '#form-err'), /需要保存设备密码/);
    assert.equal(await ev(c, "document.querySelector('#overlay').classList.contains('open')"), true);
    assert.equal((await calls(c)).filter(x => x.url !== '/api/update-check').length, 1, '缺密码时不应保存或连接');

    await setInput(c, '#f-password', 'prepare-secret');
    await setInput(c, '#f-port', '3390');
    await click(c, '#primary-btn');
    assert.match(await text(c, '#form-err'), /仅支持默认 RDP 端口 3389/);
    assert.equal((await calls(c)).filter(x => x.url !== '/api/update-check').length, 1, '端口不是 3389 时不应保存');

    await setInput(c, '#f-port', '3389');
    await click(c, '#primary-btn');
    await waitFor(c, `document.querySelector('.toast[data-kind="prepare"]') !== null`, 'prepare progress toast');
    assert.match(await text(c, '.toast[data-kind="prepare"]'), /正在准备远程桌面环境[\s\S]*192\.0\.2\.50:3389/);
    assert.equal(await ev(c, "document.querySelector('#overlay').classList.contains('open')"), false, '保存成功后关闭表单');
    assert.equal(await ev(c, "document.querySelector('.card[data-id=\"new-1\"] [data-action=\"connect\"]').disabled"), true, '准备期间禁用重复连接');
    assert.match(await text(c, '.card[data-id="new-1"] [data-action="connect"]'), /准备中/);
    await waitFor(c, `document.querySelector('.toast[data-kind="prepare"]') === null`, 'prepare toast dismissed', 7000);
    await waitFor(c, `Array.from(document.querySelectorAll('.toast[data-kind="launch"]')).some(t => t.innerText.includes('192.0.2.50:3389'))`, 'launch toast after preparation', 7000);
    const log = await calls(c);
    const post = log.find(x => x.method === 'POST' && x.url === '/api/records');
    assert.equal(post.body.autoPrepare, true);
    assert.equal(post.body.password, 'prepare-secret');
    assert.equal(post.body.port, 3389);
    const connect = log.find(x => x.method === 'POST' && x.url === '/api/records/new-1/connect');
    assert.deepEqual(connect.body, {});
    assert.ok(log.filter(x => x.method === 'GET' && x.url.startsWith('/api/prepares/')).length >= 2, '应轮询准备任务');
    assert.equal(log.some(x => x.method === 'POST' && x.url === '/api/shutdown'), false);
    const created = (await mockRecords(c)).find(r => r.id === 'new-1');
    assert.equal(created.autoPrepare, true);
    assert.ok(created.lastConnectedAt > 0, '准备并启动成功后更新时间');
    assert.equal(await count(c, '.card[data-id="new-1"] .tag-row .tag'), 1, '未分组不显示，只保留有信息量的标签');
    assert.equal(await text(c, '.card[data-id="new-1"] .tag-row'), '自动准备');
    assert.equal(await ev(c, "document.querySelector('.card[data-id=\"new-1\"] [data-action=\"connect\"]').disabled"), false);
    assert.equal(await ev(c, "document.body.innerText.includes('prepare-secret')"), false);
  });

  await scenario('自动准备失败：保留已保存设置，弹窗展示原因与处理建议，不启动 RDP', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '[data-action="edit"][data-id="seed-win-build"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'edit dialog');
    await ev(c, "document.querySelector('#f-auto-prepare').click()");
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'settings saved');
    const put = (await calls(c)).find(x => x.method === 'PUT');
    assert.equal(put.body.autoPrepare, true);
    assert.equal(Object.prototype.hasOwnProperty.call(put.body, 'password'), false, '编辑时保留原密码');

    const before = (await mockRecords(c)).find(r => r.id === 'seed-win-build');
    await ev(c, "window.__mock.failPrepare = { code: 'SSH_AUTH_FAILED', message: 'SSH 登录被设备拒绝（模拟）。' }");
    const btn = '.card[data-id="seed-win-build"] [data-action="connect"]';
    await click(c, btn);
    await waitFor(c, `document.querySelector('#failure-layer').classList.contains('open')`, 'prepare failure dialog', 6000);
    assert.equal(await text(c, '#failure-title'), '环境准备失败');
    assert.match(await text(c, '#failure-context'), /Windows 构建机[\s\S]*builder[\s\S]*192\.0\.2\.12:3389/);
    assert.equal(await text(c, '#failure-reason'), 'SSH 登录被设备拒绝（模拟）。');
    assert.match(await text(c, '#failure-hint'), /检查设备用户名、密码|SSH 登录/);
    assert.match(await text(c, '#failure-code'), /SSH_AUTH_FAILED/);
    await waitFor(c, `document.querySelector('.toast[data-kind="prepare"]') === null`, 'progress toast dismissed');
    assert.equal(await ev(c, `document.querySelector(${q(btn)}).disabled`), false);
    assert.match(await text(c, btn), /连接/);
    const after = (await mockRecords(c)).find(r => r.id === 'seed-win-build');
    assert.equal(after.lastConnectedAt, before.lastConnectedAt, '准备失败不应计为连接成功');
    assert.equal(after.autoPrepare, true, '失败不清除用户保存的自动准备设置');
    assert.equal((await calls(c)).filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 1);
    await click(c, '#failure-close');
    await waitFor(c, `!document.querySelector('#failure-layer').classList.contains('open')`, 'close failure dialog');
    await waitFor(c, `document.activeElement.matches(${q(btn)})`, 'focus returned to connect');
  });

  await scenario('连接：成功才计数；失败用清晰的弹窗显示原因，可关闭或重试', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    const before = await mockRecords(c);
    const agxBefore = before.find(r => r.id === 'seed-agx-eval');
    await click(c, '.card[data-id="seed-agx-eval"] [data-action="connect"]');
    await waitFor(c, `document.querySelector('.toast[data-kind="launch"]') !== null`, 'launch toast');
    let log = await calls(c);
    assert.equal(log.filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 1);
    assert.equal(await ev(c, "document.querySelector('.toast[data-kind=\"launch\"] .toast-sub').textContent"), 'Orin AGX · 评估 · 192.0.2.31:3389');
    assert.match(await text(c, '.toast[data-kind="launch"]'), /未保存密码，请在 Windows 安全提示中输入凭据/);
    assert.equal(await text(c, '.toast[data-kind="launch"] .toast-title'), '已启动远程桌面连接');
    const after = await mockRecords(c);
    assert.ok(after.find(r => r.id === 'seed-agx-eval').lastConnectedAt > (agxBefore.lastConnectedAt || 0), '成功后才更新时间');

    await ev(c, "window.__mock.failConnect = true");
    const buildBefore = (await mockRecords(c)).find(r => r.id === 'seed-win-build');
    await click(c, '.card[data-id="seed-win-build"] [data-action="connect"]');
    await waitFor(c, `document.querySelector('#failure-layer').classList.contains('open')`, 'failure dialog');
    assert.equal(await text(c, '#failure-title'), '连接失败');
    assert.match(await text(c, '#failure-context'), /Windows 构建机[\s\S]*builder[\s\S]*192\.0\.2\.12:3389/);
    assert.match(await text(c, '#failure-reason'), /Windows 远程桌面启动失败（模拟）/);
    assert.match(await text(c, '#failure-code'), /LAUNCH_FAILED/);
    assert.match(await text(c, '#failure-hint'), /mstsc\.exe/);
    assert.equal(await ev(c, "document.querySelector('#failure-layer').getAttribute('aria-hidden')"), 'false');
    assert.equal(await ev(c, "document.body.style.overflow"), 'hidden');
    await waitFor(c, `document.activeElement.id === 'failure-retry'`, 'failure dialog focuses a recovery action');
    assert.equal(await ev(c, "document.body.innerText.includes('builder') && document.querySelector('#failure-layer').innerText.includes('Windows 远程桌面启动失败')"), true);
    const btn = '.card[data-id="seed-win-build"] [data-action="connect"]';
    assert.equal(await ev(c, `document.querySelector(${q(btn)}).disabled`), false, '失败后按钮恢复可点');
    assert.match(await text(c, btn), /连接/);
    await waitMs(c, 80);
    const buildAfter = (await mockRecords(c)).find(r => r.id === 'seed-win-build');
    assert.equal(buildAfter.lastConnectedAt, buildBefore.lastConnectedAt, '失败不计数');
    // Escape closes the modal and returns focus to the card's connect button.
    await pressOn(c, 'body', 'Escape');
    await waitFor(c, `!document.querySelector('#failure-layer').classList.contains('open')`, 'Escape closes failure dialog');
    assert.equal(await ev(c, "document.querySelector('#failure-layer').getAttribute('aria-hidden')"), 'true');
    assert.equal(await ev(c, "document.body.style.overflow"), '');
    await waitFor(c, `document.activeElement.matches('.card[data-id="seed-win-build"] [data-action="connect"]')`, 'focus returned after closing');
    assert.equal((await calls(c)).filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 2, '关闭弹窗不自动重连');

    // Retry while still failing produces a fresh visible reason, without losing the record.
    await click(c, btn);
    await waitFor(c, `document.querySelector('#failure-layer').classList.contains('open')`, 'second failure dialog');
    assert.equal(await text(c, '#failure-reason'), 'Windows 远程桌面启动失败（模拟）。');
    assert.equal((await calls(c)).filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 3, '第二次失败只重试了一次');
    await ev(c, "window.__mock.failConnect = false");
    await click(c, '#failure-retry');
    await waitFor(c, `!document.querySelector('#failure-layer').classList.contains('open')`, 'retry closes failure dialog');
    await waitFor(c, `Array.from(document.querySelectorAll('.toast[data-kind="launch"]')).some(t => t.innerText.includes('Windows 构建机'))`, 'retry launched successfully');
    assert.equal((await calls(c)).filter(x => x.method === 'POST' && x.url.endsWith('/connect')).length, 4, '成功的重试只新增一个连接请求');
    assert.ok((await mockRecords(c)).find(r => r.id === 'seed-win-build').lastConnectedAt >= (buildBefore.lastConnectedAt || 0));
  });

  await scenario('Linux 共用界面：不展示平台标识，说明默认收起，FreeRDP 启动与失败反馈正确', async open => {
    const c = await open({ platform: 'linux' });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    assert.equal(await ev(c, 'document.documentElement.dataset.platform'), 'linux');
    assert.equal(await count(c, '.seg, #platform-button, .platform-box button:not([data-language]):not([data-theme-choice])'), 0, 'Linux 同样不展示运行平台标识');
    assert.equal(await ev(c, "/Windows|Linux|FreeRDP|mstsc/.test(document.querySelector('.platform-box').innerText)"), false, 'Linux 侧栏仅保留语言切换');
    assert.equal(await ev(c, "document.querySelector('#f-user').getAttribute('placeholder')"), '默认 nvidia');
    assert.equal(await count(c, '.hero, .platform-box .cap'), 0, 'Linux 界面同样不展示顶部提示块和“本机客户端”文案');
    assert.equal(await count(c, '.hero-stat, #date-chip, #platform-foot, #hero-platform, #dlg-eyebrow'), 0);
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    assert.equal(await text(c, '#dlg-title'), '添加设备');
    assert.equal(await text(c, '#dlg-sub'), '填写设备地址，其他项可选填。');
    assert.equal(await count(c, '.auto-prepare details, .privacy details'), 2);
    assert.equal(await ev(c, "Array.from(document.querySelectorAll('.auto-prepare details, .privacy details')).every(d => !d.open)"), true, '支持范围与密码说明默认收起');
    assert.equal(await text(c, '.auto-prepare details > summary'), '支持范围与注意事项');
    assert.equal(await text(c, '.privacy details > summary'), '密码与权限说明');
    assert.match(await text(c, '#auto-prepare-copy'), /Ubuntu 22\.04 \/ 24\.04[\s\S]*GNOME[\s\S]*Jetson Orin NX \/ Nano 无屏/);
    assert.match(await text(c, '#privacy-copy'), /系统密钥库 \+ AES-256-GCM加密在本机私有数据目录/);
    assert.doesNotMatch(await text(c, '#privacy-copy'), /AES-256-GCM以 AES-256-GCM|Windows DPAPI/);
    assert.match(await text(c, '#privacy-copy'), /FreeRDP[\s\S]*不出现在命令行中/);
    assert.match(await text(c, '#privacy-copy'), /\/etc\/gnome-rdp\/keyring-password/);
    await click(c, '.auto-prepare details > summary');
    assert.equal(await ev(c, "document.querySelector('.auto-prepare .policy-detail').open"), true);
    await click(c, '.privacy details > summary');
    assert.equal(await ev(c, "document.querySelector('.privacy details').open"), true);
    await click(c, '#dlg-close');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'dialog closed');

    await click(c, '.card[data-id="seed-agx-eval"] [data-action="connect"]');
    await waitFor(c, `document.querySelector('.toast[data-kind="launch"]') !== null`, 'Linux launch toast');
    assert.equal(await text(c, '.toast[data-kind="launch"] .toast-title'), '已启动远程桌面连接');
    assert.match(await text(c, '.toast[data-kind="launch"]'), /未保存密码，请在 FreeRDP 登录窗口中输入凭据/);
    assert.equal(await ev(c, "document.querySelector('.toast[data-kind=\"launch\"] .toast-details').open"), false, '启动命令默认收起');
    assert.equal(await text(c, '.toast[data-kind="launch"] .toast-details > summary'), '启动命令');
    assert.equal(await text(c, '.toast[data-kind="launch"] .toast-cmd code'), 'xfreerdp /v:192.0.2.31:3389');
    await click(c, '.toast[data-kind="launch"] .toast-details > summary');
    assert.equal(await ev(c, "document.querySelector('.toast[data-kind=\"launch\"] .toast-details').open"), true);

    await ev(c, 'window.__mock.failConnect = true');
    await click(c, '.card[data-id="seed-win-build"] [data-action="connect"]');
    await waitFor(c, `document.querySelector('#failure-layer').classList.contains('open')`, 'Linux failure dialog');
    assert.equal(await text(c, '#failure-title'), '连接失败');
    assert.equal(await text(c, '#failure-reason'), 'FreeRDP 启动失败（模拟）。');
    assert.match(await text(c, '#failure-hint'), /已安装 FreeRDP[\s\S]*freerdp\.log/);
    assert.doesNotMatch(await text(c, '#failure-hint'), /mstsc\.exe/);
  });

  await scenario('置顶与分组筛选、搜索、快捷键', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '.card[data-id="seed-win-build"] [data-action="pin"]');
    await waitFor(c, `document.querySelector('.card[data-id="seed-win-build"] button[data-action="pin"]').getAttribute('aria-pressed') === 'true'`, 'pinned state updated');
    assert.equal(await ev(c, "document.querySelector('.card[data-id=\"seed-win-build\"] button[data-action=\"pin\"]').getAttribute('aria-pressed')"), 'true');
    await setInput(c, '#search', '构建');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 1`, 'one search result');
    assert.equal(await text(c, '#list-title'), '搜索结果');
    assert.equal(await text(c, '#list-count'), '1');
    await click(c, '#clear-btn');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'search cleared');
    await click(c, '#nav .nav-item[data-type="pinned"]');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 3`, 'pinned filter');
    assert.equal(await text(c, '#list-title'), '置顶常用');
    assert.equal(await text(c, '#list-count'), '3');
    await click(c, '#nav .nav-item[data-type="group"][data-value="开发板"]');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 2`, 'group filter');
    assert.equal(await text(c, '#list-title'), '开发板');
    await pressOn(c, 'body', 'Escape');
    // Ctrl+K from the page focuses search; a slash does too.
    await ev(c, "document.body.focus(); document.dispatchEvent(new KeyboardEvent('keydown', { key: '/', bubbles: true, cancelable: true }))");
    assert.equal(await ev(c, 'document.activeElement.id'), 'search');
    await ev(c, "document.querySelector('#search').blur(); document.body.focus(); document.dispatchEvent(new KeyboardEvent('keydown', { key: 'n', bubbles: true, cancelable: true }))");
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'N opens dialog');
    await ev(c, "document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))");
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open') === false`, 'Escape closes dialog');
  });

  await scenario('粘贴即识别：已有设备回车直连；新设备带密码直接保存并连接', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await setInput(c, '#search', 'demo@192.0.2.47');
    await waitFor(c, `document.querySelector('#quick-action') !== null`, 'quick action');
    assert.match(await text(c, '#quick-action'), /已有记录[\s\S]*Orin NX · 工位[\s\S]*回车连接/);
    await pressOn(c, '#search', 'Enter');
    await waitFor(c, `window.__mock.calls.some(x => x.method === 'POST' && x.url === '/api/records/seed-orin-nx/connect')`, 'existing connected');
    await waitFor(c, `document.querySelector('#search').value === ''`, 'search cleared after quick action');
    const log = await calls(c);
    assert.equal(log.some(x => x.method === 'POST' && x.url === '/api/records'), false, '已有记录不重复新增');
    assert.equal(await count(c, '#grid .card'), 5);

    await setInput(c, '#search', '198.51.100.8:3390');
    await waitFor(c, `document.querySelector('#quick-action') !== null`, 'new quick action');
    assert.match(await text(c, '#quick-action'), /新设备[\s\S]*198\.51\.100\.8:3390[\s\S]*回车完善信息/);
    await pressOn(c, '#search', 'Enter');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'prefilled dialog');
    assert.equal(await ev(c, "document.querySelector('#f-address').value"), '198.51.100.8:3390');
    assert.equal(await ev(c, "document.querySelector('#f-port').value"), '3390');
    await click(c, '#cancel-btn');

    await setInput(c, '#search', 'ob:Pass-99@198.51.100.9:3401');
    await waitFor(c, `document.querySelector('#quick-action') !== null`, 'new quick action with password');
    assert.match(await text(c, '#quick-action'), /新设备[\s\S]*ob → 198\.51\.100\.9:3401[\s\S]*存入本机并连接/);
    await pressOn(c, '#search', 'Enter');
    await waitFor(c, `window.__mock.records.some(r => r.host === '198.51.100.9')`, 'record created from quick');
    await waitFor(c, `window.__mock.calls.some(x => x.method === 'POST' && /\\/api\\/records\\/new-1\\/connect$/.test(x.url))`, 'quick-created connected');
    const created = (await mockRecords(c)).find(r => r.host === '198.51.100.9');
    assert.equal(created.username, 'ob');
    assert.equal(created.port, 3401);
    assert.equal(created.hasPassword, true);
    const post = (await calls(c)).find(x => x.method === 'POST' && x.url === '/api/records');
    assert.equal(post.body.password, 'Pass-99');
    assert.equal(await ev(c, "document.body.innerText.includes('Pass-99')"), false);
  });

  await scenario('删除后撤销：记录回到列表并恢复选中；再次删除则撤销失效', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await click(c, '.card[data-id="seed-usb-direct"] [data-action="delete"]');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 4`, 'card removed');
    await waitFor(c, `document.querySelector('[data-undo]') !== null`, 'undo toast');
    assert.match(await text(c, '[data-undo]'), /撤销/);
    assert.equal(await text(c, '#list-count'), '4');
    await click(c, '[data-undo]');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'record restored');
    await waitFor(c, `document.querySelector('[data-undo]') === null`, 'undo toast dismissed');
    assert.equal(await ev(c, "document.querySelector('#grid .card.active')?.dataset.id"), 'seed-usb-direct', '恢复后选中被撤销项');
    assert.equal(await text(c, '#list-count'), '5');
    let log = await calls(c);
    assert.deepEqual(log.filter(x => x.method === 'DELETE' || x.url.endsWith('/restore')).map(x => x.method + ' ' + x.url),
      ['DELETE /api/records/seed-usb-direct', 'POST /api/records/seed-usb-direct/restore']);
  });

  await scenario('服务端错误：DELETE 失败保留卡片并显示可操作提示', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await ev(c, "window.__mock.failNext = { method: 'DELETE', pattern: 'seed-agx-eval$', status: 500, code: 'STORE_WRITE_FAILED', message: '无法写入连接库（模拟）。' }");
    await click(c, '.card[data-id="seed-agx-eval"] [data-action="delete"]');
    await waitFor(c, `Array.from(document.querySelectorAll('.toast')).some(t => t.innerText.includes('删除失败'))`, 'delete failure toast');
    const msg = await ev(c, `Array.from(document.querySelectorAll('.toast')).find(t => t.innerText.includes('删除失败')).innerText`);
    assert.match(msg, /无法写入连接库（模拟）/);
    assert.equal(await count(c, '#grid .card'), 5, '失败的删除不丢卡片');
    assert.equal(await text(c, '#list-count'), '5');
    assert.equal(await ev(c, "document.querySelector('.card[data-id=\"seed-agx-eval\"]') !== null"), true);
  });

  await scenario('会话保护：无令牌或令牌被拒时给出修复提示，不展示数据', async open => {
    let c = await open({ token: '', hash: false });
    await waitFor(c, `document.querySelector('#fatal-dialog') !== null`, 'fatal dialog without token');
    assert.equal(await text(c, '#fatal-title'), '未找到应用会话令牌');
    assert.match(await text(c, '#fatal-dialog'), /RemoteHelper\.exe/);
    assert.equal(await ev(c, 'window.__mock.calls.length'), 0, '无令牌不调用后台');
    c.close();
    c = await open({ token: 'wrong-token' });
    await waitFor(c, `document.querySelector('#fatal-dialog') !== null`, 'fatal dialog unauthorized');
    assert.equal(await text(c, '#fatal-title'), '无法读取本机连接');
    assert.match(await text(c, '#fatal-dialog'), /会话令牌无效/);
    assert.equal(await count(c, '#grid .card'), 0, '认证失败不显示任何数据');
    assert.equal(await ev(c, "document.querySelector('#form').style.display"), 'none');
  });

  await scenario('USB 探索：展示 RK3576、Orin USB、已有卡片及不可用设备，预填创建不自动连接', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    const discovery = {
      devices: [
        { id: 'adb:0123456789ABCDEF', transport: 'adb', kind: 'adb-vnc', device_type: 'rk3576', host: '0123456789ABCDEF', address: '0123456789ABCDEF', port: 5900, available: true, status: 'ready', reachable: true, suggested_alias: 'RK 设备', note: 'rk3576-evb · RK3576' },
        { id: 'usb-net:192.168.55.1', transport: 'usb-network', kind: 'rdp', device_type: 'orin-usb', host: '192.168.55.1', address: '192.168.55.1', port: 3389, available: true, status: 'rdp-unreachable', reachable: false, suggested_alias: 'Orin USB', note: 'nvidia usb rndis' },
        { id: 'usb-net:192.0.2.47', transport: 'usb-network', kind: 'rdp', device_type: 'orin-usb', host: '192.0.2.47', address: '192.0.2.47', port: 3389, available: true, status: 'ready', reachable: true, suggested_alias: 'Orin USB', note: 'nvidia usb rndis', duplicateOf: { id: 'seed-orin-nx', alias: 'Orin NX · 工位', host: '192.0.2.47', port: 3389 } },
        { id: 'adb:rock3a', transport: 'adb', kind: 'adb-vnc', device_type: 'rk-other', host: 'rock3a', address: 'rock3a', port: 5900, available: false, status: 'unsupported', reachable: true, suggested_alias: 'RK 设备', note: 'rock3a · RK3568' },
        { id: 'adb:pending', transport: 'adb', kind: 'adb-vnc', device_type: 'adb-pending', host: 'pending', address: 'pending', port: 5900, available: false, status: 'unauthorized', reachable: false, suggested_alias: '', note: '' }
      ],
      warnings: [
        { code: 'USB_NETWORK_NO_ADDRESS', message: 'USB 网络接口 usb0 尚无可用设备地址。' },
        { code: 'ADB_UNAVAILABLE', message: 'adb server version mismatch (raw diagnostic)' }
      ]
    };
    await ev(c, 'window.__mock.discovery = ' + JSON.stringify(discovery) + '; window.__mock.discoveryDelay = 120; true');
    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelector('#discover-layer').classList.contains('open')`, 'discovery open');
    assert.equal(await activeId(c), 'discover-close', '打开探索后焦点先落在关闭按钮');
    assert.equal(await ev(c, "document.querySelector('#discover-rescan').disabled"), true, '扫描中禁用重新扫描');
    assert.equal(await count(c, '#discover-body .discover-spinner'), 1, '扫描中显示进度');
    await waitFor(c, `document.querySelectorAll('#discover-body .discover-item').length === 5`, 'five discovery rows');
    assert.equal(await ev(c, "document.querySelector('#discover-rescan').disabled"), false);
    const badges = await ev(c, "Array.from(document.querySelectorAll('.discover-item .discover-badge')).map(x => x.textContent.trim())");
    assert.deepEqual(badges, ['可创建', '可先保存', '已有卡片', '不自动创建', '等待授权']);
    const actions = await ev(c, "Array.from(document.querySelectorAll('.discover-item')).map(x => { const b = x.querySelector('[data-discovery-action]'); return b ? b.dataset.discoveryAction : ''; })");
    assert.deepEqual(actions, ['create', 'create', 'existing', '', '']);
    assert.equal(await ev(c, "document.querySelector('.discover-item.duplicate .discover-hint').textContent.includes('Orin NX · 工位')"), true, '已有卡片提示显示原别名');
    assert.equal(await text(c, '.discover-warnings summary'), '部分 USB 信息未能读取');
    assert.equal(await count(c, '.discover-warnings ul li'), 2);
    assert.equal(await ev(c, "document.querySelector('.discover-warnings').textContent.includes('raw diagnostic')"), true, '保留可诊断的原始错误');
    const firstDiscoveryCall = (await calls(c)).filter(x => x.url === '/api/usb-discovery').pop();
    assert.equal(firstDiscoveryCall.method, 'POST'); assert.equal(firstDiscoveryCall.token, TOKEN);
    assert.equal((await ev(c, 'window.__mock.discoveryCalls')), 1);
    assert.equal((await ev(c, 'window.__mock.records.length')), 5, '扫描和展示不改写记录');

    await click(c, '.discover-item.duplicate [data-discovery-action="existing"]');
    await waitFor(c, `!document.querySelector('#discover-layer').classList.contains('open')`, 'existing card located');
    assert.equal(await ev(c, "document.activeElement.matches('.card[data-id=\"seed-orin-nx\"]')"), true, '定位已有卡片并聚焦');
    assert.equal(await ev(c, 'document.body.style.overflow'), '', '关闭探索恢复滚动');
    assert.equal(await ev(c, "document.querySelectorAll('#grid .card').length"), 5, '已有卡片不重复创建');
    assert.equal(await ev(c, "window.__mock.records.some(r => r.host === '192.168.55.1')"), false, '仅查看不保存设备');

    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelectorAll('#discover-body .discover-item').length === 5`, 'second scan');
    await click(c, '.discover-item [data-candidate-index="0"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'prefilled form open');
    assert.equal(await ev(c, "document.querySelector('#discover-layer').classList.contains('open')"), false, '预填时关闭探索');
    assert.equal(await ev(c, "document.querySelector('#f-address').value"), '0123456789ABCDEF');
    assert.equal(await ev(c, "document.querySelector('#f-port').value"), '', '默认 VNC 端口留空，沿用设备默认 5900');
    assert.match(await text(c, '#parse-row'), /VNC 端口\s*5900/, '预填预览使用默认 5900');
    assert.equal(await ev(c, "document.querySelector('#f-alias').value"), 'RK 设备');
    assert.equal(await ev(c, "document.querySelector('#kind-switch .kind-btn.active').dataset.kind"), 'adb-vnc');
    assert.equal(await ev(c, "window.__mock.records.length"), 5, '预填后尚未保存或连接');
    assert.equal((await calls(c)).some(x => /\/connect$/.test(x.url)), false, '预填不会自动连接');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'prefilled card saved');
    const created = (await calls(c)).filter(x => x.url === '/api/records' && x.method === 'POST').pop();
    assert.deepEqual(created.body, { kind: 'adb-vnc', host: '0123456789ABCDEF', port: 5900, alias: 'RK 设备', username: '', password: '', group: '未分组', autoPrepare: false });
    assert.equal(await ev(c, 'window.__mock.records.length'), 6);
    assert.equal(await ev(c, 'window.__mock.records[5].kind'), 'adb-vnc');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 760, height: 520, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 120);
    assert.notEqual(await ev(c, "getComputedStyle(document.querySelector('#usb-discover-btn')).display"), 'none', '紧凑窗口仍可进入 USB 探索');
    assert.equal(await ev(c, "document.querySelector('#usb-discover-btn').getBoundingClientRect().right <= document.documentElement.clientWidth"), true, '探索按钮收在紧凑窗口内');
    assert.equal(await ev(c, 'document.documentElement.scrollWidth <= document.documentElement.clientWidth'), true, '紧凑工具栏无横向滚动');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 360, height: 640, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 120);
    assert.equal(await ev(c, "getComputedStyle(document.querySelector('#usb-discover-btn span')).display"), 'none', '窄窗口用图标保留探索入口');
    assert.equal(await ev(c, "document.querySelector('#usb-discover-btn').getBoundingClientRect().right <= document.documentElement.clientWidth"), true, '窄窗口探索按钮不溢出');
    assert.equal(await ev(c, 'document.documentElement.scrollWidth <= document.documentElement.clientWidth'), true, '窄窗口无横向滚动');
    await c.send('Emulation.clearDeviceMetricsOverride');
  });

  await scenario('USB 探索：加载竞态、失败重扫、键盘焦点和英文界面', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await ev(c, "window.__mock.discoveryDelay = 260; window.__mock.discovery = { devices: [], warnings: [] }; true");
    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelector('#discover-body .discover-spinner') !== null`, 'loading state');
    await ev(c, `document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
    await waitFor(c, `!document.querySelector('#discover-layer').classList.contains('open')`, 'Escape cancels discovery view');
    assert.equal(await activeId(c), 'usb-discover-btn', '关闭探索归还入口焦点');
    const ready = { id: 'usb-net:192.168.55.1', transport: 'usb-network', kind: 'rdp', device_type: 'orin-usb', host: '192.168.55.1', address: '192.168.55.1', port: 3389, available: true, status: 'rdp-unreachable', reachable: false, suggested_alias: 'Orin USB', note: 'nvidia usb rndis' };
    await ev(c, 'window.__mock.discoveryDelay = 0; window.__mock.discovery = ' + JSON.stringify({ devices: [ready], warnings: [] }) + '; true');
    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelectorAll('#discover-body .discover-item').length === 1`, 'fresh scan result');
    await waitMs(c, 320);
    assert.equal(await ev(c, "document.querySelectorAll('#discover-body .discover-item').length"), 1, '已取消的旧响应不能覆盖或追加');
    assert.equal(await text(c, '.discover-item .discover-badge'), '可先保存');
    assert.equal(await activeId(c), 'discover-close');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'discover-close-x', 'Tab 在探索对话框内循环');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await ev(c, "document.activeElement.dataset.candidateIndex"), '0');
    await ev(c, "window.__mock.failDiscovery = { status: 504, code: 'TIMEOUT', message: 'transport timeout' }; true");
    await click(c, '#discover-rescan');
    await waitFor(c, `document.querySelector('.discover-state') && document.querySelector('.discover-state').textContent.includes('探索超时')`, 'timeout error state');
    assert.equal(await ev(c, "document.querySelector('#discover-layer').classList.contains('open')"), true);
    await ev(c, 'window.__mock.failDiscovery = null; window.__mock.discovery = { devices: [], warnings: [{ code: "USB_NETWORK_NO_ADDRESS", message: "USB 网络接口 usb0 尚无可用设备地址。" }] }; true');
    await click(c, '#discover-rescan');
    await waitFor(c, `document.querySelector('.discover-state') && document.querySelector('.discover-state').textContent.includes('没有发现 USB 设备')`, 'empty state after retry');
    assert.equal(await ev(c, "document.querySelector('.discover-warnings').textContent.includes('usb0')"), true);
    assert.equal((await ev(c, 'window.__mock.discoveryCalls')), 4);

    await click(c, '[data-language="en"]');
    await waitFor(c, `document.documentElement.lang === 'en' && document.querySelector('#discover-title').textContent === 'Discover USB devices'`, 'discovery rerenders in English');
    assert.equal(await ev(c, "document.querySelector('.discover-state').textContent.includes('No USB devices found')"), true);
    await ev(c, 'window.__mock.discovery = ' + JSON.stringify({ devices: [ready, { id: 'adb:pending', transport: 'adb', kind: 'adb-vnc', device_type: 'adb-pending', host: 'pending', address: 'pending', port: 5900, available: false, status: 'unauthorized', note: '' }, { id: 'usb-net:192.0.2.47', transport: 'usb-network', kind: 'rdp', device_type: 'orin-usb', host: '192.0.2.47', address: '192.0.2.47', port: 3389, available: true, status: 'ready', suggested_alias: 'Orin USB', note: '' }], warnings: [{ code: 'ADB_PLATFORM_UNREADABLE', message: '无法读取 ADB 设备 pending 的板卡平台信息：permission denied' }] }) + '; true');
    await click(c, '#discover-rescan');
    await waitFor(c, `document.querySelectorAll('#discover-body .discover-item').length === 3`, 'English discovery rows');
    assert.equal(await text(c, '.discover-item .discover-badge'), 'Can save now');
    const englishTexts = await ev(c, "Array.from(document.querySelectorAll('.discover-item')).map(x => x.textContent + ' ' + Array.from(x.querySelectorAll('button')).map(b => b.textContent).join(' '))");
    assert.match(englishTexts[0], /NVIDIA Orin USB device/); assert.match(englishTexts[0], /Add card with details filled in/);
    assert.match(englishTexts[1], /Awaiting authorization/); assert.match(englishTexts[2], /Ready to add/);
    assert.deepEqual(await untranslated(c), [], '英文探索对话框没有遗漏中文');
    await ev(c, "window.__mock.discovery = { devices: [ { id: 'usb-net:192.0.2.47', transport: 'usb-network', kind: 'rdp', device_type: 'orin-usb', host: '192.0.2.47', address: '192.0.2.47', port: 3389, available: true, status: 'ready', suggested_alias: 'Orin USB', note: '' } ], warnings: [] }; true");
    await click(c, '.discover-item [data-candidate-index="2"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'English prefilled RDP form');
    assert.equal(await ev(c, "document.querySelector('#f-address').value"), '192.0.2.47:3389');
    assert.equal(await ev(c, "document.querySelector('#f-port').value"), '3389');
    assert.equal(await ev(c, "document.querySelector('#f-alias').value"), 'Orin USB');
    assert.equal(await ev(c, "document.querySelector('#kind-switch .kind-btn.active').dataset.kind"), 'rdp');
    assert.equal(await ev(c, "document.querySelector('#f-user').value === '' || document.querySelector('#f-user').value === 'Administrator'"), true, '不猜测或填入设备密码/用户名');
    assert.equal(await ev(c, "document.querySelector('#f-password').value"), '');
    assert.equal(await ev(c, "window.__mock.records.length"), 5, 'RDP 仅预填/保存草稿，不创建记录');
    await ev(c, "localStorage.removeItem('remote-helper.language')");
  });

  await scenario('USB 局域网地址：读取后仅用局域网 IP 创建卡片，临时 SSH 凭据不留存', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    const pending = {
      id: 'usb-net:192.168.55.1', transport: 'usb-network', kind: 'rdp', device_type: 'nvidia-usb',
      usbHost: '192.168.55.1', host: '', address: '', port: 3389,
      available: false, reachable: false, status: 'lan-address-required', suggested_alias: 'NVIDIA USB 设备', note: ''
    };
    await ev(c, 'window.__mock.discovery = ' + JSON.stringify({ devices: [pending], warnings: [] }) + '; true');
    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelectorAll('#discover-body .discover-item').length === 1`, 'unresolved NVIDIA USB peer');
    assert.equal(await text(c, '.discover-item .discover-badge'), '需读取地址');
    assert.equal(await text(c, '.discover-item .discover-title'), 'NVIDIA USB 设备');
    assert.equal(await text(c, '.discover-item .discover-address code'), '读取后显示');
    assert.match(await text(c, '.discover-item .discover-hint'), /USB 直连地址不是局域网地址/);
    assert.equal(await text(c, '.discover-item [data-discovery-action]'), '读取局域网地址');
    assert.equal(await count(c, '.discover-item .discover-action.create'), 1, '未读取地址时不能直接创建卡片');
    assert.equal(await count(c, '#discover-lan-form'), 0, '先选择读取，避免要求每个设备都输入 SSH 登录');

    await click(c, '.discover-item [data-discovery-action="lan"]');
    await waitFor(c, `document.querySelector('#discover-lan-form') !== null`, 'LAN lookup form');
    assert.equal(await activeId(c), 'discover-lan-user', '打开表单后聚焦 SSH 用户名');
    assert.equal(await ev(c, "document.querySelector('#discover-lan-pass').type"), 'password');
    assert.equal(await ev(c, "document.querySelector('#discover-lan-pass').value"), '');
    assert.equal(await ev(c, "document.querySelector('#discover-lan-form').autocomplete"), 'off');
    await click(c, '#discover-lan-form button[type="submit"]');
    await waitFor(c, `document.querySelector('.discover-lan-error') !== null`, 'empty credential validation');
    assert.match(await text(c, '.discover-lan-error'), /请输入这台设备的用户名和密码/);
    assert.equal(await ev(c, 'window.__mock.lanCalls'), 0, '空输入不请求 SSH');
    assert.equal(await count(c, '#discover-lan-form'), 1, '校验失败保留表单供重试');

    const usbPassword = 'synthetic-usb-only-secret';
    await ev(c, 'window.__mock.lanDelay = 180; true');
    await setInput(c, '#discover-lan-user', '  orbbec  ');
    await setInput(c, '#discover-lan-pass', usbPassword);
    await click(c, '#discover-lan-form button[type="submit"]');
    await waitFor(c, `document.querySelector('#discover-lan-form')?.getAttribute('aria-busy') === 'true'`, 'LAN lookup in progress');
    assert.equal(await ev(c, "document.querySelector('#discover-lan-form input').disabled"), true);
    assert.equal(await count(c, '#discover-lan-form input:not([disabled]), #discover-lan-form button:not([disabled])'), 0, '读取中锁定表单');
    assert.equal(await text(c, '#discover-lan-form button[type="submit"]'), '正在读取…');
    assert.equal(await ev(c, `document.querySelector('#discover-layer').innerHTML.includes(${q(usbPassword)})`), false, '请求中不保留密码明文于页面');
    await waitFor(c, `document.querySelector('.discover-item .discover-badge')?.textContent.trim() === '可创建'`, 'resolved LAN ready state');
    assert.equal(await count(c, '#discover-lan-form'), 0, '成功后收起表单');
    assert.equal(await text(c, '.discover-item .discover-title'), 'NVIDIA USB 设备');
    assert.equal(await text(c, '.discover-item .discover-address code'), '10.9.150.47', '取代 USB 网关显示设备局域网 IP');
    assert.equal(await text(c, '.discover-item .discover-action'), '预填创建卡片');
    assert.equal(await ev(c, "document.querySelector('.discover-item').dataset.deviceStatus"), 'ready');
    assert.match(await text(c, '.discover-item .discover-note'), /wlan0/);
    const lanCalls = (await calls(c)).filter(x => x.url === '/api/usb-lan-address');
    assert.equal(lanCalls.length, 1, '一次提交只读取一次');
    assert.equal(lanCalls[0].method, 'POST');
    assert.equal(lanCalls[0].token, TOKEN);
    assert.deepEqual(lanCalls[0].body, { gateway: '192.168.55.1', username: 'orbbec', password: usbPassword }, '使用 USB 网关作为临时 SSH 通道');
    assert.equal(await ev(c, `document.querySelector('#discover-layer').innerHTML.includes(${q(usbPassword)})`), false);
    assert.equal(await ev(c, `JSON.stringify(window.__mock.records).includes(${q(usbPassword)})`), false, '读取地址不改写连接库');
    assert.equal(await ev(c, `JSON.stringify(localStorage).includes(${q(usbPassword)}) || JSON.stringify(sessionStorage).includes(${q(usbPassword)})`), false);
    assert.equal(await ev(c, 'window.__mock.records.length'), 5);
    assert.equal(await ev(c, "window.__mock.calls.some(x => /\\/connect$/.test(x.url))"), false, '读取地址不自动连接');

    await click(c, '.discover-item [data-discovery-action="create"]');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'prefill resolved LAN card');
    assert.equal(await ev(c, "document.querySelector('#f-address').value"), '10.9.150.47:3389', '连接目标为局域网 IP，绝非 USB 网关');
    assert.equal(await ev(c, "document.querySelector('#f-port').value"), '3389');
    assert.equal(await ev(c, "document.querySelector('#f-alias').value"), 'NVIDIA USB 设备');
    assert.equal(await ev(c, "document.querySelector('#f-user').value === '' || document.querySelector('#f-user').value === 'Administrator'"), true, '临时 SSH 用户名不预填为 RDP 用户名');
    assert.equal(await ev(c, "document.querySelector('#f-user').value.includes('orbbec')"), false);
    assert.equal(await ev(c, `document.querySelector('#overlay').innerHTML.includes(${q(usbPassword)})`), false);
    assert.equal(await ev(c, "document.querySelector('#f-password').value"), '');
    await click(c, '#save-only');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'resolved card saved');
    const created = (await calls(c)).filter(x => x.url === '/api/records' && x.method === 'POST').pop();
    assert.deepEqual(created.body, { kind: 'rdp', host: '10.9.150.47', port: 3389, alias: 'NVIDIA USB 设备', username: '', password: '', group: '未分组', autoPrepare: false, rdpScreen: 'default', rdpMultiMonitor: false });
    assert.equal(await ev(c, 'window.__mock.records.length'), 6);
    assert.equal(await ev(c, "window.__mock.records[5].hasPassword"), false, '读取地址的 SSH 密码不成为卡片密码');
  });

  await scenario('USB 局域网地址：失败重试、键盘、竞态、取消和英文界面', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    const pending = {
      id: 'usb-net:192.168.55.1', transport: 'usb-network', kind: 'rdp', device_type: 'nvidia-usb',
      usbHost: '192.168.55.1', host: '', address: '', port: 3389,
      available: false, reachable: false, status: 'lan-address-required', suggested_alias: 'NVIDIA USB 设备', note: ''
    };
    const discovery = { devices: [pending], warnings: [] };
    await ev(c, 'window.__mock.discovery = ' + JSON.stringify(discovery) + '; true');
    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelectorAll('#discover-body .discover-item').length === 1`, 'pending row');
    await click(c, '.discover-item [data-discovery-action="lan"]');
    await waitFor(c, `document.activeElement.id === 'discover-lan-user'`, 'LAN form focus');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'discover-lan-pass', 'Tab 从用户名进入密码，不跳过输入框');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await ev(c, "document.activeElement.dataset.discoveryAction"), 'lan-cancel', '继续 Tab 进入取消按钮');
    await pressKey(c, 'Tab', 'Tab', 9, 8);
    assert.equal(await activeId(c), 'discover-lan-pass', 'Shift+Tab 返回密码框');
    await pressKey(c, 'Tab', 'Tab', 9, 8);
    assert.equal(await activeId(c), 'discover-lan-user');

    const badPassword = 'wrong-synthetic-usb-password';
    const goodPassword = 'synthetic-usb-password-for-retry';
    await ev(c, `window.__mock.failLan = { status: 422, code: 'USB_LOGIN_FAILED', message: '无法登录 USB 设备，请检查这台设备的用户名和密码。' }; window.__mock.lanDelay = 100; true`);
    await setInput(c, '#discover-lan-user', 'orbbec');
    await setInput(c, '#discover-lan-pass', badPassword);
    await click(c, '#discover-lan-form button[type="submit"]');
    await waitFor(c, `document.querySelector('.discover-lan-error') !== null`, 'LAN login error');
    assert.match(await text(c, '.discover-lan-error'), /无法登录 USB 设备/);
    assert.equal(await text(c, '.discover-item .discover-badge'), '需读取地址', '失败不伪造可用地址或卡片');
    assert.equal(await ev(c, 'window.__mock.lanCalls'), 1);
    assert.equal(await ev(c, 'window.__mock.records.length'), 5);
    assert.equal(await ev(c, `document.querySelector('#discover-lan-pass').value === ''`), true, '失败重试前清除密码输入');
    assert.equal(await ev(c, "document.querySelector('#discover-lan-user').value"), 'orbbec', '失败后保留用户名方便重试');
    assert.equal(await ev(c, `document.querySelector('#discover-layer').innerHTML.includes(${q(badPassword)})`), false);

    await ev(c, 'window.__mock.failLan = null; true');
    await setInput(c, '#discover-lan-pass', goodPassword);
    await click(c, '#discover-lan-form button[type="submit"]');
    await waitFor(c, `document.querySelector('.discover-item .discover-badge')?.textContent.trim() === '可创建'`, 'retry succeeds');
    assert.equal(await ev(c, 'window.__mock.lanCalls'), 2, '手动重试仅再发一次');
    assert.equal(await text(c, '.discover-item .discover-address code'), '10.9.150.47');
    assert.equal(await ev(c, `JSON.stringify(window.__mock.records).includes(${q(goodPassword)})`), false);

    // 重新扫描得到未解析设备后，在一次慢查询途中再次扫描；旧查询的回包不得覆盖新扫描。
    await ev(c, 'window.__mock.discovery = ' + JSON.stringify(discovery) + '; window.__mock.lanDelay = 180; true');
    await click(c, '#discover-rescan');
    await waitFor(c, `document.querySelector('.discover-item .discover-badge')?.textContent.trim() === '需读取地址'`, 'pending row after rescan');
    await click(c, '.discover-item [data-discovery-action="lan"]');
    await waitFor(c, `document.querySelector('#discover-lan-form') !== null`, 'form again');
    await click(c, '[data-discovery-action="lan-cancel"]');
    assert.equal(await count(c, '#discover-lan-form'), 0, '未读取时可取消');
    assert.equal(await count(c, '.discover-item'), 1, '取消只收起表单，不丢弃扫描结果');
    await click(c, '.discover-item [data-discovery-action="lan"]');
    await waitFor(c, `document.querySelector('#discover-lan-form') !== null`, 'form reopened');
    await setInput(c, '#discover-lan-user', 'orbbec');
    await setInput(c, '#discover-lan-pass', goodPassword);
    await click(c, '#discover-lan-form button[type="submit"]');
    await waitFor(c, `document.querySelector('#discover-lan-form')?.getAttribute('aria-busy') === 'true'`, 'slow LAN query');
    assert.equal(await ev(c, "document.querySelector('#discover-rescan').disabled"), false, '地址读取不锁死重新扫描');
    await click(c, '#discover-rescan');
    await waitFor(c, `document.querySelector('.discover-item .discover-badge')?.textContent.trim() === '需读取地址' && document.querySelector('#discover-lan-form') === null`, 'rescan cleared old lookup');
    await waitMs(c, 250);
    assert.equal(await text(c, '.discover-item .discover-badge'), '需读取地址', '过期成功回包被忽略');
    assert.equal(await text(c, '.discover-item .discover-address code'), '读取后显示');
    assert.equal(await count(c, '#discover-lan-form'), 0);
    assert.equal(await ev(c, 'window.__mock.records.length'), 5);

    // 英文界面包含新表单与错误提示，设备原样备注不参与翻译。
    await ev(c, 'window.__mock.lanDelay = 0; window.__mock.failLan = { status: 502, code: "USB_LAN_UNAVAILABLE", message: "无法通过 USB 连接设备，请检查数据线和设备状态后重试。" }; true');
    await switchLanguage(c, 'en');
    assert.equal(await text(c, '.discover-item .discover-badge'), 'Address needed');
    assert.equal(await text(c, '.discover-item .discover-action'), 'Read LAN address');
    assert.match(await text(c, '.discover-item .discover-hint'), /direct USB address is not a LAN address/);
    await click(c, '.discover-item [data-discovery-action="lan"]');
    await waitFor(c, `document.querySelector('#discover-lan-form') !== null`, 'English LAN form');
    assert.match(await text(c, '.discover-lan-form'), /Read the NVIDIA USB device’s LAN address/);
    assert.deepEqual(await untranslated(c), [], '英文读取地址表单没有遗漏中文');
    await setInput(c, '#discover-lan-user', 'orbbec');
    await setInput(c, '#discover-lan-pass', badPassword);
    await click(c, '#discover-lan-form button[type="submit"]');
    await waitFor(c, `document.querySelector('.discover-lan-error') !== null`, 'English LAN error');
    assert.match(await text(c, '.discover-lan-error'), /Could not reach the device over USB/);
    assert.equal(await text(c, '.discover-item .discover-badge'), 'Address needed');
    assert.deepEqual(await untranslated(c), [], '英文读取失败提示没有遗漏中文');
    await ev(c, "localStorage.removeItem('remote-helper.language')");
  });

  await scenario('USB 局域网地址：会话失效时关闭探索并提示重新加载', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    const pending = {
      id: 'usb-net:192.168.55.1', transport: 'usb-network', kind: 'rdp', device_type: 'nvidia-usb',
      usbHost: '192.168.55.1', host: '', address: '', port: 3389,
      available: false, reachable: false, status: 'lan-address-required', suggested_alias: 'NVIDIA USB 设备', note: ''
    };
    await ev(c, 'window.__mock.discovery = ' + JSON.stringify({ devices: [pending], warnings: [] }) + `; window.__mock.failLan = { status: 401, code: 'UNAUTHORIZED', message: '会话令牌无效，请重新运行 RemoteHelper.exe。' }; true`);
    await click(c, '#usb-discover-btn');
    await waitFor(c, `document.querySelector('#discover-lan-form') === null && document.querySelector('.discover-item [data-discovery-action="lan"]') !== null`, 'pending after scan');
    await click(c, '.discover-item [data-discovery-action="lan"]');
    await waitFor(c, `document.querySelector('#discover-lan-form') !== null`, 'LAN form');
    await setInput(c, '#discover-lan-user', 'orbbec');
    await setInput(c, '#discover-lan-pass', 'synthetic-usb-session-password');
    await click(c, '#discover-lan-form button[type="submit"]');
    await waitFor(c, `document.querySelector('#fatal-dialog') !== null`, 'fatal session dialog');
    assert.equal(await ev(c, "document.querySelector('#discover-layer').classList.contains('open')"), false, '失效后关闭探索，避免继续提交临时凭据');
    assert.match(await text(c, '#fatal-dialog'), /连接会话已失效/);
    assert.match(await text(c, '#fatal-dialog'), /会话令牌无效/);
    assert.equal(await count(c, '#fatal-reload'), 1);
    assert.equal(await ev(c, 'window.__mock.records.length'), 5);
    assert.equal(await ev(c, `JSON.stringify(window.__mock.records).includes('synthetic-usb-session-password')`), false);
  });

  await scenario('关闭入口：底部提供设备总览、配置迁移、凭据备份与关于，不提供重复的退出应用按钮', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    assert.equal(await count(c, '.ghost-foot button'), 4);
    assert.deepEqual(await ev(c, "Array.from(document.querySelectorAll('.ghost-foot button')).map(button => button.id)"), ['overview-btn', 'config-btn', 'backup-btn', 'about-btn']);
    assert.equal(await count(c, '#reset-btn'), 0);
    assert.equal(await ev(c, "document.body.innerText.includes('退出应用')"), false);
    assert.equal(await ev(c, "window.__mock.stopped === true"), false, '页面加载不触发后台关闭');
    assert.equal((await calls(c)).some(x => x.url === '/api/shutdown'), false, '界面不调用后台关闭接口，退出由原生窗口管理');
    await click(c, '#about-btn');
    await waitFor(c, `document.querySelector('#about-layer').classList.contains('open')`, 'about still available');
    await click(c, '#about-close');
  });

  await scenario('便携配置：读取与复制不含凭据，导入只增不覆盖、跳过重复并保持失败现场', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'portable config cards');
    await switchLanguage(c, 'zh');
    await ev(c, `window.__copied = null; Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: async value => { window.__copied = value; } } });`);
    await click(c, '#config-btn');
    await waitFor(c, `document.querySelector('#config-layer').classList.contains('open') && !document.querySelector('#config-refresh').disabled && document.querySelector('#config-status').textContent.startsWith('已读取 5 条连接')`, 'portable config loaded');
    assert.equal(await activeId(c), 'config-close', '打开后焦点位于关闭按钮');
    assert.match(await text(c, '#config-status'), /配置不含凭据/);
    assert.equal(await count(c, '#config-layer .dialog [aria-label="关闭"]'), 0, '弹层不提供重复的叉号关闭入口');
    const exported = await ev(c, `JSON.parse(document.querySelector('#config-text').value)`);
    assert.deepEqual(Object.keys(exported).sort(), ['containsSecrets', 'exportedAt', 'format', 'records', 'version']);
    assert.equal(exported.format, 'remote-helper-config');
    assert.equal(exported.version, 1);
    assert.equal(exported.containsSecrets, false);
    assert.match(exported.exportedAt, /^2026-12-30T22:20:00Z$/);
    assert.equal(exported.records.length, 5);
    for (const record of exported.records) {
      assert.deepEqual(Object.keys(record).sort(), ['alias', 'group', 'host', 'kind', 'pinned', 'port', 'username']);
      assert.equal(record.kind, 'rdp');
    }
    assert.deepEqual(exported.records[0], { kind: 'rdp', alias: 'Orin NX · 工位', host: '192.0.2.47', port: 3389, username: 'demo', group: '开发板', pinned: true });
    const exportCalls = (await calls(c)).filter(call => call.url === '/api/config/export');
    assert.deepEqual(exportCalls.map(call => ({ method: call.method, token: call.token, credentials: call.credentials, body: call.body })), [{ method: 'GET', token: TOKEN, credentials: 'omit', body: null }]);
    assert.equal((await calls(c)).some(call => call.url === '/api/config/import'), false, '仅打开不提交导入');

    await click(c, '#config-copy-btn');
    await waitFor(c, `window.__copied !== null && document.querySelector('#config-status').textContent === '已复制到剪贴板。配置不含密码、私钥、口令或主机指纹。'`, 'portable config copied');
    assert.equal(await ev(c, 'window.__copied'), await ev(c, `document.querySelector('#config-text').value.trim()`));
    await waitFor(c, `/已复制[\\s\\S]*无密配置 JSON/.test(document.querySelector('#toast-layer').innerText)`, 'portable copy toast');

    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'config-copy-btn', 'Tab 从关闭移动到复制');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'config-import-btn', 'Tab 移动到导入');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'config-text', 'Tab 可进入配置文本框以手动粘贴');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'config-refresh', 'Tab 从文本框回到重新读取');
    await pressKey(c, 'Tab', 'Tab', 9, 8);
    assert.equal(await activeId(c), 'config-text', 'Shift+Tab 反向回到文本框');
    await ev(c, `document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
    await waitFor(c, `!document.querySelector('#config-layer').classList.contains('open')`, 'portable config closed');
    assert.equal(await activeId(c), 'config-btn', '关闭后焦点回到配置迁移');

    await click(c, '#config-btn');
    await waitFor(c, `!document.querySelector('#config-refresh').disabled && document.querySelector('#config-status').textContent.startsWith('已读取 5 条连接')`, 'portable config reopened');
    const payload = { format: 'remote-helper-config', version: 1, exportedAt: '2026-12-31T06:00:00Z', containsSecrets: false, records: [
      { kind: 'rdp', alias: '迁移来的工位', host: '198.51.100.77', port: 3389, username: 'transfer', group: '迁移分组', pinned: true },
      { kind: 'rdp', alias: '重复的工位', host: '192.0.2.47', port: 3389, username: 'other', group: '其他', pinned: false }
    ] };
    const raw = JSON.stringify(payload, null, 2);
    await setInput(c, '#config-text', raw);
    await click(c, '#config-import-btn');
    await waitFor(c, `window.__mock.actionCalls.length === 1 && document.querySelector('#config-status').textContent.startsWith('导入完成：新增 1 条，跳过 1 条')`, 'portable import result');
    assert.equal(await ev(c, 'window.__mock.actionCalls[0].body.config'), raw, '后台收到完整粘贴文本');
    const importedCall = (await calls(c)).filter(call => call.url === '/api/config/import').pop();
    assert.deepEqual({ method: importedCall.method, token: importedCall.token, credentials: importedCall.credentials }, { method: 'POST', token: TOKEN, credentials: 'omit' });
    assert.match(await text(c, '#config-status'), /新卡片不含凭据，连接前请编辑并填写密码或密钥/);
    assert.equal(await count(c, '#grid .card'), 6);
    assert.equal(await text(c, '#list-count'), '6');
    assert.equal(await count(c, '#grid .card .card-alias'), 6);
    assert.equal(await ev(c, `Array.from(document.querySelectorAll('#grid .card-alias')).some(el => el.textContent === '迁移来的工位')`), true);
    assert.equal(await ev(c, `Array.from(document.querySelectorAll('#grid .card-alias')).some(el => el.textContent === '重复的工位')`), false, '重复目标未被覆盖');
    assert.equal(await ev(c, `window.__mock.records.find(record => record.alias === 'Orin NX · 工位').username`), 'demo', '本机原记录保持不变');
    const newRecord = await ev(c, `window.__mock.records.find(record => record.alias === '迁移来的工位')`);
    assert.equal(newRecord.autoPrepare, false);
    assert.equal(newRecord.hasPassword, false);
    assert.equal(newRecord.hasSshKey, false);
    assert.deepEqual(newRecord.sshJumpHostIds, []);
    assert.deepEqual(newRecord.sshForwards, []);
    assert.equal(JSON.stringify(newRecord).includes(raw), false, '粘贴文本不会进入新增记录');

    await click(c, '#config-import-btn');
    await waitFor(c, `window.__mock.actionCalls.length === 2 && document.querySelector('#config-status').textContent.startsWith('导入完成：新增 0 条，跳过 2 条')`, 'portable idempotent import');
    assert.equal(await count(c, '#grid .card'), 6, '再次导入不新增也不删除');
    assert.equal(await ev(c, 'window.__mock.records.length'), 6);

    await ev(c, `window.__mock.configImportFail = { status: 400, code: 'INVALID_ARGUMENT', message: '第 1 条配置无效：端口必须是 1–65535 的整数。' }; true`);
    const failedText = '{"format":"remote-helper-config","version":1,"records":[{"host":"198.51.100.99","port":70000}]}';
    await setInput(c, '#config-text', failedText);
    await click(c, '#config-import-btn');
    await waitFor(c, `window.__mock.actionCalls.length === 3 && document.querySelector('#config-status').textContent === '第 1 条配置无效：端口必须是 1–65535 的整数。'`, 'portable import rejected');
    assert.equal(await ev(c, `document.querySelector('#config-status').classList.contains('error')`), true);
    assert.equal(await count(c, '#grid .card'), 6, '后台拒绝时卡片不变');
    assert.equal(await ev(c, 'window.__mock.records.length'), 6);
    assert.equal(await ev(c, `document.querySelector('#config-text').value`), failedText, '失败后保留可编辑的粘贴文本');
    assert.equal(await ev(c, `document.querySelector('#config-text').readOnly || document.querySelector('#config-import-btn').disabled || document.querySelector('#config-refresh').disabled || document.querySelector('#config-copy-btn').disabled`), false, '失败后恢复全部操作');
    assert.equal(await ev(c, `document.querySelector('#config-layer').classList.contains('open')`), true, '失败后保持弹层与现场');

    await ev(c, 'window.__mock.configImportFail = null; true');
    const malformed = '{not-json';
    await setInput(c, '#config-text', malformed);
    await click(c, '#config-import-btn');
    await waitFor(c, `window.__mock.actionCalls.length === 4 && document.querySelector('#config-status').textContent === '配置文本不是有效的 JSON。'`, 'malformed config rejected');
    assert.equal(await ev(c, `document.querySelector('#config-status').classList.contains('error')`), true);
    assert.equal(await ev(c, `document.querySelector('#config-text').value`), malformed);
    assert.equal(await count(c, '#grid .card'), 6);
  });

  await scenario('便携配置：读取失败可重试，紧凑窗口可滚动操作，英文状态与错误完整', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'compact portable cards');
    await switchLanguage(c, 'zh');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 760, height: 520, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 160);
    await ev(c, `window.__mock.configDelay = 180; window.__mock.configImportDelay = 120; window.__mock.configFail = { status: 500, code: 'EXPORT_FAILED', message: '无法读取无密配置（模拟）。' }; true`);
    await click(c, '#config-btn');
    await waitFor(c, `document.querySelector('#config-status').textContent === '正在读取本机无密配置…'`, 'portable reading');
    assert.equal(await ev(c, `document.querySelector('#config-text').readOnly && document.querySelector('#config-refresh').disabled && document.querySelector('#config-copy-btn').disabled && document.querySelector('#config-import-btn').disabled`), true, '读取期间阻断并发复制与导入');
    assert.equal(await ev(c, `document.querySelector('#config-text').value`), '');
    await waitFor(c, `document.querySelector('#config-status').textContent === '无法读取无密配置（模拟）。'`, 'portable export failure');
    assert.equal(await ev(c, `document.querySelector('#config-status').classList.contains('error')`), true);
    assert.equal(await ev(c, `document.querySelector('#config-text').readOnly || document.querySelector('#config-refresh').disabled || document.querySelector('#config-copy-btn').disabled || document.querySelector('#config-import-btn').disabled`), false, '读取失败恢复操作');
    assert.equal(await ev(c, `document.querySelector('#config-layer').classList.contains('open')`), true);
    assert.equal(await ev(c, 'window.__mock.configExportCalls'), 1);

    await ev(c, 'window.__mock.configFail = null; true');
    await click(c, '#config-refresh');
    await waitFor(c, `window.__mock.configExportCalls === 2 && !document.querySelector('#config-refresh').disabled && document.querySelector('#config-status').textContent.startsWith('已读取 5 条连接')`, 'portable retry loaded');
    assert.equal(await ev(c, `document.querySelector('#config-status').classList.contains('error')`), false);
    assert.equal((await ev(c, `JSON.parse(document.querySelector('#config-text').value)`)).records.length, 5);

    await switchLanguage(c, 'en');
    assert.equal(await text(c, '#config-title'), 'Portable configuration');
    assert.match(await text(c, '#config-status'), /^Loaded 5 connections\./);
    assert.match(await text(c, '#config-copy-btn'), /^Copy configuration$/);
    assert.deepEqual(await untranslated(c), [], '英文便携配置无遗漏中文');

    await ev(c, `window.__mock.configImportFail = { status: 400, code: 'INVALID_ARGUMENT', message: '第 1 条配置无效：端口必须是 1–65535 的整数。' }; true`);
    await setInput(c, '#config-text', '{}');
    await click(c, '#config-import-btn');
    await waitFor(c, `document.querySelector('#config-status').textContent === 'Invalid configuration entry 1: The port must be an integer from 1 to 65535.'`, 'portable English rejection');
    assert.equal(await ev(c, `document.querySelector('#config-status').classList.contains('error')`), true);
    assert.deepEqual(await untranslated(c), [], '英文导入错误无遗漏中文');
    assert.equal(await count(c, '#grid .card'), 5);

    await ev(c, `window.__mock.configImportFail = null; true`);
    const englishPayload = { format: 'remote-helper-config', version: 1, containsSecrets: false, records: [
      { kind: 'rdp', alias: 'Portable workstation', host: '198.51.100.88', port: 3389, username: 'tester', group: 'Imported', pinned: false }
    ] };
    await setInput(c, '#config-text', JSON.stringify(englishPayload));
    await click(c, '#config-import-btn');
    await waitFor(c, `window.__mock.configImportCalls === 2 && document.querySelector('#config-status').textContent.startsWith('Import complete: added 1; skipped 0.')`, 'portable English import success');
    assert.match(await text(c, '#config-status'), /New cards contain no credentials/);
    assert.equal(await count(c, '#grid .card'), 6);
    assert.equal(await text(c, '#list-count'), '6');
    assert.deepEqual(await untranslated(c), [], '英文导入成功状态无遗漏中文');

    const layout = await ev(c, `(() => {
      const d = document.querySelector('#config-layer .dialog'), r = d.getBoundingClientRect(), footer = d.querySelector('.dlg-foot');
      const buttons = Array.from(footer.querySelectorAll('button')).map(button => ({ id: button.id, box: button.getBoundingClientRect() }));
      d.scrollTop = d.scrollHeight;
      const fr = footer.getBoundingClientRect(), after = d.getBoundingClientRect();
      return { left: r.left, right: r.right, top: r.top, bottom: r.bottom,
        noX: d.scrollWidth <= d.clientWidth + 1 && document.documentElement.scrollWidth <= innerWidth,
        scrolls: d.scrollHeight > d.clientHeight + 1,
        footerWithin: fr.top >= after.top - 1 && fr.bottom <= after.bottom + 1 && fr.bottom <= innerHeight,
        buttonsWithin: buttons.every(item => item.box.left >= after.left - 1 && item.box.right <= after.right + 1 && item.box.top >= after.top - 1 && item.box.bottom <= after.bottom + 1),
        order: buttons.map(item => item.id),
        textareaHeight: d.querySelector('#config-text').getBoundingClientRect().height,
        atBottom: Math.abs(d.scrollTop + d.clientHeight - d.scrollHeight) <= 1 };
    })()`);
    assert.ok(layout.left >= 0 && layout.right <= 760 && layout.top >= 0 && layout.bottom <= 520, '配置弹层完整位于紧凑视口');
    assert.equal(layout.noX, true, '配置弹层无横向溢出');
    assert.equal(layout.footerWithin, true, '滚动后底栏与按钮完整可见');
    assert.equal(layout.buttonsWithin, true, '全部操作按钮位于弹窗可见区域');
    assert.deepEqual(layout.order, ['config-refresh', 'config-close', 'config-copy-btn', 'config-import-btn']);
    assert.ok(layout.textareaHeight >= 120, '配置文本框在紧凑窗口仍有足够编辑高度');
    await switchLanguage(c, 'zh');
  });

  await scenario('在线状态：首次只读探测后显示卡片徽标，失败不误报离线，低频轮询不叠发', async open => {
    const source = readFileSync(path.join(root, 'app', 'ui', 'app.js'), 'utf8');
    assert.match(source, /const STATUS_INTERVAL_MS = 60000;/, '轮询间隔为 60 秒');
    assert.match(source, /document\.hidden \|\| presence\.busy/, '页面隐藏或上次探测未结束时跳过');
    assert.doesNotMatch(source, /setInterval\(/, '不使用会重叠的 setInterval');
    const c = await open({ mockOptions: { statusMap: { 'seed-orin-nx': 'online', 'seed-perception': 'offline', 'seed-win-build': 'unauthorized', 'seed-usb-direct': 'unknown' } } });
    await waitFor(c, `document.querySelectorAll('.card .presence').length === 5`, 'presence badges');
    await waitFor(c, `document.querySelector('.card[data-id="seed-orin-nx"] .presence').dataset.presence === 'online'`, 'online result');
    assert.equal(await text(c, '.card[data-id="seed-orin-nx"] .presence'), '在线');
    await waitFor(c, `document.querySelector('.card[data-id="seed-perception"] .presence').textContent === '离线'`, 'offline label');
    await waitFor(c, `document.querySelector('.card[data-id="seed-win-build"] .presence').textContent === '未授权'`, 'unauthorized label');
    await waitFor(c, `document.querySelector('.card[data-id="seed-usb-direct"] .presence').textContent === '状态未知'`, 'unknown label');
    assert.equal(await ev(c, "document.querySelector('.card[data-id=\"seed-orin-nx\"] .presence').title"), '在线 · 每 60 秒探测一次远程桌面端口可达性，不登录设备');
    assert.equal(await ev(c, 'window.__mock.statusCalls.length'), 1, '首次只发一次状态查询');
    assert.equal(await ev(c, "window.__mock.calls.some(x => x.url === '/api/statuses')"), false, '状态探测不计入业务操作调用');
    await waitMs(c, 1500);
    assert.equal(await ev(c, 'window.__mock.statusCalls.length'), 1, '短时间内不重复探测');
    const req = await ev(c, 'window.__mock.statusCalls[0]');
    assert.equal(req.method, 'GET');
    assert.equal(req.token, TOKEN);
    const failed = await open({ mockOptions: { failStatuses: true } });
    await waitFor(failed, `document.querySelector('.card .presence').dataset.presence === 'unknown'`, 'failure fallback');
    assert.equal(await text(failed, '.card .presence'), '状态未知');
  });

  await scenario('加密凭据备份：独立口令导出与校验，确认才恢复、只增不改并清除敏感输入', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'backup cards');
    await switchLanguage(c, 'zh');
    await ev(c, `window.__copied = null; Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: async value => { window.__copied = value; } } }); true`);
    const pass = 'correct-horse-backup';
    await click(c, '#backup-btn');
    await waitFor(c, `document.querySelector('#backup-layer').classList.contains('open')`, 'backup opened');
    assert.equal(await activeId(c), 'backup-passphrase');
    assert.equal(await text(c, '#backup-title'), '加密凭据备份');
    assert.match(await text(c, '#backup-copy'), /PBKDF2-HMAC-SHA256（600000 次）/);
    assert.match(await text(c, '#backup-copy'), /AES-256-GCM/);
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), true);
    assert.equal(await ev(c, `document.querySelector('#backup-text').value`), '');

    await click(c, '#backup-export-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent === '请先输入备份口令。'`, 'empty passphrase rejected');
    assert.equal(await ev(c, 'window.__mock.backupExportCalls'), 0);
    await setInput(c, '#backup-passphrase', 'too-short');
    await click(c, '#backup-export-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent === '备份口令至少需要 12 个字符。'`, 'short passphrase rejected');
    assert.equal(await ev(c, 'window.__mock.backupExportCalls'), 0);

    await ev(c, 'window.__mock.backupExportDelay = 120; true');
    await setInput(c, '#backup-passphrase', pass);
    await click(c, '#backup-export-btn');
    await waitFor(c, `document.querySelector('#backup-export-btn').disabled && document.querySelector('#backup-passphrase').disabled && document.querySelector('#backup-text').readOnly && document.querySelector('#backup-close').disabled && document.querySelector('#backup-status').textContent.startsWith('正在加密本机凭据')`, 'backup export busy');
    await waitFor(c, `document.querySelector('#backup-status').textContent.startsWith('备份已生成。') && !document.querySelector('#backup-export-btn').disabled`, 'backup generated', 10000);
    assert.equal(await ev(c, 'window.__mock.backupExportCalls'), 1);
    const exportRequest = (await calls(c)).find(call => call.url === '/api/backup/export');
    assert.deepEqual(exportRequest.body, { passphrase: pass });
    assert.equal(exportRequest.method, 'POST');
    const raw = await ev(c, `document.querySelector('#backup-text').value`);
    const envelope = JSON.parse(raw);
    assert.deepEqual(Object.keys(envelope).sort(), ['cipher', 'ciphertext', 'format', 'iterations', 'kdf', 'nonce', 'salt', 'version']);
    assert.equal(envelope.format, 'remote-helper-backup');
    assert.equal(envelope.version, 1);
    assert.equal(envelope.cipher, 'aes-256-gcm');
    assert.equal(envelope.iterations, 600000);
    assert.equal(raw.includes(pass), false, '口令不会进入备份文本');
    assert.equal(raw.includes('mock encrypted secret'), false, '明文凭据不会进入备份文本');
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), true, '导出不自动启用恢复');

    await click(c, '#backup-copy-btn');
    await waitFor(c, `window.__copied === ${q(raw)} && document.querySelector('#backup-status').textContent === '已复制加密备份。它仍受口令保护，请妥善保管。'`, 'encrypted backup copied');
    assert.equal(await ev(c, 'window.__copied'), raw);
    await waitFor(c, "document.querySelector('#toast-layer').innerText.includes('已复制') && document.querySelector('#toast-layer').innerText.includes('加密凭据备份')", 'backup copy toast');

    await setInput(c, '#backup-passphrase', 'incorrect-passphrase');
    await click(c, '#backup-preview-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent === '无法解密备份：口令不正确，或备份内容不完整、已被修改。'`, 'wrong backup passphrase rejected');
    assert.equal(await ev(c, `document.querySelector('#backup-status').classList.contains('error')`), true);
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), true);
    assert.equal(await count(c, '#grid .card'), 5);
    assert.deepEqual(await ev(c, 'window.__mock.backupRestoreCalls.map(call => call.confirmed)'), [false], '错误口令只触发一次未确认校验');
    assert.equal(await ev(c, `document.querySelector('#backup-copy').textContent.includes('不包含跳板机、端口转发表和已固定的主机指纹')`), true, '操作前说明备份范围');
    assert.equal(await ev(c, `document.querySelector('#backup-text').value === ${q(raw)}`), true, '校验失败保留备份文本');

    await setInput(c, '#backup-passphrase', pass);
    await click(c, '#backup-preview-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent.startsWith('校验通过：将新增 1 条，跳过 1 条') && !document.querySelector('#backup-confirm-btn').disabled`, 'backup preview ready');
    assert.equal(await ev(c, 'window.__mock.records.length'), 5, '预览不写入任何记录');
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), false);
    await setInput(c, '#backup-text', raw + '\\n ');
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), true, '编辑备份文本立即失效确认');
    assert.equal(await text(c, '#backup-status'), '口令或备份已更改，请重新校验后再恢复。');
    await setInput(c, '#backup-text', raw);
    await click(c, '#backup-preview-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent.startsWith('校验通过：将新增 1 条，跳过 1 条') && !document.querySelector('#backup-confirm-btn').disabled`, 'backup preview again');
    await setInput(c, '#backup-passphrase', 'another-valid-passphrase');
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), true, '更改口令立即失效确认');
    await setInput(c, '#backup-passphrase', pass);
    await click(c, '#backup-preview-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent.startsWith('校验通过：将新增 1 条，跳过 1 条') && !document.querySelector('#backup-confirm-btn').disabled`, 'backup preview for restore');

    await ev(c, 'window.__mock.backupRestoreDelay = 120; true');
    await click(c, '#backup-confirm-btn');
    await waitFor(c, `document.querySelector('#backup-confirm-btn').disabled && document.querySelector('#backup-close').disabled && document.querySelector('#backup-passphrase').disabled && document.querySelector('#backup-text').readOnly && document.querySelector('#backup-status').textContent.startsWith('正在写入本机凭据')`, 'backup restore busy');
    await waitFor(c, `document.querySelector('#backup-status').textContent.startsWith('恢复完成：新增 1 条，跳过 1 条') && !document.querySelector('#backup-export-btn').disabled`, 'backup restored', 10000);
    assert.equal(await count(c, '#grid .card'), 6);
    assert.equal(await text(c, '#list-count'), '6');
    assert.equal(await ev(c, `document.querySelector('#backup-passphrase').value`), '');
    assert.equal(await ev(c, `document.querySelector('#backup-text').value`), '');
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), true);
    assert.deepEqual(await ev(c, 'window.__mock.backupRestoreCalls.map(call => call.confirmed)'), [false, false, false, false, true], '仅最后一次请求确认写入');
    const restoredRecords = await mockRecords(c);
    const restored = restoredRecords.find(record => record.alias === '加密恢复的 Orin');
    assert.equal(restored.id.startsWith('restored-'), true);
    assert.equal(restored.host, '192.0.2.140');
    assert.equal(restored.port, 3391);
    assert.equal(restored.username, 'restore');
    assert.equal(restored.hasPassword, true);
    assert.equal(restoredRecords.find(record => record.id === 'seed-orin-nx').username, 'demo', '重复目标保持原记录');
    assert.equal(restoredRecords.length, 6);
    assert.equal(JSON.stringify(restoredRecords).includes(pass), false, '口令不进入连接记录');
    assert.match(await text(c, '#backup-status'), /原有连接未被覆盖或删除，敏感输入已从界面清除/);

    await setInput(c, '#backup-passphrase', pass);
    await click(c, '#backup-preview-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent === '请粘贴或生成加密备份 JSON。'`, 'cleared ciphertext rejected');
    assert.equal(await ev(c, 'window.__mock.backupRestoreCalls.length'), 5, '空密文不发恢复请求');

    await switchLanguage(c, 'en');
    assert.equal(await text(c, '#backup-title'), 'Encrypted credential backup');
    assert.equal(await text(c, '#backup-preview-btn'), 'Validate and preview');
    assert.deepEqual(await untranslated(c), [], '英文备份弹层没有遗漏的中文');
    await setInput(c, '#backup-text', raw);
    await setInput(c, '#backup-passphrase', pass);
    await click(c, '#backup-preview-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent === 'Validated, but there are no new connections to add. Existing or duplicate connections are not overwritten.'`, 'English idempotent preview');
    assert.equal(await ev(c, `document.querySelector('#backup-confirm-btn').disabled`), true, '没有可新增项时禁用确认');
    assert.equal(await count(c, '#grid .card'), 6);
    await setInput(c, '#backup-passphrase', 'short');
    await click(c, '#backup-export-btn');
    await waitFor(c, `document.querySelector('#backup-status').textContent === 'The backup passphrase must be at least 12 characters.'`, 'English passphrase validation');
    assert.deepEqual(await untranslated(c), [], '英文备份错误没有遗漏的中文');
    await ev(c, `document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
    await waitFor(c, `!document.querySelector('#backup-layer').classList.contains('open')`, 'backup closed');
    assert.equal(await activeId(c), 'backup-btn', '关闭后焦点回凭据备份');
    assert.equal(await ev(c, `document.querySelector('#backup-passphrase').value + document.querySelector('#backup-text').value`), '', '关闭时清除敏感输入');
    await switchLanguage(c, 'zh');
  });

  await scenario('关于：版本与项目链接；点击由后台打开，Esc 关闭，英文完整', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await waitFor(c, `window.__mock.updateCompleted === 1`, 'initial update completed');
    await waitMs(c, 50);
    assert.equal(await ev(c, "window.__mock.calls.some(x => x.url === '/api/update-check')"), true, '启动时仍自动检查更新');
    assert.equal(await ev(c, "document.querySelector('#update-reminder').hidden"), true, '无更新时不显示侧栏提醒');
    await click(c, '#about-btn');
    await waitFor(c, `document.querySelector('#about-layer').classList.contains('open')`, 'about open');
    assert.equal(await text(c, '#about-version'), '1.12.2');
    assert.equal(await text(c, '#about-title'), 'Remote Helper');
    const aboutAudit = await ev(c, `(() => ({
      labels: [...document.querySelectorAll('#about-layer dt')].map(x => x.textContent),
      buttons: [...document.querySelectorAll('#about-layer button')].map(x => x.id),
      updateNodes: document.querySelectorAll('#about-layer .about-update, #about-layer .update-status, #about-layer .update-action').length,
      copy: document.querySelector('#about-layer').innerText
    }))()`);
    assert.deepEqual(aboutAudit.labels, ['版本', '项目主页', '许可证'], '关于只保留版本、项目主页和许可证');
    assert.deepEqual(aboutAudit.buttons, ['about-project', 'about-close'], '关于不再提供检查更新或 Release 按钮');
    assert.equal(aboutAudit.updateNodes, 0);
    assert.doesNotMatch(aboutAudit.copy, /软件更新|检查更新|发现新版本|GitHub Release/);
    assert.equal(await activeId(c), 'about-close', '打开后焦点在关闭按钮');
    // 真实 Tab 键：焦点只在对话框内循环，不落到背景的搜索框或语言按钮上。
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'about-project', 'Tab 从关闭回到项目主页');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'about-close', 'Tab 在对话框内循环');
    await pressKey(c, 'Tab', 'Tab', 9, 8);
    assert.equal(await activeId(c), 'about-project', 'Shift+Tab 反向回到项目主页');
    assert.equal(await ev(c, "document.querySelector('#about-layer').classList.contains('open')"), true, 'Tab 不会关闭对话框');
    await click(c, '#about-project');
    await waitFor(c, `window.__mock.opened.length === 1`, 'project opened');
    assert.deepEqual(await ev(c, 'window.__mock.opened'), ['https://github.com/ayukyo/remote-helper']);
    const openCall = (await calls(c)).filter(x => x.url === '/api/open-project').pop();
    assert.equal(openCall.method, 'POST');
    assert.equal(openCall.token, TOKEN);
    await ev(c, `document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
    await waitFor(c, `!document.querySelector('#about-layer').classList.contains('open')`, 'about closed');
    assert.equal(await ev(c, "document.activeElement && document.activeElement.id"), 'about-btn', '关闭后焦点回到关于');

    await ev(c, 'window.__mock.failOpen = true');
    await click(c, '#about-btn');
    await click(c, '#about-project');
    await waitFor(c, `document.querySelector('.toast') && document.querySelector('.toast').textContent.includes('打开项目主页失败')`, 'open failure toast');
    await click(c, '.toast [data-toast="close"]');
    await waitFor(c, `!document.querySelector('.toast')`, 'toast dismissed');
    await click(c, '#about-close');

    await click(c, '[data-language="en"]');
    await waitFor(c, `document.documentElement.lang === 'en'`, 'language en');
    await waitMs(c, 120);
    await click(c, '#about-btn');
    assert.equal(await text(c, '#about-version-label'), 'Version');
    assert.equal(await text(c, '.about-hero .dlg-sub'), 'Remote desktop connection manager.');
    assert.equal(await text(c, '#about-close'), 'Close');
    assert.doesNotMatch(await text(c, '#about-layer'), /software update|check for updates|view on GitHub/i);
    assert.deepEqual(await untranslated(c), [], '英文关于没有遗漏的中文');
    await click(c, '#about-close');
    await ev(c, "localStorage.removeItem('remote-helper.language')");
  });

  await scenario('更新提醒：启动自动检查，发现新版本才显示图标，点击才打开固定 Release', async open => {
    const c = await open({ mockOptions: { update: 'available', updateDelay: 1500, releaseDelay: 350 } });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    let log = await calls(c);
    assert.deepEqual(log.map(x => x.method + ' ' + x.url), ['GET /api/bootstrap', 'GET /api/update-check'], '未点击检查就已自动发起查询');
    assert.equal(await ev(c, "document.querySelector('#update-reminder').hidden"), true, '查询完成前不提前提示新版本');
    assert.equal(await ev(c, "window.__mock.opened.length"), 0, '查询不会自动打开浏览器');
    await click(c, '#about-btn');
    await waitFor(c, `document.querySelector('#about-layer').classList.contains('open')`, 'about during check');
    assert.equal(await ev(c, "document.querySelectorAll('#about-layer .about-update, #about-layer #about-check-update, #about-layer #about-open-release').length"), 0, '自动检查期间关于弹窗不显示更新控件');
    assert.equal(await ev(c, "document.querySelector('#update-reminder').hidden"), true, '检查未完成前侧栏不提前提示');
    await click(c, '#about-close');
    await waitFor(c, `document.querySelector('#update-reminder').hidden === false`, 'available reminder', 5000);
    assert.equal(await text(c, '#update-reminder-version'), 'v1.13.0');
    assert.match(await text(c, '#update-reminder'), /发现新版本\s*v1\.13\.0[\s\S]*点击前往 GitHub Release/);
    assert.equal(await count(c, '#update-reminder .update-reminder-icon svg'), 1, '提醒带更新图标');
    assert.equal(await ev(c, "getComputedStyle(document.querySelector('#update-reminder')).display !== 'none'"), true);
    assert.deepEqual(await ev(c, 'window.__mock.opened'), [], '仅显示提醒，不自动打开页面');
    log = await calls(c);
    assert.deepEqual(log.map(x => x.method + ' ' + x.url), ['GET /api/bootstrap', 'GET /api/update-check']);
    const clicked = await ev(c, `(() => { const b = document.querySelector('#update-reminder'); b.click(); b.click(); return { disabled: b.disabled }; })()`);
    assert.equal(clicked.disabled, true, '打开期间禁用提醒，防止重复点击');
    assert.equal(await ev(c, "window.__mock.opened.length"), 0, '浏览器页面尚未打开时仍保持可重试');
    await waitFor(c, `window.__mock.calls.filter(x => x.url === '/api/open-release').length === 1`, 'one release open request');
    const openedCall = (await calls(c)).find(x => x.url === '/api/open-release');
    assert.equal(openedCall.method, 'POST');
    assert.equal(openedCall.token, TOKEN);
    assert.deepEqual(openedCall.body, {}, '只通知后端打开已核验的发布页，不传任意 URL');
    await waitFor(c, `window.__mock.opened.length === 1`, 'release opened');
    assert.deepEqual(await ev(c, 'window.__mock.opened'), ['https://github.com/ayukyo/remote-helper/releases/tag/v1.13.0']);
    await waitFor(c, `document.querySelector('#update-reminder').disabled === false`, 'reminder re-enabled');
    assert.equal(await ev(c, "window.__mock.calls.filter(x => x.url === '/api/open-release').length"), 1, '双击只打开一次');
    log = await calls(c);
    assert.deepEqual(log.map(x => x.method + ' ' + x.url), ['GET /api/bootstrap', 'GET /api/update-check', 'POST /api/open-release']);
    assert.equal(log.some(x => /download|install|connect/i.test(x.url)), false, '检查与打开过程不下载、不安装、不连接设备');

    await click(c, '#about-btn');
    await waitFor(c, `document.querySelector('#about-layer').classList.contains('open')`, 'about available');
    assert.equal(await ev(c, "document.querySelectorAll('#about-layer .about-update, #about-layer #about-check-update, #about-layer #about-open-release').length"), 0, '有更新时关于弹窗也不重复显示入口');
    assert.equal(await ev(c, "document.querySelector('#update-reminder').hidden === false && document.querySelector('#update-reminder').disabled === false"), true, '侧栏更新入口保持可用');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'about-project');
    await pressKey(c, 'Tab', 'Tab', 9);
    assert.equal(await activeId(c), 'about-close', '有更新时关于仍只有项目主页和关闭可聚焦');
    await pressKey(c, 'Tab', 'Tab', 9, 8);
    assert.equal(await activeId(c), 'about-project');
    assert.equal((await calls(c)).filter(x => x.url === '/api/update-check').length, 1, '关于弹窗不会重复触发更新检查');
    assert.equal(await ev(c, 'window.__mock.opened.length'), 1, '打开关于不会额外打开发布页');
    await click(c, '#about-close');
    await switchLanguage(c, 'en');
    assert.match(await text(c, '#update-reminder'), /Update available\s*v1\.13\.0[\s\S]*View release on GitHub/);
    assert.deepEqual(await untranslated(c), [], '新版本提醒与关于弹窗英文无遗漏');
    await click(c, '#about-btn');
    assert.deepEqual(await ev(c, "[...document.querySelectorAll('#about-layer dt')].map(x => x.textContent)"), ['Version', 'Project', 'License']);
    await click(c, '#about-close');
    await ev(c, "localStorage.removeItem('remote-helper.language')");
  });

  await scenario('更新检查：不可用或异常发布地址保持静默，侧栏不生成入口', async open => {
    const c = await open({ mockOptions: { update: 'unavailable' } });
    await waitFor(c, `window.__mock.updateCompleted === 1`, 'unavailable response');
    await waitMs(c, 50);
    assert.equal(await ev(c, "document.querySelector('#update-reminder').hidden"), true);
    assert.equal(await count(c, '.toast'), 0, '后台检查不可用时不弹窗打扰');
    assert.deepEqual(await ev(c, 'window.__mock.opened'), []);
    await click(c, '#about-btn');
    await waitFor(c, `document.querySelector('#about-layer').classList.contains('open')`, 'about unavailable');
    assert.equal(await ev(c, "document.querySelectorAll('#about-layer .about-update, #about-layer #about-check-update, #about-layer #about-open-release').length"), 0, '失败后关于也没有更新入口');
    assert.equal(await ev(c, "document.querySelector('#update-reminder').hidden"), true);
    await click(c, '#about-close');

    const bad = await open({ mockOptions: { update: 'invalid-url' } });
    await waitFor(bad, `window.__mock.updateCompleted === 1`, 'bad URL response');
    await waitMs(bad, 50);
    assert.equal(await ev(bad, "document.querySelector('#update-reminder').hidden"), true, '仅接受项目 releases/tag 地址');
    await click(bad, '#about-btn');
    assert.equal(await ev(bad, "document.querySelectorAll('#about-layer .about-update, #about-layer #about-check-update, #about-layer #about-open-release').length"), 0);
    assert.deepEqual(await ev(bad, 'window.__mock.opened'), []);
    await click(bad, '#about-close');
  });

  await scenario('更新提醒：浏览器打开失败时可重试，不误报成功', async open => {
    const c = await open({ mockOptions: { update: 'available', releaseFail: true } });
    await waitFor(c, `document.querySelector('#update-reminder').hidden === false`, 'available reminder');
    await click(c, '#update-reminder');
    await waitFor(c, `document.querySelector('.toast') && document.querySelector('.toast').textContent.includes('打开 Release 页面失败')`, 'release failure toast');
    assert.match(await text(c, '.toast'), /无法打开浏览器，请手动访问 Release 页面/);
    assert.deepEqual(await ev(c, 'window.__mock.opened'), [], '系统浏览器未打开时不伪报成功');
    assert.equal(await ev(c, "document.querySelector('#update-reminder').hidden === false && document.querySelector('#update-reminder').disabled === false"), true, '失败后仍可重试');
    await click(c, '.toast [data-toast="close"]');
    await waitFor(c, `!document.querySelector('.toast')`, 'toast dismissed');
    await ev(c, 'window.__mock.releaseFail = false; true');
    await click(c, '#update-reminder');
    await waitFor(c, `window.__mock.opened.length === 1`, 'retry opened release');
    assert.deepEqual(await ev(c, 'window.__mock.opened'), ['https://github.com/ayukyo/remote-helper/releases/tag/v1.13.0']);
    assert.equal(await ev(c, "window.__mock.calls.filter(x => x.url === '/api/open-release').length"), 2, '失败一次后重试成功一次');
  });

  await scenario('更新提醒：紧凑窗口不挤压图标、不溢出且可点击；关于弹窗完整可见', async open => {
    const c = await open({ mockOptions: { update: 'available' } });
    await waitFor(c, `document.querySelector('#update-reminder').hidden === false`, 'available reminder');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 760, height: 520, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 120);
    const layout = await ev(c, `(() => {
      const b = document.querySelector('#update-reminder'), svg = b.querySelector('.update-reminder-icon svg');
      const r = b.getBoundingClientRect(), ir = svg.getBoundingClientRect(), aside = document.querySelector('aside').getBoundingClientRect();
      return { top: r.top, bottom: r.bottom, right: r.right, left: r.left, width: r.width, height: r.height,
        iconWidth: ir.width, iconHeight: ir.height, display: getComputedStyle(svg).display,
        noX: b.scrollWidth <= b.clientWidth && document.documentElement.scrollWidth <= document.documentElement.clientWidth,
        asideNoX: document.querySelector('aside').scrollWidth <= document.querySelector('aside').clientWidth,
        hit: b.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)),
        bodyScroll: document.documentElement.scrollWidth <= innerWidth, docHeight: document.documentElement.scrollHeight, asideBottom: aside.bottom };
    })()`);
    assert.ok(layout.height >= 38 && layout.top >= 0 && layout.bottom <= 520, '提醒完整位于紧凑窗口内');
    assert.ok(layout.left >= 0 && layout.right <= 760, '提醒不越过紧凑窗口左右边缘');
    assert.ok(layout.iconWidth >= 14 && layout.iconHeight >= 14 && layout.display !== 'none', '新版本图标未被挤压或隐藏');
    assert.equal(layout.noX && layout.asideNoX && layout.bodyScroll, true, '有提醒时紧凑窗口无横向溢出');
    assert.equal(layout.hit, true, '提醒未被遮挡，可以点击');
    await click(c, '#about-btn');
    await waitFor(c, `document.querySelector('#about-layer').classList.contains('open')`, 'compact about');
    const about = await ev(c, `(() => {
      const d = document.querySelector('#about-layer .dialog'), r = d.getBoundingClientRect();
      const buttons = ['about-close', 'about-project'].map(id => {
        const b = document.getElementById(id), br = b.getBoundingClientRect();
        return { id, visible: !!b.getClientRects().length, top: br.top, bottom: br.bottom, left: br.left, right: br.right,
          noX: b.scrollWidth <= b.clientWidth + 1, inside: br.left >= r.left - 1 && br.right <= r.right + 1 && br.top >= r.top - 1 && br.bottom <= r.bottom + 1 };
      });
      return { top: r.top, bottom: r.bottom, left: r.left, right: r.right, dialogNoX: d.scrollWidth <= d.clientWidth, scrolls: d.scrollHeight > d.clientHeight, buttons };
    })()`);
    assert.ok(about.top >= 0 && about.bottom <= 520 && about.left >= 0 && about.right <= 760, '关于弹窗在紧凑窗口内完整显示');
    assert.equal(about.dialogNoX, true, '关于弹窗不横向溢出');
    assert.equal(await ev(c, "document.querySelectorAll('#about-layer .about-update, #about-layer #about-check-update, #about-layer #about-open-release').length"), 0, '紧凑窗口的关于弹窗不含更新入口');
    for (const button of about.buttons) {
      assert.equal(button.visible, true, button.id + ' 应可见');
      assert.equal(button.noX, true, button.id + ' 文案不横向截断');
      assert.equal(button.inside, true, button.id + ' 应位于弹窗内');
    }
    await click(c, '#about-close');
    await click(c, '#update-reminder');
    await waitFor(c, `window.__mock.opened.length === 1`, 'compact sidebar release click');
  });

  await scenario('更新提醒：高 DPI 常规窗口有提醒时侧栏完整显示，主区域独立滚动', async open => {
    const c = await open({ mockOptions: { update: 'available' } });
    await waitFor(c, `document.querySelector('#update-reminder').hidden === false`, 'available reminder');
    // 175% scaling on a 1920x1200-class window leaves about 1082x645 CSS pixels.
    await c.send('Emulation.setDeviceMetricsOverride', { width: 1082, height: 645, deviceScaleFactor: 1.75, mobile: false });
    await waitMs(c, 120);
    const layout = await ev(c, `(() => {
      const reminder = document.querySelector('#update-reminder'), note = document.querySelector('.cache-note'), main = document.querySelector('main');
      const rr = reminder.getBoundingClientRect(), nr = note.getBoundingClientRect();
      return { overflow: document.documentElement.scrollHeight - document.documentElement.clientHeight,
        reminderTop: rr.top, reminderBottom: rr.bottom,
        noteTop: nr.top, noteBottom: nr.bottom,
        noteHit: reminder.parentElement.contains(document.elementFromPoint(nr.left + nr.width / 2, nr.top + nr.height / 2)),
        version: document.querySelector('#update-reminder-version').textContent,
        copy: reminder.innerText,
        mainScrolls: main.scrollHeight > main.clientHeight + 1 };
    })()`);
    assert.equal(layout.version, 'v1.13.0');
    assert.ok(layout.overflow <= 1, `有更新提醒时页面不应出现纵向滚动，实际多出 ${layout.overflow}px`);
    assert.equal(layout.noteHit, true, '侧栏隐私提示仍在视口内可见');
    assert.ok(layout.reminderTop >= 0 && layout.reminderBottom <= 645 && layout.noteBottom <= 645, '提醒和隐私提示均完整位于视口内');
    assert.match(layout.copy, /发现新版本/);
    assert.match(layout.copy, /Release|发布/);
    assert.equal(layout.mainScrolls, true, '卡片较多时由主区域内部滚动');
    const footer = await ev(c, `(() => {
      const main = document.querySelector('main'), foot = document.querySelector('.main-foot');
      main.scrollTop = main.scrollHeight;
      const fr = foot.getBoundingClientRect(), mr = main.getBoundingClientRect();
      return { visible: fr.top >= mr.top && fr.bottom <= mr.bottom + 0.5 && fr.bottom <= innerHeight,
        pageStillFits: document.documentElement.scrollHeight <= document.documentElement.clientHeight + 1 };
    })()`);
    assert.equal(footer.visible, true, '主区域滚动到底后页脚完整可见');
    assert.equal(footer.pageStillFits, true, '主区域滚动不带动整页和侧栏');
  });

  await scenario('原生窗口最大化：高高度视口内容超出时最后一行可滚动看完整', async open => {
    const extra = Array.from({ length: 8 }, (_, i) => ({
      id: 'scroll-' + i, alias: '滚动验证设备 ' + (i + 1), host: '198.51.100.' + (i + 1), port: 3389,
      username: 'demo', group: '直连', pinned: false, hasPassword: true, lastConnectedAt: null, createdAt: 1700000000000 + i
    }));
    // nativeHost 激活生产页面的 data-frameless 分支；1000px 高于旧的 860px 滚动断点。
    const c = await open({ nativeHost: true, mockOptions: { records: extra } });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 13`, 'enough cards to scroll');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 1366, height: 1000, deviceScaleFactor: 1, mobile: false });
    await ev(c, `window.dispatchEvent(new CustomEvent('rh-window-state', { detail: { maximized: true } }))`);
    await waitMs(c, 150);
    const layout = await ev(c, `(() => {
      const main = document.querySelector('.main'), grid = document.querySelector('#grid'), foot = document.querySelector('.main-foot');
      const cards = Array.from(grid.querySelectorAll('.card'));
      const last = cards.at(-1), lr = last.getBoundingClientRect(), mr = main.getBoundingClientRect(), fr = foot.getBoundingClientRect();
      main.scrollTop = 0;
      const initialScroll = main.scrollTop, overflow = main.scrollHeight - main.clientHeight;
      main.scrollTop = main.scrollHeight;
      const after = Array.from(grid.querySelectorAll('.card')).at(-1).getBoundingClientRect(), footer = foot.getBoundingClientRect();
      return { frameless: document.documentElement.dataset.frameless, maximized: document.documentElement.dataset.windowMaximized,
        overflowY: getComputedStyle(main).overflowY, overflow, initialScroll, scrollTop: main.scrollTop,
        mainTop: mr.top, mainBottom: mr.bottom, lastTop: lr.top, lastBottom: lr.bottom, visibleLast: lr.top >= mr.top && lr.bottom <= mr.bottom + 1,
        afterTop: after.top, afterBottom: after.bottom, afterVisible: after.top >= mr.top && after.bottom <= mr.bottom + 1,
        footerTop: footer.top, footerBottom: footer.bottom, footerVisible: footer.top >= mr.top && footer.bottom <= mr.bottom + 1 && footer.bottom <= innerHeight,
        pageFits: document.documentElement.scrollHeight <= document.documentElement.clientHeight + 1,
        sideStillVisible: document.querySelector('.side').getBoundingClientRect().top >= 0 };
    })()`);
    assert.equal(layout.frameless, '1');
    assert.equal(layout.maximized, '1');
    assert.equal(layout.overflowY, 'auto', '原生主区域可纵向滚动');
    assert.ok(layout.overflow > 0, '测试场景必须有超出视口的卡片内容');
    assert.equal(layout.initialScroll, 0, '初始位于顶部');
    assert.ok(layout.scrollTop > 0 && near(layout.scrollTop, layout.overflow, 1), '能滚动到底部');
    assert.equal(layout.visibleLast, false, '滚动前最后一行位于视口外，非被裁切在可视区底部');
    assert.equal(layout.afterVisible, true, '滚动到底后最后一行完整可见');
    assert.equal(layout.footerVisible, true, '页脚完整位于主区域及窗口内');
    assert.equal(layout.pageFits, true, '滚动仅发生在主区域，不带动整页');
    assert.equal(layout.sideStillVisible, true, '侧栏保持可见');
  });

  await scenario('紧凑窗口：默认表单无需滚动，展开说明后可读完，失败弹窗不溢出', async open => {
    const c = await open();
    await c.send('Emulation.setDeviceMetricsOverride', { width: 760, height: 520, deviceScaleFactor: 1, mobile: false });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'compact cards');
    assert.equal(await ev(c, 'document.documentElement.scrollWidth <= document.documentElement.clientWidth'), true, '工作台无横向滚动');
    await click(c, '#new-btn');
    await setInput(c, '#f-address', 'demo@192.0.2.47');
    await setInput(c, '#f-alias', '示例工作站 · 自动准备');
    await setInput(c, '#f-password', 'synthetic-demo-password');
    await ev(c, "document.querySelector('#f-auto-prepare').click()");
    await waitMs(c, 300);
    const top = await ev(c, `(() => {
      const d = document.querySelector('.dialog'), foot = d.querySelector('.dlg-foot'), button = document.querySelector('#primary-btn');
      const dr = d.getBoundingClientRect(), fr = foot.getBoundingClientRect(), br = button.getBoundingClientRect();
      return { dialogTop: dr.top, dialogBottom: dr.bottom, dialogClient: d.clientHeight, dialogScroll: d.scrollHeight, dialogScrolls: d.scrollHeight > d.clientHeight, footTop: fr.top, footBottom: fr.bottom, buttonTop: br.top, buttonBottom: br.bottom, buttonHit: button.contains(document.elementFromPoint(br.left + br.width / 2, br.top + br.height / 2)), noX: d.scrollWidth <= d.clientWidth, openDetails: Array.from(d.querySelectorAll('details')).filter(x => x.open).length };
    })()`);
    assert.equal(top.openDetails, 0, '补充说明默认收起');
    assert.equal(top.dialogScrolls, false, '默认表单无需滚动即可看完 ' + JSON.stringify(top));
    assert.equal(top.noX, true, '表单无横向溢出');
    assert.ok(top.dialogTop >= 0 && top.dialogBottom <= 520, '表单不超出窗口');
    assert.ok(top.footTop >= 0 && top.footBottom <= 520, '底部操作栏完整显示');
    assert.ok(top.buttonTop >= 0 && top.buttonBottom <= 520 && top.buttonHit, '保存并连接按钮可见且可点击');
    assert.equal(await text(c, '.auto-prepare label b'), '自动准备远程桌面');
    assert.equal(await text(c, '.auto-prepare small'), '需要时通过 SSH 自动配置，可能要几分钟。');
    assert.equal(await text(c, '.privacy summary'), '密码与权限说明');
    assert.equal(await text(c, '#pw-hint'), '');
    assert.ok((await text(c, '#auto-prepare-copy')).length > 80, '自动准备的完整说明仍可查阅');
    assert.ok((await text(c, '#privacy-copy')).length > 80, '密码与权限完整说明仍可查阅');
    assert.equal(await ev(c, "document.querySelector('#f-password').placeholder"), '可留空');
    const peekGeometry = `(() => {
      const input = document.querySelector('#f-password'), peek = document.querySelector('#peek');
      const i = input.getBoundingClientRect(), b = peek.getBoundingClientRect();
      return { wrapped: input.parentElement.classList.contains('input-wrap') && input.parentElement.contains(peek), relative: getComputedStyle(input.parentElement).position, inside: b.left >= i.left && b.right <= i.right && b.top >= i.top && b.bottom <= i.bottom };
    })()`;
    assert.deepEqual(await ev(c, peekGeometry), { wrapped: true, relative: 'relative', inside: true }, '显示密码按钮锚定在输入框内');

    await click(c, '.policy-detail summary');
    await waitFor(c, `document.querySelector('.policy-detail').open`, 'auto-prepare details open');
    await click(c, '.privacy summary');
    await waitFor(c, `document.querySelector('.privacy details').open`, 'privacy details open');
    assert.equal(await ev(c, `(() => { const input = document.querySelector('#f-password').getBoundingClientRect(), peek = document.querySelector('#peek').getBoundingClientRect(); return peek.left >= input.left && peek.right <= input.right && peek.top >= input.top && peek.bottom <= input.bottom; })()`), true, '展开说明及滚动后显示密码按钮仍在输入框内');
    const bottom = await ev(c, `(() => {
      const d = document.querySelector('.dialog'); d.scrollTop = d.scrollHeight;
      const note = d.querySelector('.privacy').getBoundingClientRect(), foot = d.querySelector('.dlg-foot').getBoundingClientRect();
      return { noteBottom: note.bottom, footTop: foot.top, scrollTop: d.scrollTop, policyOpen: d.querySelector('.policy-detail').open, privacyOpen: d.querySelector('.privacy details').open };
    })()`);
    assert.equal(bottom.policyOpen && bottom.privacyOpen, true, '可手动展开补充说明');
    assert.ok(bottom.scrollTop > 0, '展开后可滚动查看完整说明');
    assert.match(await text(c, '#auto-prepare-copy'), /SSH/);
    assert.match(await text(c, '#privacy-copy'), /Jetson Orin NX[\s\S]*keyring-password/);
    assert.ok(bottom.noteBottom <= bottom.footTop + 1, '滚到底部后说明可完整露出且不被操作栏遮挡');
    await pressOn(c, 'body', 'Escape');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'compact form closed');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'compact form reopened');
    assert.deepEqual(await ev(c, `(() => { const d = document.querySelector('#form'); return { scrollTop: d.scrollTop, openDetails: d.querySelectorAll('details[open]').length, titleTop: d.querySelector('#dlg-title').getBoundingClientRect().top, dialogTop: d.getBoundingClientRect().top }; })()`).then(v => ({ scrollTop: v.scrollTop, openDetails: v.openDetails, titleVisible: v.titleTop >= v.dialogTop })), { scrollTop: 0, openDetails: 0, titleVisible: true }, '再次打开的新增表单回到顶部，帮助说明恢复默认收起');
    await pressOn(c, 'body', 'Escape');
    await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, 'reopened compact form closed');

    await ev(c, "window.__mock.failConnect = true");
    await click(c, '.card[data-id="seed-win-build"] [data-action="connect"]');
    await waitFor(c, `document.querySelector('#failure-layer').classList.contains('open')`, 'compact failure dialog');
    const fail = await ev(c, `(() => {
      const d = document.querySelector('.failure-dialog'), r = d.getBoundingClientRect(), b = document.querySelector('#failure-retry').getBoundingClientRect();
      return { top: r.top, bottom: r.bottom, inside: r.top >= 0 && r.bottom <= 520, retry: b.top >= 0 && b.bottom <= 520 && document.querySelector('#failure-retry').contains(document.elementFromPoint(b.left + b.width / 2, b.top + b.height / 2)), noX: d.scrollWidth <= d.clientWidth };
    })()`);
    assert.equal(fail.inside, true, '失败弹窗完整位于窗口内');
    assert.equal(fail.retry, true, '重新尝试按钮可见且可点击');
    assert.equal(fail.noX, true, '失败弹窗无横向溢出');
  });

  await scenario('远端截图：请求期间防重复，预览在本机、可打开图片与目录，失败后恢复操作', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'action cards');
    assert.deepEqual(await ev(c, `Array.from(document.querySelector('.card[data-id="seed-orin-nx"] .card-ops').children).map(b => b.dataset.action)`), ['reboot', 'screenshot', 'workspace'], '重启按钮位于截图按钮之前，SSH 仍排在后面');
    await ev(c, `window.__mock.shotDelay = 350`);
    await ev(c, `(() => { const a = document.querySelector('.card[data-id="seed-orin-nx"] [data-action="screenshot"]'); const b = document.querySelector('.card[data-id="seed-perception"] [data-action="screenshot"]'); a.click(); b.click(); return true; })()`);
    await waitFor(c, `window.__mock.actionCalls.filter(x => x.action === 'screenshot').length === 1`, 'one screenshot request');
    const busy = await ev(c, `(() => ({
      label: document.querySelector('.card[data-id="seed-orin-nx"] [data-action="screenshot"]').innerText,
      disabled: Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]')).every(b => b.disabled),
      total: document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]').length
    }))()`);
    assert.match(busy.label, /截取中/);
    assert.equal(busy.disabled, true, '截图期间所有远端操作按钮均禁用');
    assert.equal(busy.total, 10, '每张卡片都提供远端截图和重启按钮');
    await waitFor(c, `document.querySelector('#screenshot-layer').classList.contains('open')`, 'screenshot preview opens', 5000);
    assert.equal(await text(c, '#screenshot-title'), '远端屏幕截图');
    assert.equal(await ev(c, `document.querySelector('#screenshot-preview img').alt`), '远端桌面截图预览');
    assert.match(await ev(c, `document.querySelector('#screenshot-preview img').src`), /^data:image\/png;base64,/);
    assert.match(await text(c, '#screenshot-meta'), /1920 × 1080[\s\S]*24 KB[\s\S]*保存于本机截图目录[\s\S]*remote-seed-orin-nx\.png/);
    const shotCall = await ev(c, `window.__mock.actionCalls.find(x => x.action === 'screenshot')`);
    assert.deepEqual(shotCall, { method: 'POST', url: '/api/records/seed-orin-nx/screenshot', id: 'seed-orin-nx', action: 'screenshot', body: {} });
    assert.equal(await ev(c, `window.__mock.actionCalls.some(x => x.action === 'reboot')`), false, '截图不会触发重启');
    assert.equal(await ev(c, `window.__mock.actionCalls.filter(x => x.action === 'screenshot').length`), 1, '重复点击未发送第二次截图');

    await ev(c, `window.__mock.shotOpenFail = true`);
    await click(c, '#screenshot-open');
    await waitFor(c, `Array.from(document.querySelectorAll('.toast')).some(t => t.innerText.includes('无法打开截图'))`, 'open screenshot failure toast');
    await waitFor(c, `!document.querySelector('#screenshot-open').disabled`, 'open screenshot button restored');
    await ev(c, `window.__mock.shotOpenFail = false`);
    await click(c, '#screenshot-folder');
    await waitFor(c, `window.__mock.actionCalls.filter(x => x.url === '/api/screenshots/open').length === 2`, 'folder open request');
    const opens = await ev(c, `window.__mock.actionCalls.filter(x => x.url === '/api/screenshots/open')`);
    assert.equal(opens[0].body.folder, false);
    assert.equal(opens[1].body.folder, true);
    assert.equal(opens[0].body.path, opens[1].body.path, '打开图片和目录指向同一份本机截图');
    assert.match(opens[0].body.path, /remote-seed-orin-nx\.png$/);
    assert.equal(await ev(c, `document.querySelector('#screenshot-layer').classList.contains('open')`), true);
    await pressOn(c, 'body', 'Escape');
    await waitFor(c, `!document.querySelector('#screenshot-layer').classList.contains('open')`, 'screenshot dialog closed');
    assert.equal(await count(c, '#screenshot-preview img'), 0, '关闭后不保留截图预览图像');
    assert.equal(await ev(c, `document.querySelector('.card[data-id="seed-orin-nx"] [data-action="screenshot"]').disabled`), false, '关闭预览后按钮恢复');

    await ev(c, `window.__mock.shotDelay = 0; window.__mock.shotFail = { status: 504, code: 'SCREENSHOT_FAILED', message: '远端截图失败（模拟）' }`);
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="screenshot"]');
    await waitFor(c, `Array.from(document.querySelectorAll('.toast')).some(t => t.innerText.includes('截图失败'))`, 'screenshot failure toast');
    assert.match(await ev(c, `Array.from(document.querySelectorAll('.toast')).find(t => t.innerText.includes('截图失败')).innerText`), /远端截图失败（模拟）/);
    await waitFor(c, `Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]')).every(b => !b.disabled)`, 'buttons restored after screenshot failure');
    assert.equal(await ev(c, `document.querySelector('#screenshot-layer').classList.contains('open')`), false, '失败时不展示旧或伪造预览');
  });

  await scenario('远端重启：取消和 Esc 不发请求，明确确认只发一次并锁定操作，失败后恢复', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'reboot cards');
    const actions = () => ev(c, `window.__mock.actionCalls.length`);
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="reboot"]');
    await waitFor(c, `document.querySelector('#reboot-layer').classList.contains('open')`, 'reboot confirmation opens');
    assert.equal(await text(c, '#reboot-title'), '重启远端设备？');
    assert.match(await text(c, '#reboot-target'), /192\.0\.2\.47/);
    assert.equal(await activeId(c), 'reboot-cancel', '默认焦点在安全的取消按钮');
    assert.equal(await actions(), 0, '仅打开确认框不发送请求');
    await click(c, '#reboot-cancel');
    await waitFor(c, `!document.querySelector('#reboot-layer').classList.contains('open')`, 'reboot cancelled');
    assert.equal(await actions(), 0, '取消不发送请求');
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="reboot"]');
    await waitFor(c, `document.querySelector('#reboot-layer').classList.contains('open')`, 'reboot confirmation reopened');
    await pressOn(c, 'body', 'Escape');
    await waitFor(c, `!document.querySelector('#reboot-layer').classList.contains('open')`, 'reboot closed by Escape');
    assert.equal(await actions(), 0, 'Esc 不发送请求');

    await ev(c, `window.__mock.rebootDelay = 300`);
    await click(c, '.card[data-id="seed-perception"] [data-action="reboot"]');
    await waitFor(c, `document.querySelector('#reboot-layer').classList.contains('open')`, 'reboot confirmation for dispatch');
    assert.match(await text(c, '#reboot-target'), /192\.0\.2\.82/);
    await ev(c, `(() => { const b = document.querySelector('#reboot-confirm'); b.click(); b.click(); return true; })()`);
    await waitFor(c, `window.__mock.actionCalls.length === 1`, 'one reboot request');
    const pending = await ev(c, `(() => ({
      cancel: document.querySelector('#reboot-cancel').disabled, confirm: document.querySelector('#reboot-confirm').disabled,
      label: document.querySelector('.card[data-id="seed-perception"] [data-action="reboot"]').innerText,
      ops: Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]')).every(b => b.disabled)
    }))()`);
    assert.deepEqual(pending, { cancel: true, confirm: true, label: '重启中…', ops: true });
    await pressOn(c, 'body', 'Escape');
    assert.equal(await ev(c, `document.querySelector('#reboot-layer').classList.contains('open')`), true, '重启请求发送后不可用 Esc 关闭');
    await waitFor(c, `Array.from(document.querySelectorAll('.toast')).some(t => t.innerText.includes('已发送重启请求'))`, 'reboot sent toast');
    assert.equal(await ev(c, `document.querySelector('#reboot-layer').classList.contains('open')`), false);
    const sent = await ev(c, `window.__mock.actionCalls`);
    assert.deepEqual(sent, [{ method: 'POST', url: '/api/records/seed-perception/reboot', id: 'seed-perception', action: 'reboot', body: { confirmed: true } }], '只发送一次明确确认，未误操作其他设备');
    assert.match(await ev(c, `Array.from(document.querySelectorAll('.toast')).find(t => t.innerText.includes('已发送重启请求')).innerText`), /192\.0\.2\.82/);
    await waitFor(c, `Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]')).every(b => !b.disabled)`, 'buttons restored after reboot sent');

    await ev(c, `window.__mock.rebootDelay = 0; window.__mock.rebootFail = { status: 500, code: 'REBOOT_FAILED', message: '重启请求失败（模拟）' }`);
    await click(c, '.card[data-id="seed-win-build"] [data-action="reboot"]');
    await waitFor(c, `document.querySelector('#reboot-layer').classList.contains('open')`, 'failing reboot confirmation');
    await click(c, '#reboot-confirm');
    await waitFor(c, `Array.from(document.querySelectorAll('.toast')).some(t => t.innerText.includes('重启失败'))`, 'reboot failure toast');
    assert.match(await ev(c, `Array.from(document.querySelectorAll('.toast')).find(t => t.innerText.includes('重启失败')).innerText`), /重启请求失败（模拟）/);
    await waitFor(c, `!document.querySelector('#reboot-layer').classList.contains('open')`, 'failed reboot dialog dismissed');
    await waitFor(c, `Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]')).every(b => !b.disabled)`, 'buttons restored after reboot failure');
    assert.equal(await actions(), 2, '失败后未自动重试或向其他设备发送请求');
  });

  await scenario('SSH workspace: credentials guard, single request, operation lock and failure recovery', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'workspace cards');
    const ssh = id => `.card[data-id="${id}"] [data-action="workspace"]`;
    assert.equal(await ev(c, `document.querySelector('${ssh('seed-agx-eval')}').disabled`), true, 'workspace needs saved username and password');
    assert.equal(await ev(c, `document.querySelector('${ssh('seed-orin-nx')}').disabled`), false, 'saved credentials enable workspace');
    await ev(c, `window.__mock.sshDelay = 300`);
    await click(c, ssh('seed-orin-nx'));
    await waitFor(c, `window.__mock.actionCalls.length === 1`, 'workspace request sent');
    await ev(c, `(() => { for (const id of ['seed-perception', 'seed-win-build']) document.querySelector('.card[data-id="' + id + '"] [data-action="workspace"]').click(); return true; })()`);
    const pending = await ev(c, `({
      opening: !!document.querySelector('${ssh('seed-orin-nx')} .spin'),
      calls: window.__mock.actionCalls.length,
      locked: Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"], .op-btn[data-action="workspace"]')).every(b => b.disabled || b.closest('.card').dataset.id === 'seed-agx-eval')
    })`);
    assert.deepEqual(pending, { opening: true, calls: 1, locked: true }, 'opening workspace locks remote actions and sends one request');
    assert.deepEqual(await ev(c, `window.__mock.actionCalls`), [{ method: 'POST', url: '/api/records/seed-orin-nx/ssh-workspace', id: 'seed-orin-nx', action: 'workspace', body: {} }], 'only selected record receives workspace request');
    await waitFor(c, `!document.querySelector('${ssh('seed-orin-nx')} .spin') && !document.querySelector('${ssh('seed-orin-nx')}').disabled`, 'workspace button restored after success');
    assert.equal(await ev(c, `Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]')).every(b => !b.disabled)`), true, 'remote actions restored after workspace success');
    await ev(c, `window.__mock.sshDelay = 0; window.__mock.sshFail = { status: 502, code: 'SSH_AUTH_FAILED', message: 'SSH sign-in failed (mock)' }`);
    await click(c, ssh('seed-perception'));
    await waitFor(c, `window.__mock.actionCalls.length === 2`, 'workspace failure request sent');
    await waitFor(c, `Array.from(document.querySelectorAll('.toast')).length > 0`, 'workspace failure toast');
    await waitFor(c, `!document.querySelector('${ssh('seed-perception')} .spin') && !document.querySelector('${ssh('seed-perception')}').disabled`, 'workspace restored after failure');
    assert.equal(await ev(c, `Array.from(document.querySelectorAll('.op-btn[data-action="screenshot"], .op-btn[data-action="reboot"]')).every(b => !b.disabled)`), true, 'remote actions restored after workspace failure');
    assert.equal(await ev(c, `window.__mock.actionCalls.length`), 2, 'workspace failure is not retried or sent to another host');
  });

  // Screenshot of the actual production workspace (with mock data only, no passwords).
  let shot = null;
  try {
    shot = await openPage();
    await waitFor(shot, `document.querySelectorAll('#grid .card').length === 5`, 'shot cards');
    await waitMs(shot, 450);
    const png = await shot.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false });
    const docs = path.join(root, 'docs');
    if (!existsSync(docs)) mkdirSync(docs, { recursive: true });
    writeFileSync(path.join(docs, 'workspace-real.png'), Buffer.from(png.data, 'base64'));
    console.log('Saved docs/workspace-real.png');
    await click(shot, '[data-theme-choice="dark"]');
    await waitMs(shot, 450);
    const darkPng = await shot.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false });
    writeFileSync(path.join(docs, 'workspace-dark.png'), Buffer.from(darkPng.data, 'base64'));
    console.log('Saved docs/workspace-dark.png');
  } catch (err) {
    console.log('WARN screenshot failed: ' + String(err).split('\n')[0]);
  } finally {
    if (shot) shot.close();
  }

  // Visual regression shots for the compact window, long-content form and failure dialog.
  async function capture(name, width, height, prepare) {
    const c = await openPage();
    await c.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, name + ' cards');
    await prepare(c);
    await waitMs(c, 260);
    const layout = await ev(c, `({ sw: document.documentElement.scrollWidth, cw: document.documentElement.clientWidth, sh: document.documentElement.scrollHeight, ch: document.documentElement.clientHeight })`);
    const png = await c.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false });
    writeFileSync(path.join(root, 'docs', name + '.png'), Buffer.from(png.data, 'base64'));
    console.log('Saved docs/' + name + '.png ' + width + 'x' + height + ' layout=' + JSON.stringify(layout));
    c.close();
  }
  try {
    await capture('workspace-compact', 760, 520, async c => {});
    await capture('form-compact', 760, 520, async c => {
      await click(c, '#new-btn');
      await setInput(c, '#f-address', 'demo@192.0.2.47');
      await setInput(c, '#f-alias', '示例工作站 · 自动准备');
      await setInput(c, '#f-password', 'synthetic-demo-password');
      await ev(c, "document.querySelector('#f-auto-prepare').click()");
    });
    await capture('failure-compact', 760, 520, async c => {
      await ev(c, "window.__mock.failConnect = true");
      await click(c, '.card[data-id="seed-win-build"] [data-action="connect"]');
      await waitFor(c, `document.querySelector('#failure-layer').classList.contains('open')`, 'failure shot');
      await waitFor(c, `document.activeElement.id === 'failure-retry'`, 'failure review focus');
    });
  } catch (err) {
    console.log('WARN visual captures failed: ' + String(err).split('\n')[0]);
  }

  async function untranslated(c) {
    return ev(c, `(() => {
      const cjk = /[\\u3400-\\u9fff]/;
      const found = [];
      const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      while (walker.nextNode()) {
        const n = walker.currentNode;
        const p = n.parentElement;
        if (!p || p.closest('[data-no-translate], script, style')) continue;
        if (!p.getClientRects().length || getComputedStyle(p).visibility === 'hidden') continue;
        const value = n.nodeValue.trim();
        if (cjk.test(value)) found.push(value.slice(0, 160));
      }
      for (const el of document.querySelectorAll('[placeholder], [title], [aria-label]')) {
        if (el.closest('[data-no-translate]') || el.matches('[data-language]')) continue;
        // Card buttons compose a translated action with the original user-defined alias.
        if (el.matches('.card, .icon-btn, .op-btn')) continue;
        if (!el.getClientRects().length || getComputedStyle(el).visibility === 'hidden') continue;
        for (const name of ['placeholder', 'title', 'aria-label']) {
          const value = el.getAttribute(name);
          if (value && cjk.test(value)) found.push(name + ': ' + value.slice(0, 160));
        }
      }
      return [...new Set(found)];
    })()`);
  }
  await scenario('双语：默认中文；英文覆盖界面和提示属性，保留别名与用户输入，切回中文还原', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    assert.equal(await ev(c, "document.documentElement.lang"), 'zh-CN');
    assert.equal(await ev(c, "localStorage.getItem('remote-helper.language')"), null, '首次打开默认中文且不预写偏好');
    assert.equal(await text(c, '.lang-switch [data-language="zh"]'), '中文');
    assert.equal(await text(c, '.lang-switch [data-language="en"]'), 'English');
    assert.equal(await ev(c, "document.querySelector('.lang-switch [data-language=\"zh\"]').getAttribute('aria-pressed')"), 'true');
    await switchLanguage(c, 'en');
    assert.equal(await text(c, '#list-title'), 'All devices');
    assert.equal(await count(c, '.hero, .platform-box .cap'), 0, '英文界面同样不展示顶部提示块和“本机客户端”文案');
    assert.equal(await ev(c, "document.body.innerText.includes('Which device do you want') || document.body.innerText.includes('Local client')"), false);
    assert.equal(await count(c, '#reset-btn'), 0, '英文界面也不提供重复的退出入口');
    assert.deepEqual(await ev(c, "Array.from(document.querySelectorAll('.ghost-foot button')).map(button => button.textContent)"), ['Overview', 'Move config', 'Credential backup', 'About']);
    assert.equal(await text(c, '.lang-switch [data-language="zh"]'), '中文', '语言按钮本身的名称不翻译');
    assert.equal(await text(c, '.lang-switch [data-language="en"]'), 'English');
    assert.equal(await text(c, '.card[data-id="seed-orin-nx"] .card-alias'), 'Orin NX · 工位', '设备别名保持原样');
    assert.equal(await ev(c, "document.querySelector('#search').placeholder"), 'Search by name, address, or username…');
    assert.deepEqual(await untranslated(c), [], '英文界面没有遗漏的中文');
    await waitMs(c, 450);
    const englishShot = await c.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false });
    mkdirSync(path.join(root, 'docs'), { recursive: true });
    writeFileSync(path.join(root, 'docs', 'workspace-en.png'), Buffer.from(englishShot.data, 'base64'));
    console.log('Saved docs/workspace-en.png');
    await switchLanguage(c, 'zh');
    assert.equal(await text(c, '#list-title'), '全部设备');
    assert.equal(await count(c, '.hero, .platform-box .cap'), 0, '切回中文后顶部提示块仍不显示');
    assert.ok((await untranslated(c)).includes('新建连接'), '切回中文后原有界面文字恢复');
  });

  await scenario('双语：切换保留搜索、表单草稿与英文设备名；偏好刷新后仍生效', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await switchLanguage(c, 'en');
    assert.equal(await ev(c, "localStorage.getItem('remote-helper.language')"), 'en');
    await setInput(c, '#search', '感知算法机');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 1`, 'search filtered');
    await switchLanguage(c, 'zh');
    assert.equal(await ev(c, "document.querySelector('#search').value"), '感知算法机');
    assert.equal(await count(c, '#grid .card'), 1);
    await switchLanguage(c, 'en');
    await setInput(c, '#search', '');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog open');
    assert.equal(await ev(c, "document.querySelector('#f-address').placeholder"), 'username@192.0.2.47 or username:password@192.0.2.47', '英文地址示例使用 username 占位');
    await setInput(c, '#f-alias', 'GPU 工位 07');
    await setInput(c, '#f-address', 'demo@192.0.2.88:3390');
    await switchLanguage(c, 'en');
    assert.equal(await ev(c, "document.querySelector('#f-address').placeholder"), 'username@192.0.2.47 or username:password@192.0.2.47', '表单打开时切换英文也会更新地址示例');
    assert.equal(await text(c, '#dlg-title'), 'Add device');
    assert.equal(await text(c, '#kind-rdp b'), 'Standard Remote Desktop');
    assert.equal(await text(c, '#kind-rdp small'), 'RDP · Default port 3389');
    assert.equal(await text(c, '#kind-adb-vnc b'), 'RK Remote Desktop');
    assert.equal(await text(c, '#kind-adb-vnc small'), 'USB ADB · Built-in VNC');
    assert.equal(await ev(c, "document.querySelector('#f-alias').value"), 'GPU 工位 07');
    assert.equal(await ev(c, "document.querySelector('#f-address').value"), 'demo@192.0.2.88:3390');
    await switchLanguage(c, 'zh');
    assert.equal(await ev(c, "document.querySelector('#f-alias').value"), 'GPU 工位 07', '切回中文不重绘或清空表单');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'dialog still open');
    await switchLanguage(c, 'en');
    await click(c, '#dlg-close');
    const reloaded = await open();
    await waitFor(reloaded, `document.querySelectorAll('#grid .card').length === 5`, 'reloaded cards');
    assert.equal(await ev(reloaded, "document.documentElement.lang"), 'en', '刷新后记住英文');
    assert.equal(await text(reloaded, '#list-title'), 'All devices');
    assert.equal(await ev(reloaded, "localStorage.getItem('remote-helper.language')"), 'en');
    await switchLanguage(reloaded, 'zh');
    assert.equal(await text(reloaded, '#list-title'), '全部设备', '切回中文');
    assert.equal(await ev(reloaded, "localStorage.getItem('remote-helper.language')"), 'zh');
  });

  await scenario('双语：英文启动与失败反馈、Linux 隐私说明均可读', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cards');
    await switchLanguage(c, 'en');
    await ev(c, 'window.__mock.failConnect = true');
    await click(c, '.card[data-id="seed-win-build"] [data-action="connect"]');
    await waitFor(c, `document.querySelector('#failure-layer').classList.contains('open')`, 'failure dialog');
    assert.equal(await text(c, '#failure-title'), 'Connection failed');
    assert.match(await text(c, '#failure-reason'), /Windows Remote Desktop failed to start/);
    assert.match(await text(c, '#failure-hint'), /Make sure Windows Remote Desktop \(mstsc\.exe\) can run/);
    assert.equal(await text(c, '#failure-retry'), 'Try again');
    assert.equal(await text(c, '#failure-close'), 'Close');
    assert.deepEqual(await untranslated(c), [], '失败弹窗没有遗漏的中文');
    await click(c, '#failure-close');
    await ev(c, 'window.__mock.failConnect = false');
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="connect"]');
    await waitFor(c, `document.querySelector('.toast[data-kind="launch"]') !== null`, 'launch toast');
    assert.match(await text(c, '.toast[data-kind="launch"]'), /Remote desktop connection started/);
    assert.match(await text(c, '.toast[data-kind="launch"]'), /Orin NX · 工位/, '启动提示保留原别名');
    await click(c, '.toast[data-kind="launch"] [data-toast="close"]');
    await waitFor(c, `document.querySelector('.toast[data-kind="launch"]') === null`, 'toast dismissed');
    const linux = await open({ platform: 'linux' });
    await waitFor(linux, `document.querySelectorAll('#grid .card').length === 5`, 'linux cards');
    await switchLanguage(linux, 'en');
    await click(linux, '#new-btn');
    await waitFor(linux, `document.querySelector('#overlay').classList.contains('open')`, 'linux dialog');
    await click(linux, '.privacy summary');
    await waitFor(linux, `document.querySelector('.privacy details').open`, 'privacy details');
    assert.match(await text(linux, '#privacy-copy'), /System keyring \+ AES-256-GCM/);
    assert.match(await text(linux, '#privacy-copy'), /Jetson Orin NX[\s\S]*keyring-password/);
    assert.match(await text(linux, '#privacy-copy'), /front-end page\. Saved passwords are encrypted in the private local data directory by System keyring/, '英文说明按句分隔，加粗句与正文之间保留空格');
    assert.equal(await ev(linux, "window.RemoteHelperI18n.t('本机 0600 密钥文件 + AES-256-GCM')"), 'local 0600 key file + AES-256-GCM');
    assert.deepEqual(await untranslated(linux), [], 'Linux 隐私说明没有遗漏的中文');
    await switchLanguage(linux, 'zh');
  });

  await scenario('紧凑窗口：双语卡片底栏不遮挡操作，连接类型与密码提示完整可读', async open => {
    const c = await open();
    await c.send('Emulation.setDeviceMetricsOverride', { width: 720, height: 520, deviceScaleFactor: 1, mobile: false });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, '720 cards');
    const inputFits = input => ev(c, `(() => {
      const input = document.querySelector(${q(input)}), cs = getComputedStyle(input), ps = getComputedStyle(input, '::placeholder');
      const ctx = document.createElement('canvas').getContext('2d');
      ctx.font = (ps.fontWeight || cs.fontWeight) + ' ' + (ps.fontSize || cs.fontSize) + ' ' + (ps.fontFamily || cs.fontFamily);
      const needed = ctx.measureText(input.placeholder).width;
      // clientWidth for masked inputs differs between Edge builds on the CI
      // runner and local desktops. Measure the painted border box instead.
      const box = input.getBoundingClientRect();
      const available = box.width - parseFloat(cs.borderLeftWidth) - parseFloat(cs.borderRightWidth)
        - parseFloat(cs.paddingLeft) - parseFloat(cs.paddingRight);
      return { placeholder: input.placeholder, needed, available };
    })()`);
    for (const lang of ['zh', 'en']) {
      await switchLanguage(c, lang);
      const boards = await ev(c, `(() => {
        const rect = el => { const r = el.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom }; };
        return { noX: document.documentElement.scrollWidth <= document.documentElement.clientWidth, cards: Array.from(document.querySelectorAll('#grid .card')).map(card => {
          const foot = rect(card.querySelector('.card-foot')), meta = rect(card.querySelector('.foot-meta')), btn = rect(card.querySelector('.connect-btn'));
          const cred = rect(card.querySelector('.cred')), when = rect(card.querySelector('.when'));
          const apart = (a, b) => a.right <= b.left + 0.6 || b.right <= a.left + 0.6 || a.bottom <= b.top + 0.6 || b.bottom <= a.top + 0.6;
          return { id: card.dataset.id, overlap: !apart(meta, btn), metaInFoot: meta.left >= foot.left - 0.6 && meta.right <= foot.right + 0.6 && meta.bottom <= foot.bottom + 0.6,
            credInFoot: cred.left >= foot.left - 0.6 && cred.right <= foot.right + 0.6, whenInFoot: when.left >= foot.left - 0.6 && when.right <= foot.right + 0.6,
            credOverlap: !apart(cred, when) };
        }) };
      })()`);
      assert.equal(boards.noX, true, `${lang} 紧凑工作台无横向滚动`);
      for (const card of boards.cards) {
        assert.equal(card.overlap, false, `${lang} ${card.id}: 卡片元信息与连接按钮不重叠`);
        assert.equal(card.metaInFoot, true, `${lang} ${card.id}: 元信息保持在自己的卡片内`);
        assert.equal(card.credInFoot && card.whenInFoot, true, `${lang} ${card.id}: 存取状态与时间不越出卡片`);
        assert.equal(card.credOverlap, false, `${lang} ${card.id}: 存取状态与时间相互不遮挡`);
      }

      await click(c, '#new-btn');
      await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, lang + ' add form');
      const form = await ev(c, `(() => {
        const rect = el => { const r = el.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, hit: el.contains(document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)) }; };
        const d = document.querySelector('.dialog'), dr = rect(d), primary = rect(document.querySelector('#primary-btn'));
        return { top: dr.top, bottom: dr.bottom, noX: d.scrollWidth <= d.clientWidth, noY: d.scrollHeight <= d.clientHeight + 1, primaryInside: primary.top >= 0 && primary.bottom <= 520 && primary.hit,
          kinds: Array.from(document.querySelectorAll('.kind-btn')).map(btn => {
            const box = rect(btn), label = rect(btn.querySelector('b')), small = rect(btn.querySelector('small'));
            return { id: btn.id, left: box.left, right: box.right, labelLeft: label.left, labelRight: label.right, smallLeft: small.left, smallRight: small.right,
              labelNoOverflow: btn.querySelector('b').scrollWidth <= btn.querySelector('b').clientWidth + 1,
              smallHidden: getComputedStyle(btn.querySelector('small')).display === 'none', smallNoOverflow: btn.querySelector('small').scrollWidth <= btn.querySelector('small').clientWidth + 1 };
          }) };
      })()`);
      assert.equal(form.noX, true, lang + ' 表单无横向溢出');
      assert.equal(form.noY, true, lang + ' 默认表单无需滚动 ' + JSON.stringify(form));
      assert.ok(form.top >= 0 && form.bottom <= 520, lang + ' 表单完整位于窗口内');
      assert.equal(form.primaryInside, true, lang + ' 主操作可见可点击');
      assert.equal(form.kinds.length, 2);
      assert.ok(form.kinds[0].right <= form.kinds[1].left + 0.6, lang + ' 两种连接类型互不覆盖');
      for (const kind of form.kinds) {
        assert.ok(kind.labelLeft >= kind.left && kind.labelRight <= kind.right - 2, lang + ' ' + kind.id + ': 类型标题在自己的按钮内');
        assert.equal(kind.labelNoOverflow, true, lang + ' ' + kind.id + ': 类型标题不横向溢出');
        if (!kind.smallHidden) {
          assert.ok(kind.smallLeft >= kind.left && kind.smallRight <= kind.right - 2, lang + ' ' + kind.id + ': 补充说明在自己的按钮内');
          assert.equal(kind.smallNoOverflow, true, lang + ' ' + kind.id + ': 补充说明不横向溢出');
        }
      }
      const addHint = await inputFits('#f-password');
      assert.ok(addHint.needed <= addHint.available + 0.5, `${lang} 密码占位提示完整: ${JSON.stringify(addHint)}`);
      await click(c, '#dlg-close');
      await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, lang + ' add form closed');

      await click(c, '.card[data-id="seed-orin-nx"] [data-action="edit"]');
      await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, lang + ' edit form');
      const editHint = await inputFits('#f-password');
      assert.equal(editHint.placeholder, lang === 'zh' ? '留空保持不变' : 'Keep current');
      assert.ok(editHint.needed <= editHint.available + 0.5, `${lang} 编辑密码占位提示完整: ${JSON.stringify(editHint)}`);
      assert.equal(await text(c, '#primary-label'), lang === 'zh' ? '保存并连接' : 'Save & connect');
      assert.equal(await text(c, '#save-only'), lang === 'zh' ? '仅保存' : 'Save only');
      const editActions = await ev(c, `(() => {
        const dialog = document.querySelector('.dialog').getBoundingClientRect();
        const save = document.querySelector('#save-only'), primary = document.querySelector('#primary-btn');
        const s = save.getBoundingClientRect(), p = primary.getBoundingClientRect();
        return { saveVisible: getComputedStyle(save).display !== 'none' && getComputedStyle(save).visibility !== 'hidden' && s.width > 0 && s.height > 0,
          apart: s.right <= p.left + 0.6 || p.right <= s.left + 0.6 || s.bottom <= p.top + 0.6 || p.bottom <= s.top + 0.6,
          inside: s.left >= dialog.left - 0.6 && p.right <= dialog.right + 0.6 && s.bottom <= 520 && p.bottom <= 520 };
      })()`);
      assert.equal(editActions.saveVisible, true, lang + ' 编辑仅保存可见');
      assert.equal(editActions.apart, true, lang + ' 编辑仅保存与保存并连接互不遮挡');
      assert.equal(editActions.inside, true, lang + ' 编辑双操作完整位于窗口内');
      await click(c, '#dlg-close');
      await waitFor(c, `!document.querySelector('#overlay').classList.contains('open')`, lang + ' edit form closed');
    }
  });

  await scenario('体检：只读报告、检查计划、重试与错误提示，不触发准备或连接', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'health cards');
    await switchLanguage(c, 'zh');
    const inspectCalls = () => ev(c, "window.__mock.calls.filter(call => call.url.endsWith('/inspect')).map(call => ({ method: call.method, url: call.url, body: call.body, token: call.token, credentials: call.credentials }))");
    const target = '.card[data-id="seed-orin-nx"] [data-action="inspect"]';
    await click(c, target);
    await waitFor(c, `document.querySelectorAll('#report-layer.open .cap-row').length === 10 && document.querySelectorAll('#report-layer.open .plan-row').length === 6`, 'health report');
    assert.equal(await text(c, '#report-title'), '远程桌面体检');
    assert.match(await text(c, '#report-sub'), /Orin NX · 工位.*192\.0\.2\.47:3389/);
    assert.match(await text(c, '.report-summary.warn'), /尚未就绪.*没有执行这些动作/);
    assert.equal(await count(c, '.cap-row.ok'), 6);
    assert.equal(await count(c, '.cap-row.missing'), 4);
    assert.equal(await count(c, '.plan-row.selected'), 3);
    assert.equal(await count(c, '.report-notes p'), 1, '全部能力已知时不显示未知项警告');
    assert.match(await text(c, '.report-notes'), /确认计划后.*自动准备远程桌面/);
    assert.equal(await ev(c, "document.querySelector('#report-layer').innerText.includes('demo-only-1')"), false);
    const first = await inspectCalls();
    assert.deepEqual(first, [{ method: 'POST', url: '/api/records/seed-orin-nx/inspect', body: null, token: TOKEN, credentials: 'omit' }]);
    assert.equal(await ev(c, "window.__mock.records.find(r => r.id === 'seed-orin-nx').autoPrepare"), undefined, '只读体检不更改连接配置');
    await click(c, '#report-retry');
    await waitFor(c, `window.__mock.calls.filter(call => call.url.endsWith('/inspect')).length === 2 && !document.querySelector('#report-retry').disabled`, 'health retry');
    assert.equal(await count(c, '.plan-row.selected'), 3);
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'health dialog closed');
    assert.equal(await ev(c, "document.activeElement && document.activeElement.dataset.action"), 'inspect', '关闭后焦点回到体检按钮');
    await click(c, '.card[data-id="seed-agx-eval"] [data-action="inspect"]');
    await waitFor(c, `document.querySelector('#report-layer.open .report-state.error') !== null`, 'missing password health error');
    assert.match(await text(c, '.report-state.error'), /没有已保存的密码.*编辑连接/);
    assert.equal(await count(c, '.cap-row'), 0);
    await click(c, '#report-close');
    assert.equal((await inspectCalls()).length, 3, '缺少密码时由后台拒绝，不产生任何设备连接');
    assert.deepEqual((await inspectCalls())[2], { method: 'POST', url: '/api/records/seed-agx-eval/inspect', body: null, token: TOKEN, credentials: 'omit' });
  });

  await scenario('体检：远端就绪但本机 3389 不通时提示网络问题，英文界面完整', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'network health cards');
    await switchLanguage(c, 'en');
    const report = {
      supported: true, ready: false, remoteReady: true, portReachable: false,
      capabilities: ['system', 'desktop', 'package', 'control-tool', 'tls', 'service-enabled', 'service-active', 'listener', 'display', 'keyring'].map(id => ({ id, status: 'ok', value: id === 'system' ? 'ubuntu 24.04' : '' })),
      actions: ['install', 'keyring', 'display', 'configure', 'credentials', 'start'].map(id => ({ id, selected: false, requiresSudo: ['install', 'keyring', 'display'].includes(id) }))
    };
    await ev(c, `window.__mock.inspectReport = ${JSON.stringify(report)}`);
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="inspect"]');
    await waitFor(c, `document.querySelector('#report-layer.open .cap-row.ok') !== null`, 'English network report');
    assert.equal(await text(c, '#report-title'), 'Remote Desktop health check');
    assert.match(await text(c, '.report-summary.warn'), /remote service is ready.*cannot connect to TCP 3389.*instead of reconfiguring/i);
    assert.equal(await count(c, '.cap-row.ok'), 10);
    assert.equal(await count(c, '.plan-row.selected'), 0);
    assert.equal(await count(c, '.report-notes p'), 1);
    assert.match(await text(c, '.report-notes'), /not an RDP protocol handshake/);
    assert.deepEqual(await untranslated(c), [], '体检报告英文界面没有残留中文');
    await click(c, '#report-close-x');
    assert.equal(await ev(c, "document.querySelector('#report-layer').classList.contains('open')"), false);
  });

  await scenario('体检：未知能力、缺失工具与保护基线的警告可见且英文完整', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'warning health cards');
    await switchLanguage(c, 'en');
    const caps = ['system', 'desktop', 'package', 'control-tool', 'tls', 'service-enabled', 'service-active', 'listener', 'display', 'keyring'].map((id, index) =>
      ({ id, status: ['control-tool', 'keyring'].includes(id) ? 'unknown' : id === 'display' ? 'blocked' : 'ok', value: index === 0 ? 'ubuntu 24.04' : '', detail: 'detail' }));
    const warnings = [
      '远程桌面软件包已安装，但缺少 grdctl 配置工具；自动准备不会重装或修改该软件包，请先修复软件源中的组件。',
      '存在无法读取的远程桌面能力；重新体检并确认状态前不会执行准备动作。',
      '无法确认登录密钥环状态，自动准备会停止。',
      '显示配置不在已知基线，自动准备会停止且不会重启图形会话。',
      '无法读取显示输出数，自动准备会停止且不会修改显示配置。'
    ];
    const summary = '存在自动准备不会越过的阻断项，请先处理警告后重新体检。';
    const report = {
      supported: true, ready: false, remoteReady: false, portReachable: false, canPrepare: false, summary, warnings,
      capabilities: caps,
      actions: ['install', 'keyring', 'display', 'configure', 'credentials', 'start'].map(id => ({ id, selected: false, requiresSudo: ['install', 'keyring', 'display'].includes(id) }))
    };
    await ev(c, `window.__mock.inspectReport = ${JSON.stringify(report)}`);
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="inspect"]');
    await waitFor(c, `document.querySelector('#report-layer.open .report-notes.warnings') !== null`, 'warning report shown');
    assert.equal(await text(c, '.report-summary.warn'), 'There are blockers automatic setup will not bypass. Resolve the warnings, then run the health check again.');
    assert.equal(await count(c, '.cap-row.unknown'), 2);
    assert.equal(await count(c, '.cap-row.blocked'), 1);
    assert.equal(await count(c, '.report-notes.warnings p'), warnings.length, '每条后端警告都显示，不丢未知项');
    assert.equal(await text(c, '.report-notes.warnings strong'), 'Attention');
    const shown = await text(c, '.report-notes.warnings');
    assert.match(shown, /will not reinstall or modify the package/i);
    assert.match(shown, /capabilities could not be read/i);
    assert.match(shown, /login keyring state could not be confirmed/i);
    assert.match(shown, /outside the known baseline/i);
    assert.match(shown, /display output count could not be read/i);
    assert.equal(shown.includes(summary), false, '警告区不重复摘要');
    assert.deepEqual(await untranslated(c), [], '未知项与警告在英文界面没有残留中文');
    await click(c, '#report-close');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'warning report closed');

    // 旧版后台没有 summary/warnings 时保留原有本地化降级文案。
    await switchLanguage(c, 'zh');
    await ev(c, "window.__mock.inspectReport = undefined");
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="inspect"]');
    await waitFor(c, `document.querySelector('#report-layer.open .report-notes p') !== null`, 'legacy report fallback');
    assert.match(await text(c, '.report-summary.warn'), /尚未就绪.*没有执行这些动作/);
    assert.equal(await count(c, '.report-notes.warnings'), 0, '无警告数据时不显示空警告区');
    assert.equal(await count(c, '.report-notes p'), 1, '原有准备提示继续显示');
    await click(c, '#report-close');
  });

  await scenario('设备信息：只读加载、分组展示、重试、关闭后聚焦恢复且报告与卡片状态互不污染', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'device info cards');
    await switchLanguage(c, 'zh');
    const infoCalls = () => ev(c, "window.__mock.calls.filter(call => call.url.endsWith('/device-info')).map(call => ({ method: call.method, url: call.url, body: call.body, token: call.token, credentials: call.credentials }))");
    const target = '.card[data-id="seed-orin-nx"] [data-action="info"]';
    await ev(c, `window.__mock.infoDelay = 120; window.__mock.infoReport = {
      collectedAt: '2026-12-28T05:30:45.0000000+00:00', transport: 'SSH', kind: 'rdp', warnings: ['SSH_TIMEOUT'],
      sections: [
        { id: 'identity', items: [{ id: 'model', value: 'Jetson Orin NX 16GB' }, { id: 'ignored', value: 'HIDDEN_ITEM' }] },
        { id: 'system', items: [{ id: 'os', value: '<img src=x onerror="window.__infoXss=1">Ubuntu 22.04.4 LTS' }, { id: 'kernel', value: '5.15.148-tegra' }, { id: 'arch', value: 'aarch64' }] },
        { id: 'hardware', items: [{ id: 'memory', value: '15.6 GiB' }, { id: 'storage', value: '45.4 / 113.5 GiB (40%)' }] },
        { id: 'network', items: [{ id: 'ip', value: '192.0.2.47/24' }] },
        { id: 'connection', items: [{ id: 'transport', value: 'ADB' }, { id: 'endpoint', value: '192.0.2.47:5555' }] },
        { id: 'unknown-section', items: [{ id: 'model', value: 'HIDDEN_SECTION' }] }
      ] }`);
    await click(c, target);
    await waitFor(c, `document.querySelector('#report-layer.open .report-state b') && document.querySelector('#report-title').textContent === '设备信息'`, 'device info loading dialog');
    assert.equal(await text(c, '#report-retry-label'), '刷新信息');
    assert.equal(await ev(c, `document.querySelector('${target}').disabled && !!document.querySelector('${target} .spin')`), true, 'single info request locks only its card');
    assert.equal(await ev(c, `document.querySelector('.card[data-id="seed-perception"] [data-action="info"]').disabled`), false);
    assert.equal(await ev(c, `document.querySelector('.card[data-id="seed-orin-nx"] [data-action="workspace"]').disabled`), false, 'workspace remains available while info loads');
    await waitFor(c, `document.querySelector('#report-layer.open .info-row') !== null`, 'device info rows');
    assert.equal(await text(c, '#report-title'), '设备信息');
    assert.match(await text(c, '#report-sub'), /Orin NX · 工位.*192\.0\.2\.47:3389/);
    assert.equal(await count(c, '.info-section'), 5);
    assert.equal(await count(c, '.info-row'), 9);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.info-section h4')).map(n => n.textContent)`), ['设备标识', '系统', '硬件资源', '网络', '读取连接']);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.info-row dt')).map(n => n.textContent)`), ['设备型号', '操作系统', '内核版本', '系统架构', '内存', '根分区', '设备 IP', '读取通道', '连接目标']);
    assert.equal(await ev(c, `document.querySelector('.info-row dd').textContent`), 'Jetson Orin NX 16GB');
    assert.equal(await ev(c, `document.querySelectorAll('.info-sections img').length`), 0, 'remote value is escaped, never interpreted as markup');
    assert.equal(await ev(c, `window.__infoXss === undefined && document.querySelector('#report-layer').innerText.includes('onerror')`), true, 'remote HTML is displayed as inert text only');
    assert.equal(await ev(c, `document.querySelector('#report-layer').innerText.includes('HIDDEN_ITEM') || document.querySelector('#report-layer').innerText.includes('HIDDEN_SECTION')`), false, 'unknown sections and fields are ignored by the renderer');
    assert.match(await text(c, '.report-notes.warnings'), /读取说明[\s\S]*SSH 只读查询超时.*ADB 只读获取/);
    assert.match(await text(c, '.info-meta'), /只读查询，不修改设备设置/);
    assert.equal(await ev(c, `document.querySelector('.info-meta time').getAttribute('datetime')`), '2026-12-28T05:30:45.0000000+00:00');
    const first = await infoCalls();
    assert.deepEqual(first, [{ method: 'POST', url: '/api/records/seed-orin-nx/device-info', body: null, token: TOKEN, credentials: 'omit' }]);
    assert.deepEqual(await ev(c, 'window.__mock.actionCalls'), [], 'reading info never connects, prepares, captures or reboots');
    assert.equal(await ev(c, `Object.prototype.hasOwnProperty.call(window.__mock.records[0], 'transport')`), false, 'info does not alter connection records');
    await ev(c, 'window.__mock.infoDelay = 0');
    await click(c, '#report-retry');
    await waitFor(c, `window.__mock.calls.filter(call => call.url.endsWith('/device-info')).length === 2 && !document.querySelector('#report-retry').disabled && document.querySelector('#report-layer.open .info-row') !== null`, 'device info refreshed');
    assert.equal(await text(c, '#report-title'), '设备信息', 'retry stays in device-info mode');
    assert.equal(await ev(c, `document.querySelectorAll('.cap-row, .plan-row').length`), 0, 'retry never switches to desktop health check');
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'device info closed with escape');
    assert.equal(await ev(c, "document.activeElement && document.activeElement.dataset.action"), 'info', 'focus returns to info button');
    assert.equal(await ev(c, `document.querySelector('${target}').disabled`), false, 'info button restored after close');
    assert.equal((await infoCalls()).length, 2);
    await click(c, '.card[data-id="seed-perception"] [data-action="info"]');
    await waitFor(c, `document.querySelector('#report-layer.open .info-row') !== null`, 'second device info');
    assert.match(await text(c, '#report-sub'), /感知算法机.*192\.0\.2\.82:3389/);
    await click(c, '#report-close-x');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'second info closed');
    assert.equal((await infoCalls()).length, 3);
  });

  await scenario('设备信息：缺密码回退警告、错误重试成功、英文界面与关闭期间忽略过期响应', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'device info fallback cards');
    await switchLanguage(c, 'zh');
    const infoCalls = () => ev(c, "window.__mock.calls.filter(call => call.url.endsWith('/device-info')).length");
    const target = '.card[data-id="seed-agx-eval"] [data-action="info"]';
    assert.equal(await ev(c, `document.querySelector('${target}').disabled`), false, 'info is offered even when no password is saved');
    await ev(c, `window.__mock.infoReport = {
      collectedAt: '2026-12-28T05:31:00.0000000+00:00', transport: 'ADB', kind: 'rdp', warnings: ['SSH_CREDENTIALS_MISSING'],
      sections: [{ id: 'system', items: [{ id: 'kernel', value: '6.1.0-rk3576' }, { id: 'arch', value: 'arm64' }] }, { id: 'connection', items: [{ id: 'transport', value: 'ADB' }] }]
    }`);
    await click(c, target);
    await waitFor(c, `document.querySelector('#report-layer.open .info-row') !== null`, 'ADB fallback info');
    assert.equal(await count(c, '.info-section'), 2, 'only nonempty known sections are shown');
    assert.match(await text(c, '.report-notes.warnings'), /没有可用的已保存密码.*同一地址的 ADB 只读获取/);
    await click(c, '#report-close');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'fallback closed');
    await ev(c, `window.__mock.infoFail = { status: 502, code: 'DEVICE_INFO_UNAVAILABLE', message: '无法读取设备信息。此连接没有可用的已保存密码，且未能通过同一地址的 ADB 读取；请检查连接信息后重试。' }`);
    await click(c, '.card[data-id="seed-agx-eval"] [data-action="info"]');
    await waitFor(c, `document.querySelector('#report-layer.open .report-state.error') !== null && !document.querySelector('#report-retry').disabled`, 'device info error');
    assert.equal(await text(c, '#report-title'), '设备信息');
    assert.match(await text(c, '.report-state.error'), /信息读取未完成[\s\S]*没有可用的已保存密码.*同一地址的 ADB/);
    assert.equal(await count(c, '.info-row'), 0, 'failed read shows no stale or fabricated fields');
    await ev(c, `window.__mock.infoFail = null; window.__mock.infoReport.warnings = ['SSH_READ_FAILED', 'SSH_TIMEOUT', 'DEVICE_INFO_SSH_FAILED', 'NEW_BACKEND_REASON'];`);
    const before = await infoCalls();
    await click(c, '#report-retry');
    await waitFor(c, `document.querySelector('#report-layer.open .info-row') !== null && window.__mock.calls.filter(call => call.url.endsWith('/device-info')).length === ${before + 1}`, 'device info retry success');
    assert.equal(await text(c, '#report-title'), '设备信息');
    assert.match(await text(c, '.report-notes.warnings'), /SSH 只读查询未完成[\s\S]*SSH 只读查询超时[\s\S]*部分信息未能通过首选通道读取/);
    await click(c, '#report-close');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'error recovery closed');

    await switchLanguage(c, 'en');
    await ev(c, `window.__mock.infoReport = {
      collectedAt: '2026-12-28T05:31:00.0000000+00:00', transport: 'ADB', kind: 'rdp', warnings: ['SSH_CREDENTIALS_MISSING'],
      sections: [
        { id: 'identity', items: [{ id: 'model', value: 'Jetson Orin NX 16GB' }, { id: 'board', value: 'Orin NX' }] },
        { id: 'system', items: [{ id: 'os', value: 'Ubuntu 22.04.4 LTS' }, { id: 'kernel', value: '5.15.148-tegra' }, { id: 'arch', value: 'aarch64' }, { id: 'l4t', value: 'R35' }, { id: 'hostname', value: 'orin-nx-47' }, { id: 'uptime', value: '1d 01:01:01' }] },
        { id: 'hardware', items: [{ id: 'cpu', value: '8 × ARMv8' }, { id: 'memory', value: '15.6 GiB' }, { id: 'storage', value: '45.4 / 113.5 GiB (40%)' }] },
        { id: 'network', items: [{ id: 'ip', value: '192.0.2.31/24' }] },
        { id: 'connection', items: [{ id: 'transport', value: 'ADB' }, { id: 'endpoint', value: '192.0.2.31:5555' }] }
      ] }`);
    await click(c, '.card[data-id="seed-agx-eval"] [data-action="info"]');
    await waitFor(c, `document.querySelector('#report-layer.open .info-row') !== null`, 'English device info');
    assert.equal(await text(c, '#report-title'), 'Device information');
    assert.equal(await text(c, '#report-retry-label'), 'Refresh information');
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.info-section h4')).map(n => n.textContent)`), ['Device', 'System', 'Hardware resources', 'Network', 'Query transport']);
    assert.equal(await count(c, '.info-row'), 14);
    assert.match(await text(c, '.report-notes.warnings'), /No usable saved password is available.*ADB at the same address/);
    assert.match(await text(c, '.info-meta'), /Read-only query · no device settings changed/);
    assert.deepEqual(await untranslated(c), [], '设备信息英文界面没有残留中文');
    await click(c, '#report-close');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'English info closed');

    // 关闭对话框后才返回的响应不得重新渲染或保留加载锁。
    await ev(c, `window.__mock.infoDelay = 220`);
    const staleBefore = await infoCalls();
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="info"]');
    await waitFor(c, `document.querySelector('#report-layer.open') !== null`, 'delayed info opened');
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'delayed info closed');
    await waitMs(c, 340);
    assert.equal(await ev(c, `document.querySelector('#report-layer').classList.contains('open') || document.querySelector('.card[data-id="seed-orin-nx"] [data-action="info"]').disabled`), false, 'closed dialog stays closed and card unlocks');
    assert.equal(await infoCalls(), staleBefore + 1);
    await ev(c, 'window.__mock.infoDelay = 0');

    // 关闭只读报告后立刻打开另一种报告：旧请求完成不能解锁仍在读取的新报告。
    await switchLanguage(c, 'zh');
    const targetCard = '.card[data-id="seed-orin-nx"]';
    await ev(c, 'window.__mock.infoDelay = 280; window.__mock.inspectDelay = 1100');
    await click(c, `${targetCard} [data-action="info"]`);
    await waitFor(c, `document.querySelector('#report-layer.open .report-state') !== null`, 'delayed info for cross-mode check');
    await pressKey(c, 'Escape', 'Escape', 27);
    await click(c, `${targetCard} [data-action="inspect"]`);
    await waitFor(c, `document.querySelector('#report-layer.open .report-state') !== null && document.querySelector('#report-title').textContent === '远程桌面体检'`, 'new inspect loading');
    await waitMs(c, 430);
    assert.equal(await ev(c, `window.__mock.calls.filter(call => call.url.endsWith('/device-info')).length`), staleBefore + 2, 'old info finished in background');
    assert.equal(await ev(c, `document.querySelector('#report-retry').disabled && document.querySelector('#report-title').textContent === '远程桌面体检' && document.querySelector('#report-layer.open .report-state') !== null`), true, 'expired info cannot unlock or repaint the active inspect');
    assert.equal(await ev(c, `document.querySelector('${targetCard} [data-action="info"]').disabled`), false, 'expired info releases only its own card lock');
    await waitFor(c, `document.querySelector('#report-layer.open .cap-row') !== null && !document.querySelector('#report-retry').disabled`, 'inspect completes on its own');
    await click(c, '#report-close');

    await ev(c, 'window.__mock.infoDelay = 720; window.__mock.inspectDelay = 180');
    await click(c, `${targetCard} [data-action="inspect"]`);
    await waitFor(c, `document.querySelector('#report-layer.open .report-state') !== null`, 'delayed inspect for cross-mode check');
    await pressKey(c, 'Escape', 'Escape', 27);
    await click(c, `${targetCard} [data-action="info"]`);
    await waitFor(c, `document.querySelector('#report-layer.open .report-state') !== null && document.querySelector('#report-title').textContent === '设备信息'`, 'new info loading');
    await waitMs(c, 280);
    assert.equal(await ev(c, `document.querySelector('#report-retry').disabled && document.querySelector('#report-title').textContent === '设备信息' && document.querySelector('#report-layer.open .report-state') !== null`), true, 'expired inspect cannot unlock or repaint the active info');
    assert.equal(await ev(c, `document.querySelector('${targetCard} [data-action="inspect"]').disabled`), false, 'expired inspect releases only its own card lock');
    await waitFor(c, `document.querySelector('#report-layer.open .info-row') !== null && !document.querySelector('#report-retry').disabled`, 'info completes on its own');
    await click(c, '#report-close');
    await ev(c, 'window.__mock.infoDelay = 0; window.__mock.inspectDelay = 0');
  });

  await scenario('连接诊断：只读报告、重试、脱敏导出与失败恢复，不触碰连接状态', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'diagnostic cards');
    await switchLanguage(c, 'zh');
    const calls = () => ev(c, `window.__mock.calls.filter(call => call.url.includes('/diagnose') || call.url.includes('/diagnostic-export')).map(call => ({ method: call.method, url: call.url, body: call.body, token: call.token, credentials: call.credentials }))`);
    const target = '.card[data-id="seed-orin-nx"] [data-action="diagnose"]';
    await ev(c, `window.__mock.diagnoseDelay = 120; window.__copied = null; Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: async text => { window.__copied = text; } } });`);
    await click(c, target);
    await waitFor(c, `document.querySelector('#report-layer.open .report-state b') && document.querySelector('#report-title').textContent === '连接诊断'`, 'diagnostic loading dialog');
    assert.equal(await text(c, '.report-state b'), '正在检查连接状态');
    assert.equal(await text(c, '#report-retry-label'), '重新检查');
    assert.equal(await ev(c, `document.querySelector('${target}').disabled && !!document.querySelector('${target} .spin')`), true, 'diagnosing locks only its own card');
    assert.equal(await ev(c, `document.querySelector('.card[data-id="seed-perception"] [data-action="diagnose"]').disabled`), false);
    assert.equal(await ev(c, `document.querySelector('#report-export').hidden && document.querySelector('#report-export').disabled && document.querySelector('#report-retry').disabled`), true, 'loading hides export and blocks retry');
    await waitFor(c, `document.querySelector('#report-layer.open .diag-row') !== null`, 'diagnostic rows');
    assert.match(await text(c, '#report-sub'), /Orin NX · 工位.*192\.0\.2\.47:3389/);
    assert.equal(await ev(c, `document.querySelector('.report-summary').classList.contains('warn')`), true);
    assert.match(await text(c, '.report-summary'), /有需要关注的项目[\s\S]*以下结果来自本机当前探测/);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.diag-row .cap-name')).map(n => n.textContent)`), ['已保存登录凭据', '自动准备远程桌面', '远程桌面端口可达', 'SSH 端口可达']);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.diag-row .cap-status')).map(n => n.textContent)`), ['需关注', '提示', '通过', '需关注']);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.diag-row')).map(n => n.className)`), ['cap-row diag-row warn', 'cap-row diag-row info', 'cap-row diag-row ok', 'cap-row diag-row warn']);
    assert.equal(await count(c, '.diag-history-item'), 2);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.diag-history-item .diag-outcome')).map(n => n.textContent)`), ['失败', '成功']);
    assert.match(await text(c, '.diag-history-item'), /自动准备[\s\S]*LAUNCH_FAILED[\s\S]*launch[\s\S]*4200 ms/);
    assert.match(await ev(c, `document.querySelectorAll('.diag-history-item')[1].innerText`), /成功[\s\S]*直接连接[\s\S]*未提供错误信息[\s\S]*850 ms/);
    assert.equal(await ev(c, `Array.from(document.querySelectorAll('.diag-history-item code, .diag-history-item small')).every(n => n.hasAttribute('data-no-translate'))`), true, 'fixed code and stage are not passed through localization');
    assert.match(await text(c, '.report-notes'), /不会重启、安装或修改远端设置[\s\S]*不包含密码、私钥、令牌、完整地址或用户名/);
    assert.deepEqual(await calls(), [{ method: 'POST', url: '/api/records/seed-orin-nx/diagnose', body: null, token: TOKEN, credentials: 'omit' }]);
    assert.deepEqual(await ev(c, 'window.__mock.actionCalls'), [], 'diagnostics do not connect, inspect, prepare, capture or reboot');
    assert.equal(await ev(c, `document.querySelector('${target}').disabled`), false, 'card unlocks after report loads');
    assert.equal(await ev(c, `document.querySelector('#report-export').hidden || document.querySelector('#report-export').disabled || document.querySelector('#report-retry').disabled`), false, 'completed report enables retry and export');

    await ev(c, `window.__mock.exportFail = null; window.__mock.calls.length = 0;`);
    const expectedText = '# Remote Helper 连接诊断报告（脱敏）\n\n- 设备别名：O***\n- 目标：192.0.2.*:3389\n- 用户名：d***\n';
    await click(c, '#report-export');
    await waitFor(c, `window.__copied !== null && window.__mock.calls.some(call => call.url.endsWith('/diagnostic-export')) && /已导出并复制脱敏报告/.test(document.querySelector('#toast-layer').innerText)`, 'redacted export copied');
    assert.equal(await ev(c, 'window.__copied'), expectedText, 'clipboard receives the report returned by backend');
    assert.match(await ev(c, `document.querySelector('#toast-layer').innerText`), /已导出并复制脱敏报告[\s\S]*diagnostic-20261231-012500-a1b2c3\.md/);
    assert.deepEqual(await calls(), [{ method: 'POST', url: '/api/records/seed-orin-nx/diagnostic-export', body: null, token: TOKEN, credentials: 'omit' }]);
    await waitFor(c, `!document.querySelector('#report-export').disabled`, 'export button restored');
    assert.equal(await ev(c, `document.querySelector('#report-export').hidden`), false);
    await ev(c, `window.__mock.exportFail = { status: 500, code: 'DIAGNOSTIC_EXPORT_FAILED', message: '无法保存诊断报告（模拟）' };`);
    const exported = (await calls()).length;
    await click(c, '#report-export');
    await waitFor(c, `window.__mock.calls.filter(call => call.url.endsWith('/diagnostic-export')).length === ${exported + 1} && /无法保存诊断报告（模拟）/.test(document.querySelector('#toast-layer').innerText)`, 'export failure visible');
    assert.match(await ev(c, `document.querySelector('#toast-layer').innerText`), /导出诊断报告失败[\s\S]*无法保存诊断报告（模拟）/);
    await waitFor(c, `!document.querySelector('#report-export').disabled`, 'export failure unlocks export');
    assert.equal(await ev(c, `document.querySelector('#report-layer').classList.contains('open') && document.querySelectorAll('.diag-row').length === 4`), true, 'export failure leaves the report intact');
    await ev(c, 'window.__mock.exportFail = null');

    await ev(c, `window.__mock.diagnoseDelay = 0; window.__mock.diagnoseReport = { recordId: 'seed-orin-nx', generatedAt: Date.now(), kind: 'rdp', summary: 'ok', checks: [{ id: 'credentials', status: 'ok' }, { id: 'auto-prepare', status: 'ok' }, { id: 'rdp-tcp', status: 'ok' }, { id: 'ssh-tcp', status: 'ok' }], history: [] };`);
    const beforeRetry = await ev(c, `window.__mock.calls.filter(call => call.url.endsWith('/diagnose')).length`);
    await click(c, '#report-retry');
    await waitFor(c, `window.__mock.calls.filter(call => call.url.endsWith('/diagnose')).length === ${beforeRetry + 1} && document.querySelector('#report-layer.open .report-summary.ok') !== null && !document.querySelector('#report-retry').disabled`, 'diagnostic retry result');
    assert.equal(await text(c, '#report-title'), '连接诊断', 'retry remains a diagnostic report');
    assert.match(await text(c, '.report-summary', ), /基础检查通过[\s\S]*端口可达不等同于远程登录成功/);
    assert.equal(await count(c, '.diag-row.ok'), 4);
    assert.equal(await count(c, '.diag-history-item'), 0);
    assert.match(await text(c, '.diag-empty'), /暂无连接记录/);
    assert.equal(await ev(c, `document.querySelector('#report-export').hidden`), false);
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'diagnostics closed with escape');
    assert.equal(await ev(c, 'document.activeElement && document.activeElement.dataset.action'), 'diagnose', 'focus returns to diagnostics button');

    await ev(c, `window.__mock.diagnoseReport = null; window.__mock.diagnoseFail = { status: 503, code: 'DIAGNOSE_FAILED', message: '诊断服务暂时不可用（模拟）' };`);
    await click(c, '.card[data-id="seed-perception"] [data-action="diagnose"]');
    await waitFor(c, `document.querySelector('#report-layer.open .report-state.error') !== null && !document.querySelector('#report-retry').disabled`, 'diagnostic backend failure');
    assert.equal(await text(c, '#report-title'), '连接诊断');
    assert.match(await text(c, '.report-state.error'), /诊断未完成[\s\S]*诊断服务暂时不可用（模拟）/);
    assert.equal(await count(c, '.diag-row, .diag-history-item'), 0, 'failure never keeps stale rows from a previous record');
    assert.equal(await ev(c, `document.querySelector('#report-export').disabled`), true, 'failure does not offer export');
    await ev(c, 'window.__mock.diagnoseFail = null');
    const retriedFailure = await ev(c, `window.__mock.calls.filter(call => call.url.endsWith('/diagnose')).length`);
    await click(c, '#report-retry');
    await waitFor(c, `window.__mock.calls.filter(call => call.url.endsWith('/diagnose')).length === ${retriedFailure + 1} && document.querySelector('#report-layer.open .diag-row') !== null && !document.querySelector('#report-retry').disabled`, 'diagnostic retry after failure');
    assert.match(await text(c, '#report-sub'), /感知算法机.*192\.0\.2\.82:3389/);
    assert.match(await text(c, '.report-summary'), /有需要关注的项目/);
    await click(c, '#report-close');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'diagnostics close after recovery');

    // Closing during a request must ignore its late result and release the card lock.
    await ev(c, `window.__mock.diagnoseDelay = 240; window.__mock.diagnoseReport = { recordId: 'seed-win-build', generatedAt: Date.now(), kind: 'rdp', summary: 'error', checks: [{ id: 'rdp-tcp', status: 'error' }], history: [] };`);
    const staleTarget = '.card[data-id="seed-win-build"] [data-action="diagnose"]';
    await click(c, staleTarget);
    await waitFor(c, `document.querySelector('#report-layer.open .report-state') !== null`, 'delayed diagnostics opened');
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'delayed diagnostics closed');
    await waitMs(c, 330);
    assert.equal(await ev(c, `document.querySelector('#report-layer').classList.contains('open') || document.querySelector('${staleTarget}').disabled`), false, 'expired response does not reopen or keep card locked');
    assert.equal(await ev(c, `document.querySelector('#report-title').textContent`), '连接诊断');
    await ev(c, 'window.__mock.diagnoseDelay = 0; window.__mock.diagnoseReport = null');
    // The mock backend's previous Chinese error text is not a UI label; dismiss its toast before checking the English interface.
    await ev(c, `Array.from(document.querySelectorAll('#toast-layer .toast-close')).forEach(button => button.click())`);
    await waitMs(c, 250);

    await switchLanguage(c, 'en');
    await click(c, '.card[data-id="seed-agx-eval"] [data-action="diagnose"]');
    await waitFor(c, `document.querySelector('#report-layer.open .diag-row') !== null && document.querySelector('#report-title').textContent === 'Connection diagnostics'`, 'English diagnostics');
    assert.equal(await text(c, '#report-retry-label'), 'Check again');
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.diag-row .cap-status')).map(n => n.textContent)`), ['Attention', 'Info', 'Passed', 'Attention']);
    assert.match(await text(c, '.report-summary'), /Some checks need attention[\s\S]*current local checks/);
    assert.match(await ev(c, `document.querySelector('.diag-history-item').innerText`), /Auto setup[\s\S]*LAUNCH_FAILED[\s\S]*launch[\s\S]*4200 ms/);
    assert.deepEqual(await untranslated(c), [], 'diagnostic English interface contains no leftover Chinese');
    await ev(c, 'window.__copied = null');
    const englishExports = (await calls()).filter(call => call.url.endsWith('/diagnostic-export')).length;
    await click(c, '#report-export');
    await waitFor(c, `window.__mock.calls.filter(call => call.url.endsWith('/diagnostic-export')).length === ${englishExports + 1} && window.__copied !== null && /Redacted report exported and copied/.test(document.querySelector('#toast-layer').innerText)`, 'English export toast');
    assert.deepEqual(await untranslated(c), [], 'diagnostic English export feedback contains no leftover Chinese');
    await click(c, '#report-close');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'English diagnostics closed');
  });

  await scenario('多设备只读总览：并发受限、逐条容错、查看明细与取消，不修改连接状态', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'overview cards');
    await switchLanguage(c, 'zh');
    const diagnoseCalls = () => ev(c, `window.__mock.calls.filter(call => call.url.endsWith('/diagnose'))`);
    await ev(c, `(() => {
      const at = Date.now();
      window.__mock.diagnoseByRecord = {
        'seed-orin-nx': { delay: 180, report: { recordId: 'seed-orin-nx', generatedAt: at, kind: 'rdp', summary: 'ok', checks: [{ id: 'credentials', status: 'ok' }, { id: 'rdp-tcp', status: 'ok' }], history: [] } },
        'seed-perception': { delay: 80, report: { recordId: 'seed-perception', generatedAt: at, kind: 'rdp', summary: 'error', checks: [{ id: 'credentials', status: 'warn' }, { id: 'rdp-tcp', status: 'error' }], history: [] } },
        'seed-win-build': { fail: { status: 503, code: 'DIAGNOSE_FAILED', message: '构建机诊断超时（模拟）' } },
        'seed-agx-eval': { delay: 60, report: { recordId: 'seed-agx-eval', generatedAt: at, kind: 'rdp', summary: 'warning', checks: [{ id: 'auto-prepare', status: 'info' }, { id: 'ssh-tcp', status: 'warning' }], history: [] } },
        'seed-usb-direct': { delay: 220, report: { recordId: 'seed-usb-direct', generatedAt: at, kind: 'rdp', summary: 'ok', checks: [], history: [] } }
      };
      window.__mock.calls.length = 0;
      window.__mock.actionCalls.length = 0;
      window.__mock.diagnoseActive = 0;
      window.__mock.diagnoseMaxActive = 0;
      window.__overviewRecordsBefore = JSON.stringify(window.__mock.records);
      return true;
    })()`);
    await click(c, '#overview-btn');
    await waitFor(c, `document.querySelector('#report-layer.open') !== null && document.querySelectorAll('#report-body .overview-item').length === 5`, 'overview opens all records');
    assert.equal(await text(c, '#report-title'), '设备只读总览');
    assert.match(await text(c, '#report-sub'), /共 5 台设备 · 已完成/);
    assert.match(await text(c, '#report-sub'), /只读探测，不登录、不改设置/);
    assert.equal(await text(c, '#report-retry-label'), '重新探测');
    assert.equal(await ev(c, `document.querySelector('#report-retry').disabled && document.querySelector('#report-export').hidden && document.querySelector('#report-export').disabled`), true, 'overview starts without export and blocks retry while loading');
    assert.ok(await ev(c, `document.querySelectorAll('#report-body .overview-item.pending').length > 0 && document.querySelectorAll('#report-body .overview-status.pending').length > 0`), 'overview shows in-progress rows');
    assert.equal(await ev(c, `document.activeElement && document.activeElement.id`), 'report-close', 'overview focuses its close button');
    await waitFor(c, `window.__mock.diagnoseActive === 0 && document.querySelectorAll('#report-body .overview-item.pending').length === 0 && !document.querySelector('#report-retry').disabled`, 'overview finishes', 6000);
    assert.equal(await ev(c, 'window.__mock.diagnoseMaxActive'), 4, 'overview probes at most four devices at once');
    const firstCalls = await diagnoseCalls();
    assert.equal(firstCalls.length, 5, 'each saved device is checked once');
    assert.deepEqual(firstCalls.map(call => call.url.slice('/api/records/'.length, -'/diagnose'.length)).sort(), ['seed-agx-eval', 'seed-orin-nx', 'seed-perception', 'seed-usb-direct', 'seed-win-build']);
    assert.equal(firstCalls.every(call => call.method === 'POST' && call.body === null && call.credentials === 'omit' && call.token === 'test-token-4f9a'), true, 'overview reuses read-only diagnosis requests');
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.overview-item')).map(li => [li.dataset.overviewId, li.className, li.querySelector('.overview-status').textContent.trim()])`), [
      ['seed-orin-nx', 'overview-item ok', '通过'],
      ['seed-perception', 'overview-item error', '异常'],
      ['seed-win-build', 'overview-item failed', '未完成'],
      ['seed-agx-eval', 'overview-item warn', '需关注'],
      ['seed-usb-direct', 'overview-item ok', '通过']
    ]);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.overview-count')).map(n => n.textContent.trim())`), ['通过 2', '需关注 1', '异常 1', '未完成 1']);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('[data-overview-id="seed-orin-nx"] .overview-check')).map(n => [n.className, n.textContent.trim(), n.title])`), [['overview-check ok', '已保存登录凭据', '通过'], ['overview-check ok', '远程桌面端口可达', '通过']]);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('[data-overview-id="seed-perception"] .overview-check')).map(n => n.className)`), ['overview-check warn', 'overview-check error']);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('[data-overview-id="seed-agx-eval"] .overview-check')).map(n => n.className)`), ['overview-check info', 'overview-check warning']);
    assert.equal(await count(c, '[data-overview-id="seed-usb-direct"] .overview-check'), 0, 'a successful report without checks still renders');
    assert.match(await text(c, '[data-overview-id="seed-win-build"] .overview-error'), /构建机诊断超时（模拟）/);
    assert.equal(await ev(c, `document.querySelector('[data-overview-detail="seed-win-build"]').disabled && !document.querySelector('[data-overview-detail="seed-perception"]').disabled && !document.querySelector('[data-overview-detail="seed-orin-nx"]').disabled`), true, 'failed probes cannot open stale details; completed error reports can');
    assert.equal(await ev(c, `document.querySelector('#report-retry').disabled === false && document.querySelector('#report-export').hidden && document.querySelector('#report-export').disabled`), true, 'completed overview offers retry but not single-report export');
    assert.equal(await ev(c, `JSON.stringify(window.__mock.records) === window.__overviewRecordsBefore && window.__mock.actionCalls.length === 0`), true, 'overview does not alter records or invoke remote actions');

    await click(c, '[data-overview-detail="seed-orin-nx"]');
    await waitFor(c, `document.querySelector('#report-layer.open .diag-row') !== null && document.querySelector('#report-title').textContent === '连接诊断'`, 'overview detail reuses result');
    assert.equal(await count(c, '.diag-row.ok'), 2);
    assert.equal(await count(c, '.diag-row.error'), 0, 'detail shows only the selected device');
    assert.match(await text(c, '#report-sub'), /Orin NX · 工位.*192\.0\.2\.47:3389/);
    assert.match(await text(c, '.report-summary'), /基础检查通过/);
    assert.equal(await ev(c, `!document.querySelector('#report-export').hidden && !document.querySelector('#report-export').disabled && !document.querySelector('#report-retry').disabled`), true, 'detail enables existing report actions');
    assert.equal((await diagnoseCalls()).length, 5, 'opening a cached detail does not probe again');
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'overview detail closed');

    await ev(c, `(() => {
      window.__mock.diagnoseByRecord = Object.fromEntries(window.__mock.records.map(r => [r.id, { delay: 160, report: { recordId: r.id, generatedAt: Date.now(), kind: r.kind || 'rdp', summary: 'ok', checks: [{ id: 'rdp-tcp', status: 'ok' }], history: [] } }]));
      window.__mock.calls.length = 0; window.__mock.diagnoseActive = 0; window.__mock.diagnoseMaxActive = 0;
      return true;
    })()`);
    await click(c, '#overview-btn');
    await waitFor(c, `window.__mock.diagnoseActive === 0 && document.querySelectorAll('#report-body .overview-item.ok').length === 5 && !document.querySelector('#report-retry').disabled`, 'uniform overview finishes', 6000);
    await click(c, '#report-retry');
    await waitFor(c, `window.__mock.diagnoseActive === 0 && window.__mock.calls.filter(call => call.url.endsWith('/diagnose')).length === 10 && document.querySelectorAll('#report-body .overview-item.ok').length === 5 && !document.querySelector('#report-retry').disabled`, 'overview retry finishes', 6000);
    assert.equal(await ev(c, `document.querySelector('#report-title').textContent === '设备只读总览' && document.querySelectorAll('#report-body .overview-item.pending').length === 0`), true, 'retry stays in overview and clears pending state');

    await ev(c, `window.__mock.calls.length = 0; window.__mock.diagnoseActive = 0; window.__mock.diagnoseMaxActive = 0`);
    await click(c, '#report-retry');
    await waitFor(c, `window.__mock.diagnoseActive > 0 && window.__mock.calls.filter(call => call.url.endsWith('/diagnose')).length === 4 && document.querySelectorAll('#report-body .overview-item.pending').length > 0`, 'overview running again');
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'running overview closed');
    await waitFor(c, `window.__mock.diagnoseActive === 0`, 'in-flight overview requests settled', 3000);
    await waitMs(c, 120);
    assert.equal((await diagnoseCalls()).length, 4, 'closing cancels queued probes and does not start the fifth device');
    assert.equal(await ev(c, `document.querySelector('#report-layer').classList.contains('open')`), false, 'late responses do not reopen overview');
    assert.equal(await activeId(c), 'overview-btn', 'closing overview returns focus to its entry');

    await switchLanguage(c, 'en');
    await ev(c, `window.__mock.calls.length = 0; window.__mock.diagnoseActive = 0; window.__mock.diagnoseMaxActive = 0`);
    await click(c, '#overview-btn');
    await waitFor(c, `window.__mock.diagnoseActive === 0 && document.querySelectorAll('#report-body .overview-item.ok').length === 5 && !document.querySelector('#report-retry').disabled`, 'English overview finishes', 6000);
    assert.equal(await text(c, '#report-title'), 'Read-only device overview');
    assert.equal(await text(c, '#report-retry-label'), 'Check again');
    assert.match(await text(c, '#report-sub'), /5 devices · completed 5 \/ 5 · read-only checks, no sign-in or changes/);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.overview-status')).map(n => n.textContent.trim())`), ['Passed', 'Passed', 'Passed', 'Passed', 'Passed']);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('.overview-count')).map(n => n.textContent.trim())`), ['Passed 5']);
    assert.deepEqual(await ev(c, `Array.from(document.querySelectorAll('[data-overview-id="seed-orin-nx"] .overview-check')).map(n => [n.textContent.trim(), n.title])`), [['Remote Desktop port reachable', 'Passed']]);
    assert.equal(await text(c, '.overview-detail'), 'View details');
    assert.match(await text(c, '.report-notes'), /Read-only checks:[\s\S]*View details/);
    assert.equal(await ev(c, `Array.from(document.querySelectorAll('.overview-alias')).every(n => n.hasAttribute('data-no-translate'))`), true, 'user-defined aliases are not sent through localization');
    assert.deepEqual(await untranslated(c), [], 'English overview contains no leftover interface Chinese');
    await click(c, '#report-close');
    await waitFor(c, `!document.querySelector('#report-layer').classList.contains('open')`, 'English overview closed');
    assert.equal(await activeId(c), 'overview-btn');
  });

  await scenario('Linux 英文冷启动：默认用户名取 Linux 本机用户，不退回 Windows Administrator', async open => {
    const seed = await open({ platform: 'linux' });
    await waitFor(seed, `document.querySelectorAll('#grid .card').length === 5`, 'seed linux cards');
    await switchLanguage(seed, 'en');
    await waitMs(seed, 100);
    seed.close();
    const c = await open({ platform: 'linux' });
    await waitFor(c, `document.documentElement.dataset.rhReady === '1' && document.documentElement.lang === 'en'`, 'english linux cold start');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'cold start cards');
    assert.equal(await ev(c, "document.querySelector('#f-user').placeholder"), 'Default: nvidia');
    await click(c, '#new-btn');
    await waitFor(c, `document.querySelector('#overlay').classList.contains('open')`, 'cold start form');
    assert.equal(await ev(c, "document.querySelector('#f-user').placeholder"), 'Default: nvidia');
    assert.equal(await text(c, '.auto-prepare label b'), 'Set up Remote Desktop automatically');
    assert.match(await text(c, '#auto-prepare-copy'), /Ubuntu 22\.04[\s\S]*SSH[\s\S]*Jetson Orin NX/);
    assert.match(await text(c, '#privacy-copy'), /System keyring \+ AES-256-GCM/);
    assert.deepEqual(await untranslated(c), [], 'Linux 英文冷启动没有残留中文或英文被重复翻译');
    await switchLanguage(c, 'zh');
    assert.equal(await ev(c, "document.querySelector('#f-user').placeholder"), '默认 nvidia');
    await click(c, '#dlg-close');
  });

  await scenario('RK Wi‑Fi：一张卡两步连接，已保存免密；错误可重试，连接中不能关闭，英文与紧凑布局可读', async open => {
    const rk = { id: 'seed-rk-wifi', kind: 'adb-vnc', host: 'RK-FEED-01', alias: 'RK Wi‑Fi 工位', port: 5900, username: '', group: '开发板', pinned: false, hasPassword: false, lastConnectedAt: null, createdAt: Date.now() };
    const c = await open({ mockOptions: { records: [rk] } });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 6`, 'RK card ready');
    assert.equal(await count(c, '[data-action="wifi"]'), 5, 'RK 卡片和已保存凭据的 RDP 卡片提供 Wi‑Fi 入口');
    assert.equal(await count(c, '.card[data-id="seed-orin-nx"] [data-action="wifi"]'), 1, '已保存凭据的 Orin 卡片出现 Wi‑Fi 入口');
    assert.equal(await count(c, '.card[data-id="seed-agx-eval"] [data-action="wifi"]'), 0, '未保存凭据的 RDP 卡片不出现 Wi‑Fi 入口');
    await click(c, '.card[data-id="seed-rk-wifi"] [data-action="wifi"]');
    await waitFor(c, `document.querySelector('#wifi-layer').classList.contains('open') && document.querySelectorAll('.wifi-row').length === 3`, 'Wi-Fi list ready');
    assert.equal(await text(c, '#wifi-title'), 'Wi‑Fi 设置');
    assert.match(await text(c, '#wifi-sub'), /RK Wi‑Fi 工位 · USB ADB/);
    assert.equal(await text(c, '.wifi-section-head small'), '仅显示 WPA/WPA2 个人网络');
    let callsNow = await calls(c);
    assert.equal(callsNow.filter(x => /wifi-probe$/.test(x.url)).length, 1);
    assert.equal(callsNow.filter(x => /wifi-connect$/.test(x.url)).length, 0, '打开只读扫描，连接前不发密码');
    assert.equal(await ev(c, "document.activeElement.id"), 'wifi-close-x', '打开即聚焦关闭按钮');
    assert.equal(await ev(c, "document.querySelector('#wifi-layer [data-ssid=\"Lab Board 5G\"]').textContent"), '输入密码');
    assert.equal(await ev(c, "document.querySelector('#wifi-layer [data-ssid=\"Guest\"]').textContent"), '连接');
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#wifi-layer').classList.contains('open')`, 'Escape closes list');
    assert.equal(await ev(c, "document.activeElement.dataset.action"), 'wifi', '关闭后回到卡片 Wi‑Fi 入口');
    await click(c, '.card[data-id="seed-rk-wifi"] [data-action="wifi"]');
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 3`, 'Wi-Fi list reopened');
    await click(c, '.wifi-row [data-ssid="Lab Board 5G"]');
    await waitFor(c, `document.querySelector('#wifi-form') && document.querySelector('#wifi-password')`, 'password step ready');
    assert.equal(await ev(c, "document.activeElement.id"), 'wifi-password');
    assert.equal(await ev(c, "document.querySelector('#wifi-password').type"), 'password');
    await setInput(c, '#wifi-password', 'short');
    await click(c, '#wifi-submit');
    await waitFor(c, `!document.querySelector('#wifi-error').hidden`, 'short password rejected in page');
    assert.match(await text(c, '#wifi-error'), /8–63 位/);
    callsNow = await calls(c);
    assert.equal(callsNow.filter(x => /wifi-connect$/.test(x.url)).length, 0, '本地校验失败不发送请求');
    const raw = 'Correct-Honey-123';
    await setInput(c, '#wifi-password', raw);
    await ev(c, `window.__mock.wifiConnectDelay = 220`);
    await click(c, '#wifi-submit');
    await waitFor(c, `document.querySelector('#wifi-body .spin') && document.querySelector('#wifi-close').disabled`, 'connecting state');
    assert.equal(await text(c, '.wifi-state b'), '正在连接 Wi‑Fi…');
    assert.equal(await ev(c, "document.querySelector('#wifi-close-x').disabled"), true, '连接中两个关闭按钮都禁用');
    await pressKey(c, 'Escape', 'Escape', 27);
    assert.equal(await ev(c, "document.querySelector('#wifi-layer').classList.contains('open')"), true, '连接中 Escape 不关闭');
    await ev(c, "document.querySelector('#wifi-close-x').click()");
    assert.equal(await ev(c, "document.querySelector('#wifi-layer').classList.contains('open')"), true, '连接中关闭按钮不取消后台流程');
    await waitFor(c, `document.querySelector('.wifi-summary') && !document.querySelector('#wifi-close').disabled`, 'Wi-Fi success summary');
    assert.equal(await text(c, '.wifi-ssid'), 'Lab Board 5G');
    assert.equal(await text(c, '.wifi-eyebrow'), '连接成功，已保存到设备');
    assert.equal(await text(c, '.wifi-addr'), '192.168.50.20');
    assert.equal(await text(c, '.wifi-ssh'), 'SSH 可连接');
    assert.equal(await ev(c, 'document.querySelector("#wifi-layer").classList.contains("open")'), true, '成功后保留结果');
    callsNow = await calls(c);
    assert.equal(callsNow.filter(x => /wifi-connect$/.test(x.url)).length, 1, '无效校验不发送，点击提交只连接一次');
    assert.deepEqual(callsNow.filter(x => /wifi-connect$/.test(x.url))[0].body, { ssid: 'Lab Board 5G', password: raw });
    assert.equal(callsNow.filter(x => /wifi-probe$/.test(x.url)).length, 2, '首次打开与关闭重开各扫描一次，连接与失败校验不重扫');
    assert.equal((await ev(c, 'document.body.innerHTML')).includes(raw), false, '提交后密码不留在页面或 DOM');
    assert.equal((await ev(c, 'JSON.stringify(window.__mock.actionCalls)')).includes(raw), false, '无其他动作请求携带密码');

    await ev(c, `window.__mock.wifiSnapshot = { ok: true, changed: false, iface: 'wlan0', state: 'COMPLETED', ssid: 'Lab Board 5G', ipv4: '192.168.50.20', sshListening: true, sshReachable: true, networks: [
      { ssid: 'Lab Board 5G', dbm: -43, signal: 100, security: 'WPA2', saved: true, connected: true, supported: true },
      { ssid: 'Guest', dbm: -60, signal: 80, security: 'WPA2', saved: true, connected: false, supported: true }
    ] }`);
    await ev(c, `window.__mock.wifiConnectDelay = 0`);
    await click(c, '[data-wifi-action="toggle-list"]');
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 2 && document.querySelector('.wifi-summary')`, 'connected list after re-probe');
    assert.equal(await count(c, '.wifi-row.current'), 1);
    assert.equal(await text(c, '.wifi-row.current .wifi-current'), '已连接');
    await click(c, '.wifi-row [data-ssid="Guest"]');
    await waitFor(c, `document.querySelector('.wifi-ssid') && document.querySelector('.wifi-ssid').textContent === 'Guest' && !document.querySelector('#wifi-close').disabled`, 'saved network connected without password prompt');
    callsNow = await calls(c);
    const connects = callsNow.filter(x => /wifi-connect$/.test(x.url));
    assert.deepEqual(connects[1].body, { ssid: 'Guest', password: '' }, '已保存网络一键连接，不询问也不发送密码');
    assert.equal(callsNow.filter(x => /wifi-probe$/.test(x.url)).length, 3, '切换网络时重新扫描一次');
    await click(c, '#wifi-close');
    await waitFor(c, `!document.querySelector('#wifi-layer').classList.contains('open')`, 'success dialog closes');

    await ev(c, `window.__mock.wifiSnapshot = { ok: true, changed: false, iface: 'wlan0', state: 'DISCONNECTED', ssid: '', ipv4: '', sshListening: true, sshReachable: false, networks: [
      { ssid: 'Lab Board 5G', dbm: -43, signal: 100, security: 'WPA2', saved: false, connected: false, supported: true }
    ] }`);
    await ev(c, `window.__mock.wifiConnectFail = { code: 'WIFI_AUTH_FAILED', message: '模拟失败，不回显内部信息' }`);
    await click(c, '.card[data-id="seed-rk-wifi"] [data-action="wifi"]');
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 1`, 'Wi-Fi error test list');
    await click(c, '.wifi-row [data-ssid="Lab Board 5G"]');
    await waitFor(c, `document.querySelector('#wifi-password')`, 'Wi-Fi error test password');
    await setInput(c, '#wifi-password', raw);
    await click(c, '#wifi-submit');
    await waitFor(c, `document.querySelector('#wifi-form') && !document.querySelector('#wifi-error').hidden && !document.querySelector('#wifi-close').disabled`, 'auth error returns to password');
    assert.equal(await text(c, '#wifi-error'), '无法加入该 Wi‑Fi，请检查密码是否正确后重试。');
    assert.equal(await ev(c, "document.querySelector('#wifi-password').value"), '', '错误后清空旧密码，保留输入框供重试');
    assert.equal(await ev(c, "document.activeElement.id"), 'wifi-password');
    assert.match(await text(c, '#wifi-error'), /检查密码/, '不把后端原始错误直接显示或泄露到界面');
    await ev(c, `window.__mock.wifiConnectFail = null`);
    await setInput(c, '#wifi-password', raw);
    await click(c, '#wifi-submit');
    await waitFor(c, `document.querySelector('.wifi-summary') && !document.querySelector('#wifi-close').disabled`, 'retry after auth error succeeds');
    assert.equal(await text(c, '.wifi-ssid'), 'Lab Board 5G');
    assert.equal((await calls(c)).filter(x => /wifi-connect$/.test(x.url)).length, 4, '失败一次与重试一次各一条请求');
    await click(c, '#wifi-close');
    await waitFor(c, `!document.querySelector('#wifi-layer').classList.contains('open')`, 'closed before probe failure');

    await ev(c, `window.__mock.wifiSnapshot = { ok: true, changed: false, iface: 'wlan0', state: 'DISCONNECTED', ssid: '', ipv4: '', sshListening: true, sshReachable: false, networks: [
      { ssid: 'Lab Board 5G', dbm: -43, signal: 100, security: 'WPA2', saved: false, connected: false, supported: true },
      { ssid: 'Guest', dbm: -60, signal: 80, security: 'WPA2', saved: true, connected: false, supported: true }
    ] }`);
    await ev(c, `window.__mock.wifiProbeFail = { code: 'WIFI_ADB_UNAVAILABLE', message: '模拟细节不显示' }`);
    await click(c, '.card[data-id="seed-rk-wifi"] [data-action="wifi"]');
    await waitFor(c, `document.querySelector('[data-wifi-action="retry"]')`, 'probe failure retry state');
    assert.equal(await text(c, '.wifi-state b'), '无法读取 Wi‑Fi');
    assert.equal(await text(c, '.wifi-state p'), '无法通过 USB 读取无线网络，请检查数据线连接后重试。');
    assert.equal((await ev(c, 'document.body.innerHTML')).includes('模拟细节不显示'), false, '不使用未翻译的后端错误原文');
    await ev(c, `window.__mock.wifiProbeFail = null`);
    await click(c, '[data-wifi-action="retry"]');
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 2`, 'probe retry succeeds');
    await switchLanguage(c, 'en');
    assert.equal(await text(c, '#wifi-title'), 'Wi‑Fi settings');
    assert.equal(await text(c, '.wifi-section-head small'), 'WPA/WPA2 Personal networks only');
    assert.equal(await text(c, '.wifi-row [data-ssid="Guest"]'), 'Connect');
    assert.deepEqual(await untranslated(c), [], 'Wi‑Fi 列表与操作文案英文无残留');
    await click(c, '.wifi-row [data-ssid="Lab Board 5G"]');
    await waitFor(c, `document.querySelector('#wifi-form')`, 'English password step');
    assert.equal(await text(c, '#wifi-password-hint'), 'The password is sent only to this RK device and is not saved on this computer.');
    assert.equal(await ev(c, 'document.querySelector("#wifi-password").placeholder'), 'Enter the 8–63 character Wi‑Fi password');
    assert.deepEqual(await untranslated(c), [], 'Wi‑Fi 密码步骤英文无残留');

    await c.send('Emulation.setDeviceMetricsOverride', { width: 560, height: 560, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 140);
    let compact = await ev(c, `(() => {
      const r = el => { const b = el.getBoundingClientRect(); return { left: b.left, top: b.top, right: b.right, bottom: b.bottom, width: b.width, height: b.height }; };
      const dlg = r(document.querySelector('.wifi-dialog')), body = document.querySelector('#wifi-body');
      const actions = Array.from(document.querySelectorAll('.wifi-dialog button')).filter(el => !el.hidden && el.getClientRects().length).map(el => ({ name: el.id || el.dataset.wifiAction || el.textContent.trim(), ...r(el) }));
      return { vw: innerWidth, vh: innerHeight, dlg, body: { clientHeight: body.clientHeight, scrollHeight: body.scrollHeight }, actions };
    })()`);
    assert.ok(compact.dlg.left >= -0.5 && compact.dlg.right <= compact.vw + 0.5 && compact.dlg.top >= -0.5 && compact.dlg.bottom <= compact.vh + 0.5, 'English password dialog stays inside compact viewport: ' + JSON.stringify(compact));
    assert.ok(compact.actions.some(x => x.name === 'back') && compact.actions.some(x => x.name === 'wifi-submit') && compact.actions.every(x => x.left >= compact.dlg.left && x.right <= compact.dlg.right + 0.5 && x.top >= compact.dlg.top && x.bottom <= compact.dlg.bottom + 0.5), 'Wi‑Fi action buttons remain visible within dialog: ' + JSON.stringify(compact));
    await ev(c, `document.querySelector('[data-wifi-action="back"]').click()`);
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 2`, 'compact Wi-Fi list');
    compact = await ev(c, `(() => {
      const r = el => { const b = el.getBoundingClientRect(); return { left: b.left, top: b.top, right: b.right, bottom: b.bottom, width: b.width, height: b.height }; };
      const dlg = r(document.querySelector('.wifi-dialog')), body = document.querySelector('#wifi-body'), layer = document.querySelector('#wifi-layer');
      const actions = Array.from(document.querySelectorAll('.wifi-dialog button')).filter(el => !el.hidden && el.getClientRects().length).map(el => ({ name: el.id || el.dataset.wifiAction || el.dataset.ssid || el.textContent.trim(), ...r(el) }));
      return { vw: innerWidth, vh: innerHeight, dlg, layer: { clientHeight: layer.clientHeight, scrollHeight: layer.scrollHeight }, body: { clientHeight: body.clientHeight, scrollHeight: body.scrollHeight }, actions };
    })()`);
    assert.ok(compact.dlg.left >= -0.5 && compact.dlg.right <= compact.vw + 0.5 && compact.dlg.top >= -0.5 && compact.dlg.bottom <= compact.vh + 0.5, 'English list dialog fits compact viewport: ' + JSON.stringify(compact));
    assert.ok(compact.actions.length >= 3 && compact.actions.every(x => x.left >= compact.dlg.left && x.right <= compact.dlg.right + 0.5 && x.top >= compact.dlg.top && x.bottom <= compact.dlg.bottom + 0.5), 'compact list buttons stay inside dialog');
    await switchLanguage(c, 'zh');
    await pressKey(c, 'Escape', 'Escape', 27);
    await waitFor(c, `!document.querySelector('#wifi-layer').classList.contains('open')`, 'final close restores page');
    await c.send('Emulation.clearDeviceMetricsOverride');
  });

  await scenario('Orin Wi‑Fi：同一弹窗经 USB SSH 配网，凭证缺失/登录错误可恢复，英文与紧凑布局可读', async open => {
    const c = await open();
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'Orin RDP cards ready');
    assert.equal(await count(c, '#grid [data-action="wifi"]'), 4, '已保存用户名和密码的四张 RDP 卡片提供 Wi‑Fi 入口');
    assert.equal(await count(c, '.card[data-id="seed-orin-nx"] [data-action="wifi"]'), 1);
    assert.equal(await count(c, '.card[data-id="seed-agx-eval"] [data-action="wifi"]'), 0, '缺登录凭据的卡片不提供无效入口');
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="wifi"]');
    await waitFor(c, `document.querySelector('#wifi-layer').classList.contains('open') && document.querySelectorAll('.wifi-row').length === 3`, 'Orin Wi-Fi list ready');
    assert.equal(await text(c, '#wifi-title'), 'Wi‑Fi 设置');
    assert.match(await text(c, '#wifi-sub'), /Orin NX · 工位 · USB SSH/);
    let callsNow = await calls(c);
    assert.equal(callsNow.filter(x => /\/orin-wifi-probe$/.test(x.url)).length, 1);
    assert.equal(callsNow.filter(x => /\/wifi-probe$/.test(x.url)).length, 0, 'RDP 记录不调用 RK 配网接口');
    assert.equal(callsNow.filter(x => /orin-wifi-connect$/.test(x.url)).length, 0, '打开扫描不提交 Wi-Fi 密码');
    await click(c, '.wifi-row [data-ssid="Lab Board 5G"]');
    await waitFor(c, `document.querySelector('#wifi-password') && document.activeElement.id === 'wifi-password'`, 'Orin password step');
    assert.equal(await text(c, '#wifi-password-hint'), '密码只发送到这台 Orin 设备，不保存到本机。');
    const raw = 'Orin-Honey-456';
    await setInput(c, '#wifi-password', raw);
    await ev(c, `window.__mock.orinWifiConnectDelay = 180`);
    await click(c, '#wifi-submit');
    await waitFor(c, `document.querySelector('#wifi-body .spin') && document.querySelector('#wifi-close').disabled`, 'Orin connecting state');
    await waitFor(c, `document.querySelector('.wifi-summary') && !document.querySelector('#wifi-close').disabled`, 'Orin Wi-Fi success summary', 6000);
    assert.equal(await text(c, '.wifi-ssid'), 'Lab Board 5G');
    assert.equal(await text(c, '.wifi-addr'), '192.168.60.21');
    assert.equal(await text(c, '.wifi-ssh'), 'SSH 可连接');
    callsNow = await calls(c);
    assert.deepEqual(callsNow.filter(x => /orin-wifi-connect$/.test(x.url))[0].body, { ssid: 'Lab Board 5G', password: raw });
    assert.equal(callsNow.filter(x => /\/wifi-connect$/.test(x.url)).length, 0, '同一提交只走选定的后端通道');
    assert.equal(await ev(c, `!document.body.innerHTML.includes(${JSON.stringify(raw)}) && !JSON.stringify(window.__mock.actionCalls).includes(${JSON.stringify(raw)})`), true, '输入密码不留在 DOM 或其他动作请求中');
    await ev(c, `window.__mock.orinWifiConnectDelay = 0; window.__mock.orinWifiSnapshot = { ok: true, changed: false, iface: 'wlan0', state: 'COMPLETED', ssid: 'Lab Board 5G', ipv4: '192.168.60.21', sshListening: true, sshReachable: true, networks: [
      { ssid: 'Lab Board 5G', dbm: -41, signal: 100, security: 'WPA2', saved: true, connected: true, supported: true },
      { ssid: 'Guest', dbm: -58, signal: 82, security: 'WPA2', saved: true, connected: false, supported: true }
    ] }`);
    await click(c, '[data-wifi-action="toggle-list"]');
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 2 && document.querySelector('.wifi-summary')`, 'Orin connected network list');
    assert.equal(await text(c, '.wifi-row.current .wifi-current'), '已连接');
    await click(c, '.wifi-row [data-ssid="Guest"]');
    await waitFor(c, `document.querySelector('.wifi-ssid') && document.querySelector('.wifi-ssid').textContent === 'Guest' && !document.querySelector('#wifi-close').disabled`, 'Orin saved network connects without password');
    callsNow = await calls(c);
    assert.deepEqual(callsNow.filter(x => /orin-wifi-connect$/.test(x.url))[1].body, { ssid: 'Guest', password: '' });
    assert.equal(callsNow.filter(x => /orin-wifi-probe$/.test(x.url)).length, 2, '展开网络列表时重新扫描一次');
    await click(c, '#wifi-close');
    await waitFor(c, `!document.querySelector('#wifi-layer').classList.contains('open')`, 'Orin success dialog closed');

    await ev(c, `window.__mock.orinWifiSnapshot = { ok: true, changed: false, iface: 'wlan0', state: 'DISCONNECTED', ssid: '', ipv4: '', sshListening: true, sshReachable: false, networks: [
      { ssid: 'Lab Board 5G', dbm: -41, signal: 100, security: 'WPA2', saved: false, connected: false, supported: true },
      { ssid: 'Guest', dbm: -58, signal: 82, security: 'WPA2', saved: true, connected: false, supported: true }
    ] };
    window.__mock.orinWifiConnectFail = { code: 'ORIN_WIFI_FAILED', message: '模拟细节不显示：密码或路由器错误' };`);
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="wifi"]');
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 2`, 'Orin error list');
    await click(c, '.wifi-row [data-ssid="Lab Board 5G"]');
    await waitFor(c, `document.querySelector('#wifi-password')`, 'Orin error password step');
    await setInput(c, '#wifi-password', raw);
    await click(c, '#wifi-submit');
    await waitFor(c, `document.querySelector('#wifi-form') && !document.querySelector('#wifi-error').hidden && !document.querySelector('#wifi-close').disabled`, 'Orin join failure returns to password');
    assert.equal(await text(c, '#wifi-error'), '无法加入该 Wi‑Fi，请检查密码、信号和路由器状态后重试。');
    assert.equal(await ev(c, `document.querySelector('#wifi-password').value === '' && document.activeElement.id === 'wifi-password'`), true, '失败后清空旧密码并聚焦输入框');
    assert.equal(await ev(c, `!document.body.innerHTML.includes('模拟细节不显示')`), true, '后端错误细节不在界面泄露');
    assert.equal((await calls(c)).filter(x => /orin-wifi-connect$/.test(x.url)).length, 3);
    await ev(c, `window.__mock.orinWifiConnectFail = null`);
    await setInput(c, '#wifi-password', raw);
    await click(c, '#wifi-submit');
    await waitFor(c, `document.querySelector('.wifi-summary') && document.querySelector('.wifi-ssid').textContent === 'Lab Board 5G' && !document.querySelector('#wifi-close').disabled`, 'Orin password retry succeeds');
    assert.equal((await calls(c)).filter(x => /orin-wifi-connect$/.test(x.url)).length, 4);
    await click(c, '#wifi-close');
    await waitFor(c, `!document.querySelector('#wifi-layer').classList.contains('open')`, 'Orin retry dialog closed');

    await ev(c, `window.__mock.orinWifiProbeFail = { code: 'ORIN_WIFI_LOGIN_FAILED', message: '模拟 USB SSH 登录细节' }`);
    await click(c, '.card[data-id="seed-orin-nx"] [data-action="wifi"]');
    await waitFor(c, `document.querySelector('[data-wifi-action="retry"]')`, 'Orin probe failure retry state');
    assert.equal(await text(c, '.wifi-state b'), '无法读取 Wi‑Fi');
    assert.equal(await text(c, '.wifi-state p'), 'USB SSH 登录失败，请检查已保存的用户名和密码。');
    assert.equal(await ev(c, `!document.body.innerHTML.includes('模拟 USB SSH 登录细节')`), true);
    await ev(c, `window.__mock.orinWifiProbeFail = null`);
    await click(c, '[data-wifi-action="retry"]');
    await waitFor(c, `document.querySelectorAll('.wifi-row').length === 2`, 'Orin probe retry succeeds');
    await switchLanguage(c, 'en');
    assert.equal(await text(c, '#wifi-title'), 'Wi‑Fi settings');
    assert.match(await text(c, '#wifi-sub'), /Orin NX · 工位 · USB SSH/);
    assert.equal(await text(c, '.wifi-section-head small'), 'WPA/WPA2 Personal networks only');
    await click(c, '.wifi-row [data-ssid="Lab Board 5G"]');
    await waitFor(c, `document.querySelector('#wifi-form')`, 'English Orin password step');
    assert.equal(await text(c, '#wifi-password-hint'), 'The password is sent only to this Orin device and is not saved on this computer.');
    assert.deepEqual(await untranslated(c), [], 'Orin Wi-Fi English has no leftover Chinese');
    await c.send('Emulation.setDeviceMetricsOverride', { width: 560, height: 560, deviceScaleFactor: 1, mobile: false });
    await waitMs(c, 140);
    const compact = await ev(c, `(() => {
      const r = el => { const b = el.getBoundingClientRect(); return { left: b.left, top: b.top, right: b.right, bottom: b.bottom }; };
      const dlg = r(document.querySelector('.wifi-dialog'));
      const actions = Array.from(document.querySelectorAll('.wifi-dialog button')).filter(el => !el.hidden && el.getClientRects().length).map(el => r(el));
      return { vw: innerWidth, vh: innerHeight, dlg, actions };
    })()`);
    assert.ok(compact.dlg.left >= -0.5 && compact.dlg.right <= compact.vw + 0.5 && compact.dlg.top >= -0.5 && compact.dlg.bottom <= compact.vh + 0.5, 'Orin compact dialog fits viewport: ' + JSON.stringify(compact));
    assert.ok(compact.actions.length >= 2 && compact.actions.every(x => x.left >= compact.dlg.left && x.right <= compact.dlg.right + 0.5 && x.top >= compact.dlg.top && x.bottom <= compact.dlg.bottom + 0.5), 'Orin compact actions fit dialog: ' + JSON.stringify(compact));
  });

  await scenario('主窗口无边框：八个缩放方向均可交给宿主，标题栏和最大化状态保持正确', async open => {
    const c = await open({ nativeHost: true });
    await waitFor(c, `document.documentElement.dataset.frameless === '1' && Array.isArray(window.__rhWindowMessages)`, 'main window native host ready');
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'main window cards ready');
    const { width, height } = await ev(c, '({ width: document.documentElement.clientWidth, height: document.documentElement.clientHeight })');
    assert.ok(width > 100 && height > 100, 'viewport is large enough for border gestures');
    const sendPointer = (target, x, y) => ev(c, `(() => {
      window.__rhWindowMessages.length = 0;
      const e = new PointerEvent('pointerdown', { bubbles: true, cancelable: true, button: 0, clientX: ${x}, clientY: ${y} });
      document.querySelector(${q(target)}).dispatchEvent(e);
      return { messages: window.__rhWindowMessages.slice(), defaultPrevented: e.defaultPrevented };
    })()`);
    const edges = [
      ['.window-rail', 1, Math.round(height / 2), 'left'],
      ['.window-rail', width - 1, Math.round(height / 2), 'right'],
      ['.window-rail', Math.round(width / 2), 1, 'top'],
      ['.main', Math.round(width / 2), height - 1, 'bottom'],
      ['.window-rail', 1, 1, 'top-left'],
      ['.window-rail', width - 1, 1, 'top-right'],
      ['.main', 1, height - 1, 'bottom-left'],
      ['.main', width - 1, height - 1, 'bottom-right']
    ];
    for (const [target, x, y, edge] of edges) {
      const result = await sendPointer(target, x, y);
      assert.equal(result.defaultPrevented, true, edge + ' consumes the gesture');
      assert.deepEqual(result.messages, [{ type: 'remote-helper-window', action: 'begin-resize', edge }], edge + ' sends one native resize direction: ' + JSON.stringify(result.messages));
    }
    const drag = await sendPointer('.window-rail', Math.round(width / 2), 30);
    assert.deepEqual(drag.messages, [{ type: 'remote-helper-window', action: 'begin-drag' }], 'window rail still drags the main window');
    assert.deepEqual((await sendPointer('.main', 30, 30)).messages, [], 'main content is not a native action');
    await ev(c, `window.dispatchEvent(new CustomEvent('rh-window-state', { detail: { maximized: true } }))`);
    assert.deepEqual((await sendPointer('.main', width - 1, height - 1)).messages, [], 'maximized main window does not start a resize');
    assert.deepEqual((await sendPointer('.window-rail', Math.round(width / 2), 30)).messages, [], 'maximized main window does not start a caption drag');
    await ev(c, `window.dispatchEvent(new CustomEvent('rh-window-state', { detail: { maximized: false } }))`);
    const restore = await sendPointer('.main', width - 1, height - 1);
    assert.deepEqual(restore.messages, [{ type: 'remote-helper-window', action: 'begin-resize', edge: 'bottom-right' }], 'restored main window resizes again');
    c.close();
  });

  await scenario('native compact window keeps interactive controls clear of the caption rail', async open => {
    const c = await open({ nativeHost: true });
    await waitFor(c, `document.querySelectorAll('#grid .card').length === 5`, 'compact native cards ready');
    for (const [width, height] of [[800, 500], [700, 500], [480, 420]]) {
      await c.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false });
      await waitMs(c, 140);
      const layout = await ev(c, `(() => {
        const rect = el => { const r = el.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height }; };
        const interactive = ['#new-btn', '#usb-discover-btn', '.lang-switch button', '.theme-switch button'];
        const boxes = Array.from(document.querySelectorAll(interactive.join(','))).map(el => {
          const r = rect(el), hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
          return { id: el.id || el.dataset.language || el.dataset.themeChoice || el.textContent.trim(), ...r, hit: !!hit && (hit === el || el.contains(hit)), visible: r.width > 0 && r.height > 0 };
        });
        const railButtons = Array.from(document.querySelectorAll('.window-rail .window-btn')).map(rect);
        const sideBlocks = Array.from(document.querySelectorAll('.brand, .side-actions, .platform-box')).map(rect);
        return { frameless: document.documentElement.dataset.frameless, viewport: [innerWidth, innerHeight], boxes, railButtons, sideBlocks,
          rail: rect(document.querySelector('.window-rail')),
          overflowX: document.documentElement.scrollWidth - document.documentElement.clientWidth,
          shellColumns: getComputedStyle(document.querySelector('.shell')).gridTemplateColumns };
      })()`);
      assert.equal(layout.frameless, '1');
      assert.deepEqual(layout.viewport, [width, height]);
      assert.ok(layout.boxes.length >= 6, 'new, USB, language and theme controls are present');
      assert.ok(layout.railButtons.length === 3 && layout.railButtons.every(r => r.width === 30 && r.height === 30), 'window caption buttons stay full size');
      for (const b of layout.boxes) {
        assert.ok(b.visible, width + 'px: ' + b.id + ' stays visible');
        assert.ok(b.left >= 0 && b.right <= width + 0.5, width + 'px: ' + b.id + ' stays inside the viewport');
        assert.ok(b.bottom <= height + 0.5, width + 'px: ' + b.id + ' stays above the window bottom');
        assert.equal(b.hit, true, width + 'px: ' + b.id + ' receives hits at its centre: ' + JSON.stringify(b));
      }
      for (const b of layout.sideBlocks) {
        assert.ok(b.top >= layout.rail.bottom - 0.5, width + 'px: sidebar controls start below the full caption rail');
        assert.ok(b.left >= 0 && b.right <= width + 0.5, width + 'px: sidebar block stays inside the viewport');
      }
      assert.ok(layout.overflowX <= 0, width + 'px: compact native layout does not scroll horizontally, overflow=' + layout.overflowX);
    }
    c.close();
  });

  await scenario('SSH 无边框窗口：边缘和四角由页面交给原生缩放，标题栏拖动不受影响', async () => {
    const c = await openWorkspacePage();
    const { width, height } = await ev(c, '({ width: document.documentElement.clientWidth, height: document.documentElement.clientHeight })');
    assert.ok(width > 100 && height > 100, 'viewport is large enough for border gestures');
    const sendPointer = (target, x, y) => ev(c, `(() => {
      window.__rhWindowMessages.length = 0;
      const e = new PointerEvent('pointerdown', { bubbles: true, cancelable: true, button: 0, clientX: ${x}, clientY: ${y} });
      document.querySelector(${q(target)}).dispatchEvent(e);
      return { messages: window.__rhWindowMessages.slice(), defaultPrevented: e.defaultPrevented };
    })()`);
    const edges = [
      ['.titlebar', 1, Math.round(height / 2), 'left'],
      ['.titlebar', width - 1, Math.round(height / 2), 'right'],
      ['.titlebar', Math.round(width / 2), 1, 'top'],
      ['.files-pane', Math.round(width / 2), height - 1, 'bottom'],
      ['.titlebar', 1, 1, 'top-left'],
      ['.titlebar', width - 1, 1, 'top-right'],
      ['.files-pane', 1, height - 1, 'bottom-left'],
      ['.files-pane', width - 1, height - 1, 'bottom-right']
    ];
    for (const [target, x, y, edge] of edges) {
      const result = await sendPointer(target, x, y);
      assert.equal(result.defaultPrevented, true, edge + ' consumes the gesture');
      assert.deepEqual(result.messages, [{ t: 'window', action: 'begin-resize', edge }], edge + ' sends one native resize direction: ' + JSON.stringify(result.messages));
    }
    const drag = await sendPointer('.titlebar', Math.round(width / 2), 30);
    assert.deepEqual(drag.messages, [{ t: 'window', action: 'begin-drag' }], 'title bar still drags the window');
    assert.deepEqual((await sendPointer('.titlebar', 7, 30)).messages, [{ t: 'window', action: 'begin-drag' }], 'inside the resize border the title bar drags instead');
    assert.deepEqual((await sendPointer('.files-pane', 30, 30)).messages, [], 'file pane content is not a native action');
    await ev(c, `window.__rhSendHost({ t: 'window', maximized: true })`);
    assert.deepEqual((await sendPointer('.files-pane', width - 1, height - 1)).messages, [], 'maximized page does not start a resize');
    assert.deepEqual((await sendPointer('.titlebar', Math.round(width / 2), 30)).messages, [], 'maximized page does not start a caption drag');
    await ev(c, `window.__rhSendHost({ t: 'window', maximized: false })`);
    const restore = await sendPointer('.files-pane', width - 1, height - 1);
    assert.deepEqual(restore.messages, [{ t: 'window', action: 'begin-resize', edge: 'bottom-right' }], 'restored page resizes again');
    c.close();
  });
}

try {
  await main();
} finally {
  for (const p of [...pipe.pending.values()]) p.reject(new Error('test finished'));
  pipe.pending.clear();
  browser.kill();
  await new Promise(r => setTimeout(r, 400));
  try { rmSync(profile, { recursive: true, force: true }); } catch {}
}

const failed = results.filter(r => !r.ok);
console.log(`\nProduction UI smoke: ${results.length - failed.length}/${results.length} checks passed`);
if (failed.length) process.exit(1);
