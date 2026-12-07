import Link from "next/link";
import Image from "next/image";
import { useState } from "react";
import { api, type MovieStoryboardPropPhoto, type MovieWorldUsage } from "@/lib/api";
import { assetFileUrl } from "@/lib/apiBase";
import styles from "./StoryboardProductReferences.module.css";

type Props = {
  projectId: string;
  sceneId: string;
  shotId: string;
  photos: MovieStoryboardPropPhoto[];
  usages: MovieWorldUsage[];
  canEdit: boolean;
  showPicker?: boolean;
  picker?: { selected: string; saving: boolean; onSelect: (value: string) => void; onSaving: (value: boolean) => void };
  onRefresh: () => Promise<void>;
};

export function StoryboardProductReferences({ projectId, sceneId, shotId, photos, usages, canEdit, onRefresh, picker, showPicker = true }: Props) {
  const [localSelected, setLocalSelected] = useState("");
  const [localSaving, setLocalSaving] = useState(false);
  const selected = picker?.selected ?? localSelected;
  const saving = picker?.saving ?? localSaving;
  const setSelected = picker?.onSelect ?? setLocalSelected;
  const setSaving = picker?.onSaving ?? setLocalSaving;
  const [error, setError] = useState("");
  const linkedIds = new Set(usages.map((usage) => usage.entityId));
  const choices = photos.filter((photo) => !linkedIds.has(photo.propId));

  async function save(change: () => Promise<unknown>) {
    setSaving(true);
    setError("");
    try {
      await change();
      setSelected("");
      await onRefresh();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "The product references could not be updated. Please try again.");
    } finally {
      setSaving(false);
    }
  }

  return (
    <section className={styles.section} aria-label="Product reference">
      <h5 className="movie-inspector-label">Product reference</h5>
      {usages.map((usage) => {
        const photo = photos.find((option) => option.propId === usage.entityId);
        if (!photo) return null;
        return (
          <div key={usage.id} className={styles.reference}>
            <a href={assetFileUrl(photo.assetId, true)} target="_blank" rel="noreferrer" aria-label={`Open ${photo.fileName}`}>
              <Image unoptimized width={96} height={84} src={assetFileUrl(photo.assetId, true)} alt={photo.propName} />
            </a>
            <div><strong>{photo.propName}</strong><small>{photo.fileName}</small></div>
            {canEdit && usage.role === "storyboard-product-reference" && (
              <button type="button" className="movie-text-action" disabled={saving}
                aria-label={`Remove ${photo.propName} from this shot`}
                onClick={() => void save(() => api.unlinkStoryboardProp(shotId, usage.id))}>Remove</button>
            )}
          </div>
        );
      })}
      {showPicker && canEdit && choices.length > 0 && (
        <div className={styles.picker}>
          <select aria-label="Choose a prop photo" value={selected} disabled={saving} onChange={(event) => setSelected(event.target.value)}>
            <option value="">Choose a prop photo</option>
            {choices.map((photo) => <option key={photo.propId} value={photo.propId}>{photo.propName} · {photo.fileName}</option>)}
          </select>
          <button type="button" className="movie-workspace-button" disabled={saving || !selected}
            onClick={() => void save(() => api.linkStoryboardProp(sceneId, shotId, selected))}>Attach reference</button>
        </div>
      )}
      {showPicker && !photos.length && canEdit ? <Link href={`/create/movie/${projectId}/world`}>Add a photo to a prop in World</Link>
        : !usages.length && !canEdit ? <small>No product reference linked.</small> : null}
      {error && <p role="alert">{error}</p>}
    </section>
  );
}
