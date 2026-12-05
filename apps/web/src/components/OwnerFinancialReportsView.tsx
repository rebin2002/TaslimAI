"use client";

import { useCallback, useEffect, useState, type FormEvent } from "react";
import Link from "next/link";
import { ArrowLeft, CalendarDays, FileText, RefreshCw } from "lucide-react";
import { financeApi } from "@/lib/adminFinanceApi";
import { ApiError } from "@/lib/api";
import { ownerFinancialReportsApi, type ProfitAndLossReport, type ReportPeriod } from "@/lib/ownerFinancialReportsApi";
import { useAuth } from "./AuthProvider";
import { useLocale } from "./LocaleProvider";
import { ownerFinancialReportsCopy, type OwnerFinancialReportsCopy } from "./ownerFinancialReportsCopy";
import { ErpReportLink, OwnerProfitAndLossResult } from "./OwnerProfitAndLossResult";

type Preset = "monthToDate" | "lastMonth" | "yearToDate";
type LoadState = { kind: "loading" | "unavailable" | "notConfigured" | "configuration" | "denied" | "invalidReport" }
  | { kind: "ready"; report: ProfitAndLossReport };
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

function reportError(error: unknown): LoadState {
  if (error instanceof ApiError) {
    switch (error.code) {
      case "erpnext_disabled": return { kind: "notConfigured" };
      case "erpnext_configuration": return { kind: "configuration" };
      case "erpnext_report_permission": return { kind: "denied" };
      case "erpnext_report_invalid": return { kind: "invalidReport" };
    }
  }
  return { kind: "unavailable" };
}
const isRestricted = (e: unknown) => e instanceof ApiError && (e.status === 401 || e.status === 403);

export function OwnerFinancialReportsView() {
  const { user } = useAuth();
  return user ? <OwnerWorkspace key={user.id} /> : null;
}

function OwnerWorkspace() {
  const { t, languagePackId } = useLocale();
  const copy = ownerFinancialReportsCopy(languagePackId);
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

  return <section className="account-page finance-page owner-reports" aria-labelledby="owner-pl-title">
    <header className="owner-reports-header">
      <Link className="back-link" href="/account/admin/finance"><ArrowLeft size={15} aria-hidden="true" />{t("finance.title")}</Link>
      <h1 id="owner-pl-title">{copy.title}</h1>
      <p>{copy.intro}</p>
    </header>
    {access === "owner" && <ReportWorkspace copy={copy} restricted={restricted} />}
    {access === "loading" && <p className="owner-reports-panel" role="status">{copy.loading}</p>}
    {access === "restricted" && <p className="owner-reports-panel" role="alert">{copy.restricted}</p>}
    {access === "error" && <div className="owner-reports-panel">
      <p role="alert">{t("finance.loadError")}</p>
      <button className="secondary-button" onClick={() => { setAccess("loading"); setAttempt(n => n + 1); }}>{copy.retry}</button>
    </div>}
  </section>;
}

function ReportWorkspace({ copy, restricted }: { copy: OwnerFinancialReportsCopy; restricted: () => void }) {
  const today = inputDate(new Date());
  const [period, setPeriod] = useState(() => datesFor("monthToDate", today));
  const [requested, setRequested] = useState(period);
  const [invalid, setInvalid] = useState(false);
  const [state, setState] = useState<LoadState>({ kind: "loading" });

  useEffect(() => {
    const controller = new AbortController();
    ownerFinancialReportsApi.profitAndLoss(requested, controller.signal).then(report => {
      if (controller.signal.aborted) return;
      if (report.currency !== "USD" || report.from !== requested.from || report.to !== requested.to ||
          (report.hasActivity && [report.incomeUsd, report.expenseUsd, report.netProfitUsd].includes(null))) {
        setState({ kind: "invalidReport" });
        return;
      }
      setState({ kind: "ready", report });
    }).catch((error: unknown) => {
      if (controller.signal.aborted) return;
      if (isRestricted(error)) restricted();
      else setState(reportError(error));
    });
    return () => controller.abort();
  }, [requested, restricted]);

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
  return <>
    <section className="owner-reports-panel" aria-labelledby="owner-period-title">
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
    {state.kind === "ready" ? <OwnerProfitAndLossResult report={state.report} /> :
      state.kind === "loading" ? <p className="owner-reports-panel" role="status">{copy.loading}</p> :
      <section className="owner-reports-panel owner-report-notice" aria-labelledby="owner-report-notice" role="alert">
        <FileText aria-hidden="true" size={24}/>
        <div><h2 id="owner-report-notice">{copy[`${state.kind}Title`]}</h2>
          <p>{copy[`${state.kind}Body`]}</p>
          <div className="owner-report-actions">
            <button type="button" className="secondary-button" onClick={() => run(requested)}>{copy.retry}</button>
            <ErpReportLink label={copy.openErp} period={requested} />
          </div>
        </div>
      </section>}
  </>;
}
