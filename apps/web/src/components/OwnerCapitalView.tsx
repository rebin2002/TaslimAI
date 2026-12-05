"use client";

import { ExternalLink } from "lucide-react";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { ownerCapitalApi, type CapitalBalances, type OwnerCapitalReport } from "@/lib/ownerCapitalApi";
import type { ReportPeriod } from "@/lib/ownerFinancialReportsApi";
import { useLocale } from "./LocaleProvider";
import { ownerCapitalCopy } from "./ownerCapitalCopy";
import { ownerFinancialReportsCopy } from "./ownerFinancialReportsCopy";
import { OwnerReportWorkspace } from "./OwnerReportWorkspace";

const nativeLedger = "https://taslimai.frappe.cloud/desk/query-report/General%20Ledger";
const columns = [
  ["openingUsd", "opening"], ["creditsUsd", "credits"], ["debitsUsd", "debits"],
  ["adjustmentsUsd", "adjustments"], ["netMovementUsd", "change"], ["closingUsd", "closing"],
] as const;

function validBalances(row: CapitalBalances) {
  return typeof row?.hasEntries === "boolean" && columns.every(([field]) =>
    typeof row[field] === "string" && /^-?\d+(?:\.\d+)?$/.test(row[field]));
}

function validCapital(report: OwnerCapitalReport) {
  return validBalances(report) && Number.isInteger(report.excludedFutureOpeningEntries) && report.excludedFutureOpeningEntries >= 0 &&
    Array.isArray(report.accounts) && report.accounts.length > 0 &&
    report.accounts.every(row => row?.account && validBalances(row));
}

function LedgerLink({ label, period, report }: { label: string; period: ReportPeriod; report?: OwnerCapitalReport }) {
  const filters = new URLSearchParams({ from_date: period.from, to_date: period.to, presentation_currency: "USD",
    categorize_by: "", include_default_book_entries: "1", show_opening_entries: "1",
    show_cancelled_entries: "0", show_amount_in_company_currency: "1" });
  if (report) {
    filters.set("company", report.company);
    filters.set("account", JSON.stringify(report.accounts.map(row => row.account)));
  }
  const href = report?.reportUrl?.startsWith(nativeLedger + "?") ? report.reportUrl : nativeLedger + "?" + filters;
  return <a href={href} referrerPolicy="no-referrer" className="owner-erp-link">{label}<ExternalLink aria-hidden="true" size={14}/></a>;
}

export function OwnerCapitalView() {
  const { languagePackId } = useLocale();
  const copy = ownerCapitalCopy(languagePackId);
  return <OwnerReportWorkspace copy={{ ...ownerFinancialReportsCopy(languagePackId), ...copy }} load={ownerCapitalApi.read}
    valid={validCapital} Result={CapitalResult} ErpLink={LedgerLink} fallbackHint={copy.ledgerHint}
    extraErrors={{
      erpnext_capital_accounts: { title: copy.mappingTitle, body: copy.mappingBody },
      erpnext_capital_history_limit: { title: copy.historyLimitTitle, body: copy.historyLimitBody },
    }} />;
}

function CapitalResult({ report }: { report: OwnerCapitalReport }) {
  const { languagePackId } = useLocale();
  const copy = ownerCapitalCopy(languagePackId);
  const common = ownerFinancialReportsCopy(languagePackId);
  const tag = languagePackTag(languagePackId);
  const day = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeZone: "UTC" });
  const checked = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeStyle: "short", timeZone: "UTC" });
  const usd = new Intl.NumberFormat(tag, { style: "currency", currency: "USD", currencyDisplay: "code",
    minimumFractionDigits: 2, maximumFractionDigits: 20 });
  const format = (amount: string) => usd.format(amount as `${number}`);
  const negative = report.closingUsd.startsWith("-") && /[1-9]/.test(report.closingUsd);
  return <>
    <section className="ui-panel finance-panel owner-reports-panel owner-report-result" aria-label={common.reportPeriod}>
      <div className="owner-report-result-heading">
        <div><p>{common.reportPeriod}</p><h2>{day.formatRange(new Date(report.from), new Date(report.to))}</h2></div>
        <LedgerLink label={copy.openErp} period={report} report={report}/>
      </div>
      <dl className="owner-report-source">
        <div><dt>{common.source}</dt><dd><bdi>ERPNext · {report.company}</bdi></dd></div>
        {report.snapshotAt && <div><dt>{common.snapshotAt}</dt><dd><bdi>{report.snapshotAt}</bdi></dd></div>}
        <div><dt>{common.checkedAt}</dt><dd><time dateTime={report.checkedAt}>{checked.format(new Date(report.checkedAt))} UTC</time></dd></div>
      </dl>
      <dl className="owner-report-metrics owner-capital-totals">
        {columns.map(([field, label]) => <div key={field}
          className={field === "closingUsd" ? (negative ? "owner-report-net-loss" : "owner-capital-closing") : undefined}>
          <dt>{copy[label]}</dt><dd><bdi>{format(report[field])}</bdi></dd>
        </div>)}
      </dl>
      {report.excludedFutureOpeningEntries > 0 && <dl className="owner-report-source">
        <div><dt>{copy.futureOpeningExcluded}</dt><dd>{new Intl.NumberFormat(tag).format(report.excludedFutureOpeningEntries)}</dd></div>
      </dl>}
      {!report.hasEntries && <p className="owner-capital-empty" role="status">{copy.noEntries}</p>}
      <p className="owner-capital-note">{copy.movementNote}</p>
    </section>
    <section className="ui-panel finance-panel owner-reports-panel" aria-labelledby="owner-capital-accounts">
      <h2 id="owner-capital-accounts">{copy.mappedAccounts}</h2>
      <div className="owner-report-table owner-capital-table" role="region" tabIndex={0} aria-labelledby="owner-capital-accounts">
        <table><thead><tr><th scope="col">{copy.account}</th>
          {columns.map(([field, label]) => <th key={field} scope="col">{copy[label]}</th>)}</tr></thead>
          <tbody>{report.accounts.map(row => <tr key={row.account}>
            <th scope="row"><bdi>{row.account}</bdi></th>
            {columns.map(([field]) => <td key={field}><bdi>{format(row[field])}</bdi></td>)}
          </tr>)}</tbody>
        </table>
      </div>
    </section>
  </>;
}
