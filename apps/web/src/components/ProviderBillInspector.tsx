import { useEffect, useRef, useState, type FormEvent } from "react";
import { billApi, billError, type BillDetail, type UsageComparison, type UsageLine, type UsageGroup } from "@/lib/providerBillApi";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { useLocale } from "./LocaleProvider";

type InspectorProps = { id: string; editable: boolean; close: () => void; revoked: () => void; updated: (data: BillDetail) => void };
const pageSize = 25;

export function BillPagination({ page, pageSize, total, label, change }: {
  page: number; pageSize: number; total: number; label: string; change: (page: number) => void;
}) {
  const { t } = useLocale();
  const pages = Math.max(page, Math.ceil(total / pageSize));
  if (pages < 2) return null;
  return <nav className="finance-pagination" aria-label={label}>
    <button className="secondary-button" type="button" disabled={page === 1} onClick={() => change(page - 1)}>{t("finance.previous")}</button>
    <span>{t("finance.page", { current: String(page), total: String(pages) })}</span>
    <button className="secondary-button" type="button" disabled={page === pages} onClick={() => change(page + 1)}>{t("finance.next")}</button>
  </nav>;
}

function useBillFormat() {
  const { languagePackId } = useLocale();
  const tag = languagePackTag(languagePackId);
  const num = new Intl.NumberFormat(tag, { style: "currency", currency: "USD", minimumFractionDigits: 2, maximumFractionDigits: 8 });
  const dates = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeZone: "UTC" });
  const times = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeStyle: "short", timeZone: "UTC" });
  return { timestamp: (v: string) => times.format(new Date(v)) + " UTC", money: (v: number | null) => v == null ? "—" : num.format(v), date: (v: string) => dates.format(new Date(v)) };
}
function Facts({ entries }: { entries: [string, string | number | null][] }) {
  return <dl className="admin-inspector-grid">{entries.map(([label, value]) =>
    <div key={label}><dt>{label}</dt><dd><bdi>{value ?? "—"}</bdi></dd></div>)}</dl>;
}

