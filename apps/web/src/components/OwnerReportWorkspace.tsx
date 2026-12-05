"use client";

import { useCallback, useEffect, useState, type ComponentType, type FormEvent } from "react";
import { FinancePageHeader } from "./FinancePageHeader";
import { CalendarDays, FileText, RefreshCw } from "lucide-react";
import { financeApi } from "@/lib/adminFinanceApi";
import { ApiError } from "@/lib/api";
import type { ReportPeriod } from "@/lib/ownerFinancialReportsApi";
import { useAuth } from "./AuthProvider";
import { useLocale } from "./LocaleProvider";
import type { OwnerFinancialReportsCopy } from "./ownerFinancialReportsCopy";

type Preset = "monthToDate" | "lastMonth" | "yearToDate";
type ReportError = "unavailable" | "notConfigured" | "configuration" | "denied" | "invalidReport";
type LoadState<R> = { kind: "loading" } | { kind: "error"; code?: string } | { kind: "ready"; report: R };
type Copy = Pick<OwnerFinancialReportsCopy, "title" | "intro" | "openErp" | "restricted" | "retry" | "loading"
  | "monthToDate" | "lastMonth" | "yearToDate" | "from" | "to" | "apply" | "period" | "invalidPeriod"
  | `${ReportError}Title` | `${ReportError}Body`>;
type Report = ReportPeriod & { currency: "USD" };
type WorkspaceProps<R extends Report> = {
  copy: Copy;
  load: (period: ReportPeriod, signal: AbortSignal) => Promise<R>;
  valid: (report: R) => boolean;
  Result: ComponentType<{ report: R }>;
  ErpLink: ComponentType<{ label: string; period: ReportPeriod }>;
  extraErrors?: Record<string, { title: string; body: string }>;
  fallbackHint?: string;
};
const inputDate = (d: Date) => d.toISOString().slice(0, 10);

function datesFor(preset: Preset, today: string): ReportPeriod {
  if (preset === "yearToDate") return { from: today.slice(0, 4) + "-01-01", to: today };
  const start = today.slice(0, 7) + "-01";
  if (preset === "monthToDate") return { from: start, to: today };
  const previousEnd = new Date(start);
  previousEnd.setUTCDate(0);
  const to = inputDate(previousEnd);
  return { from: to.slice(0, 7) + "-01", to };
}

function validPeriod({ from, to }: ReportPeriod, today: string) {
  const span = Date.parse(to) - Date.parse(from);
  return Number.isFinite(span) && span >= 0 && span <= 365 * 86400000 && to <= today;
}

function reportError(code?: string): ReportError {
  switch (code) {
    case "erpnext_disabled": return "notConfigured";
    case "erpnext_configuration": return "configuration";
    case "erpnext_report_permission": return "denied";
    case "erpnext_report_invalid": return "invalidReport";
    default: return "unavailable";
  }
}
const isRestricted = (e: unknown) => e instanceof ApiError && (e.status === 401 || e.status === 403);

export function OwnerReportWorkspace<R extends Report>(props: WorkspaceProps<R>) {
  const { user } = useAuth();
  return user ? <OwnerWorkspace key={user.id} {...props} /> : null;
}

function OwnerWorkspace<R extends Report>(props: WorkspaceProps<R>) {
  const { t } = useLocale();
  const { copy } = props;
  const [access, setAccess] = useState<"loading" | "owner" | "restricted" | "error">("loading");
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    financeApi.capabilities(controller.signal).then(result => {
      if (!controller.signal.aborted) setAccess(result.canManageAccess ? "owner" : "restricted");
    }).catch((error: unknown) => {
      if (!controller.signal.aborted) setAccess(isRestricted(error) ? "restricted" : "error");
    });
    return () => controller.abort();
  }, [attempt]);

  const restricted = useCallback(() => setAccess("restricted"), []);

  return <section className="account-page finance-page owner-reports" aria-labelledby="owner-report-title">
    <FinancePageHeader titleId="owner-report-title" title={copy.title} intro={copy.intro}
      backHref="/account/admin/finance" backLabel={t("finance.title")} />
    {access === "owner" && <ReportWorkspace {...props} restricted={restricted} />}
    {access === "loading" && <p className="ui-panel finance-panel owner-reports-panel" role="status">{copy.loading}</p>}
    {access === "restricted" && <p className="ui-panel finance-panel owner-reports-panel" role="alert">{copy.restricted}</p>}
    {access === "error" && <div className="ui-panel finance-panel owner-reports-panel">
      <p role="alert">{t("finance.loadError")}</p>
      <button className="secondary-button" onClick={() => { setAccess("loading"); setAttempt(n => n + 1); }}>{copy.retry}</button>
    </div>}
  </section>;
}

