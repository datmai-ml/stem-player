"""Cuts a short clip out of one track, for tone searches such as TONE3000's Search by Audio."""
import re
import subprocess

SECONDS = 20
SHORTEST, LONGEST = 2, 30  # what TONE3000 accepts


def busiest(sound, rate, seconds=SECONDS):
    """Finds where the instrument plays the most, and returns the start in seconds."""
    import numpy as np

    frame = rate // 2
    count = len(sound) // frame
    window = int(seconds * 2)
    if count <= window:
        return 0.0
    level = np.sqrt((sound[:count * frame].reshape(count, frame) ** 2).mean(1))
    # In decibels with a floor, so steady playing beats one loud hit between pauses.
    level = 20 * np.log10(np.maximum(level / max(level.max(), 1e-9), 0.01))
    total = np.convolve(level, np.ones(window), "valid")
    return int(total.argmax()) / 2


def cut(track, folder, name, ffmpeg, start=None, end=None, side="both"):
    """Saves a mono 48 kHz, 24-bit WAV and returns (path, start, end)."""
    import numpy as np
    import soundfile

    sound, rate = soundfile.read(track, dtype="float32", always_2d=True)
    # Two guitars are often on opposite sides, so one side can be one guitar.
    sound = sound.mean(1) if side == "both" else sound[:, 0 if side == "left" else -1]
    length = len(sound) / rate
    if start is None:
        start = busiest(sound, rate)
        end = start + SECONDS
    start = max(0.0, start)
    end = min(end, start + LONGEST, length)
    if end - start < SHORTEST:
        raise ValueError(f"The loop is too short. Drag across at least {SHORTEST} seconds.")
    clip = sound[int(start * rate):int(end * rate)]
    peak = float(np.abs(clip).max())
    if peak < 0.003:
        raise ValueError("This track is silent there. Pick another part or track.")
    clip = clip * (0.89 / peak)  # a healthy level, whatever the track's volume was

    folder.mkdir(parents=True, exist_ok=True)
    name = re.sub(r'[<>:"/\\|?*\x00-\x1f]', "_", name)
    path = folder / f"{name[:120].strip(' .')} {int(start) // 60}m{int(start) % 60:02}s.wav"
    result = subprocess.run(
        [ffmpeg, "-v", "error", "-y", "-f", "f32le", "-ar", str(rate), "-ac", "1", "-i", "-",
         "-ar", "48000", "-c:a", "pcm_s24le", str(path)],
        input=clip.tobytes(), capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)
    if result.returncode:
        raise ValueError("The clip couldn't be saved. " + result.stderr.decode(errors="replace").strip()[-200:])
    return path, start, end
