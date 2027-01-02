#!/usr/bin/env python3
"""Runs a version of the plugin in a real Jellyfin over the test videos and rates its warnings.

usage: run.py WORK_FOLDER VERSION [PLUGIN_FOLDER]

VERSION is a released version, such as 0.6.0.0. With PLUGIN_FOLDER, such as dist/Detectarr_0.7.0.0, that build is used.
Uses the default settings of that version and one trigger. Needs Docker, the videos of build.py and port 8096.
Writes results/VERSION.json and the table in results/README.md.
"""
import io
import json
import os
import pathlib
import re
import shutil
import statistics
import subprocess
import sys
import time
import urllib.request
import zipfile

IMAGE, NAME, SERVER = "jellyfin/jellyfin:12.4", "detectarr-benchmark", "http://127.0.0.1:8096"
LIMITS = ["--memory", "2g", "--memory-swap", "2g", "--cpus", "3"]
PLUGIN = "6f1c1a52-0f0e-4a52-9d0b-6c7f0f4a7d31"
TRIGGER = {
    "Enabled": True,
    "Name": "Snake",
    "Prompts": "a photo of a snake\na close-up of a snake\na snake on the ground",
    "LookAlikes": "a lizard\na worm\na rope",
}

here = pathlib.Path(__file__).parent
headers = {"Content-Type": "application/json", "Authorization": 'MediaBrowser Client="benchmark", Device="benchmark", DeviceId="benchmark", Version="1"'}
local = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def call(method, path, data=None):
    body = json.dumps(data).encode() if data is not None else b"" if method == "POST" else None
    with local.open(urllib.request.Request(SERVER + path, body, headers, method=method)) as response:
        text = response.read()
    return json.loads(text) if text.startswith((b"{", b"[")) else None


def in_container(command):
    return subprocess.run(["docker", "exec", NAME, "sh", "-c", command], capture_output=True, text=True).stdout


def cpu_seconds():
    """Returns the processor time of Jellyfin and of every ffmpeg that it ran."""
    stat, ticks = in_container('cat $(grep -l "^Name:.*jellyfin" /proc/[0-9]*/status | head -1 | sed s/status/stat/); getconf CLK_TCK').rsplit(")", 1)[1].rsplit(None, 1)
    return sum(map(int, stat.split()[11:15])) / int(ticks)


def run_task(key):
    task = next(t for t in call("GET", "/ScheduledTasks") if t["Key"] == key)["Id"]
    call("POST", f"/ScheduledTasks/Running/{task}")
    time.sleep(2)
    while (state := call("GET", f"/ScheduledTasks/{task}"))["State"] != "Idle":
        time.sleep(1)
    if state["LastExecutionResult"]["Status"] != "Completed":
        sys.exit(f"{key} ended with {state['LastExecutionResult']}")


