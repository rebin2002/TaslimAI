import { useLocale } from "./LocaleProvider";

export function MovieShotDirections({ description }: { description: string }) {
  const { t } = useLocale();
  return <details>
    <summary>{t("movie.shotDescription")}</summary>
    <p dir="auto">{description}</p>
  </details>;
}
