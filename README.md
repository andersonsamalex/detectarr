# Detectarr

A Jellyfin plugin that looks for things you would rather be warned about (spiders, snakes, needles, or anything
you can describe in words) and adds a forced ASS subtitle track with a small countdown box in
the top right corner:

- **Yellow**, counting down to the moment the trigger appears.
- **Red**, counting down to the moment it is gone. If the trigger leaves the screen briefly and comes back, the box
  stays red and counts to the final disappearance.

The box never says what the trigger is. Several triggers at once are stacked. Everything runs on your server; no video
leaves it. Only if you enable [community data](#community-data), the TMDB or IMDb numbers of your films and shows are
looked up online.

**It will miss things.** The detector judges sampled still frames, and small, dark, blurred or partly hidden triggers
can go unnoticed. Do not rely on it where a miss would be harmful.

## Install

Needs Jellyfin 12 on Linux (glibc, x64/arm64), Windows (x64/arm64) or macOS (Apple silicon).
Only Linux x64 with Jellyfin 12.4 has been tested.

1. In Dashboard > Plugins, open the repository settings and add this one:

   ```
   https://github.com/andersonsamalex/detectarr/releases/latest/download/manifest.json
   ```

2. Install **Detectarr** from the catalogue and restart Jellyfin.
3. Set up the triggers in Dashboard > Plugins > Detectarr.
4. Run **Scan videos for triggers** in Dashboard > Scheduled Tasks. Add a schedule there to cover new videos.

The first run downloads the detection model (about 600 MB) into Jellyfin's data directory.

## Community data

Viewers vote on [DoesTheDogDie.com](https://www.doesthedogdie.com) whether a film or show contains a trigger. With an API
key of your own (free for non-commercial use, on your profile page there) in the settings, the scan uses these votes:

- A trigger counts as ruled out with at least 5 "no" votes and at most one "yes" for every 20 of them. It is then not
  looked for, and a video is not scanned at all if this is true for all of your triggers.
- Everything else is scanned as usual: titles that are not listed, have few votes, or contain a trigger.
- The times that viewers report are rare and incomplete, so they do not replace the scan. In quick mode they get a closer
  look, and the indicator still follows what the detector sees.
- Votes on a show do not say which episode they are about, so one trigger anywhere means that all episodes are scanned.

Link each trigger to a topic in the settings; the built-in ones already are. Films and shows need a TMDB or IMDb number in
their metadata. Results are kept for up to 30 days and deleted on the next run after the key is removed. The key is stored
in the plugin's settings file on your server.

Powered by [DoesTheDogDie.com](https://www.doesthedogdie.com). This project is not affiliated with it.

## Tuning

| Setting | Effect |
| --- | --- |
| Descriptions | What to look for, worded like photo captions. Several different ones work better than one. |
| Look-alikes | Harmless things that cause false alarms. The most effective cure for them. |
| Threshold | Raise for fewer false alarms, lower for fewer misses. |
| Off-screen gaps | The longest absence that still counts as one appearance (10 s). |
| Matching frames needed | 2 by default. 1 also catches flashes of under a second. |
| Speed: Thorough | Decodes the whole video instead of key frames and suspicious parts. 3 to 4 times slower; can catch things on screen for under 4 seconds that Quick misses. |
| Detail: Fine | Adds zoomed-in views to find smaller objects; about four times slower. |

Scores are cached, so changing thresholds, timings or appearance takes effect on the next run without scanning again.
Changing descriptions, look-alikes, frame rate, speed or detail does scan again.

## Good to know

- **Jellyfin shows one subtitle track at a time**, so videos in another original language get a second track that also
  contains the dialogue subtitles in your language. The one that suits the default audio is preselected. The original
  language comes from the metadata, or else from the default audio track.
- Only text subtitles can be merged. Blu-ray (PGS) and DVD subtitles are images: such videos get the indicator alone, and
  the log says so. Adding an `.srt` file next to the video fixes that on the next run.
- For videos originally in your language nothing is merged, so the indicator takes the place of any other subtitles.
- Whether a track starts by itself depends on each user's subtitle mode. *None* never does, and *Always* prefers normal
  subtitles for videos in the user's own language.
- Clients that cannot draw ASS need the server to burn it in, which means transcoding.
- Tracks are saved as `<video>.Detectarr.*.ass` next to the video, or in Jellyfin's metadata folder if the
  library is read-only or set not to store subtitles with media. Uninstalling the plugin does not delete them.
- Scanning is heavy work for the processor and does not use a graphics card. Allow 1 GB of free memory. Processors without
  AVX2 (Intel before 2013) are several times slower. A scan can be stopped at any time and continues
  from there on the next run. To scan only at night, give the daily schedule of the task a time limit.
- To follow a scan, search the server log for `Detectarr:`. With the Linux packages:
  `journalctl -u jellyfin -f -n 1000 -o cat | grep --line-buffered Detectarr:`
- Disc images and disc folders are skipped.

## How it works

ffmpeg samples 2 frames per second. In the quick mode it first decodes only the key frames, which encoders place at most
cuts, and samples any longer gap between them every 2.5 seconds. Only the parts where a trigger may have come or gone
are then decoded in full. Frames that show the same picture as the one before are not analysed again.

Each frame is cut into overlapping squares, which
[CLIP](https://github.com/openai/CLIP) (ViT-B/32, on the CPU through ONNX Runtime) compares with the trigger
descriptions, the look-alikes and a set of ordinary scenes. `TriggerTimeline` turns the scores into appearances: a frame
has to reach the threshold to start one, weaker frames can continue it, short gaps are bridged, and isolated hits are
dropped. Start and end are padded by one sample, so warnings are early rather than late. `AssWriter` adds the boxes to an
empty script or to the dialogue that `DialogueSelector` picked.

## Development

`dotnet test` runs the tests and `./build.sh` creates the package. To release, raise the version in
`Directory.Build.props`, describe it in `CHANGELOG.md` and push to `main`; the workflow publishes the package and the
updated repository manifest.
