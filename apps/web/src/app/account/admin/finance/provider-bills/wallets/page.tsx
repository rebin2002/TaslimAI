import "../../finance.css";
import "../provider-bills.css";
import { ProtectedPage } from "@/components/ProtectedPage";
import { ProviderBillsView } from "@/components/ProviderBillsView";
import { requireAuthenticatedPage } from "@/lib/serverAuth";

export const dynamic = "force-dynamic";

export default async function WalletStatementsPage() {
  await requireAuthenticatedPage("/account/admin/finance/provider-bills/wallets");
  return <ProtectedPage><ProviderBillsView wallets /></ProtectedPage>;
}
