"""Offline Method 2. Process exactly one private MAGI-2 + KurdishTTS pair in cwd."""
import json
import subprocess
from fractions import Fraction

import numpy as np

RATE = 24000
HOP = RATE // 100
VIDEO = "source.mp4"
WAV = "voice.wav"
OUTPUT = "timed.mp4"


class Mismatch(Exception):
    """No defensible match. Keep the original clip available."""


def run(command, *args):
    return subprocess.run(["/usr/bin/" + command, "-v", "error", *args],
                          check=True, timeout=15, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, stderr=subprocess.DEVNULL).stdout


def media(path):
    return ["-protocol_whitelist", "file", "-threads", "2",
            "-f", "wav" if path == WAV else "mov", "-i", path]


def packets(path):
    # Check both the input and the stream copy. Refuse reordered/variable input
    # rather than applying a decode-order timing curve to presentation order.
    info = json.loads(run("ffprobe", "-select_streams", "v:0", "-show_entries",
                          "stream=codec_name,time_base,width,height:packet=pts,dts,duration,data_hash",
                          "-show_data_hash", "sha256", "-read_intervals", "%+#661",
                          "-of", "json", *media(path)))
    stream = info["streams"][0]
    rows = info["packets"]
    if (stream["codec_name"] != "h264" or stream["width"] > 2048
            or stream["height"] > 2048 or not 24 <= len(rows) <= 660
            or any(p["pts"] != p["dts"] for p in rows) or rows[0]["pts"] != 0):
        raise Mismatch()
    unit = float(Fraction(stream["time_base"]))
    times = np.array([p["pts"] for p in rows] + [rows[-1]["pts"] + rows[-1]["duration"]])
    if not 2 <= times[-1] * unit <= 11 or min(np.diff(times)) <= 0:
        raise Mismatch()
    return times, unit, [p["data_hash"] for p in rows]


def pcm(path):
    raw = run("ffmpeg", *media(path), "-map", "0:a:0", "-t", "11", "-ar", str(RATE),
              "-ac", "1", "-f", "s16le", "pipe:1")
    return np.frombuffer(raw, "<i2")


def spectrum(samples):
    # 30 ms Hann windows, 10 ms hop. Compare spectral envelopes so pitch
    # and gain differences between generated speech and the WAV are tolerated.
    frames = np.lib.stride_tricks.sliding_window_view(
        np.pad(samples.astype(float) / 32768, 360), 720)[::HOP]
    power = abs(np.fft.rfft(frames * np.hanning(720), 1024)) ** 2
    bins = np.round(np.geomspace(180, 8500, 21) * 1024 / RATE).astype(int)
    db = 10 * np.log10(1e-10 + np.add.reduceat(power, np.r_[0, bins], axis=1)[:, :-1])
    levels = np.maximum(db - db.max(), -56)
    energy = levels.max(axis=1)
    active = np.flatnonzero(energy > -28)
    if np.max(np.abs(samples.astype(float))) < 150 or len(active) < 30:
        raise Mismatch()
    span = np.arange(max(0, active[0] - 4), min(len(db), active[-1] + 5))
    return span, levels[span], energy


def match(ref, native, *, ending=False):
    """Monotonic dynamic time warping. Return matched 10 ms positions."""
    x, a, energy = spectrum(ref)
    y, b, _ = spectrum(native)
    if not ending and not 0.60 < len(x) / len(y) < 1.65:
        raise Mismatch()
    sq = (a*a).sum(1)[:, None] + (b*b).sum(1)[None, :] - 2 * (a @ b.T)
    dist = np.sqrt(np.maximum(sq, 0) / a.shape[1])
    # The horizontal continuation is a cumulative minimum after subtracting
    # the running cost. Vectorize a row to bound worker CPU time.
    skip = 2.0
    dp = np.full((len(a)+1, len(b)+1), np.inf)
    # For an ending, skip any unmatched generated prefix without assigning
    # its sounds to the first word. Still require the path to reach both ends.
    dp[0, 0] = 0
    if ending:
        dp[0, :] = 0
    for i, row in enumerate(dist):
        start = np.minimum(dp[i, :-1], dp[i, 1:] + skip) + row
        cost = np.cumsum(row + skip)
        dp[i+1, 1:] = cost + np.minimum.accumulate(start - cost)
    i, j = len(a), len(b)
    pairs = []
    while i and j:
        pairs.append((x[i-1], y[j-1], dist[i-1, j-1]))
        _, i, j = min((dp[i-1, j-1], i-1, j-1), (dp[i-1, j]+skip, i-1, j),
                      (dp[i, j-1]+skip, i, j-1))
    r, g, errors = np.array(pairs[::-1]).T
    voiced = energy[r.astype(int)] > -28
    mean_limit, tail_limit = (9, 13) if ending else (12, 17)
    if np.mean(errors[voiced]) > mean_limit or np.percentile(errors[voiced], 90) > tail_limit:
        raise Mismatch()
    return r.astype(int), g.astype(int), energy, voiced


