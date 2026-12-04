"use client";

import { useEffect, useState } from "react";
import { ApiError } from "@/lib/api";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { settlementDenied, type SettlementLine, type SettlementStatus } from "@/lib/waylSettlementApi";
import { useLocale } from "./LocaleProvider";
import { settlementCopy } from "./waylSettlementCopy";

export function useSettlementLabels() {
  const { t, languagePackId } = useLocale();
  const tag = languagePackTag(languagePackId);
  const copy = settlementCopy(languagePackId);
  const money = new Intl.NumberFormat(tag, { style: "currency", currency: "IQD", currencyDisplay: "code", maximumFractionDigits: 0 });
  const dayFormat = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeZone: "UTC" });
  const timeFormat = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeStyle: "short", timeZone: "UTC" });
  return { copy, t, money: (value: string | bigint) => money.format(BigInt(value)),
    day: (value: string) => dayFormat.format(new Date(value)), timestamp: (value: string) => timeFormat.format(new Date(value)) };
}

export function SettlementStatusLabel({ status }: { status: SettlementStatus }) {
  const { copy } = useSettlementLabels();
  const labels = { awaitingBank: copy.waitingBank, difference: copy.difference, reconciled: copy.reconciled, void: copy.voided };
  return <span className={`settlement-status settlement-status--${status}`}>
    {labels[status]}
  </span>;
}

export function SettlementPager({ page, pageSize, total, change, label }: {
  page: number; pageSize: number; total: number; change: (next: number) => void; label: string;
}) {
  const { t } = useLocale();
  if (page === 1 && total <= pageSize) return null;
  return <nav className="finance-pagination" aria-label={label}>
    <button type="button" className="secondary-button" disabled={page <= 1} onClick={() => change(page - 1)}>{t("finance.previous")}</button>
    <span>{t("finance.page", { current: String(page), total: String(Math.max(page, Math.ceil(total / pageSize))) })}</span>
    <button type="button" className="secondary-button" disabled={page * pageSize >= total} onClick={() => change(page + 1)}>{t("finance.next")}</button>
  </nav>;
}

export function useSettlementQuery<T>(
  load: (signal: AbortSignal) => Promise<T>, revoked: () => void
) {
  const [result, setResult] = useState<{ load: typeof load; data: T } | null>(null);
  const [failure, setFailure] = useState<typeof load | null>(null);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const abort = new AbortController();
    load(abort.signal).then(data => {
      if (!abort.signal.aborted) setResult({ load, data });
    }).catch((error: unknown) => {
      if (abort.signal.aborted) return;
      if (settlementDenied(error)) revoked();
      else setFailure(() => load);
    });
    return () => abort.abort();
  }, [load, revoked, attempt]);
  function retry() { setFailure(null); setResult(null); setAttempt(v => v + 1); }
  return { data: result?.load === load ? result.data : null, failed: failure === load, retry };
}

export function SettlementPending({ failed, retry }: { failed: boolean; retry: () => void }) {
  const { t } = useLocale();
  return failed ? <div className="settlement-error"><p role="alert">{t("finance.loadError")}</p>
    <button className="secondary-button" type="button" onClick={retry}>{t("finance.refresh")}</button></div>
    : <p role="status">{t("finance.loading")}</p>;
}

export function useSettlementMutation(revoked: () => void) {
  const { copy, t } = useSettlementLabels();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  async function run(work: () => Promise<void>) {
    if (busy) return;
    setBusy(true); setError("");
    try { await work(); }
    catch (e) {
      if (settlementDenied(e)) revoked();
      else if (e instanceof ApiError && e.status === 409) setError(copy.conflict);
      else if (e instanceof ApiError && [400, 422].includes(e.status)) setError(copy.invalid);
      else setError(t("finance.saveError"));
    } finally { setBusy(false); }
  }
  return { busy, error, run, setError };
}

export function LineTable({ lines, choose }: {
  lines: SettlementLine[]; choose?: { selected: (line: SettlementLine) => boolean; toggle: (line: SettlementLine) => void; full: boolean };
}) {
  const { copy, day, money } = useSettlementLabels();
  return <div className="settlement-scroll" role="region" aria-label={copy.sourceLines} tabIndex={0}>
    <table><thead><tr>{choose && <th scope="col">{copy.choose}</th>}<th scope="col">{copy.lineRef}</th>
      <th scope="col">{copy.kind}</th><th scope="col">{copy.paymentRef}</th><th scope="col">{copy.date}</th>
      <th scope="col">{copy.amount}</th><th scope="col">{copy.fee}</th></tr></thead>
      <tbody>{lines.map(line => <tr key={line.kind + line.sourceId}>
        {choose && <td><input type="checkbox" aria-label={copy.choose + " " + line.sourceReference}
          checked={choose.selected(line)} disabled={choose.full && !choose.selected(line)} onChange={() => choose.toggle(line)} /></td>}
        <th scope="row"><bdi>{line.sourceReference}</bdi></th><td>{copy[line.kind]}</td><td><bdi>{line.paymentReference}</bdi></td>
        <td><time dateTime={line.date}>{day(line.date)}</time></td><td><bdi>{money(line.amountIqd)}</bdi></td><td><bdi>{money(line.feeIqd)}</bdi></td>
      </tr>)}</tbody></table></div>;
}
