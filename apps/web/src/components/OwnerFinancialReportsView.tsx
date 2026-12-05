"use client";

import { ownerFinancialReportsApi, type ProfitAndLossReport } from "@/lib/ownerFinancialReportsApi";
import { useLocale } from "./LocaleProvider";
import { ownerFinancialReportsCopy } from "./ownerFinancialReportsCopy";
import { ErpReportLink, OwnerProfitAndLossResult } from "./OwnerProfitAndLossResult";
import { OwnerReportWorkspace } from "./OwnerReportWorkspace";

function validProfitAndLoss(report: ProfitAndLossReport) {
  return !report.hasActivity || ![report.incomeUsd, report.expenseUsd, report.netProfitUsd].includes(null);
}

export function OwnerFinancialReportsView() {
  const { languagePackId } = useLocale();
  return <OwnerReportWorkspace copy={ownerFinancialReportsCopy(languagePackId)} load={ownerFinancialReportsApi.profitAndLoss}
    valid={validProfitAndLoss} Result={OwnerProfitAndLossResult} ErpLink={ErpReportLink} />;
}
