import { Suspense } from "react";
import { SupportCenter } from "@/components/SupportCenter";
export const metadata = { title: "Help & support | Taslim.ai" };
export default function SupportPage() {
  return <Suspense><SupportCenter /></Suspense>;
}
