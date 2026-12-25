"""Run with /usr/bin/python3 apps/api.Tests/test_sorani_timing.py on the API media stack."""
import os
from pathlib import Path
import runpy
import tempfile
import unittest
import wave

import numpy as np

timing = runpy.run_path(str(Path(__file__).resolve().parents[1] / "api/Benchmarking/sorani_timing.py"))
rate = timing["RATE"]


class TimingTests(unittest.TestCase):
    def test_silence_rejected(self):
        with self.assertRaises(timing["Mismatch"]):
            timing["spectrum"](np.zeros(2*rate))

    def test_changed_opening_keeps_both_phrases_and_aligns_the_ending(self):
        t = np.arange(5*rate) / rate
        ref = np.zeros(len(t), dtype="<i2")
        ref[rate//4:rate] = 9000*np.sin(2*np.pi*320*t[:3*rate//4])
        sweep = 9500*np.sin(2*np.pi*(190*t + 720*t*t))
        ref[5*rate//2:4*rate] = sweep[:3*rate//2]
        native = np.zeros_like(ref)
        native[rate//4:3*rate//4] = 7500*np.sin(2*np.pi*580*t[:rate//2])
        native[3*rate//4:9*rate//4] = ref[5*rate//2:4*rate]
        with self.assertRaises(timing["Mismatch"]):
            timing["match"](ref, native)
        times = np.arange(126)/25
        track, knots, points = timing["recover_ending"](ref, native, times)
        np.testing.assert_array_equal(track[track != 0], ref[ref != 0])
        self.assertTrue(np.all(np.diff(points) > 0))
        self.assertAlmostEqual(points[-1], times[-2])
        onset = track.tobytes().find(ref[5*rate//2:4*rate].tobytes()) / (2*rate)
        self.assertAlmostEqual(onset, np.interp(.70, times[knots], points), delta=.06)
        # A different recording cannot become a preview on duration alone.
        with self.assertRaises(timing["Mismatch"]):
            timing["recover_ending"](ref, native[::-1], times)

    def test_phrase_offsets_never_cut_speech(self):
        ref = np.zeros(3*rate, dtype="<i2")
        ref[rate//4:rate] = 3000
        ref[2*rate:2*rate+rate//2] = -2000
        positions = np.r_[25:100, 200:250]
        generated = positions + np.where(positions < 100, 18, -13)
        track, _ = timing["place_audio"](ref, len(ref), positions, generated, np.ones(len(positions), bool))
        np.testing.assert_array_equal(track[track != 0], ref[ref != 0])
        self.assertLess(np.flatnonzero(track < 0)[0], 2*rate)

    def test_variable_timing_preserves_every_frame_and_reference(self):
        # Synthetic frequency sweeps, no voices, provider traffic or credentials.
        with tempfile.TemporaryDirectory() as d:
            previous = os.getcwd()
            os.chdir(d)
            try:
                t = np.arange(rate*3) / rate
                signal = 8000 * np.sin(2*np.pi*(240*t + 320*t*t))
                ref = np.where((t > .25) & (t < 2.65), signal, 0).astype("<i2")
                with wave.open("voice.wav", "wb") as f:
                    f.setparams((1, 2, rate, 0, "NONE", ""))
                    f.writeframes(ref.tobytes())
                timing["run"]("ffmpeg", "-f", "lavfi", "-i", "color=size=320x180:rate=25:duration=3",
                              "-i", "voice.wav", "-af", "atempo=1.07,adelay=130,apad", "-t", "3",
                              "-c:v", "libx264", "-bf", "0", "-c:a", "aac", "source.mp4")
                self.assertFalse(timing["render"]())
                pts, _, hashes = timing["packets"]("timed.mp4")
                self.assertEqual(len(hashes), 75)
                self.assertGreater(np.ptp(np.diff(pts)), 1)
                out = np.fromfile("aligned.pcm", "<i2")
                np.testing.assert_array_equal(out[out != 0], ref[ref != 0])
            finally:
                os.chdir(previous)


if __name__ == "__main__":
    unittest.main()
