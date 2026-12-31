// Generates docs/ssh-workspace-real.png from the PRODUCTION SSH workspace
// (app/ssh/index.html + app/ssh/workspace.js + vendored xterm.js) in headless Edge.
// The native WebView2 bridge is replaced by an in-page mock of the host contract
// with isolated demo data. No network, no real host, no credentials, no device access.
// Usage: node tests/ssh-workspace-shot.mjs [output.png]
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync, mkdirSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const edge = process.env.EDGE_PATH || 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe';
if (!existsSync(edge)) { console.error('SKIP: browser not found at ' + edge + ' (set EDGE_PATH)'); process.exit(0); }
const output = path.resolve(process.argv[2] || path.join(root, 'docs', 'ssh-workspace-real.png'));
const sleep = ms => new Promise(r => setTimeout(r, ms));
const sshUrl = pathToFileURL(path.join(root, 'app', 'ssh', 'index.html')).href;

// Injected before workspace.js runs. Implements only the documented host contract.
function mockSshHost() {
  const listeners = [];
  const posted = [];
  const base64 = text => btoa(unescape(encodeURIComponent(text)));
  const green = s => '\x1b[32m' + s + '\x1b[0m';
  const blue = s => '\x1b[34m' + s + '\x1b[0m';
  const dim = s => '\x1b[2m' + s + '\x1b[0m';
  const prompt = green('demo@orin-nx') + ':' + blue('~') + '$ ';
  const transcript = [
    prompt + 'uname -m',
    'aarch64',
    prompt + 'ls -lh ~/logs',
    'total 12K',
    '-rw-r--r-- 1 demo demo 2.4K Dec 28 14:32 deploy.log',
    '-rw-r--r-- 1 demo demo 1.1K Dec 28 14:32 service.log',
    prompt + 'sha256sum ~/logs/deploy.log',
    '3f0c9a6e51d24b8c7a10f9e2d4c6b8a0e7f1d3c5b9a2e4f6081c3d5e7f9a0b2c  /home/demo/logs/deploy.log',
    prompt + 'echo "upload complete"',
    'upload complete',
    prompt
  ].join('\r\n');
  const entries = [
    { path: '/home/demo/config', name: 'config', isDir: true, size: 0, modified: 1798431120 },
    { path: '/home/demo/logs', name: 'logs', isDir: true, size: 0, modified: 1798431300 },
    { path: '/home/demo/deploy.sh', name: 'deploy.sh', isDir: false, size: 2156, modified: 1798431240 },
    { path: '/home/demo/README.md', name: 'README.md', isDir: false, size: 3480, modified: 1798430000 },
    { path: '/home/demo/checksums.sha256', name: 'checksums.sha256', isDir: false, size: 412, modified: 1798431180 },
    { path: '/home/demo/demo-bundle.tar.gz', name: 'demo-bundle.tar.gz', isDir: false, size: 10066329, modified: 1798429900 },
    { path: '/home/demo/start-demo.service', name: 'start-demo.service', isDir: false, size: 286, modified: 1798429200 },
    { path: '/home/demo/notes.txt', name: 'notes.txt', isDir: false, size: 1024, modified: 1798428000 }
  ];
  const host = {
    postMessage(message) {
      let m; try { m = typeof message === 'string' ? JSON.parse(message) : message; } catch (_) { return; }
      posted.push(m);
      if (m.t === 'init') {
        setTimeout(() => {
          send({ t: 'ready', host: '192.0.2.47', alias: 'Orin NX · 工位', username: 'demo', home: '/home/demo', maximized: false });
          send({ t: 'shell', state: 'open' });
          send({ t: 'output', d: base64(transcript) });
        }, 80);
      } else if (m.t === 'list') {
        const requested = typeof m.path === 'string' && m.path ? m.path : '/home/demo';
        setTimeout(() => {
          if (requested === '/home/demo') send({ t: 'reply', id: m.id, ok: true, result: { path: '/home/demo', parent: '/home', home: '/home/demo', entries } });
          else send({ t: 'reply', id: m.id, ok: true, result: { path: requested, parent: '/home/demo', home: '/home/demo', entries: [] } });
        }, 60);
      } else if (m.t === 'resize' || m.t === 'window') {
        // No native window is involved in the headless capture.
      } else if (m.t === 'input') {
        // Echo nothing: this capture is read-only.
      } else if (m.t === 'compress' || m.t === 'extract') {
        const entryPath = m.t === 'compress' ? '/home/demo/' + m.name : m.path;
        const entryName = entryPath.split('/').pop();
        const direction = m.t;
        const heldForCancel = m.t === 'compress' && m.name === 'slow.zip';
        setTimeout(() => {
          send({ t: 'reply', id: m.id, ok: true, result: { started: true } });
          const transfer = { t: 'transfer', id: m.id, direction, name: entryName, remotePath: entryPath, total: 4096, skipped: 0, message: '' };
          if (heldForCancel) { send({ ...transfer, state: 'started', done: 0 }); return; }
          if (!entries.some(entry => entry.path === entryPath)) entries.push({ path: entryPath, name: entryName, isDir: direction === 'extract', size: 4096, modified: 1798432000 });
          setTimeout(() => send({ ...transfer, state: 'started', done: 0 }), 40);
          setTimeout(() => send({ ...transfer, state: 'progress', done: 2048 }), 100);
          setTimeout(() => send({ ...transfer, state: 'completed', done: 4096 }), 180);
        }, 20);
      } else if (m.t === 'download') {
        const entryName = m.path.split('/').pop();
        setTimeout(() => {
          send({ t: 'reply', id: m.id, ok: true, result: { canceled: false } });
          const transfer = { t: 'transfer', id: m.id, direction: 'download', name: entryName, remotePath: m.path, total: 4096, done: 0, skipped: 0, message: '' };
          setTimeout(() => send({ ...transfer, state: 'started' }), 40);
          setTimeout(() => send({ ...transfer, state: 'progress', done: 2048 }), 100);
          if (m.verify) setTimeout(() => send({ ...transfer, state: 'verifying', done: 4096 }), 150);
          setTimeout(() => send({ ...transfer, state: 'completed', done: 4096, verified: !!m.verify }), m.verify ? 1600 : 180);
        }, 20);
      } else if (m.t === 'upload') {
        setTimeout(() => {
          send({ t: 'reply', id: m.id, ok: true, result: { started: true } });
          const transfer = { t: 'transfer', id: m.id, direction: 'upload', name: 'firmware.bin', remotePath: '/home/demo/firmware.bin', total: 4096, done: 0, skipped: 0, message: '' };
          setTimeout(() => send({ ...transfer, state: 'started' }), 40);
          setTimeout(() => send({ ...transfer, state: 'progress', done: 2048 }), 100);
          if (m.verify) setTimeout(() => send({ ...transfer, state: 'verifying', done: 4096 }), 150);
          setTimeout(() => send({ ...transfer, state: 'completed', done: 4096, verified: !!m.verify }), m.verify ? 1600 : 180);
        }, 20);
      } else if (m.t === 'mkdir') {
        const entryPath = (m.path === '/' ? '' : m.path) + '/' + m.name;
        setTimeout(() => {
          if (!entries.some(entry => entry.path === entryPath)) entries.push({ path: entryPath, name: m.name, isDir: true, size: 0, modified: 1798432000 });
          send({ t: 'reply', id: m.id, ok: true, result: {} });
        }, 20);
      } else if (m.t === 'cancel-transfer') {
        setTimeout(() => send({ t: 'reply', id: m.id, ok: true, result: { canceled: true } }), 20);
      } else if (m.id) {
        setTimeout(() => send({ t: 'reply', id: m.id, ok: false, error: { code: 'SSH_OPERATION_FAILED', message: 'Screenshot harness is read-only (mock host).' } }), 20);
      }
    },
    addEventListener(type, listener) { if (type === 'message') listeners.push(listener); }
  };
  function send(message) {
    for (const listener of listeners) listener({ data: JSON.stringify(message) });
  }
  window.__rhSshPosted = posted;
  window.__rhSshInject = send;
  Object.defineProperty(window, 'chrome', { value: { webview: host }, configurable: true });
}

