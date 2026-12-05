"""Summarize what experiments/inc-gc.sh kept: frames, pace, collections and the census, per arm and copy.

Usage: python3 -I inc-gc-summary.py <BB_INCGC_OUT folder> [arm ...]

Reads each arm's meta.txt, host.log, client.log, host-gc.log and client-gc.log. The play window is the lines between
"play 7" and "play 0", as meta.txt has them. The census at the end makes two full collections of its own, which are
left out of the collector's count.
"""
import os
import re
import sys

HITCH = re.compile(r"\[Hitch\] (\d+) ms frame at tick (\d+): (?:(\d+) GC|no GC)")
PACE = re.compile(r"\[Pace\] tick (\d+) speed (\d+): (\d+) frames, avg ([\d.]+) ms, max (\d+) ms, (\d+) over 33 ms, "
                  r"(\d+) with no bucket ticked, (\d+) stalled.*ticking avg ([\d.]+) ms, (allocated (-?\d+) MB|a GC ran)")
MEM = re.compile(r"\[Test\] mem: Mono used (\d+) MB of (\d+) MB, (\d+) collections")
CENSUS = re.compile(r"\[Test\] heaptypes: (\d+) MB marked: (.*)")
BLOCKS = re.compile(r"WorldBlock\[,,\] (\d+) MB \((\d+)\)")
SAVED = re.compile(r"Saved game in ([\d.]+)s")


def meta(folder):
    path = os.path.join(folder, "meta.txt")
    if not os.path.exists(path):
        return None
    values = {}
    for line in open(path):
        key, _, value = line.strip().partition("=")
        values[key] = value
    return values


def lines(path):
    if not os.path.exists(path):
        return []
    with open(path, errors="replace") as handle:
        return handle.read().split("\n")


def median(values):
    values = sorted(values)
    return values[(len(values) - 1) // 2] if values else 0


def percentile(values, share):
    values = sorted(values)
    return values[min(len(values) - 1, int(len(values) * share))] if values else 0


def collections(gc_lines, start):
    """Each collection the collector logged from line start on. One that ran in slices is announced once per attempt
    at its last, stopped part: those lines are merged by the collection's number."""
    found = {}
    current = None
    for line in gc_lines[start:]:
        m = re.match(r"--> Marking for collection #(\d+) after (\d+) allocated bytes", line)
        if m:
            number = int(m.group(1))
            current = found.setdefault(number, {"n": number, "after": int(m.group(2)), "full": False, "stopped": None,
                                                "inuse": None, "abandoned": 0, "dirty": 0})
            continue
        if current is None:
            continue
        m = re.match(r"World-stopped marking took (\d+) msecs", line)
        if m:
            current["stopped"] = int(m.group(1))
        m = re.match(r"In-use heap: \d+% \((\d+) KiB pointers \+ (\d+) KiB other\)", line)
        if m:
            current["inuse"] = (int(m.group(1)) + int(m.group(2))) // 1024
        if line.startswith("Abandoning stopped marking"):
            current["abandoned"] += 1
        if line.startswith("Marked from"):
            current["dirty"] += 1
        if line.startswith("Complete collection took"):
            current["full"] = True
    return [found[n] for n in sorted(found)]


def copy_summary(folder, values, name):
    log = lines(os.path.join(folder, name + ".log"))
    start, end = int(values[name + "_from"]), int(values[name + "_to"])
    window, after = log[start:end], log[end:]
    incremental = next((l.split("Incremental GC: ")[1].strip() for l in log if "[Hitch] Incremental GC:" in l), "?")
    frames = []
    for line in window:
        m = HITCH.search(line)
        if m:
            frames.append((int(m.group(1)), int(m.group(2)), int(m.group(3) or 0)))
    paces = [p for p in (PACE.search(l) for l in window) if p and p.group(2) == "7"]
    total = sum(int(p.group(3)) for p in paces)
    mems = [m for m in (MEM.search(l) for l in window) if m]
    census = next((c for c in (CENSUS.search(l) for l in after) if c), None)
    blocks = BLOCKS.search(census.group(2)) if census else None
    gcs = collections(lines(os.path.join(folder, name + "-gc.log")), int(values[name + "_gc_from"]))
    return {
        "incremental": incremental,
        "frames": frames,
        "total": total,
        "avg": sum(float(p.group(4)) * int(p.group(3)) for p in paces) / total if total else 0,
        "ticking": sum(float(p.group(9)) * int(p.group(3)) for p in paces) / total if total else 0,
        "over33": sum(int(p.group(6)) for p in paces),
        "allocated": median([int(p.group(11)) for p in paces if p.group(11)]),
        "mem": (int(mems[0].group(1)), int(mems[-1].group(1)), int(mems[-1].group(2))) if mems else None,
        "census": int(census.group(1)) if census else None,
        "blocks": int(blocks.group(2)) if blocks else None,
        "gcs": gcs[:-2] if census and len(gcs) >= 2 else gcs,
        "saves": [float(m.group(1)) for m in (SAVED.search(l) for l in window) if m],
        "desync": any("Out of sync" in l for l in log),
    }


def main():
    batch = sys.argv[1]
    arms = sys.argv[2:] or sorted(d for d in os.listdir(batch) if os.path.isdir(os.path.join(batch, d)))
    for arm in arms:
        folder = os.path.join(batch, arm)
        values = meta(folder)
        if not values:
            print(f"== {arm}: no meta.txt (the run didn't get to its end)")
            continue
        print(f"== {arm}: {values['seconds']} s at speed 7, both alive {values['alive']}")
        for name in ("host", "client"):
            s = copy_summary(folder, values, name)
            frames = s["frames"]
            with_gc = sorted(ms for ms, _, gc in frames if gc)
            without = sorted(ms for ms, _, gc in frames if not gc and ms >= 50)
            print(f"  {name}: incremental {s['incremental']}; census {s['census']} MB, {s['blocks']} block arrays; desync {s['desync']}; "
                  f"saves {s['saves']}")
            print(f"    {s['total']} frames, avg {s['avg']:.2f} ms, ticking avg {s['ticking']:.2f} ms, over 33 ms {s['over33']}; "
                  f"Mono used {s['mem']}; allocated per 10 s (median) {s['allocated']} MB")
            print(f"    frames with a collection: {len(with_gc)}, median {median(with_gc)} ms, 90% under {percentile(with_gc, 0.9)} ms, "
                  f"longest {max(with_gc, default=0)} ms; over 50/100/200 ms: {sum(1 for v in with_gc if v >= 50)}/"
                  f"{sum(1 for v in with_gc if v >= 100)}/{sum(1 for v in with_gc if v >= 200)}")
            print(f"      all: {with_gc if len(with_gc) <= 60 else str(with_gc[:25]) + ' ... ' + str(with_gc[-25:])}")
            print(f"    frames of 50 ms or more with no collection: {without}")
            full = [g for g in s["gcs"] if g["full"]]
            part = [g for g in s["gcs"] if not g["full"]]
            stopped = sorted(g["stopped"] for g in part if g["stopped"] is not None)
            print(f"    collector: {len(s['gcs'])} collections in play; {len(full)} stop-the-world "
                  f"(marking {sorted(g['stopped'] for g in full if g['stopped'] is not None)}); {len(part)} in slices, last stopped part "
                  f"median {median(stopped)} ms, 90% under {percentile(stopped, 0.9)} ms, longest {max(stopped, default=0)} ms, "
                  f"{sum(g['abandoned'] for g in part)} abandoned attempts; live heap median "
                  f"{median([g['inuse'] for g in s['gcs'] if g['inuse']])} MB")


if __name__ == "__main__":
    main()
