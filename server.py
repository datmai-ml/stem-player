"""Stem Player: splits songs into stems with BS-RoFormer and serves the player page.

Everything runs on this computer. main.py starts this and opens the window.
"""
import json
import queue
import re
import shutil
import subprocess
import sys
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

import sample
import youtube

ROOT = Path(__file__).resolve().parent
LIBRARY = Path.home() / "Music" / "Stem Player"
SAMPLES = LIBRARY / "Samples"
MODEL = ROOT / "models" / "BS-Rofo-SW-Fixed.ckpt"
PORT = 8765
URL = f"http://127.0.0.1:{PORT}/"
RATE = 44100
MAX_UPLOAD = 1024 * 1024 * 1024
ID = re.compile(r"[0-9a-f]{12}")
PAGES = {
    "/": ("index.html", "text/html; charset=utf-8"),
    "/player-worklet.js": ("player-worklet.js", "text/javascript; charset=utf-8"),
}

samples = {}  # (song id, track) -> the clip saved last
songs = {}  # id -> song info, shown to the page as is
lock = threading.Lock()
jobs = queue.Queue()
show_window = None  # set by main.py, called when the app is opened a second time


def update(song_id, **values):
    with lock:
        if song_id in songs:
            songs[song_id].update(values)


def load_library():
    LIBRARY.mkdir(parents=True, exist_ok=True)
    for folder in LIBRARY.iterdir():
        if not (folder.is_dir() and ID.fullmatch(folder.name)):
            continue
        try:
            info = json.loads((folder / "song.json").read_text("utf-8"))
            songs[folder.name] = {**info, "id": folder.name, "status": "ready"}
        except (OSError, ValueError):
            shutil.rmtree(folder, ignore_errors=True)  # split never finished


def decode(path):
    import imageio_ffmpeg
    import numpy as np

    result = subprocess.run(
        [imageio_ffmpeg.get_ffmpeg_exe(), "-v", "error", "-nostdin", "-i", str(path), "-map", "0:a:0",
         "-f", "f32le", "-ac", "2", "-ar", str(RATE), "-"],
        capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW,
    )
    if result.returncode or not result.stdout:
        raise ValueError("Couldn't read audio from this file. Try an MP3, WAV, FLAC or M4A.")
    return np.frombuffer(result.stdout, dtype=np.float32).reshape(-1, 2).T.copy()


_model = None


def run_model(mix, song_id):
    """Splits on the graphics card. The CPU would need hours, so it isn't used."""
    import roformer
    import torch

    try:
        # Half precision is faster and sounds the same, but some cards, such as the
        # GTX 16 series, can return invalid numbers. Those get a second try in full.
        for half in (True, False):
            with torch.autocast("cuda", torch.float16, enabled=half):
                stems = roformer.separate(
                    _model, mix, "cuda", lambda done: update(song_id, progress=done))
            if all(stem.isfinite().all() for stem in stems.values()):
                return stems
            print(f"Invalid numbers with half precision {half}", flush=True)
        raise RuntimeError("the result contained invalid numbers")
    except RuntimeError as error:
        print(f"Graphics card error: {error}", flush=True)
        raise ValueError("The graphics card couldn't finish this song. Close other programs "
                         "that use it, such as games, then add the song again.") from error
    finally:
        torch.cuda.empty_cache()  # leave video memory to other programs


