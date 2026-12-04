import "./finance.css";
import { ProtectedPage } from "@/components/ProtectedPage";
import { AdminFinanceView } from "@/components/AdminFinanceView";
import { requireAuthenticatedPage } from "@/lib/serverAuth";

export const dynamic = "force-dynamic";

export default async function AdminFinancePage() {
  await requireAuthenticatedPage("/account/admin/finance");
  return <ProtectedPage><AdminFinanceView /></ProtectedPage>;
}
