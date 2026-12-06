# Video Splitter

A Windows app that splits a rendered video into its individual shots. It assumes hard cuts between shots, with no transitions.

## Using it

1. **Video file**: click *Browse…* or drag a video onto the window. Detection starts automatically.
2. **Output folder**: defaults to `<video name>_clips` next to the video. Change it with *Browse…*, or drop a folder onto the window.
3. Check the clip list, adjust the options if needed, and click **Split Video**.

Options (changes update the clip list instantly, without re-scanning):

| Option | Effect |
|---|---|
| Scene-change threshold (default 0.25) | How different consecutive frames must be to count as a cut. Lower it if cuts are missed; raise it if a shot is split in two. |
| Minimum clip length | Cuts closer together than this are merged, which absorbs camera flashes. |
| Skip black clips (on by default) | Stretches of pure black between shots, such as gaps in the editing timeline, are not exported. |
| Always re-encode to MP4 | Re-encodes every clip, so they all come out as MP4 with the same encoding settings. |

Cuts into and out of black are always detected, even when a dark shot's scene-change score is low.

## Lossless vs. re-encoded

Each clip is handled on its own:

- **Lossless copy** happens when the clip starts on a keyframe and ends where the next keyframe begins. The streams are copied bit-for-bit into the source's container (`.mp4`, `.mov`, `.mkv`…). This is fast and loses nothing. Intra-frame formats such as ProRes and DNxHR qualify for every clip. H.264 or H.265 renders qualify when the encoder put a keyframe at each cut (x264's default scene-cut detection does this).
- **Re-encode** handles every other clip. Stream copying from a cut that isn't a keyframe would corrupt or shift the start of the clip, so these clips are re-encoded frame-accurately to H.264 (x264, CRF 16, preset slow, yuv420p) with AAC 320 kb/s audio, in `.mp4` with fast-start.

Output files are named `<video>_001.ext`, `<video>_002.ext`, … numbered consecutively over the exported clips.

## Requirements

- Windows 10/11 with the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (not needed for a self-contained build)
- FFmpeg (`ffmpeg.exe` and `ffprobe.exe`). The app looks in its own folder (including `ffmpeg\` and `ffmpeg\bin\`) and then on `PATH`. To install: `winget install Gyan.FFmpeg`

## Building

```powershell
dotnet build VideoSplitter.slnx -c Release
# run
dotnet run --project src\VideoSplitter.App
# standalone single-file exe (includes .NET; ~62 MB) -> publish\VideoSplitter.exe
dotnet publish src\VideoSplitter.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
```

To distribute the app without requiring an FFmpeg install, copy `ffmpeg.exe` and `ffprobe.exe` next to `VideoSplitter.exe`.

## How it works

1. **Probe** (ffprobe): streams, frame rate, time base.
2. **Frame index** (ffprobe packet scan, no decoding): the timestamp and keyframe flag of every frame.
3. **Detection** (one ffmpeg decode pass on a 480 px downscale): `select='gt(scene,…)'` records every scene-change candidate with its score, and `blackdetect` records black stretches. Each candidate is snapped to its exact frame.
4. **Planning**: candidates above the threshold plus black boundaries become cuts. Each clip is then marked lossless or re-encode.
5. **Export**: lossless clips come from a single stream-copy pass of the segment muxer, split by frame number. Re-encoded clips use an accurate `-ss`/`-t` per clip, offset by a fraction of a frame so frames aren't lost to rounding. If a lossless split can't be verified, that clip automatically falls back to re-encoding.

Project layout:

- `src/VideoSplitter.Core`: analysis, planning and export (no UI dependencies)
- `src/VideoSplitter.App`: the WPF front end
- `tools/make_icon.ps1`: regenerates `src/VideoSplitter.App/Assets/app.ico`, drawn at every size from 16 to 256 px: `.\tools\make_icon.ps1 -OutIco src\VideoSplitter.App\Assets\app.ico -PreviewPng icon-preview.png`

## License

[MIT](LICENSE)
