'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const core = require('../app/ui/remote-core.js');

function fakeStorage() {
  const map = new Map();
  return {
    getItem: (k) => (map.has(k) ? map.get(k) : null),
    setItem: (k, v) => map.set(k, String(v))
  };
}

test('parseAddress understands bare hosts, accounts and explicit ports', () => {
  assert.deepEqual(core.parseAddress('192.0.2.47'), {
    host: '192.0.2.47', port: 3389, username: '', password: ''
  });
  assert.deepEqual(core.parseAddress('  demo@192.0.2.47  '), {
    host: '192.0.2.47', port: 3389, username: 'demo', password: ''
  });
  assert.deepEqual(core.parseAddress('demo:demo@192.0.2.47:3390'), {
    host: '192.0.2.47', port: 3390, username: 'demo', password: 'demo'
  });
  assert.deepEqual(core.parseAddress('rdp://admin:p@ss:w0rd@win.example.com'), {
    host: 'win.example.com', port: 3389, username: 'admin', password: 'p@ss:w0rd'
  });
  assert.deepEqual(core.parseAddress('LAB\\alice@[fe80::1]:3391'), {
    host: 'fe80::1', port: 3391, username: 'LAB\\alice', password: ''
  });
});

test('parseAddress rejects search keywords and malformed input', () => {
  for (const value of ['', 'orin', 'hello world', 'demo@', '@10.0.0.1', '10.0.0.999', '10.0.0.1:0', '10.0.0.1:70000', 'host:abc', 'a@b@c', '[fe80::1', '10.0.0.1:']) {
    assert.equal(core.parseAddress(value), null, String(value));
  }
  assert.equal(core.parseAddress('localhost').host, 'localhost');
  assert.equal(core.parseAddress('orin-nx:3389').host, 'orin-nx');
  assert.equal(core.parseAddress('orin-nx'), null);
});

test('buildCommand picks the platform client and omits the password', () => {
  const record = { host: '192.0.2.47', port: 3389, username: 'demo', password: 'secret' };
  assert.equal(core.buildCommand(record, 'windows'), 'mstsc /v:192.0.2.47:3389');
  const linuxCmd = core.buildCommand(record, 'linux');
  assert.equal(linuxCmd, 'xfreerdp /v:192.0.2.47:3389 /u:demo /dynamic-resolution /cert:tofu');
  assert.ok(!linuxCmd.includes('secret'));
  assert.equal(core.buildCommand({ host: 'fe80::1', port: 3390, username: '' }, 'windows'), 'mstsc /v:[fe80::1]:3390');
});

test('detectPlatform recognises Windows, Linux and falls back to Windows', () => {
  assert.equal(core.detectPlatform('Mozilla/5.0 (Windows NT 10.0; Win64; x64)'), 'windows');
  assert.equal(core.detectPlatform('Mozilla/5.0 (X11; Ubuntu; Linux x86_64; rv:128.0)'), 'linux');
  assert.equal(core.detectPlatform('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)'), 'windows');
});

test('store persists adds without requiring any backend', () => {
  const storage = fakeStorage();
  const store = core.createStore('unit-add', { storage, now: () => 1700000000000 });
  assert.equal(store.list().length, 5);
  const created = store.add({ host: '10.0.0.9', port: 3390, username: 'dev', password: 'pw', alias: '测试机' });
  assert.match(created.id, /^r-/);
  assert.equal(created.alias, '测试机');

  const reopened = core.createStore('unit-add', { storage });
  assert.equal(reopened.list().length, 6);
  const found = reopened.list().find((r) => r.host === '10.0.0.9');
  assert.equal(found.username, 'dev');
  assert.equal(reopened.list()[0].pinned, true);
});

