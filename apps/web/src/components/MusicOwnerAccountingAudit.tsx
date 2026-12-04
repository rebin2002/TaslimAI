"use client";

import { useEffect, useState, type ReactNode, type ToggleEvent } from "react";
import { BookOpen, Check, ChevronDown, FileClock, Info, ListChecks, Minus, ReceiptText, RefreshCw } from "lucide-react";
import { api, ApiError, type MusicOwnerAccountingAuditResponse, type MusicOwnerProviderAttemptAudit } from "@/lib/api";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { useLocale } from "./LocaleProvider";
import "./music-owner-accounting-audit.css";

const PAGE_SIZE = 50;
const amount = (value: number | null, currency = "USD") => value === null ? "—" : `${value.toFixed(8)} ${currency}`;

function AuditRecords({ title, count, icon, children, open, onToggle }: {
  title: string; count: number; icon: ReactNode; children: ReactNode; open: boolean; onToggle: (event: ToggleEvent<HTMLDetailsElement>) => void;
}) {
  return (
    <details className="admin-audit-record" open={open} onToggle={onToggle}>
      <summary>
        {icon}<span>{title}</span><bdi className="admin-audit-count">{count}</bdi>
        <ChevronDown className="admin-audit-chevron" size={16} aria-hidden="true" />
      </summary>
      <div className="admin-audit-record-body">{children}</div>
    </details>
  );
}

function AttemptRows({ items, label, t }: { items: MusicOwnerProviderAttemptAudit[]; label: string; t: (key: string) => string }) {
  if (items.length === 0) return <p className="admin-audit-empty">{t("admin.musicAuditNone")}</p>;
  return (
    <div className="admin-audit-table-scroll" role="region" aria-label={label} tabIndex={0}>
      <table>
        <thead><tr>
          <th scope="col">{t("admin.musicAuditJob")}</th><th scope="col">{t("admin.musicAuditProvider")}</th><th scope="col">{t("admin.musicAuditStatus")}</th>
          <th scope="col">{t("admin.musicAuditActual")}</th><th scope="col">{t("admin.musicAuditEstimateLabel")}</th><th scope="col">{t("admin.musicAuditEvidence")}</th>
        </tr></thead>
        <tbody>{items.map(item => (
          <tr key={item.attemptId}>
            <td><code><bdi>{item.generationJobId}</bdi></code></td>
            <td><bdi>{item.provider}{item.model ? ` / ${item.model}` : ""}</bdi></td>
            <td><bdi>{item.status}</bdi></td>
            <td><bdi>{item.recordedActualProviderCostKnown ? amount(item.recordedActualProviderCost, item.currency) : "—"}</bdi></td>
            <td><bdi>{item.isUnresolvedReservation ? amount(item.unresolvedReservationEstimateUsd) : "—"}</bdi>{item.hasUnknownUsdExposure ? ` · ${t("admin.musicAuditUnknown")}` : ""}</td>
            <td><bdi>{item.costEvidenceStatus}</bdi>{item.evidenceReference && <small>{t("admin.musicAuditReferenceUnverified")}: <bdi>{item.evidenceReference}</bdi></small>}</td>
          </tr>
        ))}</tbody>
      </table>
    </div>
  );
}

