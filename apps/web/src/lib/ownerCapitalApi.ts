import { request } from "./api";
import type { ReportPeriod } from "./ownerFinancialReportsApi";

export type CapitalBalances = {
  hasEntries: boolean;
  openingUsd: string;
  creditsUsd: string;
  debitsUsd: string;
  adjustmentsUsd: string;
  netMovementUsd: string;
  closingUsd: string;
};
export type OwnerCapitalReport = ReportPeriod & CapitalBalances & {
  company: string;
  excludedFutureOpeningEntries: number;
  currency: "USD";
  checkedAt: string;
  snapshotAt: string | null;
  reportUrl: string | null;
  accounts: (CapitalBalances & { account: string })[];
};

export const ownerCapitalApi = {
  read: ({ from, to }: ReportPeriod, signal: AbortSignal) => request<OwnerCapitalReport>(
    `/api/admin/finance/reports/owner-capital?${new URLSearchParams({ from, to })}`, { cache: "no-store", signal }),
};
