import "../finance.css";
import "./reports.css";
import { ProtectedPage } from "@/components/ProtectedPage";
import { OwnerFinancialReportsView } from "@/components/OwnerFinancialReportsView";
import { requireAuthenticatedPage } from "@/lib/serverAuth";

export const dynamic = "force-dynamic";

export default async function FinancialReportsPage() {
  await requireAuthenticatedPage("/account/admin/finance/reports");
  return <ProtectedPage><OwnerFinancialReportsView /></ProtectedPage>;
}