export function MusicOwnerAccountingAudit() {
  const { t, languagePackId } = useLocale();
  const [report, setReport] = useState<MusicOwnerAccountingAuditResponse | null>(null);
  const [page, setPage] = useState(1);
  const [reload, setReload] = useState(0);
  const [expanded, setExpanded] = useState<Record<string, boolean>>({});
  const [state, setState] = useState<"loading" | "ready" | "error" | "forbidden">("loading");

  useEffect(() => {
    const controller = new AbortController();
    api.musicOwnerAccountingAudit(page, PAGE_SIZE, controller.signal).then(result => {
      if (controller.signal.aborted) return;
      setReport(result);
      setState("ready");
    }).catch((error: unknown) => {
      if (controller.signal.aborted) return;
      setState(error instanceof ApiError && [401, 403].includes(error.status) ? "forbidden" : "error");
    });
    return () => controller.abort();
  }, [page, reload]);

  // Keep the reader's place when paging temporarily replaces the report with a loading message.
  function disclosure(key: string) {
    return {
      open: expanded[key] ?? false,
      onToggle: (event: ToggleEvent<HTMLDetailsElement>) => {
        const open = event.currentTarget.open;
        setExpanded(previous => (previous[key] ?? false) === open ? previous : { ...previous, [key]: open });
      },
    };
  }

  if (state === "forbidden") return null;
  const pageCount = report ? Math.max(report.attempts.totalPages, report.unresolvedReservations.totalPages, report.usageLedger.totalPages) : 0;
  const money = new Intl.NumberFormat(languagePackTag(languagePackId), {
    style: "currency", currency: "USD", currencyDisplay: "narrowSymbol", minimumFractionDigits: 2, maximumFractionDigits: 8,
  });

  return (
    <section className="admin-audit" aria-labelledby="music-accounting-audit-title">
      <header className="admin-audit-head">
        <div>
          <h2 id="music-accounting-audit-title">{t("admin.musicAuditTitle")}</h2>
          <p>{t("admin.musicAuditIntro")}</p>
        </div>
        <button type="button" className="admin-audit-action" disabled={state === "loading"}
          onClick={() => { setState("loading"); setReload(current => current + 1); }}>
          <RefreshCw size={15} aria-hidden="true" />{t("admin.musicAuditRefresh")}
        </button>
      </header>
      {state === "loading" && <p className="admin-audit-message" role="status">{t("admin.musicAuditLoading")}</p>}
      {state === "error" && <p className="admin-audit-message" role="alert">{t("admin.musicAuditError")}</p>}
      {state === "ready" && report && <>
        <dl className="admin-audit-metrics">
          {([
            ["admin.musicAuditRecordedCost", report.summary.recordedKnownProviderCostUsd],
            ["admin.musicAuditReservationEstimate", report.summary.unresolvedReservationEstimateUsd],
            ["admin.musicAuditExposure", report.summary.recordedAndEstimatedProviderExposureUsd],
            ["admin.musicAuditNetCharges", report.summary.netAttributableCustomerChargesUsd],
          ] as const).map(([key, value]) => (
            <div key={key}><dt>{t(key)}</dt><dd title={amount(value)}><bdi>{money.format(value)}</bdi></dd></div>
          ))}
        </dl>
        <div className="admin-audit-analysis">
          <section aria-labelledby="music-audit-configuration-title">
            <h3 id="music-audit-configuration-title">{t("admin.musicAuditConfiguration")}</h3>
            <dl className="admin-audit-config">
              {([
                ["admin.musicAuditEnabled", report.summary.musicGenerationEnabled],
                ["admin.musicAuditCredentials", report.summary.providerCredentialsConfigured],
                ["admin.musicAuditCharging", report.summary.customerChargingEnabled],
                ["admin.musicAuditEvidenceSource", report.summary.marginEvidenceSourceConfigured],
              ] as const).map(([key, active]) => (
                <div key={key}><dt>{t(key)}</dt><dd className="admin-audit-status" data-active={active}>
                  {active ? <Check size={12} aria-hidden="true" /> : <Minus size={12} aria-hidden="true" />}
                  {t(active ? "admin.musicAuditYes" : "admin.musicAuditNo")}
                </dd></div>
              ))}
            </dl>
          </section>
          <section aria-labelledby="music-audit-diagnostics-title">
            <details className="admin-audit-diagnostics" {...disclosure("checks")}>
              <summary>
                <ListChecks size={18} aria-hidden="true" /><span id="music-audit-diagnostics-title">{t("admin.musicAuditDiagnostics")}</span>
                <ChevronDown className="admin-audit-chevron" size={16} aria-hidden="true" />
              </summary>
              <dl className="admin-audit-checks">
                {([
                  ["admin.musicAuditUnresolvedCount", report.summary.unresolvedReservationCount],
                  ["admin.musicAuditNoEstimateCount", report.summary.unresolvedReservationWithoutUsdEstimateCount],
                  ["admin.musicAuditNonUsdAttempts", report.summary.nonUsdProviderAttemptCount],
                  ["admin.musicAuditUnattributedLedger", report.summary.unattributedMusicLedgerTransactionCount],
                  ["admin.musicAuditNonUsdLedger", report.summary.nonUsdAttributableUsageTransactionCount],
                ] as const).map(([key, value]) => <div key={key}><dt>{t(key)}</dt><dd>{value}</dd></div>)}
              </dl>
            </details>
            <aside className="admin-audit-evidence" role="note">
              <Info size={16} aria-hidden="true" />
              <div><strong>{t("admin.musicAuditMaximumUnproven")}</strong>
                <p>{t("admin.musicAuditInvoiceUnavailable")}</p>
                <p>{t("admin.musicAuditMerchantNetUnavailable")}</p>
              </div>
            </aside>
          </section>
        </div>
        <section className="admin-audit-records" aria-labelledby="music-audit-records-title">
          <h3 id="music-audit-records-title">{t("admin.musicAuditRecords")}</h3>
          <AuditRecords {...disclosure("attempts")} title={t("admin.musicAuditAttempts")} count={report.attempts.totalCount} icon={<ReceiptText size={18} aria-hidden="true" />}>
            <AttemptRows items={report.attempts.items} label={t("admin.musicAuditAttempts")} t={t} />
          </AuditRecords>
          <AuditRecords {...disclosure("reservations")} title={t("admin.musicAuditReservations")} count={report.unresolvedReservations.totalCount} icon={<FileClock size={18} aria-hidden="true" />}>
            <AttemptRows items={report.unresolvedReservations.items} label={t("admin.musicAuditReservations")} t={t} />
          </AuditRecords>
          <AuditRecords {...disclosure("ledger")} title={t("admin.musicAuditLedger")} count={report.usageLedger.totalCount} icon={<BookOpen size={18} aria-hidden="true" />}>
            {report.usageLedger.items.length === 0 ? <p className="admin-audit-empty">{t("admin.musicAuditNone")}</p> : (
              <div className="admin-audit-table-scroll" role="region" aria-label={t("admin.musicAuditLedger")} tabIndex={0}><table>
                <thead><tr><th scope="col">{t("admin.musicAuditJob")}</th><th scope="col">{t("admin.musicAuditStatus")}</th><th scope="col">{t("admin.musicAuditGross")}</th><th scope="col">{t("admin.musicAuditReversed")}</th><th scope="col">{t("admin.musicAuditNet")}</th></tr></thead>
                <tbody>{report.usageLedger.items.map(item => <tr key={item.transactionId}>
                  <td><code><bdi>{item.generationJobId}</bdi></code></td><td><bdi>{item.status}</bdi></td>
                  <td><bdi>{amount(item.grossCustomerCharge, item.currency)}</bdi></td><td><bdi>{amount(item.reversedCustomerAmount, item.currency)}</bdi></td>
                  <td><bdi>{amount(item.netCustomerCharge, item.currency)}</bdi></td>
                </tr>)}</tbody>
              </table></div>
            )}
          </AuditRecords>
        </section>
        {pageCount > 1 && <nav aria-label={t("admin.musicAuditPagination")} className="admin-audit-pages">
          <button type="button" className="admin-audit-action" disabled={page <= 1} onClick={() => { setState("loading"); setPage(current => current - 1); }}>{t("admin.musicAuditPrevious")}</button>
          <span>{t("admin.musicAuditPage")} <bdi>{page} / {pageCount}</bdi></span>
          <button type="button" className="admin-audit-action" disabled={page >= pageCount} onClick={() => { setState("loading"); setPage(current => current + 1); }}>{t("admin.musicAuditNext")}</button>
        </nav>}
      </>}
    </section>
  );
}
