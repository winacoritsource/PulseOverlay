const api = typeof browser !== 'undefined' ? browser : chrome;

const ORIGINS = [
  '*://music.youtube.com/*',
  '*://*.youtube.com/*',
  '*://music.yandex.ru/*',
  '*://music.yandex.com/*',
  '*://open.spotify.com/*',
  '*://*.vk.com/*',
  '*://*.vk.ru/*',
  '*://soundcloud.com/*',
  'http://127.0.0.1/*'
];

async function refresh() {
  const dot = document.getElementById('dot');
  const statusText = document.getElementById('statusText');
  const trackText = document.getElementById('trackText');
  const btnGrant = document.getElementById('btnGrant');

  try {
    const hasPerms = await api.permissions.contains({ origins: ORIGINS });
    btnGrant.style.display = hasPerms ? 'none' : 'block';
  } catch {}

  try {
    const res = await api.runtime.sendMessage({ type: 'popupGetStatus' });
    if (res && res.connected) {
      dot.classList.add('ok');
      statusText.textContent = `Подключено к PulseOverlay (${res.transport})`;
    } else {
      dot.classList.remove('ok');
      statusText.textContent = 'Нет связи с PulseOverlay.exe (запустите оверлей)';
    }

    if (res && res.lastTrack && res.lastTrack.title) {
      trackText.textContent = `${res.lastTrack.platformLabel}: ${res.lastTrack.title}`;
    } else {
      trackText.textContent = 'Откройте YouTube, YouTube Music или Яндекс Музыку';
    }
  } catch {
    dot.classList.remove('ok');
    statusText.textContent = 'Ошибка опроса фона расширения';
  }
}

document.getElementById('btnGrant').addEventListener('click', async () => {
  try {
    await api.permissions.request({ origins: ORIGINS });
    await api.runtime.sendMessage({ type: 'popupRescan' });
    refresh();
  } catch {}
});

document.getElementById('btnRescan').addEventListener('click', async () => {
  await api.runtime.sendMessage({ type: 'popupRescan' });
  setTimeout(refresh, 350);
});

refresh();
