#!/usr/bin/env python3
"""Builds the test videos that set.json describes. Always gives the same videos.

usage: build.py WORK_FOLDER

Needs Docker and Pillow. Downloads about 2.5 GB once. Nothing of it belongs in this repository.
"""
import concurrent.futures
import hashlib
import json
import pathlib
import shutil
import subprocess
import sys
import urllib.request

from PIL import Image, ImageDraw, ImageFilter

IMAGE = "jellyfin/jellyfin:12.4"  # its ffmpeg, so that every computer encodes the same way
WIDTH, HEIGHT = 1280, 720

here = pathlib.Path(__file__).parent


def download(url, path):
    if not path.exists():
        partial = path.with_name(path.name + ".partial")
        with urllib.request.urlopen(url, timeout=60) as source, partial.open("wb") as target:
            shutil.copyfileobj(source, target)
        partial.rename(path)


def prepare(event, source, target):
    """Cuts a photo to size, softens its edge and darkens it."""
    photo = Image.open(source).convert("RGB")
    height = round(HEIGHT * event["height"])
    width = min(WIDTH - 20, round(photo.width * height / photo.height))
    photo = photo.resize((width, height), Image.BICUBIC).point(lambda v: int(v * event["light"]))
    mask = Image.new("L", photo.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle((16, 16, width - 16, height - 16), 40, fill=255)
    photo.putalpha(mask.filter(ImageFilter.GaussianBlur(10)))
    photo.save(target)
    return width, height


def build(work, number, film, length):
    name = f"Film {number + 1:02}"
    folder = work / "media" / f"{name} (2000)"
    folder.mkdir(parents=True, exist_ok=True)
    output = folder / f"{name} (2000).mkv"
    if output.exists() and hashlib.sha256(output.read_bytes()).hexdigest() == film["sha256"]:
        return name, film["sha256"]

    inputs = ["-ss", str(film["start"]), "-t", str(length), "-i", f"/work/downloads/{film['url'].rsplit('/', 1)[1]}"]
    graph = [f"[0:v]fps=25,scale={WIDTH}:{HEIGHT}:force_original_aspect_ratio=decrease,pad={WIDTH}:{HEIGHT}:-1:-1,setsar=1[v0]"]
    for i, event in enumerate(film["events"]):
        picture = f"{number}-{i}.png"
        width, height = prepare(event, work / "downloads" / (event["photo"].replace("/", "-") + ".jpg"), work / "photos" / picture)
        begin, end = event["start"], event["start"] + event["duration"]
        inputs += ["-itsoffset", str(begin), "-loop", "1", "-framerate", "25", "-t", str(event["duration"] + 1), "-i", f"/work/photos/{picture}"]
        x = f"clip((W-w)*({event['x']}+{event['drift']}*(t-{begin})),0,W-w)"
        graph.append(f"[v{i}][{i + 1}:v]overlay=x='{x}':y={round((HEIGHT - height) * event['y'])}:enable='gte(t,{begin})*lt(t,{end})':eof_action=pass[v{i + 1}]")

    subprocess.run(
        ["docker", "run", "--rm", "-v", f"{work}:/work", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg", IMAGE, "-v", "error", "-y", *inputs,
         "-filter_complex", ";".join(graph), "-map", f"[v{len(film['events'])}]", "-t", str(length), "-pix_fmt", "yuv420p",
         "-c:v", "libx264", "-preset", "veryfast", "-threads", "2", "-fflags", "+bitexact", "-flags:v", "+bitexact", "-map_metadata", "-1",
         "/work/" + str(output.relative_to(work))],
        check=True)
    return name, hashlib.sha256(output.read_bytes()).hexdigest()


def main():
    work = pathlib.Path(sys.argv[1]).resolve()
    test_set = json.loads((here / "set.json").read_text())
    for folder in ("downloads", "photos", "media"):
        (work / folder).mkdir(parents=True, exist_ok=True)

    downloads = {film["url"]: film["url"].rsplit("/", 1)[1] for film in test_set["films"]}
    for film in test_set["films"]:
        for event in film["events"]:
            downloads[f"https://open-images-dataset.s3.amazonaws.com/{event['photo']}.jpg"] = event["photo"].replace("/", "-") + ".jpg"
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        list(pool.map(lambda item: download(item[0], work / "downloads" / item[1]), downloads.items()))

    with concurrent.futures.ThreadPoolExecutor(2) as pool:
        results = list(pool.map(lambda item: build(work, item[0], item[1], test_set["length"]), enumerate(test_set["films"])))
    different = [name for (name, digest), film in zip(results, test_set["films"]) if digest != film["sha256"]]
    for name, digest in results:
        print(name, digest)
    if different:
        sys.exit("Not the videos that the published results are based on: " + ", ".join(different))


main()
