(() => {
  const post = (obj) => {
    try { window.chrome?.webview?.postMessage(obj); } catch {}
  };

  const urlInput = document.getElementById('urlInput');
  const volSlider = document.getElementById('hubVolSlider');
  const volPct = document.getElementById('hubVolPct');
  const volOn = document.getElementById('hubVolOn');
  const volOff = document.getElementById('hubVolOff');
  const btnPinHub = document.getElementById('btnPinHub');
  const btnAdBlockHub = document.getElementById('btnAdBlockHub');
  const btnMiniHub = document.getElementById('btnMiniHub');
  let draggingVol = false;
  let isMiniMode = false;

  // Native smooth OS window dragging from bar background
  document.getElementById('hubBar').addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    if (e.target.closest('button, input, .url-shell, .hub-vol')) return;
    post({ type: 'startDrag' });
  });

  document.getElementById('hubBar').addEventListener('click', (e) => {
    if (!isMiniMode) return;
    if (e.target.closest('#btnMiniHub, #btnAdBlockHub, #btnPinHub, #btnHideBg, .win-btns, .hub-vol')) return;
    post({ type: 'expandIfAutoMini' });
  });

  document.getElementById('hubBar').addEventListener('dblclick', (e) => {
    if (e.target.closest('button, input, .url-shell, .hub-vol')) return;
    post({ type: 'toggleMaximize' });
  });

  // Platform switcher pills (1 click = resume/stay on last visited URL; 2 clicks = open homepage)
  let platClickTimer = null;
  document.querySelectorAll('.plat-pill').forEach(btn => {
    btn.addEventListener('click', () => {
      clearTimeout(platClickTimer);
      platClickTimer = setTimeout(() => {
        document.querySelectorAll('.plat-pill').forEach(b => b.classList.toggle('active', b === btn));
        post({ type: 'openPlatform', platform: btn.dataset.plat, url: btn.dataset.url, forceHome: false });
      }, 220);
    });
    btn.addEventListener('dblclick', (e) => {
      e.preventDefault();
      clearTimeout(platClickTimer);
      document.querySelectorAll('.plat-pill').forEach(b => b.classList.toggle('active', b === btn));
      urlInput.value = btn.dataset.url;
      post({ type: 'openPlatform', platform: btn.dataset.plat, url: btn.dataset.url, forceHome: true });
    });
  });

  const submitUrl = () => {
    const val = urlInput.value.trim();
    if (val) post({ type: 'navigate', url: val });
  };
  document.getElementById('btnGo').addEventListener('click', submitUrl);
  urlInput.addEventListener('keydown', (e) => {
    if (e.key === 'Enter') {
      e.preventDefault();
      submitUrl();
    }
  });
  urlInput.addEventListener('focus', () => urlInput.select());

  // Navigation buttons
  document.getElementById('btnBack').addEventListener('click', () => post({ type: 'nav', action: 'back' }));
  document.getElementById('btnForward').addEventListener('click', () => post({ type: 'nav', action: 'forward' }));
  document.getElementById('btnReload').addEventListener('click', () => post({ type: 'nav', action: 'reload' }));

  // Window buttons
  document.getElementById('btnMin').addEventListener('click', () => post({ type: 'window', action: 'minimize' }));
  document.getElementById('btnMax').addEventListener('click', () => post({ type: 'toggleMaximize' }));
  document.getElementById('btnClose').addEventListener('click', () => post({ type: 'window', action: 'hide' }));
  document.getElementById('btnHideBg').addEventListener('click', () => post({ type: 'window', action: 'hide' }));
  btnPinHub.addEventListener('click', () => post({ type: 'toggleTopMost' }));
  btnAdBlockHub.addEventListener('click', () => post({ type: 'toggleAdBlock' }));
  btnMiniHub.addEventListener('click', () => post({ type: 'toggleMini' }));

  // Volume controls
  function renderVol(pct, muted) {
    pct = Math.max(0, Math.min(100, Math.round(pct ?? 100)));
    const isMuted = !!muted || pct === 0;
    if (!draggingVol) volSlider.value = String(pct);
    volPct.textContent = isMuted ? '0%' : `${pct}%`;
    volOn.classList.toggle('hidden', isMuted);
    volOff.classList.toggle('hidden', !isMuted);
    volSlider.style.background = `linear-gradient(90deg, var(--c1) 0%, var(--c2) ${pct}%, rgba(255,255,255,0.2) ${pct}%)`;
  }

  document.getElementById('btnHubMute').addEventListener('click', () => post({ type: 'toggleMute' }));
  volSlider.addEventListener('pointerdown', () => { draggingVol = true; });
  volSlider.addEventListener('input', () => {
    const pct = parseInt(volSlider.value, 10);
    renderVol(pct, pct === 0);
    post({ type: 'setVolume', percent: pct });
  });
  volSlider.addEventListener('pointerup', () => { draggingVol = false; });
  volSlider.addEventListener('change', () => { draggingVol = false; });

  function highlightPlatformFromUrl(url) {
    const u = (url || '').toLowerCase();
    let plat = '';
    if (u.includes('music.youtube')) plat = 'ytmusic';
    else if (u.includes('youtube.com')) plat = 'youtube';
    else if (u.includes('music.yandex')) plat = 'yandex';
    else if (u.includes('soundcloud.com')) plat = 'soundcloud';
    else if (u.includes('spotify.com')) plat = 'spotify';
    document.querySelectorAll('.plat-pill').forEach(b => b.classList.toggle('active', b.dataset.plat === plat));
  }

  window.chrome?.webview?.addEventListener('message', (ev) => {
    const msg = ev.data;
    if (!msg) return;
    if (msg.type === 'urlChanged') {
      if (document.activeElement !== urlInput) urlInput.value = msg.url || '';
      highlightPlatformFromUrl(msg.url);
    } else if (msg.type === 'volume') {
      renderVol(msg.percent, msg.muted);
    } else if (msg.type === 'theme') {
      if (msg.c1) document.documentElement.style.setProperty('--c1', msg.c1);
      if (msg.c2) document.documentElement.style.setProperty('--c2', msg.c2);
    } else if (msg.type === 'topMost') {
      btnPinHub.classList.toggle('active', !!msg.value);
    } else if (msg.type === 'adBlock') {
      btnAdBlockHub.classList.toggle('active', !!msg.value);
    } else if (msg.type === 'language') {
      if (typeof window.applyI18n === 'function') window.applyI18n(msg.value);
    } else if (msg.type === 'miniMode') {
      isMiniMode = !!msg.value;
      btnMiniHub.classList.toggle('active', isMiniMode);
      btnMiniHub.textContent = isMiniMode ? '🗖' : '🗗';
      document.getElementById('hubBar').classList.toggle('is-mini', isMiniMode);
    }
  });

  post({ type: 'ready' });
})();
