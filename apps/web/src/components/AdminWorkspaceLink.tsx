import Link from "next/link";
import type { LucideIcon } from "lucide-react";

type WorkspaceLinkProps = {
  href: string;
  title: string;
  description: string;
  icon: LucideIcon;
  tone: "usage" | "operations" | "finance" | "testing";
};

export function AdminWorkspaceLink({ href, title, description, icon: Icon, tone }: WorkspaceLinkProps) {
  return (
    <Link className={`admin-workspace-link admin-workspace-link--${tone}`} href={href}
      aria-labelledby={`admin-workspace-${tone}`}>
      <span className="admin-workspace-icon" aria-hidden="true"><Icon size={22} strokeWidth={1.75} /></span>
      <div className="admin-workspace-copy">
        <h3 id={`admin-workspace-${tone}`}>{title}</h3>
        <p>{description}</p>
      </div>
    </Link>
  );
}
