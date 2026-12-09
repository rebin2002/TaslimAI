import { describe, expect, it, vi } from "vitest";
import { MoviePreviewAudio, type PreviewVoiceCue } from "./moviePreviewAudio";

function setup() {
  const gain = { gain: { value: 1 }, connect: vi.fn(), disconnect: vi.fn() };
  const makeSource = () => ({ connect: vi.fn(), disconnect: vi.fn(), start: vi.fn(), stop: vi.fn(), playbackRate: { value: 1 } });
  const context = { state: "running", currentTime: 10, createGain: () => gain, createBufferSource: vi.fn(makeSource), close: vi.fn(async () => {}) };
  const cues: PreviewVoiceCue[] = [{ asset: "one", start: 0, end: 5 }, { asset: "two", start: 1.5, end: 2.5 }];
  const buffers = new Map([["one", { duration: 2 }], ["two", { duration: 3 }]]) as Map<string, AudioBuffer>;
  const engine = new MoviePreviewAudio(context as unknown as AudioContext, cues, buffers);
  const video = { paused: false, ended: false, seeking: false, readyState: 4, currentTime: 0, playbackRate: 1, muted: false, volume: 0.7 };
  const sync = () => engine.sync(video as HTMLVideoElement);
  const sources = () => context.createBufferSource.mock.results.map(result => result.value);
  return { context, engine, gain, video, sync, sources };
}

describe("voiced picture playback", () => {
  it("plays the short recording once, schedules the overlapping line and trims its end to its own cue", () => {
    const { context, gain, video, sync, sources } = setup();
    sync();
    expect(sources()[0].start).toHaveBeenCalledWith(10, 0, 2);
    expect(sources()[1].start).toHaveBeenCalledWith(11.5, 0, 1);
    expect(gain.gain.value).toBe(0.7);
    context.currentTime += 3;
    video.currentTime = 3;
    sync();
    expect(sources()).toHaveLength(2);
  });

  it("stops during a seek, resynchronizes at the new speed and honors mute", () => {
    const { engine, video, sync, sources, gain, context } = setup();
    sync();
    video.seeking = true;
    sync();
    expect(sources().every(source => source.stop.mock.calls.length === 1)).toBe(true);
    video.seeking = false;
    video.currentTime = 1;
    video.playbackRate = 2;
    sync();
    expect(sources()[2].start).toHaveBeenCalledWith(10, 1, 1);
    expect(sources()[3].start).toHaveBeenCalledWith(10.25, 0, 1);
    expect(sources()[3].playbackRate.value).toBe(2);
    video.muted = true;
    engine.setVolume(video as HTMLVideoElement);
    expect(gain.gain.value).toBe(0);
    engine.close();
    expect(context.close).toHaveBeenCalledOnce();
  });
});
