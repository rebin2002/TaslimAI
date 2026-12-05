import Link from "next/link";
import { ArrowLeft } from "lucide-react";

type FinancePageHeaderProps = {
  titleId: string;
  title: string;
  backHref: string;
  backLabel: string;
  intro?: string;
  overview?: boolean;
};

export function FinancePageHeader({ titleId, title, backHref, backLabel, intro, overview }: FinancePageHeaderProps) {
  return <header className={overview ? "ui-hero ui-hero--overview finance-page-header" : "ui-hero finance-page-header"}>
    <Link className="back-link" href={backHref}><ArrowLeft size={16} aria-hidden="true" />{backLabel}</Link>
    <h1 id={titleId}>{title}</h1>
    {intro && <p>{intro}</p>}
  </header>;
}
