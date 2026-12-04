"use client";

import Link from "next/link";
import { ArrowLeft } from "lucide-react";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { financeApi, type FinanceCapabilities } from "@/lib/adminFinanceApi";
import { billApi, billError, type BillDetail, type BillList, type BillScope } from "@/lib/providerBillApi";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { useAuth } from "./AuthProvider";
import { useLocale } from "./LocaleProvider";
import { ProviderBillInspector, BillPagination } from "./ProviderBillInspector";
import { ProviderBillWallet } from "./ProviderBillWallet";

const base = "/account/admin/finance/provider-bills";
const pageSize = 25;
const scopeLabel = (scope: BillScope) => scope.provider + " · " + scope.accountKey.slice(-12);

export function ProviderBillsView({ wallets = false }: { wallets?: boolean }) {
  const { user } = useAuth();
  return user ? <BillWorkspace key={user.id} wallets={wallets} /> : null;
}

function BillWorkspace({ wallets }: { wallets: boolean }) {
  const { t, languagePackId } = useLocale();
  const tag = languagePackTag(languagePackId);
  const [rows, setRows] = useState<BillList | null>(null);
  const [rights, setRights] = useState<FinanceCapabilities | null>(null);
  const [page, setPage] = useState(1);
  const [reload, setReload] = useState(0);
  const [selected, setSelected] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const [problem, setProblem] = useState("");
  const [notice, setNotice] = useState("");
  const money = new Intl.NumberFormat(tag, { style: "currency", currency: "USD", maximumFractionDigits: 8 });
  const date = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeZone: "UTC" });
  useEffect(() => {
    const ac = new AbortController();
    async function load() {
      try {
        const data = wallets ? null : await billApi.list(page, pageSize, ac.signal);
        const capabilities = data ? data.capabilities : await financeApi.capabilities(ac.signal);
        if (!ac.signal.aborted) {
          if (capabilities.canView) { setRights(capabilities); setRows(data); }
          else setProblem("finance.restricted");
        }
      } catch (err) {
        if (!ac.signal.aborted) setProblem(billError(err) === "finance.restricted" ? "finance.restricted" : "finance.loadError");
      }
    }
    void load();
    return () => ac.abort();
  }, [page, reload, wallets]);

  function reloadRows(next = page) {
    setRows(null); setRights(null); setProblem(""); setPage(next); setReload(r => r + 1);
  }

  function revoked() {
    setRights(null); setRows(null); setSelected(null); setCreating(false); setNotice(""); setProblem("finance.restricted");
  }

  function updated({ bill }: BillDetail) {
    setRows(current => current && { ...current, bills: current.bills.map(old => old.id === bill.id ? bill : old) });
  }

  return <section className="account-page finance-page" aria-labelledby="bills-title">
    <header className="account-header"><div>
      <Link href="/account/admin/finance" className="back-link"><ArrowLeft size={14} aria-hidden="true" /> {t("finance.title")}</Link>
      <h1 id="bills-title">{t("bill.title")}</h1>
    </div></header>
    {problem ? <section className="account-card"><p role="alert">{t(problem)}</p>
      <button type="button" className="secondary-button" onClick={() => reloadRows()}>{t("finance.refresh")}</button></section>
      : !rights ? <p className="account-card" role="status">{t("finance.loading")}</p> : <>
      <nav className="bill-tabs" aria-label={t("bill.title")}>
        <Link aria-current={!wallets ? "page" : undefined} href={base}>{t("bill.invoices")}</Link>
        <Link aria-current={wallets ? "page" : undefined} href={base + "/wallets"}>{t("bill.wallets")}</Link>
      </nav>
      {wallets ? <ProviderBillWallet canReconcile={rights.canReconcile} /> : rows && <>
        <section className="account-card bill-register" aria-labelledby="bill-register-heading">
          <div className="finance-heading"><h2 id="bill-register-heading">{t("bill.invoices")}</h2>
            <div className="bill-actions">
              <button type="button" className="secondary-button" onClick={() => { setSelected(null); setCreating(false); reloadRows(); }}>{t("finance.refresh")}</button>
              {rights.canReconcile && <button type="button" className="primary-button" aria-expanded={creating}
                onClick={() => { setCreating(v => !v); setNotice(""); setSelected(null); }}>{t("bill.new")}</button>}
            </div>
          </div>
          {creating && rights.canReconcile && <NewInvoice revoked={revoked} onCreated={detail => {
            setCreating(false); setNotice("bill.saved"); setSelected(detail.bill.id); reloadRows(1);
          }} />}
          {notice && <p role="status">{t(notice)}</p>}
          {rows.bills.length ? <div className="usage-table-wrap" role="region" tabIndex={0} aria-labelledby="bill-register-heading">
            <table className="usage-table finance-table"><thead><tr>
              {["invoiceRef", "provider", "period", "invoiceTotal", "variance", "review"].map(key => <th scope="col" key={key}>{t("bill." + key)}</th>)}
            </tr></thead><tbody>{rows.bills.map(row => <tr key={row.id}>
              <th scope="row"><button className="text-button" type="button" id={"bill-ref-" + row.id} aria-expanded={selected === row.id}
                onClick={() => { setCreating(false); setSelected(old => old === row.id ? null : row.id); setNotice(""); }}><bdi>{row.invoiceReference}</bdi></button></th>
              <td><bdi>{row.provider}</bdi></td><td><bdi>{date.format(new Date(row.periodStart))} – {date.format(new Date(row.periodEnd))}</bdi></td>
              <td><bdi>{money.format(row.invoiceTotalUsd)}</bdi></td><td><bdi>{row.varianceUsd == null ? "—" : money.format(row.varianceUsd)}</bdi></td>
              <td>{t("bill." + row.reviewStatus)}</td></tr>)}</tbody></table>
          </div> : <p className="usage-empty">{t("bill.empty")}</p>}
          <BillPagination page={page} pageSize={pageSize} total={rows.totalCount} label={t("bill.pages")} change={n => {
            setSelected(null); setCreating(false); setNotice(""); reloadRows(n);
          }} />
        </section>
        {selected && <ProviderBillInspector key={selected} id={selected} editable={rights.canReconcile} updated={updated} revoked={revoked}
          close={() => { setSelected(null); document.getElementById("bill-ref-" + selected)?.focus(); }} />}
      </>}
    </>}
  </section>;
}

