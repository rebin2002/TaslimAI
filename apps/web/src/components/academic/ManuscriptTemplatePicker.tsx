"use client";

import { useEffect, useId, useState } from "react";
import type { AcademicTemplateCatalog } from "./templates/academicTemplateTypes";
import styles from "./ManuscriptTemplatePicker.module.css";

const labels = {
  en: { design: "Document design", standard: "Studio default", family: "Template", variant: "Layout", loading: "Loading designs…", retry: "Reload designs" },
  ar: { design: "تصميم المستند", standard: "تصميم الاستوديو الافتراضي", family: "القالب", variant: "التنسيق", loading: "جارٍ تحميل التصاميم…", retry: "إعادة تحميل التصاميم" },
  ku: { design: "دیزاینی بەڵگەنامە", standard: "دیزاینی بنەڕەتی ستۆدیۆ", family: "قاڵب", variant: "شێوازی لاپەڕە", loading: "دیزاینەکان بار دەکرێن…", retry: "بارکردنەوەی دیزاینەکان" },
  zh: { design: "文档设计", standard: "工作室默认样式", family: "模板", variant: "版式", loading: "正在加载设计…", retry: "重新加载设计" },
};

type Props = { language: string; configurationId?: string; onChange: (id: string | undefined) => void; disabled?: boolean };

export function ManuscriptTemplatePicker({ language, configurationId, onChange, disabled }: Props) {
  const locale = language.toLowerCase().split(/[-_]/)[0];
  const copy = labels[locale === "ckb" ? "ku" : locale as keyof typeof labels] ?? labels.en;
  const [open, setOpen] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [error, setError] = useState(false);
  const [catalog, setCatalog] = useState<AcademicTemplateCatalog>();
  const groupId = useId();

  useEffect(() => {
    if (!open || catalog) return;
    let active = true;
    import("./templates/academicTemplateCatalog").then(module => {
      if (active) setCatalog(module.bundledCatalog);
    }).catch(() => { if (active) setError(true); });
    return () => { active = false; };
  }, [open, attempt, catalog]);

  const selected = catalog?.configurations.find(config => config.configurationId === configurationId);
  const variants = selected ? catalog?.configurations.filter(config => config.templateSlug === selected.templateSlug) : [];
  return <details className={styles.design} onToggle={event => setOpen(event.currentTarget.open)}>
    <summary>{copy.design}<span>{selected?.displayName ?? copy.standard}</span></summary>
    {open && (catalog ? <div className={styles.options}>
      <label htmlFor={groupId}>{copy.family}
        <select id={groupId} disabled={disabled} value={selected?.templateSlug ?? ""} onChange={event => {
          const group = event.currentTarget.value;
          onChange(catalog.configurations.find(configuration => configuration.templateSlug === group)?.configurationId);
        }}>
          <option value="">{copy.standard}</option>
          {catalog.templates.map(template => <option key={template.slug} value={template.slug}>{template.displayName}</option>)}
        </select>
      </label>
      {selected && <label>{copy.variant}
        <select disabled={disabled} value={selected.configurationId} onChange={event => onChange(event.currentTarget.value)}>
          {variants?.map(variant => <option key={variant.configurationId} value={variant.configurationId}>{variant.displayName}</option>)}
        </select>
      </label>}
    </div> : error ? <button type="button" onClick={() => { setError(false); setAttempt(n => n + 1); }}>{copy.retry}</button> :
      <p role="status">{copy.loading}</p>)}
  </details>;
}
