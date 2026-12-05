"use client";

import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";
import { settlementApi, settlementInput, type SettlementDetail } from "@/lib/waylSettlementApi";
import { LineTable, SettlementPending, SettlementStatusLabel, useSettlementLabels, useSettlementMutation, useSettlementQuery } from "./WaylSettlementParts";

type InspectorProps = { id: string; initial?: SettlementDetail; canEdit: boolean; close: () => void; revoked: () => void };

export function WaylSettlementInspector({ id, initial, canEdit, close, revoked }: InspectorProps) {
  const { copy } = useSettlementLabels();
  const [latest, setLatest] = useState<SettlementDetail | null>(initial ?? null);
  const load = useCallback((signal: AbortSignal) =>
    latest ? Promise.resolve(latest) : settlementApi.detail(id, signal), [id, latest]);
  const { data, failed, retry } = useSettlementQuery(load, revoked);
  if (!data) return <section className="ui-panel finance-panel settlement-panel"><SettlementPending failed={failed} retry={retry} />
    <button type="button" onClick={close} className="text-button">{copy.close}</button></section>;
  return <Record key={data.batch.revision} detail={data} close={close} revoked={revoked} canEdit={canEdit} updated={setLatest} />;
}

function Record({ detail, canEdit, close, revoked, updated }: {
  detail: SettlementDetail; canEdit: boolean; close: () => void; revoked: () => void; updated: (detail: SettlementDetail) => void;
}) {
  const { copy, day, money, timestamp, t } = useSettlementLabels();
  const { batch, lines } = detail;
  const [action, setAction] = useState<"bank" | "void" | null>(null);
  const { busy, error, run, setError } = useSettlementMutation(revoked);
  const title = useRef<HTMLHeadingElement>(null);
  useEffect(() => { title.current?.focus(); }, []);
  const canBank = canEdit && batch.status !== "void" && batch.bankNetIqd === null;

  function changeAction(next: typeof action) { setError(""); setAction(next); }
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const values = new FormData(event.currentTarget);
    const field = (key: string) => String(values.get(key) ?? "").trim();
    if (action === "bank" && canBank) {
      const net = settlementInput(field("bankNetIqd"));
      if (net === null || !field("bankReference") || !field("bankDate")) { setError(copy.invalid); return; }
      await run(async () => updated(await settlementApi.bank(batch.id, { revision: batch.revision, bankReference: field("bankReference"),
        bankDate: field("bankDate"), bankNetIqd: net })));
    } else if (action === "void" && canEdit && batch.status !== "void") {
      if (!field("reason") || !field("evidenceReference")) { setError(copy.invalid); return; }
      await run(async () => updated(await settlementApi.void(batch.id, { revision: batch.revision, reason: field("reason"),
        evidenceReference: field("evidenceReference") })));
    }
  }

  return <section className="ui-panel finance-panel settlement-panel" aria-labelledby="settlement-detail-title">
    <div className="settlement-heading"><div><h2 id="settlement-detail-title" tabIndex={-1} ref={title}><bdi>{batch.statementReference}</bdi></h2>
      <p><time dateTime={batch.payoutDate}>{day(batch.payoutDate)}</time> · <SettlementStatusLabel status={batch.status} /></p></div>
      <button className="secondary-button" type="button" disabled={busy} onClick={close}>{copy.close}</button>
    </div>
    <section className="settlement-block" aria-labelledby="settlement-comparison"><h3 id="settlement-comparison">{copy.comparison}</h3>
      <p>{copy.formula} {copy.beforeBank}</p>
      <dl className="settlement-facts">{([
        [copy.gross, batch.grossIqd], [copy.fees, batch.feeIqd], [copy.refunds, batch.refundIqd], [copy.expectedNet, batch.expectedNetIqd],
        [copy.statementNet, batch.statementNetIqd], [copy.statementDiff, batch.statementDifferenceIqd], [copy.bankNet, batch.bankNetIqd],
        [copy.bankDiff, batch.bankDifferenceIqd],
      ] as const).map(([label, value]) => <div key={label}><dt>{label}</dt><dd><bdi>{value === null ? "—" : money(value)}</bdi></dd></div>)}</dl>
    </section>
    <section className="settlement-block" aria-labelledby="settlement-source-detail"><h3 id="settlement-source-detail">{copy.sourceLines} <span className="settlement-count">{lines.length}</span></h3>
      <LineTable lines={lines} />
    </section>
    <section className="settlement-block" aria-labelledby="settlement-bank-entry"><h3 id="settlement-bank-entry">{copy.bank}</h3>
      {batch.bankNetIqd === null ? <p>{copy.noBank}</p> : <dl className="settlement-facts">
        <div><dt>{copy.bankRef}</dt><dd><bdi>{batch.bankReference}</bdi></dd></div>
        <div><dt>{copy.bankDate}</dt><dd>{batch.bankDate && <time dateTime={batch.bankDate}>{day(batch.bankDate)}</time>}</dd></div>
        <div><dt>{copy.bankNet}</dt><dd><bdi>{money(batch.bankNetIqd)}</bdi></dd></div>
      </dl>}
    </section>
    <dl className="settlement-trail">
      <div><dt>{copy.created}</dt><dd><bdi>{batch.createdBy}</bdi> · <time dateTime={batch.createdAt}>{timestamp(batch.createdAt)}</time></dd></div>
      {batch.bankMatchedAt && <div><dt>{copy.bankActor}</dt><dd><bdi>{batch.bankMatchedBy}</bdi> · <time dateTime={batch.bankMatchedAt}>{timestamp(batch.bankMatchedAt)}</time></dd></div>}
      {batch.voidedAt && <>
        <div><dt>{copy.voidActor}</dt><dd><bdi>{batch.voidedBy}</bdi> · <time dateTime={batch.voidedAt}>{timestamp(batch.voidedAt)}</time></dd></div>
        <div><dt>{copy.reason}</dt><dd><bdi>{batch.voidReason}</bdi></dd></div>
        <div><dt>{copy.evidence}</dt><dd><bdi>{batch.voidEvidence}</bdi></dd></div>
      </>}
    </dl>
    {canEdit && batch.status !== "void" && (action === null ? <div className="settlement-actions">
      {canBank && <button type="button" className="primary-button" onClick={() => changeAction("bank")}>{copy.match}</button>}
      <button type="button" className="secondary-button settlement-void" onClick={() => changeAction("void")}>{copy.void}</button>
    </div> : <form className="settlement-block" onSubmit={submit} aria-busy={busy}><fieldset disabled={busy}>
      <legend>{action === "bank" ? copy.match : copy.void}</legend>
      <p>{action === "bank" ? copy.bankHelp : copy.voidHelp}</p>
      <div className="settlement-form-grid">{action === "bank" ? <>
        <label>{copy.bankRef}<input name="bankReference" maxLength={160} required /></label>
        <label>{copy.bankDate}<input name="bankDate" type="date" min={batch.payoutDate} max={new Date().toISOString().slice(0, 10)} required /></label>
        <label>{copy.bankNet}<input dir="ltr" name="bankNetIqd" maxLength={19} required /></label>
      </> : <>
        <label>{copy.reason}<input name="reason" maxLength={500} required /></label>
        <label>{copy.evidence}<input name="evidenceReference" maxLength={240} required /></label>
      </>}</div>
      {error && <p role="alert" className="settlement-error">{error}</p>}
      <div className="settlement-actions"><button type="submit" className="primary-button">{busy ? t("common.saving") : action === "bank" ? copy.match : copy.void}</button>
        <button type="button" className="secondary-button" onClick={() => changeAction(null)}>{copy.cancel}</button></div>
    </fieldset></form>)}
  </section>;
}
