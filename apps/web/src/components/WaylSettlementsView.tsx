"use client";

import { useCallback, useState } from "react";
import Link from "next/link";
import { Landmark, Plus, RefreshCw } from "lucide-react";
import { financeApi } from "@/lib/adminFinanceApi";
import { settlementApi, type SettlementDetail } from "@/lib/waylSettlementApi";
import { useAuth } from "./AuthProvider";
import { SettlementPending, SettlementPager, SettlementStatusLabel, useSettlementLabels, useSettlementQuery } from "./WaylSettlementParts";
import { WaylSettlementNew } from "./WaylSettlementNew";
import { WaylSettlementInspector } from "./WaylSettlementInspector";

type View = { kind: "list" } | { kind: "new" } | { kind: "detail"; id: string; initial?: SettlementDetail };
const listSize = 25;

export function WaylSettlementsView() {
  const { user } = useAuth();
  return user ? <Workspace key={user.id} /> : null;
}

function Workspace() {
  const { copy, t } = useSettlementLabels();
  const [restricted, setRestricted] = useState(false);
  const revoke = useCallback(() => { setRestricted(true); }, []);
  const { data: capabilities, failed, retry } = useSettlementQuery(financeApi.capabilities, revoke);
  const [view, setView] = useState<View>({ kind: "list" });
  const [page, setPage] = useState(1);
  function close() { setView({ kind: "list" }); }
  function created(detail: SettlementDetail) {
    setPage(1); setView({ kind: "detail", id: detail.batch.id, initial: detail });
  }
  return <section className="account-page finance-page settlement-page" aria-labelledby="settlement-title">
    <header className="settlement-header">
      <Link href="/account/admin/finance" className="back-link">{t("finance.title")}</Link>
      <div><Landmark aria-hidden="true" size={26} /><h1 id="settlement-title">{copy.title}</h1></div>
      <p>{copy.intro}</p>
    </header>
    {restricted || capabilities?.canView === false ? <section className="settlement-panel">
      <p role="alert">{t("finance.restricted")}</p></section> : !capabilities ? <section className="settlement-panel">
      <SettlementPending failed={failed} retry={retry} /></section>
      : view.kind === "detail" ? <WaylSettlementInspector key={view.id} id={view.id} initial={view.initial}
        canEdit={capabilities.canReconcile} revoked={revoke} close={close} />
      : view.kind === "new" && capabilities.canReconcile ? <WaylSettlementNew revoked={revoke} close={close} created={created} />
      : <Register canEdit={capabilities.canReconcile} page={page} setPage={setPage} revoked={revoke}
        open={id => setView({ kind: "detail", id })} create={() => setView({ kind: "new" })} />}
  </section>;
}

function Register({ canEdit, page, setPage, open, create, revoked }: {
  canEdit: boolean; page: number; setPage: (page: number) => void; open: (id: string) => void; create: () => void; revoked: () => void;
}) {
  const { copy, day, money } = useSettlementLabels();
  const load = useCallback((signal: AbortSignal) => settlementApi.list(page, listSize, signal), [page]);
  const { data, failed, retry } = useSettlementQuery(load, revoked);
  return <section className="settlement-panel" aria-labelledby="settlement-register">
    <div className="settlement-heading"><h2 id="settlement-register">{copy.register}</h2>
      <div className="settlement-actions"><button type="button" className="secondary-button" onClick={retry}><RefreshCw size={15} aria-hidden="true" />{copy.refresh}</button>
        {canEdit && <button type="button" className="primary-button" onClick={create}><Plus size={16} aria-hidden="true" />{copy.newStatement}</button>}</div>
    </div>
    {!data ? <SettlementPending failed={failed} retry={retry} /> : <>
      {data.items.length ? <div className="settlement-scroll" role="region" aria-label={copy.register} tabIndex={0}>
        <table><thead><tr><th scope="col">{copy.statementRef}</th><th scope="col">{copy.payoutDate}</th>
          <th scope="col">{copy.statementNet}</th><th scope="col">{copy.statementDiff}</th><th scope="col">{copy.bankDiff}</th><th scope="col">{copy.status}</th>
        </tr></thead><tbody>{data.items.map(row => <tr key={row.id}>
          <th scope="row"><button type="button" className="text-button" onClick={() => open(row.id)}><bdi>{row.statementReference}</bdi></button></th>
          <td><time dateTime={row.payoutDate}>{day(row.payoutDate)}</time></td><td><bdi>{money(row.statementNetIqd)}</bdi></td>
          <td><bdi>{money(row.statementDifferenceIqd)}</bdi></td>
          <td>{row.bankDifferenceIqd === null ? "—" : <bdi>{money(row.bankDifferenceIqd)}</bdi>}</td>
          <td><SettlementStatusLabel status={row.status} /></td>
        </tr>)}</tbody></table></div> : <p className="settlement-empty">{copy.empty}</p>}
      <SettlementPager page={page} pageSize={listSize} total={data.totalCount} change={setPage} label={copy.register} />
    </>}
  </section>;
}
