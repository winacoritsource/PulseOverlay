(() => {
  if (window.__pulseExtInjected) {
    if (typeof window.__pulseExtractNow === 'function') window.__pulseExtractNow();
    return;
  }
  window.__pulseExtInjected = true;

  const api = typeof browser !== 'undefined' ? browser : chrome;

  let cachedYtVid = '';
  let cachedYtLyrics = null;
  let cachedYtMetaVid = '';
  let cachedYtCategory = '';
  let inFlightYtVid = '';
  let lastCapRequestAt = 0;

  // Inject tiny MAIN-world helper once to read live YouTube captionTracks & video category
  function injectMainWorldBridge() {
    if (document.getElementById('__pulse_mw_cap')) return;
    const s = document.createElement('script');
    s.id = '__pulse_mw_cap';
    s.textContent = `
      window.addEventListener('message', (ev) => {
        if (ev.source !== window || ev.data?.type !== 'PULSE_REQ_YT_CAPS') return;
        try {
          const vid = new URLSearchParams(location.search).get('v') || location.pathname;
          const mp = document.querySelector('#movie_player');
          const pr = mp?.getPlayerResponse?.() || window.ytInitialPlayerResponse;
          if (pr?.videoDetails?.videoId && vid && pr.videoDetails.videoId !== vid) return;
          const tracks = pr?.captions?.playerCaptionsTracklistRenderer?.captionTracks || [];
          const category = pr?.microformat?.playerMicroformatRenderer?.category || '';
          window.postMessage({ type: 'PULSE_RES_YT_CAPS', vid, tracks, category }, location.origin);
        } catch {}
      });
    `;
    (document.head || document.documentElement).appendChild(s);
    s.remove();
  }

  function parseCaptionBody(rawText) {
    const out = [];
    if (!rawText) return out;
    const trimmed = rawText.trimStart();
    if (trimmed.startsWith('{')) {
      const data = JSON.parse(trimmed);
      for (const evItem of (data?.events || [])) {
        if (!evItem.segs) continue;
        const txt = evItem.segs.map(g => g.utf8 || '').join('').replace(/\s+/g, ' ').trim();
        if (!txt || txt === '[Music]' || txt === '[Музыка]' || txt === '♪') continue;
        const startMs = Math.max(0, Math.round(evItem.tStartMs || 0));
        const endMs = startMs + Math.max(400, Math.round(evItem.dDurationMs || 2800));
        out.push({ startMs, endMs, text: txt });
      }
      return out;
    }
    if (trimmed.includes('<text')) {
      const doc = new DOMParser().parseFromString(trimmed, 'text/xml');
      const decoder = document.createElement('textarea');
      doc.querySelectorAll('text').forEach((node) => {
        const startSec = parseFloat(node.getAttribute('start') || '0');
        const durSec = parseFloat(node.getAttribute('dur') || '2.8');
        decoder.innerHTML = node.textContent || '';
        const txt = decoder.value.replace(/\s+/g, ' ').trim();
        if (!txt || txt === '[Music]' || txt === '[Музыка]' || txt === '♪') return;
        const startMs = Math.max(0, Math.round(startSec * 1000));
        const endMs = startMs + Math.max(400, Math.round(durSec * 1000));
        out.push({ startMs, endMs, text: txt });
      });
    }
    return out;
  }

  window.addEventListener('message', async (ev) => {
    if (ev.source !== window || ev.data?.type !== 'PULSE_RES_YT_CAPS') return;
    const { vid, tracks, category } = ev.data;
    if (vid && typeof category === 'string' && category) {
      cachedYtMetaVid = vid;
      cachedYtCategory = category;
    }
    if (!vid || vid === cachedYtVid || vid === inFlightYtVid || !Array.isArray(tracks) || tracks.length === 0) return;

    const chosen =
      tracks.find(t => t.languageCode === 'ru' && t.kind !== 'asr') ||
      tracks.find(t => t.languageCode === 'en' && t.kind !== 'asr') ||
      tracks.find(t => t.kind !== 'asr') ||
      tracks.find(t => t.languageCode === 'ru') ||
      tracks.find(t => t.languageCode === 'en') ||
      tracks[0];
    if (!chosen?.baseUrl) return;

    inFlightYtVid = vid;
    try {
      const capUrl = new URL(chosen.baseUrl);
      capUrl.searchParams.set('fmt', 'json3');
      const resp = await fetch(capUrl.toString());
      const raw = await resp.text();
      const out = parseCaptionBody(raw);
      if (out.length > 0) {
        cachedYtVid = vid;
        cachedYtLyrics = out;
      }
    } catch {
      cachedYtLyrics = null;
    } finally {
      if (inFlightYtVid === vid) inFlightYtVid = '';
    }
  });

  function requestYouTubeCaptionsIfNeeded(platform) {
    if (platform !== 'youtube' && platform !== 'ytmusic') {
      cachedYtVid = '';
      cachedYtLyrics = null;
      return;
    }
    const vid = new URLSearchParams(location.search).get('v') || '';
    if (vid && cachedYtVid && vid !== cachedYtVid) {
      cachedYtVid = '';
      cachedYtLyrics = null;
    }
    if (!vid || vid === cachedYtVid || vid === inFlightYtVid) return;
    if (Date.now() - lastCapRequestAt < 1200) return;
    lastCapRequestAt = Date.now();
    injectMainWorldBridge();
    window.postMessage({ type: 'PULSE_REQ_YT_CAPS' }, location.origin);
  }

  // 5-Band Web Audio Equalizer
  let eqCtx = null, eqPre = null, eqFilters = null, eqBoundEl = null;
  function applyEq(eq) {
    try {
      const media = document.querySelector('video, audio');
      if (!media || !eq) return;
      if (!eqCtx && !eq.enabled) return;
      if (!eqCtx) {
        const AC = window.AudioContext || window.webkitAudioContext;
        eqCtx = new AC();
        eqPre = eqCtx.createGain();
        const freqs = [60, 230, 910, 3600, 14000];
        const types = ['lowshelf', 'peaking', 'peaking', 'peaking', 'highshelf'];
        eqFilters = freqs.map((f, idx) => {
          const flt = eqCtx.createBiquadFilter();
          flt.type = types[idx];
          flt.frequency.value = f;
          flt.Q.value = 1.0;
          return flt;
        });
        eqPre.connect(eqFilters[0]);
        for (let i = 0; i < eqFilters.length - 1; i++) eqFilters[i].connect(eqFilters[i + 1]);
        eqFilters[eqFilters.length - 1].connect(eqCtx.destination);
      }
      if (eqBoundEl !== media) {
        try {
          const src = eqCtx.createMediaElementSource(media);
          src.connect(eqPre);
          eqBoundEl = media;
        } catch {}
      }
      if (eqCtx.state === 'suspended') eqCtx.resume().catch(() => {});
      const gains = eq.enabled ? (eq.gains || [0,0,0,0,0]) : [0,0,0,0,0];
      const preDb = eq.enabled ? (eq.preampDb || 0) : 0;
      eqPre.gain.value = Math.pow(10, preDb / 20);
      eqFilters.forEach((flt, i) => { flt.gain.value = gains[i] || 0; });
    } catch {}
  }

  function detectPlatform() {
    const h = location.hostname;
    if (h.includes('music.youtube')) return ['ytmusic', 'YouTube Music'];
    if (h.includes('youtube.com')) return ['youtube', 'YouTube'];
    if (h.includes('music.yandex')) return ['yandex', 'Яндекс Музыка'];
    if (h.includes('spotify.com')) return ['spotify', 'Spotify'];
    if (h.includes('vk.com') || h.includes('vk.ru')) return ['vk', 'VK Музыка'];
    if (h.includes('soundcloud.com')) return ['soundcloud', 'SoundCloud'];
    return ['browser', h];
  }

  function readQueue(platform) {
    const items = [];
    try {
      if (platform === 'ytmusic') {
        document.querySelectorAll('ytmusic-player-queue-item').forEach((el, idx) => {
          if (idx > 45) return;
          const title = el.querySelector('.song-title')?.textContent?.trim() || '';
          const artist = el.querySelector('.byline')?.textContent?.trim() || '';
          const durationText = el.querySelector('.duration')?.textContent?.trim() || '';
          const thumbnail = el.querySelector('img')?.src || '';
          const isCurrent = el.hasAttribute('selected') || el.getAttribute('play-button-state') === 'playing';
          if (title) items.push({ index: idx, title, artist, durationText, thumbnail, isCurrent });
        });
      } else if (platform === 'youtube') {
        document.querySelectorAll('ytd-playlist-panel-video-renderer').forEach((el, idx) => {
          if (idx > 45) return;
          const title = el.querySelector('#video-title')?.textContent?.trim() || '';
          const artist = el.querySelector('#byline')?.textContent?.trim() || '';
          const durationText = el.querySelector('ytd-thumbnail-overlay-time-status-renderer #text, .badge-shape-wiz__text')?.textContent?.trim() || '';
          const thumbnail = el.querySelector('img')?.src || '';
          const isCurrent = el.hasAttribute('selected');
          if (title) items.push({ index: idx, title, artist, durationText, thumbnail, isCurrent });
        });
      } else if (platform === 'yandex') {
        document.querySelectorAll('.d-track, [data-test-id="track-item"]').forEach((el, idx) => {
          if (idx > 45) return;
          const title = el.querySelector('.d-track__title, [class*="TrackName"]')?.textContent?.trim() || '';
          const artist = el.querySelector('.d-track__artists, [class*="Artist"]')?.textContent?.trim() || '';
          const isCurrent = el.classList.contains('d-track_playing') || el.getAttribute('aria-current') === 'true';
          if (title) items.push({ index: idx, title, artist, durationText: '', thumbnail: '', isCurrent });
        });
      }
    } catch {}
    return items;
  }

  function readNativeLyrics(platform) {
    try {
      if (cachedYtLyrics && cachedYtLyrics.length > 0) return cachedYtLyrics;

      const media = document.querySelector('video, audio');
      if (media && media.textTracks && media.textTracks.length > 0) {
        for (const track of media.textTracks) {
          if (track.cues && track.cues.length > 0) {
            const lines = [];
            for (const cue of track.cues) {
              const txt = (cue.text || '').replace(/<[^>]+>/g, '').replace(/\s+/g, ' ').trim();
              if (txt) {
                lines.push({
                  startMs: Math.round(cue.startTime * 1000),
                  endMs: Math.round(cue.endTime * 1000),
                  text: txt
                });
              }
            }
            if (lines.length > 2) return lines;
          }
        }
      }

      if (platform === 'ytmusic') {
        const ytmSynced = document.querySelectorAll('ytmusic-synced-lyrics-line-renderer, [class*="synced-lyrics"] [data-time]');
        if (ytmSynced.length > 0) {
          const lines = [];
          ytmSynced.forEach((node) => {
            const txt = node.textContent?.trim();
            const ms = parseInt(node.getAttribute('data-time') || '', 10);
            if (txt && !isNaN(ms)) lines.push({ startMs: ms, endMs: ms + 4000, text: txt });
          });
          if (lines.length > 2) return lines;
        }
      }
    } catch {}
    return null;
  }

  function parseClockSec(str) {
    if (!str || typeof str !== 'string') return null;
    const clean = str.trim();
    if (!clean || clean.startsWith('-')) return null;
    const m = clean.match(/^(?:(\d{1,2}):)?(\d{1,2}):(\d{2})$/);
    if (!m) return null;
    const h = parseInt(m[1] || '0', 10);
    const mins = parseInt(m[2], 10);
    const sec = parseInt(m[3], 10);
    if (isNaN(h) || isNaN(mins) || isNaN(sec) || sec >= 60) return null;
    return h * 3600 + mins * 60 + sec;
  }

  function getBestMediaElement() {
    const all = Array.from(document.querySelectorAll('video, audio'));
    if (all.length === 0) return null;
    return all.find(m => !m.paused && !m.ended && m.readyState > 0 && isFinite(m.duration) && m.duration > 1)
      || all.find(m => m.currentTime > 0 && isFinite(m.duration) && m.duration > 1)
      || all.find(m => isFinite(m.duration) && m.duration > 1)
      || all[0];
  }

  function readDomTimeline(platform, isAdActive) {
    if (isAdActive) return { cur: null, dur: null };
    try {
      if (platform === 'ytmusic') {
        const info = document.querySelector('ytmusic-player-bar #left-controls .time-info, ytmusic-player-bar .time-info')?.textContent || '';
        const parts = info.split('/').map(s => parseClockSec(s));
        if (parts.length >= 2 && parts[0] !== null && parts[1] !== null && parts[1] > 1) {
          return { cur: parts[0], dur: parts[1] };
        }
        const bar = document.querySelector('ytmusic-player-bar #progress-bar');
        if (bar) {
          const max = parseFloat(bar.getAttribute('aria-valuemax') || bar.getAttribute('max') || '0');
          const now = parseFloat(bar.getAttribute('aria-valuenow') || bar.getAttribute('value') || '0');
          if (isFinite(max) && max > 1) return { cur: isFinite(now) ? Math.max(0, now) : 0, dur: max };
        }
      } else if (platform === 'youtube') {
        const cTxt = document.querySelector('.ytp-time-current')?.textContent || '';
        const dTxt = document.querySelector('.ytp-time-duration')?.textContent || '';
        const cur = parseClockSec(cTxt);
        const dur = parseClockSec(dTxt);
        if (dur !== null && dur > 1) return { cur: cur ?? 0, dur };
      } else if (platform === 'yandex') {
        const cEl = document.querySelector('[data-test-id="TIMECODE_CURRENT"], .progress__left');
        const dEl = document.querySelector('[data-test-id="TIMECODE_DURATION"], .progress__right');
        if (cEl && dEl) {
          const cur = parseClockSec(cEl.textContent);
          const dur = parseClockSec(dEl.textContent);
          if (dur !== null && dur > 1) return { cur: cur ?? 0, dur };
        }
        const tcNodes = Array.from(document.querySelectorAll('[class*="ChangeTimecode_timecode"], [class*="Timecode_"]'))
          .map(n => parseClockSec(n.textContent)).filter(v => v !== null);
        if (tcNodes.length >= 2 && tcNodes[1] > 1) {
          return { cur: tcNodes[0], dur: tcNodes[1] };
        }
        const slider = document.querySelector('[class*="PlayerBar"] input[type="range"][aria-valuemax], [class*="PlayerBar"] [role="slider"][aria-valuemax]');
        if (slider) {
          const max = parseFloat(slider.getAttribute('aria-valuemax') || '0');
          const now = parseFloat(slider.getAttribute('aria-valuenow') || slider.value || '0');
          if (isFinite(max) && max > 15 && max < 36000) return { cur: isFinite(now) ? Math.max(0, now) : 0, dur: max };
        }
      }
    } catch {}
    return { cur: null, dur: null };
  }

  function extractState() {
    const [platform, platformLabel] = detectPlatform();
    requestYouTubeCaptionsIfNeeded(platform);

    const ms = navigator.mediaSession?.metadata;
    const media = getBestMediaElement();

    let title = ms?.title || '';
    let artist = ms?.artist || '';
    let album = ms?.album || '';
    let thumb = ms?.artwork?.[ms.artwork.length - 1]?.src || '';

    if (platform === 'ytmusic') {
      const domTitle = document.querySelector('ytmusic-player-bar .title')?.textContent?.trim() || '';
      const domArtistRaw = document.querySelector('ytmusic-player-bar .byline a')?.textContent?.trim()
        || (document.querySelector('ytmusic-player-bar .byline')?.textContent?.split('•')[0]?.trim() || '');
      const rawBarImg = document.querySelector('ytmusic-player-bar img.image')?.src || '';
      const selQueueImg = document.querySelector('ytmusic-player-queue-item[selected] img')?.src || '';
      const domThumb = (rawBarImg && !rawBarImg.startsWith('data:image/gif'))
        ? rawBarImg
        : ((selQueueImg && !selQueueImg.startsWith('data:image/gif')) ? selQueueImg : '');
      if (domTitle) {
        const sameTitle = title && (domTitle.toLowerCase() === title.toLowerCase());
        title = domTitle;
        if (!sameTitle || !artist) artist = domArtistRaw || artist;
        if (!sameTitle) album = '';
        thumb = sameTitle ? (domThumb || thumb) : (domThumb || '');
      }
    } else if (!title && platform === 'youtube') {
      title = document.querySelector('h1.ytd-watch-metadata yt-formatted-string, #title h1')?.textContent?.trim() || '';
      artist = document.querySelector('#channel-name a, ytd-channel-name a')?.textContent?.trim() || '';
    }

    if (!title) return;

    const ytAdActive = !!(document.querySelector('#movie_player.ad-showing, #movie_player.ad-interrupting, ytmusic-player.ad-showing'));
    const spotifyAdActive = !!(platform === 'spotify' &&
      (document.querySelector('[data-testid="ad-slot-container"]') ||
       /advertisement|реклама/i.test(document.querySelector('[data-testid="now-playing-widget"]')?.textContent || '')));
    const isAd = ytAdActive || spotifyAdActive;

    const domTl = readDomTimeline(platform, isAd);
    let posSec = media && isFinite(media.currentTime) ? media.currentTime : 0;
    let durSec = media && isFinite(media.duration) ? media.duration : 0;
    if (domTl.dur !== null && domTl.dur > 1) {
      const durMismatch = durSec <= 1 || Math.abs(durSec - domTl.dur) > 2.5;
      const posMismatch = domTl.cur !== null && Math.abs(posSec - domTl.cur) > 3.5;
      if (durMismatch || posMismatch || (posSec <= 0.2 && (domTl.cur || 0) > 1.0)) {
        durSec = domTl.dur;
        posSec = domTl.cur ?? 0;
      }
    }
    const ended = !!(media && media.ended) || (durSec > 2 && domTl.cur !== null && domTl.cur >= durSec);
    let isPlaying = media
      ? (!media.paused && !media.ended)
      : (navigator.mediaSession?.playbackState === 'playing');
    if (ended) {
      isPlaying = false;
      if (durSec > 0) posSec = durSec;
    } else if (durSec > 0) {
      posSec = Math.max(0, Math.min(posSec, durSec));
    }

    const playlistTitle =
      document.querySelector('ytmusic-player-queue #title, ytd-playlist-panel-renderer #title, ytd-playlist-panel-renderer .title, .queue-title')?.textContent?.trim() || '';

    let category = '';
    let isMusic = null;
    if (platform === 'ytmusic' || platform === 'yandex' || platform === 'spotify' || platform === 'vk' || platform === 'soundcloud') {
      category = 'Music';
      isMusic = true;
    } else if (platform === 'youtube') {
      if (location.pathname.startsWith('/shorts/')) {
        category = 'Shorts';
        isMusic = false;
      } else {
        const vid = new URLSearchParams(location.search).get('v') || '';
        category = (vid && cachedYtMetaVid === vid ? cachedYtCategory : '') ||
          document.querySelector('meta[itemprop="genre"]')?.getAttribute('content') || '';
        const hasMusicCard = !!document.querySelector('ytd-structured-description-content-renderer yt-video-attribute-view-model, ytd-structured-description-content-renderer ytd-horizontal-card-list-renderer, #structured-description [section-identifier="music"]');
        const isMix = /[?&]list=RD|[?&]start_radio=1/i.test(location.search);
        const hasSongTag = /(official\s*(music\s*)?video|official\s*audio|\bmv\b|\bm\/v\b|lyric|feat\.|ft\.|remix|nightcore|slowed|reverb|cover|rus\s*sub|vocaloid|kasane\s*teto|hatsune\s*miku|\bost\b)/i.test(title) || /-\s*topic$|vevo$/i.test(artist);
        const isCatMusic = /music|музык/i.test(category);
        if (isCatMusic || hasMusicCard || isMix || hasSongTag) isMusic = true;
        else if (category) isMusic = false;
      }
    }

    api.runtime.sendMessage({
      type: 'pulseTabState',
      data: {
        platform,
        platformLabel,
        title,
        artist,
        album,
        thumbnailUrl: thumb,
        pageUrl: location.href,
        playlistTitle,
        category,
        isMusic,
        isPlaying,
        isAd,
        positionSec: posSec,
        durationSec: durSec,
        queue: readQueue(platform)
      },
      lyrics: readNativeLyrics(platform)
    }).catch(() => {});
  }

  let __extTimer = null;
  let __extObservedBar = null;
  function scheduleExtract(delay = 80) {
    clearTimeout(__extTimer);
    __extTimer = setTimeout(extractState, delay);
  }
  function ensureBarObserver() {
    const bar = document.querySelector('ytmusic-player-bar, #movie_player, [class*="PlayerBar"]');
    if (bar && bar !== __extObservedBar && typeof MutationObserver !== 'undefined') {
      __extObservedBar = bar;
      new MutationObserver(() => scheduleExtract(75))
        .observe(bar, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['src', 'title'] });
    }
  }
  ['loadedmetadata', 'durationchange', 'play', 'playing', 'pause', 'ended', 'seeked', 'emptied'].forEach(evName => {
    document.addEventListener(evName, () => scheduleExtract(60), true);
  });

  function triggerYtmQueueItemPlay(el) {
    if (!el) return;
    try { el.scrollIntoView({ block: 'nearest' }); } catch {}
    ['mouseenter', 'mouseover', 'mousemove'].forEach(ev => {
      try { el.dispatchEvent(new MouseEvent(ev, { bubbles: true })); } catch {}
    });
    const playHost = el.querySelector('#play-button, ytmusic-play-button-renderer');
    const innerBtn = playHost?.querySelector('button, tp-yt-paper-icon-button, #button, .icon, [role="button"]');
    const clickTarget = innerBtn || playHost || el.querySelector('.thumbnail-overlay, a');
    if (clickTarget) clickTarget.click();
    else el.click();

    setTimeout(() => {
      const isSelected = el.hasAttribute('selected') || el.getAttribute('play-button-state') === 'playing';
      if (!isSelected) {
        try { el.dispatchEvent(new MouseEvent('dblclick', { bubbles: true, cancelable: true, view: window })); } catch {}
      }
    }, 90);
  }

  window.__pulseExtractNow = extractState;

  api.runtime.onMessage.addListener((msg) => {
    if (!msg) return;
    if (msg.type === 'pulseEq') {
      applyEq(msg.eq);
      return;
    }
    if (msg.type !== 'pulseCommand') return;
    const v = getBestMediaElement();
    const [platform] = detectPlatform();

    if (msg.action === 'playPause') {
      const btn = document.querySelector('#play-pause-button, .ytp-play-button, button[data-testid="control-button-playpause"], button[aria-label*="Play"], button[aria-label*="Pause"], button[aria-label*="Пауза"], button[aria-label*="Играть"]');
      if (btn) btn.click();
      else if (v) v.paused ? v.play() : v.pause();
    } else if (msg.action === 'next') {
      document.querySelector('.next-button, .ytp-next-button, button[data-testid="control-button-skip-forward"], button[aria-label*="Next"], button[aria-label*="Следующий"]')?.click();
    } else if (msg.action === 'prev') {
      document.querySelector('.previous-button, .ytp-prev-button, button[data-testid="control-button-skip-back"], button[aria-label*="Previous"], button[aria-label*="Предыдущий"]')?.click();
    } else if (msg.action === 'seek' && v && typeof msg.value === 'number') {
      v.currentTime = msg.value;
    } else if (msg.action === 'playQueueIndex' && typeof msg.value === 'number') {
      if (platform === 'ytmusic') {
        const items = document.querySelectorAll('ytmusic-player-queue-item');
        triggerYtmQueueItemPlay(items[msg.value]);
      } else if (platform === 'youtube') {
        const items = document.querySelectorAll('ytd-playlist-panel-video-renderer');
        const el = items[msg.value];
        if (el) el.querySelector('a#wc-endpoint, a#thumbnail, #video-title')?.click();
      } else if (platform === 'yandex') {
        const items = document.querySelectorAll('.d-track, [data-test-id="track-item"]');
        const el = items[msg.value];
        if (el) el.querySelector('button[data-test-id*="PLAY"], button, [role="button"], .d-track__title')?.click();
      }
    }
    scheduleExtract(80);
    setTimeout(() => scheduleExtract(20), 420);
  });

  ensureBarObserver();
  extractState();
  setInterval(() => { ensureBarObserver(); extractState(); }, 450);
})();
