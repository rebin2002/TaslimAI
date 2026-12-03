"use client";

import { useEffect, useMemo, useState } from "react";
import { api, ApiError, type MusicOwnerAccountingAuditResponse, type MusicOwnerProviderAttemptAudit } from "@/lib/api";
import { useLocale } from "./LocaleProvider";

const PAGE_SIZE = 50;
const amount = (value: number | null, currency = "USD") => value === null ? "—" : `${value.toFixed(8)} ${currency}`;

function AttemptRows({ items, t }: { items: MusicOwnerProviderAttemptAudit[]; t: (key: string) => string }) {
  if (items.length === 0) return <p>{t("admin.musicAuditNone")}</p>;
  return (
    <div className="table-scroll">
      <table>
        <thead><tr>
          <th>{t("admin.musicAuditJob")}</th><th>{t("admin.musicAuditProvider")}</th><th>{t("admin.musicAuditStatus")}</th>
          <th>{t("admin.musicAuditActual")}</th><th>{t("admin.musicAuditEstimateLabel")}</th><th>{t("admin.musicAuditEvidence")}</th>
        </tr></thead>
        <tbody>{items.map(item => (
          <tr key={item.attemptId}>
            <td><code>{item.generationJobId}</code></td>
            <td>{item.provider}{item.model ? ` / ${item.model}` : ""}</td>
            <td>{item.status}</td>
            <td>{item.recordedActualProviderCostKnown ? amount(item.recordedActualProviderCost, item.currency) : "—"}</td>
            <td>{item.isUnresolvedReservation ? amount(item.unresolvedReservationEstimateUsd) : "—"}{item.hasUnknownUsdExposure ? ` · ${t("admin.musicAuditUnknown")}` : ""}</td>
            <td>{item.costEvidenceStatus}{item.evidenceReference ? <small className="block">{t("admin.musicAuditReferenceUnverified")}: {item.evidenceReference}</small> : null}</td>
          </tr>
        ))}</tbody>
      </table>
    </div>
  );
}

