# Benchmark

Compares versions of the plugin on always the same videos, in a real Jellyfin.

The set is twelve 3-minute pieces of films, listed in `set.json`. Photos of snakes are pasted into them and drift across
the picture, and so are photos of things that get mistaken for snakes: snails, slugs, lizards, dogs, ropes and hockey.
Where, when and how large is fixed, so every result can be compared with the earlier ones in
[results](results/README.md).

```bash
pip install pillow
python3 benchmark/build.py ~/detectarr-benchmark
python3 benchmark/run.py ~/detectarr-benchmark 0.6.0.0
```

For a build that is not released yet, run `./build.sh` and add its folder:

```bash
python3 benchmark/run.py ~/detectarr-benchmark 0.7.0.0 dist/Detectarr_0.7.0.0
```

It needs Docker, port 8096 and about 5 GB of disk space. `build.py` checks that the videos came out exactly as they should.

What the numbers mean:

- **Snakes found:** the indicator was red at some point while the snake was on screen.
- **False alarms:** the indicator was red without a snake. `results/<version>.json` says where and what was there instead.
- **Red over 1 s late, over 2 s too long:** share of the snakes that were found.
- **Processor time:** for the whole scan, limited to 3 cores and 2 GB of memory.

Pasted photos are not real scenes. The numbers tell which version is better, not how many snakes in real films are found.
Do not change `set.json`, or older results are worth nothing. For other tests, add another set.

The films come from the [AVA dataset](https://research.google.com/ava/), the photos from
[Open Images](https://storage.googleapis.com/openimages/web/index.html). They are downloaded by `build.py` and not part of
this repository.
