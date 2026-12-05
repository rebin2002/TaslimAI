"use client";

import { useEffect, useState, type FormEvent } from "react";
import { ApiError, request } from "@/lib/api";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { useLocale } from "./LocaleProvider";
import { walletCopy } from "./providerWalletCopy";

const base = "/api/admin/finance/provider-wallet-statements";
const amounts = ["openingUsd", "cashTopUpsUsd", "creditsUsd", "usageUsd", "otherDebitsUsd", "closingUsd"] as const;
type Amount = (typeof amounts)[number];
type Scope = { provider: string; accountKey: string };
type Statement = Scope & Record<Amount, number> & {
  id: string; revision: number; statementReference: string; evidenceReference: string;
  topUpEvidenceReference: string | null; periodStart: string; periodEnd: string;
};
type Row = { statement: Statement; expectedClosingUsd: number; varianceUsd: number; openingDifferenceUsd: number | null };
type Page = { statements: Row[]; hasMore: boolean };
type Copy = ReturnType<typeof walletCopy>;

function denied(error: unknown) { return error instanceof ApiError && [401, 403].includes(error.status); }

export function ProviderBillWallet({ canReconcile, scopes }: { canReconcile: boolean; scopes?: Scope[] }) {
  const { languagePackId } = useLocale();
  const copy = walletCopy(languagePackId);
  const [choices, setChoices] = useState<Scope[] | null>(null);
  const [selected, setSelected] = useState("");
  const [failure, setFailure] = useState<"error" | "forbidden" | null>(null);
  const [refresh, setRefresh] = useState(0);
  useEffect(() => {
    if (scopes) return;
    const abort = new AbortController();
    request<Scope[]>("/api/admin/finance/provider-bills/scopes", { cache: "no-store", signal: abort.signal })
      .then(value => { if (!abort.signal.aborted) { setChoices(value); setFailure(null); } })
      .catch(e => { if (!abort.signal.aborted) { setChoices(null); setFailure(denied(e) ? "forbidden" : "error"); } });
    return () => abort.abort();
  }, [scopes, refresh]);
  const available = scopes ?? choices;
  const current = available?.find(s => s.accountKey === selected) ?? available?.[0];
  return <section className="ui-panel finance-panel bill-wallet" aria-label={copy.title}>
    <h2>{copy.title}</h2>
    {failure ? <p role="alert">{copy[failure]} <button className="text-button" type="button" onClick={() => setRefresh(refresh + 1)}>{copy.retry}</button></p>
      : !available ? <p role="status">{copy.loading}</p> : !current ? <p className="usage-empty">{copy.noAccounts}</p> : <>
        <label className="bill-wallet-account">{copy.account} <select value={current.accountKey} onChange={e => setSelected(e.target.value)}>
          {available.map(s => <option key={s.accountKey} value={s.accountKey}>{s.provider} · {s.accountKey.slice(-12)}</option>)}
        </select></label>
        <AccountStatements key={current.accountKey} scope={current} canReconcile={canReconcile} copy={copy} locale={languagePackTag(languagePackId)} />
      </>}
  </section>;
}

