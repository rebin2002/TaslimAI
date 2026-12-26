"use client";

import { useEffect, useRef, useState, type FormEvent } from "react";
import Link from "next/link";
import { ArrowUpRight, ChartNoAxesCombined, Landmark, ReceiptText, Wallet } from "lucide-react";
import { FinancePageHeader } from "./FinancePageHeader";
import { ApiError } from "@/lib/api";
import { financeApi, type FinanceCapabilities, type FinancePayment, type FinancePayments } from "@/lib/adminFinanceApi";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { PlanningPanel } from "./retail/PlanningPanel";
import { AdminFinanceAccess } from "./AdminFinanceAccess";
import { useAuth } from "./AuthProvider";
import { useLocale } from "./LocaleProvider";
import { ownerCapitalCopy } from "./ownerCapitalCopy";
import { ownerFinancialReportsCopy } from "./ownerFinancialReportsCopy";
import { settlementCopy } from "./waylSettlementCopy";

const pageSize = 25;

export function AdminFinanceView() {
  const { user } = useAuth();
  return user ? <FinanceWorkspace key={user.id} isAdmin={user.isAdmin} /> : null;
}

function FinanceWorkspace({ isAdmin }: { isAdmin: boolean }) {
  const { t, languagePackId } = useLocale();
  const [report, setReport] = useState<FinancePayments | null>(null);
  const [page, setPage] = useState(1);
  const [refresh, setRefresh] = useState(0);
  const [failure, setFailure] = useState<"restricted" | "loadError" | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const tag = languagePackTag(languagePackId);
  const selected = report?.payments.payments.find(row => row.paymentId === selectedId);
  const formatDate = (value: string) => new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeZone: "UTC" }).format(new Date(value));
  const money = (value: number, currency: string) => new Intl.NumberFormat(tag, {
    style: "currency", currency, currencyDisplay: "code", minimumFractionDigits: currency === "USD" ? 2 : 0,
    maximumFractionDigits: currency === "USD" ? 2 : 3,
  }).format(value);

  useEffect(() => {
    const controller = new AbortController();
    financeApi.payments(page, pageSize, controller.signal).then(data => {
      if (controller.signal.aborted) return;
      if (data.capabilities.canView) setReport(data);
      else setFailure("restricted");
    }).catch((error: unknown) => {
      if (!controller.signal.aborted) setFailure(error instanceof ApiError && [401, 403].includes(error.status) ? "restricted" : "loadError");
    });
    return () => controller.abort();
  }, [page, refresh]);

  function reload(next = page) {
    setReport(null);
    setFailure(null);
    setSelectedId(null);
    setPage(next);
    setRefresh(value => value + 1);
  }

  function updated(payment: FinancePayment) {
    setReport(current => current && ({
      ...current,
      payments: {
        ...current.payments,
        payments: current.payments.payments.map(item => item.paymentId === payment.paymentId ? payment : item),
      },
    }));
  }

  return <section className="account-page finance-page" aria-labelledby="finance-title">
    <FinancePageHeader titleId="finance-title" title={t("finance.title")} intro={t("finance.description")}
      backHref={isAdmin ? "/account/admin" : "/account"} backLabel={t(isAdmin ? "admin.center" : "admin.backAccount")} overview />
    {failure ? <div className="ui-panel finance-panel">
      <p role="alert">{t(`finance.${failure}`)}</p>
      <button className="secondary-button" type="button" onClick={() => reload()}>{t("finance.refresh")}</button>
    </div> : !report ? <p role="status" className="ui-panel finance-panel">{t("finance.loading")}</p> : <>
      <nav className="finance-destinations" aria-label={t("finance.title")}>
        {[
          ...(report.capabilities.canManageAccess ? [
            { href: "/account/admin/finance/reports", label: ownerFinancialReportsCopy(languagePackId).title, Icon: ChartNoAxesCombined },
            { href: "/account/admin/finance/capital", label: ownerCapitalCopy(languagePackId).title, Icon: Wallet },
          ] : []),
          { href: "/account/admin/finance/settlements", label: settlementCopy(languagePackId).title, Icon: Landmark },
          { href: "/account/admin/finance/provider-bills", label: t("bill.title"), Icon: ReceiptText },
        ].map(({ href, label, Icon }) => <Link key={href} href={href}>
          <span className="finance-destination-icon"><Icon size={21} aria-hidden="true" /></span>
          <span>{label}</span><ArrowUpRight className="finance-destination-arrow" size={16} aria-hidden="true" />
        </Link>)}
      </nav>
      {report.capabilities.canManageAccess && <PlanningPanel pack={languagePackId} />}
      <section className="ui-panel finance-panel" aria-labelledby="finance-payments-title">
        <div className="finance-heading">
          <h2 id="finance-payments-title">{t("finance.payments")}</h2>
          <button className="secondary-button" type="button" onClick={() => reload()}>{t("finance.refresh")}</button>
        </div>
        {report.payments.payments.length ? <div className="usage-table-wrap" role="region" tabIndex={0} aria-labelledby="finance-payments-title">
          <table className="usage-table finance-table">
            <thead><tr>
              {["reference", "verifiedDate", "grossIqd", "grossUsd", "draft", "settlement"].map(key => <th scope="col" key={key}>{t(`finance.${key}`)}</th>)}
            </tr></thead>
            <tbody>{report.payments.payments.map(row => <tr key={row.paymentId}>
              <th scope="row"><button type="button" id={`finance-ref-${row.paymentId}`} className="text-button" aria-expanded={selectedId === row.paymentId}
                aria-controls={selectedId === row.paymentId ? "finance-payment-detail" : undefined}
                onClick={() => setSelectedId(current => current === row.paymentId ? null : row.paymentId)}><bdi>{row.paymentReference}</bdi></button></th>
              <td>{formatDate(row.verifiedAt)}</td>
              <td><bdi>{money(row.grossIqd, "IQD")}</bdi></td>
              <td>{row.grossUsd == null ? "—" : <bdi>{money(row.grossUsd, "USD")}</bdi>}</td>
              <td>{row.draftName ? <bdi>{row.draftName}</bdi> : t(row.iqdPerUsd == null ? "finance.pendingDraft" : "finance.waitingErp")}</td>
              <td>{t(row.payoutReference ? "finance.matched" : "finance.unmatched")}</td>
            </tr>)}</tbody>
          </table>
        </div> : <p className="usage-empty">{t("finance.empty")}</p>}
        {(page > 1 || report.payments.totalCount > pageSize) && <nav className="finance-pagination" aria-label={t("finance.pages")}>
          <button className="secondary-button" type="button" disabled={page === 1} onClick={() => reload(page - 1)}>{t("finance.previous")}</button>
          <span>{t("finance.page", { current: String(page), total: String(Math.max(page, Math.ceil(report.payments.totalCount / pageSize))) })}</span>
          <button className="secondary-button" type="button" disabled={page * pageSize >= report.payments.totalCount} onClick={() => reload(page + 1)}>{t("finance.next")}</button>
        </nav>}
      </section>
      {selected && <PaymentDetail key={selected.paymentId} row={selected} capabilities={report.capabilities} updated={updated}
        recheck={() => reload()} close={() => {
          setSelectedId(null);
          document.getElementById(`finance-ref-${selected.paymentId}`)?.focus();
        }} money={money} formatDate={formatDate} />}
      {report.capabilities.canManageAccess && <AdminFinanceAccess recheck={() => reload()} />}
    </>}
  </section>;
}

