"""Finds songs on YouTube Music and downloads their audio with yt-dlp."""
import json
import re
import subprocess
import sys
import threading
import time
from pathlib import Path

VIDEO = re.compile(r"[\w-]{11}", re.ASCII)
MAX_SECONDS = 30 * 60
PYTHON = str(Path(sys.executable).with_name("python.exe"))  # pythonw can't pass on output

_updating = threading.Lock()
_updated = float("-inf")


class Failed(Exception):
    pass


def _yt_dlp(*args):
    import deno

    return ["-m", "yt_dlp", "--ignore-config", "--no-warnings", "--socket-timeout", "20",
            "--js-runtimes", f"deno:{deno.find_deno_bin()}", *args]


def _run(args, on_line=lambda line: None):
    """Runs Python in its own process, so updated libraries are used right away."""
    process = subprocess.Popen(
        [PYTHON, "-E", "-s", "-X", "utf8", *args],
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        encoding="utf-8", errors="replace", creationflags=subprocess.CREATE_NO_WINDOW)
    errors = []
    reader = threading.Thread(target=lambda: errors.extend(process.stderr), daemon=True)
    reader.start()
    lines = []
    for line in process.stdout:
        lines.append(line)
        on_line(line)
    code = process.wait()
    reader.join()
    if code:
        print("YouTube:", "".join(errors).strip(), flush=True)
        reason = next((e for e in reversed(errors) if e.startswith("ERROR:")),
                      errors[-1] if errors else "unknown problem")
        raise Failed(re.sub(r"^ERROR:\s*(\[[^\]]+\]\s*)?([\w-]{11}: )?", "", reason).strip())
    return "".join(lines)


def _update():
    """YouTube changes often, which breaks older versions. Tries at most every 6 hours."""
    global _updated
    with _updating:
        if time.monotonic() - _updated < 6 * 3600:
            return False
        _updated = time.monotonic()
        result = subprocess.run(
            [PYTHON, "-E", "-s", "-m", "pip", "install", "--upgrade", "--break-system-packages",
             "--no-input", "--disable-pip-version-check", "yt-dlp[default]", "ytmusicapi"],
            stdin=subprocess.DEVNULL, capture_output=True, text=True, errors="replace",
            creationflags=subprocess.CREATE_NO_WINDOW)
        print("Updated the YouTube libraries:", (result.stdout + result.stderr).strip()[-300:], flush=True)
        return result.returncode == 0


def _run_or_update(args, on_line=lambda line: None):
    try:
        return _run(args, on_line)
    except Failed:
        if not _update():
            raise
        return _run(args, on_line)


def search_songs(text):
    """Official album audio from YouTube Music, so no music videos."""
    results = []
    for song in json.loads(_run_or_update([__file__, text])):
        seconds = song.get("duration_seconds")
        if not VIDEO.fullmatch(song.get("videoId") or "") or not seconds or seconds > MAX_SECONDS:
            continue
        title, album = song.get("title") or "Untitled", (song.get("album") or {}).get("name")
        artists = ", ".join(a["name"] for a in song.get("artists") or [])
        results.append({"id": song["videoId"], "title": title, "duration": seconds,
                        "by": " · ".join(filter(None, (artists, album))),
                        "save_as": f"{artists} - {title}" if artists else title})
    return results[:8]


def search_videos(text):
    found = json.loads(_run_or_update(_yt_dlp(
        "--flat-playlist", "--dump-single-json", "--", f"ytsearch12:{text}")))
    results = []
    for entry in found.get("entries") or []:
        seconds = entry.get("duration")
        if not VIDEO.fullmatch(entry.get("id") or "") or not seconds or seconds > MAX_SECONDS:
            continue  # channels, live streams and hour-long mixes
        title = entry.get("title") or "Untitled"
        results.append({"id": entry["id"], "title": title, "duration": seconds,
                        "by": entry.get("channel") or "", "save_as": title})
    return results[:8]


def download(video, folder, progress):
    """Saves the best audio as folder/source, without converting it."""
    def on_line(line):
        done, _, total = line.strip().partition("/")
        try:
            progress(min(1, float(done) / float(total)))
        except ValueError:
            pass  # the size isn't known

    _run_or_update(_yt_dlp(
        "--format", "bestaudio/best", "--no-playlist", "--fixup", "never", "--force-overwrites",
         "--match-filters", f"duration<={MAX_SECONDS}", "--paths", str(folder), "--output", "source",
         "--quiet", "--progress", "--newline", "--progress-template",
         "download:%(progress.downloaded_bytes)s/%(progress.total_bytes,progress.total_bytes_estimate)s",
         "--", f"https://www.youtube.com/watch?v={video}"), on_line)
    if not (folder / "source").exists():
        raise Failed("no audio was downloaded")


if __name__ == "__main__":  # started by search_songs
    from ytmusicapi import YTMusic

    print(json.dumps(YTMusic().search(sys.argv[1], filter="songs", limit=20)))
