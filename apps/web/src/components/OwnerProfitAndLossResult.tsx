"use client";

import { ArrowDownLeft, ArrowUpRight, ExternalLink, Minus, TrendingDown, TrendingUp } from "lucide-react";
import { languagePackTag } from "@/lib/languagePackRegistry";
import type { ProfitAndLossReport, ReportPeriod } from "@/lib/ownerFinancialReportsApi";
import { useLocale } from "./LocaleProvider";
import { ownerFinancialReportsCopy } from "./ownerFinancialReportsCopy";

const nativeReport = "https://taslimai.frappe.cloud/desk/query-report/Profit%20and%20Loss%20Statement";

export function ErpReportLink({ url, label, period }: { url?: string | null; label: string; period: ReportPeriod }) {
  const filters = new URLSearchParams({ filter_based_on: "Date Range", periodicity: "Monthly",
    period_start_date: period.from, period_end_date: period.to, presentation_currency: "USD",
    selected_view: "Report", accumulated_values: "0", include_default_book_entries: "1", show_zero_values: "0" });
  // Only TaslimAI’s statement may receive the verified company filter returned by the API.
  const href = url?.startsWith(nativeReport + "?") ? url : nativeReport + "?" + filters.toString().replaceAll("+", "%20");
  return <a className="owner-erp-link" href={href} referrerPolicy="no-referrer">
    {label}<ExternalLink aria-hidden="true" size={14}/>
  </a>;
}

export function OwnerProfitAndLossResult({ report }: { report: ProfitAndLossReport }) {
  const { languagePackId } = useLocale();
  const copy = ownerFinancialReportsCopy(languagePackId);
  const tag = languagePackTag(languagePackId);
  const day = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeZone: "UTC" });
  const checked = new Intl.DateTimeFormat(tag, { dateStyle: "medium", timeStyle: "short", timeZone: "UTC" });
  const month = new Intl.DateTimeFormat(tag, { month: "long", year: "numeric", timeZone: "UTC" });
  const number = new Intl.NumberFormat(tag, { style: "currency", currency: "USD", currencyDisplay: "code",
    minimumFractionDigits: 2, maximumFractionDigits: 20 });
  // Intl.NumberFormat accepts an exact decimal string without rounding through a JavaScript Number.
  const money = (value: string | null) => value === null ? "—" : number.format(value as `${number}`);
  const net = report.netProfitUsd ?? "0";
  const netTone = !/[1-9]/.test(net) ? "flat" : net.startsWith("-") ? "loss" : "profit";
  const metrics = [
    { label: copy.income, value: report.incomeUsd, Icon: ArrowDownLeft },
    { label: copy.expenses, value: report.expenseUsd, Icon: ArrowUpRight },
    { label: copy.net, value: report.netProfitUsd, Icon: { loss: TrendingDown, flat: Minus, profit: TrendingUp }[netTone], tone: netTone },
  ];
  return <>
    <section className="ui-panel finance-panel owner-reports-panel owner-report-result" aria-label={copy.reportPeriod}>
      <div className="owner-report-result-heading">
        <div><p>{copy.reportPeriod}</p><h2>{day.formatRange(new Date(report.from), new Date(report.to))}</h2></div>
        <ErpReportLink label={copy.openErp} url={report.reportUrl} period={report}/>
      </div>
      <dl className="owner-report-source">
        <div><dt>{copy.source}</dt><dd><bdi>ERPNext · {report.company}</bdi></dd></div>
        {report.snapshotAt && <div><dt>{copy.snapshotAt}</dt><dd><bdi>{report.snapshotAt}</bdi></dd></div>}
        <div><dt>{copy.checkedAt}</dt><dd><time dateTime={report.checkedAt}>{checked.format(new Date(report.checkedAt))} UTC</time></dd></div>
      </dl>
      {report.hasActivity ? <dl className="owner-report-metrics">
        {metrics.map(({ label, value, Icon, tone }) => <div key={label} className={tone && `owner-report-net-${tone}`}><dt><Icon aria-hidden="true" size={18}/>{label}</dt>
          <dd><bdi>{money(value)}</bdi></dd></div>)}
      </dl> : <div className="owner-report-empty" role="status">
        <h3>{copy.emptyTitle}</h3><p>{copy.emptyBody}</p>
      </div>}
    </section>
    {report.hasActivity && <section className="ui-panel finance-panel owner-reports-panel" aria-labelledby="owner-monthly-title">
      <h2 id="owner-monthly-title">{copy.monthlyBreakdown}</h2>
      <div className="owner-report-table" role="region" tabIndex={0} aria-labelledby="owner-monthly-title">
        <table><thead><tr>{[copy.month, copy.income, copy.expenses, copy.net].map(label => <th key={label} scope="col">{label}</th>)}</tr></thead>
          <tbody>{report.months.map(row => <tr key={row.month}>
            <th scope="row"><time dateTime={row.month}>{month.format(new Date(row.month + "-01"))}</time></th>
            <td><bdi>{money(row.incomeUsd)}</bdi></td><td><bdi>{money(row.expenseUsd)}</bdi></td>
            <td><bdi>{money(row.netProfitUsd)}</bdi></td>
          </tr>)}</tbody></table>
      </div>
    </section>}
  </>;
}
