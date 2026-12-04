import { request, ApiError } from "./api";
import type { FinanceCapabilities } from "./adminFinanceApi";

export type BillScope = { provider: string; accountKey: string };
export type BillInput = BillScope & {
  invoiceReference: string; invoiceDate: string; periodStart: string; periodEnd: string;
  evidenceReference: string; billedUsageUsd: string; creditUsd: string; taxUsd?: string; otherChargesUsd?: string;
  invoiceLines?: { day: string; model: string; amountUsd: string }[];
};
export type Bill = Omit<BillInput, "billedUsageUsd" | "creditUsd" | "taxUsd" | "otherChargesUsd"> & {
  id: string; revision: string; billedUsageUsd: number; creditUsd: number; taxUsd: number; otherChargesUsd: number; invoiceTotalUsd: number;
  confirmedUsd: number; varianceUsd: number | null; reviewStatus: "open" | "matchedReceipts" | "exceptionReviewed" | "void";
  resolvedAt: string | null; resolvedBy: string | null; resolutionNote: string | null; resolutionEvidence: string | null;
  voidedAt: string | null; voidedBy: string | null; voidNote: string | null; voidEvidence: string | null;
  erpInvoiceName: string | null; erpUrl: string | null; erpCheckedAt: string | null;
  erpPaymentStatus: string | null; erpOutstandingUsd: number | null;
};
export type UsageComparison = {
  confirmedUsd: number; estimatedUsd: number; reportedUsd: number; unallocatedRecordedUsd: number;
  confirmedCount: number; estimatedCount: number; unresolvedCount: number; unscopedAttemptCount: number;
  unscopedLedgerCount: number; evidenceVersion: string;
};
type LineComparison = { day: string; model: string; invoicedUsd: number; confirmedUsd: number | null;
  varianceUsd: number | null; confirmedCount: number; unresolvedCount: number };
export type UsageGroup = { day: string; model: string | null; confirmedUsd: number; confirmedCount: number;
  reportedUsd: number; estimatedUsd: number; unresolvedCount: number };
export type BillDetail = { bill: Bill; usage: UsageComparison; currentUsage?: UsageComparison | null;
  reviewedByDisplayName?: string | null; voidedByDisplayName?: string | null; unitemizedBilledUsd: number; unallocatedVarianceUsd: number | null; reviewedLineComparisons: LineComparison[];
  currentLineComparisons?: LineComparison[] | null };
export type BillList = { capabilities: FinanceCapabilities; bills: Bill[]; totalCount: number };
export type UsageLine = {
  attemptId: string; jobId: string; startedAt: string; feature: string; model: string | null;
  workspaceId: string; workspaceName: string | null; userId: string; userDisplayName: string | null; evidenceKind: string; amountUsd: number | null;
};
type InvoiceMatch = Pick<Bill, "erpInvoiceName" | "erpUrl" | "erpCheckedAt" | "erpPaymentStatus" | "erpOutstandingUsd">;
type Review = { note: string; evidenceReference: string; revision: string };
const base = "/api/admin/finance/provider-bills";
const path = (id: string) => base + "/" + encodeURIComponent(id);
const get = <T>(url: string, signal?: AbortSignal) => request<T>(url, { cache: "no-store", signal });
const post = <T>(url: string, body: object) => request<T>(url, { method: "POST", body: JSON.stringify(body) }, true);
export const billApi = {
  list: (page: number, size: number, signal: AbortSignal) => get<BillList>(base + "?page=" + page + "&pageSize=" + size, signal),
  scopes: (signal: AbortSignal) => get<BillScope[]>(base + "/scopes", signal),
  get: (id: string, signal?: AbortSignal) => get<BillDetail>(path(id), signal),
  create: (input: BillInput) => post<BillDetail>(base, input),
  refresh: (id: string, revision: string) => post<BillDetail>(path(id) + "/refresh", { revision }),
  resolve: (id: string, review: Review) => post<BillDetail>(path(id) + "/resolve", review),
  void: (id: string, review: Review) => post<BillDetail>(path(id) + "/void", review),
  match: (id: string, documentName: string) => post<InvoiceMatch>(path(id) + "/erpnext", { documentName }),
  breakdown: (id: string, page: number, size: number, signal: AbortSignal) =>
    get<{ items: UsageGroup[]; totalCount: number }>(path(id) + "/breakdown?page=" + page + "&pageSize=" + size, signal),
  evidence: (id: string, page: number, size: number, signal: AbortSignal) =>
    get<{ items: UsageLine[]; totalCount: number }>(path(id) + "/evidence?page=" + page + "&pageSize=" + size, signal),
};
export function billError(error: unknown): string {
  if (!(error instanceof ApiError)) return "finance.saveError";
  if (error.status === 401 || error.status === 403) return "finance.restricted";
  switch (error.code) {
    case "bill_reference_conflict": return "bill.duplicate";
    case "bill_period_overlap": return "bill.overlap";
    case "ERP_INVOICE_NAME_INVALID": case "ERP_INVOICE_NOT_FOUND": return "bill.erpNotFound";
    case "ERP_INVOICE_MISMATCH": case "ERP_INVOICE_NOT_SUBMITTED": return "bill.erpMismatch";
    case "ERP_INVOICE_DISABLED": return "finance.disabled";
    case "ERP_INVOICE_UNAVAILABLE": case "ERP_INVOICE_CONFIGURATION": return "bill.erpOffline";
  }
  if (error.status === 409) return "bill.stale";
  if (error.status === 400 || error.status === 422) return "bill.check";
  return "finance.saveError";
}