function NewInvoice({ onCreated, revoked }: { onCreated: (detail: BillDetail) => void; revoked: () => void }) {
  const { t } = useLocale();
  const onRevoke = useRef(revoked);
  useEffect(() => { onRevoke.current = revoked; }, [revoked]);
  const nextLine = useRef(0);
  const [lines, setLines] = useState<number[]>([]);
  const [scopes, setScopes] = useState<BillScope[] | null>(null);
  const [problem, setProblem] = useState("");
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    const ac = new AbortController();
    billApi.scopes(ac.signal).then(data => { if (!ac.signal.aborted) setScopes(data); })
      .catch(err => { if (!ac.signal.aborted) { if (billError(err) === "finance.restricted") onRevoke.current(); else setProblem("finance.loadError"); } });
    return () => ac.abort();
  }, []);

  async function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    if (!scopes || busy) return;
    const data = new FormData(e.currentTarget);
    const read = (key: string) => String(data.get(key) ?? "").trim();
    const scope = scopes.find(item => item.accountKey === read("scope"));
    if (!scope) { setProblem("bill.check"); return; }
    setBusy(true); setProblem("");
    try {
      const result = await billApi.create({ ...scope, invoiceReference: read("invoiceReference"), invoiceDate: read("invoiceDate"),
        periodStart: read("periodStart"), periodEnd: read("periodEnd"), evidenceReference: read("evidenceReference"),
        billedUsageUsd: read("billedUsageUsd"), creditUsd: read("creditUsd") || "0", taxUsd: read("taxUsd") || "0", otherChargesUsd: read("otherChargesUsd") || "0",
        invoiceLines: lines.map(n => ({ day: read("day" + n), model: read("model" + n), amountUsd: read("amount" + n) })) });
      onCreated(result);
    } catch (err) {
      const message = billError(err);
      if (message === "finance.restricted") revoked(); else setProblem(message);
    } finally { setBusy(false); }
  }

  const today = new Date().toISOString().slice(0, 10);
  return <div>{problem && <p role="alert" className="form-error">{t(problem)}</p>}
    {scopes === null ? !problem && <p role="status">{t("finance.loading")}</p>
      : !scopes.length ? <p>{t("bill.noScopes")}</p> : <form onSubmit={submit}>
        <p>{t("bill.scopeHint")}</p><fieldset className="finance-form" disabled={busy}><legend>{t("bill.new")}</legend>
          <label>{t("bill.scope")}<select name="scope" required defaultValue="">
            <option value="" disabled>{t("bill.selectScope")}</option>
            {scopes.map(scope => <option key={scope.accountKey} value={scope.accountKey}>{scopeLabel(scope)}</option>)}
          </select></label>
          <label>{t("bill.invoiceRef")}<input name="invoiceReference" maxLength={140} required /></label>
          <label>{t("bill.invoiceDate")}<input name="invoiceDate" type="date" max={today} required /></label>
          <label>{t("bill.start")}<input name="periodStart" type="date" max={today} required /></label>
          <label>{t("bill.end")}<input name="periodEnd" type="date" max={today} required /></label>
          <label>{t("bill.evidenceRef")}<input name="evidenceReference" maxLength={240} required /></label>
          <label>{t("bill.billed")}<input name="billedUsageUsd" type="number" min=".01" step=".01" required /></label>
          <label>{t("bill.credit")}<input name="creditUsd" type="number" min="0" step=".01" defaultValue="0" /></label>
          <label>{t("bill.tax")}<input name="taxUsd" type="number" min="0" step=".01" defaultValue="0" /></label>
          <label>{t("bill.otherCharges")}<input name="otherChargesUsd" type="number" min="0" step=".01" defaultValue="0" /></label>
          <div className="bill-line-entry"><h3>{t("bill.lines")}</h3><p>{t("bill.itemHint")}</p>
            {lines.map((n,index) => <fieldset className="finance-form" key={n}><legend>{t("bill.line", { n: String(index + 1) })}</legend>
              <label>{t("bill.lineDay")}<input required type="date" name={"day" + n} max={today} /></label>
              <label>{t("bill.model")}<input required maxLength={160} name={"model" + n} /></label>
              <label>{t("bill.amount")}<input required type="number" min="0" step=".00000001" name={"amount" + n} /></label>
              <button type="button" className="text-button" onClick={() => setLines(existing => existing.filter(v => v !== n))}>
                {t("bill.remove", { n: String(index + 1) })}</button>
            </fieldset>)}
            <button className="text-button" type="button" disabled={lines.length >= 100}
              onClick={() => { const n = ++nextLine.current; setLines(existing => [...existing, n]); }}>{t("bill.add")}</button>
          </div><button type="submit" className="primary-button">{t("common.save")}</button>
        </fieldset></form>}
  </div>;
}
