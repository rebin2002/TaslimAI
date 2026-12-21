"use client";

import { AdminPage } from "@/components/AdminPage";
import { useAuth } from "@/components/AuthProvider";
import { ModelTestingCenter } from "@/components/ModelTestingCenter";

export default function ModelTestsPage() {
  const { user } = useAuth();
  return <AdminPage>{user?.isAdmin && <ModelTestingCenter key={user.id} />}</AdminPage>;
}