def separate(song_id):
    global _model
    folder = LIBRARY / song_id
    source = folder / "source"
    video = songs[song_id].get("video")
    if video:
        update(song_id, status="working", stage="Downloading", progress=0)
        try:
            youtube.download(video, folder, lambda done: update(song_id, progress=done))
        except youtube.Failed as error:
            raise ValueError(f"Couldn't download this song: {error}") from error
    started = time.time()
    update(song_id, status="working", stage="Reading the file", progress=0)

    import soundfile  # these take a few seconds the first time
    import torch
    import roformer

    wav = torch.from_numpy(decode(source))

    if not torch.cuda.is_available():  # ROCm cards also go by "cuda" in PyTorch
        raise ValueError("No supported graphics card was found. Update your "
                         "NVIDIA or AMD driver, restart the computer and try again.")
    if _model is None:
        update(song_id, stage="Loading the splitter")
        _model = roformer.load(MODEL)

    device = torch.cuda.get_device_name(0)
    update(song_id, stage="Splitting", device=device)
    stems = run_model(wav, song_id)

    # One shared gain keeps the stems in balance and stops any of them clipping.
    scale = max(1.0, max(stem.abs().max().item() for stem in stems.values()) / 0.99)

    update(song_id, stage="Saving", progress=1)
    for name, stem in stems.items():
        soundfile.write(folder / f"{name}.flac", (stem / scale).numpy().T, RATE, subtype="PCM_16")
    info = {
        "title": songs[song_id]["title"],
        "added": songs[song_id]["added"],
        "duration": wav.shape[1] / RATE,
        "stems": list(stems),
        "device": device,
        "seconds": round(time.time() - started, 1),
    }
    (folder / "song.json").write_text(json.dumps(info, ensure_ascii=False), "utf-8")
    source.unlink(missing_ok=True)
    update(song_id, **info, status="ready")


