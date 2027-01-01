<p align="center"><img src="images/logo.png" alt="Detectarr logo" width="60"></p>

# Detectarr

A Jellyfin plugin that warns you shortly before something you would rather not see appears on screen, such as spiders,
snakes or needles. It looks for the things you choose in your videos and adds a subtitle track with a small countdown box
in the top right corner:

- **Yellow**, counting down to the moment the trigger appears.
- **Red**, counting down to the moment it is gone. If the trigger leaves the screen briefly and comes back, the box
  stays red and counts to the final disappearance.

The box never says what the trigger is. Several triggers at once are stacked. Your videos never leave your server.

> **It will miss things.** The detector judges single pictures, and small, dark, blurred or partly hidden triggers can go
> unnoticed. Do not rely on it where a miss would be harmful.

**Contents:** [Guide](#guide) · [Choosing triggers](#choosing-triggers) · [DoesTheDogDie.com](#doesthedogdiecom) ·
[Graphics cards](#graphics-cards) · [Tuning](#tuning) · [Troubleshooting](#troubleshooting) ·
[Good to know](#good-to-know) · [How it works](#how-it-works)

## Guide

You need Jellyfin 12 on Linux (glibc, x64 or arm64), Windows (x64 or arm64) or macOS (Apple silicon), with 1 GB of free
memory and 1 GB of disk space. Only Linux x64 with Jellyfin 12.4 has been tested.

1. **Install.** In Dashboard > Plugins, open the repository settings and add this one:

   ```
   https://github.com/andersonsamalex/detectarr/releases/latest/download/manifest.json
   ```

   Then install **Detectarr** from the catalogue and restart Jellyfin.

2. **Get a DoesTheDogDie.com key** (optional, but it can save a lot of scanning). Sign up at
   [DoesTheDogDie.com](https://www.doesthedogdie.com) and copy the API key from your profile page. It is free for
   non-commercial use. In Dashboard > Plugins > Detectarr, paste it and press **Test connection**.

3. **Add triggers.** Press **Add trigger** and choose a topic; the descriptions are filled in. Without a key, write them
   yourself as described [below](#choosing-triggers). Then **Save**.

4. **Start with a small library.** Select one under Libraries, run **Scan videos for triggers** in Dashboard > Scheduled
   Tasks, and check a film you know. The first run downloads the detection model (about 600 MB).

5. **Set a schedule.** Add a daily trigger to the same task, for example at 02:00 with a time limit of 4 hours. A scan
   that is stopped continues from the same point the next time, even in the middle of a film. Runs that you start by hand
   have no time limit.

6. **Watch.** The track is marked as forced and default, so most clients turn it on by themselves. If not, pick the
   subtitle track called Detectarr.

![The settings page](images/settings.png)

## Choosing triggers

Topics under "Can be seen" come with descriptions. The other topics are about events, sounds or ideas ("a parent dies"),
which single pictures cannot show.

To write your own, describe what to look for the way you would caption a photo, one per line, and add harmless things that
get mistaken for it as look-alikes:

| Descriptions | Look-alikes |
| --- | --- |
| a photo of a spider<br>a close-up of a spider | a crab<br>a tick<br>an empty spider web |

Few and plain descriptions work best. In a test with about 1,000 photos, the suggestions for snakes found 14 of 17 without
a false alarm, and those for spiders 5 of 6 with one. Most other topics have not been measured that well and may need
[tuning](#tuning); small animals such as insects are often missed.

## DoesTheDogDie.com

Viewers vote there on whether a film or show contains a trigger. With your key, the scan uses these votes:

- A trigger counts as ruled out with at least 5 "no" votes and at most one "yes" for every 20 of them. It is then not
  looked for, and a video is not scanned at all if this is true for all of your triggers.
- Everything else is scanned as usual: titles that are not listed, have few votes, or contain a trigger.
- The times that viewers report are rare and incomplete, so they do not replace the scan. In quick mode they get a closer
  look, and the indicator still follows what the detector sees.
- Votes on a show do not say which episode they are about, so one trigger anywhere means that all episodes are scanned.

Films and shows need a TMDB or IMDb number in their metadata; these numbers are sent to the site. Results are kept for up
to 30 days and deleted on the next run after the key is removed. The key is stored in the plugin's settings file on your
server. The free tier allows 5,000 requests a month; a film takes two or more, a show the same for all of its episodes.

Powered by [DoesTheDogDie.com](https://www.doesthedogdie.com). This project is not affiliated with it.

## Graphics cards

Detection can run on NVIDIA, AMD, Intel and Apple graphics through WebGPU. With **Hardware** set to *Automatic*, each run
first tests the card, and uses it only if its results are right and it is faster than the processor. The log says what was
chosen and why:

```
Detectarr: Using the graphics card. Test batch: … ms on the graphics card (…), … ms on the processor
```

If the card fails later, the scan continues on the processor. Decoding the video always uses the processor.

- **Linux:** the card needs a Vulkan driver, and Jellyfin needs access to `/dev/dri`, as for hardware transcoding. Drivers
  for Intel and AMD come with Jellyfin's ffmpeg. NVIDIA needs its own driver, and in Docker the `graphics` capability
  (`NVIDIA_DRIVER_CAPABILITIES=all`). Not available on arm64.
- **Windows:** a card with Direct3D 12. **macOS:** nothing to set up.
- Cards without Vulkan, roughly those from before 2012, cannot be used.

This feature is new and has only been tested with a simulated card. Please report how it works with yours.

## Tuning

| Setting | Effect |
| --- | --- |
| Look-alikes | Harmless things that cause false alarms. The most effective cure for them. |
| Threshold | Raise for fewer false alarms, lower for fewer misses. |
| Off-screen gaps | The longest absence that still counts as one appearance (10 s). |
| Matching frames needed | 2 by default. 1 also catches flashes of under a second. |
| Speed: Thorough | Decodes the whole video instead of key frames and suspicious parts. 3 to 4 times slower; can catch things on screen for under 4 seconds that Quick misses. |
| Detail: Fine | Adds zoomed-in views to find smaller objects; about four times slower. |

Scores are cached, so changing thresholds, timings or appearance takes effect on the next run without scanning again.
Changing descriptions, look-alikes, frame rate, speed or detail does scan again.

## Troubleshooting

Every message in the server log starts with `Detectarr:`. To follow a scan with the Linux packages:

```bash
journalctl -u jellyfin -f -n 1000 -o cat | grep --line-buffered Detectarr:
```

| Problem | What to do |
| --- | --- |
| Scanning is slow | Get a DoesTheDogDie.com key, select fewer libraries, and keep Speed on Quick and Detail on Standard. Processors without AVX2 (Intel before 2013) are several times slower. |
| Not connected: error 401 | The key is wrong or was revoked. Copy it again from your profile page. |
| Not connected: error 429 | The requests for this minute or month are used up. Other plugins with the same key count too. |
| Not connected, without a number | The server could not reach the site. Check its internet connection and DNS. |
| The graphics card is not used | The log says why at the start of a scan. |
| The server crashed during the graphics card test | The card is skipped from then on. The log names a file to delete to try again, for example after a driver update. |
| No countdown during playback | Pick the Detectarr subtitle track. Videos without any trigger do not get one. |
| Too many or too few warnings | See [Tuning](#tuning). |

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
- Disc images and disc folders are skipped.

## How it works

ffmpeg samples 2 frames per second. In the quick mode it first decodes only the key frames, which encoders place at most
cuts, and samples any longer gap between them every 2.5 seconds. Only the parts where a trigger may have come or gone
are then decoded in full. Frames that show the same picture as the one before are not analysed again.

Each frame is cut into overlapping squares, which
[CLIP](https://github.com/openai/CLIP) (ViT-B/32, through ONNX Runtime) compares with the trigger
descriptions, the look-alikes and a set of ordinary scenes. `TriggerTimeline` turns the scores into appearances: a frame
has to reach the threshold to start one, weaker frames can continue it, short gaps are bridged, and isolated hits are
dropped. Start and end are padded by one sample, so warnings are early rather than late. `AssWriter` adds the boxes to an
empty script or to the dialogue that `DialogueSelector` picked.

## Development

`dotnet test` runs the tests and `./build.sh` creates the package. To release, raise the version in
`Directory.Build.props`, describe it in `CHANGELOG.md` and push to `main`; the workflow publishes the package and the
updated repository manifest.
