import type { Metadata } from "next";
import { AdminEmailConfirmation } from "./confirmation";

export const metadata: Metadata = {
  title: "Confirm your administrator email | Taslim.ai",
  robots: { index: false, follow: false },
  referrer: "no-referrer",
};

export const dynamic = "force-dynamic";

export default function AdminEmailConfirmationPage() {
  return <AdminEmailConfirmation />;
}