export function MusicOwnerAccountingAudit() {
  const { t } = useLocale();
  const [report, setReport] = useState<MusicOwnerAccountingAuditResponse | null>(null);
  const [page, setPage] = useState(1);
  const [reload, setReload] = useState(0);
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

  const pageCount = useMemo(() => report ? Math.max(
    report.attempts.totalPages,
    report.unresolvedReservations.totalPages,
    report.usageLedger.totalPages,
  ) : 0, [report]);

  if (state === "forbidden") return null;
  return (
    <section className="account-card" aria-labelledby="music-accounting-audit-title">
      <div className="account-header">
        <div>
          <h2 id="music-accounting-audit-title">{t("admin.musicAuditTitle")}</h2>
          <p>{t("admin.musicAuditIntro")}</p>
        </div>
        <button type="button" className="secondary-button" disabled={state === "loading"}
          onClick={() => { setState("loading"); setReload(current => current + 1); }}>{t("admin.musicAuditRefresh")}</button>
      </div>

      {state === "loading" && <p role="status">{t("admin.musicAuditLoading")}</p>}
      {state === "error" && <p role="alert">{t("admin.musicAuditError")}</p>}
      {state === "ready" && report && <>
        <dl className="account-summary-grid">
          <div><dt>{t("admin.musicAuditEnabled")}</dt><dd>{t(report.summary.musicGenerationEnabled ? "admin.musicAuditYes" : "admin.musicAuditNo")}</dd></div>
          <div><dt>{t("admin.musicAuditCredentials")}</dt><dd>{t(report.summary.providerCredentialsConfigured ? "admin.musicAuditYes" : "admin.musicAuditNo")}</dd></div>
          <div><dt>{t("admin.musicAuditCharging")}</dt><dd>{t(report.summary.customerChargingEnabled ? "admin.musicAuditYes" : "admin.musicAuditNo")}</dd></div>
          <div><dt>{t("admin.musicAuditEvidenceSource")}</dt><dd>{t(report.summary.marginEvidenceSourceConfigured ? "admin.musicAuditYes" : "admin.musicAuditNo")}</dd></div>
          <div><dt>{t("admin.musicAuditRecordedCost")}</dt><dd>{amount(report.summary.recordedKnownProviderCostUsd)}</dd></div>
          <div><dt>{t("admin.musicAuditReservationEstimate")}</dt><dd>{amount(report.summary.unresolvedReservationEstimateUsd)}</dd></div>
          <div><dt>{t("admin.musicAuditUnresolvedCount")}</dt><dd>{report.summary.unresolvedReservationCount}</dd></div>
          <div><dt>{t("admin.musicAuditNoEstimateCount")}</dt><dd>{report.summary.unresolvedReservationWithoutUsdEstimateCount}</dd></div>
          <div><dt>{t("admin.musicAuditExposure")}</dt><dd>{amount(report.summary.recordedAndEstimatedProviderExposureUsd)}</dd></div>
          <div><dt>{t("admin.musicAuditNonUsdAttempts")}</dt><dd>{report.summary.nonUsdProviderAttemptCount}</dd></div>
          <div><dt>{t("admin.musicAuditNetCharges")}</dt><dd>{amount(report.summary.netAttributableCustomerChargesUsd)}</dd></div>
          <div><dt>{t("admin.musicAuditUnattributedLedger")}</dt><dd>{report.summary.unattributedMusicLedgerTransactionCount}</dd></div>
          <div><dt>{t("admin.musicAuditNonUsdLedger")}</dt><dd>{report.summary.nonUsdAttributableUsageTransactionCount}</dd></div>
        </dl>

        <div className="account-notice" role="note">
          <p><strong>{t("admin.musicAuditMaximumUnproven")}</strong></p>
          <p>{t("admin.musicAuditInvoiceUnavailable")}</p>
          <p>{t("admin.musicAuditMerchantNetUnavailable")}</p>
        </div>

        <section aria-labelledby="music-owner-attempts-title">
          <h3 id="music-owner-attempts-title">{t("admin.musicAuditAttempts")} ({report.attempts.totalCount})</h3>
          <AttemptRows items={report.attempts.items} t={t} />
        </section>
        <section aria-labelledby="music-owner-reservations-title">
          <h3 id="music-owner-reservations-title">{t("admin.musicAuditReservations")} ({report.unresolvedReservations.totalCount})</h3>
          <AttemptRows items={report.unresolvedReservations.items} t={t} />
        </section>
        <section aria-labelledby="music-owner-ledger-title">
          <h3 id="music-owner-ledger-title">{t("admin.musicAuditLedger")} ({report.usageLedger.totalCount})</h3>
          {report.usageLedger.items.length === 0 ? <p>{t("admin.musicAuditNone")}</p> : (
            <div className="table-scroll"><table>
              <thead><tr><th>{t("admin.musicAuditJob")}</th><th>{t("admin.musicAuditStatus")}</th><th>{t("admin.musicAuditGross")}</th><th>{t("admin.musicAuditReversed")}</th><th>{t("admin.musicAuditNet")}</th></tr></thead>
              <tbody>{report.usageLedger.items.map(item => <tr key={item.transactionId}>
                <td><code>{item.generationJobId}</code></td><td>{item.status}</td>
                <td>{amount(item.grossCustomerCharge, item.currency)}</td><td>{amount(item.reversedCustomerAmount, item.currency)}</td>
                <td>{amount(item.netCustomerCharge, item.currency)}</td>
              </tr>)}</tbody>
            </table></div>
          )}
        </section>

        {pageCount > 1 && <nav aria-label={t("admin.musicAuditPagination")} className="account-header">
          <button type="button" className="secondary-button" disabled={page <= 1} onClick={() => { setState("loading"); setPage(current => current - 1); }}>{t("admin.musicAuditPrevious")}</button>
          <span>{t("admin.musicAuditPage")} {page} / {pageCount}</span>
          <button type="button" className="secondary-button" disabled={page >= pageCount} onClick={() => { setState("loading"); setPage(current => current + 1); }}>{t("admin.musicAuditNext")}</button>
        </nav>}
      </>}
    </section>
  );
}
