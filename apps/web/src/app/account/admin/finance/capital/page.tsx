import "../finance.css";
import "../reports/reports.css";
import "./capital.css";
import { ProtectedPage } from "@/components/ProtectedPage";
import { OwnerCapitalView } from "@/components/OwnerCapitalView";
import { requireAuthenticatedPage } from "@/lib/serverAuth";

export const dynamic = "force-dynamic";

export default async function OwnerCapitalPage() {
  await requireAuthenticatedPage("/account/admin/finance/capital");
  return <ProtectedPage><OwnerCapitalView /></ProtectedPage>;
}