def place_audio(ref, size, r, g, voiced):
    # Shift speech only into unused room at the edges. Never cut speech.
    # A small visual lead compensates for mouth preparation before phonation.
    signal = np.flatnonzero(np.abs(ref.astype(float)) >= 60)
    left = min(0, round(.05*RATE) - signal[0])
    right = max(size-len(ref), size - signal[-1] - round(.05*RATE))
    if left > right:
        raise Mismatch()
    desired = (g - r - 7.5) * HOP
    offset = int(np.clip(np.median(desired[voiced]), left, right))
    track = np.zeros(size, dtype="<i2")
    shifts = np.full(len(r), offset)
    # At long, truly quiet pauses, redistribute drift across the two phrases.
    # No cuts through consonants. Keep at least 90 ms of quiet at each gap.
    bounds = np.flatnonzero(np.diff(signal) >= .19 * RATE)
    cursor = 0
    for k in bounds:
        lo, hi = signal[k], signal[k+1]
        pos = r * HOP
        before = voiced & (pos < lo) & (pos > lo-RATE)
        after = voiced & (pos > hi) & (pos < hi+RATE)
        if min(before.sum(), after.sum()) < 15:
            continue
        if not cursor:
            offset = int(np.clip(np.median(desired[before]), left, right))
        change = int(np.clip(np.median(desired[after]) - offset,
                             max(round(.09*RATE) - (hi-lo), -.35*RATE), .35*RATE))
        new = min(offset + change, right)
        if abs(change) < .045 * RATE:
            continue
        cut = lo + int(.045 * RATE)
        start = max(cursor, -offset)
        track[start+offset:cut+offset] = ref[start:cut]
        shifts[(pos >= cursor) & (pos < cut)] = offset
        cursor = hi - int(.045 * RATE)
        offset = new
    start, end = max(cursor, -offset), min(len(ref), size-offset)
    track[start+offset:end+offset] = ref[start:end]
    shifts[r*HOP >= cursor] = offset
    return track, (r + shifts / HOP) / 100


def lip_signal(count):
    # Small central lower-face crop for the fixed frontal close-up prompt.
    # Teeth and an open mouth have higher local contrast than closed lips.
    raw = run("ffmpeg", *media(VIDEO), "-map", "0:v:0", "-an", "-frames:v", str(count),
              "-vf", "scale=256:144,crop=48:36:104:76,format=gray",
              "-vsync", "0", "-f", "rawvideo", "pipe:1")
    gray = np.frombuffer(raw, np.uint8).reshape(count, 36, 48).astype(float)
    # Locate the band with the most temporal variation. Ignore weak evidence.
    center = gray[:, :, 12:36]
    row = np.convolve(center.std(axis=0).mean(axis=1), np.ones(7), mode="valid").argmax()
    patch = center[:, row:row+7].reshape(count, -1)
    low, high = np.percentile(patch, [5, 95], axis=1)
    return high - low


