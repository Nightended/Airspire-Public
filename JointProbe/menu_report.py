"""Summarize the latest Airspire Boot session without printing raw log data."""
import argparse
from datetime import datetime
import json
import re
from pathlib import Path

START = re.compile(r"M[\w.]+ \| Build ([\d.]+) \| ([0-9a-f]{7,40}) START$")
POST = re.compile(r"POST MENU \+(\d+)ms footprint bytes=(\d+) sampledHigh=\d+(?: managedBytes=(\d+))? saveError=(True|False)")
TRACE = re.compile(r"MENU TRACE \+(\d+)ms footprint bytes=(\d+) managedBytes=(\d+) "
                   r"(?:state=(\d+) atlases=(\d+)/(\d+) modelMask=([0-7])|unavailable=\w+)")
ATLAS = re.compile(r"ATLAS STAGE ([a-z_]+_atlas) ms=(\d+) before=(\d+) after=(\d+) managedBytes=(\d+)")
HEADER = "BOOT unix_seconds footprint_bytes available_bytes"


def mib(value):
    return round(value / 1048576, 2) if value is not None else None


def native_samples(lines, start):
    # Native sampling begins near Boot. Reject ambiguous or unrelated launches.
    groups = []
    current = None
    for line in lines:
        if line.strip() == HEADER:
            current = []
            groups.append(current)
        elif current and re.fullmatch(r"ENGINE \d{1,12}\.\d{3}(?: (?:-1|\d{1,20})){3}", line.strip()):
            _, t, metal, audio, high = line.split()
            if float(t) == current[-1][0]:
                current[-1] = (*current[-1][:3], int(metal), int(audio), int(high), *current[-1][6:])
        elif current and re.fullmatch(r"VM \d{1,12}\.\d{3}(?: \d{1,20}){4}", line.strip()):
            _, t, *values = line.split()
            if float(t) == current[-1][0]:
                current[-1] = (*current[-1][:6], *map(int, values))
        elif current is not None and re.fullmatch(r"\d{1,12}\.\d{3} \d{1,20} \d{1,20}", line.strip()):
            t, used, available = line.split()
            current.append((float(t), int(used), int(available), -1, -1, -1))
    matches = [g for g in groups if g and abs(g[0][0] - start) <= 5]
    return matches[0] if len(matches) == 1 else []


def run_memory(events, native):
    """Attribute samples to the last known act. Keep only numeric measurements."""
    acts = {}
    current = None
    spans = []
    for t, msg in events:
        marker = re.search(r"\bact(?:Index)?=(\d{1,2})\b", msg)
        if msg.startswith("ROOM entry=menu "):
            current = None
            spans.append((t, None))
        if marker and msg.startswith(("MAP ", "PLAY ", "ROOM ")) and not msg.startswith("ROOM recovery="):
            number = int(marker[1]) + 1
            current = acts.setdefault(number, dict(act=number, requests=0, observed_major=0,
                heap_delta_bytes=0, available_delta_bytes=0, main_bytes=0, observer_bytes=0))
            if not spans or spans[-1][1] is not current:
                spans.append((t, current))
        if current is None:
            continue
        floor = re.search(r"\bfloor=(\d+)\b", msg)
        if floor:
            current["max_floor"] = max(current.get("max_floor", 0), int(floor[1]))
        if msg.startswith("ROOM request="):
            current["requests"] += 1
        settled = re.search(r" majorDelta=(\d+) heapDelta=(-?\d+) availableDelta=(-?\d+)$", msg)
        if msg.startswith("ROOM recovery=") and settled:
            origin = acts.get(int(marker[1])+1, current) if marker else current
            for key, value in zip(("observed_major", "heap_delta_bytes", "available_delta_bytes"), settled.groups()):
                origin[key] += int(value)
        alloc = re.search(r" main=(\d+) observer=(\d+)$", msg)
        if msg.startswith("ROOM allocation ") and alloc:
            current["main_bytes"] += int(alloc[1])
            current["observer_bytes"] += int(alloc[2])
        if msg.startswith("PERF "):
            heap = re.search(r" managed=(\d+) ", msg)
            if heap:
                current["peak_managed_mib"] = max(current.get("peak_managed_mib", 0), mib(int(heap[1])))
    # Assign by device timestamp, including the final samples after the last PLAY line.
    index = 0
    current = None
    for t, _, available, metal, *_ in native:
        while index < len(spans) and spans[index][0] <= t:
            current = spans[index][1]
            index += 1
        if current is None:
            continue
        current["min_available_bytes"] = min(current.get("min_available_bytes", available), available)
        if metal >= 0:
            current["peak_metal_mib"] = max(current.get("peak_metal_mib", 0), mib(metal))
    return list(acts.values())


