"""Validate comparison captures and turn them into joinable CSV summaries."""

import argparse
from array import array
from bisect import bisect_right
import cmath
import csv
import json
import math
from pathlib import Path
import statistics
import struct


RATE = 48000
WINDOW = RATE // 100
FLOOR = 1e-6
FEATURES = ("panning", "distance", "air", "occlusion")
OCCLUSION_CHECKS = ("blocked_minus_near_rms_db", "blocked_minus_near_200hz_db", "blocked_minus_near_7900hz_db")


def feature_cases(mode, renderer):
    if mode == "combined":
        return ("panning", "combined", "combined-bands") if renderer == "current" else ("panning", "combined")
    return FEATURES


def read_csv(path):
    with path.open(newline="", encoding="utf-8-sig") as stream:
        return list(csv.DictReader(stream))


def write_csv(path, rows):
    if rows:
        with path.open("w", newline="", encoding="utf-8") as stream:
            writer = csv.DictWriter(stream, fieldnames=rows[0])
            writer.writeheader()
            writer.writerows(rows)


def wave_samples(path):
    raw = path.read_bytes()
    if len(raw) < 44 or raw[:4] != b"RIFF" or raw[8:16] != b"WAVEfmt " or raw[36:40] != b"data":
        raise ValueError(f"Unexpected WAV container: {path}")
    format_size, format_code, channels, rate, byte_rate, align, bits = struct.unpack_from("<IHHIIHH", raw, 16)
    size = len(raw) - 44
    if (format_size, format_code, channels, rate, byte_rate, align, bits) != (16, 3, 2, RATE, RATE * 8, 8, 32):
        raise ValueError(f"Expected 48 kHz stereo float WAV: {path}")
    if size < WINDOW * 8 or size % 8 or struct.unpack_from("<I", raw, 40)[0] != size:
        raise ValueError(f"Invalid audio payload length: {path}")
    signal = array("f")
    signal.frombytes(raw[44:])
    if any(not math.isfinite(x) for x in signal) or max(map(abs, signal)) >= 1:
        raise ValueError(f"Clipped or invalid signal: {path}")
    return signal[0::2], signal[1::2]


def db(amplitude):
    return 20 * math.log10(max(FLOOR, amplitude))


def levels(left, right):
    if not left or len(left) != len(right):
        raise ValueError("Empty or misaligned measurement window.")
    l_power = sum(x * x for x in left) / len(left)
    r_power = sum(x * x for x in right) / len(right)
    total = l_power + r_power
    if total <= FLOOR ** 2:
        raise ValueError("Both output channels are silent.")
    l_rms, r_rms = math.sqrt(l_power), math.sqrt(r_power)
    return {"l_rms": l_rms, "r_rms": r_rms, "l_minus_r_db": db(l_rms) - db(r_rms),
            "right_power_pct": 100 * r_power / total, "stereo_rms_dbfs": db(math.sqrt(total / 2))}


def angular_rows(directory, context):
    data = read_csv(directory / "angles.csv")
    grid = {(int(r["azimuth_deg"]), int(r["elevation_deg"])) for r in data}
    if len(data) != 36 or grid != {(az, el) for az in range(-180, 180, 30) for el in (-45, 0, 45)}:
        raise ValueError(f"Incomplete or duplicate direction grid: {directory}")
    for row in data:
        channels = wave_samples(directory / (row["file"] + ".wav"))
        samples = RATE // 4
        yield context | {"azimuth_deg": int(row["azimuth_deg"]), "elevation_deg": int(row["elevation_deg"])} | levels(
            *(channel[:samples] for channel in channels))


def highpass(channel):
    # Windowed-sinc high-pass of the capture, with a cutoff above the probe's highest line (7.9 kHz).
    radius = 24
    cutoff = 11000 / RATE
    coefficients = []
    for k in range(-radius, radius + 1):
        lowpass = math.sin(2 * math.pi * cutoff * k) / (math.pi * k) if k else 2 * cutoff
        window = 0.54 + 0.46 * math.cos(math.pi * k / radius)
        coefficients.append(((1 if k == 0 else 0) - lowpass) * window)
    return [0.0] * radius + [sum(coeff * x for coeff, x in zip(coefficients, channel[i-radius:i+radius+1]))
                             for i in range(radius, len(channel)-radius)] + [0.0] * radius


