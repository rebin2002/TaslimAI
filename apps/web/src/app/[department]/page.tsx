import { notFound } from "next/navigation";
import { departments } from "@/lib/data";
import { ProtectedPage } from "@/components/ProtectedPage";
import { requireAuthenticatedPage } from "@/lib/serverAuth";
import { PlaceholderPage } from "@/app/placeholder-page";

const protectedDepartmentRoots = new Set(["personal", "business", "marketing", "education"]);

export default async function DepartmentPlaceholderPage({ params }: { params: Promise<{ department: string }> }) {
  const { department } = await params;
  const entry = departments.find((item) => item.id === department);
  if (!entry) notFound();

  const page = <PlaceholderPage nameKey={entry.titleKey} />;
  if (!protectedDepartmentRoots.has(department)) return page;

  await requireAuthenticatedPage(`/${department}`);
  return <ProtectedPage>{page}</ProtectedPage>;
}
