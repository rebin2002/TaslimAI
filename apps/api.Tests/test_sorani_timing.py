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
                timing["render"]()
                pts, _, hashes = timing["packets"]("timed.mp4")
                self.assertEqual(len(hashes), 75)
                self.assertGreater(np.ptp(np.diff(pts)), 1)
                out = np.fromfile("aligned.pcm", "<i2")
                np.testing.assert_array_equal(out[out != 0], ref[ref != 0])
            finally:
                os.chdir(previous)


if __name__ == "__main__":
    unittest.main()
