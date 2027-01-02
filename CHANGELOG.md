## 0.7.0.0

- Faster scans on processors. The more accurate model now looks at one picture of each suspicious moment before the closer look, so that obvious mistakes cost no more time. It also stops after one picture if that is clearly not the trigger.
- Checking the gaps between key frames no longer looks at the key frames again, and stops decoding at the last picture it needs.
- A red button at the bottom of the settings deletes all detections and the subtitle tracks made from them, to start over.
- Videos that are already scanned are not scanned again.

## 0.6.0.0

- **All videos are scanned again**, because detection works differently and the old scores cannot be compared. Every trigger starts with the new default threshold of 0.25; your other settings stay.
- Far fewer false alarms, in three steps: a newer and more accurate model (SigLIP 2) looks at the whole video, two frames in a row have to match, and a second, larger model double-checks what is left. Each step can be tuned or turned off.
- Downloads about 400 MB for the first model and 550 MB for the second on the next run. The old model (600 MB) is deleted.
- Dialogue subtitles that are pictures (PGS, from Blu-rays) can now be merged too. They are traced to shapes, so that no transcoding is needed. Text subtitles are always preferred.
- New setting for how often a quick scan looks at a picture at least (4 seconds).

## 0.5.0.0

- Can run the detection on a graphics card through WebGPU (Vulkan, Direct3D 12 or Metal). By default it is tested at the start of a scan and only used if its results are right and it is faster than the processor. This is new and has not been tried on many cards yet; set Hardware to "Processor only" if it causes trouble.
- New installations start without triggers. Choose a topic from DoesTheDogDie.com and the descriptions are filled in. Triggers that you have saved stay as they are. If you never saved the settings, add your triggers again.
- A button tests the connection to DoesTheDogDie.com and shows the error code if it fails.
- A logo and a guide.

## 0.4.1.0

- The log shows the progress within a video once a minute, its position in the library, which videos were skipped or finished, and how many warnings they got.
- Every message starts with "Detectarr:", so that it can be found in logs that leave out the source.

## 0.4.0.0

- Optional community data from DoesTheDogDie.com: videos for which viewers have ruled out all of your triggers are not scanned, single triggers they have ruled out no longer cause false alarms, and quick scans take a closer look at reported moments. Enter your own API key in the settings to use it.
- A scan that is stopped in the middle of a video continues from there the next time, so it can run in a nightly time window. A crash costs about a minute of work.

## 0.3.0.0

- Scanning takes 3 to 4 times less processor time. The new default speed "Quick" checks the key frames first and decodes everything else only where something may have come or gone. "Thorough" scans the whole video as before.
- Still shots are no longer analysed again and again.
- By default, uses half of the processor cores rounded up instead of down.
- Videos that were already scanned are not scanned again.

## 0.2.0.0

- The indicator is now a small coloured box in the top right corner with only a countdown. It no longer names the trigger.
- Videos in another original language get a second track with the dialogue subtitles merged in.
- Can be installed and updated from a Jellyfin plugin repository.

## 0.1.0.0

- First version.
