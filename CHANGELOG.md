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