const profile = mkdtempSync(path.join(tmpdir(), 'rh-ssh-shot-'));
const env = {};
for (const [key, value] of Object.entries(process.env)) { if (/^(no_proxy|http_proxy|https_proxy|all_proxy)$/i.test(key)) continue; env[key] = value; }
env.NO_PROXY = '127.0.0.1,localhost';
let browserLog = '';
const browser = spawn(edge, ['--headless=new', '--remote-debugging-pipe', '--remote-allow-origins=*', '--user-data-dir=' + profile,
  '--no-first-run', '--disable-gpu', '--disable-extensions', '--hide-scrollbars', '--window-size=1360,840', 'about:blank'], { stdio: ['ignore', 'ignore', 'pipe', 'pipe', 'pipe'], env });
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
    let msg; try { msg = JSON.parse(raw); } catch (_) { browserLog += ' [bad CDP frame: ' + raw.slice(0, 120) + ']'; continue; }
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
async function ev(session, expression) {
  const r = await sendPipe('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, session);
  if (r.exceptionDetails) throw new Error('evaluate failed: ' + (r.exceptionDetails.exception?.description || r.exceptionDetails.text) + '\n  while: ' + expression.slice(0, 220));
  return r.result.value;
}
async function waitFor(session, expression, label, timeout = 8000) {
  const start = Date.now(); let last;
  while (Date.now() - start < timeout) {
    try { last = await ev(session, `Boolean(${expression})`); if (last) return; } catch (e) { last = e.message; }
    await sleep(60);
  }
  throw new Error('timeout waiting for ' + (label || expression) + ' (last=' + last + ')\nproblems: ' + pipe.problems.join('\n'));
}

let code = 0;
try {
  const { targetId } = await sendPipe('Target.createTarget', { url: 'about:blank' });
  const { sessionId } = await sendPipe('Target.attachToTarget', { targetId, flatten: true });
  await sendPipe('Runtime.enable', {}, sessionId);
  await sendPipe('Page.enable', {}, sessionId);
  await sendPipe('Emulation.setDeviceMetricsOverride', { width: 1360, height: 840, deviceScaleFactor: 1, mobile: false }, sessionId);
  await sendPipe('Page.addScriptToEvaluateOnNewDocument', { source: '(' + mockSshHost.toString() + ')();' }, sessionId);
  await sendPipe('Page.navigate', { url: sshUrl }, sessionId);
  await waitFor(sessionId, `document.readyState === 'complete' && Array.isArray(window.__rhSshPosted)`, 'SSH workspace loaded');
  await waitFor(sessionId, `document.querySelectorAll('#fileList .file-row').length === 8`, '8 demo file rows');
  await waitFor(sessionId, `document.querySelector('#headerState')?.textContent.includes('已连接')`, 'connected state');
  await waitFor(sessionId, `document.querySelector('#terminalHost')?.innerText.includes('upload complete')`, 'terminal output rendered');
  await waitFor(sessionId, `document.querySelectorAll('#terminalHost .xterm-rows > div').length >= 8`, 'xterm rows rendered');
  // Right-click an archive row: the menu must belong to that row, not the directory.
  await ev(sessionId, `(() => {
    const row = document.querySelector('#fileList .file-row[data-index="5"]');
    const rect = row.getBoundingClientRect();
    row.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: rect.right - 190, clientY: rect.top + 16 }));
  })()`);
  await waitFor(sessionId, `!document.querySelector('#fileContextMenu').hidden`, 'archive context menu');
  await ev(sessionId, `document.fonts && document.fonts.ready`);
  await sleep(450);
  const facts = await ev(sessionId, `({ width: document.documentElement.clientWidth, height: document.documentElement.clientHeight,
    rows: document.querySelectorAll('#fileList .file-row').length, state: document.querySelector('#headerState').textContent.trim(),
    target: document.querySelector('#targetLabel').textContent.trim(), itemCount: document.querySelector('#itemCount').textContent.trim(),
    selected: document.querySelector('#fileList .file-row.selected .entry-name')?.textContent || '',
    toolbar: [...document.querySelectorAll('.file-toolbar button')].map(button => ({ id: button.id, label: button.textContent.trim(), title: button.title, disabled: button.disabled })),
    layout: (() => {
      const bar = document.querySelector('.file-toolbar').getBoundingClientRect();
      const upload = document.querySelector('#uploadBtn').getBoundingClientRect();
      const folder = document.querySelector('#newFolderBtn').getBoundingClientRect();
      const pane = document.querySelector('.files-pane').getBoundingClientRect();
      return { barRight: bar.right, paneRight: pane.right, uploadLeft: upload.left, uploadTop: upload.top, uploadRight: upload.right, folderLeft: folder.left, folderRight: folder.right, folderTop: folder.top };
    })(),
    menu: [...document.querySelectorAll('#fileContextMenu button[data-action]')].map(button => ({ action: button.dataset.action, label: button.textContent.trim(), disabled: button.disabled })),
    menuRect: (() => { const r = document.querySelector('#fileContextMenu').getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; })(),
    terminalHasPrompt: document.querySelector('#terminalHost').innerText.includes('demo@orin-nx'),
    overflowX: document.documentElement.scrollWidth > document.documentElement.clientWidth,
    overflowY: document.documentElement.scrollHeight > document.documentElement.clientHeight })`);
  assert.equal(facts.rows, 8, 'all demo rows visible');
  assert.equal(facts.state, '已连接', 'header shows connected');
  assert.match(facts.target, /demo@192\.0\.2\.47/, 'target shows demo user/host');
  assert.match(facts.itemCount, /8 个项目/, 'footer count comes from host data');
  assert.equal(facts.selected, 'demo-bundle.tar.gz', 'right-click selects its own row');
  assert.deepEqual(facts.toolbar.map(item => item.id), ['uploadBtn', 'newFolderBtn'], 'file toolbar keeps upload on the left and new folder on the right');
  assert.deepEqual(facts.toolbar.map(item => item.label), ['上传', '新建文件夹']);
  assert.equal(facts.toolbar[1].title, '新建文件夹', 'new-folder tooltip is localized');
  assert.deepEqual(facts.toolbar.filter(item => item.disabled), [], 'directory-independent creation is enabled while browsing');
  assert.ok(facts.layout.uploadLeft < facts.layout.folderLeft && Math.abs(facts.layout.uploadTop - facts.layout.folderTop) < 1, 'new folder sits on the same toolbar row to the right of upload');
  assert.ok(facts.layout.folderLeft - facts.layout.uploadRight > 80, 'new folder is separated from upload by flexible space');
  assert.ok(Math.abs(facts.layout.barRight - facts.layout.folderRight - 12) < 1 && Math.abs(facts.layout.paneRight - facts.layout.folderRight - 12) < 1, 'new folder is right-aligned with the file toolbar padding');
  assert.deepEqual(facts.menu.map(item => item.action), ['download', 'rename', 'compress', 'extract', 'delete'], 'context menu contains per-entry actions only, without new folder');
  assert.deepEqual(facts.menu.filter(item => item.disabled).map(item => item.action), [], 'archive file allows every entry action');
  assert.ok(facts.menuRect.left >= 8 && facts.menuRect.top >= 8 && facts.menuRect.right <= facts.width - 8 && facts.menuRect.bottom <= facts.height - 8, 'context menu stays within viewport');
  assert.equal(facts.menu.find(item => item.action === 'extract').label, '解压到当前目录');
  assert.equal(facts.terminalHasPrompt, true, 'xterm rendered the transcript');
  assert.equal(facts.overflowX, false, 'no horizontal page overflow');
  assert.equal(facts.overflowY, false, 'no vertical page overflow');
  assert.deepEqual(pipe.problems, [], 'no uncaught errors or console errors');
  const { data } = await sendPipe('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false }, sessionId);
  const png = Buffer.from(data, 'base64');
  assert.equal(png.subarray(1, 4).toString('ascii'), 'PNG', 'captured bytes are a PNG');
  assert.ok(png.length > 15000, 'screenshot is a rendered page, not an empty frame (' + png.length + ' bytes)');
  const width = png.readUInt32BE(16), height = png.readUInt32BE(20);
  assert.ok(width >= 1000 && height >= 700, 'captured viewport dimensions sensible: ' + width + 'x' + height);
  mkdirSync(path.dirname(output), { recursive: true });
  writeFileSync(output, png);
  // Exercise the actual production UI handlers through the documented host messages.
  // 1. Folder rows cannot be extracted and keep recursive download available.
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="0"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 265 }))`);
  assert.deepEqual(await ev(sessionId, `[...document.querySelectorAll('#fileContextMenu button:disabled')].map(button => button.dataset.action)`), ['extract'], 'folder only disables extract');
  assert.equal(await ev(sessionId, `document.querySelector('#fileList .file-row.selected .entry-name').textContent`), 'config');
  await ev(sessionId, `document.querySelector('#fileContextMenu button[data-action="extract"]').click()`);
  assert.equal(await ev(sessionId, `window.__rhSshPosted.filter(message => message.t === 'extract').length`), 0, 'disabled extract sends nothing');
  // 2. Escape closes the menu without clearing the selected row.
  await ev(sessionId, `document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))`);
  assert.equal(await ev(sessionId, `document.querySelector('#fileContextMenu').hidden`), true, 'Escape closes menu');
  assert.equal(await ev(sessionId, `document.querySelector('#fileList .file-row.selected .entry-name').textContent`), 'config');
  // 3. Blank table space and the directory path itself never open a file menu.
  await ev(sessionId, `document.querySelector('#fileList').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 700 }))`);
  assert.equal(await ev(sessionId, `document.querySelector('#fileContextMenu').hidden`), true, 'blank file-list space has no menu');
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="0"]').click({ bubbles: true }), document.querySelector('#fileList').dispatchEvent(new KeyboardEvent('keydown', { key: 'Delete', bubbles: true, cancelable: true }))`);
  await ev(sessionId, `document.querySelector('#modalCancel').click()`);
  // 4. A directory download asks the backend to recurse (isDir), not to download a file stream.
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="0"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 265 }))`);
  await ev(sessionId, `document.querySelector('#fileContextMenu button[data-action="download"]').click()`);
  await waitFor(sessionId, `window.__rhSshPosted.some(message => message.t === 'download' && message.path === '/home/demo/config' && message.isDir === true)`, 'directory download request');
  await waitFor(sessionId, `document.querySelector('#transferCard').hidden === false && document.querySelector('#transferKind').textContent.includes('正在下载')`, 'directory download progress card');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('下载完成')`, 'directory download completion');
  await waitFor(sessionId, `[...document.querySelectorAll('#toastRegion .toast')].some(toast => toast.textContent.includes('下载完成') && toast.textContent.includes('config'))`, 'directory download toast');
  // 5. Compress shows format + name, posts the explicit payload, and refreshes the SFTP list on success.
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="5"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 440 }))`);
  await ev(sessionId, `document.querySelector('#fileContextMenu button[data-action="compress"]').click()`);
  await waitFor(sessionId, `!document.querySelector('#modal').hidden && document.querySelector('#modalSelect').value === 'zip'`, 'compress dialog');
  assert.equal(await ev(sessionId, `[...document.querySelector('#modalSelect').options].map(option => option.value).join(',')`), 'zip,tar,tar.gz');
  assert.equal(await ev(sessionId, `document.querySelector('#modalInput').value`), 'demo-bundle', 'archive name derived from file');
  await ev(sessionId, `document.querySelector('#modalConfirm').click()`);
  await waitFor(sessionId, `window.__rhSshPosted.some(message => message.t === 'compress' && message.path === '/home/demo/demo-bundle.tar.gz' && message.name === 'demo-bundle.zip' && message.format === 'zip')`, 'compress request payload');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('压缩完成')`, 'compress completion');
  await waitFor(sessionId, `document.querySelectorAll('#fileList .file-row').length === 9`, 'refreshed list includes archive');
  assert.equal(await ev(sessionId, `[...document.querySelectorAll('#fileList .entry-name')].some(node => node.textContent === 'demo-bundle.zip')`), true, 'new archive is listed after refresh');
  // 6. Extract confirms the target folder then posts the archive path; no local filesystem path is sent by the renderer.
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="5"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 440 }))`);
  await ev(sessionId, `document.querySelector('#fileContextMenu button[data-action="extract"]').click()`);
  await waitFor(sessionId, `!document.querySelector('#modal').hidden && document.querySelector('#modalTitle').textContent.includes('解压')`, 'extract confirmation');
  assert.match(await ev(sessionId, `document.querySelector('#modalMessage').textContent`), /demo-bundle/);
  await ev(sessionId, `document.querySelector('#modalConfirm').click()`);
  await waitFor(sessionId, `window.__rhSshPosted.some(message => message.t === 'extract' && message.path === '/home/demo/demo-bundle.tar.gz' && Object.keys(message).sort().join(',') === 'id,lang,path,t')`, 'extract request payload');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('解压完成')`, 'extract completion');
  // 7. Right-click/keyboard context menu both select the row they target; language switch relabels.
  await ev(sessionId, `document.querySelector('#fileList').focus(), document.querySelector('#fileList').dispatchEvent(new KeyboardEvent('keydown', { key: 'ContextMenu', bubbles: true, cancelable: true }))`);
  assert.equal(await ev(sessionId, `document.querySelector('#fileContextMenu').hidden`), false, 'keyboard opens context menu');
  await ev(sessionId, `document.querySelector('#langBtn').click()`);
  await waitFor(sessionId, `document.querySelector('#fileContextMenu').hidden`, 'menu closes on language switch');
  assert.equal(await ev(sessionId, `document.querySelector('#langBtn').textContent`), '中文');
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="5"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 440 }))`);
  assert.deepEqual(await ev(sessionId, `[...document.querySelectorAll('#fileContextMenu button[data-action]')].map(button => button.textContent.trim())`), ['Download', 'Rename', 'Compress…', 'Extract to this folder', 'Delete']);
  assert.deepEqual(await ev(sessionId, `[document.querySelector('#newFolderBtn').textContent.trim(), document.querySelector('#newFolderBtn').title, document.querySelector('#uploadBtn').textContent.trim()]`), ['New folder', 'New folder', 'Upload'], 'toolbar labels follow the selected language');
  await ev(sessionId, `document.querySelector('#langBtn').click()`);
  await waitFor(sessionId, `document.querySelector('#langBtn').textContent === 'EN'`, 'language restored');
  // 8. Cancel on a running archive action sends the job id and keeps the card visible until a terminal event.
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="5"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 440 }))`);
  await ev(sessionId, `document.querySelector('#fileContextMenu button[data-action="compress"]').click()`);
  await ev(sessionId, `document.querySelector('#modalInput').value = 'slow', document.querySelector('#modalInput').dispatchEvent(new Event('input', { bubbles: true })), document.querySelector('#modalConfirm').click()`);
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('正在压缩')`, 'compress in progress');
  assert.deepEqual(await ev(sessionId, `[document.querySelector('#uploadBtn').disabled, document.querySelector('#newFolderBtn').disabled]`), [true, true], 'both toolbar creation actions are disabled while a transfer is active');
  assert.equal(await ev(sessionId, `document.querySelector('#transferCancel').textContent`), '取消');
  await ev(sessionId, `document.querySelector('#transferCancel').click()`);
  await waitFor(sessionId, `window.__rhSshPosted.some(message => message.t === 'cancel-transfer')`, 'cancel request');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('正在取消…') && document.querySelector('#transferCancel').disabled`, 'cancel pending state');
  const lastCompress = await ev(sessionId, `window.__rhSshPosted.filter(message => message.t === 'compress').at(-1).id`);
  await ev(sessionId, `window.__rhSshInject({ t: 'transfer', id: ${JSON.stringify(lastCompress)}, direction: 'compress', state: 'canceled', name: 'slow.zip' })`);
  await waitFor(sessionId, `[...document.querySelectorAll('#toastRegion .toast')].some(toast => toast.textContent.includes('已取消'))`, 'cancel confirmation');
  assert.deepEqual(await ev(sessionId, `[document.querySelector('#uploadBtn').disabled, document.querySelector('#newFolderBtn').disabled]`), [false, false], 'toolbar creation actions recover after cancellation');
  // 9. New folder is a standalone toolbar action for the current directory, not a context-menu action.
  assert.equal(await ev(sessionId, `window.__rhSshPosted.filter(message => message.t === 'mkdir').length`), 0, 'no folder creation request before invoking the toolbar action');
  await ev(sessionId, `document.querySelector('#newFolderBtn').click()`);
  await waitFor(sessionId, `!document.querySelector('#modal').hidden && document.querySelector('#modalTitle').textContent === '新建文件夹'`, 'new-folder dialog from toolbar');
  assert.equal(await ev(sessionId, `document.querySelector('#modalMessage').textContent`), '/home/demo', 'dialog targets the current directory without requiring a selected row');
  await ev(sessionId, `document.querySelector('#modalCancel').click()`);
  await waitFor(sessionId, `document.querySelector('#modal').hidden`, 'new-folder dialog canceled');
  assert.equal(await ev(sessionId, `window.__rhSshPosted.filter(message => message.t === 'mkdir').length`), 0, 'canceling creates no remote folder');
  await ev(sessionId, `document.querySelector('#uploadBtn').click()`);
  // The mock opens no native chooser; only confirm the dialog-free invocation does not create a folder.
  await waitFor(sessionId, `window.__rhSshPosted.filter(message => message.t === 'upload').at(-1)?.verify === false`, 'upload defaults to no checksum');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('上传完成')`, 'default upload completes');
  assert.equal(await ev(sessionId, `window.__rhSshPosted.filter(message => message.t === 'mkdir').length`), 0, 'upload never impersonates folder creation');
  await ev(sessionId, `document.querySelector('#newFolderBtn').click()`);
  await waitFor(sessionId, `!document.querySelector('#modal').hidden && document.querySelector('#modalInput').value === ''`, 'new-folder dialog reopened');
  await ev(sessionId, `document.querySelector('#modalInput').value = 'reports', document.querySelector('#modalInput').dispatchEvent(new Event('input', { bubbles: true })), document.querySelector('#modalConfirm').click()`);
  await waitFor(sessionId, `window.__rhSshPosted.some(message => message.t === 'mkdir' && message.path === '/home/demo' && message.name === 'reports')`, 'mkdir request from toolbar');
  await waitFor(sessionId, `document.querySelector('#fileList .file-row.selected .entry-name')?.textContent === 'reports'`, 'created folder listed and selected');
  assert.equal(await ev(sessionId, `document.querySelector('#modal').hidden`), true, 'dialog closes after creation');
  assert.equal(await ev(sessionId, `document.querySelector('#newFolderBtn').textContent.trim()`), '新建文件夹', 'toolbar label restored to Chinese');
  // 10. Optional end-to-end checksums apply only to a single-file transfer; defaults keep the legacy path.
  await waitFor(sessionId, `document.querySelector('#verifyChecksum').disabled === false`, 'checksum choice enabled after directory refresh');
  assert.deepEqual(await ev(sessionId, `(() => { const box = document.querySelector('#verifyChecksum'); return [box.checked, box.disabled, box.closest('label').title]; })()`), [false, false, '传输后比较本地与远端 SHA-256。仅对单个文件上传或下载生效；校验不一致时不会替换目标文件。']);
  assert.equal(await ev(sessionId, `window.__rhSshPosted.filter(message => message.t === 'upload').length === 1 && window.__rhSshPosted.filter(message => message.t === 'upload').every(message => message.verify === false && !('localPath' in message))`), true, 'unchecked upload sends only the opt-in flag');
  await ev(sessionId, `(() => { const box = document.querySelector('#verifyChecksum'); box.checked = true; box.dispatchEvent(new Event('change', { bubbles: true })); })()`);
  assert.equal(await ev(sessionId, `localStorage.getItem('rh.ssh.verify')`), '1', 'checksum preference persists locally');
  await ev(sessionId, `document.querySelector('#uploadBtn').click()`);
  await waitFor(sessionId, `window.__rhSshPosted.filter(message => message.t === 'upload').at(-1)?.verify === true`, 'opt-in upload checksum request');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('正在校验 SHA-256')`, 'upload verifying state');
  assert.deepEqual(await ev(sessionId, `[document.querySelector('#verifyChecksum').disabled, document.querySelector('#uploadBtn').disabled, document.querySelector('#newFolderBtn').disabled]`), [true, true, true], 'verification keeps transfer controls exclusive');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('上传完成') && document.querySelector('#transferKind').textContent.includes('已校验 SHA-256')`, 'verified upload result');
  assert.deepEqual(await ev(sessionId, `[document.querySelector('#verifyChecksum').checked, document.querySelector('#verifyChecksum').disabled]`), [true, false], 'checksum preference survives a verified upload');
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="3"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 900, clientY: 350 }))`);
  await ev(sessionId, `document.querySelector('#fileContextMenu button[data-action="download"]').click()`);
  await waitFor(sessionId, `window.__rhSshPosted.some(message => message.t === 'download' && message.path === '/home/demo/README.md' && message.isDir === false && message.verify === true)`, 'single-file download checksum request');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('正在校验 SHA-256')`, 'download verifying state');
  await waitFor(sessionId, `document.querySelector('#transferKind').textContent.includes('下载完成') && document.querySelector('#transferKind').textContent.includes('已校验 SHA-256')`, 'verified download result');
  assert.equal(await ev(sessionId, `[...document.querySelectorAll('#toastRegion .toast')].some(toast => toast.textContent.includes('下载完成') && toast.textContent.includes('README.md') && toast.textContent.includes('已校验 SHA-256'))`), true, 'verified download toast names the file and checksum');
  await ev(sessionId, `window.__rhSshInject({ t: 'transfer', id: 'checksum-mismatch', direction: 'upload', state: 'failed', name: 'changed.bin', message: '传输后的 SHA-256 校验不一致，未替换目标文件。' })`);
  await waitFor(sessionId, `[...document.querySelectorAll('#toastRegion .toast')].some(toast => toast.textContent.includes('SHA-256 校验不一致') && toast.textContent.includes('未替换目标文件'))`, 'checksum failure is shown without exposing digests');
  assert.deepEqual(await ev(sessionId, `[document.querySelector('#uploadBtn').disabled, document.querySelector('#newFolderBtn').disabled, document.querySelector('#verifyChecksum').disabled]`), [false, false, false], 'failed verification restores transfer controls');
  await ev(sessionId, `document.querySelector('#langBtn').click()`);
  await waitFor(sessionId, `document.querySelector('#verifyChecksum').closest('label').title.startsWith('Compare local and remote SHA-256')`, 'checksum help follows the selected language');
  await ev(sessionId, `document.querySelector('#langBtn').click()`);
  await waitFor(sessionId, `document.querySelector('#verifyChecksum').closest('label').title.startsWith('传输后比较本地与远端')`, 'checksum help restored to Chinese');
  assert.deepEqual(pipe.problems, [], 'no uncaught errors or console errors after interactions');
  assert.deepEqual(await ev(sessionId, `window.__rhSshPosted.filter(message => !['resize', 'window', 'input', 'list'].includes(message.t) && message.id).filter(message => Object.keys(message).some(key => ['localPath', 'file', 'files', 'destination'].includes(key))).map(message => message.t)`), [], 'no local paths sent for remote file operations');
  console.log(`PASS SSH workspace screenshot + toolbar/context-menu interactions ${path.relative(root, output)} ${width}x${height} ${png.length} bytes; ${facts.state}; ${facts.itemCount}; target=${facts.target}`);
  await sendPipe('Target.closeTarget', { targetId }).catch(() => {});
} catch (err) {
  code = 1;
  console.error('FAIL ' + String(err && err.stack || err));
} finally {
  for (const p of [...pipe.pending.values()]) p.reject(new Error('finished'));
  pipe.pending.clear();
  browser.kill();
  await sleep(250);
  try { rmSync(profile, { recursive: true, force: true }); } catch (_) { /* profile may still be closing */ }
}
process.exit(code);
