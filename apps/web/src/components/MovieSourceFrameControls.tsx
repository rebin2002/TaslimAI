"use client";

import { useEffect, useRef, useState } from "react";
import { FolderOpen, Upload, WandSparkles } from "lucide-react";
import { useLocale } from "@/components/LocaleProvider";
import { api, type MovieProject, type MovieProjectPhoto } from "@/lib/api";
import { assetFileUrl } from "@/lib/apiBase";
import type { MovieProductionWorkspaceAdapter, ProductionWorkspaceShot } from "@/lib/movieProductionWorkspace";

type Props = {
  movie: MovieProject;
  item: ProductionWorkspaceShot;
  disabled: boolean;
  onAction: (key: string, work: () => Promise<unknown>) => Promise<void>;
  adapter: MovieProductionWorkspaceAdapter;
};

export function MovieSourceFrameControls({ movie, item, disabled, onAction, adapter }: Props) {
  const { t } = useLocale();
  const [pickerOpen, setPickerOpen] = useState(false);
  const [photos, setPhotos] = useState<MovieProjectPhoto[] | null>(null);
  const [fileId, setFileId] = useState("");
  const [loadFailed, setLoadFailed] = useState(false);
  const uploadInput = useRef<HTMLInputElement>(null);
  const storyboard = item.storyboard;
  const frame = item.pendingKeyframe ?? item.keyframe;
  const assetId = frame?.assetId ?? frame?.firstFrameAssetId ?? frame?.lastFrameAssetId ?? frame?.execution?.assetId;
  const status = frame?.execution?.status;
  const approvedPhoto = item.keyframe?.assetId && !item.keyframe.generationJobId
    && item.keyframe.sourceVersionId === storyboard?.id ? item.keyframe : null;
  const generating = Boolean(frame?.generationJobId && !assetId && !["Failed", "Cancelled", "Succeeded"].includes(status ?? ""));
  const canReview = Boolean(assetId && item.pendingKeyframe && (!frame?.generationJobId || status === "Succeeded"));

  useEffect(() => {
    if (!pickerOpen || !movie.projectId) return;
    let current = true;
    api.listMoviePropPhotos(movie.id).then(
      files => { if (current) setPhotos(files); },
      () => { if (current) setLoadFailed(true); },
    );
    return () => { current = false; };
  }, [pickerOpen, movie.id, movie.projectId]);

  if (!storyboard) return null;

  function togglePicker() {
    setPhotos(null);
    setFileId("");
    setLoadFailed(false);
    setPickerOpen(!pickerOpen);
  }

  return <section className="movie-source-frame-controls" aria-label={t("movieFrame.source")}>
    {assetId && <img className="movie-source-frame-image" src={assetFileUrl(assetId, true)} alt={t("movieFrame.source")} />}
    {generating && <p role="status">{t("movieFrame.generating")}</p>}
    {frame && !assetId && !generating && <p role="status">{t(
      frame.execution?.errorCode === "GENERATION_RESERVATION_REQUIRED" ? "movieFrame.reservationFailed" : "movieFrame.missing",
    )}</p>}
    <div className="movie-source-frame-actions">
      <input ref={uploadInput} type="file" hidden accept="image/png,image/jpeg,image/webp"
        aria-label={t("movieFrame.upload")} onChange={event => {
          const file = event.currentTarget.files?.[0];
          event.currentTarget.value = "";
          if (!file) return;
          void onAction(item.shot.id + ":attach-image", async () => {
            const stored = await api.uploadFile(movie.workspaceId, file, { projectId: movie.projectId ?? undefined });
            await api.createMovieProductionVersion(item.shot.id, { stage: "ProductionKeyframe", label: file.name.slice(0, 120),
              projectPhotoFileId: stored.id, sourceVersionId: storyboard.id, compositionJson: storyboard.compositionJson });
          });
        }} />
      <button type="button" className="movie-workspace-button is-secondary" disabled={disabled || generating}
        onClick={() => uploadInput.current?.click()}><Upload size={14} /> {t("movieFrame.upload")}</button>
      {approvedPhoto && (!item.pendingKeyframe || status === "Failed" || status === "Cancelled") &&
        <button type="button" className="movie-workspace-button is-primary" disabled={disabled || generating}
          onClick={() => void onAction(item.shot.id + ":keyframe-reference", () => adapter.createKeyframe(
            item.shot.id, storyboard.id, storyboard.compositionJson,
            item.shot.id + "/" + (frame?.id ?? approvedPhoto.id) + "/ref", approvedPhoto.id))}>
          <WandSparkles size={14} /> {t("movieFrame.generateFromPhoto")}
        </button>}
      <button type="button" className="movie-workspace-button is-secondary" disabled={disabled || generating}
        onClick={() => void onAction(item.shot.id + ":keyframe", () => adapter.createKeyframe(
          item.shot.id, storyboard.id, storyboard.compositionJson, item.shot.id + "/" + (frame?.id ?? storyboard.id)))}>
        <WandSparkles size={14} /> {t("movieFrame.generate")}
      </button>
      <button type="button" className="movie-workspace-button is-secondary" disabled={disabled || generating}
        aria-expanded={pickerOpen} onClick={togglePicker}><FolderOpen size={14} /> {t("movieFrame.choose")}</button>
      {canReview && item.pendingKeyframe && <button type="button" className="movie-workspace-button is-primary" disabled={disabled}
        onClick={() => void onAction(item.shot.id + ":approve-keyframe", () => adapter.reviewVersion(item.pendingKeyframe!.id,
          { approve: true, reason: "Source image reviewed in Production." }))}>{t("movieFrame.approve")}</button>}
    </div>
    {pickerOpen && (!movie.projectId ? <p role="status">{t("movieFrame.noProject")}</p>
      : loadFailed ? <p role="alert">{t("movieFrame.loadFailed")}</p>
      : !photos ? <p role="status">{t("movieFrame.loading")}</p>
      : !photos.length ? <p role="status">{t("movieFrame.empty")}</p>
      : <div className="movie-source-frame-actions"><label>{t("movieFrame.projectImage")}
        <select value={fileId} disabled={disabled} onChange={event => setFileId(event.target.value)}>
          <option value="">{t("movieFrame.select")}</option>
          {photos.map(file => <option key={file.id} value={file.id}>{file.name}</option>)}
        </select></label>
        <button type="button" className="movie-workspace-button is-primary" disabled={disabled || !fileId}
          onClick={() => void onAction(item.shot.id + ":attach-image", async () => {
            await api.createMovieProductionVersion(item.shot.id, { stage: "ProductionKeyframe", label: photos.find(file => file.id === fileId)?.name,
              projectPhotoFileId: fileId, sourceVersionId: storyboard.id, compositionJson: storyboard.compositionJson });
            setPickerOpen(false);
          })}>{t("movieFrame.use")}</button>
      </div>)}
  </section>;
}
