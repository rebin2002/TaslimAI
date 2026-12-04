import "../finance.css";
import "./settlements.css";
import { ProtectedPage } from "@/components/ProtectedPage";
import { WaylSettlementsView } from "@/components/WaylSettlementsView";
import { requireAuthenticatedPage } from "@/lib/serverAuth";

export const dynamic = "force-dynamic";

export default async function SettlementsPage() {
  await requireAuthenticatedPage("/account/admin/finance/settlements");
  return <ProtectedPage><WaylSettlementsView /></ProtectedPage>;
}
