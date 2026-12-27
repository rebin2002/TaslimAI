"""Adjust the timestamps of a single visible performance. Never edit the approved voice."""
import os
import subprocess
import sys
import wave

import cv2
import numpy as np

FPS = 25
cv2.setNumThreads(1)
CASCADE = os.path.join(getattr(getattr(cv2, 'data', None), 'haarcascades',
                               '/usr/share/opencv4/haarcascades'), 'haarcascade_frontalface_default.xml')


def envelope(path, count):
    with wave.open(path, 'rb') as voice:
        if voice.getnchannels() != 1 or voice.getsampwidth() != 2:
            return None
        size = voice.getframerate() // FPS
        x = np.frombuffer(voice.readframes(count * size), '<i2').astype(float)
    frames = np.pad(x, (0, count * size - len(x))).reshape((count, size))
    rms = np.sqrt(np.mean(frames * frames, axis=1))
    peak = np.percentile(rms, 94)
    if peak < 80:
        return None
    return np.minimum(1., np.sqrt(rms / peak))


def measure(frames):
    # Reject crowds, profile views, cuts and faces too small for reliable flow.
    detector = cv2.CascadeClassifier(CASCADE)
    if detector.empty():
        return None
    boxes = []
    for i in range(0, len(frames), 8):
        faces = detector.detectMultiScale(frames[i], 1.1, 5, minSize=(58, 58))
        if len(faces) > 1:
            return None
        if len(faces):
            boxes.append([i, *faces[0]])
    if len(boxes) < .68 * (len(frames) / 8):
        return None
    boxes = np.asarray(boxes, dtype=float)
    if np.max(np.diff(boxes[:, 0])) > 32 or np.max(np.abs(np.diff(boxes[:, 1:], axis=0)) / boxes[:-1, 3:4]) > .38:
        return None
    coords = np.array([np.interp(np.arange(len(frames)), boxes[:, 0], c) for c in boxes[:, 1:].T]).T
    values = []
    prev = None
    for img, (x, y, w, h) in zip(frames, coords):
        face = cv2.resize(img[round(y):round(y+h), round(x):round(x+w)], (104, 104))
        if prev is not None:
            flow = cv2.calcOpticalFlowFarneback(prev, face, None, .5, 2, 11, 2, 5, 1.1, 0)
            # Subtract head translation using nose and cheeks, then measure jaw and lip motion.
            base = np.median(flow[46:66, 20:84], axis=(0, 1))
            motion = np.linalg.norm(flow[69:90, 29:75] - base, axis=2)
            background = np.linalg.norm(flow[48:68, 14:90] - base, axis=2)
            values.append(max(0., np.percentile(motion, 78) - np.median(background)))
        prev = face
    energy = np.array([values[0]] + values)
    scale = np.percentile(energy, 90)
    if scale < .28:
        return None
    return np.minimum(1., energy / scale)


def alignment(voice, mouth):
    # Local correlation with smooth timing changes. Positive lag means the mouth is late.
    n = len(voice)
    smooth = np.array([1., 2., 3., 2., 1.]) / 9
    v, m = (np.convolve(x, smooth, 'same') for x in (voice, mouth))
    knots = np.arange(0, n, 25)
    if n - knots[-1] < 12:
        knots = knots[:-1]
    knots = np.append(knots, n)
    scores = []
    lags = np.arange(-7, 8)
    for k in knots:
        idx = np.arange(max(7, k-36), min(n-7, k+36))
        a = v[idx]
        b = m[idx[:, None] + lags]
        if a.std() < .095 or b.std() < .10:
            scores.append(np.zeros(len(lags)))
            continue
        scores.append(np.mean((a-a.mean())[:, None] * (b-b.mean(axis=0)), axis=0)
                      / (a.std() * np.maximum(.06, b.std(axis=0))))
    scores = np.array(scores)
    # Local shifts may differ by at most three frames per second. Audio is immutable.
    penalty = np.abs(lags) * .022
    best = scores[0] - penalty
    back = []
    for width, row in zip(np.diff(knots), scores[1:]):
        distance = np.abs(lags[:, None] - lags)
        candidates = best[:, None] - np.where(distance <= max(1, width * .12), distance * .085, 1000)
        back.append(candidates.argmax(axis=0))
        best = candidates.max(axis=0) + row - penalty
    path = [best.argmax()]
    for pointers in reversed(back):
        path.append(pointers[path[-1]])
    path = path[::-1]
    confidence = scores[np.arange(len(scores)), path]
    if confidence.mean() < .38 or np.mean(confidence - scores[:, 7]) < .09:
        return None
    # Do not move the outer endpoints. Ease the correction in and out.
    shift = lags[path].astype(float)
    shift[0] = shift[-1] = 0.
    if not shift.any():
        return None
    return knots, shift


def retime(seconds, ffmpeg, limit):
    n = seconds * FPS
    voice = envelope('voice.wav', n)
    if voice is None:
        return False
    base = [ffmpeg, '-nostdin', '-loglevel', 'error', '-threads', '2', '-protocol_whitelist', 'file',
            '-f', 'mov', '-i', 'picture.mp4', '-map', '0:v:0', '-an', '-filter_threads', '1']
    raw = subprocess.run(base + ['-vf', 'fps=25,scale=384:384:force_original_aspect_ratio=decrease,'
                         'pad=384:384:(ow-iw)/2:(oh-ih)/2,format=gray', '-frames:v', str(n),
                         '-f', 'rawvideo', 'pipe:1'], check=True, stdout=subprocess.PIPE).stdout
    if len(raw) != n * 384 * 384:
        return False
    activity = measure(np.frombuffer(raw, np.uint8).reshape(n, 384, 384))
    if activity is None:
        return False
    result = alignment(voice, activity)
    if result is None:
        return False
    knots, shift = result
    # Piecewise linear mapping of input frame numbers to display times, then sample at 25 fps.
    expr = 'N'
    for start, width, delta in zip(knots, np.diff(knots), np.diff(shift)):
        if delta:
            expr += f'-({delta:.2f})*clip(N-{start},0,{width})/{width}'
    filters = f"fps=25,settb=1/25000,setpts='({expr})*1000',fps=25,tpad=stop_mode=clone:stop_duration=0.08"
    subprocess.run(base + ['-vf', filters, '-frames:v', str(n), '-c:v', 'libx264', '-threads', '2',
                   '-preset', 'veryfast', '-crf', '16', '-pix_fmt', 'yuv420p', '-movflags', '+faststart',
                   '-fs', str(limit), 'aligned.mp4'], check=True)
    return 0 < os.path.getsize('aligned.mp4') < limit


def self_test():
    assert not cv2.CascadeClassifier(CASCADE).empty()
    signal = np.zeros(200)
    for begin, end in [(14, 35), (49, 61), (75, 99), (114, 126), (144, 173)]:
        signal[begin:end] = 1
    assert alignment(signal, signal) is None
    assert alignment(signal, np.zeros(200)) is None
    knots, shift = alignment(signal, np.roll(signal, 4))
    assert np.all(shift[1:-1] == 4)
    assert shift[0] == shift[-1] == 0
    assert np.all(np.diff(knots - shift) > 0)


if __name__ == '__main__':
    duration = int(sys.argv[1])
    if not (4 <= duration <= 30 and retime(duration, sys.argv[2], int(sys.argv[3]))):
        sys.exit(2)
