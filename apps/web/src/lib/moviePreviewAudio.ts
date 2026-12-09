import { assetFileUrl } from "./apiBase";

export type PreviewVoiceCue = { asset: string | null; start: number; end: number };

export async function loadPreviewVoices(cues: PreviewVoiceCue[], signal: AbortSignal) {
  const assets = new Set(cues.map(cue => cue.asset));
  const decoder = new OfflineAudioContext(1, 1, 48000);
  const buffers = new Map<string, AudioBuffer>();
  await Promise.all(Array.from(assets, async asset => {
    if (!asset) throw new Error("Selected take has no recording");
    const response = await fetch(assetFileUrl(asset, true), { credentials: "include", signal });
    if (!response.ok) throw new Error("Voice recording unavailable");
    const buffer = await decoder.decodeAudioData(await response.arrayBuffer());
    signal.throwIfAborted();
    buffers.set(asset, buffer);
  }));
  return buffers;
}

/** Schedule against the picture clock, including any lines that start later in this shot. */
export class MoviePreviewAudio {
  private readonly gain: GainNode;
  private sources: AudioBufferSourceNode[] = [];
  private anchor: { pictureTime: number; audioTime: number; rate: number } | null = null;

  constructor(readonly context: AudioContext, private readonly cues: PreviewVoiceCue[], private readonly buffers: Map<string, AudioBuffer>) {
    this.gain = context.createGain();
    this.gain.connect(context.destination);
  }

  setVolume(video: HTMLVideoElement) {
    this.gain.gain.value = video.muted ? 0 : video.volume;
  }

  stop() {
    this.anchor = null;
    for (const source of this.sources) {
      source.stop();
      source.disconnect();
    }
    this.sources = [];
  }

  sync(video: HTMLVideoElement) {
    if (video.paused || video.ended || video.seeking || video.readyState < 3 || this.context.state !== "running") {
      this.stop();
      return;
    }
    const pictureTime = video.currentTime;
    const audioTime = this.context.currentTime;
    const rate = video.playbackRate;
    const anchor = this.anchor;
    if (anchor && anchor.rate === rate && Math.abs(pictureTime - anchor.pictureTime - (audioTime - anchor.audioTime) * rate) < 0.12) return;

    this.stop();
    if (rate <= 0) return;
    this.anchor = { pictureTime, audioTime, rate };
    this.setVolume(video);
    for (const cue of this.cues) {
      const buffer = cue.asset && this.buffers.get(cue.asset);
      if (!buffer) continue;
      const offset = Math.max(0, pictureTime - cue.start);
      const duration = Math.min(buffer.duration, cue.end - cue.start) - offset;
      if (duration <= 0) continue;
      const source = this.context.createBufferSource();
      source.buffer = buffer;
      source.playbackRate.value = rate;
      source.connect(this.gain);
      source.start(audioTime + Math.max(0, cue.start - pictureTime) / rate, offset, duration);
      this.sources.push(source);
    }
  }

  close() {
    this.stop();
    this.gain.disconnect();
    this.context.onstatechange = null;
    void this.context.close().catch(() => {});
  }
}
