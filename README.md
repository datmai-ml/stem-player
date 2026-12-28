# Stem Player

A Windows app for playing along with songs. It splits any song into six tracks, so you can mute the guitar (or anything else) and play that part yourself.

![Stem Player with the guitar track muted and a section looping](docs/screenshot.png)

## Features

- **Six tracks:** guitar, vocals, drums, bass, piano and other, each with mute, solo and volume
- **Speed from 50% to 150%** without changing the pitch
- **Looping:** drag across a waveform to repeat a section
- **Runs on AMD Radeon GPUs** through ROCm on Windows
- **Private:** splitting and playback happen on your computer

On a Radeon RX 7900 XT, a 4:17 song splits in about 22 seconds.

## Keyboard shortcuts

| Key | Action |
| --- | --- |
| Space | Play or pause |
| 1 to 6 | Mute or unmute a track |
| `[` and `]` | Slower or faster |
| L | Clear the loop |

## How it works

| File | What it does |
| --- | --- |
| `launcher.cs` | The small `.exe` that starts the app without a console |
| `main.py` | Opens the window (pywebview and WebView2) |
| `server.py` | Decodes songs with ffmpeg, runs the split queue and serves the page |
| `roformer.py` | The BS-RoFormer network in PyTorch, inference only |
| `index.html` | The mixer |
| `player-worklet.js` | Mixes the tracks and changes speed in real time |

The player mixes the tracks first and then changes the speed of that single mix, so the tracks can't drift apart. Speed changes use WSOLA: short overlapping slices, each lined up with the waveform before it.

## Build it

You need Windows 11, a Radeon RX 7900 series card with a recent AMD driver, [uv](https://docs.astral.sh/uv/) and [ffmpeg](https://ffmpeg.org/). Then run:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This downloads about 2.5 GB (Python, PyTorch with ROCm, and the model) and creates `Stem Player.exe` in a `Stem Player` folder in your user folder.

For another Radeon card, change `device-gfx1100` in `requirements.txt` to match your GPU. Only the RX 7900 XT has been tested.

## Credits

- BS-RoFormer: [paper](https://arxiv.org/abs/2309.02612) and [reference implementation](https://github.com/lucidrains/BS-RoFormer)
- Model: BS-RoFormer SW by jarredou. The build script downloads it from a [mirror](https://huggingface.co/FractalSurfer/BS-RoFormer-SW-6stem). Its author didn't state a license, so it isn't included in this repository.