function AccountStatements({ scope, canReconcile, copy, locale }: { scope: Scope; canReconcile: boolean; copy: Copy; locale: string }) {
  const [page, setPage] = useState(1);
  const [version, setVersion] = useState(0);
  const [data, setData] = useState<Page | null>(null);
  const [editing, setEditing] = useState<Statement | "new" | null>(null);
  const [error, setError] = useState<"error" | "forbidden" | null>(null);
  const { provider, accountKey } = scope;
  const usd = new Intl.NumberFormat(locale, { style: "currency", currency: "USD", minimumFractionDigits: 2, maximumFractionDigits: 6 });
  function reload(next: number) { setData(null); setEditing(null); setError(null); setPage(next); setVersion(v => v + 1); }
  function deny() { setEditing(null); setData(null); setError("forbidden"); }
  useEffect(() => {
    const abort = new AbortController();
    const query = new URLSearchParams({ provider, accountKey, page: String(page) });
    request<Page>(`${base}?${query}`, { cache: "no-store", signal: abort.signal })
      .then(value => { if (!abort.signal.aborted) { setData(value); setError(null); } })
      .catch(e => { if (!abort.signal.aborted) { setData(null); setEditing(null); setError(denied(e) ? "forbidden" : "error"); } });
    return () => abort.abort();
  }, [provider, accountKey, page, version]);
  if (error) return <p role="alert">{copy[error]} <button className="text-button" type="button" onClick={() => reload(page)}>{copy.retry}</button></p>;
  if (!data) return <p role="status">{copy.loading}</p>;
  return <>
    <div className="finance-heading">
      <p>{copy.basis}</p>
      {!editing && <div className="bill-actions">
        <button type="button" className="secondary-button" onClick={() => reload(page)}>{copy.retry}</button>
        {canReconcile && <button type="button" className="primary-button" onClick={() => setEditing("new")}>{copy.add}</button>}
      </div>}
    </div>
    {editing && canReconcile && <WalletForm key={editing === "new" ? "new" : editing.id} scope={scope}
      row={editing === "new" ? null : editing} copy={copy} done={() => reload(1)} cancel={() => setEditing(null)} deny={deny} />}
    {!data.statements.length && <p className="usage-empty">{copy.empty}</p>}
    {data.statements.map(({ statement: s, expectedClosingUsd, varianceUsd, openingDifferenceUsd }) =>
      <details className="ui-panel finance-panel" key={s.id}>
        <summary><bdi>{s.statementReference}</bdi> · <bdi>{s.periodStart} – {s.periodEnd}</bdi> · {copy.closingUsd} <bdi>{usd.format(s.closingUsd)}</bdi> · {varianceUsd !== 0 || (openingDifferenceUsd ?? 0) !== 0 ? copy.review : copy.matched}</summary>
        <dl className="finance-details">
          {amounts.map(k => <div key={k}><dt>{copy[k]}</dt><dd><bdi>{usd.format(s[k])}</bdi></dd></div>)}
          <div><dt>{copy.expected}</dt><dd><bdi>{usd.format(expectedClosingUsd)}</bdi></dd></div>
          <div><dt>{copy.variance}</dt><dd><bdi>{usd.format(varianceUsd)}</bdi></dd></div>
          {openingDifferenceUsd != null && <div><dt>{copy.carry}</dt><dd><bdi>{usd.format(openingDifferenceUsd)}</bdi></dd></div>}
          <div><dt>{copy.evidenceReference}</dt><dd><bdi>{s.evidenceReference}</bdi></dd></div>
          {s.topUpEvidenceReference && <div><dt>{copy.topUpEvidenceReference}</dt><dd><bdi>{s.topUpEvidenceReference}</bdi></dd></div>}
        </dl>
        {canReconcile && !editing && <button type="button" className="secondary-button" onClick={() => setEditing(s)}>{copy.correct}</button>}
      </details>)}
    {(page > 1 || data.hasMore) && <div className="finance-pagination">
      <button type="button" className="secondary-button" disabled={page === 1} onClick={() => reload(page - 1)}>{copy.newer}</button>
      <button type="button" className="secondary-button" disabled={!data.hasMore} onClick={() => reload(page + 1)}>{copy.older}</button>
    </div>}
  </>;
}

function WalletForm({ scope, row, copy, done, cancel, deny }: { scope: Scope; row: Statement | null; copy: Copy; done: () => void; cancel: () => void; deny: () => void }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<"conflict" | "invalid" | "failed" | null>(null);
  const [topups, setTopups] = useState(row?.cashTopUpsUsd ?? 0);
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    const form = new FormData(event.currentTarget);
    const values = Object.fromEntries(form);
    const numeric = Object.fromEntries(amounts.map(k => [k, Number(form.get(k))]));
    setBusy(true); setError(null);
    try {
      await request(row ? `${base}/${encodeURIComponent(row.id)}` : base, { method: row ? "PUT" : "POST",
        body: JSON.stringify({ ...values, ...numeric, ...scope, expectedRevision: row?.revision }) }, true);
      done();
    } catch (e) {
      if (denied(e)) deny();
      else setError(e instanceof ApiError && e.status === 409 ? "conflict" : e instanceof ApiError && e.status === 400 ? "invalid" : "failed");
    } finally { setBusy(false); }
  }
  return <form onSubmit={save}>
    <fieldset className="finance-form" disabled={busy}>
      <legend>{row ? copy.correct : copy.add}</legend>
      {(["statementReference", "periodStart", "periodEnd", "evidenceReference"] as const).map(k =>
        <label key={k}>{copy[k]}<input name={k} type={k.startsWith("period") ? "date" : "text"} maxLength={k === "statementReference" ? 160 : 240} required defaultValue={row?.[k] ?? ""} /></label>)}
      {amounts.map(k => <label key={k}>{copy[k]} (USD)<input type="number" required name={k} step="0.000001" max="999999999.999999"
        min={k === "openingUsd" || k === "closingUsd" ? "-999999999.999999" : "0"} defaultValue={row?.[k] ?? ""}
        onChange={k === "cashTopUpsUsd" ? e => setTopups(Number(e.target.value)) : undefined} /></label>)}
      <label>{copy.topUpEvidenceReference}<input name="topUpEvidenceReference" maxLength={240} required={topups > 0} defaultValue={row?.topUpEvidenceReference ?? ""} /></label>
      {row && <label>{copy.reason}<input name="correctionReason" maxLength={240} required /></label>}
      <button type="submit" className="primary-button">{copy.save}</button>
      <button type="button" className="secondary-button" onClick={cancel}>{copy.cancel}</button>
    </fieldset>
    {error && <p role="alert" className="form-error">{copy[error]}</p>}
  </form>;
}
