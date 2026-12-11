const api = typeof browser !== 'undefined' ? browser : chrome;
const WS_URL = 'ws://127.0.0.1:38451/ws';
const HTTP_BRIDGE = 'http://127.0.0.1:38451/api/bridge';

const MUSIC_PATTERNS = [
  '*://music.youtube.com/*',
  '*://*.youtube.com/*',
  '*://music.yandex.ru/*',
  '*://music.yandex.com/*',
  '*://open.spotify.com/*',
  '*://*.vk.com/*',
  '*://*.vk.ru/*',
  '*://soundcloud.com/*'
];

let ws = null;
let reconnectTimer = null;
let lastHttpSuccessMs = 0;
let lastTrackInfo = null;

function detectBrowser() {
  const ua = navigator.userAgent.toLowerCase();
  if (ua.includes('firefox')) return 'firefox';
  if (ua.includes('edg/')) return 'edge';
  if (ua.includes('chrome')) return 'chrome';
  return 'browser';
}

function handleCommand(msg) {
  if (!msg) return;
  if (msg.type === 'eqSettings' && msg.eq) {
    api.tabs.query({ url: MUSIC_PATTERNS }).then((tabs) => {
      tabs.forEach((t) => {
        if (t.id) api.tabs.sendMessage(t.id, { type: 'pulseEq', eq: msg.eq }).catch(() => {});
      });
    }).catch(() => {});
    return;
  }
  if (msg.type !== 'command' || !msg.tabId) return;
  const parts = String(msg.tabId).split(':');
  const numericTabId = parseInt(parts[parts.length - 1], 10);
  if (!isNaN(numericTabId)) {
    api.tabs.sendMessage(numericTabId, {
      type: 'pulseCommand',
      action: msg.action,
      value: msg.value
    }).catch(() => {});
  }
}

async function sendHttpFallback(payloadObj) {
  try {
    const resp = await fetch(HTTP_BRIDGE, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payloadObj)
    });
    if (!resp.ok) return false;
    lastHttpSuccessMs = Date.now();
    const data = await resp.json().catch(() => null);
    if (data && Array.isArray(data.commands)) {
      data.commands.forEach(handleCommand);
    }
    if (data && data.eq) {
      handleCommand({ type: 'eqSettings', eq: data.eq });
    }
    return true;
  } catch {
    return false;
  }
}

function sendBridge(payloadObj) {
  if (ws && ws.readyState === WebSocket.OPEN) {
    try {
      ws.send(JSON.stringify(payloadObj));
      return;
    } catch {}
  }
  void sendHttpFallback(payloadObj);
}

function sendHello() {
  sendBridge({ type: 'extensionHello', browser: detectBrowser() });
}

function connectWs() {
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
  try {
    ws = new WebSocket(WS_URL);
    ws.onopen = () => {
      clearTimeout(reconnectTimer);
      sendHello();
    };
    ws.onmessage = (ev) => {
      try {
        handleCommand(JSON.parse(ev.data));
      } catch {}
    };
    ws.onclose = () => {
      ws = null;
      scheduleReconnect();
    };
    ws.onerror = () => {
      try { ws.close(); } catch {}
    };
  } catch {
    scheduleReconnect();
  }
}

function scheduleReconnect() {
  clearTimeout(reconnectTimer);
  reconnectTimer = setTimeout(connectWs, 3500);
}

async function injectIntoOpenTabs() {
  try {
    const tabs = await api.tabs.query({ url: MUSIC_PATTERNS });
    for (const tab of tabs) {
      if (!tab.id) continue;
      api.scripting.executeScript({
        target: { tabId: tab.id },
        files: ['content.js']
      }).catch(() => {});
    }
  } catch {}
}

api.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg) return;

  if (msg.type === 'pulseTabState' && sender.tab) {
    connectWs();
    const browserName = detectBrowser();
    const tabId = `${browserName}:${sender.tab.id}`;
    lastTrackInfo = {
      platformLabel: msg.data?.platformLabel || '',
      title: msg.data?.title || '',
      artist: msg.data?.artist || '',
      isPlaying: !!msg.data?.isPlaying
    };
    sendBridge({
      type: 'tabState',
      data: {
        ...msg.data,
        tabId,
        browser: browserName
      },
      lyrics: msg.lyrics || null
    });
    return;
  }

  if (msg.type === 'popupGetStatus') {
    connectWs();
    sendHello();
    void injectIntoOpenTabs();
    const wsConnected = !!(ws && ws.readyState === WebSocket.OPEN);
    const httpConnected = (Date.now() - lastHttpSuccessMs) < 15000;
    sendHttpFallback({ type: 'extensionHello', browser: detectBrowser() }).then((ok) => {
      sendResponse({
        connected: wsConnected || httpConnected || ok,
        transport: wsConnected ? 'WebSocket' : (ok || httpConnected ? 'HTTP Bridge' : 'offline'),
        browser: detectBrowser(),
        lastTrack: lastTrackInfo
      });
    });
    return true; // keep async channel open
  }

  if (msg.type === 'popupRescan') {
    void injectIntoOpenTabs();
    sendHello();
    sendResponse({ ok: true });
    return;
  }
});

api.tabs.onRemoved.addListener((numericId) => {
  const tabId = `${detectBrowser()}:${numericId}`;
  sendBridge({ type: 'tabClosed', tabId });
});

api.tabs.onActivated.addListener(() => {
  connectWs();
  sendHello();
  void injectIntoOpenTabs();
});

api.runtime.onInstalled.addListener(() => {
  connectWs();
  sendHello();
  void injectIntoOpenTabs();
});

api.runtime.onStartup.addListener(() => {
  connectWs();
  sendHello();
  void injectIntoOpenTabs();
});

try {
  api.alarms.create('pulseKeepAlive', { periodInMinutes: 0.25 });
  api.alarms.onAlarm.addListener((alarm) => {
    if (alarm.name === 'pulseKeepAlive') {
      connectWs();
      sendHello();
    }
  });
} catch {}

connectWs();
sendHello();
void injectIntoOpenTabs();
setInterval(() => {
  connectWs();
  sendHello();
}, 10000);