def worker():
    while True:
        song_id = jobs.get()
        if song_id not in songs:
            continue  # removed while waiting
        try:
            separate(song_id)
            print("Split finished:", songs[song_id]["seconds"], "s on", songs[song_id]["device"], flush=True)
        except Exception as error:
            print(f"Split failed: {error!r}", file=sys.stderr, flush=True)
            shutil.rmtree(LIBRARY / song_id, ignore_errors=True)
            message = str(error) if isinstance(error, ValueError) else f"Split failed: {error}"
            update(song_id, status="error", error=message)


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def allowed(self):
        """Only answer our own page, not other websites open in the browser."""
        hosts = {f"localhost:{PORT}", f"127.0.0.1:{PORT}"}
        origin = self.headers.get("Origin")
        if self.headers.get("Host") in hosts and (
                origin is None or urlparse(origin).netloc in hosts):
            return True
        self.close_connection = True
        self.reply({"error": "Not allowed"}, 403)
        return False

    def reply(self, data, code=200):
        body = json.dumps(data).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def send_file(self, path, kind, cache):
        try:
            file = path.open("rb")
        except OSError:
            return self.reply({"error": "Not found"}, 404)
        with file:
            self.send_response(200)
            self.send_header("Content-Type", kind)
            self.send_header("Cache-Control", cache)
            self.send_header("Content-Length", str(path.stat().st_size))
            self.end_headers()
            shutil.copyfileobj(file, self.wfile)

    def do_GET(self):
        if not self.allowed():
            return
        path = urlparse(self.path).path
        if path in PAGES:
            name, kind = PAGES[path]
            return self.send_file(ROOT / name, kind, "no-cache")
        if path == "/api/songs":
            with lock:
                items = [dict(s) for s in songs.values()]
            return self.reply(sorted(items, key=lambda s: -s["added"]))
        if path == "/api/search":
            query = parse_qs(urlparse(self.path).query)
            text = query.get("q", [""])[0].strip()[:200]
            search = youtube.search_videos if query.get("kind") == ["videos"] else youtube.search_songs
            try:
                return self.reply(search(text) if text else [])
            except (youtube.Failed, ValueError) as error:
                return self.reply({"error": f"Search didn't work: {error}"}, 502)
        match = re.fullmatch(r"/stems/([0-9a-f]{12})/([a-z]+)\.flac", path)
        if match:
            return self.send_file(
                LIBRARY / match[1] / f"{match[2]}.flac", "audio/flac", "max-age=86400")
        match = re.fullmatch(r"/samples/([0-9a-f]{12})/([a-z]+)\.wav", path)
        if match and match.groups() in samples:
            return self.send_file(samples[match.groups()], "audio/wav", "no-store")
        self.reply({"error": "Not found"}, 404)

    def do_POST(self):
        if not self.allowed():
            return
        url = urlparse(self.path)
        if url.path == "/api/show":
            if show_window:
                show_window()
            return self.reply({"app": "Stem Player"})
        size = int(self.headers.get("Content-Length") or 0)
        if url.path == "/api/import":
            return self.import_video(size)
        if url.path in ("/api/sample", "/api/sample/show"):
            return self.sample(size, show=url.path.endswith("show"))
        if url.path != "/api/songs" or not 0 < size <= MAX_UPLOAD:
            self.close_connection = True
            return self.reply({"error": "That file is empty or larger than 1 GB."}, 400)
        name = parse_qs(url.query).get("name", ["Untitled"])[0]
        song_id = uuid.uuid4().hex[:12]
        folder = LIBRARY / song_id
        folder.mkdir(parents=True)
        left = size
        with (folder / "source").open("wb") as file:
            while left:
                block = self.rfile.read(min(left, 1 << 20))
                if not block:
                    break
                file.write(block)
                left -= len(block)
        if left:
            shutil.rmtree(folder, ignore_errors=True)
            return
        self.add(song_id, Path(name).stem)

    def read_json(self, size):
        return json.loads(self.rfile.read(min(size, 10000)))

    def sample(self, size, show):
        try:
            wanted = self.read_json(size)
            key = song_id, track = str(wanted["id"]), str(wanted["stem"])
            loop = [float(second) for second in wanted.get("loop") or []] or [None, None]
            start, end = loop
            side = wanted.get("side", "both")
            if side not in ("both", "left", "right"):
                raise ValueError(side)
            song = songs[song_id]
            if track not in song.get("stems", ()):
                raise KeyError(track)
        except (ValueError, KeyError, TypeError, AttributeError):
            return self.reply({"error": "That track doesn't exist."}, 400)
        if show:
            if key not in samples or not samples[key].exists():
                return self.reply({"error": "The clip was moved or deleted. Save it again."}, 404)
            subprocess.Popen(f'explorer.exe /select,"{samples[key]}"')
            return self.reply({"ok": True})
        try:
            import imageio_ffmpeg

            path, start, end = sample.cut(
                LIBRARY / song_id / f"{track}.flac", SAMPLES, f"{song['title']} - {track}" + (f" {side}" if side != "both" else ""),
                imageio_ffmpeg.get_ffmpeg_exe(), start, end, side)
        except (ValueError, OSError, RuntimeError) as error:
            return self.reply({"error": str(error)}, 400)
        samples[key] = path
        self.reply({"file": path.name, "start": start, "end": end})

    def import_video(self, size):
        try:
            wanted = self.read_json(size)
            video, title = str(wanted["id"]), str(wanted["title"])[:200]
        except (ValueError, KeyError, TypeError):
            video = title = ""
        if not youtube.VIDEO.fullmatch(video):
            return self.reply({"error": "That isn't a song from the search."}, 400)
        song_id = uuid.uuid4().hex[:12]
        (LIBRARY / song_id).mkdir(parents=True)
        self.add(song_id, title, video=video)

    def add(self, song_id, title, **extra):
        with lock:
            songs[song_id] = {
                "id": song_id, "title": title or "Untitled",
                "added": time.time(), "status": "queued", "progress": 0, **extra,
            }
        jobs.put(song_id)
        self.reply({"id": song_id})

    def do_DELETE(self):
        if not self.allowed():
            return
        match = re.fullmatch(r"/api/songs/([0-9a-f]{12})", self.path)
        with lock:
            song = songs.get(match[1]) if match else None
            if song and song["status"] == "working":
                return self.reply({"error": "This song is still being split."}, 409)
            if song:
                del songs[match[1]]
        if not song:
            return self.reply({"error": "Not found"}, 404)
        shutil.rmtree(LIBRARY / match[1], ignore_errors=True)
        self.reply({"ok": True})


class Server(ThreadingHTTPServer):
    allow_reuse_address = False  # on Windows, reuse would let two copies share the port
    daemon_threads = True


def start():
    """Starts serving in the background. Raises OSError if the port is taken."""
    server = Server(("127.0.0.1", PORT), Handler)
    load_library()
    threading.Thread(target=worker, daemon=True).start()
    threading.Thread(target=server.serve_forever, daemon=True).start()


if __name__ == "__main__":  # server only, for development
    start()
    threading.Event().wait()