def motion_rows(directory, context):
    summaries, traces = [], []
    events = read_csv(directory / "motion_events.csv")
    for file in ("step_1", "step_2", "step_3", "circle"):
        captures = [event for event in events if event["file"] == file]
        circle = file == "circle"
        expected = ("start", "stop") if circle else ("command", "command")
        if not captures or (captures[0]["event"], captures[-1]["event"]) != expected:
            raise ValueError(f"Incomplete motion events for {file}.")
        block = int(context["buffer_frames"])
        block_data = read_csv(directory / (file + "_blocks.csv"))
        block_times = [float(row["dsp_time_s"]) for row in block_data]
        event_times = [float(event["dsp_time_s"]) for event in captures]
        if not block_times or any(not math.isfinite(t) for t in block_times + event_times):
            raise ValueError(f"Invalid DSP clock data for {file}.")
        if any(int(row["first_sample"]) != i * block or abs(t - block_times[0] - i * block / RATE) > 2 / RATE
               for i, (row, t) in enumerate(zip(block_data, block_times))):
            raise ValueError(f"Non-contiguous timestamped audio blocks for {file}.")
        channels = wave_samples(directory / (file + ".wav"))
        if len(channels[0]) != len(block_times) * block:
            raise ValueError(f"Mismatched WAV and block count for {file}.")
        start = event_times[0] - block_times[0]
        end = (event_times[-1] - block_times[0]) if circle else start + 0.20
        if start < 0.15 or end + 0.05 > len(channels[0]) / RATE or event_times != sorted(event_times):
            raise ValueError(f"Missing motion lead-in, transition or tail for {file}.")

        filtered = [highpass(channel) for channel in channels]
        trace = []
        for i in range(0, len(channels[0]) - WINDOW + 1, WINDOW):
            center = (i + WINDOW / 2) / RATE
            event_index = bisect_right(event_times, block_times[0] + center) - 1
            azimuth = (-90 if circle else -60) if event_index < 0 else float(captures[event_index]["azimuth_deg"])
            high_peak = max(abs(x) for channel in filtered for x in channel[i:i+WINDOW])
            trace.append(context | {"motion": file, "relative_ms": (center - start) * 1000,
                                    "commanded_azimuth_deg": azimuth} |
                         levels(*(channel[i:i+WINDOW] for channel in channels)) | {"high_band_peak_dbfs": db(high_peak)})
        traces.extend(trace)

        active = [row for row in trace if -10 <= row["relative_ms"] <= (end - start) * 1000 + 30]
        before = [row for row in trace if -140 <= row["relative_ms"] <= -40]
        after = [row for row in trace if end + 0.05 <= start + row["relative_ms"] / 1000 < len(channels[0]) / RATE - 0.01]
        if not before or not after or len(active) < 3:
            raise ValueError(f"Insufficient analysis windows for {file}.")
        baseline_peak = max(row["high_band_peak_dbfs"] for row in before + after)
        high_peak = max(row["high_band_peak_dbfs"] for row in active)
        level_jump = max(abs(b["stereo_rms_dbfs"] - a["stereo_rms_dbfs"]) for a, b in zip(active, active[1:]))
        right_jump = max(abs(b["right_power_pct"] - a["right_power_pct"]) for a, b in zip(active, active[1:]))
        settle_ms = None
        share_delta = None
        if not circle:
            target = statistics.median(row["right_power_pct"] for row in after)
            target_level = statistics.median(row["stereo_rms_dbfs"] for row in after)
            share_delta = target - statistics.median(row["right_power_pct"] for row in before)
            for i, row in enumerate(active[:-2]):
                if row["relative_ms"] >= 0 and all(abs(w["right_power_pct"] - target) <= 5 and
                        abs(w["stereo_rms_dbfs"] - target_level) <= 0.5 for w in active[i:i+3]):
                    settle_ms = row["relative_ms"]
                    break
        summaries.append(context | {"motion": file, "max_adjacent_level_jump_db": level_jump,
                                   "max_adjacent_right_power_jump_pp": right_jump, "step_right_power_change_pp": share_delta,
                                   "high_band_peak_dbfs": high_peak, "high_band_excess_db": high_peak - baseline_peak,
                                   "step_settle_ms": settle_ms})
    return summaries, traces


