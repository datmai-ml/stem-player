# Stem Player

A Windows app for playing along with songs. It splits any song into six tracks, so you can mute the guitar (or anything else) and play that part yourself.

![Stem Player with the guitar track muted and a section looping](docs/screenshot.png)

## Install

1. Download **Stem-Player-Setup.exe** from the [latest release](https://github.com/datmai-ml/stem-player/releases/latest).
2. Open it and click **Install**. It finds your graphics card and downloads what that card needs, which is several GB.

Windows may say it protected your PC, because the installer isn't signed. Click **More info**, then **Run anyway**.

You need Windows 10 or 11 (64-bit), 9 GB of free space, an up-to-date graphics driver and one of these cards:

| Card | Status |
| --- | --- |
| Radeon RX 7900 XT | Tested |
| Other Radeon RX 6000, 7000 and 9000 cards | Should work, not tested |
| NVIDIA GeForce GTX 900 and newer, all RTX cards | Should work, not tested on a real card yet |

The install folder can only use English letters. Setup picks a suitable one for you.

To remove it, use **Settings > Apps** in Windows. Your split songs stay in `Music\Stem Player`.

## Features

- **Song search:** find the album version of a song on YouTube Music and split it in one click, or add your own file
- **Six tracks:** guitar, vocals, drums, bass, piano and other, each with mute, solo and volume
- **Speed from 50% to 150%** without changing the pitch
- **Two guitars:** play only the left or right side of the guitar track, where many recordings keep separate parts
- **Tone samples:** save a short clip of any track as a WAV, ready for [TONE3000](https://www.tone3000.com/)'s Search by Audio
- **Looping:** drag across a waveform to repeat a section
- **Runs on your graphics card**, NVIDIA (CUDA) or AMD Radeon (ROCm)
- **Private:** splitting and playback happen on your computer. Only searches and their downloads go to YouTube

On a Radeon RX 7900 XT, a 4:17 song splits in about 22 seconds.

YouTube audio is compressed, so a FLAC or CD copy you own splits more cleanly. Downloading may go against YouTube's terms, so only use it for songs you have the right to download.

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
| `installer.cs` | The setup program: detects the graphics card and downloads the right PyTorch build and the model |
| `launcher.cs` | The small `.exe` that starts the app without a console |
| `main.py` | Opens the window (pywebview and WebView2) |
| `server.py` | Decodes songs with ffmpeg, runs the split queue and serves the page |
| `youtube.py` | Searches YouTube Music, downloads audio with yt-dlp, and updates both libraries when they stop working |
| `sample.py` | Cuts a clip of one track, from the loop or from the part where it plays the most |
| `roformer.py` | The BS-RoFormer network in PyTorch, inference only |
| `index.html` | The mixer |
| `player-worklet.js` | Mixes the tracks and changes speed in real time |

The player mixes the tracks first and then changes the speed of that single mix, so the tracks can't drift apart. Speed changes use WSOLA: short overlapping slices, each lined up with the waveform before it.

## Build the installer

You only need Windows 10 or 11, because the C# compiler comes with it:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This creates `dist\Stem-Player-Setup.exe`. The app's files are embedded in it. Everything else is downloaded when someone runs it.

## Credits

- BS-RoFormer: [paper](https://arxiv.org/abs/2309.02612) and [reference implementation](https://github.com/lucidrains/BS-RoFormer)
- Model: BS-RoFormer SW by jarredou. The installer downloads it from a [mirror](https://huggingface.co/FractalSurfer/BS-RoFormer-SW-6stem). Its author didn't state a license, so it isn't included in this repository.
- Search and downloads: [ytmusicapi](https://github.com/sigma67/ytmusicapi) and [yt-dlp](https://github.com/yt-dlp/yt-dlp) with [Deno](https://deno.com/)
