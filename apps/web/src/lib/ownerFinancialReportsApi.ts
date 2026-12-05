import { request } from "./api";

export type ReportPeriod = { from: string; to: string };
export type ProfitAndLossMonth = {
  month: string;
  incomeUsd: string;
  expenseUsd: string;
  netProfitUsd: string;
};
export type ProfitAndLossReport = ReportPeriod & {
  company: string;
  currency: "USD";
  checkedAt: string;
  snapshotAt: string | null;
  reportUrl: string | null;
  hasActivity: boolean;
  incomeUsd: string | null;
  expenseUsd: string | null;
  netProfitUsd: string | null;
  months: ProfitAndLossMonth[];
};

export const ownerFinancialReportsApi = {
  profitAndLoss: ({ from, to }: ReportPeriod, signal: AbortSignal) => request<ProfitAndLossReport>(
    `/api/admin/finance/reports/profit-and-loss?${new URLSearchParams({ from, to })}`, { cache: "no-store", signal }),
};
