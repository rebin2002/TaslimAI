"use client";
import { useAuth } from "@/components/AuthProvider";

export default function MemorySessionBoundary({ children }: Readonly<{ children: React.ReactNode }>) {
  // AuthProvider handles foreground checks. Only a new owner or workspace
  // should discard an open memory editor and its unsaved changes.
  const { user, workspace } = useAuth();
  const sessionKey = `${user?.id ?? "signed-out"}:${workspace?.id ?? "no-workspace"}`;
  return <div key={sessionKey}>{children}</div>;
}
