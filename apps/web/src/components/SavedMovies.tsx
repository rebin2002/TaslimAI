"use client";

import Link from "next/link";
import { useEffect, useState } from "react";
import { useLocale } from "@/components/LocaleProvider";
import { api, type SavedMovie } from "@/lib/api";
import styles from "./SavedMovies.module.css";

export function SavedMovies({ workspaceId, onNew }: { workspaceId: string; onNew?: () => void }) {
  const { t } = useLocale();
  const [movies, setMovies] = useState<SavedMovie[] | null>(null);
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [limit, setLimit] = useState(6);

  useEffect(() => {
    const controller = new AbortController();
    void api.listSavedMovies(workspaceId, controller.signal).then((items) => {
      if (!controller.signal.aborted) setMovies(items);
    }).catch(() => {
      if (!controller.signal.aborted) setFailed(true);
    });
    return () => controller.abort();
  }, [workspaceId, attempt]);

  return <section className={styles.library} aria-labelledby="saved-movies-heading">
    <div className={styles.header}>
      <h2 id="saved-movies-heading">{t("movieLibrary.saved")}</h2>
      <a className="primary-button" href="#movie-new-brief" onClick={onNew}>{t("movieLibrary.new")}</a>
    </div>
    {failed ? <div role="alert">
      {t("movieLibrary.error")} <button type="button" className="secondary-button" onClick={() => {
        setFailed(false);
        setAttempt((previous) => previous + 1);
      }}>{t("movieLibrary.retry")}</button>
    </div> : movies === null ? <p role="status">{t("movieLibrary.loading")}</p>
      : movies.length === 0 ? <p>{t("movieLibrary.empty")}</p>
      : <ul className={styles.list}>{movies.slice(0, limit).map((movie) =>
        <li key={movie.id}><Link prefetch={false} className={styles.row} href={movie.mode === "Full"
          ? `/create/movie/${movie.id}/overview` : `/create/movie?quickMovieId=${movie.id}`}>
          <span><strong>{movie.title}</strong><small>{t(movie.mode === "Full" ? "movie.full" : "movie.quick")} · {movie.durationSeconds} {t("movie.seconds")}</small></span>
          <span className={styles.resume}>{t("movieLibrary.resume")}</span>
        </Link></li>
      )}</ul>}
    {movies && movies.length > limit && <button type="button" className="secondary-button" onClick={() => setLimit(limit + 6)}>{t("movieLibrary.more")}</button>}
  </section>;
}
