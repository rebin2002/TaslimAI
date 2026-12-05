import Link from "next/link";
import { ArrowLeft, RefreshCw } from "lucide-react";
import { useLocale } from "./LocaleProvider";
import { ownerFinancialReportsCopy } from "./ownerFinancialReportsCopy";

export function AdminReportHeader({ title, description }: { title: string; description: string }) {
  const { t } = useLocale();
  return (
    <header className="ui-hero admin-report-header">
      <Link className="back-link" href="/account/admin"><ArrowLeft size={15} aria-hidden="true" />{t("admin.center")}</Link>
      <h1>{title}</h1>
      <p>{description}</p>
    </header>
  );
}

type Preset = "today" | "sevenDays" | "thirtyDays";
type PeriodProps = {
  preset: Preset | "custom";
  from: string;
  to: string;
  label: (key: Preset | "from" | "to" | "apply") => string;
  onPreset: (preset: Preset) => void;
  onFrom: (value: string) => void;
  onTo: (value: string) => void;
  onApply: () => void;
};

const presets: Preset[] = ["today", "sevenDays", "thirtyDays"];

export function AdminReportPeriod({ preset, from, to, label, onPreset, onFrom, onTo, onApply }: PeriodProps) {
  const { languagePackId } = useLocale();
  return (
    <section className="ui-panel admin-range-controls" aria-labelledby="admin-range-title">
      <h2 id="admin-range-title">{ownerFinancialReportsCopy(languagePackId).period}</h2>
      <div className="admin-range-presets" role="group" aria-labelledby="admin-range-title">
        {presets.map(option => <button key={option} type="button" aria-pressed={preset === option}
          className={preset === option ? "secondary-button is-active" : "secondary-button"}
          onClick={() => onPreset(option)}>{label(option)}</button>)}
      </div>
      <div className="admin-custom-range">
        <label>{label("from")}<input type="date" value={from} onChange={event => onFrom(event.target.value)} /></label>
        <label>{label("to")}<input type="date" value={to} onChange={event => onTo(event.target.value)} /></label>
        <button type="button" className="primary-button" disabled={!from || !to} onClick={onApply}>
          <RefreshCw size={15} aria-hidden="true" />{label("apply")}
        </button>
      </div>
    </section>
  );
}