def report(boot, memory=()):
    events = []
    for line in boot:
        stamp, _, msg = line.strip().partition(" ")
        try:
            t = datetime.fromisoformat(stamp.replace("Z", "+00:00")).timestamp()
        except (ValueError, OverflowError, OSError):
            continue
        launch = START.fullmatch(msg)
        if launch:
            build, commit = launch.groups()
            events = [(t, msg)]
        elif events:
            events.append((t, msg))
    if not events:
        raise ValueError("No Boot START marker")
    native = native_samples(memory, events[0][0])
    result = dict(build=build, commit=commit, native_matched=bool(native), atlas_steps=[], atlas_status="unseen",
                  jit_skip_verified=False, fps_limits=[], menu_ready=False,
                  observation_complete=False, save_error_seen=False, memory_warnings=0)
    result["acts"] = run_memory(events, native)
    frames, engine = [], []
    result.update(draw_mode=None, resume_ms=None, frames=frames, engine=engine)
    managed = []
    trace = []
    menu = None
    for t, msg in events:
        live = re.fullmatch(r"PARTICLE live count=(\d+) total=(\d+)", msg)
        if live:
            result["menu_emitters"], result["estimated_steps"] = map(int,live.groups())
        if msg.startswith("DRAW early hold "):
            result["early_hold"] = True
        if msg.startswith("WARM ") and msg[5:] in ("recorded","cache verified","done without marker","no draw","stopped memory warning"):
            result["warmup"] = msg[5:]
        first = re.fullmatch(r"DRAW first complete us=(\d+)", msg)
        if first:
            result["first_draw_ms"] = int(first[1])/1000
        if "skipped PrewarmJit call (verified)" in msg or "PrewarmJit skipped (verified)" in msg:
            result["jit_skip_verified"] = True
        if msg.startswith("OS memory warning "):
            result["memory_warnings"] += 1
        ready = re.fullmatch(r"MENU READY footprint bytes=(\d+)", msg)
        if ready:
            menu = t
            baseline = int(ready[1])
            result.update(menu_ready=True, menu_mib=mib(baseline or None))
        atlas = ATLAS.fullmatch(msg)
        if atlas:
            name, ms, before, after, heap = atlas.groups()
            result["atlas_status"] = "in_progress"
            result["atlas_steps"].append(dict(name=name, ms=int(ms),
                delta_mib=mib(int(after)-int(before) if int(before) and int(after) else None),
                managed_mib=mib(int(heap))))
        elif msg == "ATLAS STAGE complete":
            result["atlas_status"] = "complete"
        elif msg.startswith("ATLAS STAGE fallback "):
            result["atlas_status"] = "fallback"
        elif msg == "ATLAS STAGE stopped on memory warning":
            result["atlas_status"] = "memory_warning"
        if menu is None:
            continue
        elapsed = round((t-menu)*1000)
        draw = re.fullmatch(r"DRAW mode=(hold|normal) bytes=\d+", msg)
        if draw:
            result["draw_mode"] = draw[1]
        if re.fullmatch(r"DRAW resume bytes=\d+", msg):
            result["resume_ms"] = elapsed
        frame = re.fullmatch(r"FRAME tick=(\d+) pre=(\d+) post=(\d+) requests=(-?\d+) last=.*",msg)
        if frame:
            tick, pre, post, requests = map(int,frame.groups())
            frames.append(dict(ms=elapsed,tick=tick,pre=pre,post=post,requests=requests))
        counters = re.fullmatch(r"ENGINE SAMPLE texture=(-?\d+) buffer=(\d+) static=(\d+) resources=(\d+)",msg)
        if counters:
            tex, buf, static, count = map(int,counters.groups())
            engine.append(dict(ms=elapsed,texture_mib=mib(tex) if 0 <= tex < 2**63 else None,buffer_mib=mib(buf),
                               static_mib=mib(static or None),resources=count))
        fps = re.search(r"^RENDER .* fpsLimit=(\d+)\b", msg)
        if fps:
            result["fps_limits"].append(int(fps[1]))
        sample = TRACE.fullmatch(msg)
        if sample:
            ms, used, heap, state, loaded, known, mask = sample.groups()
            trace.append(dict(ms=int(ms), footprint_mib=mib(int(used) or None),
                              managed_mib=mib(int(heap)), state=int(state) if state else None,
                              atlases=int(loaded) if loaded else None,
                              known=int(known) if known else None, model_mask=int(mask) if mask else None))
        post = POST.fullmatch(msg)
        if post:
            result["last_post_ms"] = int(post[1])
            result["save_error_seen"] |= post[4] == "True"
            if post[3]:
                managed.append((int(post[1]), int(post[3])))
        if msg == "POST MENU observation complete":
            result["observation_complete"] = True
    if native:
        stages = []
        def snapshot(stage, row):
            t, used, free, metal, audio, _, *vm = row
            data = dict(stage=stage, ms=round((t-events[0][0])*1000), footprint_mib=mib(used),
                        available_bytes=free, metal_mib=mib(metal) if metal >= 0 else None,
                        audio_mib=mib(audio) if audio >= 0 else None)
            data.update(zip(("resident_mib", "internal_mib", "external_mib", "compressed_mib"), map(mib, vm)))
            stages.append(data)
        for t, msg in events:
            marker = (re.match(r"ROOM entry=(lobby|resume|peer|run|floor0|map|event|ancient|combat) ", msg) or
                      re.match(r"DLL MOD phase=(registered|pre-menu|verified) ", msg))
            label = marker[1] if marker else "map-open" if msg.startswith("MAP open=True ") else None
            if label and len(stages) < 32:
                row = min(native, key=lambda s: abs(s[0]-t))
                if abs(row[0]-t) <= 1:
                    snapshot(label, row)
        snapshot("lowest-headroom", min(native, key=lambda s: s[2]))
        result["boundaries"] = stages
    if menu is None:
        return result
    result["background_samples"] = trace
    def measured(amount):
        return mib(amount) if amount >= 0 else None

    result["device"] = [dict(ms=round((row[0]-menu)*1000), footprint_mib=mib(row[1] or None),
                             metal_mib=measured(row[3]), audio_mib=measured(row[4]),
                             audio_high_mib=measured(row[5]))
                        for row in native if row[3:6] != (-1, -1, -1) and -0.25 <= row[0]-menu <= 8.5]
    for seconds in (2, 60):
        window = [(t, used, free) for t, used, free, *_ in native if 0 <= t-menu <= seconds]
        peak = max((used for _, used, _ in window if used), default=None)
        heap = [used for ms, used in managed if ms <= seconds*1000]
        result[f"first_{seconds}s"] = dict(
            native_count=len(window),
            last_native_ms=round((window[-1][0]-menu)*1000) if window else None,
            peak_mib=mib(peak),
            peak_minus_menu_mib=mib(peak-baseline if peak and baseline else None),
            min_available_mib=mib(min((free for _, _, free in window), default=None)),
            managed_count=len(heap), managed_peak_mib=mib(max(heap, default=None)),
            managed_peak_minus_first_mib=mib(max(heap)-heap[0] if len(heap)>1 else None))
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("boot", type=Path)
    parser.add_argument("memory", nargs="?", type=Path)
    args = parser.parse_args()
    try:
        with args.boot.open(encoding="utf-8-sig", errors="replace") as boot:
            if args.memory:
                with args.memory.open(encoding="utf-8-sig", errors="replace") as memory:
                    summary = report(boot, memory)
            else:
                summary = report(boot)
    except (OSError, ValueError) as error:
        parser.error("Cannot read Boot session or memory file: " + type(error).__name__)
    print(json.dumps(summary, indent=2))
