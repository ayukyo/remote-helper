/*
 * Remote Helper · shared prototype core
 * ------------------------------------
 * Zero-dependency helpers shared by the three UI directions.
 * Works in browsers (window.RemoteHelper) and in Node (module.exports) for tests.
 */
(function (root, factory) {
  const api = factory();
  if (typeof module === 'object' && module.exports) module.exports = api;
  if (root) root.RemoteHelper = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const DEFAULT_PORT = 3389;
  const STORAGE_PREFIX = 'remote-helper.prototype.v1.';

  const PLATFORMS = {
    windows: {
      id: 'windows',
      name: 'Windows',
      client: 'Windows 远程桌面',
      binary: 'mstsc',
      hint: '系统自带，无需安装'
    },
    linux: {
      id: 'linux',
      name: 'Linux',
      client: 'FreeRDP',
      binary: 'xfreerdp',
      hint: '自动调用系统已有的 RDP 客户端'
    }
  };

  const GROUPS = ['未分组', '开发板', '实验室', '构建机', '直连'];

  function escapeHTML(value) {
    return String(value == null ? '' : value).replace(/[&<>"']/g, function (ch) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[ch];
    });
  }

  function isValidIPv4(host) {
    const parts = host.split('.');
    if (parts.length !== 4) return false;
    return parts.every(function (part) {
      return /^\d{1,3}$/.test(part) && Number(part) <= 255;
    });
  }

  function isHostname(host) {
    if (!host || host.length > 253) return false;
    const labels = host.split('.');
    return labels.every(function (label) {
      return /^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$/.test(label);
    });
  }

  function isIPv6(host) {
    // Friendly, dependency-free IPv6 sanity check (full or compressed groups).
    if (!/^[0-9a-fA-F:]+$/.test(host) || !host.includes(':')) return false;
    if (host.includes(':::')) return false;
    const double = host.split('::').length - 1;
    if (double > 1) return false;
    const groups = host.split(':').filter(Boolean);
    if (!groups.every(function (g) { return /^[0-9a-fA-F]{1,4}$/.test(g); })) return false;
    if (double === 0) return groups.length === 8;
    return groups.length <= 7;
  }

  function isLikelyHost(host, hasExplicitPort) {
    if (!host) return false;
    if (/^\d+(\.\d+){3}$/.test(host)) return isValidIPv4(host);
    if (host === 'localhost') return true;
    if (!isHostname(host)) return false;
    // Single-label names only count as an address when a port was given,
    // so plain search keywords are never mistaken for a host.
    return host.includes('.') || hasExplicitPort;
  }

  /**
   * Parse a pasted address into connection fields.
   * Accepted shapes (scheme and port are optional):
   *   192.0.2.47
   *   demo@192.0.2.47
   *   demo@192.0.2.47:3390
   *   demo:secret@192.0.2.47
   *   rdp://demo:secret@192.0.2.47:3389
   *   DOMAIN\\user@host.example.com
   *   user@[fe80::1]:3389
   */
  function parseAddress(raw) {
    if (typeof raw !== 'string') return null;
    let s = raw.trim();
    if (!s) return null;
    s = s.replace(/^(?:rdp|ms-rd|freerdp):\/\//i, '');
    s = s.replace(/\/+$/, '');
    if (!s || /\s/.test(s)) return null;

    let username = '';
    let password = '';
    const at = s.lastIndexOf('@');
    if (at !== -1) {
      const cred = s.slice(0, at);
      s = s.slice(at + 1);
      const colon = cred.indexOf(':');
      if (colon === -1) {
        username = cred;
      } else {
        username = cred.slice(0, colon);
        password = cred.slice(colon + 1);
      }
      if (!username || username.length > 128 || !/^[^\s:@]+$/.test(username)) return null;
    }

    let host = '';
    let port = DEFAULT_PORT;
    let hasExplicitPort = false;

    if (s.startsWith('[')) {
      const end = s.indexOf(']');
      if (end === -1) return null;
      host = s.slice(1, end);
      const rest = s.slice(end + 1);
      if (rest) {
        if (!startsWithPort(rest)) return null;
        hasExplicitPort = true;
        port = Number(rest.slice(1));
      }
      if (!isIPv6(host)) return null;
    } else {
      const parts = s.split(':');
      if (parts.length > 2) return null;
      host = parts[0];
      if (parts.length === 2) {
        if (!startsWithPort(':' + parts[1])) return null;
        hasExplicitPort = true;
        port = Number(parts[1]);
      }
      if (!isLikelyHost(host, hasExplicitPort)) return null;
    }

    if (!Number.isInteger(port) || port < 1 || port > 65535) return null;
    return { host: host, port: port, username: username, password: password };
  }

  function startsWithPort(text) {
    return /^:\d{1,5}$/.test(text);
  }

  function formatHost(host) {
    return String(host).includes(':') ? '[' + host + ']' : String(host);
  }

  function quoteArg(value) {
    const s = String(value);
    return /[\s"']/.test(s) ? '"' + s.replace(/"/g, '\\"') + '"' : s;
  }

  function buildCommand(record, platform) {
    const host = formatHost(record.host);
    const port = record.port || DEFAULT_PORT;
    if (platform === 'linux') {
      const user = record.username ? ' /u:' + quoteArg(record.username) : '';
      return 'xfreerdp /v:' + host + ':' + port + user + ' /dynamic-resolution /cert:tofu';
    }
    return 'mstsc /v:' + host + ':' + port;
  }

  function detectPlatform(userAgent) {
    const ua = String(userAgent || (typeof navigator !== 'undefined' ? navigator.userAgent : ''));
    if (/Windows/i.test(ua)) return 'windows';
    if (/Linux|X11/i.test(ua)) return 'linux';
    return 'windows';
  }

  function seedRecords(now) {
    const t = now || Date.now();
    const minute = 60 * 1000;
    const hour = 60 * minute;
    const day = 24 * hour;
    return [
      {
        id: 'seed-orin-nx', alias: 'Orin NX · 工位', host: '192.0.2.47', port: 3389,
        username: 'demo', password: 'demo-only-1', group: '开发板', pinned: true,
        lastConnectedAt: t - 8 * minute, useCount: 14, createdAt: t - 9 * day
      },
      {
        id: 'seed-perception', alias: '感知算法机', host: '192.0.2.82', port: 3389,
        username: 'ops', password: 'demo-only-2', group: '实验室', pinned: true,
        lastConnectedAt: t - 3 * hour, useCount: 6, createdAt: t - 6 * day
      },
      {
        id: 'seed-win-build', alias: 'Windows 构建机', host: '192.0.2.12', port: 3389,
        username: 'builder', password: 'demo-only-3', group: '构建机', pinned: false,
        lastConnectedAt: t - 26 * hour, useCount: 9, createdAt: t - 12 * day
      },
      {
        id: 'seed-agx-eval', alias: 'Orin AGX · 评估', host: '192.0.2.31', port: 3389,
        username: 'evaluator', password: 'demo-only-4', group: '开发板', pinned: false,
        lastConnectedAt: t - 3 * day, useCount: 3, createdAt: t - 4 * day
      },
      {
        id: 'seed-usb-direct', alias: 'USB 直连备份机', host: '203.0.113.1', port: 3389,
        username: 'backup', password: 'demo-only-5', group: '直连', pinned: false,
        lastConnectedAt: null, useCount: 0, createdAt: t - day
      }
    ];
  }

  function sortRecords(records) {
    return records.slice().sort(function (a, b) {
      if (!!a.pinned !== !!b.pinned) return a.pinned ? -1 : 1;
      const diff = (b.lastConnectedAt || 0) - (a.lastConnectedAt || 0);
      if (diff !== 0) return diff;
      return (a.createdAt || 0) - (b.createdAt || 0);
    });
  }

  function findExisting(records, parsed) {
    const sameTarget = records.filter(function (r) {
      return r.host.toLowerCase() === parsed.host.toLowerCase() && Number(r.port) === Number(parsed.port);
    });
    if (!sameTarget.length) return null;
    if (parsed.username) {
      const exact = sameTarget.find(function (r) {
        return (r.username || '').toLowerCase() === parsed.username.toLowerCase();
      });
      if (exact) return exact;
    }
    return sameTarget[0];
  }

  function matchesQuery(record, query) {
    const q = String(query || '').trim().toLowerCase();
    if (!q) return true;
    const haystack = [
      record.alias, record.host, record.host + ':' + record.port,
      record.username, record.group
    ].join(' ').toLowerCase();
    return q.split(/\s+/).every(function (token) { return haystack.includes(token); });
  }

  function relativeTime(ts, now, lang) {
    const en = lang === 'en';
    if (!ts) return en ? 'Not connected' : '尚未连接';
    const current = now || Date.now();
    const diff = current - ts;
    if (diff < 0) return en ? 'Just now' : '刚刚';
    const minute = 60 * 1000;
    if (diff < minute) return en ? 'Just now' : '刚刚';
    if (diff < 60 * minute) {
      const minutes = Math.floor(diff / minute);
      return en ? minutes + (minutes === 1 ? ' minute ago' : ' minutes ago') : minutes + ' 分钟前';
    }
    if (diff < 24 * 60 * minute) {
      const hours = Math.floor(diff / (60 * minute));
      return en ? hours + (hours === 1 ? ' hour ago' : ' hours ago') : hours + ' 小时前';
    }
    if (diff < 48 * 60 * minute) return en ? 'Yesterday' : '昨天';
    if (diff < 7 * 24 * 60 * minute) {
      const days = Math.floor(diff / (24 * 60 * minute));
      return en ? days + (days === 1 ? ' day ago' : ' days ago') : days + ' 天前';
    }
    const d = new Date(ts);
    const mm = String(d.getMonth() + 1).padStart(2, '0');
    const dd = String(d.getDate()).padStart(2, '0');
    return d.getFullYear() + '-' + mm + '-' + dd;
  }

  function monogram(record) {
    const source = (record.alias || record.host || '?').trim();
    const first = Array.from(source)[0] || '?';
    return first.toUpperCase();
  }

  function hueIndex(record) {
    let sum = 0;
    const text = String(record.host || '');
    for (let i = 0; i < text.length; i++) sum += text.charCodeAt(i);
    return sum % 5;
  }

  function maskPassword(password) {
    if (!password) return '未缓存';
    return '•'.repeat(Math.min(10, Math.max(6, String(password).length)));
  }

  function createStore(scope, options) {
    const opts = options || {};
    const key = STORAGE_PREFIX + scope;
    const platformKey = STORAGE_PREFIX + scope + '.platform';
    let memory = null;
    let memoryPlatform = null;

    function storage() {
      if (opts.storage) return opts.storage;
      try {
        if (typeof localStorage !== 'undefined') return localStorage;
      } catch (err) { /* storage can be blocked on some file:// setups */ }
      return null;
    }

    function readRaw(k) {
      const s = storage();
      if (!s) return memory && memory[k] != null ? memory[k] : null;
      try { return s.getItem(k); } catch (err) { return null; }
    }

    function writeRaw(k, value) {
      const s = storage();
      if (!s) {
        memory = memory || {};
        memory[k] = value;
        return;
      }
      try { s.setItem(k, value); } catch (err) {
        memory = memory || {};
        memory[k] = value;
      }
    }

    function now() {
      return opts.now ? opts.now() : Date.now();
    }

    function persist(records) {
      writeRaw(key, JSON.stringify({ version: 1, records: records }));
    }

    function load() {
      const raw = readRaw(key);
      if (raw) {
        try {
          const parsed = JSON.parse(raw);
          if (parsed && Array.isArray(parsed.records)) return parsed.records;
        } catch (err) { /* fall through to reseed */ }
      }
      const seeded = seedRecords(now());
      persist(seeded);
      return seeded;
    }

    let records = load();
    const undoBin = new Map();

    function commit() {
      persist(records);
      return list();
    }

    function list() {
      return sortRecords(records);
    }

    function add(data) {
      const record = {
        id: 'r-' + now().toString(36) + '-' + Math.random().toString(36).slice(2, 7),
        alias: String(data.alias || '').trim() || data.host,
        host: data.host,
        port: Number(data.port) || DEFAULT_PORT,
        username: String(data.username || '').trim(),
        password: String(data.password || ''),
        group: data.group || '未分组',
        pinned: false,
        lastConnectedAt: null,
        useCount: 0,
        createdAt: now()
      };
      records.push(record);
      commit();
      return record;
    }

    function update(id, patch) {
      const record = records.find(function (r) { return r.id === id; });
      if (!record) return null;
      ['alias', 'host', 'port', 'username', 'password', 'group', 'pinned'].forEach(function (field) {
        if (Object.prototype.hasOwnProperty.call(patch, field)) record[field] = patch[field];
      });
      if (typeof record.alias === 'string') record.alias = record.alias.trim() || record.host;
      record.port = Number(record.port) || DEFAULT_PORT;
      commit();
      return record;
    }

    function remove(id) {
      const index = records.findIndex(function (r) { return r.id === id; });
      if (index === -1) return null;
      const removed = records.splice(index, 1)[0];
      undoBin.set(id, removed);
      commit();
      return removed;
    }

    // Accepts either the record returned by remove() or its id from an undo UI.
    // The in-memory undo bin survives only for this page session, like the toast.
    function restore(recordOrId) {
      const record = typeof recordOrId === 'string' ? undoBin.get(recordOrId) : recordOrId;
      if (!record || typeof record !== 'object' || typeof record.id !== 'string') return null;
      undoBin.delete(record.id);
      if (records.some(function (r) { return r.id === record.id; })) return null;
      records.push(record);
      commit();
      return record;
    }

    function touch(id) {
      const record = records.find(function (r) { return r.id === id; });
      if (!record) return null;
      record.lastConnectedAt = now();
      record.useCount = (record.useCount || 0) + 1;
      commit();
      return record;
    }

    function togglePin(id) {
      const record = records.find(function (r) { return r.id === id; });
      if (!record) return null;
      record.pinned = !record.pinned;
      commit();
      return record;
    }

    function reset() {
      records = seedRecords(now());
      undoBin.clear();
      commit();
      return list();
    }

    function getPlatform() {
      const stored = readRaw(platformKey);
      if (stored === 'windows' || stored === 'linux') return stored;
      const detected = detectPlatform(opts.userAgent);
      writeRaw(platformKey, detected);
      return detected;
    }

    function setPlatform(platform) {
      if (platform !== 'windows' && platform !== 'linux') return getPlatform();
      writeRaw(platformKey, platform);
      return platform;
    }

    return {
      list: list,
      raw: function () { return records.slice(); },
      add: add,
      update: update,
      remove: remove,
      restore: restore,
      touch: touch,
      togglePin: togglePin,
      reset: reset,
      getPlatform: getPlatform,
      setPlatform: setPlatform
    };
  }

  return {
    DEFAULT_PORT: DEFAULT_PORT,
    STORAGE_PREFIX: STORAGE_PREFIX,
    PLATFORMS: PLATFORMS,
    GROUPS: GROUPS,
    escapeHTML: escapeHTML,
    parseAddress: parseAddress,
    buildCommand: buildCommand,
    detectPlatform: detectPlatform,
    seedRecords: seedRecords,
    sortRecords: sortRecords,
    findExisting: findExisting,
    matchesQuery: matchesQuery,
    relativeTime: relativeTime,
    monogram: monogram,
    hueIndex: hueIndex,
    maskPassword: maskPassword,
    createStore: createStore
  };
});