def cpu_rows(directory, context, counts, repeats):
    rows = []
    for count in counts:
        for motion in ("static", "moving"):
            for repeat in range(1, repeats + 1):
                case = directory / f"{count:02d}_{motion}_{repeat:02d}"
                if not (case / "complete.txt").is_file():
                    raise ValueError(f"Missing completed CPU run: {case}")
                observations = read_csv(case / "voices.csv")
                voices = [int(row["real_voices"]) for row in observations]
                frames = read_csv(case / "dsp_cpu_frames.csv")
                values = [float(row["dsp_cpu_pct"]) for row in frames]
                if (len(voices) < 30 or set(voices) != {count} or len(values) < 30 or
                        any(not math.isfinite(x) or x < 0 for x in values) or
                        any(int(row["requested_voices"]) != count or int(row["moving"]) != (motion == "moving")
                            for row in observations)):
                    raise ValueError(f"Invalid voice or DSP CPU data: {case}")
                values.sort()
                rows.append(context | {"requested_voices": count, "motion": motion, "repeat": repeat,
                                       "voice_observations": len(voices), "min_real_voices": min(voices),
                                       "max_real_voices": max(voices), "profiler_frames": len(values),
                                       "dsp_cpu_median_pct": statistics.median(values),
                                       "dsp_cpu_p95_pct": values[math.ceil(0.95 * len(values)) - 1]})
    return rows


def tone_db(channels, frequency):
    frames = RATE // 4
    # The probe repeats every 10 ms. Fold 25 periods before taking the tone projection.
    basis = [cmath.exp(-2j * math.pi * frequency * i / RATE) for i in range(WINDOW)]
    energy = sum(abs(sum(sum(channel[i:frames:WINDOW]) * b for i, b in enumerate(basis))) ** 2
                 for channel in channels)
    return db(math.sqrt(energy) / frames)


