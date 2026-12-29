"use client";

import { useEffect, useRef, useState } from "react";
import { Pause, Play, Volume2, VolumeX } from "lucide-react";
import type { MovieDialogueLine } from "@/lib/api";
import { assetFileUrl } from "@/lib/apiBase";
import { movieDialogueLabel } from "@/lib/movieDialogueLabels";
import { loadPreviewVoices, MoviePreviewAudio, type PreviewVoiceCue } from "@/lib/moviePreviewAudio";
import { useLocale } from "./LocaleProvider";
import styles from "./MovieDialogueRoom.module.css";

export function MovieVoicedPreview({ picture, lines, mixed }: { picture: string; lines: MovieDialogueLine[]; mixed?:boolean }) {
  const cues = lines.filter(line => line.selectedTakeId).map(line => ({
    asset: line.takes.find(take => take.id === line.selectedTakeId)?.assetId ?? null,
    start: line.startMilliseconds / 1000,
    end: line.endMilliseconds / 1000,
  }));
  return <PreviewPlayer key={JSON.stringify([picture, cues, mixed])} picture={picture} cues={cues} mixed={mixed} />;
}

function PreviewPlayer({ picture, cues, mixed }: { picture: string; cues: PreviewVoiceCue[]; mixed?:boolean }) {
  const { locale, languagePackId } = useLocale();
  const label = (key: Parameters<typeof movieDialogueLabel>[1]) => movieDialogueLabel(languagePackId === "zh-CN" ? "zh-CN" : locale, key);
  const player = useRef<HTMLVideoElement>(null);
  const audio = useRef<MoviePreviewAudio | null>(null);
  // The keyed player lives for this exact picture, selection and cue timing.
  const [score] = useState(cues);
  const [buffers, setBuffers] = useState<Map<string, AudioBuffer> | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [loadFailed, setLoadFailed] = useState(false);
  const [playFailed, setPlayFailed] = useState(false);
  const [active, setActive] = useState(false);
  const [playing, setPlaying] = useState(false);
  const [muted, setMuted] = useState(false);
  const waiting = useRef(true);

  useEffect(() => {
    const controller = new AbortController();
    void loadPreviewVoices(score, controller.signal).then(loaded => {
      if (!controller.signal.aborted) setBuffers(loaded);
    }).catch(() => {
      if (!controller.signal.aborted) {
        setLoadFailed(true);
        controller.abort();
      }
    });
    return () => {
      controller.abort();
      audio.current?.close();
      audio.current = null;
    };
  }, [score, attempt]);

  function failPlayback(video: HTMLVideoElement) {
    video.pause();
    const track = audio.current;
    audio.current = null;
    track?.close();
    setActive(false);
    setPlaying(false);
    setPlayFailed(true);
  }

  async function play() {
    const video = player.current;
    if (!video || !buffers) return;
    setPlayFailed(false);
    try {
      // Start both clocks in this click. Native video controls alone may only unlock the picture.
      if (!audio.current) {
        const context = new AudioContext();
        // This player auditions editable takes. The separate shot player plays
        // the baked mix. Never play the previously rendered dialogue twice.
        if (mixed) context.createMediaElementSource(video);
        audio.current = new MoviePreviewAudio(context, score, buffers);
      }
      const track = audio.current;
      track.context.onstatechange = () => {
        if (audio.current === track && track.context.state !== "running" && !video.paused) failPlayback(video);
      };
      if (video.ended) video.currentTime = 0;
      await Promise.all([track.context.resume(), video.play()]);
      if (audio.current !== track) return;
      if (track.context.state !== "running") { failPlayback(video); return; }
      setActive(true);
      if (!waiting.current) track.sync(video);
    } catch {
      if (player.current === video) failPlayback(video);
    }
  }

  return <section className={styles.preview}>
    <h4>{label("preview")}</h4>
    <div className={styles.previewPlayer}>
      <video ref={player} className="movie-production-output" controls={active} playsInline preload="metadata"
        aria-label={label("preview")} src={assetFileUrl(picture, true)}
        onPlay={e => {
          if (active && audio.current?.context.state !== "running") failPlayback(e.currentTarget);
        }}
        onPlaying={e => {
          waiting.current = false;
          setPlaying(true);
          audio.current?.sync(e.currentTarget);
        }}
        onTimeUpdate={e => { if (!waiting.current) audio.current?.sync(e.currentTarget); }}
        onWaiting={() => { waiting.current = true; audio.current?.stop(); }}
        onSeeking={() => audio.current?.stop()}
        onSeeked={e => { if (!waiting.current) audio.current?.sync(e.currentTarget); }}
        onPause={() => { waiting.current = true; setPlaying(false); audio.current?.stop(); }}
        onEnded={() => { waiting.current = true; setPlaying(false); audio.current?.stop(); }}
        onRateChange={e => { if (!waiting.current) audio.current?.sync(e.currentTarget); }}
        onVolumeChange={e => { setMuted(e.currentTarget.muted); audio.current?.setVolume(e.currentTarget); }} />
      <div className={active ? styles.actions : styles.previewStart}>
        {loadFailed
          ? <button type="button" className="movie-workspace-button is-secondary" onClick={() => { setLoadFailed(false); setAttempt(n => n + 1); }}>{label("retryAudio")}</button>
          : <button type="button" className="movie-workspace-button is-primary" disabled={!buffers}
              onClick={() => playing ? player.current?.pause() : void play()}>
            {playing ? <Pause size={16} aria-hidden="true" /> : <Play size={16} aria-hidden="true" />}
            {label(playing ? "pausePreview" : "playVoicedPreview")}
          </button>}
        {active && <button type="button" className="movie-workspace-button is-secondary" onClick={() => {
          if (player.current) player.current.muted = !player.current.muted;
        }}>{muted ? <VolumeX size={16} aria-hidden="true" /> : <Volume2 size={16} aria-hidden="true" />}
          {label(muted ? "unmutePreview" : "mutePreview")}
        </button>}
      </div>
    </div>
    {!buffers && <p role="status">{label(loadFailed ? "audioLoadError" : "preparingAudio")}</p>}
    {playFailed && <p role="status">{label("audioPlayError")}</p>}
  </section>;
}
