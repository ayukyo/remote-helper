// Remote Helper's embedded RK viewer: a thin, self-contained shell around noVNC.
// Resources are always embedded in the desktop client; no external resources are loaded.
import RFB from './core/rfb.js';

const TEXT = {
  zh: {
    documentTitle: 'RK 远程桌面',
    connectingStatus: '正在连接…',
    connectedStatus: (w, h) => `已连接 · ${w}×${h}`,
    disconnectedStatus: '已断开',
    connectingTitle: '正在打开 RK 设备桌面…',
    connectingDetail: 'VNC 画面经 USB ADB 通道传输，请稍候。',
    closedTitle: '与 RK 设备的连接已断开',
    closedDetail: '设备端关闭了 VNC 会话。请确认设备仍通过 USB 连接且 Weston VNC 正在运行，然后重新加载。',
    errorTitle: 'VNC 连接中断',
    errorDetail: '无法继续接收设备桌面。请检查 USB 连接和设备端 Weston VNC 服务后重试。',
    securityTitle: 'VNC 握手失败',
    securityDetail: '设备端返回了无法识别的安全协商结果。此远程桌面仅支持设备端 Weston VNC 的默认无认证会话。',
    reload: '重新加载',
    fullscreen: '全屏',
    exitFullscreen: '退出全屏',
    hint: '鼠标与键盘输入会直接发送到 RK 设备 · 关闭窗口即断开连接',
  },
  en: {
    documentTitle: 'RK Remote Desktop',
    connectingStatus: 'Connecting…',
    connectedStatus: (w, h) => `Connected · ${w}×${h}`,
    disconnectedStatus: 'Disconnected',
    connectingTitle: 'Opening the RK device desktop…',
    connectingDetail: 'The VNC picture travels over the USB ADB tunnel, please wait.',
    closedTitle: 'Disconnected from the RK device',
    closedDetail: 'The device closed the VNC session. Make sure it is still connected over USB and Weston VNC is running, then reload.',
    errorTitle: 'VNC connection interrupted',
    errorDetail: 'The device desktop is no longer reachable. Check the USB connection and Weston VNC on the device, then retry.',
    securityTitle: 'VNC handshake failed',
    securityDetail: 'The device returned an unsupported security negotiation. This remote desktop only supports the default unauthenticated Weston VNC session.',
    reload: 'Reload',
    fullscreen: 'Fullscreen',
    exitFullscreen: 'Exit fullscreen',
    hint: 'Mouse and keyboard go straight to the RK device · close this window to disconnect',
  },
};

const params = new URLSearchParams(window.location.search);
const lang = (params.get('lang') || 'zh').toLowerCase().startsWith('en') ? 'en' : 'zh';
const t = TEXT[lang];
const token = params.get('token') || '';
const alias = params.get('alias') || params.get('serial') || (lang === 'en' ? 'RK device' : 'RK 设备');
const serial = params.get('serial') || '';

const app = document.getElementById('app');
const screenEl = document.getElementById('screen');
const statusEl = document.getElementById('status');
const overlayTitle = document.getElementById('overlay-title');
const overlayDetail = document.getElementById('overlay-detail');
const retryButton = document.getElementById('retry');
const reloadButton = document.getElementById('reload');
const fullscreenButton = document.getElementById('fullscreen');
const hintEl = document.getElementById('hint');

document.documentElement.lang = lang === 'en' ? 'en' : 'zh-CN';
document.title = `${t.documentTitle} · ${alias}`;
document.getElementById('alias').textContent = alias;
document.getElementById('serial').textContent = serial;
document.getElementById('serial').hidden = !serial;
reloadButton.textContent = t.reload;
reloadButton.title = t.reload;
fullscreenButton.textContent = t.fullscreen;
fullscreenButton.title = t.fullscreen;
retryButton.textContent = t.reload;
hintEl.textContent = t.hint;

function updateFullscreenLabel() {
  const active = Boolean(document.fullscreenElement);
  fullscreenButton.textContent = active ? t.exitFullscreen : t.fullscreen;
  fullscreenButton.title = active ? t.exitFullscreen : t.fullscreen;
}

function setConnecting() {
  app.dataset.state = 'connecting';
  statusEl.textContent = t.connectingStatus;
  overlayTitle.textContent = t.connectingTitle;
  overlayDetail.textContent = t.connectingDetail;
  retryButton.hidden = true;
}

function setConnected(rfb) {
  app.dataset.state = 'connected';
  const width = rfb._fbWidth || screenEl.querySelector('canvas')?.width || 0;
  const height = rfb._fbHeight || screenEl.querySelector('canvas')?.height || 0;
  statusEl.textContent = width && height ? t.connectedStatus(width, height) : t.connectedStatus('?', '?');
}

function setDisconnected(title, detail) {
  app.dataset.state = 'disconnected';
  statusEl.textContent = t.disconnectedStatus;
  overlayTitle.textContent = title;
  overlayDetail.textContent = detail;
  retryButton.hidden = false;
}

reloadButton.addEventListener('click', () => window.location.reload());
retryButton.addEventListener('click', () => window.location.reload());
fullscreenButton.addEventListener('click', () => {
  if (document.fullscreenElement) {
    document.exitFullscreen().catch(() => {});
  } else if (document.documentElement.requestFullscreen) {
    document.documentElement.requestFullscreen().catch(() => {});
  }
});
document.addEventListener('fullscreenchange', updateFullscreenLabel);

