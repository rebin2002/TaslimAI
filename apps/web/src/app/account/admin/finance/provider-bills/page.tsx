import "../finance.css";
import "./provider-bills.css";
import { ProtectedPage } from "@/components/ProtectedPage";
import { ProviderBillsView } from "@/components/ProviderBillsView";
import { requireAuthenticatedPage } from "@/lib/serverAuth";

export const dynamic = "force-dynamic";

export default async function ProviderBillsPage() {
  await requireAuthenticatedPage("/account/admin/finance/provider-bills");
  return <ProtectedPage><ProviderBillsView /></ProtectedPage>;
}