function ReportWorkspace<R extends Report>({ copy, load, valid, Result, ErpLink, extraErrors, fallbackHint, restricted }:
  WorkspaceProps<R> & { restricted: () => void }) {
  const today = inputDate(new Date());
  const [period, setPeriod] = useState(() => datesFor("monthToDate", today));
  const [requested, setRequested] = useState(period);
  const [invalid, setInvalid] = useState(false);
  const [state, setState] = useState<LoadState<R>>({ kind: "loading" });

  useEffect(() => {
    const controller = new AbortController();
    load(requested, controller.signal).then(report => {
      if (controller.signal.aborted) return;
      if (report.currency !== "USD" || report.from !== requested.from || report.to !== requested.to ||
          !valid(report)) {
        setState({ kind: "error", code: "erpnext_report_invalid" });
        return;
      }
      setState({ kind: "ready", report });
    }).catch((error: unknown) => {
      if (controller.signal.aborted) return;
      if (isRestricted(error)) restricted();
      else setState({ kind: "error", code: error instanceof ApiError ? error.code : undefined });
    });
    return () => controller.abort();
  }, [load, requested, restricted, valid]);

  function run(next: ReportPeriod) {
    if (!validPeriod(next, today)) { setInvalid(true); return; }
    setInvalid(false);
    setState({ kind: "loading" });
    setRequested({ ...next });
  }
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    run(period);
  }
  const errorKey = state.kind === "error" ? reportError(state.code) : "unavailable";
  const issue = state.kind === "error" && state.code ? extraErrors?.[state.code] : undefined;
  return <>
    <section className="ui-panel finance-panel owner-reports-panel" aria-labelledby="owner-period-title">
      <h2 id="owner-period-title"><CalendarDays aria-hidden="true" size={19}/>{copy.period}</h2>
      <div className="owner-period-presets">
        {(["monthToDate", "lastMonth", "yearToDate"] as const).map(preset => {
          const range = datesFor(preset, today);
          return <button key={preset} type="button" aria-pressed={period.from === range.from && period.to === range.to}
            onClick={() => { setPeriod(range); run(range); }}>{copy[preset]}</button>;
        })}
      </div>
      <form className="owner-period-form" onSubmit={submit}>
        {(["from", "to"] as const).map(key => <label key={key}>{copy[key]}
          <input required name={key} type="date" max={today} value={period[key]}
            aria-invalid={invalid || undefined} aria-describedby={invalid ? "owner-period-error" : undefined}
            onChange={event => { setPeriod({ ...period, [key]: event.target.value }); setInvalid(false); }} />
        </label>)}
        <button className="primary-button" type="submit"><RefreshCw size={15} aria-hidden="true"/>{copy.apply}</button>
      </form>
      {invalid && <p className="owner-period-error" id="owner-period-error" role="alert">{copy.invalidPeriod}</p>}
    </section>
    {state.kind === "ready" ? <Result report={state.report} /> :
      state.kind === "loading" ? <p className="ui-panel finance-panel owner-reports-panel" role="status">{copy.loading}</p> :
      <section className="ui-panel finance-panel owner-reports-panel owner-report-notice" aria-labelledby="owner-report-notice" role="alert">
        <FileText aria-hidden="true" size={24}/>
        <div><h2 id="owner-report-notice">{issue?.title ?? copy[`${errorKey}Title`]}</h2>
          <p>{issue?.body ?? copy[`${errorKey}Body`]}</p>
          {fallbackHint && <p>{fallbackHint}</p>}
          <div className="owner-report-actions">
            <button type="button" className="secondary-button" onClick={() => run(requested)}>{copy.retry}</button>
            <ErpLink label={copy.openErp} period={requested} />
          </div>
        </div>
      </section>}
  </>;
}
