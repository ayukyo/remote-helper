// Optional end-to-end smoke test for the three static prototypes.
// Drives a real headless Edge/Chromium over the DevTools Protocol using only
// Node's built-ins. Run: node tests/ui-smoke.mjs   (EDGE_PATH overrides the binary)
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const edge = process.env.EDGE_PATH || 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe';
if (!existsSync(edge)) { console.error('SKIP: browser not found at ' + edge + ' (set EDGE_PATH)'); process.exit(0); }
const sleep = ms => new Promise(r => setTimeout(r, ms));
const STORAGE = 'remote-helper.prototype.v1.';
const base = pathToFileURL(path.join(root, 'ui')).href;

// 2. browser + CDP plumbing (over --remote-debugging-pipe; no ports or deps)
const profile = mkdtempSync(path.join(tmpdir(), 'rh-ui-smoke-'));
const env = {};
for (const [k, v] of Object.entries(process.env)) {
  // Windows env names are case-insensitive; Chromium rejects duplicate no_proxy/NO_PROXY pairs.
  if (/^(no_proxy|http_proxy|https_proxy|all_proxy)$/i.test(k)) continue;
  env[k] = v;
}
env.NO_PROXY = '127.0.0.1,localhost';
let browserLog = '';
const browser = spawn(edge, ['--headless=new', '--remote-debugging-pipe', '--remote-allow-origins=*', '--user-data-dir=' + profile,
  '--no-first-run', '--disable-gpu', '--disable-extensions', '--hide-scrollbars', '--window-size=1440,960', 'about:blank'], { stdio: ['ignore', 'ignore', 'pipe', 'pipe', 'pipe'], env });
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
  constructor(targetId, sessionId) { this.targetId = targetId; this.sessionId = sessionId; this.problems = pipe.problems; }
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
const click = (c, sel) => ev(c, `(() => { const el = document.querySelector(${q(sel)}); if (!el) throw new Error('missing click target: ' + ${q(sel)}); el.click(); return true; })()`);
const setInput = (c, sel, value) => ev(c, `(() => { const el = document.querySelector(${q(sel)}); if (!el) throw new Error('missing input: ' + ${q(sel)}); el.focus(); el.value = ${q(value)}; el.dispatchEvent(new Event('input', { bubbles: true })); return el.value; })()`);
const pressOn = (c, sel, key) => ev(c, `(() => { const el = document.querySelector(${q(sel)}); el.dispatchEvent(new KeyboardEvent('keydown', { key: ${q(key)}, bubbles: true, cancelable: true })); return true; })()`);
const pressDoc = (c, key) => ev(c, `document.dispatchEvent(new KeyboardEvent('keydown', { key: ${q(key)}, bubbles: true, cancelable: true }))`);
const readRecords = (c, scope) => ev(c, `(() => { const raw = localStorage.getItem(${q(STORAGE + scope)}); return raw ? JSON.parse(raw).records : null; })()`);
async function waitFor(check, label, timeout = 2500) {
  const started = Date.now();
  let lastError;
  while (Date.now() - started < timeout) {
    try { if (await check()) return; } catch (err) { lastError = err; }
    await sleep(50);
  }
  throw new Error('timed out waiting for ' + label + (lastError ? ': ' + lastError.message : ''));
}

async function openPage(file) {
  const { targetId } = await sendPipe('Target.createTarget', { url: 'about:blank' });
  const { sessionId } = await sendPipe('Target.attachToTarget', { targetId, flatten: true });
  const c = new Page(targetId, sessionId);
  await c.send('Runtime.enable'); await c.send('Page.enable');
  await c.send('Page.navigate', { url: base + '/' + file });
  let ready = false;
  for (let i = 0; i < 60; i++) { await sleep(120); try { if (await ev(c, 'document.readyState') === 'complete') { ready = true; break; } } catch {} }
  if (!ready) throw new Error('page did not load: ' + base + '/' + file + ' log: ' + browserLog.slice(-500));
  await sleep(350);
  return c;
}
const results = [];
async function scenario(name, fn) {
  let c = null;
  try {
    await fn(async file => { c = await openPage(file); return c; });
    results.push({ name, ok: true });
    console.log('PASS ' + name);
  } catch (err) { results.push({ name, ok: false, err }); console.error('FAIL ' + name + '\n  ' + (err.stack || err)); }
  finally { if (c) { if (c.problems.length) { results.push({ name: 'console/runtime problems (' + name + ')', ok: false }); console.error('PROBLEMS: ' + c.problems.join('\n')); } c.close(); } }
}

