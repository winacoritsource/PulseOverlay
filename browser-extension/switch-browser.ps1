param(
  [ValidateSet('firefox', 'chrome')]
  [string]$Target = 'firefox'
)
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
if ($Target -eq 'chrome') {
  Copy-Item (Join-Path $dir 'manifest.chrome.json') (Join-Path $dir 'manifest.json') -Force
  Write-Host 'Switched manifest.json to Chrome/Edge MV3.'
} else {
  $ff = @'
{
  "manifest_version": 3,
  "name": "PulseOverlay Bridge",
  "version": "1.0.1",
  "description": "Подключает вкладки YouTube Music, YouTube, Яндекс Музыки, Spotify, VK и SoundCloud к оверлею PulseOverlay (очереди, плейлисты и субтитры).",
  "icons": {
    "48": "icons/icon48.png",
    "128": "icons/icon128.png"
  },
  "action": {
    "default_popup": "popup.html",
    "default_title": "PulseOverlay Bridge",
    "default_icon": {
      "48": "icons/icon48.png",
      "128": "icons/icon128.png"
    }
  },
  "permissions": ["tabs", "scripting", "alarms"],
  "host_permissions": [
    "*://music.youtube.com/*",
    "*://*.youtube.com/*",
    "*://music.yandex.ru/*",
    "*://music.yandex.com/*",
    "*://open.spotify.com/*",
    "*://*.vk.com/*",
    "*://*.vk.ru/*",
    "*://soundcloud.com/*",
    "http://127.0.0.1/*",
    "http://localhost/*"
  ],
  "content_security_policy": {
    "extension_pages": "script-src 'self'; connect-src 'self' ws://127.0.0.1:* ws://localhost:* http://127.0.0.1:* http://localhost:*;"
  },
  "background": { "scripts": ["background.js"] },
  "content_scripts": [{
    "matches": [
      "*://music.youtube.com/*",
      "*://*.youtube.com/*",
      "*://music.yandex.ru/*",
      "*://music.yandex.com/*",
      "*://open.spotify.com/*",
      "*://*.vk.com/*",
      "*://*.vk.ru/*",
      "*://soundcloud.com/*"
    ],
    "js": ["content.js"],
    "run_at": "document_idle"
  }],
  "browser_specific_settings": {
    "gecko": {
      "id": "pulseoverlay@local.bridge",
      "strict_min_version": "115.0"
    }
  }
}
'@
  Set-Content -Path (Join-Path $dir 'manifest.json') -Value $ff -Encoding UTF8
  Write-Host 'Switched manifest.json to Firefox MV3.'
}