type PaymentDetailProps = {
  row: FinancePayment;
  capabilities: FinanceCapabilities;
  updated: (row: FinancePayment) => void;
  recheck: () => void;
  close: () => void;
  money: (value: number, currency: string) => string;
  formatDate: (value: string) => string;
};

function PaymentDetail({ row, capabilities, updated, recheck, close, money, formatDate }: PaymentDetailProps) {
  const { t } = useLocale();
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState("");
  const [error, setError] = useState("");
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, []);

  async function submit(event: FormEvent<HTMLFormElement>, action: "draft" | "reconcile") {
    event.preventDefault();
    if (busy) return;
    const fields = new FormData(event.currentTarget);
    const field = (key: string) => String(fields.get(key) ?? "").trim();
    setBusy(true);
    setError("");
    setStatus("");
    try {
      const result = action === "draft"
        ? await financeApi.draft(row.paymentId, { iqdPerUsd: Number(field("rate")), rateSource: field("source") })
        : await financeApi.reconcile(row.paymentId, { payoutReference: field("reference"), payoutDate: field("date"),
            netIqd: Number(field("net")), feeIqd: Number(field("fee")) });
      updated(result);
      setStatus(action === "draft" ? "draftSaved" : "payoutSaved");
    } catch (caught) {
      if (caught instanceof ApiError && [401, 403].includes(caught.status)) recheck();
      else if (caught instanceof ApiError && caught.code === "erpnext_disabled") setError("disabled");
      else if (caught instanceof ApiError && caught.code === "erpnext_configuration") setError("configuration");
      else if (caught instanceof ApiError && caught.code === "erpnext_draft_conflict") setError("draftConflict");
      else if (caught instanceof ApiError && [400, 422].includes(caught.status)) setError(action === "draft" ? "rateError" : "checkValues");
      else if (caught instanceof ApiError && caught.status === 409) setError("conflict");
      else setError(action === "draft" ? "draftError" : "saveError");
    } finally { setBusy(false); }
  }

  const draftLink = row.draftName && row.draftUrl === `https://taslimai.frappe.cloud/desk/journal-entry/${encodeURIComponent(row.draftName)}`
    ? row.draftUrl : null;

  return <section className="ui-panel finance-panel" id="finance-payment-detail" aria-labelledby="finance-payment-title">
    <div className="finance-heading">
      <h2 id="finance-payment-title" tabIndex={-1} ref={heading}>{t("finance.payment")} <bdi>{row.paymentReference}</bdi></h2>
      <button className="text-button" type="button" onClick={close}>{t("finance.close")}</button>
    </div>
    <dl className="admin-inspector-grid">
      <div><dt>{t("finance.grossIqd")}</dt><dd><bdi>{money(row.grossIqd, "IQD")}</bdi></dd></div>
      <div><dt>{t("finance.rate")}</dt><dd><bdi>{row.iqdPerUsd ?? "—"}</bdi></dd></div>
      <div><dt>{t("finance.source")}</dt><dd><bdi>{row.rateSource ?? "—"}</bdi></dd></div>
      <div><dt>{t("finance.grossUsd")}</dt><dd><bdi>{row.grossUsd == null ? "—" : money(row.grossUsd, "USD")}</bdi></dd></div>
      <div><dt>{t("finance.draft")}</dt><dd>{draftLink && row.draftName
        ? <a href={draftLink} referrerPolicy="no-referrer" aria-label={t("finance.openDraft", { name: row.draftName })}><bdi>{row.draftName}</bdi></a>
        : (row.draftName || t(row.iqdPerUsd == null ? "finance.pendingDraft" : "finance.waitingErp"))}</dd></div>
      {row.payoutReference && <>
        <div><dt>{t("finance.settlementLine")}</dt><dd><bdi>{row.payoutReference}</bdi></dd></div>
        <div><dt>{t("finance.payoutDate")}</dt><dd>{row.payoutDate ? formatDate(row.payoutDate) : "—"}</dd></div>
        <div><dt>{t("finance.net")}</dt><dd><bdi>{row.netIqd == null ? "—" : money(row.netIqd, "IQD")}</bdi></dd></div>
        <div><dt>{t("finance.fee")}</dt><dd><bdi>{row.feeIqd == null ? "—" : money(row.feeIqd, "IQD")}</bdi></dd></div>
      </>}
    </dl>
    {capabilities.canCreateDrafts && !row.draftName && <form onSubmit={event => void submit(event, "draft")}>
      <fieldset className="finance-form" disabled={busy}>
        <legend>{t("finance.createDraft")}</legend>
        <label>{t("finance.rate")}<input name="rate" type="number" min="0.000001" step="0.000001" required defaultValue={row.iqdPerUsd ?? ""} readOnly={row.iqdPerUsd != null} /></label>
        <label>{t("finance.source")}<input name="source" maxLength={160} required defaultValue={row.rateSource ?? ""} readOnly={row.rateSource != null} /></label>
        <button className="secondary-button" type="submit">{t("finance.createDraft")}</button>
      </fieldset>
    </form>}
    {capabilities.canReconcile && !row.payoutReference && <form onSubmit={event => void submit(event, "reconcile")}>
      <fieldset className="finance-form" disabled={busy}>
        <legend>{t("finance.matchPayout")}</legend>
        <label>{t("finance.settlementLine")}<input required maxLength={160} name="reference" /></label>
        <label>{t("finance.payoutDate")}<input required type="date" min={row.verifiedAt.slice(0, 10)} max={new Date().toISOString().slice(0, 10)} name="date" /></label>
        <label>{t("finance.net")}<input required type="number" step="1" min="0" name="net" /></label>
        <label>{t("finance.fee")}<input required type="number" step="1" min="0" name="fee" /></label>
        <button className="secondary-button" type="submit">{t("finance.matchPayout")}</button>
      </fieldset>
    </form>}
    {error && <p role="alert" className="form-error">{t(`finance.${error}`)}</p>}
    <p role="status">{status && t(`finance.${status}`)}</p>
  </section>;
}