try {
  // ───────────── 方案 B · 工作台 ─────────────
  await scenario('workspace: 列表、搜索、快捷粘贴、新增、编辑、删除撤销、平台切换', async open => {
    const c = await open('workspace.html');
    assert.equal(await count(c, '#grid .card'), 5);
    assert.equal(await count(c, '.add-tile'), 1);
    await setInput(c, '#search', 'orin'); await sleep(40);
    assert.equal(await count(c, '#grid .card'), 2, '搜索 orin 应命中 2 张卡片');
    assert.equal(await text(c, '#list-title'), '搜索结果');
    await click(c, '#clear-btn'); await sleep(40);
    assert.equal(await count(c, '#grid .card'), 5);

    const first = await ev(c, `document.querySelector('.card.active').dataset.id`);
    await pressDoc(c, 'ArrowDown'); await sleep(30);
    const second = await ev(c, `document.querySelector('.card.active').dataset.id`);
    assert.notEqual(first, second, '方向键应移动选中卡片');

    // 粘贴已有地址 → 快捷条 → Enter 直接模拟连接
    await setInput(c, '#search', 'demo@192.0.2.47'); await sleep(40);
    assert.ok((await text(c, '#quick-action')).includes('已有记录'));
    assert.equal(await count(c, '#grid .card'), 5, '快捷粘贴时仍保留卡片列表');
    await pressOn(c, '#search', 'Enter'); await sleep(1200);
    let recs = await readRecords(c, 'workspace');
    assert.equal(recs.find(r => r.id === 'seed-orin-nx').lastConnectedAt > Date.now() - 6000, true, '已有记录应刷新最近使用时间');
    let toasts = await ev(c, `Array.from(document.querySelectorAll('.toast')).map(t => t.textContent)`);
    assert.ok(toasts.some(t => t.includes('已交给 Windows 远程桌面')), '应显示模拟唤起通知');
    assert.equal(await ev(c, `document.querySelector('#search').value`), '');

    // 新地址（带密码）→ Enter 直接保存并模拟连接
    await setInput(c, '#search', 'newuser:newpass@10.20.30.40:3391'); await sleep(40);
    assert.ok((await text(c, '#quick-action')).includes('新设备'));
    await pressOn(c, '#search', 'Enter'); await sleep(1200);
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.length, 6);
    const a = recs.find(r => r.host === '10.20.30.40');
    assert.deepEqual([a.alias, a.port, a.username, a.password, a.group], ['10.20.30.40', 3391, 'newuser', 'newpass', '未分组']);
    toasts = await ev(c, `Array.from(document.querySelectorAll('.toast')).map(t => t.textContent)`);
    assert.ok(toasts[toasts.length - 1].includes('已交给 Windows 远程桌面'));

    // 新地址（无密码）→ 回车打开弹窗并聚焦密码 → 提交后连接
    await setInput(c, '#search', 'newbie@10.20.30.41'); await sleep(40);
    await pressOn(c, '#search', 'Enter'); await sleep(150);
    assert.ok(await ev(c, `document.querySelector('#overlay').classList.contains('open')`), '无密码新地址应打开补全弹窗');
    assert.equal(await ev(c, 'document.activeElement.id'), 'f-password', '弹窗应自动聚焦密码输入');
    await setInput(c, '#f-password', 'pw123'); await sleep(30);
    await ev(c, `document.getElementById('form').requestSubmit()`); await sleep(1200);
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.length, 7);
    const b = recs.find(r => r.host === '10.20.30.41');
    assert.deepEqual([b.username, b.password], ['newbie', 'pw123']);
    toasts = await ev(c, `Array.from(document.querySelectorAll('.toast')).map(t => t.textContent)`);
    assert.ok(toasts[toasts.length - 1].includes('已交给 Windows 远程桌面'));

    // 弹窗「仅保存」，别名留空则用主机地址
    await click(c, '#new-btn'); await sleep(80);
    await setInput(c, '#f-address', 'lab@10.20.30.42:3390'); await sleep(30);
    await setInput(c, '#f-alias', '实验室备用机');
    await click(c, '#save-only'); await sleep(150);
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.length, 8);
    let box = recs.find(r => r.host === '10.20.30.42');
    assert.deepEqual([box.alias, box.port, box.username, box.password], ['实验室备用机', 3390, 'lab', '']);

    // 编辑别名
    const boxId = box.id;
    await click(c, `[data-action="edit"][data-id="${boxId}"]`); await sleep(80);
    await setInput(c, '#f-alias', '边缘盒子'); await sleep(20);
    await ev(c, `document.getElementById('form').requestSubmit()`); await sleep(140);
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.find(r => r.id === boxId).alias, '边缘盒子');

    // 置顶切换
    await click(c, '[data-action="pin"][data-id="seed-agx-eval"]'); await sleep(80);
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.find(r => r.id === 'seed-agx-eval').pinned, true);

    // 删除 → 撤销恢复
    await click(c, `[data-action="delete"][data-id="${boxId}"]`); await sleep(300);
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.length, 7, '删除应移除记录');
    assert.equal(await count(c, `#grid .card[data-id="${boxId}"]`), 0);
    await click(c, `[data-undo="${boxId}"]`); await sleep(120);
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.length, 8, '撤销应恢复记录');
    assert.equal(await count(c, `#grid .card[data-id="${boxId}"]`), 1);

    // 平台切换 → 命令与文案随平台变化
    await click(c, '.seg button[data-platform="linux"]'); await sleep(100);
    assert.ok((await text(c, '#platform-foot')).includes('xfreerdp'));
    assert.ok(await ev(c, `Array.from(document.querySelectorAll('.card-meta')).some(m => m.textContent.includes('Linux 远程桌面'))`));

    // 重置示例（两次确认）
    await click(c, '#reset-btn'); await click(c, '#reset-btn'); await sleep(140);
    await waitFor(async () => (await readRecords(c, 'workspace')).length === 5, 'reset to restore five seed records');
    recs = await readRecords(c, 'workspace');
    assert.equal(recs.length, 5, '重置后应回到 5 条示例');
    assert.equal(await count(c, '#grid .card'), 5);
    assert.equal(c.problems.length, 0, c.problems.join('; '));
  });

  // ───────────── 方案 C · 便签拨号盘 ─────────────
  await scenario('pocket: 拨号盘、搜索、快捷粘贴、凭条编辑/删除撤销、平台切换', async open => {
    const c = await open('pocket.html');
    assert.equal(await count(c, '#rows .row'), 5);
    assert.ok((await text(c, '.t-alias')).includes('Orin NX'));
    assert.ok((await text(c, '#ticket .cmd-row code')).startsWith('mstsc /v:'));

    // 方向键切换选中 → 凭条同步
    await pressDoc(c, 'ArrowDown'); await sleep(50);
    assert.equal(await text(c, '#ticket .t-alias'), '感知算法机', '方向键下一项应更新连接凭条');

    // 搜索与清空
    await setInput(c, '#search', 'orin'); await sleep(50);
    assert.equal(await count(c, '#rows .row'), 2);
    assert.equal(await text(c, '#list-count'), '2 台设备');
    await click(c, '#clear-btn'); await sleep(50);
    assert.equal(await count(c, '#rows .row'), 5);

    // 已有地址 → 快捷条 → Enter 模拟拨号
    await setInput(c, '#search', 'demo@192.0.2.47'); await sleep(50);
    assert.equal(await text(c, '.quick .qtag'), '已有记录');
    assert.equal(await count(c, '#rows .row'), 5);
    await pressOn(c, '#search', 'Enter'); await sleep(1200);
    let recs = await readRecords(c, 'pocket');
    assert.ok(recs.find(r => r.id === 'seed-orin-nx').lastConnectedAt > Date.now() - 6000);
    let toasts = await ev(c, `Array.from(document.querySelectorAll('.toast')).map(t => t.textContent)`);
    assert.ok(toasts[toasts.length - 1].includes('已交给 Windows 远程桌面'));
    assert.equal(await ev(c, `document.querySelector('#search').value`), '');

    // 新地址带密码 → Enter 直接保存并拨号
    await setInput(c, '#search', 'newuser:newpass@10.20.30.40:3391'); await sleep(50);
    assert.equal(await text(c, '.quick .qtag'), '新设备');
    await pressOn(c, '#search', 'Enter'); await sleep(1200);
    recs = await readRecords(c, 'pocket');
    assert.equal(recs.length, 6);
    let a = recs.find(r => r.host === '10.20.30.40');
    assert.deepEqual([a.port, a.username, a.password, a.alias], [3391, 'newuser', 'newpass', '10.20.30.40']);
    toasts = await ev(c, `Array.from(document.querySelectorAll('.toast')).map(t => t.textContent)`);
    assert.ok(toasts[toasts.length - 1].includes('已交给 Windows 远程桌面'));

    // 新地址无密码 → 弹窗聚焦密码 → 提交后拨号
    await setInput(c, '#search', 'newbie@10.20.30.41'); await sleep(50);
    await pressOn(c, '#search', 'Enter'); await sleep(140);
    assert.ok(await ev(c, `document.querySelector('#overlay').classList.contains('open')`));
    assert.equal(await ev(c, 'document.activeElement.id'), 'f-password');
    await setInput(c, '#f-password', 'pw123'); await sleep(20);
    await ev(c, `document.getElementById('form').requestSubmit()`); await sleep(1200);
    recs = await readRecords(c, 'pocket');
    assert.equal(recs.length, 7);
    const fresh = recs.find(r => r.host === '10.20.30.41');
    assert.deepEqual([fresh.username, fresh.password], ['newbie', 'pw123']);
    toasts = await ev(c, `Array.from(document.querySelectorAll('.toast')).map(t => t.textContent)`);
    assert.ok(toasts[toasts.length - 1].includes('已交给 Windows 远程桌面'));

    // 凭条显示当前选中项及掩码密码（不泄露明文）
    assert.equal(await text(c, '#ticket .t-alias'), '10.20.30.41');
    assert.ok((await text(c, '#ticket .t-pass')).includes('••••'));
    assert.ok(!(await text(c, '#ticket')).includes('pw123'));
    assert.ok((await text(c, '#ticket .cmd-row code')).includes('10.20.30.41:3389'));

    // 凭条复制命令（反馈文案）
    await click(c, '#ticket .cmd-row .copy'); await sleep(80);
    assert.equal(await text(c, '#ticket .cmd-row .copy'), '已复制');
    await sleep(1550);
    assert.equal(await text(c, '#ticket .cmd-row .copy'), '复制命令');

    // 凭条编辑别名
    const freshId = fresh.id;
    await click(c, '#ticket [data-action="edit"]'); await sleep(80);
    await setInput(c, '#f-alias', '算法实验机'); await sleep(20);
    await ev(c, `document.getElementById('form').requestSubmit()`); await sleep(140);
    recs = await readRecords(c, 'pocket');
    assert.equal(recs.find(r => r.id === freshId).alias, '算法实验机');
    assert.equal(await text(c, '#ticket .t-alias'), '算法实验机');

    // 凭条删除 → 撤销
    await click(c, '#ticket [data-action="delete"]'); await sleep(140);
    recs = await readRecords(c, 'pocket');
    assert.equal(recs.length, 6, '删除应移除记录');
    await click(c, `[data-undo="${freshId}"]`); await sleep(140);
    recs = await readRecords(c, 'pocket');
    assert.equal(recs.length, 7, '撤销应恢复记录');
    assert.equal(await text(c, '#ticket .t-alias'), '算法实验机');

    // 平台切换为 Linux → 凭条命令变为 xfreerdp
    await click(c, '.seg button[data-platform="linux"]'); await sleep(100);
    assert.ok((await text(c, '#platform-foot')).includes('xfreerdp'));
    assert.ok((await text(c, '#ticket .cmd-row code')).startsWith('xfreerdp /v:'));

    // 重置示例（两次确认）
    await click(c, '#reset-btn'); await click(c, '#reset-btn'); await sleep(140);
    recs = await readRecords(c, 'pocket');
    assert.equal(recs.length, 5);
    assert.equal(await count(c, '#rows .row'), 5);
    assert.equal(c.problems.length, 0, c.problems.join('; '));
  });

  // ───────────── 方案 A · 深色命令面板（Spotlight）回归 ─────────────
  await scenario('spotlight: 列表、搜索、快捷粘贴、补密码弹窗、平台切换', async open => {
    const c = await open('spotlight.html');
    assert.equal(await count(c, '#results .row'), 5);
    await setInput(c, '#search', 'orin'); await sleep(50);
    assert.equal(await count(c, '#results .row'), 2);
    await setInput(c, '#search', ''); await sleep(40);
    assert.equal(await count(c, '#results .row'), 5);

    await setInput(c, '#search', 'demo@192.0.2.47'); await sleep(50);
    assert.equal(await count(c, '#results .row.quick'), 1);
    assert.ok((await text(c, '#results .row.quick')).includes('已保存'));
    await pressOn(c, '#search', 'Enter'); await sleep(1200);
    let recs = await readRecords(c, 'spotlight');
    assert.ok(recs.find(r => r.id === 'seed-orin-nx').lastConnectedAt > Date.now() - 6000);
    assert.ok(await ev(c, `document.getElementById('toast').classList.contains('show')`));
    assert.ok((await text(c, '#toast')).includes('已交给 Windows 远程桌面'));

    await setInput(c, '#search', 'newuser:newpass@10.20.30.40:3391'); await sleep(50);
    assert.ok((await text(c, '#results .row.quick')).includes('保存并连接'));
    await pressOn(c, '#search', 'Enter'); await sleep(1200);
    recs = await readRecords(c, 'spotlight');
    assert.equal(recs.length, 6);
    const a = recs.find(r => r.host === '10.20.30.40');
    assert.deepEqual([a.port, a.username, a.password], [3391, 'newuser', 'newpass']);
    assert.ok((await text(c, '#toast')).includes('已交给 Windows 远程桌面'));

    await setInput(c, '#search', 'newbie@10.20.30.41'); await sleep(50);
    await pressOn(c, '#search', 'Enter'); await sleep(160);
    assert.equal(await ev(c, `document.getElementById('overlay').hidden`), false, '无密码新地址应打开补全弹窗');
    await setInput(c, '#f-password', 'pw123'); await sleep(20);
    await ev(c, `document.getElementById('record-form').requestSubmit()`); await sleep(1300);
    recs = await readRecords(c, 'spotlight');
    assert.equal(recs.length, 7);
    const b = recs.find(r => r.host === '10.20.30.41');
    assert.deepEqual([b.username, b.password], ['newbie', 'pw123']);
    assert.ok((await text(c, '#toast')).includes('已交给 Windows 远程桌面'));

    await click(c, '.plat-btn[data-platform="linux"]'); await sleep(100);
    assert.ok((await text(c, '#platform-summary')).includes('xfreerdp'));
    assert.equal(c.problems.length, 0, c.problems.join('; '));
  });
} finally {
  try { browser.kill(); } catch {}
  await sleep(400);
  try { rmSync(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 150 }); } catch {}
}
const failed = results.filter(r => !r.ok);
console.log('\nUI smoke: ' + (results.length - failed.length) + '/' + results.length + ' checks passed');
if (failed.length) process.exit(1);