def curve(times, g, target, energy, voiced, r, lip):
    """Fit a smooth bounded presentation shift and lock both endpoints."""
    last = times[-2]
    source = g / 100 - .075
    # Search near short spectral troughs for visible closures. Use only
    # clear local minima and limit their influence on the audio alignment.
    cues = []
    for j in np.flatnonzero((energy < -22) & (energy > -52)):
        if j < 10 or j+11 >= len(energy) or energy[j] != min(energy[j-4:j+5]):
            continue
        if max(energy[j-10:j]) < -17 or max(energy[j+1:j+11]) < -17:
            continue
        hit = r == j
        if not hit.any():
            continue
        near = np.where(abs(times[:-1] - np.median(source[hit])) <= .077)[0]
        if len(near) >= 3 and np.ptp(lip[near]) > 24:
            at = near[lip[near].argmin()]
            cues.append((times[at], np.median(target[hit]) - times[at]))
    step = max(2, round(.16 / times[1]))
    knots = np.r_[np.arange(0, len(times)-1-step//2, step), len(times)-2]
    t = times[knots]
    shifts = np.zeros(len(t))
    for i, point in enumerate(t[1:-1], 1):
        near = voiced & (abs(source-point) < .17)
        if not near.any():
            nearest = np.abs(source-point).argmin()
            weight = max(0, 1 - abs(point-source[nearest]) / .75)
            shifts[i] = (target[nearest]-source[nearest]) * weight
        else:
            shifts[i] = np.median((target-source)[near])
        for when, shift in cues:
            if abs(when-point) < .12:
                shifts[i] += .5 * np.clip(shift-shifts[i], -.045, .045)
    shifts[1:-1] = np.convolve(shifts, [.2, .6, .2], "valid")
    for i in range(1, len(t)-1):
        limit = .235 * (t[i]-t[i-1])
        shifts[i] = np.clip(shifts[i], shifts[i-1]-limit, shifts[i-1]+limit)
        room = .235 * (last - t[i])
        shifts[i] = np.clip(shifts[i], -room, room)
    residual = abs(np.interp(source, t, t+shifts)-target)
    if np.percentile(residual[voiced], 90) > .145:
        raise Mismatch()
    return knots, t + shifts


def recover_ending(ref, native, times):
    """Preview only. A changed opening can still leave a well matched last phrase."""
    size = round(times[-1] * RATE)
    if len(ref) > size:
        raise Mismatch()
    _, _, energy = spectrum(ref)
    speech = np.flatnonzero(energy > -38)
    gap = np.diff(speech).argmax()
    before, after = speech[gap:gap+2]
    if after - before < 40 or (energy[:before+1] > -28).sum() < 20:
        raise Mismatch()
    split = (before + after) // 2
    r, g, _, voiced = match(ref[split*HOP:], native, ending=True)
    source = g[voiced] / 100 - .05
    target = (r[voiced] + split) / 100
    # Require substantial, distinct voiced evidence at a consistent rate.
    # Don't rescue unrelated takes by simply stretching the entire track.
    if (min(len(np.unique(g[voiced])), len(np.unique(r[voiced]))) < 50
            or np.ptp(source) < .7 or np.ptp(target) < .7
            or np.ptp(target) < .35 * (speech[-1]-speech[0]) / 100):
        raise Mismatch()
    slope, offset = np.polyfit(source, target, 1)
    error = abs(slope * source + offset - target)
    if not .75 < slope < 1.3 or np.percentile(error, 90) > .085:
        raise Mismatch()
    start, stop = source[0], source[-1]
    if start < .25 or stop >= times[-2]:
        raise Mismatch()
    # Make room for the opening without dropping any words. Only remove
    # near-silence before the matched phrase, keeping 45 ms either side.
    signal = np.flatnonzero(np.abs(ref.astype(float)) >= 60)
    pad = round(.045 * RATE)
    needed = max(0, round((slope*start + offset - 1.25*start) * RATE))
    keep = np.ones(len(ref), dtype=bool)
    removed = min(needed, max(0, signal[0]-pad))
    keep[:removed] = False
    for k in np.flatnonzero(np.diff(signal) >= .19 * RATE):
        lo, hi = signal[k:k+2]
        if hi > (after+3)*HOP or removed >= needed:
            break
        length = min(needed-removed, hi-lo-2*pad)
        keep[lo+pad:lo+pad+length] = False
        removed += length
    track = np.zeros(size, dtype="<i2")
    track[:len(ref)-removed] = ref[keep]
    # Lock both endpoints. Never freeze, reverse, or invent a frame.
    knots = np.array([0, abs(times-start).argmin(), abs(times-stop).argmin(), len(times)-2])
    points = times[knots].copy()
    points[1:3] = slope*points[1:3] + offset - removed/RATE
    if min(np.diff(knots)) < 1:
        raise Mismatch()
    rates = np.diff(points) / np.diff(times[knots])
    if min(rates) < .60 or max(rates) > 2.15:
        raise Mismatch()
    return track, knots, points


def filter_string(knots, positions):
    # Use a sum of ramps, avoiding deeply nested FFmpeg expressions.
    parts = []
    for a, b, x, y in zip(knots, knots[1:], positions, positions[1:]):
        parts.append(f"clip(N-{a},0,{b-a})*{y-x}/{b-a}")
    return "setts=ts=round(" + "+".join(parts).replace(",", r"\,") + ")"


def render():
    pts, unit, hashes = packets(VIDEO)
    if not np.all(np.diff(pts) == pts[1]) or not 15 <= 1/(pts[1]*unit) <= 60:
        raise Mismatch()
    ref, native = pcm(WAV), pcm(VIDEO)
    size = round(pts[-1] * unit * RATE)
    if len(ref) > size + RATE//4 or abs(len(native)-size) > RATE//4:
        raise Mismatch()
    try:
        r, g, energy, voiced = match(ref, native)
        track, target = place_audio(ref, size, r, g, voiced)
        knots, times = curve(pts*unit, g, target, energy, voiced, r, lip_signal(len(hashes)))
        partial = False
    except Mismatch:
        track, knots, times = recover_ending(ref, native, pts*unit)
        partial = True
    track.tofile("aligned.pcm")
    timing = filter_string(knots, np.rint(times/unit).astype(int))
    run("ffmpeg", *media(VIDEO), "-f", "s16le", "-ar", str(RATE), "-ac", "1",
        "-i", "aligned.pcm", "-map", "0:v:0", "-map", "1:a:0", "-map_metadata", "-1",
        "-c:v", "copy", "-bsf:v", timing, "-c:a", "aac", "-b:a", "160k",
        "-metadata:s:a:0", "language=ckb", "-movflags", "+faststart", OUTPUT)
    out, tick, copied = packets(OUTPUT)
    if (copied != hashes or abs(out[-1]*tick-pts[-1]*unit) > .002
            or max(abs(out[knots]*tick-times)) > .002
            or abs(len(pcm(OUTPUT))-size) > RATE//20):
        raise Mismatch()
    return partial


if __name__ == "__main__":
    try:
        if render():
            raise SystemExit(3)  # Validated, but only the ending could be aligned.
    except Mismatch:
        raise SystemExit(2)