def start(work, version, plugin):
    """Starts a fresh Jellyfin with the plugin. Only the models are kept between runs."""
    config = work / "config"
    subprocess.run(["docker", "rm", "-f", NAME], capture_output=True)
    shutil.rmtree(config, ignore_errors=True)
    for file in (work / "media").rglob("*.ass"):
        file.unlink()
    target = config / "plugins" / f"Detectarr_{version}"
    if plugin:
        shutil.copytree(plugin, target)
    else:
        url = f"https://github.com/andersonsamalex/detectarr/releases/download/v{version}/detectarr_{version}.zip"
        zipfile.ZipFile(io.BytesIO(urllib.request.urlopen(url).read())).extractall(target)
    (work / "models").mkdir(exist_ok=True)

    options = [*LIMITS, "--network", "host", "-v", f"{config}:/config", "-v", f"{work}/media:/media", "-v", f"{work}/models:/config/data/detectarr/models"]
    if proxy := os.environ.get("HTTPS_PROXY"):
        options += ["-e", f"HTTPS_PROXY={proxy}", "-e", "NO_PROXY=127.0.0.1,localhost"]
    if certificates := os.environ.get("SSL_CERT_FILE"):
        options += ["-v", f"{certificates}:/certificates.pem:ro", "-e", "SSL_CERT_FILE=/certificates.pem"]
    subprocess.run(["docker", "run", "-d", "--name", NAME, *options, IMAGE], check=True, capture_output=True)
    for _ in range(120):
        try:
            if local.open(SERVER + "/health").read() == b"Healthy":
                break
        except OSError:
            pass
        time.sleep(1)

    call("POST", "/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
    call("GET", "/Startup/User")
    call("POST", "/Startup/User", {"Name": "benchmark", "Password": "benchmark"})
    call("POST", "/Startup/Complete")
    headers["Authorization"] += f', Token="{call("POST", "/Users/AuthenticateByName", {"Username": "benchmark", "Pw": "benchmark"})["AccessToken"]}"'
    library = {"PathInfos": [{"Path": "/media"}], "SaveSubtitlesWithMedia": True, "EnableInternetProviders": False}
    call("POST", "/Library/VirtualFolders?name=Films&collectionType=movies&refreshLibrary=false", {"LibraryOptions": library})
    run_task("RefreshLibrary")
    settings = call("GET", f"/Plugins/{PLUGIN}/Configuration")
    call("POST", f"/Plugins/{PLUGIN}/Configuration", {**settings, "Triggers": [TRIGGER]})


def read_warnings(path):
    """Returns when the box is red."""
    def seconds(text):
        return sum(float(part) * factor for part, factor in zip(text.split(":"), (3600, 60, 1)))

    boxes = re.findall(r"^Dialogue: \d+,([^,]+),([^,]+),DetectarrBox.*?1c&H(..)", path.read_text(), re.M)
    return [(seconds(begin), seconds(end)) for begin, end, color in boxes if color == "20"]


def rate(work, test_set):
    found, starts, ends, missed, false = 0, [], [], [], []
    for number, film in enumerate(test_set["films"]):
        name = f"Film {number + 1:02}"
        tracks = list((work / "media" / f"{name} (2000)").glob("*.ass"))
        warnings = read_warnings(tracks[0]) if tracks else []
        events = [(e["label"], e["start"], e["start"] + e["duration"]) for e in film["events"]]
        right = set()
        for label, begin, end in events:
            hits = [w for w in warnings if w[0] < end and w[1] > begin]
            if label != "snake":
                continue
            if hits:
                found += 1
                starts.append(hits[0][0] - begin)
                ends.append(hits[-1][1] - end)
                right.update(hits)
            else:
                missed.append(f"{name} {begin:.0f}-{end:.0f} s")
        for w in warnings:
            if w not in right:
                labels = [label for label, begin, end in events if w[0] < end and w[1] > begin]
                false.append({"where": f"{name} {w[0]:.0f}-{w[1]:.0f} s", "what": labels[0] if labels else "film"})
    share = lambda values, test: round(sum(map(test, values)) / max(1, len(values)), 3)
    return {
        "snakes": found + len(missed),
        "found": found,
        "falseAlarms": len(false),
        "lateByOver1s": share(starts, lambda s: s > 1),
        "earlyByOver2s": share(starts, lambda s: s < -2),
        "staysOver2s": share(ends, lambda s: s > 2),
        "goneOver1sEarly": share(ends, lambda s: s < -1),
        "medianStart": round(statistics.median(starts), 2) if starts else None,
        "missed": missed,
        "falseAlarmList": false,
    }


def write_table():
    rows = [json.loads(path.read_text()) for path in (here / "results").glob("*.json")]
    rows.sort(key=lambda row: [int(part) for part in re.findall(r"\d+", row["version"])])
    lines = [
        "# Results", "",
        "Made by `run.py`; see [the description](../README.md). Processor time only compares between runs on the same kind of computer.", "",
        "| Version | Snakes found | False alarms | Red over 1 s late | Red over 2 s too long | Processor time | Peak memory |",
        "|---|---|---|---|---|---|---|",
    ]
    for r in rows:
        lines.append(
            f"| {r['version']} | {r['found']} of {r['snakes']} | {r['falseAlarms']} | {r['lateByOver1s']:.0%} | {r['staysOver2s']:.0%} "
            f"| {r['processorMinutes']:.1f} min | {r['peakMemoryMB']} MB |")
    (here / "results" / "README.md").write_text("\n".join(lines) + "\n")


def main():
    work, version = pathlib.Path(sys.argv[1]).resolve(), sys.argv[2]
    test_set = json.loads((here / "set.json").read_text())
    start(work, version, sys.argv[3] if len(sys.argv) > 3 else None)
    try:
        before, clock = cpu_seconds(), time.time()
        run_task("DetectarrScan")
        minutes, processor = (time.time() - clock) / 60, (cpu_seconds() - before) / 60
        memory = in_container('grep -h VmHWM $(grep -l "^Name:.*jellyfin" /proc/[0-9]*/status)')
        log = subprocess.run(["docker", "logs", NAME], capture_output=True, text=True)
        (work / f"log-{version}.txt").write_text(log.stdout + log.stderr)
        if re.search(r"Could not scan|Cannot double-check", log.stdout + log.stderr):
            sys.exit(f"Something failed, see {work}/log-{version}.txt")
    finally:
        subprocess.run(["docker", "rm", "-f", NAME], capture_output=True)
    result = {
        "version": version,
        **rate(work, test_set),
        "processorMinutes": round(processor, 1),
        "minutes": round(minutes, 1),
        "peakMemoryMB": int(re.findall(r"(\d+) kB", memory)[0]) // 1024,
    }
    (here / "results" / f"{version}.json").write_text(json.dumps(result, indent=2) + "\n")
    write_table()
    print(json.dumps(result, indent=2))


main()
