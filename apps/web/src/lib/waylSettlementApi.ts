import { ApiError, request } from "./api";

export type SettlementKind = "collection" | "refund";
export type SettlementStatus = "awaitingBank" | "difference" | "reconciled" | "void";
export type SettlementLine = {
  kind: SettlementKind; sourceId: string; paymentId: string; paymentReference: string;
  sourceReference: string; date: string; amountIqd: string; feeIqd: string;
};
export type SettlementBatch = {
  id: string; revision: string; statementReference: string; payoutDate: string; status: SettlementStatus;
  statementNetIqd: string; grossIqd: string; feeIqd: string; refundIqd: string; expectedNetIqd: string; statementDifferenceIqd: string;
  bankReference: string | null; bankDate: string | null; bankNetIqd: string | null; bankDifferenceIqd: string | null;
  createdAt: string; createdBy: string; bankMatchedAt: string | null; bankMatchedBy: string | null;
  voidedAt: string | null; voidedBy: string | null; voidReason: string | null; voidEvidence: string | null;
};
export type SettlementDetail = { batch: SettlementBatch; lines: SettlementLine[] };
export type SettlementPage<T> = { items: T[]; totalCount: number };
export type CreateSettlement = { statementReference: string; payoutDate: string; statementNetIqd: string;
  collectionIds: string[]; refundIds: string[]; requestId: string };

const base = "/api/admin/finance/settlements";
const path = (id: string) => `${base}/${encodeURIComponent(id)}`;
const get = <T>(url: string, signal: AbortSignal) => request<T>(url, { cache: "no-store", signal });
const post = (url: string, body: object) =>
  request<SettlementDetail>(url, { method: "POST", body: JSON.stringify(body) }, true);
export const settlementApi = {
  list: (page: number, pageSize: number, signal: AbortSignal) =>
    get<SettlementPage<SettlementBatch>>(`${base}?page=${page}&pageSize=${pageSize}`, signal),
  detail: (id: string, signal: AbortSignal) => get<SettlementDetail>(path(id), signal),
  candidates: (kind: SettlementKind, payoutDate: string, page: number, pageSize: number, signal: AbortSignal) =>
    get<SettlementPage<SettlementLine>>(`${base}/candidates?${new URLSearchParams({ kind, payoutDate, page: String(page), pageSize: String(pageSize) })}`, signal),
  create: (body: CreateSettlement) => post(base, body),
  bank: (id: string, body: { revision: string; bankReference: string; bankDate: string; bankNetIqd: string }) => post(path(id) + "/bank", body),
  void: (id: string, body: { revision: string; reason: string; evidenceReference: string }) => post(path(id) + "/void", body),
};

export function settlementDenied(error: unknown) {
  return error instanceof ApiError && (error.status === 401 || error.status === 403);
}

export function settlementInput(value: string): string | null {
  const normalized = value.trim().replaceAll("−", "-")
    .replace(/[٠-٩]/g, digit => String(digit.charCodeAt(0) - 0x660))
    .replace(/[۰-۹]/g, digit => String(digit.charCodeAt(0) - 0x6f0));
  return /^-?\d{1,18}$/.test(normalized) ? BigInt(normalized).toString() : null;
}
