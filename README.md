# Detectarr

A Jellyfin plugin that looks for things you would rather be warned about (spiders, snakes, needles, or anything
you can describe in words) and adds a forced ASS subtitle track with a warning icon:

- **Yellow**, counting down to the moment the trigger appears.
- **Red**, counting down to the moment it is gone. If the trigger leaves the screen briefly and comes back, the icon
  stays red and counts to the final disappearance.

Several triggers at once are stacked. Everything runs on your server; no video leaves it.

**It will miss things.** The detector judges sampled still frames, and small, dark, blurred or partly hidden triggers
can go unnoticed. Do not rely on it where a miss would be harmful.

## Install

Needs Jellyfin 12 on Linux (glibc, x64/arm64), Windows (x64/arm64) or macOS (Apple silicon).
Only Linux x64 with Jellyfin 12.4 has been tested.

1. Build the package with the .NET 10 SDK: `./build.sh`
2. Unpack `dist/detectarr_<version>.zip` into the `plugins` folder of the Jellyfin data directory and restart Jellyfin.
3. Set up the triggers in Dashboard > Plugins > Detectarr.
4. Run **Scan videos for triggers** in Dashboard > Scheduled Tasks. Add a schedule there to cover new videos.

The first run downloads the detection model (about 600 MB) into Jellyfin's data directory.

## Tuning

| Setting | Effect |
| --- | --- |
| Descriptions | What to look for, worded like photo captions. Several different ones work better than one. |
| Look-alikes | Harmless things that cause false alarms. The most effective cure for them. |
| Threshold | Raise for fewer false alarms, lower for fewer misses. |
| Off-screen gaps | The longest absence that still counts as one appearance (10 s). |
| Matching frames needed | 2 by default. 1 also catches flashes of under a second. |
| Detail: Fine | Adds zoomed-in views to find smaller objects; about four times slower. |

Scores are cached, so changing thresholds, timings or appearance takes effect on the next run without scanning again.
Changing descriptions, look-alikes, frame rate or detail does scan again.

## Good to know

- **Jellyfin shows one subtitle track at a time.** While the indicator is on, dialogue subtitles are off, and the other way round.
- Whether the track starts by itself depends on each user's subtitle mode. *Default* and *Only Forced* select it;
  *None* never does, and *Always* prefers normal subtitles.
- Clients that cannot draw ASS need the server to burn it in, which means transcoding.
- Tracks are saved as `<video>.Detectarr[.default].forced.ass` next to the video, or in Jellyfin's metadata folder if the
  library is read-only or set not to store subtitles with media. Uninstalling the plugin does not delete them.
- Disc images and disc folders are skipped.

## How it works

ffmpeg samples 2 frames per second. Each frame is cut into overlapping squares, which
[CLIP](https://github.com/openai/CLIP) (ViT-B/32, on the CPU through ONNX Runtime) compares with the trigger
descriptions, the look-alikes and a set of ordinary scenes. `TriggerTimeline` turns the scores into appearances: a frame
has to reach the threshold to start one, weaker frames can continue it, short gaps are bridged, and isolated hits are
dropped. Start and end are padded by one sample, so warnings are early rather than late. `AssWriter` draws the result.

Run the tests with `dotnet test`.
