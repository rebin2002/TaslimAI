"use client";

import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";
import Link from "next/link";
import { settlementApi, settlementInput, type SettlementDetail, type SettlementKind, type SettlementLine } from "@/lib/waylSettlementApi";
import { LineTable, SettlementPager, SettlementPending, useSettlementLabels, useSettlementMutation, useSettlementQuery } from "./WaylSettlementParts";

const selectionLimit = 100;
const candidatePageSize = 12;
const lineKey = (line: SettlementLine) => line.kind + line.sourceId;

export function WaylSettlementNew({ close, created, revoked }: {
  close: () => void; created: (result: SettlementDetail) => void; revoked: () => void;
}) {
  const { copy, money, t } = useSettlementLabels();
  const { busy, error, setError, run } = useSettlementMutation(revoked);
  const requestId = useRef<string | null>(null);
  const title = useRef<HTMLHeadingElement>(null);
  useEffect(() => { title.current?.focus(); }, []);
  const [date, setDate] = useState("");
  const [reference, setReference] = useState("");
  const [net, setNet] = useState("");
  const [selection, setSelection] = useState<SettlementLine[]>([]);
  const totals = selection.reduce((sum, line) => {
    if (line.kind === "refund") sum.refunds += BigInt(line.amountIqd);
    else { sum.gross += BigInt(line.amountIqd); sum.fees += BigInt(line.feeIqd); }
    return sum;
  }, { gross: BigInt(0), fees: BigInt(0), refunds: BigInt(0) });
  const expected = totals.gross - totals.fees - totals.refunds;
  const signedNet = settlementInput(net);

  function toggle(line: SettlementLine) {
    setSelection(current => {
      if (current.some(item => lineKey(item) === lineKey(line))) return current.filter(item => lineKey(item) !== lineKey(line));
      return current.length < selectionLimit ? [...current, line] : current;
    });
  }
  async function save(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    if (signedNet === null || !reference.trim() || !date || !selection.length || selection.length > selectionLimit) {
      setError(copy.invalid); return;
    }
    await run(async () => {
      requestId.current ??= crypto.randomUUID();
      created(await settlementApi.create({ statementReference: reference.trim(), payoutDate: date, statementNetIqd: signedNet,
        collectionIds: selection.filter(line => line.kind === "collection").map(line => line.sourceId),
        refundIds: selection.filter(line => line.kind === "refund").map(line => line.sourceId), requestId: requestId.current }));
    });
  }
  return <form className="ui-panel finance-panel settlement-panel settlement-compose" onSubmit={save} aria-busy={busy}>
    <div className="settlement-heading"><h2 tabIndex={-1} ref={title}>{copy.newStatement}</h2>
      <button type="button" disabled={busy} className="text-button" onClick={close}>{copy.cancel}</button></div>
    <fieldset disabled={busy}>
      <div className="settlement-form-grid">
        <label>{copy.statementRef}<input required name="statementReference" maxLength={160} value={reference} onChange={e => setReference(e.target.value)} /></label>
        <label>{copy.payoutDate}<input required name="payoutDate" type="date" max={new Date().toISOString().slice(0, 10)}
          value={date} disabled={selection.length > 0} onChange={e => setDate(e.target.value)} />
          {selection.length > 0 && <small>{copy.dateLocked}</small>}</label>
        <label>{copy.statementNet}<input name="statementNetIqd" dir="ltr" required maxLength={19} value={net} onChange={e => setNet(e.target.value)}
          aria-invalid={net.length > 0 && signedNet === null} /><small>{copy.signedHelp}</small></label>
      </div>

      <section className="settlement-block" aria-labelledby="settlement-sources"><h3 id="settlement-sources">{copy.sourceLines}</h3>
        <p>{copy.sourcesHelp}</p>
        {date ? <Candidates key={date} date={date} selection={selection} toggle={toggle} revoked={revoked} /> : <p className="settlement-empty">{copy.selectDate}</p>}
      </section>
      <section className="settlement-block" aria-labelledby="settlement-selected"><h3 id="settlement-selected">
        {copy.selection} <span className="settlement-count">{selection.length} / {selectionLimit}</span></h3>
        {selection.length > 0 && <ul className="settlement-selected-list">{selection.map(line => <li key={lineKey(line)}>
          <span>{copy[line.kind]} · <bdi>{line.sourceReference}</bdi></span><bdi>{money(line.amountIqd)}</bdi>
          <button type="button" className="text-button" aria-label={copy.remove + " " + line.sourceReference} onClick={() => toggle(line)}>{copy.remove}</button>
        </li>)}</ul>}
        {selection.length === selectionLimit && <p role="status">{copy.selectLimit}</p>}
        <dl className="settlement-facts">
          {([[copy.gross, totals.gross], [copy.fees, totals.fees], [copy.refunds, totals.refunds], [copy.expectedNet, expected]] as const).map(([label, value]) =>
            <div key={label}><dt>{label}</dt><dd><bdi>{money(value)}</bdi></dd></div>)}
          <div><dt>{copy.statementDiff}</dt><dd><bdi>{signedNet === null ? "—" : money(BigInt(signedNet) - expected)}</bdi></dd></div>
        </dl><p className="settlement-help">{copy.formula}</p>
      </section>
      {error && <p className="settlement-error" role="alert">{error}</p>}
      <button className="primary-button" type="submit" disabled={!selection.length || signedNet === null || !reference.trim() || !date}>{busy ? t("common.saving") : copy.save}</button>
    </fieldset>
  </form>;
}

function Candidates({ date, selection, toggle, revoked }: {
  date: string; selection: SettlementLine[]; toggle: (row: SettlementLine) => void; revoked: () => void;
}) {
  const { copy, t } = useSettlementLabels();
  const [kind, setKind] = useState<SettlementKind>("collection");
  const [page, setPage] = useState(1);
  const load = useCallback((signal: AbortSignal) => settlementApi.candidates(kind, date, page, candidatePageSize, signal), [kind, date, page]);
  const { data, failed, retry } = useSettlementQuery(load, revoked);
  return <>
    <div className="settlement-tabs" role="group" aria-label={copy.kind}>
      {(["collection", "refund"] as const).map(k => <button type="button" key={k} aria-pressed={k === kind}
        onClick={() => { setKind(k); setPage(1); }}>{k === "collection" ? copy.collections : copy.refundLines}</button>)}
    </div>
    {!data ? <SettlementPending failed={failed} retry={retry} /> : <>
      {data.items.length ? <LineTable lines={data.items} choose={{ selected: line => selection.some(s => lineKey(s) === lineKey(line)),
        toggle, full: selection.length >= selectionLimit }} /> : <div className="settlement-empty"><p>{copy.noSources}</p>
        {kind === "collection" && <p>{copy.noCollections} <Link href="/account/admin/finance">{t("finance.title")}</Link></p>}</div>}
      <SettlementPager page={page} pageSize={candidatePageSize} total={data.totalCount} change={setPage} label={copy.sourceLines} />
    </>}
  </>;
}
