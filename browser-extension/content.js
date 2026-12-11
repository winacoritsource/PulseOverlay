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

  function extractState() {
    const [platform, platformLabel] = detectPlatform();
    requestYouTubeCaptionsIfNeeded(platform);

    const ms = navigator.mediaSession?.metadata;
    const media = document.querySelector('video, audio');

    let title = ms?.title || '';
    let artist = ms?.artist || '';
    let album = ms?.album || '';
    let thumb = ms?.artwork?.[ms.artwork.length - 1]?.src || '';

    if (!title && platform === 'ytmusic') {
      title = document.querySelector('ytmusic-player-bar .title')?.textContent?.trim() || '';
      artist = document.querySelector('ytmusic-player-bar .byline a, ytmusic-player-bar .byline')?.textContent?.trim() || '';
      thumb = document.querySelector('ytmusic-player-bar img.image')?.src || '';
    } else if (!title && platform === 'youtube') {
      title = document.querySelector('h1.ytd-watch-metadata yt-formatted-string, #title h1')?.textContent?.trim() || '';
      artist = document.querySelector('#channel-name a, ytd-channel-name a')?.textContent?.trim() || '';
    }

    if (!title) return;

    const isPlaying = media
      ? !media.paused
      : (navigator.mediaSession?.playbackState === 'playing');

    const ytAdActive = !!(document.querySelector('#movie_player.ad-showing, #movie_player.ad-interrupting, ytmusic-player.ad-showing'));
    const spotifyAdActive = !!(platform === 'spotify' &&
      (document.querySelector('[data-testid="ad-slot-container"]') ||
       /advertisement|реклама/i.test(document.querySelector('[data-testid="now-playing-widget"]')?.textContent || '')));
    const isAd = ytAdActive || spotifyAdActive;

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
        positionSec: media && isFinite(media.currentTime) ? media.currentTime : 0,
        durationSec: media && isFinite(media.duration) ? media.duration : 0,
        queue: readQueue(platform)
      },
      lyrics: readNativeLyrics(platform)
    }).catch(() => {});
  }

  window.__pulseExtractNow = extractState;

  api.runtime.onMessage.addListener((msg) => {
    if (!msg) return;
    if (msg.type === 'pulseEq') {
      applyEq(msg.eq);
      return;
    }
    if (msg.type !== 'pulseCommand') return;
    const v = document.querySelector('video, audio');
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
        const el = items[msg.value];
        if (el) el.querySelector('ytmusic-play-button-renderer, .left-items, .song-title')?.click();
      } else if (platform === 'youtube') {
        const items = document.querySelectorAll('ytd-playlist-panel-video-renderer');
        const el = items[msg.value];
        if (el) el.querySelector('a#wc-endpoint, #video-title')?.click();
      } else if (platform === 'yandex') {
        const items = document.querySelectorAll('.d-track, [data-test-id="track-item"]');
        const el = items[msg.value];
        if (el) el.querySelector('button, .d-track__title')?.click();
      }
    }
  });

  extractState();
  setInterval(extractState, 1000);
})();
