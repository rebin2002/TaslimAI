"use client";

import Image from "next/image";
import { Image as ImageIcon, X } from "lucide-react";
import { useEffect, useId, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { api, type MovieWorldAsset, type MovieWorldWorkspace } from "@/lib/api";
import { assetFileUrl } from "@/lib/apiBase";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";
import styles from "./MoviePhotoPicker.module.css";

type PickerProps = {
  world: Pick<MovieWorldWorkspace, "workspaceId" | "projectId">;
  label: string;
  selected?: MovieWorldAsset;
  disabled?: boolean;
  onPick: (photo: MovieWorldAsset) => void;
};

export function MoviePhotoPicker(props: PickerProps) {
  const { languagePackId, locale } = useLocale();
  const tr = inLanguage(languagePackId ?? locale);
  const [open, setOpen] = useState(false);
  const { selected, disabled, label } = props;
  const choose = tr("Choose from Asset Library", "اختر من مكتبة الأصول", "لە کتێبخانەی سەرچاوەکان هەڵبژێرە", "从素材库选择");
  return <>
    {selected?.canPreview && selected.hasFile && selected.assetType === "image" &&
      <Image className={styles.preview} unoptimized width={240} height={140}
        alt={selected.name} src={assetFileUrl(selected.id, true)} />}
    {!disabled && <button className={styles.browse} type="button" aria-haspopup="dialog"
      aria-label={choose + " · " + label} onClick={() => setOpen(true)}>
      <ImageIcon size={17} aria-hidden="true" />{choose}
    </button>}
    {open && !disabled && createPortal(<PhotoDialog {...props} dismiss={() => setOpen(false)} />, document.body)}
  </>;
}

function PhotoDialog({ dismiss, ...props }: PickerProps & { dismiss: () => void }) {
  const { t } = useLocale();
  const titleId = useId();
  const modal = useRef<HTMLDialogElement>(null);
  const [search, setSearch] = useState("");
  useLayoutEffect(() => {
    const dialog = modal.current!;
    dialog.showModal();
    const overflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    return () => { dialog.close(); document.body.style.overflow = overflow; };
  }, []);
  return <dialog ref={modal} className={styles.dialog} aria-labelledby={titleId}
    onCancel={event => { event.preventDefault(); dismiss(); }}>
    <div className={styles.header}>
      <strong id={titleId}>{t("assets.title")} · {props.label}</strong>
      <button type="button" aria-label={t("common.close")} onClick={dismiss}><X size={20} /></button>
    </div>
    <input type="search" value={search} maxLength={120} aria-label={t("assets.searchPlaceholder")}
      placeholder={t("assets.searchPlaceholder")} onChange={event => setSearch(event.target.value)} />
    <PhotoResults {...props} key={search.trim()} search={search.trim()}
      onPick={photo => { dismiss(); props.onPick(photo); }} />
  </dialog>;
}

function PhotoResults({ world: { workspaceId, projectId }, search, selected, onPick }: PickerProps & { search: string }) {
  const { t, languagePackId, locale } = useLocale();
  const tr = inLanguage(languagePackId ?? locale);
  const [photos, setPhotos] = useState<MovieWorldAsset[]>([]);
  const [request, setRequest] = useState({ page: 1 });
  const [status, setStatus] = useState<"loading" | "failed" | "more" | "done">("loading");
  const [next, setNext] = useState(1);

  useEffect(() => {
    let active = true;
    async function load() {
      // The movie accepts unassigned workspace photos AND photos in the linked
      // project. A projectId filter would silently omit the former.
      let page = request.page;
      while (active) {
        const result = await api.listAssets(workspaceId, {
          assetType: "image", status: "Active", sort: "recent", search, page, pageSize: 24,
        });
        if (!active) return;
        const eligible = result.items.filter(photo => photo.workspaceId === workspaceId &&
          (photo.projectId === null || photo.projectId === projectId) && photo.status === "Active" &&
          photo.assetType === "image" && photo.hasFile && photo.canPreview);
        const more = page < result.totalPages;
        // Skip pages consisting entirely of photos assigned to other projects.
        if (!eligible.length && more) { page++; continue; }
        setPhotos(previous => [...new Map([...previous, ...eligible].map(photo => [photo.id, photo])).values()]);
        setNext(page + 1);
        setStatus(more ? "more" : "done");
        break;
      }
    }
    const timer = window.setTimeout(() => {
      void load().catch(() => { if (active) setStatus("failed"); });
    }, search && request.page === 1 ? 250 : 0);
    return () => { active = false; window.clearTimeout(timer); };
  }, [workspaceId, projectId, search, request]);

  return <div className={styles.results}>
    <div className={styles.grid}>
      {photos.map(photo => <button key={photo.id} type="button" aria-pressed={photo.id === selected?.id}
        onClick={() => onPick(photo)}>
        <Image unoptimized width={240} height={160} src={assetFileUrl(photo.id, true)} alt="" loading="lazy" />
        <span dir="auto">{photo.name}</span>
      </button>)}
    </div>
    <div role="status">
      {status === "loading" && t("assets.loading")}
      {status === "failed" && t("assets.loadError")}
      {status === "done" && !photos.length && (search
        ? tr("No matching photos. Try another search.", "لا توجد صور مطابقة. جرّب بحثاً آخر.", "وێنەی گونجاو نەدۆزرایەوە. دووبارە بگەڕێ.", "未找到匹配的照片，请尝试其他搜索词。")
        : tr("Save a photo to this project or to the library without a project to use it here.", "احفظ صورة في هذا المشروع أو في المكتبة بدون مشروع لاستخدامها هنا.", "وێنەیەک لەم پڕۆژەیە یان لە کتێبخانە بەبێ پڕۆژە پاشەکەوت بکە.", "请将照片保存到此项目或保存到素材库且不指定项目。"))}
    </div>
    {(status === "failed" || status === "more") && <button type="button" className={styles.browse}
      onClick={() => { setRequest({ page: status === "failed" ? request.page : next }); setStatus("loading"); }}>
      {status === "failed" ? tr("Retry", "إعادة المحاولة", "دووبارە", "重试") : tr("Load more photos", "عرض المزيد من الصور", "وێنەی زیاتر", "加载更多照片")}
    </button>}
  </div>;
}
