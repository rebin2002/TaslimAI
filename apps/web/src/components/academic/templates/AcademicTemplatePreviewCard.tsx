import "./template-gallery.css";
import { academicCopy, type AcademicCopyLocale } from "./academicTemplateCopy";
import { AcademicTemplatePreview } from "./AcademicTemplatePreview";
import type { AcademicTemplateCatalog, AcademicTemplateConfiguration } from "./academicTemplateTypes";

export interface AcademicTemplatePreviewCardProps {
  catalog: AcademicTemplateCatalog;
  configuration: AcademicTemplateConfiguration;
  locale?: AcademicCopyLocale;
  selected?: boolean;
  onSelect?: (configuration: AcademicTemplateConfiguration) => void;
}

/**
 * One selectable design: the deterministic synthetic mini-page on top, and beneath it
 * the variant chips, the short design fingerprint (first 12 hex characters — enough to
 * prove distinctness, nothing more) and an accessible select action. No provider, model
 * or cost data can appear here; the card only ever reads the design spec.
 */
export function AcademicTemplatePreviewCard({
  catalog,
  configuration,
  locale = "en",
  selected = false,
  onSelect,
}: AcademicTemplatePreviewCardProps) {
  const { spec } = configuration;
  return (
    <article
      className="academic-template-card"
      data-configuration-id={configuration.configurationId}
      data-design-hash={configuration.designHash}
      aria-labelledby={`atp-title-${configuration.designHash}`}
    >
      <div className="academic-template-card-preview">
        <AcademicTemplatePreview catalog={catalog} spec={spec} configurationId={configuration.configurationId} />
      </div>
      <div className="academic-template-card-meta">
        <h3 id={`atp-title-${configuration.designHash}`}>
          {configuration.displayName}
        </h3>
        <p className="academic-template-card-variants">
          <span className="sr-only">{academicCopy(locale, "variantsLabel")}: </span>
          {Object.entries(configuration.variantSelection).map(([axis, value]) => (
            <span key={axis} className="academic-variant-chip">
              {axis}: {value}
            </span>
          ))}
        </p>
        <p className="academic-template-card-hash">
          {academicCopy(locale, "designHashLabel")}: <code>{configuration.designHash}</code>
        </p>
        <button
          type="button"
          className="academic-template-card-select secondary-button"
          aria-pressed={selected}
          aria-label={academicCopy(locale, "previewAria", { name: configuration.displayName })}
          onClick={() => onSelect?.(configuration)}
        >
          {selected ? "\u2713 " : ""}
          {academicCopy(locale, selected ? "selectedDesignLabel" : "useDesignLabel")}
        </button>
      </div>
    </article>
  );
}