export function ProviderBillInspector({ id, editable, close, revoked, updated }: InspectorProps) {
  const { t } = useLocale();
  const { money, date, timestamp } = useBillFormat();
  const [detail, setDetail] = useState<BillDetail | null>(null);
  const [load, setLoad] = useState(0);
  const [problem, setProblem] = useState("");
  const [busy, setBusy] = useState(false);
  const [erpRefreshFailed, setErpRefreshFailed] = useState(false);
  const [drill, setDrill] = useState<"evidence" | "breakdown" | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const onRevoke = useRef(revoked);
  useEffect(() => { onRevoke.current = revoked; }, [revoked]);
  useEffect(() => {
    const ac = new AbortController();
    billApi.get(id, ac.signal).then(data => { if (!ac.signal.aborted) setDetail(data); }).catch(err => {
      if (ac.signal.aborted) return;
      if (billError(err) === "finance.restricted") onRevoke.current(); else setProblem("finance.loadError");
    });
    return () => ac.abort();
  }, [id, load]);
  useEffect(() => { heading.current?.focus(); }, [detail?.bill.id]);

  async function change(action: () => Promise<BillDetail>, erp = false) {
    if (busy) return;
    setBusy(true); setProblem("");
    try { const data = await action(); setDetail(data); updated(data); if (erp) setErpRefreshFailed(false); }
    catch (err) { if (erp) setErpRefreshFailed(true); const key = billError(err); if (key === "finance.restricted") revoked(); else setProblem(key); }
    finally { setBusy(false); }
  }

  const reload = () => { setDetail(null); setProblem(""); setLoad(v => v + 1); };
  if (!detail) return <section className="ui-panel finance-panel">{problem ? <><p role="alert">{t(problem)}</p>
    <button type="button" className="secondary-button" onClick={reload}>{t("bill.reload")}</button></> : <p role="status">{t("finance.loading")}</p>}</section>;
  const { bill, usage, currentUsage } = detail;
  const isOpen = bill.reviewStatus === "open";
  const recorded = bill.reviewStatus !== "void" && !isOpen;
  // Match the single escaped path segment returned by ERPNext verification (RFC 3986).
  const documentSegment = bill.erpInvoiceName && encodeURIComponent(bill.erpInvoiceName)
    .replace(/[!'()*]/g, char => "%" + char.charCodeAt(0).toString(16).toUpperCase());
  const safeErpLink = documentSegment && bill.erpUrl === "https://taslimai.frappe.cloud/desk/purchase-invoice/" + documentSegment;
  function audit(e: FormEvent<HTMLFormElement>, action: "resolve" | "void") {
    e.preventDefault();
    const data = new FormData(e.currentTarget);
    void change(() => billApi[action](id, { revision: bill.revision, note: String(data.get("note") ?? "").trim(),
      evidenceReference: String(data.get("evidence") ?? "").trim() }));
  }
  function match(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const documentName = bill.erpInvoiceName ?? String(new FormData(e.currentTarget).get("documentName") ?? "").trim();
    void change(async () => ({ ...detail!, bill: { ...bill, ...await billApi.match(id, documentName) } }), true);
  }

  return <section className="ui-panel finance-panel bill-details" aria-labelledby="bill-detail-heading">
    <div className="finance-heading"><h2 id="bill-detail-heading" tabIndex={-1} ref={heading}>{t("bill.details")} · <bdi>{bill.invoiceReference}</bdi></h2>
      <button type="button" className="text-button" onClick={close}>{t("finance.close")}</button></div>
    <Facts entries={[[t("bill.scope"), bill.provider + " · " + bill.accountKey.slice(-12)], [t("bill.invoiceDate"), date(bill.invoiceDate)],
      [t("bill.period"), date(bill.periodStart) + " – " + date(bill.periodEnd)], [t("bill.evidenceRef"), bill.evidenceReference],
      [t("bill.billed"), money(bill.billedUsageUsd)], [t("bill.credit"), money(bill.creditUsd)], [t("bill.tax"), money(bill.taxUsd)],
      [t("bill.otherCharges"), money(bill.otherChargesUsd)], [t("bill.invoiceTotal"), money(bill.invoiceTotalUsd)],
      [t("bill.confirmed"), money(usage.confirmedCount ? usage.confirmedUsd : null)], [t("bill.variance"), money(bill.varianceUsd)], [t("bill.review"), t("bill." + bill.reviewStatus)]]} />
    <p className="bill-metric-note">{t("bill.varianceHint")}</p>
    {problem && <div role="alert"><p>{t(problem)}</p><button className="secondary-button" type="button" onClick={reload}>{t("bill.reload")}</button></div>}
    <h3>{t("bill.usage")}</h3>
    <Coverage summary={usage} />
    {currentUsage && <section aria-label={t("bill.current")}><h4>{t("bill.current")}</h4>
      <Coverage summary={currentUsage} /></section>}
    <p>{t("bill.coverage")}</p>
    <SupplierLines detail={detail} />
    <div className="bill-actions">
      <button type="button" className="secondary-button" aria-expanded={drill === "breakdown"} onClick={() => setDrill(v => v === "breakdown" ? null : "breakdown")}>{t("bill.byModel")}</button>
      <button type="button" className="secondary-button" aria-expanded={drill === "evidence"} onClick={() => setDrill(v => v === "evidence" ? null : "evidence")}>{t("bill.viewUsage")}</button>
      {editable && isOpen && <button type="button" className="secondary-button" disabled={busy}
        onClick={() => void change(() => billApi.refresh(id, bill.revision))}>{t("bill.refreshEvidence")}</button>}
    </div>
    {drill && <UsageDrill key={drill + bill.revision} id={id} type={drill} revoked={revoked} />}
    {recorded && <section><h3>{t("bill.resolution")}</h3><Facts entries={[
      [t("bill.review"), t("bill." + bill.reviewStatus)], [t("bill.reviewer"), detail.reviewedByDisplayName ? detail.reviewedByDisplayName + " · " + bill.resolvedBy : bill.resolvedBy],
      [t("bill.dateReviewed"), bill.resolvedAt && timestamp(bill.resolvedAt)], [t("bill.note"), bill.resolutionNote], [t("bill.evidenceRef"), bill.resolutionEvidence]]} /></section>}
    {bill.voidedAt && <section><h3>{t("bill.void")}</h3><Facts entries={[[t("bill.voidedBy"), detail.voidedByDisplayName ? detail.voidedByDisplayName + " · " + bill.voidedBy : bill.voidedBy],
      [t("bill.dateReviewed"), timestamp(bill.voidedAt)], [t("bill.note"), bill.voidNote], [t("bill.evidenceRef"), bill.voidEvidence]]} /></section>}
    {editable && isOpen && <ReviewForm key={bill.revision} action="resolve" disabled={busy || Boolean(currentUsage)} onSubmit={e => audit(e, "resolve")} />}

    <section><h3>{t("bill.erp")}</h3>
      {bill.erpCheckedAt && erpRefreshFailed && <p role="status">{t("bill.previousBalance")}</p>}
      {bill.erpInvoiceName ? <>
        {safeErpLink ? <a href={bill.erpUrl!} referrerPolicy="no-referrer"><bdi>{bill.erpInvoiceName}</bdi></a> : <bdi>{bill.erpInvoiceName}</bdi>}
        <Facts entries={[[t("finance.settlement"), bill.erpPaymentStatus && t("bill." + bill.erpPaymentStatus)],
          [t("bill.outstandingUsd"), money(bill.erpOutstandingUsd)], [t("bill.checkedAt"), bill.erpCheckedAt && timestamp(bill.erpCheckedAt)]]} />
      </> : <p>{t("bill.unlinked")}</p>}
      {editable && recorded && <form onSubmit={match}><fieldset className="finance-form" disabled={busy}>
        <legend>{t("bill.erp")}</legend>{!bill.erpInvoiceName && <label>{t("bill.erpName")}<input name="documentName" maxLength={140} required /></label>}
        <button type="submit" className="secondary-button">{t(bill.erpInvoiceName ? "bill.refreshErp" : "bill.verify")}</button>
      </fieldset></form>}
    </section>
    {editable && !bill.voidedAt && !bill.erpInvoiceName && <details><summary>{t("bill.voidAction")}</summary><p>{t("bill.voidHint")}</p>
      <ReviewForm action="void" disabled={busy} onSubmit={e => audit(e, "void")} /></details>}
  </section>;
}

function ReviewForm({ action, disabled, onSubmit }: { action: "resolve" | "void"; disabled: boolean; onSubmit: (event: FormEvent<HTMLFormElement>) => void }) {
  const { t } = useLocale();
  return <form onSubmit={onSubmit}><fieldset className="finance-form" disabled={disabled}>
    <legend>{t(action === "resolve" ? "bill.resolution" : "bill.voidAction")}</legend>
    <label>{t("bill.note")}<textarea name="note" rows={2} maxLength={500} required /></label>
    <label>{t("bill.evidenceRef")}<input name="evidence" maxLength={240} required /></label>
    <button className="secondary-button" type="submit">{t(action === "resolve" ? "bill.resolve" : "bill.voidAction")}</button>
  </fieldset></form>;
}
function Coverage({ summary }: { summary: UsageComparison }) {
  const { t } = useLocale();
  const { money } = useBillFormat();
  return <Facts entries={[[t("bill.confirmed"), money(summary.confirmedCount ? summary.confirmedUsd : null)],
    [t("bill.reported"), money(summary.reportedUsd)], [t("bill.estimated"), money(summary.estimatedUsd)],
    [t("bill.unresolved"), summary.unresolvedCount], [t("bill.unscopedAttempts"), summary.unscopedAttemptCount],
    [t("bill.unscopedLedger"), summary.unscopedLedgerCount], [t("bill.unallocated"), money(summary.unallocatedRecordedUsd)]]} />;
}

function UsageDrill({ id, type, revoked }: { id: string; type: "evidence" | "breakdown"; revoked: () => void }) {
  const { t } = useLocale();
  const { money, date } = useBillFormat();
  const [entries, setEntries] = useState<{ lines: UsageLine[]; groups: UsageGroup[]; total: number } | null>(null);
  const [page, setPage] = useState(1);
  const [reload, setReload] = useState(0);
  const [problem, setProblem] = useState(false);
  const revoke = useRef(revoked);
  useEffect(() => { revoke.current = revoked; }, [revoked]);
  useEffect(() => {
    const ac = new AbortController();
    async function load() {
      try {
        const value = type === "evidence" ? await billApi.evidence(id, page, pageSize, ac.signal).then(d => ({ lines:d.items, groups:[], total:d.totalCount }))
          : await billApi.breakdown(id, page, pageSize, ac.signal).then(d => ({ lines:[], groups:d.items, total:d.totalCount }));
        if (!ac.signal.aborted) setEntries(value);
      } catch (err) { if (!ac.signal.aborted) { if (billError(err) === "finance.restricted") revoke.current(); else setProblem(true); } }
    }
    void load(); return () => ac.abort();
  }, [id, page, type, reload]);
  if (problem) return <div role="alert">{t("finance.loadError")} <button type="button" className="text-button" onClick={() => { setProblem(false); setReload(v => v + 1); }}>{t("finance.refresh")}</button></div>;
  if (!entries) return <p role="status">{t("finance.loading")}</p>;
  const isDetail = type === "evidence";
  const title = t(isDetail ? "bill.attempts" : "bill.byModel");
  return <section><h4>{title}</h4>{entries.total > 0 ? <div className="usage-table-wrap" role="region" aria-label={title} tabIndex={0}>
    <table className="usage-table finance-table"><thead><tr>
      {(isDetail ? ["date","feature","work","user","basis","amount"] : ["date","model","confirmed","reported","estimated","unresolved"]).map(key => <th scope="col" key={key}>{t("bill." + key)}</th>)}
    </tr></thead><tbody>
      {entries.lines.map(row => <tr key={row.attemptId}><td>{date(row.startedAt)}</td><td><bdi>{row.feature}</bdi><br /><bdi>{row.model ?? "—"}</bdi></td>
        <td className="bill-ids"><bdi>{row.jobId}</bdi><bdi>{row.attemptId}</bdi></td><td className="bill-ids"><bdi>{row.userDisplayName}</bdi><bdi>{row.userId}</bdi><bdi>{row.workspaceName}</bdi><bdi>{row.workspaceId}</bdi></td>
        <td>{t("bill." + row.evidenceKind)}</td><td><bdi>{money(row.amountUsd)}</bdi></td></tr>)}
      {entries.groups.map(row => <tr key={JSON.stringify([row.day,row.model])}><td>{date(row.day)}</td><td><bdi>{row.model ?? "—"}</bdi></td>
        <td>{money(row.confirmedCount ? row.confirmedUsd : null)}</td><td>{money(row.reportedUsd)}</td><td>{money(row.estimatedUsd)}</td><td>{row.unresolvedCount}</td></tr>)}
    </tbody></table></div> : <p>{t("bill.attemptEmpty")}</p>}
    <BillPagination page={page} pageSize={pageSize} total={entries.total} label={t("bill.usagePages")} change={n => { setEntries(null); setPage(n); }} />
  </section>;
}

function SupplierLines({detail}: {detail: BillDetail}) {
  const {t} = useLocale();
  const {money,date} = useBillFormat();
  if (!detail.reviewedLineComparisons?.length) return <p>{t("bill.unallocatedVariance")}</p>;
  const lines = detail.reviewedLineComparisons;
  const current = detail.currentLineComparisons;
  return <section><h3>{t("bill.lines")}</h3><div className="usage-table-wrap" role="region" tabIndex={0} aria-label={t("bill.lines")}>
    <table className="usage-table finance-table"><thead><tr>{["lineDay","model","billed","confirmed","variance",...(current ? ["latestVariance"] : [])].map(key => <th scope="col" key={key}>{t("bill."+key)}</th>)}</tr></thead>
      <tbody>{lines.map(row => <tr key={JSON.stringify([row.day,row.model])}><td>{date(row.day)}</td><td><bdi>{row.model}</bdi></td>
        <td>{money(row.invoicedUsd)}</td><td>{money(row.confirmedUsd)}</td><td>{money(row.varianceUsd)}</td>{current && <td>{money(current.find(line => line.day === row.day && line.model === row.model)?.varianceUsd ?? null)}</td>}</tr>)}</tbody></table>
    </div><p>{t("bill.unassigned")} <bdi>{money(detail.unitemizedBilledUsd)}</bdi></p><p>{t("bill.varianceUnassigned")} <bdi>{money(detail.unallocatedVarianceUsd)}</bdi></p></section>;
}