// Windows（WebView2）：页面由桌面客户端通过进程内虚拟 HTTPS 源提供，VNC 字节经 WebMessage 桥接，
// 不开启本机监听端口。Linux（WebKitGTK）继续使用令牌保护的仅回环 WebSocket。
const nativeWebView = window.chrome && window.chrome.webview ? window.chrome.webview : null;

function bytesToBase64(bytes) {
  let binary = '';
  const chunkSize = 0x8000;
  for (let offset = 0; offset < bytes.length; offset += chunkSize) {
    binary += String.fromCharCode.apply(null, bytes.subarray(offset, offset + chunkSize));
  }
  return btoa(binary);
}

function base64ToBytes(text) {
  const binary = atob(text);
  const bytes = new Uint8Array(binary.length);
  for (let index = 0; index < binary.length; index += 1) bytes[index] = binary.charCodeAt(index);
  return bytes;
}

// A WebSocket-like raw channel backed by WebView2 WebMessage (noVNC accepts any such object).
class BridgeChannel {
  constructor() {
    this.binaryType = 'arraybuffer';
    this.protocol = '';
    this.readyState = 0;
    this.onopen = null;
    this.onmessage = null;
    this.onerror = null;
    this.onclose = null;
    this._id = `${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
    this._listening = true;
    this._handle = (event) => this._receive(event.data);
    nativeWebView.addEventListener('message', this._handle);
    nativeWebView.postMessage({ t: 'open', id: this._id });
  }

  send(data) {
    if (this.readyState !== 1 || !data) return;
    const bytes = data instanceof Uint8Array
      ? data
      : data instanceof ArrayBuffer
        ? new Uint8Array(data)
        : new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
    nativeWebView.postMessage({ t: 'data', id: this._id, d: bytesToBase64(bytes) });
  }

  close() {
    if (this.readyState >= 2) return;
    this.readyState = 2;
    nativeWebView.postMessage({ t: 'close', id: this._id });
  }

  _emit(name, event) {
    const handler = this[name];
    if (typeof handler === 'function') handler.call(this, event);
  }

  _receive(message) {
    if (!message || typeof message !== 'object' || message.id !== this._id) return;
    if (message.t === 'open') {
      if (this.readyState !== 0) return;
      this.readyState = 1;
      this._emit('onopen', { target: this });
    } else if (message.t === 'data') {
      if (this.readyState > 1 || typeof message.d !== 'string') return;
      let bytes;
      try {
        bytes = base64ToBytes(message.d);
      } catch {
        this._emit('onerror', { message: 'Invalid VNC data from the desktop bridge' });
        return;
      }
      this._emit('onmessage', { data: bytes.buffer });
    } else if (message.t === 'error') {
      this._emit('onerror', { message: message.message || 'VNC bridge error' });
    } else if (message.t === 'close') {
      if (this.readyState === 3) return;
      this.readyState = 3;
      if (this._listening) {
        nativeWebView.removeEventListener('message', this._handle);
        this._listening = false;
      }
      const clean = Boolean(message.clean);
      this._emit('onclose', { wasClean: clean, code: clean ? 1000 : 1006, reason: typeof message.reason === 'string' ? message.reason : '' });
    }
  }
}

function start() {
  setConnecting();
  let target;
  if (nativeWebView) {
    target = new BridgeChannel();
  } else {
    if (!token || !/^[0-9a-f]{32,128}$/i.test(token)) {
      setDisconnected(t.errorTitle, lang === 'en' ? 'The remote desktop session token is missing or malformed. Reopen the connection from Remote Helper.' : '远程桌面会话令牌缺失或格式不正确，请回到 Remote Helper 重新连接。');
      return;
    }
    target = `ws://${window.location.host}/ws?token=${encodeURIComponent(token)}`;
  }
  let rfb;
  try {
    rfb = new RFB(screenEl, target, { shared: true });
  } catch (error) {
    setDisconnected(t.errorTitle, String(error && error.message ? error.message : error));
    return;
  }
  rfb.scaleViewport = true;
  rfb.resizeSession = false;
  rfb.clipViewport = false;
  rfb.focusOnClick = true;
  rfb.background = '#0a0e13';
  // Prefer responsiveness for a USB-tethered embedded desktop.
  rfb.qualityLevel = 6;
  rfb.compressionLevel = 2;

  rfb.addEventListener('connect', () => {
    if (app.dataset.state === 'disconnected') return;
    setConnected(rfb);
    window.setTimeout(() => {
      try { rfb.focus(); } catch { /* window may already be gone */ }
    }, 30);
  });
  rfb.addEventListener('disconnect', (event) => {
    const detail = event.detail || {};
    if (detail.clean) {
      setDisconnected(t.closedTitle, t.closedDetail);
    } else {
      const reason = typeof detail.reason === 'string' && detail.reason !== '正常' && detail.reason !== 'Normal' ? detail.reason : '';
      setDisconnected(t.errorTitle, reason ? `${t.errorDetail}\n${reason}` : t.errorDetail);
    }
  });
  rfb.addEventListener('securityfailure', (event) => {
    const detail = event.detail || {};
    const extra = [detail.reason, detail.status != null ? `status ${detail.status}` : ''].filter(Boolean).join(' · ');
    setDisconnected(t.securityTitle, extra ? `${t.securityDetail}\n${extra}` : t.securityDetail);
  });
  window.addEventListener('beforeunload', () => {
    try { rfb.disconnect(); } catch { /* ignore */ }
  });
}

start();