def feature_signal(directory, renderer, buffer_size, feature):
    names = {"panning": ("left", "right"), "distance": ("near", "far"), "air": ("near", "far"),
             "occlusion": ("clear", "blocked"), "combined": ("near", "far"), "combined-bands": ("near", "far")}
    if not (directory / "complete.txt").is_file():
        raise ValueError(f"Missing feature signal run: {directory}")
    first, second = (wave_samples(directory / f"{name}.wav") for name in names[feature])
    initial, final = (levels(*(channel[:RATE // 4] for channel in wave)) for wave in (first, second))
    total_delta = final["stereo_rms_dbfs"] - initial["stereo_rms_dbfs"]
    low_delta = tone_db(second, 200) - tone_db(first, 200)
    high_delta = tone_db(second, 7900) - tone_db(first, 7900)
    checks = {
        "panning": initial["l_minus_r_db"] > 2 and final["l_minus_r_db"] < -2,
        "distance": abs(total_delta - 20 * math.log10(8 / 32)) < 0.3 and abs(high_delta - low_delta) < 0.3,
        "air": high_delta < low_delta - 0.05,
        "occlusion": abs(low_delta + 12) < 1.0 and total_delta < -10,
    }
    blocked_metrics = {}
    if feature in ("combined", "combined-bands"):
        blocked = wave_samples(directory / "blocked.wav")
        blocked_total = levels(*(channel[:RATE // 4] for channel in blocked))["stereo_rms_dbfs"]
        blocked_low = tone_db(blocked, 200) - tone_db(first, 200)
        blocked_high = tone_db(blocked, 7900) - tone_db(first, 7900)
        blocked_metrics = dict(zip(OCCLUSION_CHECKS, (
            blocked_total - initial["stereo_rms_dbfs"], blocked_low, blocked_high
        ), strict=True))
        passed = (abs(low_delta - 20 * math.log10(8 / 32)) < 0.3 and high_delta < low_delta - 0.05
                  and abs(blocked_low + 12) < 1.0 and blocked_metrics["blocked_minus_near_rms_db"] < -10)
    else:
        passed = checks[feature]
    return {"renderer": renderer, "buffer_frames": buffer_size, "feature": feature,
            "first_l_minus_r_db": initial["l_minus_r_db"], "second_l_minus_r_db": final["l_minus_r_db"],
            "first_stereo_rms_dbfs": initial["stereo_rms_dbfs"], "second_stereo_rms_dbfs": final["stereo_rms_dbfs"],
            "second_minus_first_rms_db": total_delta, "second_minus_first_200hz_db": low_delta,
            "second_minus_first_7900hz_db": high_delta, "passed": passed} | blocked_metrics


def feature_cpu_rows(cpu, context, counts, repeats, export_dsp, measure_mixer):
    dsp = {}
    if export_dsp or any(cpu.glob("*/dsp_cpu_frames.csv")):
        dsp = {(r["requested_voices"], r["motion"], r["repeat"]): r
               for r in cpu_rows(cpu, context, counts, repeats)}
    for count in counts:
        for motion in ("static", "moving"):
            for repeat in range(1, repeats + 1):
                case = cpu / f"{count:02d}_{motion}_{repeat:02d}"
                if not (case / "complete.txt").is_file() or not (case / "audio.raw").stat().st_size:
                    raise ValueError(f"Missing completed CPU recording: {case}")
                voices = read_csv(case / "voices.csv")
                if len(voices) < 30 or any(int(v["real_voices"]) != count or int(v["requested_voices"]) != count or
                        int(v["moving"]) != (motion == "moving") for v in voices):
                    raise ValueError(f"Incorrect real voice count: {case}")
                process, = read_csv(case / "process_cpu.csv")
                wall, cpu_seconds, cpu_pct = (float(process[k]) for k in ("wall_s", "cpu_s", "one_core_pct"))
                if not (math.isfinite(wall) and wall >= 5 and math.isfinite(cpu_seconds) and cpu_seconds > 0 and
                        math.isclose(cpu_pct, 100 * cpu_seconds / wall)):
                    raise ValueError(f"Invalid process CPU data: {case}")
                mixer_pct, mixer_cycles = None, None
                if measure_mixer:
                    mixer, = read_csv(case / "mixer_thread_cpu.csv")
                    mixer_wall, mixer_time, mixer_pct, mixer_cycles = (float(mixer[key]) for key in
                        ("wall_s", "cpu_s", "one_core_pct", "cycles_per_block"))
                    if not (math.isfinite(mixer_wall) and 4.8 <= mixer_wall <= 5.3 and
                            math.isfinite(mixer_time) and 0 <= mixer_time <= mixer_wall and
                            math.isclose(mixer_pct, 100 * mixer_time / mixer_wall) and
                            math.isfinite(mixer_cycles) and mixer_cycles > 0 and int(mixer["blocks"]) >= 30):
                        raise ValueError(f"Invalid Windows mixer thread CPU data: {case}")
                profile = dsp.get((count, motion, repeat), {})
                yield context | {"requested_voices": count, "motion": motion, "repeat": repeat,
                                 "process_cpu_one_core_pct": cpu_pct,
                                 "mixer_cpu_one_core_pct": mixer_pct, "mixer_cycles_per_block": mixer_cycles,
                                 "dsp_cpu_median_pct": profile.get("dsp_cpu_median_pct"),
                                 "dsp_cpu_p95_pct": profile.get("dsp_cpu_p95_pct")}


def analyze_features(run, metadata):
    checks, runs = [], []
    measure_mixer = any(run.glob("*/*/features/*/cpu/*/mixer_thread_cpu.csv"))
    for buffer_size in dict.fromkeys(metadata["buffers"]):
        for renderer in dict.fromkeys(metadata["renderers"]):
            directory = run / str(buffer_size) / renderer / "features"
            for feature in feature_cases(metadata["mode"], renderer):
                checks.append(feature_signal(directory / feature / "signal", renderer, buffer_size, feature))
                context = {"renderer": renderer, "buffer_frames": buffer_size, "feature": feature}
                cpu = directory / feature / "cpu"
                counts, repeats = dict.fromkeys(metadata["cpu_voices"]), metadata["cpu_repeats"]
                runs.extend(feature_cpu_rows(cpu, context, counts, repeats, metadata["profile_export"], measure_mixer))
    baseline = {(r["renderer"], r["buffer_frames"], r["requested_voices"], r["motion"], r["repeat"]): r
                for r in runs if r["feature"] == "panning"}
    for row in runs:
        ref = baseline[row["renderer"], row["buffer_frames"], row["requested_voices"], row["motion"], row["repeat"]]
        row["process_delta_vs_panning_pp"] = row["process_cpu_one_core_pct"] - ref["process_cpu_one_core_pct"]
        row["mixer_delta_vs_panning_pp"] = (row["mixer_cpu_one_core_pct"] - ref["mixer_cpu_one_core_pct"]
                                           if row["mixer_cpu_one_core_pct"] is not None else None)
        row["dsp_delta_vs_panning_pp"] = (row["dsp_cpu_median_pct"] - ref["dsp_cpu_median_pct"]
                                            if row["dsp_cpu_median_pct"] is not None else None)
    groups = {}
    for row in runs:
        key = tuple(row[field] for field in ("renderer", "buffer_frames", "feature", "requested_voices", "motion"))
        groups.setdefault(key, []).append(row)
    summary = []
    for key, group in groups.items():
        labels = ("renderer", "buffer_frames", "feature", "requested_voices", "motion")
        combined = dict(zip(labels, key)) | {"repeats": len(group)}
        for metric in ("mixer_cpu_one_core_pct", "mixer_delta_vs_panning_pp", "mixer_cycles_per_block",
                       "process_cpu_one_core_pct", "process_delta_vs_panning_pp", "dsp_cpu_median_pct",
                       "dsp_cpu_p95_pct", "dsp_delta_vs_panning_pp"):
            combined[metric] = statistics.median(row[metric] for row in group) if group[0][metric] is not None else None
        summary.append(combined)
    if metadata["mode"] == "combined":
        checks = [dict.fromkeys(OCCLUSION_CHECKS) | row for row in checks]
    write_csv(run / "feature_signal_checks.csv", checks)
    write_csv(run / "feature_cpu_runs.csv", runs)
    write_csv(run / "feature_cpu_summary.csv", summary)
    if not all(check["passed"] for check in checks):
        raise ValueError("One or more feature paths failed the output check. See feature_signal_checks.csv.")


def analyze(run):
    metadata = json.loads((run / "run.json").read_text(encoding="utf-8"))
    if metadata["mode"] in ("features", "combined"):
        analyze_features(run, metadata)
        return
    angles, motions, traces, cpu = [], [], [], []
    for renderer in dict.fromkeys(metadata["renderers"]):
        for buffer_size in dict.fromkeys(metadata["buffers"]):
            config = run / str(buffer_size) / renderer
            context = {"renderer": renderer, "buffer_frames": buffer_size}
            if metadata["mode"] != "cpu":
                signal = config / "signal"
                if not (signal / "complete.txt").is_file():
                    raise ValueError(f"Missing completed signal run: {signal}")
                angles.extend(angular_rows(signal, context))
                summaries, trace_data = motion_rows(signal, context)
                motions.extend(summaries)
                traces.extend(trace_data)
            if metadata["mode"] != "signal":
                cpu.extend(cpu_rows(config / "cpu", context, dict.fromkeys(metadata["cpu_voices"]), metadata["cpu_repeats"]))

    for filename, rows in (("angle_summary.csv", angles), ("motion_summary.csv", motions),
                           ("motion_trace.csv", traces), ("cpu_summary.csv", cpu)):
        write_csv(run / filename, rows)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    analyze(parser.parse_args().run)
