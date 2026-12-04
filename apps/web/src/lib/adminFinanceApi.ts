import { request } from "./api";

export type FinancePermissions = {
  canView: boolean;
  canReconcile: boolean;
  canCreateDrafts: boolean;
};

export type FinanceCapabilities = FinancePermissions & { canManageAccess: boolean };
export type FinanceAccess = FinancePermissions & { userId: string; email: string; isOwner: boolean; isEligible: boolean };

export type FinancePayment = {
  paymentId: string;
  paymentReference: string;
  verifiedAt: string;
  grossIqd: number;
  iqdPerUsd: number | null;
  rateSource: string | null;
  grossUsd: number | null;
  draftName: string | null;
  draftUrl: string | null;
  payoutReference: string | null;
  payoutDate: string | null;
  netIqd: number | null;
  feeIqd: number | null;
};

export type FinancePayments = {
  capabilities: FinanceCapabilities;
  payments: { payments: FinancePayment[]; totalCount: number };
};

const base = "/api/admin/finance";

export const financeApi = {
  capabilities: (signal: AbortSignal) =>
    request<FinanceCapabilities>(`${base}/capabilities`, { cache: "no-store", signal }),
  payments: (page: number, pageSize: number, signal: AbortSignal) =>
    request<FinancePayments>(`${base}/payments?page=${page}&pageSize=${pageSize}`, { cache: "no-store", signal }),
  draft: (id: string, values: { iqdPerUsd: number; rateSource: string }) =>
    request<FinancePayment>(`${base}/payments/${encodeURIComponent(id)}/draft`, { method: "POST", body: JSON.stringify(values) }, true),
  reconcile: (id: string, values: { payoutReference: string; payoutDate: string; netIqd: number; feeIqd: number }) =>
    request<FinancePayment>(`${base}/payments/${encodeURIComponent(id)}/reconcile`, { method: "POST", body: JSON.stringify(values) }, true),
  access: (email: string) =>
    request<FinanceAccess>(`${base}/access?${new URLSearchParams({ email })}`, { cache: "no-store" }),
  saveAccess: (userId: string, permissions: FinancePermissions, expected: FinancePermissions) =>
    request<FinanceAccess>(`${base}/access/${encodeURIComponent(userId)}`, { method: "PUT", body: JSON.stringify({ ...permissions, expected }) }, true),
};
