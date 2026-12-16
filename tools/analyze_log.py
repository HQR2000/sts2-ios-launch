#!/usr/bin/env python3
"""Summarize one iOS godot.log without printing log lines or account details."""

import argparse
from collections import Counter
import re
import sys


# Only emit bounded numeric fields and fixed labels. In particular, never echo
# exception text, account names, Steam IDs, endpoints or save paths.
NUMBER = re.compile(r"(?:^| )(\S+?)=([0-9]{1,8}(?:[.,][0-9]{1,3})?)(?:ms|s|Hz)?(?= |$)")
EVENTS = re.compile(r" events=([0-9]{1,6}/[0-9]{1,6}/[0-9]{1,6})(?: |$)")
RATE = re.compile(r"\[PORT\] frame rate: game limit (\d{1,4}), display link (\d{1,4}) Hz.*\(refresh (\d{1,4}),")
MARKERS = {
    "Godot Engine": "startup",
    "[INFO] [Startup] Time to main menu": "main menu",
    "[INFO] Continuing run": "resume run",
    "[INFO] Preloading 'Act=": "act change",
    "[INFO] Preloading 'Combat Room'": "combat load",
    "[INFO] Creating NCombatRoom": "combat room",
    "[INFO] Preloading 'Event Room'": "event room",
    "[INFO] Preloading 'Shop Room'": "shop",
    "[INFO] Preloading 'Rest Site": "rest site",
}
CLOUD = {
    "logged on": "logged on",
    "cloud has ": "files listed",
    "sign-in skipped": "local only",
    "Steam Cloud unreachable": "unreachable",
    "offline (": "offline",
    "still offline": "offline",
    "back online": "reconnected",
    "sync complete": "file sync complete",
    "pull: ": "manual pull",
    "push: ": "manual push",
    "reloaded saves after pull": "saves reloaded",
    "pulling newer saves failed": "pull failed",
    "manual pull failed": "pull failed",
    "manual push failed": "push failed",
    "saved Steam sign-in rejected": "sign-in rejected",
    "Steam rejected the saved sign-in": "sign-in rejected",
}


def frame(fields):
    """GC and Metal waits can overlap the measured frame sections."""
    f = fields.get
    return (f"{f('dt')} ms (logic/render/other {f('logic', '?')}/{f('render', '?')}/{f('other', '?')} ms,"
            f" GC pause {f('gcPause', '?')} ms, Metal {f('metal+', '?')} ms)")


def summarize(lines):
    refresh, limits, targets, displays = set(), set(), set(), set()
    fps, hitches, interactions = [], [], []
    worst_window = {}
    steam = Counter()
    cloud = "no activity recorded"
    progress = "unconfirmed"
    marker = "unknown"
    restored = False
    for line in lines:
        line = line.strip()
        if line.startswith("[STEAM] "):
            event = line[8:].split(" ", 1)[0]
            if event == "connected":
                steam["connected"] += 1
            elif event in ("directory", "connect", "hello", "logon") and "failed" in line:
                steam[event] += 1
            elif line.startswith(("[STEAM] connection lost", "[STEAM] logged off")):
                steam["disconnected"] += 1
        elif line.startswith("[CLOUD] "):
            message = line[8:]
            if message.startswith("progress verified:"):
                progress = "verified"
            elif message.startswith("progress verification failed:"):
                progress = "verification failed"
            for prefix, label in CLOUD.items():
                if message.startswith(prefix):
                    cloud = label
                    break
        elif line.startswith("[INFO] Restored foreground FPS"):
            restored = True
        elif line.startswith("[PORT] frame rate:"):
            match = RATE.match(line)
            if match:
                limit, target, hz = map(int, match.groups())
                limits.add(limit)
                targets.add(target)
                refresh.add(hz)
        elif line.startswith("[PERF] "):
            # Keep the first p95 (frame) rather than the later logic/render p95.
            fields = {}
            for key, value in NUMBER.findall(line):
                fields.setdefault(key, value.replace(",", "."))
            if "refresh" in fields and "maxFps" in fields:
                refresh.add(float(fields["refresh"]))
                limits.add(int(float(fields["maxFps"])))
            if line.startswith("[PERF] summary "):
                if "display" in fields:
                    displays.add(int(float(fields["display"])))
                if "fps" in fields:
                    fps.append(float(fields["fps"]))
                if float(fields.get("p99", -1)) > float(worst_window.get("p99", -1)):
                    worst_window = fields
            elif line.startswith("[PERF] hitch ") and "dt" in fields:
                hitches.append((fields, marker))
            elif line.startswith("[PERF] interaction ") and "dt" in fields:
                match = EVENTS.search(line)
                fields["events"] = match[1] if match else "?"
                interactions.append(fields)
        else:
            for prefix, label in MARKERS.items():
                if line.startswith(prefix):
                    marker = label
                    break

    def values(items):
        return "/".join(f"{n:g}" for n in sorted(items)) or "?"

    yield f"Screen refresh {values(refresh)} Hz | game limit {values(limits)} FPS | full display link {values(targets)} Hz"
    measured = f"{min(fps):g}-{max(fps):g}" if fps else "?"
    yield f"Summary windows: {len(fps)} | sampled display link {values(displays)} Hz | measured {measured} FPS"
    if worst_window:
        f = worst_window.get
        yield f"Worst frame p99 {f('p99')} ms in window ending at {f('t', '?')}s (max {f('max', '?')} ms)"
    if restored and displays == {30} and any(limit > 30 for limit in limits):
        yield "Foreground restore logged. All sampled windows show 30 Hz. Check foreground FPS recovery."
    yield (f"Steam connections: {steam['connected']} opened, {steam['disconnected']} lost | failures: "
           + ", ".join(f"{k} {steam[k]}" for k in ("directory", "connect", "hello", "logon")))
    yield f"Cloud last event: {cloud} | last progress check: {progress}"
    yield f"Touch windows: {len(interactions)} (up to 5 worst vs. target frame budget, times since launch)"
    for fields in sorted(interactions, key=lambda x: -float(x["dt"]) * float(x.get("target", 0)))[:5]:
        f = fields.get
        yield (f"  {f('worstAt', '?')}s at {f('target', '?')} Hz: {frame(fields)} | "
               f"down/up/drag {f('events')}, GC overflow {f('overflow', '?')} | "
               f"window p95/p99 {f('p95', '?')}/{f('p99', '?')} ms, >2x budget {f('>2x', '?')}/{f('frames', '?')}")
    yield f"Logged hitches: {len(hitches)} (up to 5 longest, last preceding marker only)"
    for fields, label in sorted(hitches, key=lambda pair: -float(pair[0]["dt"]))[:5]:
        yield f"  {fields.get('t', '?')}s [{label}]: {frame(fields)}"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", help="path to godot.log")
    args = parser.parse_args()
    try:
        with open(args.log, encoding="utf-8-sig", errors="replace") as log:
            for line in summarize(log):
                print(line)
    except OSError:
        sys.exit("Cannot read the log. Check the path and permissions.")


if __name__ == "__main__":
    main()
