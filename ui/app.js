(() => {
  const t = (key, vars) => (window.t ? window.t(key, vars) : key);

  const post = (obj) => {
    try { window.chrome?.webview?.postMessage(obj); } catch {}
  };

  const EQ_PRESETS = {
    flat: [0, 0, 0, 0, 0],
    bass: [7.5, 4.5, 0.5, 0, 1.5],
    electronic: [5.5, 3, -1, 3.5, 5],
    rock: [4.5, 2.5, -1.5, 3.5, 4.5],
    vocal: [-2.5, 1, 5, 4, 1],
    night: [-4, 1, 2, 1.5, -3.5]
  };

  const HOTKEY_KEYS = [
    'toggleVisible',
    'toggleGameMode',
    'toggleLyrics',
    'togglePin',
    'playPause',
    'nextTrack',
    'prevTrack',
    'shazam',
    'volUp',
    'volDown'
  ];

  const state = {
    settings: null,
    media: { hasTrack: false, isPlaying: false, positionSec: 0, durationSec: 0, sources: [], queue: [] },
    lyrics: { source: 'none', synced: false, instrumental: false, lines: [] },
    jam: { active: false, role: 'none', queue: [], participants: [] },
    audio: { peak: 0, left: 0, right: 0, beat: 0, bands: null },
    volume: { percent: 100, muted: false },
    extensionConnected: false,
    extensionBrowser: '',
    extensionPath: '',
    workspaceExtensionPath: '',
    hoveringCard: false,
    drawerOpen: false,
    drawerTab: 'queue',
    settingsOpen: false,
    lastActiveTrackTime: performance.now(),
    lastMediaSyncPerf: performance.now(),
    basePositionSec: 0,
    lastLyricKey: '',
    draggingSeek: false,
    draggingVol: false,
    dragWindow: null,
    shazamLast: null,
    capturingHotkey: null,
    hotkeyConflicts: [],
    i18nInitialized: false,
    i18nLang: '',
    prevRenderSig: '',
    prevQueueSig: '',
    prevSourcesSig: '',
    prevTimeSecShown: -1
  };

  const el = {
    root: document.getElementById('root'),
    anchor: document.getElementById('anchorGroup'),
    card: document.getElementById('overlayCard'),
    compactArt: document.getElementById('compactArt'),
    compactArtPh: document.getElementById('compactArtPlaceholder'),
    compactTitle: document.getElementById('compactTitle'),
    compactSub: document.getElementById('compactSub'),
    compactVizWrap: document.getElementById('compactVizWrap'),
    beatRing: document.getElementById('beatRing'),
    idleProgressTrack: document.getElementById('idleProgressTrack'),
    idleProgressFill: document.getElementById('idleProgressFill'),
    expArt: document.getElementById('expArt'),
    expArtPh: document.getElementById('expArtPlaceholder'),
    platformLabel: document.getElementById('platformLabel'),
    playlistBadge: document.getElementById('playlistBadge'),
    marqueeWrap: document.getElementById('marqueeWrap'),
    expTitle: document.getElementById('expTitle'),
    expArtist: document.getElementById('expArtist'),
    expAlbum: document.getElementById('expAlbum'),
    timeCurrent: document.getElementById('timeCurrent'),
    timeDuration: document.getElementById('timeDuration'),
    seekBar: document.getElementById('seekBar'),
    seekFill: document.getElementById('seekFill'),
    seekThumb: document.getElementById('seekThumb'),
    iconPlay: document.getElementById('iconPlay'),
    iconPause: document.getElementById('iconPause'),
    btnPin: document.getElementById('btnPin'),
    syncNudge: document.getElementById('syncNudge'),
    subsOffsetReadout: document.getElementById('subsOffsetReadout'),
    volSlider: document.getElementById('volSlider'),
    volPct: document.getElementById('volPct'),
    volIconHigh: document.getElementById('volIconHigh'),
    volIconMuted: document.getElementById('volIconMuted'),
    lyricsAttachedSlot: document.getElementById('lyricsAttachedSlot'),
    lyricsBottomSlot: document.getElementById('lyricsBottomSlot'),
    lyricsBox: document.getElementById('lyricsBox'),
    lyricsLines: document.getElementById('lyricsLines'),
    drawerPanel: document.getElementById('drawerPanel'),
    queueList: document.getElementById('queueList'),
    queueCaption: document.getElementById('queueCaption'),
    sourcesList: document.getElementById('sourcesList'),
    extStatusText: document.getElementById('extStatusText'),
    jamLiveDot: document.getElementById('jamLiveDot'),
    jamStatusTitle: document.getElementById('jamStatusTitle'),
    jamParticipantsBadge: document.getElementById('jamParticipantsBadge'),
    jamQueueList: document.getElementById('jamQueueList'),
    btnHostJam: document.getElementById('btnHostJam'),
    btnStartFrpTunnel: document.getElementById('btnStartFrpTunnel'),
    btnStartTunnel: document.getElementById('btnStartTunnel'),
    btnStartSshTunnel: document.getElementById('btnStartSshTunnel'),
    btnCopyJamUrl: document.getElementById('btnCopyJamUrl'),
    btnStopTunnel: document.getElementById('btnStopTunnel'),
    btnStopJam: document.getElementById('btnStopJam'),
    tunnelBox: document.getElementById('tunnelBox'),
    tunnelStatusText: document.getElementById('tunnelStatusText'),
    tunnelLinks: document.getElementById('tunnelLinks'),
    pubWebUrl: document.getElementById('pubWebUrl'),
    pubWsUrl: document.getElementById('pubWsUrl'),
    settingsBackdrop: document.getElementById('settingsBackdrop'),
    settingsModal: document.getElementById('settingsModal'),
    volumeOsd: document.getElementById('volumeOsd'),
    volOsdIcon: document.getElementById('volOsdIcon'),
    volFill: document.getElementById('volFill'),
    volText: document.getElementById('volText'),
    toastPill: document.getElementById('toastPill'),
    vizCanvas: document.getElementById('vizCanvas'),
    expWaveCanvas: document.getElementById('expWaveCanvas')
  };

  let hoverOpenTimer = null;
  let hoverCloseTimer = null;
  let toastTimer = null;
  let volTimer = null;
  const barHeights = new Array(20).fill(0.08);
  let wavePhase = 0;

  function fmtTime(sec) {
    if (!isFinite(sec) || sec < 0) sec = 0;
    const total = Math.floor(sec);
    const m = Math.floor(total / 60);
    const s = total % 60;
    return `${m}:${s.toString().padStart(2, '0')}`;
  }

  function showToast(msg) {
    el.toastPill.textContent = msg;
    el.toastPill.classList.remove('hidden');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.toastPill.classList.add('hidden'), 2600);
  }

  function currentPlaybackSec() {
    const m = state.media;
    if (!m.hasTrack) return 0;
    let pos = state.basePositionSec;
    if (m.isPlaying) {
      pos += (performance.now() - state.lastMediaSyncPerf) / 1000.0;
    }
    if (m.durationSec > 0) pos = Math.min(pos, m.durationSec);
    return Math.max(0, pos);
  }

  function updateExpandState() {
    const expanded = state.hoveringCard || state.settings?.pinExpanded || state.drawerOpen;
    el.card.classList.toggle('is-expanded', !!expanded);
    el.card.classList.toggle('is-idle', !expanded);
    el.btnPin.classList.toggle('active', !!state.settings?.pinExpanded);
    reportHitRegions();
  }

  el.card.addEventListener('pointerenter', () => {
    if (state.dragWindow) return;
    clearTimeout(hoverCloseTimer);
    const delay = state.settings?.hoverOpenDelayMs ?? 60;
    hoverOpenTimer = setTimeout(() => {
      state.hoveringCard = true;
      updateExpandState();
    }, delay);
  });

  el.card.addEventListener('pointerleave', () => {
    if (state.dragWindow) return;
    clearTimeout(hoverOpenTimer);
    const delay = state.settings?.hoverCloseDelayMs ?? 280;
    hoverCloseTimer = setTimeout(() => {
      state.hoveringCard = false;
      updateExpandState();
    }, delay);
  });

  el.card.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    if (e.target.closest('button, input, .seekbar, select')) return;

    const cardRect = el.card.getBoundingClientRect();
    const startCenterX = cardRect.left + cardRect.width / 2;
    const startTopY = cardRect.top;

    state.dragWindow = {
      pointerId: e.pointerId,
      startMouseX: e.clientX,
      startMouseY: e.clientY,
      offsetX: e.clientX - startCenterX,
      offsetY: e.clientY - startTopY,
      centerX: startCenterX,
      topY: startTopY,
      moved: false
    };
    try { el.card.setPointerCapture(e.pointerId); } catch {}
    reportHitRegions();
  });

  window.addEventListener('pointermove', (e) => {
    if (!state.dragWindow) return;
    const dx = e.clientX - state.dragWindow.startMouseX;
    const dy = e.clientY - state.dragWindow.startMouseY;
    if (!state.dragWindow.moved && Math.hypot(dx, dy) < 5) return;

    if (!state.dragWindow.moved) {
      state.dragWindow.moved = true;
      el.anchor.classList.add('is-dragging');
      el.root.setAttribute('data-snap', 'custom');
      el.anchor.style.right = 'auto';
      el.anchor.style.bottom = 'auto';
      el.anchor.style.transform = `translateX(-50%) scale(${state.settings?.scale ?? 1})`;
      reportHitRegions();
    }

    const cx = Math.max(150, Math.min(window.innerWidth - 150, Math.round(e.clientX - state.dragWindow.offsetX)));
    const ty = Math.max(8, Math.min(window.innerHeight - 80, Math.round(e.clientY - state.dragWindow.offsetY)));
    state.dragWindow.centerX = cx;
    state.dragWindow.topY = ty;
    el.anchor.style.left = `${cx}px`;
    el.anchor.style.top = `${ty}px`;
  });

  const finishDrag = () => {
    if (!state.dragWindow) return;
    const dw = state.dragWindow;
    state.dragWindow = null;
    el.anchor.classList.remove('is-dragging');
    try { el.card.releasePointerCapture(dw.pointerId); } catch {}

    if (dw.moved && state.settings) {
      state.settings.snapPosition = 'custom';
      state.settings.customX = dw.centerX;
      state.settings.customY = dw.topY;
      saveSettings();
    }
    reportHitRegions();
  };
  window.addEventListener('pointerup', finishDrag);
  window.addEventListener('pointercancel', finishDrag);

  el.card.addEventListener('wheel', (e) => {
    if (!state.settings?.wheelVolumeControl) return;
    e.preventDefault();
    const delta = e.deltaY < 0 ? 4 : -4;
    post({ type: 'adjustVolume', delta, osd: true });
  }, { passive: false });

  function renderVolume() {
    const pct = Math.max(0, Math.min(100, Math.round(state.volume.percent ?? 100)));
    const muted = !!state.volume.muted || pct === 0;
    if (!state.draggingVol) el.volSlider.value = String(pct);
    el.volPct.textContent = muted ? '0%' : `${pct}%`;
    el.volIconHigh.classList.toggle('hidden', muted);
    el.volIconMuted.classList.toggle('hidden', !muted);
    el.volSlider.style.background = `linear-gradient(90deg, var(--c1) 0%, var(--c2) ${pct}%, rgba(255,255,255,0.18) ${pct}%)`;
  }

  document.getElementById('btnMute').addEventListener('click', () => post({ type: 'toggleMute' }));
  el.volSlider.addEventListener('pointerdown', () => { state.draggingVol = true; });
  el.volSlider.addEventListener('input', () => {
    const pct = parseInt(el.volSlider.value, 10);
    state.volume.percent = pct;
    state.volume.muted = pct === 0;
    renderVolume();
    post({ type: 'adjustVolume', percent: pct, osd: false });
  });
  const endVolDrag = () => { state.draggingVol = false; };
  el.volSlider.addEventListener('pointerup', endVolDrag);
  el.volSlider.addEventListener('change', endVolDrag);

  document.getElementById('btnPlayPause').addEventListener('click', () => post({ type: 'mediaCmd', action: 'playPause' }));
  document.getElementById('btnNext').addEventListener('click', () => post({ type: 'mediaCmd', action: 'next' }));
  document.getElementById('btnPrev').addEventListener('click', () => post({ type: 'mediaCmd', action: 'prev' }));
  document.getElementById('btnHide').addEventListener('click', () => post({ type: 'hideOverlay' }));

  el.btnPin.addEventListener('click', () => {
    if (!state.settings) return;
    state.settings.pinExpanded = !state.settings.pinExpanded;
    saveSettings();
    updateExpandState();
  });

  const seekFromClientX = (clientX) => {
    if (!state.media.durationSec) return;
    const r = el.seekBar.getBoundingClientRect();
    const ratio = Math.max(0, Math.min(1, (clientX - r.left) / Math.max(1, r.width)));
    const sec = ratio * state.media.durationSec;
    state.basePositionSec = sec;
    state.lastMediaSyncPerf = performance.now();
    post({ type: 'mediaCmd', action: 'seek', value: sec });
  };
  el.seekBar.addEventListener('pointerdown', (e) => {
    state.draggingSeek = true;
    seekFromClientX(e.clientX);
  });
  window.addEventListener('pointermove', (e) => {
    if (state.draggingSeek) seekFromClientX(e.clientX);
  });
  window.addEventListener('pointerup', () => { state.draggingSeek = false; });

  function shiftLyricsOffset(delta) {
    if (!state.settings) return;
    state.settings.lyricsOffsetSec = Math.round((state.settings.lyricsOffsetSec + delta) * 10) / 10;
    el.subsOffsetReadout.textContent = `${state.settings.lyricsOffsetSec >= 0 ? '+' : ''}${state.settings.lyricsOffsetSec.toFixed(1)}${t('unit.secShort')}`;
    saveSettings();
    showToast(t('subs.offsetToast', { val: el.subsOffsetReadout.textContent }));
  }
  document.getElementById('btnOffsetMinus').addEventListener('click', () => shiftLyricsOffset(-0.2));
  document.getElementById('btnOffsetPlus').addEventListener('click', () => shiftLyricsOffset(0.2));

  // Drawer logic
  function openDrawer(tab) {
    if (state.drawerOpen && state.drawerTab === tab) {
      state.drawerOpen = false;
      el.drawerPanel.classList.add('hidden');
      updateExpandState();
      return;
    }
    state.drawerOpen = true;
    state.drawerTab = tab;
    el.drawerPanel.classList.remove('hidden');
    switchDrawerTab(tab);
    updateExpandState();
  }

  function switchDrawerTab(tab) {
    state.drawerTab = tab;
    document.querySelectorAll('.tab-btn').forEach(b => b.classList.toggle('active', b.dataset.dtab === tab));
    ['queue', 'jam', 'eq', 'shazam', 'subs', 'sources'].forEach(id => {
      document.getElementById(`dtab-${id}`).classList.toggle('hidden', id !== tab);
    });
    reportHitRegions();
  }

  document.getElementById('btnDrawerQueue').addEventListener('click', () => openDrawer('queue'));
  document.getElementById('btnDrawerJam').addEventListener('click', () => openDrawer('jam'));
  document.getElementById('btnDrawerEq').addEventListener('click', () => openDrawer('eq'));
  document.getElementById('btnDrawerShazam').addEventListener('click', () => {
    openDrawer('shazam');
    post({ type: 'shazamRecognize' });
  });
  document.getElementById('btnDrawerSubs').addEventListener('click', () => openDrawer('subs'));
  document.getElementById('btnCloseDrawer').addEventListener('click', () => {
    state.drawerOpen = false;
    el.drawerPanel.classList.add('hidden');
    updateExpandState();
  });
  document.querySelectorAll('.tab-btn').forEach(b => b.addEventListener('click', () => switchDrawerTab(b.dataset.dtab)));

  let launchPillTimer = null;
  document.querySelectorAll('.launch-pill').forEach(b => {
    b.addEventListener('click', () => {
      clearTimeout(launchPillTimer);
      launchPillTimer = setTimeout(() => {
        post({ type: 'openEmbeddedPlayer', platform: b.dataset.plat || '', url: b.dataset.url, forceHome: false });
      }, 220);
    });
    b.addEventListener('dblclick', (e) => {
      e.preventDefault();
      clearTimeout(launchPillTimer);
      post({ type: 'openEmbeddedPlayer', platform: b.dataset.plat || '', url: b.dataset.url, forceHome: true });
    });
  });
  document.getElementById('btnOpenPlaylistUrl').addEventListener('click', () => {
    const url = document.getElementById('playlistUrlInput').value.trim();
    if (url) post({ type: 'openEmbeddedPlayer', url, explicitNavigate: true });
  });

  // Jam + FRP / Cloudflare / SSH controls
  el.btnHostJam.addEventListener('click', () => post({ type: 'jamCmd', action: 'host' }));
  el.btnStartFrpTunnel.addEventListener('click', () => {
    syncFrpInputsToSettings();
    post({ type: 'jamCmd', action: 'startTunnel', provider: 'frp' });
  });
  el.btnStartTunnel.addEventListener('click', () => post({ type: 'jamCmd', action: 'startTunnel', provider: 'cloudflared' }));
  el.btnStartSshTunnel.addEventListener('click', () => post({ type: 'jamCmd', action: 'startTunnel', provider: 'ssh' }));
  el.btnStopTunnel.addEventListener('click', () => post({ type: 'jamCmd', action: 'stopTunnel' }));
  el.btnStopJam.addEventListener('click', () => post({ type: 'jamCmd', action: 'stop' }));

  el.btnCopyJamUrl.addEventListener('click', () => {
    const link = state.jam.publicWebUrl || state.jam.shareUrl;
    if (link) { post({ type: 'copyText', text: link }); showToast(t('jam.toastCopied')); }
  });
  document.getElementById('btnCopyPubWeb').addEventListener('click', () => {
    if (state.jam.publicWebUrl) { post({ type: 'copyText', text: state.jam.publicWebUrl }); showToast(t('jam.toastWebCopied')); }
  });
  document.getElementById('btnCopyPubWs').addEventListener('click', () => {
    if (state.jam.publicWsUrl) { post({ type: 'copyText', text: state.jam.publicWsUrl }); showToast(t('jam.toastWsCopied')); }
  });
  document.getElementById('btnJoinJam').addEventListener('click', () => {
    const url = document.getElementById('jamRemoteUrlInput').value.trim();
    if (url) post({ type: 'jamCmd', action: 'join', url });
  });
  document.getElementById('btnAddJamTrack').addEventListener('click', () => {
    const url = document.getElementById('jamTrackUrlInput').value.trim();
    const title = document.getElementById('jamTrackTitleInput').value.trim();
    if (!url && !title) return;
    post({ type: 'jamCmd', action: 'addTrack', url, title, artist: '' });
    document.getElementById('jamTrackUrlInput').value = '';
    document.getElementById('jamTrackTitleInput').value = '';
  });

  function syncFrpInputsToSettings() {
    if (!state.settings) return;
    state.settings.frpExePath = document.getElementById('cfgFrpExePath').value.trim();
    state.settings.frpConfigPath = document.getElementById('cfgFrpConfigPath').value.trim();
    state.settings.frpPublicHost = document.getElementById('cfgFrpPublicHost').value.trim();
    const rp = parseInt(document.getElementById('cfgFrpRemotePort').value, 10);
    if (!isNaN(rp) && rp >= 1 && rp <= 65535) state.settings.frpRemotePort = rp;
    saveSettings();
  }
  ['cfgFrpExePath', 'cfgFrpConfigPath', 'cfgFrpPublicHost', 'cfgFrpRemotePort'].forEach(id => {
    document.getElementById(id).addEventListener('change', syncFrpInputsToSettings);
  });

  // Equalizer controls (custom glowing vertical faders)
  function updateFaderVisual(faderEl, valEl, db) {
    const clamped = Math.max(-12, Math.min(12, Math.round((db || 0) * 2) / 2));
    const topPct = ((12 - clamped) / 24) * 100;
    const posH = clamped > 0 ? (clamped / 12) * 50 : 0;
    const negH = clamped < 0 ? (-clamped / 12) * 50 : 0;
    const fillPos = faderEl.querySelector('.eq-fill-pos');
    const fillNeg = faderEl.querySelector('.eq-fill-neg');
    const thumb = faderEl.querySelector('.eq-thumb');
    if (fillPos) fillPos.style.height = `${posH}%`;
    if (fillNeg) fillNeg.style.height = `${negH}%`;
    if (thumb) thumb.style.top = `${topPct}%`;
    faderEl.setAttribute('aria-valuenow', String(clamped));
    if (valEl) {
      valEl.textContent = clamped === 0 ? '0 dB' : `${clamped > 0 ? '+' : ''}${clamped.toFixed(1)}`;
      valEl.classList.toggle('pos', clamped > 0);
      valEl.classList.toggle('neg', clamped < 0);
    }
  }

  function renderEq() {
    const s = state.settings;
    if (!s) return;
    document.getElementById('eqEnabled').checked = !!s.eqEnabled;
    document.getElementById('eqPresetSelect').value = s.eqPreset || 'flat';
    const pre = s.eqPreampDb ?? 0;
    updateFaderVisual(document.getElementById('eqPreampFader'), document.getElementById('eqValP'), pre);
    const gains = s.eqGains || [0, 0, 0, 0, 0];
    document.querySelectorAll('.eq-band-fader').forEach(fader => {
      const idx = parseInt(fader.dataset.band, 10);
      updateFaderVisual(fader, document.getElementById(`eqVal${idx}`), gains[idx] ?? 0);
    });
  }

  function pushEqLive() {
    if (!state.settings) return;
    post({
      type: 'eqChanged',
      eq: {
        enabled: state.settings.eqEnabled,
        preset: state.settings.eqPreset,
        preampDb: state.settings.eqPreampDb,
        gains: state.settings.eqGains
      }
    });
  }

  function setFaderValue(fader, nextDb) {
    if (!state.settings) return;
    const clamped = Math.max(-12, Math.min(12, Math.round(nextDb * 2) / 2));
    if (fader.dataset.preamp) {
      if (state.settings.eqPreampDb === clamped) return;
      state.settings.eqPreampDb = clamped;
      updateFaderVisual(fader, document.getElementById('eqValP'), clamped);
    } else {
      const idx = parseInt(fader.dataset.band, 10);
      if (state.settings.eqGains[idx] === clamped) return;
      state.settings.eqGains[idx] = clamped;
      state.settings.eqPreset = 'custom';
      document.getElementById('eqPresetSelect').value = 'custom';
      updateFaderVisual(fader, document.getElementById(`eqVal${idx}`), clamped);
    }
    pushEqLive();
  }

  function bindVerticalFader(fader) {
    const rail = fader.querySelector('.eq-rail');
    const calcFromClientY = (clientY) => {
      const rect = rail.getBoundingClientRect();
      const norm = Math.max(0, Math.min(1, (rect.bottom - clientY) / Math.max(1, rect.height)));
      return -12 + norm * 24;
    };

    fader.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      fader.classList.add('dragging');
      fader.setPointerCapture(e.pointerId);
      setFaderValue(fader, calcFromClientY(e.clientY));
    });
    fader.addEventListener('pointermove', (e) => {
      if (!fader.classList.contains('dragging')) return;
      setFaderValue(fader, calcFromClientY(e.clientY));
    });
    const endDrag = () => fader.classList.remove('dragging');
    fader.addEventListener('pointerup', endDrag);
    fader.addEventListener('pointercancel', endDrag);

    fader.addEventListener('wheel', (e) => {
      e.preventDefault();
      e.stopPropagation();
      const cur = fader.dataset.preamp
        ? (state.settings?.eqPreampDb ?? 0)
        : (state.settings?.eqGains?.[parseInt(fader.dataset.band, 10)] ?? 0);
      setFaderValue(fader, cur + (e.deltaY < 0 ? 0.5 : -0.5));
    }, { passive: false });

    fader.addEventListener('dblclick', () => setFaderValue(fader, 0));
    fader.addEventListener('keydown', (e) => {
      const cur = fader.dataset.preamp
        ? (state.settings?.eqPreampDb ?? 0)
        : (state.settings?.eqGains?.[parseInt(fader.dataset.band, 10)] ?? 0);
      if (e.key === 'ArrowUp' || e.key === 'ArrowRight') { e.preventDefault(); setFaderValue(fader, cur + 0.5); }
      else if (e.key === 'ArrowDown' || e.key === 'ArrowLeft') { e.preventDefault(); setFaderValue(fader, cur - 0.5); }
      else if (e.key === '0' || e.key === 'Home') { e.preventDefault(); setFaderValue(fader, 0); }
    });
  }

  document.querySelectorAll('.eq-fader').forEach(bindVerticalFader);

  document.getElementById('eqEnabled').addEventListener('change', (e) => {
    state.settings.eqEnabled = e.target.checked;
    pushEqLive();
  });
  document.getElementById('eqPresetSelect').addEventListener('change', (e) => {
    const p = e.target.value;
    state.settings.eqPreset = p;
    if (EQ_PRESETS[p]) {
      state.settings.eqGains = [...EQ_PRESETS[p]];
      if (!state.settings.eqEnabled && p !== 'flat') state.settings.eqEnabled = true;
    }
    renderEq();
    pushEqLive();
  });
  document.getElementById('btnEqReset').addEventListener('click', () => {
    if (!state.settings) return;
    state.settings.eqPreampDb = 0;
    state.settings.eqGains = [0, 0, 0, 0, 0];
    state.settings.eqPreset = 'flat';
    renderEq();
    pushEqLive();
  });

  // Shazam controls
  document.getElementById('btnShazamStart').addEventListener('click', () => post({ type: 'shazamRecognize' }));
  document.getElementById('btnShazamOpenYtm').addEventListener('click', () => {
    if (!state.shazamLast) return;
    const q = encodeURIComponent(`${state.shazamLast.artist} ${state.shazamLast.title}`.trim());
    post({ type: 'openEmbeddedPlayer', url: `https://music.youtube.com/search?q=${q}`, explicitNavigate: true });
  });
  document.getElementById('btnShazamLoadLyrics').addEventListener('click', () => {
    if (!state.shazamLast) return;
    openDrawer('subs');
    const q = `${state.shazamLast.artist} ${state.shazamLast.title}`.trim();
    document.getElementById('subsSearchInput').value = q;
    post({ type: 'lyricsAction', action: 'search', query: q });
  });
  document.getElementById('btnShazamCopy').addEventListener('click', () => {
    if (!state.shazamLast) return;
    post({ type: 'copyText', text: `${state.shazamLast.artist} - ${state.shazamLast.title}` });
    showToast(t('shazam.copied'));
  });

  // Subtitles+ controls
  document.getElementById('drawerLyricsToggle').addEventListener('change', (e) => {
    if (!state.settings) return;
    state.settings.lyricsEnabled = e.target.checked;
    const cfgLyr = document.getElementById('cfgLyricsEnabled');
    if (cfgLyr) cfgLyr.checked = !!e.target.checked;
    saveSettings();
    renderLyrics();
  });
  document.getElementById('btnSyncFirstLine').addEventListener('click', () => {
    const lines = state.lyrics?.lines || [];
    if (!state.media.hasTrack || lines.length === 0) {
      showToast(t('subs.needTrackFirst'));
      return;
    }
    const curSec = currentPlaybackSec();
    const firstSec = (lines[0].startMs || 0) / 1000.0;
    const neededOffset = Math.round((firstSec - curSec) * 10) / 10;
    state.settings.lyricsOffsetSec = Math.max(-60, Math.min(60, neededOffset));
    el.subsOffsetReadout.textContent = `${state.settings.lyricsOffsetSec >= 0 ? '+' : ''}${state.settings.lyricsOffsetSec.toFixed(1)}${t('unit.secShort')}`;
    saveSettings();
    showToast(t('subs.snappedToast', { val: el.subsOffsetReadout.textContent }));
  });
  document.querySelectorAll('.sync-toolbar .nudge-btn[data-nudge]').forEach(b => {
    b.addEventListener('click', () => shiftLyricsOffset(parseFloat(b.dataset.nudge)));
  });
  document.getElementById('btnSubsOffsetReset').addEventListener('click', () => {
    if (!state.settings) return;
    state.settings.lyricsOffsetSec = 0;
    el.subsOffsetReadout.textContent = `0.0${t('unit.secShort')}`;
    saveSettings();
    showToast(t('subs.resetToast'));
  });
  document.getElementById('btnLoadSubsUrl').addEventListener('click', () => {
    const url = document.getElementById('subsUrlInput').value.trim();
    if (url) post({ type: 'lyricsAction', action: 'loadUrl', url });
  });
  document.getElementById('btnSearchSubs').addEventListener('click', () => {
    const q = document.getElementById('subsSearchInput').value.trim() || `${state.media.artist || ''} ${state.media.title || ''}`.trim();
    if (q) {
      const listEl = document.getElementById('subsSearchList');
      if (listEl) listEl.innerHTML = `<div class="list-item" style="opacity:.7"><div class="li-main"><div class="li-title">${escapeHtml(t('subs.searching'))}</div></div></div>`;
      post({ type: 'lyricsAction', action: 'search', query: q });
    }
  });
  document.getElementById('btnLoadSubsFile').addEventListener('click', () => post({ type: 'lyricsAction', action: 'loadFile' }));
  document.getElementById('btnApplyRawSubs').addEventListener('click', () => {
    const text = document.getElementById('subsRawText').value;
    if (text.trim()) post({ type: 'lyricsAction', action: 'loadText', text });
  });

  document.getElementById('btnCopyExtPath').addEventListener('click', () => {
    const p = state.workspaceExtensionPath || state.extensionPath;
    post({ type: 'copyText', text: p });
    showToast(t('ext.copiedPath'));
  });

  // Settings Modal
  function syncSettingsBackdrop() {
    if (!el.settingsBackdrop) return;
    const useBackdrop = !!(state.settingsOpen && state.settings?.closeSettingsOnOutsideClick !== false);
    el.settingsBackdrop.classList.toggle('hidden', !useBackdrop);
  }

  function openSettings(open = true) {
    state.settingsOpen = open;
    state.capturingHotkey = null;
    el.settingsModal.classList.toggle('hidden', !open);
    syncSettingsBackdrop();
    if (open) populateSettingsForm();
    reportHitRegions();
  }
  el.settingsBackdrop?.addEventListener('pointerdown', (e) => {
    if (e.target === el.settingsBackdrop && state.settings?.closeSettingsOnOutsideClick !== false) openSettings(false);
  });
  document.getElementById('btnOpenSettings').addEventListener('click', () => openSettings(true));
  document.getElementById('btnCloseSettings').addEventListener('click', () => openSettings(false));
  document.getElementById('btnResetSettings').addEventListener('click', () => {
    post({ type: 'resetSettings' });
    showToast(t('set.resetToast'));
  });
  document.getElementById('btnSettingsOpenEmbedded').addEventListener('click', () => {
    openSettings(false);
    post({ type: 'openEmbeddedPlayer' });
  });

  document.getElementById('btnHideToTray').addEventListener('click', () => {
    openSettings(false);
    post({ type: 'hideOverlay' });
  });
  document.getElementById('btnQuitApp').addEventListener('click', () => post({ type: 'quit' }));

  document.querySelectorAll('.snav-btn').forEach(btn => {
    btn.addEventListener('click', () => {
      document.querySelectorAll('.snav-btn').forEach(b => b.classList.toggle('active', b === btn));
      document.querySelectorAll('.stab-pane').forEach(p => p.classList.add('hidden'));
      document.getElementById(`stab-${btn.dataset.stab}`).classList.remove('hidden');
    });
  });

  function renderHotkeysList() {
    const box = document.getElementById('hotkeyList');
    const hk = state.settings?.hotkeys || {};
    const conflicts = state.hotkeyConflicts || [];
    box.innerHTML = '';
    HOTKEY_KEYS.forEach((key) => {
      const label = t(`hk.${key}`);
      const row = document.createElement('div');
      row.className = 'hk-row';
      const val = hk[key] || t('hk.unset');
      const isListening = state.capturingHotkey === key;
      const isConflict = !isListening && conflicts.includes(key);
      row.innerHTML = `
        <span>${escapeHtml(label)}</span>
        <div class="hk-actions">
          ${isConflict ? `<span class="hk-conflict-tag" title="${escapeHtml(t('hk.conflictTitle'))}">${escapeHtml(t('hk.conflictBadge'))}</span>` : ''}
          <button class="hk-bind-btn${isListening ? ' listening' : ''}${isConflict ? ' conflict' : ''}">${isListening ? escapeHtml(t('hk.listening')) : escapeHtml(val)}</button>
          <button class="nudge-btn" title="${escapeHtml(t('hk.clearTip'))}">✕</button>
        </div>
      `;
      const [bindBtn, clearBtn] = row.querySelectorAll('button');
      bindBtn.addEventListener('click', () => {
        state.capturingHotkey = key;
        renderHotkeysList();
      });
      clearBtn.addEventListener('click', () => {
        state.settings.hotkeys[key] = '';
        state.capturingHotkey = null;
        renderHotkeysList();
        saveSettings();
      });
      box.appendChild(row);
    });
  }

  function mapCodeToHotkeyKey(e) {
    const c = e.code || '';
    if (/^Key([A-Z])$/.test(c)) return c.slice(3);
    if (/^Digit(\d)$/.test(c)) return c.slice(5);
    if (/^Numpad(\d)$/.test(c)) return `NumPad${c.slice(6)}`;
    if (/^F(\d{1,2})$/.test(c)) return c;
    const codeMap = {
      Space: 'Space', Enter: 'Enter', NumpadEnter: 'Enter', Tab: 'Tab',
      Backspace: 'Backspace', Escape: 'Escape', Insert: 'Insert', Delete: 'Delete',
      Home: 'Home', End: 'End', PageUp: 'PageUp', PageDown: 'PageDown',
      ArrowLeft: 'Left', ArrowRight: 'Right', ArrowUp: 'Up', ArrowDown: 'Down',
      Minus: 'Minus', Equal: 'Plus', BracketLeft: 'BracketLeft', BracketRight: 'BracketRight',
      Backquote: 'Backquote', Semicolon: 'Semicolon', Quote: 'Quote',
      Comma: 'Comma', Period: 'Period', Slash: 'Slash', Backslash: 'Backslash',
      MediaPlayPause: 'MediaPlayPause', MediaTrackNext: 'MediaNextTrack', MediaTrackPrevious: 'MediaPreviousTrack'
    };
    if (codeMap[c]) return codeMap[c];
    let keyName = e.key || '';
    if (keyName === ' ') return 'Space';
    if (keyName.startsWith('Arrow')) return keyName.slice(5);
    if (keyName.length === 1 && /^[a-zA-Z0-9]$/.test(keyName)) return keyName.toUpperCase();
    return keyName;
  }

  window.addEventListener('keydown', (e) => {
    if (!state.capturingHotkey) {
      if ((e.code === 'Escape' || e.key === 'Escape') && state.settingsOpen) {
        const tag = (e.target?.tagName || '').toUpperCase();
        if (tag !== 'SELECT') openSettings(false);
      }
      return;
    }
    e.preventDefault();
    e.stopPropagation();

    const modCodes = new Set(['ControlLeft', 'ControlRight', 'ShiftLeft', 'ShiftRight', 'AltLeft', 'AltRight', 'MetaLeft', 'MetaRight']);
    if (['Control', 'Shift', 'Alt', 'Meta'].includes(e.key) || modCodes.has(e.code)) return;
    if (e.code === 'Escape' || e.key === 'Escape') {
      state.capturingHotkey = null;
      renderHotkeysList();
      return;
    }

    const parts = [];
    if (e.ctrlKey) parts.push('Ctrl');
    if (e.altKey) parts.push('Alt');
    if (e.shiftKey) parts.push('Shift');

    parts.push(mapCodeToHotkeyKey(e));
    state.settings.hotkeys[state.capturingHotkey] = parts.join('+');
    state.capturingHotkey = null;
    renderHotkeysList();
    saveSettings();
    showToast(t('hk.savedToast', { combo: parts.join('+') }));
  }, true);

  function saveSettings() {
    if (!state.settings) return;
    applyVisualSettings();
    post({ type: 'saveSettings', settings: state.settings });
  }

  function bindSettingsEvents() {
    const bindCheck = (id, key) => {
      document.getElementById(id).addEventListener('change', (e) => {
        state.settings[key] = e.target.checked;
        saveSettings();
      });
    };
    const bindSelect = (id, key, asInt = false) => {
      document.getElementById(id).addEventListener('change', (e) => {
        state.settings[key] = asInt ? parseInt(e.target.value, 10) : e.target.value;
        saveSettings();
      });
    };
    const bindRange = (id, key, labelId, fmt) => {
      const inp = document.getElementById(id);
      inp.addEventListener('input', () => {
        const val = parseFloat(inp.value);
        state.settings[key] = val;
        document.getElementById(labelId).textContent = fmt(val);
        applyVisualSettings();
      });
      inp.addEventListener('change', () => saveSettings());
    };

    document.getElementById('cfgLanguage').addEventListener('change', (e) => {
      if (!state.settings) return;
      state.settings.language = e.target.value === 'en' ? 'en' : 'ru';
      window.applyI18n?.(state.settings.language);
      state.prevRenderSig = '';
      state.prevQueueSig = '';
      state.prevSourcesSig = '';
      state.lastLyricKey = '';
      populateSettingsForm();
      renderMedia();
      renderJam();
      renderLyrics();
      renderEq();
      renderVolume();
      const shStat = document.getElementById('shazamStatus');
      if (shStat) shStat.textContent = state.shazamLast ? t('shazam.ok') : t('shazam.idle');
      state.i18nLang = state.settings.language;
      saveSettings();
    });

    bindCheck('cfgAdaptiveColors', 'adaptiveColors');
    document.getElementById('cfgAccentColor').addEventListener('input', (e) => {
      state.settings.accentColor = e.target.value;
      applyVisualSettings();
    });
    document.getElementById('cfgAccentColor').addEventListener('change', () => saveSettings());

    bindRange('cfgIdleOpacity', 'idleOpacity', 'valIdleOpacity', v => `${Math.round(v * 100)}%`);
    bindRange('cfgHoverOpacity', 'hoverOpacity', 'valHoverOpacity', v => `${Math.round(v * 100)}%`);
    bindRange('cfgScale', 'scale', 'valScale', v => `${Math.round(v * 100)}%`);
    bindRange('cfgCornerRadius', 'cornerRadius', 'valCornerRadius', v => `${Math.round(v)}px`);
    bindSelect('cfgVisualizerStyle', 'visualizerStyle');
    bindRange('cfgVisualizerSensitivity', 'visualizerSensitivity', 'valVizSens', v => `${v.toFixed(2)}×`);
    bindSelect('cfgTargetFps', 'targetFps', true);
    bindCheck('cfgIdleShowTitle', 'idleShowTitle');
    bindCheck('cfgIdleShowProgress', 'idleShowProgress');
    bindSelect('cfgAutoHidePausedSec', 'autoHidePausedSec', true);

    bindSelect('cfgMonitorIndex', 'monitorIndex', true);
    bindRange('cfgHoverOpenDelayMs', 'hoverOpenDelayMs', 'valHoverOpen', v => `${Math.round(v)} ${t('unit.ms')}`);
    bindRange('cfgHoverCloseDelayMs', 'hoverCloseDelayMs', 'valHoverClose', v => `${Math.round(v)} ${t('unit.ms')}`);
    bindCheck('cfgTopMost', 'topMost');
    bindCheck('cfgClickThroughGameMode', 'clickThroughGameMode');
    bindCheck('cfgShowRemainingTime', 'showRemainingTime');
    bindCheck('cfgWheelVolumeControl', 'wheelVolumeControl');
    document.getElementById('cfgCloseSettingsOnOutsideClick').addEventListener('change', (e) => {
      state.settings.closeSettingsOnOutsideClick = e.target.checked;
      syncSettingsBackdrop();
      saveSettings();
      reportHitRegions();
    });
    bindCheck('cfgHubMinimizeOnOutsideClick', 'hubMinimizeOnOutsideClick');
    bindSelect('cfgHubMiniDockPosition', 'hubMiniDockPosition');
    bindCheck('cfgHubHideOnOutsideClick', 'hubHideOnOutsideClick');
    bindCheck('cfgHubTopMost', 'hubTopMost');

    bindCheck('cfgLyricsEnabled', 'lyricsEnabled');
    bindSelect('cfgLyricsPosition', 'lyricsPosition');
    bindSelect('cfgLyricsAnimation', 'lyricsAnimation');
    bindSelect('cfgLyricsLines', 'lyricsLines', true);
    bindRange('cfgLyricsFontSize', 'lyricsFontSize', 'valLyricsFont', v => `${Math.round(v)}px`);
    bindRange('cfgLyricsMaxWidth', 'lyricsMaxWidth', 'valLyricsWidth', v => `${Math.round(v)}px`);
    bindRange('cfgLyricsOffsetSec', 'lyricsOffsetSec', 'valLyricsOffset', v => `${v >= 0 ? '+' : ''}${v.toFixed(1)}${t('unit.secShort')}`);
    bindSelect('cfgLyricsNoTextBehavior', 'lyricsNoTextBehavior');
    bindCheck('cfgLyricsClickThrough', 'lyricsClickThrough');

    bindSelect('cfgPreferredSource', 'preferredSource');
    bindSelect('cfgVolumeScope', 'volumeScope');
    bindCheck('cfgMusicOnlyFilter', 'musicOnlyFilter');
    bindCheck('cfgHubAdBlock', 'hubAdBlock');
    let igTimer = null;
    const commitIgnored = () => {
      state.settings.ignoredSources = document.getElementById('cfgIgnoredSources').value
        .split(',').map(x => x.trim()).filter(Boolean);
      saveSettings();
    };
    document.getElementById('cfgIgnoredSources').addEventListener('input', () => {
      clearTimeout(igTimer);
      igTimer = setTimeout(commitIgnored, 400);
    });
    document.getElementById('cfgIgnoredSources').addEventListener('change', () => {
      clearTimeout(igTimer);
      commitIgnored();
    });
    document.getElementById('cfgJamNickname').addEventListener('change', (e) => {
      state.settings.jamNickname = e.target.value.trim() || 'User';
      saveSettings();
    });
    bindCheck('cfgAutoStart', 'autoStart');

    document.querySelectorAll('#presetGrid .seg-btn').forEach(b => {
      b.addEventListener('click', () => {
        state.settings.preset = b.dataset.val;
        document.querySelectorAll('#presetGrid .seg-btn').forEach(x => x.classList.toggle('active', x === b));
        saveSettings();
      });
    });

    document.querySelectorAll('#snapGrid .seg-btn').forEach(b => {
      b.addEventListener('click', () => {
        state.settings.snapPosition = b.dataset.val;
        document.querySelectorAll('#snapGrid .seg-btn').forEach(x => x.classList.toggle('active', x === b));
        saveSettings();
      });
    });
  }
  bindSettingsEvents();

  function populateSettingsForm() {
    const s = state.settings;
    if (!s) return;
    document.getElementById('cfgLanguage').value = s.language || (window.getPulseLang ? window.getPulseLang() : 'ru');
    document.getElementById('cfgAdaptiveColors').checked = s.adaptiveColors;
    document.getElementById('cfgAccentColor').value = s.accentColor || '#7c5cff';
    document.getElementById('cfgIdleOpacity').value = s.idleOpacity;
    document.getElementById('valIdleOpacity').textContent = `${Math.round(s.idleOpacity * 100)}%`;
    document.getElementById('cfgHoverOpacity').value = s.hoverOpacity;
    document.getElementById('valHoverOpacity').textContent = `${Math.round(s.hoverOpacity * 100)}%`;
    document.getElementById('cfgScale').value = s.scale;
    document.getElementById('valScale').textContent = `${Math.round(s.scale * 100)}%`;
    document.getElementById('cfgCornerRadius').value = s.cornerRadius;
    document.getElementById('valCornerRadius').textContent = `${s.cornerRadius}px`;
    document.getElementById('cfgVisualizerStyle').value = s.visualizerStyle;
    document.getElementById('cfgVisualizerSensitivity').value = s.visualizerSensitivity;
    document.getElementById('valVizSens').textContent = `${s.visualizerSensitivity.toFixed(2)}×`;
    document.getElementById('cfgTargetFps').value = String(s.targetFps);
    document.getElementById('cfgIdleShowTitle').checked = s.idleShowTitle;
    document.getElementById('cfgIdleShowProgress').checked = s.idleShowProgress;
    document.getElementById('cfgAutoHidePausedSec').value = String(s.autoHidePausedSec);

    document.getElementById('cfgMonitorIndex').value = String(s.monitorIndex);
    document.getElementById('cfgHoverOpenDelayMs').value = s.hoverOpenDelayMs;
    document.getElementById('valHoverOpen').textContent = `${s.hoverOpenDelayMs} ${t('unit.ms')}`;
    document.getElementById('cfgHoverCloseDelayMs').value = s.hoverCloseDelayMs;
    document.getElementById('valHoverClose').textContent = `${s.hoverCloseDelayMs} ${t('unit.ms')}`;
    document.getElementById('cfgTopMost').checked = s.topMost;
    document.getElementById('cfgClickThroughGameMode').checked = s.clickThroughGameMode;
    document.getElementById('cfgShowRemainingTime').checked = s.showRemainingTime;
    document.getElementById('cfgWheelVolumeControl').checked = s.wheelVolumeControl;
    document.getElementById('cfgCloseSettingsOnOutsideClick').checked = s.closeSettingsOnOutsideClick !== false;
    document.getElementById('cfgHubMinimizeOnOutsideClick').checked = s.hubMinimizeOnOutsideClick !== false;
    document.getElementById('cfgHubMiniDockPosition').value = s.hubMiniDockPosition || 'below';
    document.getElementById('cfgHubHideOnOutsideClick').checked = !!s.hubHideOnOutsideClick;
    document.getElementById('cfgHubTopMost').checked = s.hubTopMost !== false;

    document.getElementById('cfgLyricsEnabled').checked = s.lyricsEnabled;
    document.getElementById('cfgLyricsPosition').value = s.lyricsPosition;
    document.getElementById('cfgLyricsAnimation').value = s.lyricsAnimation;
    document.getElementById('cfgLyricsLines').value = String(s.lyricsLines);
    document.getElementById('cfgLyricsFontSize').value = s.lyricsFontSize;
    document.getElementById('valLyricsFont').textContent = `${s.lyricsFontSize}px`;
    document.getElementById('cfgLyricsMaxWidth').value = s.lyricsMaxWidth;
    document.getElementById('valLyricsWidth').textContent = `${s.lyricsMaxWidth}px`;
    document.getElementById('cfgLyricsOffsetSec').value = s.lyricsOffsetSec;
    document.getElementById('valLyricsOffset').textContent = `${s.lyricsOffsetSec >= 0 ? '+' : ''}${s.lyricsOffsetSec.toFixed(1)}${t('unit.secShort')}`;
    document.getElementById('cfgLyricsNoTextBehavior').value = s.lyricsNoTextBehavior;
    document.getElementById('cfgLyricsClickThrough').checked = s.lyricsClickThrough;

    const prefSel = document.getElementById('cfgPreferredSource');
    prefSel.querySelectorAll('option[data-dynamic="1"]').forEach(o => o.remove());
    const prefVal = s.preferredSource || 'auto';
    if (!Array.from(prefSel.options).some(o => o.value === prefVal)) {
      const opt = document.createElement('option');
      opt.value = prefVal;
      opt.dataset.dynamic = '1';
      opt.textContent = t('set.pref.manual', { name: prefVal.replace(/^(smtc:|bridge:)/i, '') });
      prefSel.appendChild(opt);
    }
    prefSel.value = prefVal;
    document.getElementById('cfgVolumeScope').value = s.volumeScope || 'player';
    document.getElementById('cfgMusicOnlyFilter').checked = s.musicOnlyFilter;
    document.getElementById('cfgHubAdBlock').checked = s.hubAdBlock !== false;
    document.getElementById('cfgIgnoredSources').value = (s.ignoredSources || []).join(', ');
    document.getElementById('cfgJamNickname').value = s.jamNickname || '';
    document.getElementById('cfgAutoStart').checked = s.autoStart;

    document.querySelectorAll('#presetGrid .seg-btn').forEach(b => b.classList.toggle('active', b.dataset.val === s.preset));
    document.querySelectorAll('#snapGrid .seg-btn').forEach(b => b.classList.toggle('active', b.dataset.val === s.snapPosition));
    renderHotkeysList();
  }

  function applyVisualSettings() {
    const s = state.settings;
    if (!s) return;

    const dlTog = document.getElementById('drawerLyricsToggle');
    if (dlTog) dlTog.checked = !!s.lyricsEnabled;

    el.root.setAttribute('data-preset', s.preset || 'island');
    el.root.setAttribute('data-snap', s.snapPosition || 'top-center');
    el.root.style.setProperty('--radius', `${s.cornerRadius}px`);
    el.root.style.setProperty('--scale', String(s.scale));
    el.subsOffsetReadout.textContent = `${s.lyricsOffsetSec >= 0 ? '+' : ''}${(s.lyricsOffsetSec || 0).toFixed(1)}${t('unit.secShort')}`;

    if (!state.dragWindow) {
      if (s.snapPosition === 'custom' && s.customX >= 0 && s.customY >= 0) {
        const clampedY = Math.max(8, Math.min(Math.max(8, window.innerHeight - 72), s.customY));
        el.anchor.style.left = `${s.customX}px`;
        el.anchor.style.top = `${clampedY}px`;
        el.anchor.style.right = 'auto';
        el.anchor.style.bottom = 'auto';
        el.anchor.style.transform = `translateX(-50%) scale(${s.scale})`;
      } else {
        el.anchor.style.left = '';
        el.anchor.style.top = '';
        el.anchor.style.right = '';
        el.anchor.style.bottom = '';
        el.anchor.style.transform = '';
      }
    }

    if (!s.adaptiveColors || !state.media.hasTrack) {
      el.root.style.setProperty('--c1', s.accentColor || '#7c5cff');
      el.root.style.setProperty('--c2', '#00d4ff');
      el.root.style.setProperty('--c3', s.accentColor || '#a855f7');
    } else {
      el.root.style.setProperty('--c1', state.media.primaryColor || s.accentColor);
      el.root.style.setProperty('--c2', state.media.secondaryColor || '#00d4ff');
      el.root.style.setProperty('--c3', state.media.glowColor || '#a855f7');
    }

    document.getElementById('compactMeta').classList.toggle('hidden', !s.idleShowTitle);
    el.idleProgressTrack.classList.toggle('hidden', !s.idleShowProgress);
    el.compactVizWrap.classList.toggle('hidden', s.visualizerStyle === 'off');
    el.expWaveCanvas.classList.toggle('hidden', s.visualizerStyle === 'off');

    const targetSlot = s.lyricsPosition === 'bottom-screen' ? el.lyricsBottomSlot : el.lyricsAttachedSlot;
    if (el.lyricsBox.parentElement !== targetSlot) targetSlot.appendChild(el.lyricsBox);
    el.lyricsBox.setAttribute('data-anim', s.lyricsAnimation || 'slide-blur');
    el.lyricsBox.style.maxWidth = `${s.lyricsMaxWidth}px`;
    el.lyricsLines.style.fontSize = `${s.lyricsFontSize}px`;

    updateExpandState();
    renderLyrics();
  }

  function renderMedia() {
    const m = state.media;
    const durKey = Math.round((m.durationSec || 0) * 10);
    const artStr = m.artworkDataUrl || '';
    const artKey = artStr ? `${artStr.length}:${artStr.slice(-24)}` : '';
    const renderSig = `${m.hasTrack}|${m.trackKey}|${m.title}|${m.artist}|${m.album}|${m.platformLabel}|${m.playlistTitle}|${m.isPlaying}|${durKey}|${artKey}|${m.primaryColor}|${state.extensionConnected}|${state.extensionBrowser}`;
    if (renderSig === state.prevRenderSig) {
      renderQueue();
      renderSources();
      return;
    }
    state.prevRenderSig = renderSig;
    state.prevTimeSecShown = -1;

    el.card.classList.toggle('is-empty', !m.hasTrack);
    el.card.classList.toggle('is-playing', !!m.isPlaying);

    if (!m.hasTrack) {
      el.compactTitle.textContent = t('card.waitingTitle');
      el.compactSub.textContent = t('card.waitingSub');
      el.expTitle.textContent = t('card.nothingPlaying');
      el.expTitle.classList.remove('scrolling');
      el.marqueeWrap.classList.remove('is-masked');
      el.expArtist.textContent = t('card.nothingPlayingSub');
      el.expAlbum.textContent = '';
      el.platformLabel.textContent = t('card.offline');
      el.playlistBadge.classList.add('hidden');
      el.compactArt.classList.remove('loaded');
      el.expArt.classList.remove('loaded');
      el.compactArtPh.classList.remove('hidden');
      el.expArtPh.classList.remove('hidden');
      el.iconPlay.classList.remove('hidden');
      el.iconPause.classList.add('hidden');
    } else {
      el.compactTitle.textContent = m.title;
      el.compactSub.textContent = m.artist || m.platformLabel;
      el.expTitle.textContent = m.title;
      el.expArtist.textContent = m.artist || t('card.unknownArtist');
      el.expAlbum.textContent = m.album || '';
      el.platformLabel.textContent = m.platformLabel || t('card.player');

      if (m.playlistTitle) {
        el.playlistBadge.textContent = m.playlistTitle;
        el.playlistBadge.classList.remove('hidden');
      } else {
        el.playlistBadge.classList.add('hidden');
      }

      if (m.artworkDataUrl) {
        if (el.compactArt.getAttribute('src') !== m.artworkDataUrl) {
          el.compactArt.src = m.artworkDataUrl;
          el.expArt.src = m.artworkDataUrl;
        }
        el.compactArt.classList.add('loaded');
        el.expArt.classList.add('loaded');
        el.compactArtPh.classList.add('hidden');
        el.expArtPh.classList.add('hidden');
      } else {
        el.compactArt.removeAttribute('src');
        el.expArt.removeAttribute('src');
        el.compactArt.classList.remove('loaded');
        el.expArt.classList.remove('loaded');
        el.compactArtPh.classList.remove('hidden');
        el.expArtPh.classList.remove('hidden');
      }

      el.iconPlay.classList.toggle('hidden', !!m.isPlaying);
      el.iconPause.classList.toggle('hidden', !m.isPlaying);

      requestAnimationFrame(() => {
        const diff = el.expTitle.scrollWidth - el.marqueeWrap.clientWidth;
        if (diff > 6) {
          el.expTitle.style.setProperty('--marquee-dist', `-${diff + 16}px`);
          el.expTitle.classList.add('scrolling');
          el.marqueeWrap.classList.add('is-masked');
        } else {
          el.expTitle.classList.remove('scrolling');
          el.marqueeWrap.classList.remove('is-masked');
        }
      });
    }

    el.extStatusText.textContent = state.extensionConnected
      ? t('ext.connected', { browser: state.extensionBrowser ? ` (${state.extensionBrowser})` : '' })
      : t('ext.disconnected');

    renderQueue();
    renderSources();
    applyVisualSettings();
  }

  function renderQueue() {
    const q = state.media.queue || [];
    const sig = q.map(i => `${i.index}:${i.isCurrent}:${i.title}`).join('|');
    if (sig === state.prevQueueSig) return;
    state.prevQueueSig = sig;

    el.queueCaption.textContent = q.length > 0
      ? t('queue.captionActive', { count: q.length })
      : t('queue.captionEmpty');

    el.queueList.innerHTML = '';
    q.forEach((item) => {
      const row = document.createElement('div');
      row.className = `list-item${item.isCurrent ? ' active' : ''}`;
      row.innerHTML = `
        <div class="li-main">
          <div class="li-title">${escapeHtml(item.title)}</div>
          <div class="li-sub">${escapeHtml(item.artist)}</div>
        </div>
        <span style="opacity:.65;font-size:11px">${escapeHtml(item.durationText || '')}</span>
      `;
      row.addEventListener('click', () => post({ type: 'mediaCmd', action: 'playQueueIndex', value: item.index }));
      el.queueList.appendChild(row);
    });
  }

  function renderSources() {
    const sources = state.media.sources || [];
    const pref = state.settings?.preferredSource || 'auto';
    const sig = pref + '::' + sources.map(s => `${s.id}:${s.isActive}:${s.isPlaying}:${s.title}`).join('|');
    if (sig === state.prevSourcesSig) return;
    state.prevSourcesSig = sig;

    el.sourcesList.innerHTML = '';
    const autoRow = document.createElement('div');
    autoRow.className = `list-item${pref === 'auto' ? ' active' : ''}`;
    autoRow.innerHTML = `<div class="li-main"><div class="li-title">${escapeHtml(t('sources.autoTitle'))}</div><div class="li-sub">${escapeHtml(t('sources.autoSub'))}</div></div>`;
    autoRow.addEventListener('click', () => post({ type: 'mediaCmd', action: 'selectSource', value: 'auto' }));
    el.sourcesList.appendChild(autoRow);

    sources.forEach((src) => {
      const row = document.createElement('div');
      row.className = `list-item${src.isActive ? ' active' : ''}`;
      row.innerHTML = `
        <div class="li-main">
          <div class="li-title">${escapeHtml(src.label)} ${src.isPlaying ? '▶' : '⏸'}</div>
          <div class="li-sub">${escapeHtml(src.title)} — ${escapeHtml(src.artist)}</div>
        </div>
      `;
      row.addEventListener('click', () => post({ type: 'mediaCmd', action: 'selectSource', value: src.id }));
      el.sourcesList.appendChild(row);
    });
  }

  function renderJam() {
    const j = state.jam;
    el.jamLiveDot.classList.toggle('hidden', !j.active);
    if (!j.active) {
      el.jamStatusTitle.textContent = t('jam.inactive');
      el.jamParticipantsBadge.textContent = t('jam.people', { count: 0 });
      el.btnHostJam.classList.remove('hidden');
      el.btnStartFrpTunnel.classList.add('hidden');
      el.btnStartTunnel.classList.add('hidden');
      el.btnStartSshTunnel.classList.add('hidden');
      el.btnCopyJamUrl.classList.add('hidden');
      el.btnStopTunnel.classList.add('hidden');
      el.btnStopJam.classList.add('hidden');
      el.tunnelBox.classList.add('hidden');
    } else {
      el.jamStatusTitle.textContent = j.role === 'host'
        ? t('jam.hostTitle', { code: j.roomCode })
        : t('jam.guestTitle', { status: j.connectionStatus });
      el.jamParticipantsBadge.textContent = t('jam.people', { count: j.participantsCount });
      el.btnHostJam.classList.add('hidden');

      const isHost = j.role === 'host';
      const tunBusy = j.tunnelStatus === 'downloading' || j.tunnelStatus === 'starting' || j.tunnelStatus === 'connected';
      el.btnStartFrpTunnel.classList.toggle('hidden', !isHost || tunBusy);
      el.btnStartTunnel.classList.toggle('hidden', !isHost || tunBusy);
      el.btnStartSshTunnel.classList.toggle('hidden', !isHost || tunBusy);
      el.btnStopTunnel.classList.toggle('hidden', !isHost || !tunBusy);
      el.btnCopyJamUrl.classList.toggle('hidden', !isHost);
      el.btnStopJam.classList.remove('hidden');

      const showTunBox = isHost && j.tunnelStatus && j.tunnelStatus !== 'idle';
      el.tunnelBox.classList.toggle('hidden', !showTunBox);
      if (showTunBox) {
        el.tunnelStatusText.textContent = j.tunnelText || j.tunnelStatus;
        const hasLinks = j.tunnelStatus === 'connected' && j.publicWebUrl;
        el.tunnelLinks.classList.toggle('hidden', !hasLinks);
        if (hasLinks) {
          el.pubWebUrl.value = j.publicWebUrl;
          el.pubWsUrl.value = j.publicWsUrl || '';
        }
      }
    }

    el.jamQueueList.innerHTML = '';
    (j.queue || []).forEach((tItem, idx) => {
      const row = document.createElement('div');
      row.className = `list-item${idx === j.currentIndex ? ' active' : ''}`;
      row.innerHTML = `
        <div class="li-main">
          <div class="li-title">${idx + 1}. ${escapeHtml(tItem.title)}</div>
          <div class="li-sub">${escapeHtml(t('jam.addedBy', { name: tItem.addedBy }))}</div>
        </div>
        <button class="nudge-btn" data-rm="${idx}">✕</button>
      `;
      row.addEventListener('click', (e) => {
        if (e.target.dataset.rm !== undefined) post({ type: 'jamCmd', action: 'removeIndex', index: idx });
        else post({ type: 'jamCmd', action: 'playIndex', index: idx });
      });
      el.jamQueueList.appendChild(row);
    });
    reportHitRegions();
  }

  function renderLyrics() {
    const s = state.settings;
    const l = state.lyrics;
    if (!s || !s.lyricsEnabled || !state.media.hasTrack) {
      el.lyricsBox.classList.add('hidden');
      el.syncNudge.classList.add('hidden');
      return;
    }

    const posMs = (currentPlaybackSec() + (s.lyricsOffsetSec || 0)) * 1000;
    const lines = l.lines || [];

    if (l.instrumental || lines.length === 0) {
      el.syncNudge.classList.add('hidden');
      if (s.lyricsNoTextBehavior === 'instrumental') {
        el.lyricsBox.classList.remove('hidden');
        const instKey = `inst:${window.getPulseLang ? window.getPulseLang() : 'ru'}`;
        if (state.lastLyricKey !== instKey) {
          state.lastLyricKey = instKey;
          el.lyricsLines.innerHTML = `<div class="lyric-line active">${escapeHtml(t('subs.instrumental'))}</div>`;
        }
      } else {
        el.lyricsBox.classList.add('hidden');
      }
      return;
    }

    el.syncNudge.classList.toggle('hidden', !l.synced);
    el.lyricsBox.classList.remove('hidden');

    let activeIdx = -1;
    if (l.synced) {
      for (let i = 0; i < lines.length; i++) {
        if (posMs >= lines[i].startMs) activeIdx = i;
        else break;
      }
    } else if (state.media.durationSec > 0) {
      const ratio = Math.max(0, Math.min(0.999, currentPlaybackSec() / state.media.durationSec));
      activeIdx = Math.floor(ratio * lines.length);
    }

    const activeLine = activeIdx >= 0 ? lines[activeIdx] : null;
    const inIntro = l.synced && activeIdx < 0;
    const inGap = l.synced && activeLine &&
      posMs > activeLine.endMs + 2500 &&
      (activeIdx + 1 >= lines.length || lines[activeIdx + 1].startMs - posMs > 1800);

    const lineCount = s.lyricsLines || 2;
    const displayIndices = [];
    if (inIntro) {
      if (lines.length > 0) displayIndices.push(0);
      if (lineCount >= 2 && lines.length > 1) displayIndices.push(1);
    } else if (lineCount === 1) {
      displayIndices.push(activeIdx);
    } else if (lineCount === 2) {
      displayIndices.push(activeIdx);
      if (activeIdx + 1 < lines.length) displayIndices.push(activeIdx + 1);
    } else {
      if (activeIdx > 0) displayIndices.push(activeIdx - 1);
      displayIndices.push(activeIdx);
      if (activeIdx + 1 < lines.length) displayIndices.push(activeIdx + 1);
    }

    const phaseTag = inIntro ? 'intro' : (inGap ? 'gap' : 'sing');
    const key = `${l.trackKey}:${l.source}:${activeIdx}:${phaseTag}:${lineCount}:${s.lyricsAnimation}`;
    if (state.lastLyricKey !== key) {
      state.lastLyricKey = key;
      el.lyricsLines.innerHTML = displayIndices.map(i => {
        let cls = 'next';
        if (inIntro) cls = 'next';
        else if (inGap) cls = i <= activeIdx ? 'past' : 'next';
        else cls = i < activeIdx ? 'past' : (i === activeIdx ? 'active' : 'next');
        return `<div class="lyric-line ${cls}" data-idx="${i}">${escapeHtml(lines[i].text)}</div>`;
      }).join('');
    }

    if (s.lyricsAnimation === 'karaoke' && activeLine && !inIntro && !inGap) {
      const dur = Math.max(400, (activeLine.endMs - activeLine.startMs));
      const pct = Math.max(0, Math.min(100, ((posMs - activeLine.startMs) / dur) * 100));
      const activeEl = el.lyricsLines.querySelector('.lyric-line.active');
      if (activeEl) activeEl.style.setProperty('--karaoke-pct', `${pct.toFixed(1)}%`);
    }
  }

  function animationFrame() {
    const s = state.settings;
    const m = state.media;

    if (m.hasTrack) {
      const cur = currentPlaybackSec();
      const dur = m.durationSec || 0;
      const ratio = dur > 0 ? Math.max(0, Math.min(1, cur / dur)) : 0;

      // GPU-composited scaleX (zero reflow/flicker!)
      el.idleProgressFill.style.transform = `scaleX(${ratio.toFixed(4)})`;
      if (!state.draggingSeek) {
        el.seekFill.style.transform = `scaleX(${ratio.toFixed(4)})`;
        const barW = el.seekBar.clientWidth || 1;
        el.seekThumb.style.transform = `translate3d(${(ratio * barW - 6).toFixed(1)}px, 0, 0) scale(1)`;
      }

      const secInt = Math.floor(cur);
      if (secInt !== state.prevTimeSecShown) {
        state.prevTimeSecShown = secInt;
        el.timeCurrent.textContent = fmtTime(cur);
        el.timeDuration.textContent = s?.showRemainingTime && dur > 0
          ? `-${fmtTime(Math.max(0, dur - cur))}`
          : fmtTime(dur);
      }

      renderLyrics();
    }

    if (s && s.autoHidePausedSec > 0 && !m.isPlaying && !state.hoveringCard && !state.drawerOpen && !state.settingsOpen && !state.dragWindow) {
      const pausedFor = (performance.now() - state.lastActiveTrackTime) / 1000;
      el.anchor.classList.toggle('auto-hidden', pausedFor > s.autoHidePausedSec);
    } else {
      el.anchor.classList.remove('auto-hidden');
    }

    drawVisualizers();
    requestAnimationFrame(animationFrame);
  }

  function drawVisualizers() {
    const s = state.settings;
    if (!s || s.visualizerStyle === 'off') return;

    const activePlay = !!(state.media.hasTrack && state.media.isPlaying);
    const peak = activePlay ? (state.audio.peak || 0) : 0;
    const beat = activePlay ? (state.audio.beat || 0) : 0;
    const bands = activePlay ? state.audio.bands : null;
    const c1 = getComputedStyle(el.root).getPropertyValue('--c1').trim() || '#7c5cff';
    const c2 = getComputedStyle(el.root).getPropertyValue('--c2').trim() || '#00d4ff';

    if (activePlay && (s.visualizerStyle === 'glow' || beat > 0.22)) {
      const scale = 1 + beat * 0.08;
      document.getElementById('compactArtWrap').style.transform = `scale(${scale.toFixed(3)})`;
      el.beatRing.style.opacity = Math.min(0.9, beat * 1.4).toFixed(2);
    } else {
      document.getElementById('compactArtWrap').style.transform = 'scale(1)';
      el.beatRing.style.opacity = '0';
    }

    const ctx = el.vizCanvas.getContext('2d');
    const w = el.vizCanvas.width;
    const h = el.vizCanvas.height;
    ctx.clearRect(0, 0, w, h);

    if (activePlay) wavePhase += 0.14 + peak * 0.18;
    const grad = ctx.createLinearGradient(0, 0, w, 0);
    grad.addColorStop(0, c1);
    grad.addColorStop(1, c2);

    if (s.visualizerStyle === 'wave' || s.visualizerStyle === 'glow') {
      ctx.strokeStyle = grad;
      ctx.lineWidth = 2.2;
      ctx.beginPath();
      for (let x = 0; x <= w; x += 2) {
        const amp = activePlay ? (0.12 + peak * 0.78) * (h * 0.42) : 1.0;
        const y = h / 2 + Math.sin(x * 0.14 + wavePhase) * amp * Math.sin((x / w) * Math.PI);
        if (x === 0) ctx.moveTo(x, y);
        else ctx.lineTo(x, y);
      }
      ctx.stroke();
    } else {
      const count = 14;
      const gap = 2.5;
      const bw = (w - gap * (count - 1)) / count;
      ctx.fillStyle = grad;
      for (let i = 0; i < count; i++) {
        const target = !activePlay
          ? 0.06
          : (bands && bands.length >= count
            ? Math.max(0.08, bands[i])
            : Math.max(0.1, Math.min(1, 0.1 + peak * 0.9 * (0.45 + 0.55 * Math.sin(wavePhase + i * 0.7)))));
        barHeights[i] = barHeights[i] * 0.55 + target * 0.45;
        const bh = Math.max(3, barHeights[i] * (h - 4));
        const x = i * (bw + gap);
        const y = (h - bh) / 2;
        ctx.beginPath();
        ctx.roundRect(x, y, bw, bh, 99);
        ctx.fill();
      }
    }

    if (el.card.classList.contains('is-expanded')) {
      const ectx = el.expWaveCanvas.getContext('2d');
      const ew = el.expWaveCanvas.width;
      const eh = el.expWaveCanvas.height;
      ectx.clearRect(0, 0, ew, eh);
      const egrad = ectx.createLinearGradient(0, 0, ew, 0);
      egrad.addColorStop(0, c1);
      egrad.addColorStop(1, c2);

      if (s.visualizerStyle === 'bars' && bands && bands.length >= 20) {
        ectx.fillStyle = egrad;
        const cnt = 20;
        const g = 5;
        const bw = (ew - g * (cnt - 1)) / cnt;
        for (let i = 0; i < cnt; i++) {
          const val = Math.max(0.08, bands[i]);
          const bh = Math.max(2.5, val * (eh - 2));
          ectx.beginPath();
          ectx.roundRect(i * (bw + g), eh - bh, bw, bh, 99);
          ectx.fill();
        }
      } else {
        ectx.strokeStyle = egrad;
        ectx.lineWidth = 2;
        ectx.beginPath();
        for (let x = 0; x <= ew; x += 3) {
          const env = Math.sin((x / ew) * Math.PI);
          const amp = activePlay ? (0.12 + peak * 0.85) * (eh * 0.42) * env : 1.0 * env;
          const y = eh / 2 + Math.sin(x * 0.055 + wavePhase * 1.15) * amp;
          if (x === 0) ectx.moveTo(x, y);
          else ectx.lineTo(x, y);
        }
        ectx.stroke();
      }
    }
  }

  function reportHitRegions() {
    const dpr = window.devicePixelRatio || 1;
    const rects = [];
    const pushEl = (node, pad = 2) => {
      if (!node || node.classList.contains('hidden')) return;
      const r = node.getBoundingClientRect();
      if (r.width <= 1 || r.height <= 1) return;
      rects.push({
        x: (r.left - pad) * dpr,
        y: (r.top - pad) * dpr,
        w: (r.width + pad * 2) * dpr,
        h: (r.height + pad * 2) * dpr
      });
    };

    if (!el.anchor.classList.contains('auto-hidden')) pushEl(el.card, state.hoveringCard ? 14 : 6);
    if (state.drawerOpen) pushEl(el.drawerPanel, 6);
    if (state.settingsOpen) {
      if (state.settings?.closeSettingsOnOutsideClick !== false) pushEl(el.settingsBackdrop, 0);
      pushEl(el.settingsModal, 4);
    }
    if (state.settings && !state.settings.lyricsClickThrough) pushEl(el.lyricsBox, 2);

    const cr = el.card.getBoundingClientRect();
    const cardRect = cr.width > 1 ? { x: cr.left * dpr, y: cr.top * dpr, w: cr.width * dpr, h: cr.height * dpr } : null;

    post({
      type: 'hitRegions',
      rects,
      cardRect,
      modalOpen: !!(state.settingsOpen || state.drawerOpen),
      hoveringCard: !!state.hoveringCard,
      isDragging: !!state.dragWindow
    });
  }

  let hitRaf = 0;
  function scheduleHitReport() {
    if (state.dragWindow || hitRaf) return;
    hitRaf = requestAnimationFrame(() => {
      hitRaf = 0;
      reportHitRegions();
    });
  }
  const ro = new ResizeObserver(() => scheduleHitReport());
  ro.observe(el.card);
  ro.observe(el.drawerPanel);
  ro.observe(el.settingsModal);
  setInterval(() => { if (!state.dragWindow) reportHitRegions(); }, 260);

  function escapeHtml(s) {
    return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  }

  window.chrome?.webview?.addEventListener('message', (ev) => {
    const msg = ev.data;
    if (!msg) return;

    if (msg.type === 'init') {
      const nextLang = msg.settings?.language === 'en' ? 'en' : 'ru';
      const needI18n = !state.i18nInitialized || state.i18nLang !== nextLang;
      state.settings = msg.settings;
      if (needI18n) {
        window.applyI18n?.(nextLang);
        state.i18nInitialized = true;
        state.i18nLang = nextLang;
        state.prevRenderSig = '';
        state.prevQueueSig = '';
        state.prevSourcesSig = '';
        state.lastLyricKey = '';
        state.prevTimeSecShown = -1;
        const shStat = document.getElementById('shazamStatus');
        if (shStat) shStat.textContent = state.shazamLast ? t('shazam.ok') : t('shazam.idle');
      }
      state.extensionPath = msg.extensionPath || '';
      state.workspaceExtensionPath = msg.workspaceExtensionPath || '';
      const prevConflictSig = (state.hotkeyConflicts || []).join(',');
      state.hotkeyConflicts = msg.hotkeyConflicts || [];
      if (msg.volume) { state.volume = msg.volume; renderVolume(); }
      if (msg.bridgePortBusy && !state.warnedPortBusy) {
        state.warnedPortBusy = true;
        showToast(t('toast.portBusy'));
      } else if (state.hotkeyConflicts.length > 0 && state.hotkeyConflicts.join(',') !== prevConflictSig) {
        showToast(t('toast.hotkeyConflicts', { count: state.hotkeyConflicts.length }));
      }

      document.getElementById('cfgFrpExePath').value = state.settings.frpExePath || '';
      document.getElementById('cfgFrpConfigPath').value = state.settings.frpConfigPath || '';
      document.getElementById('cfgFrpPublicHost').value = state.settings.frpPublicHost || '';
      document.getElementById('cfgFrpRemotePort').value = state.settings.frpRemotePort || 38451;

      const monSel = document.getElementById('cfgMonitorIndex');
      if (msg.monitors && monSel && document.activeElement !== monSel) {
        monSel.innerHTML = msg.monitors.map(m => `<option value="${m.index}">${escapeHtml(m.name)}</option>`).join('');
      }
      renderEq();
      applyVisualSettings();
      syncSettingsBackdrop();
      renderMedia();
      renderJam();
      renderLyrics();
      if (state.settingsOpen) populateSettingsForm();
    } else if (msg.type === 'media') {
      const prevPlaying = state.media.isPlaying;
      const prevTrackKey = state.media.trackKey;
      const prevSourceId = state.media.sourceId;
      const prevDur = state.media.durationSec || 0;
      const incoming = msg.media || { hasTrack: false };
      const actualNewTrack = incoming.trackKey !== prevTrackKey || incoming.sourceId !== prevSourceId;
      const durChanged = Math.abs((incoming.durationSec || 0) - prevDur) > 0.5;
      const trackChanged = actualNewTrack || incoming.isPlaying !== prevPlaying;

      state.media = incoming;
      state.extensionConnected = !!msg.extensionConnected;
      state.extensionBrowser = msg.extensionBrowser || '';

      // Smooth sync: snap cleanly on new tracks / large seeks, while guarding against stuck 0-2s bounces
      let incomingPos = incoming.positionSec || 0;
      const dur = incoming.durationSec || 0;
      if (!incoming.isPlaying && dur > 2 && incomingPos >= dur - 1.0) {
        incomingPos = dur;
      }
      const nowPerf = performance.now();
      const predicted = actualNewTrack ? incomingPos : currentPlaybackSec();
      const drift = incomingPos - predicted;
      const suspiciousZeroBounce = !actualNewTrack && incoming.isPlaying && prevPlaying &&
        incomingPos <= 0.6 && predicted > 1.8 && (dur <= 0 || predicted < dur - 3.0);

      if (actualNewTrack || !incoming.isPlaying || (Math.abs(drift) >= 1.8 && !suspiciousZeroBounce)) {
        state.basePositionSec = incomingPos;
        state.lastMediaSyncPerf = nowPerf;
      } else if (Math.abs(drift) >= 0.25 && !suspiciousZeroBounce) {
        state.basePositionSec = predicted + drift * 0.45;
        state.lastMediaSyncPerf = nowPerf;
      }
      if (trackChanged || durChanged) state.prevTimeSecShown = -1;
      if (state.media.isPlaying || !prevPlaying) state.lastActiveTrackTime = performance.now();
      renderMedia();
    } else if (msg.type === 'lyrics') {
      state.lyrics = msg.lyrics || { source: 'none', lines: [] };
      state.lastLyricKey = '';
      renderLyrics();
    } else if (msg.type === 'audio') {
      state.audio = msg;
    } else if (msg.type === 'jam') {
      state.jam = msg.jam || { active: false, queue: [] };
      renderJam();
    } else if (msg.type === 'shazamStatus') {
      document.getElementById('shazamStatus').textContent = t('shazam.listening');
      document.getElementById('shazamCard').classList.add('hidden');
    } else if (msg.type === 'shazamResult') {
      const r = msg.result;
      if (!r || !r.ok) {
        document.getElementById('shazamStatus').textContent = r?.error || t('shazam.fail');
        document.getElementById('shazamCard').classList.add('hidden');
      } else {
        state.shazamLast = r;
        document.getElementById('shazamStatus').textContent = t('shazam.ok');
        document.getElementById('shazamTitle').textContent = r.title;
        document.getElementById('shazamArtist').textContent = r.artist;
        document.getElementById('shazamMetaSub').textContent = [r.album, r.genre].filter(Boolean).join(' • ');
        const img = document.getElementById('shazamArt');
        if (r.coverUrl) { img.src = r.coverUrl; img.style.display = 'block'; } else img.style.display = 'none';
        document.getElementById('shazamCard').classList.remove('hidden');
        reportHitRegions();
      }
    } else if (msg.type === 'lyricsSearchResults') {
      const listEl = document.getElementById('subsSearchList');
      listEl.innerHTML = '';
      const items = msg.items || [];
      if (items.length === 0) {
        listEl.innerHTML = `<div class="list-item" style="opacity:.7"><div class="li-main"><div class="li-title">${escapeHtml(t('subs.notFound'))}</div></div></div>`;
      }
      items.forEach(item => {
        const durText = item.duration > 0 ? fmtTime(item.duration) : t('subs.unknownDur');
        const kindTag = item.synced ? `⏱ ${t('subs.syncedTag')}` : `📄 ${t('subs.plainTag')}`;
        const row = document.createElement('div');
        row.className = 'list-item';
        row.innerHTML = `
          <div class="li-main">
            <div class="li-title">${escapeHtml(item.trackName)} <span style="opacity:.7;font-size:11px">${escapeHtml(kindTag)}</span></div>
            <div class="li-sub">${escapeHtml(item.artistName)} • ${escapeHtml(durText)} ${item.preview ? '— ' + escapeHtml(item.preview) : ''}</div>
          </div>
          <span class="nudge-btn">${escapeHtml(t('subs.applyVariant'))}</span>
        `;
        row.addEventListener('click', () => post({ type: 'lyricsAction', action: 'applyCandidate', candidate: item }));
        listEl.appendChild(row);
      });
      reportHitRegions();
    } else if (msg.type === 'volume') {
      state.volume = { percent: msg.percent, muted: msg.muted, target: msg.target };
      renderVolume();
      if (msg.osd !== false) {
        const tgt = msg.target ? `${msg.target}: ` : '';
        el.volFill.style.width = `${msg.percent}%`;
        el.volOsdIcon.textContent = msg.muted || msg.percent === 0 ? '🔇' : '🔊';
        el.volText.textContent = msg.muted ? `${tgt}${t('vol.muted')}` : `${tgt}${msg.percent}%`;
        el.volumeOsd.classList.remove('hidden');
        clearTimeout(volTimer);
        volTimer = setTimeout(() => el.volumeOsd.classList.add('hidden'), 1400);
      }
    } else if (msg.type === 'uiCommand') {
      if (msg.action === 'settings') openSettings(true);
      else if (msg.action === 'closeSettings') openSettings(false);
      else if (msg.action === 'drawer') openDrawer('queue');
      else if (msg.action === 'toast' && msg.text) showToast(msg.text);
    }
  });

  post({ type: 'ready' });
  requestAnimationFrame(animationFrame);
})();