test('store supports update, pin, touch, remove, restore and reset', () => {
  let clock = 1700000000000;
  const store = core.createStore('unit-mutate', { storage: fakeStorage(), now: () => clock });
  const first = store.list()[0];
  store.update(first.id, { alias: '改名', password: 'new-secret', port: '3390' });
  assert.equal(store.list().find((r) => r.id === first.id).alias, '改名');
  assert.equal(store.list().find((r) => r.id === first.id).port, 3390);

  const unpinnedId = 'seed-win-build';
  store.togglePin(unpinnedId);
  const pinnedOrder = store.list().map((r) => r.id);
  assert.equal(pinnedOrder[0], 'seed-orin-nx');
  assert.equal(pinnedOrder.indexOf(unpinnedId) < pinnedOrder.indexOf('seed-agx-eval'), true);
  assert.equal(pinnedOrder[2], unpinnedId);
  assert.equal(store.list().find((r) => r.id === unpinnedId).pinned, true);

  clock = 1700000600000;
  store.touch(first.id);
  assert.equal(store.list().find((r) => r.id === first.id).lastConnectedAt, clock);
  assert.equal(store.list().find((r) => r.id === first.id).useCount, 15);

  const removed = store.remove(first.id);
  assert.ok(!store.list().some((r) => r.id === first.id));
  const restoredById = store.restore(removed.id);
  assert.equal(restoredById.id, first.id);
  assert.ok(store.list().some((r) => r.id === first.id));
  assert.equal(store.list().find((r) => r.id === first.id).alias, '改名');
  assert.equal(store.restore(removed.id), null, '重复撤销不应重复插入');
  assert.equal(store.list().length, 5);
  const again = store.remove(first.id);
  assert.equal(store.restore(again).id, first.id, '也支持直接传 remove() 返回的记录');
  assert.equal(store.restore({ bogus: true }), null, '无效数据不应写入');
  assert.equal(store.list().every((r) => typeof r === 'object' && typeof r.id === 'string'), true);

  assert.equal(store.list().length, 5);
  store.reset();
  assert.equal(store.list().length, 5);
});

test('platform preference can be stored and overridden', () => {
  const store = core.createStore('unit-platform', { storage: fakeStorage(), userAgent: 'X11; Linux x86_64' });
  assert.equal(store.getPlatform(), 'linux');
  store.setPlatform('windows');
  assert.equal(store.getPlatform(), 'windows');
});

test('helpers format time, mask secrets and find duplicate targets', () => {
  const now = 1700000000000;
  assert.equal(core.relativeTime(null, now), '尚未连接');
  assert.equal(core.relativeTime(now - 8 * 60000, now), '8 分钟前');
  assert.equal(core.relativeTime(now - 3 * 3600000, now), '3 小时前');
  assert.equal(core.relativeTime(null, now, 'en'), 'Not connected');
  assert.equal(core.relativeTime(now - 60000, now, 'en'), '1 minute ago');
  assert.equal(core.relativeTime(now - 8 * 60000, now, 'en'), '8 minutes ago');
  assert.equal(core.relativeTime(now - 3600000, now, 'en'), '1 hour ago');
  assert.equal(core.relativeTime(now - 26 * 3600000, now, 'en'), 'Yesterday');
  assert.equal(core.relativeTime(now - 3 * 86400000, now, 'en'), '3 days ago');
  assert.equal(core.maskPassword('demo'), '••••••');
  assert.equal(core.maskPassword(''), '未缓存');
  assert.equal(core.escapeHTML('<img src=x onerror=1>'), '&lt;img src=x onerror=1&gt;');

  const records = core.seedRecords(now);
  const existing = core.findExisting(records, core.parseAddress('demo@192.0.2.47'));
  assert.equal(existing.id, 'seed-orin-nx');
  assert.equal(core.findExisting(records, core.parseAddress('root@192.0.2.47')).id, 'seed-orin-nx');
  assert.equal(core.findExisting(records, core.parseAddress('10.0.0.1')), null);
  assert.ok(core.matchesQuery(records[0], 'orin 开发板'));
  assert.ok(!core.matchesQuery(records[0], 'orin 构建机'));
  assert.equal(core.monogram(records[0]), 'O');
  assert.equal(core.monogram({ alias: '感知算法机', host: 'x' }), '感');
});
