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
  // Select a demo file row to show the real selection styling.
  await ev(sessionId, `document.querySelector('#fileList .file-row[data-index="2"]').click()`);
  await ev(sessionId, `document.fonts && document.fonts.ready`);
  await sleep(450);
  const facts = await ev(sessionId, `({ width: document.documentElement.clientWidth, height: document.documentElement.clientHeight,
    rows: document.querySelectorAll('#fileList .file-row').length, state: document.querySelector('#headerState').textContent.trim(),
    target: document.querySelector('#targetLabel').textContent.trim(), itemCount: document.querySelector('#itemCount').textContent.trim(),
    selected: document.querySelector('#fileList .file-row.selected .entry-name')?.textContent || '',
    terminalHasPrompt: document.querySelector('#terminalHost').innerText.includes('demo@orin-nx'),
    overflowX: document.documentElement.scrollWidth > document.documentElement.clientWidth,
    overflowY: document.documentElement.scrollHeight > document.documentElement.clientHeight })`);
  assert.equal(facts.rows, 8, 'all demo rows visible');
  assert.equal(facts.state, '已连接', 'header shows connected');
  assert.match(facts.target, /demo@192\.0\.2\.47/, 'target shows demo user/host');
  assert.match(facts.itemCount, /8 个项目/, 'footer count comes from host data');
  assert.equal(facts.selected, 'deploy.sh', 'selected row is deploy.sh');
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
  console.log(`PASS SSH workspace screenshot ${path.relative(root, output)} ${width}x${height} ${png.length} bytes; ${facts.state}; ${facts.itemCount}; target=${facts.target}`);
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
