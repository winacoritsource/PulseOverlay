"""Standalone Shazam recognition helper invoked by PulseOverlay."""

import asyncio
import json
import sys
from pathlib import Path


async def recognize_file(wav_path: str, lang: str = "ru") -> dict:
    from shazamio import Shazam

    is_en = lang == "en"
    p = Path(wav_path)
    if not p.is_file() or p.stat().st_size < 1024:
        return {
            "ok": False,
            "error": "Audio sample is empty or too quiet" if is_en else "Аудиофрагмент пуст или слишком тихий",
        }

    shazam = Shazam()
    out = await shazam.recognize(str(p))
    track = out.get("track") if isinstance(out, dict) else None
    if not track:
        return {
            "ok": False,
            "error": (
                "Track not recognized — make sure music is playing"
                if is_en
                else "Трек не распознан — убедитесь, что играет музыка"
            ),
        }

    images = track.get("images") or {}
    cover = images.get("coverarthq") or images.get("coverart") or ""
    genres = ((track.get("genres") or {}).get("primary")) or ""
    album = ""
    for sec in track.get("sections") or []:
        if sec.get("type") == "SONG":
            for md in sec.get("metadata") or []:
                if (md.get("title") or "").lower() in ("album", "альбом"):
                    album = md.get("text") or ""
                    break

    return {
        "ok": True,
        "title": track.get("title") or "",
        "artist": track.get("subtitle") or "",
        "album": album,
        "coverUrl": cover,
        "shazamUrl": track.get("url") or "",
        "genre": genres,
    }


def main() -> None:
    if hasattr(sys.stdout, "reconfigure"):
        try:
            sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
    if len(sys.argv) < 2:
        print(json.dumps({"ok": False, "error": "missing wav path"}, ensure_ascii=True))
        sys.exit(1)
    lang = "ru"
    if "--lang" in sys.argv:
        idx = sys.argv.index("--lang")
        if idx + 1 < len(sys.argv) and sys.argv[idx + 1].lower().startswith("en"):
            lang = "en"
    try:
        res = asyncio.run(recognize_file(sys.argv[1], lang))
    except Exception as exc:
        res = {"ok": False, "error": str(exc)}
    print(json.dumps(res, ensure_ascii=True))


if __name__ == "__main__":
    main()
