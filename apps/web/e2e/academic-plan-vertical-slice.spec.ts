import { execFile } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { mkdir, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { promisify } from "node:util";
import { E2E_API_URL, apiJson, expect, loginInUi, registerInUi, test } from "./fixtures";
import type { Locator, Page } from "@playwright/test";
import type { Manuscript } from "../src/lib/academicManuscriptApi";
import type { AcademicCatalogLookup, AcademicProjectDto, AcademicWritingPreview } from "../src/lib/api";
import type { AcademicReportSummary } from "../src/lib/academicExportApi";

const run = promisify(execFile);
const hosted = process.env.ACADEMY_E2E_HOSTED === "1";
const liveCatalogs = hosted || process.env.ACADEMY_E2E_LIVE_CATALOGS === "1";
const journalTitle = "Access to medicines in the study region";
const bookTitle = "A catalogue guide to pharmaceutical market access";

function normalize(text: string) {
  // PDF line wrapping and discretionary hyphens depend on the chosen design.
  return text.normalize("NFKC").replace(/[\s\u00ad]+/g, "");
}

async function documentText(path: string, format: "docx" | "pdf", firstPage = false) {
  if (format === "pdf") {
    const { stdout } = await run("pdftotext", [...(firstPage ? ["-f", "1", "-l", "1"] : []), "-raw", path, "-"]);
    return stdout.split("\f").map((page, index) => {
      const lines = page.trimEnd().split("\n");
      // A page footer may fall between two lines of the same paragraph.
      if (lines.at(-1)?.trim() === String(index + 1)) lines.pop();
      return lines.join("\n");
    }).join("\n");
  }
  const script = [
    "import sys, zipfile, xml.etree.ElementTree as ET",
    "with zipfile.ZipFile(sys.argv[1]) as archive:",
    "    root = ET.fromstring(archive.read('word/document.xml'))",
    "    w = '{http://schemas.openxmlformats.org/wordprocessingml/2006/main}'",
    "    for paragraph in root.find(w + 'body'):",
    "        if sys.argv[2] == 'first' and any(br.get(w + 'type') == 'page' for br in paragraph.iter(w + 'br')): break",
    "        print(' '.join(node.text or '' for node in paragraph.iter(w + 't')))",
  ].join("\n");
  return (await run("python3", ["-c", script, path, firstPage ? "first" : "all"])).stdout;
}

async function openDisclosure(page: Page, name: string | RegExp) {
  const summary = page.locator("summary").filter({ hasText: name });
  await expect(summary).toBeVisible();
  if (!(await summary.locator("..").evaluate(details => details.hasAttribute("open")))) await summary.click();
}

const step = (page: Page, name: string) =>
  page.getByRole("tablist", { name: "Research workflow" }).getByRole("tab", { name, exact: true });

async function newBrief(page: Page) {
  const form = page.getByLabel("Research deliverable", { exact: true });
  const newProject = page.getByRole("button", { name: "New project", exact: true });
  const switcher = page.locator("summary").filter({ hasText: "Switch project" });
  await expect(form.or(newProject.and(page.locator(":enabled"))).or(switcher).filter({ visible: true }).first()).toBeVisible();
  if (!await form.isVisible() && !await newProject.isVisible()) await openDisclosure(page, "Switch project");
  if (!(await form.isVisible())) await newProject.click();
  await expect(form).toHaveValue("Dissertation");
}

async function loadSavedPlan(page: Page, id: string) {
  // The latest project is restored on entry. Wait until the saved step and its
  // switcher are in place before choosing the project for this test.
  await expect(page.getByRole("region", { name: "Saved academic research", exact: true })
    .getByRole("heading", { level: 3 }).first()).toBeVisible();
  const picker = page.getByRole("combobox", { name: /^Saved plans/i });
  const switcher = page.locator("summary").filter({ hasText: "Switch project" });
  await expect(picker.or(switcher).filter({ visible: true }).first()).toBeVisible();
  if (!(await picker.isVisible())) await openDisclosure(page, "Switch project");
  await picker.selectOption(id);
  await page.getByRole("button", { name: "Load saved plan", exact: true }).click();
}

async function showSavedReport(page: Page) {
  await step(page, "Export").click();
  await openDisclosure(page, /^Saved report/);
  const report = page.getByRole("article").filter({ has: page.getByRole("heading", { name: "Evidence report", exact: true }) });
  for (const summary of await report.locator("details > summary").all()) {
    if (!(await summary.locator("..").evaluate(details => details.hasAttribute("open")))) await summary.click();
  }
}

async function studioScreenshots(page: Page, stage: string, focus?: Locator) {
  const dir = process.env.ACADEMY_E2E_SCREENSHOTS_DIR;
  if (!dir || hosted) return;
  await mkdir(dir, { recursive: true });
  const previous = page.viewportSize();
  for (const [name, width, height] of [["desktop", 1440, 960], ["mobile", 390, 844]] as const) {
    await page.setViewportSize({ width, height });
    if (focus) await focus.evaluate(element => element.scrollIntoView({ behavior: "instant", block: "center" }));
    else await page.evaluate(() => window.scrollTo({ top: 0, behavior: "instant" }));
    await page.screenshot({ path: join(dir, `${stage}-${name}.png`), animations: "disabled" });
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
  }
  if (previous) await page.setViewportSize(previous);
}

if (hosted) test.use({ screenshot: "off", video: "off", trace: "off" });

test.beforeEach(async ({ page, testUser }, testInfo) => {
  test.setTimeout(liveCatalogs ? 300_000 : 150_000);
  if (hosted) {
    if (!process.env.E2E_WEB_URL?.startsWith("https://") || !process.env.E2E_API_URL?.startsWith("https://"))
      throw new Error("Set the HTTPS Web and API URLs for the environment being verified.");
    const email = process.env.ACADEMY_E2E_EMAIL;
    const password = process.env.ACADEMY_E2E_PASSWORD;
    if (!email || !password) throw new Error("Set ACADEMY_E2E_EMAIL and ACADEMY_E2E_PASSWORD for a dedicated acceptance account.");
    await loginInUi(page, { ...testUser, email, password });
  } else {
    if (![E2E_API_URL, testInfo.project.use.baseURL ?? ""].every(url => ["localhost", "127.0.0.1", "[::1]"].includes(new URL(url).hostname)))
      throw new Error("Use hosted acceptance mode for remote environments.");
    await registerInUi(page, testUser);
  }
});

test("signed-in Academy research saves, revises and restores the same report with reviewed citations in Word and PDF", async ({ page }, testInfo) => {
  test.setTimeout(liveCatalogs ? 320_000 : 180_000);
  const auth = await apiJson<{ personalWorkspace: { id: string } }>(page.request, "GET", "/api/auth/me");
  const invalidSearch = await page.request.get(`${E2E_API_URL}/api/workspaces/${auth.personalWorkspace.id}/academic-sources/search`, {
    params: { q: "medicines", pageSize: 26 },
  });
  expect(invalidSearch.status()).toBe(400);
  expect((await invalidSearch.json()).error.fields.pageSize).toBeTruthy();

  // Hosted mode uses a broad, public topic with live catalogs. CI uses a law
  // and policy brief that exercises scope and persisted keywords in more detail.
  const workingTitle = `Medicine availability study ${randomUUID().slice(0, 8)}`;
  const researchQuestion = liveCatalogs ? "What affects access to essential medicines?" :
    "How do pharmaceutical market-access and regulation policies affect medicine availability in the Kurdistan Region of Iraq?";
  const keywords = liveCatalogs ? "essential medicines, availability" :
    "pharmaceutical market access, medicines regulation, Kurdistan Region of Iraq, medicine availability";

  await page.goto("/create/research");
  const academicEntry = page.getByRole("link", { name: /academic research/i });
  await expect(academicEntry).toBeVisible();
  await expect(page.getByLabel("Research question")).toBeVisible();
  await academicEntry.click();

  await expect(page).toHaveURL(/\/create\/research\/academic$/);
  await expect(page.getByRole("heading", { name: "Academic Research Studio" })).toBeVisible();
  await newBrief(page);
  await page.getByLabel("Research deliverable", { exact: true }).selectOption("EvidenceReview");
  await openDisclosure(page, "Study and citation settings");
  await page.getByLabel(/discipline/i).selectOption("law_and_policy");
  await page.getByRole("button", { name: "Use common practice for this discipline" }).click();

  // The plan is constrained to scholarly material; books and journal articles
  // are first-class source types for this synthetic regulation topic.
  await openDisclosure(page, "University requirements");
  await expect(page.getByRole("checkbox", { name: "Book", exact: true })).toBeChecked();
  await expect(page.getByRole("checkbox", { name: /journal article/i })).toBeChecked();

  await page.getByLabel("Working title", { exact: true }).fill(workingTitle);
  await page.getByLabel(/research question/i).fill(researchQuestion);
  await openDisclosure(page, "Scope and search terms");
  if (!liveCatalogs) {
    await page.getByLabel("Geographic scope", { exact: true }).fill("Kurdistan Region of Iraq");
    await page.getByLabel("Population or context", { exact: true }).fill("Pharmaceutical market access, regulation, and medicine availability");
    await page.getByLabel("Time period", { exact: true }).fill("2015–2026");
  }
  await page.getByLabel("Keywords", { exact: true }).fill(keywords);

  const creation = page.waitForResponse(response =>
    response.request().method() === "POST" && /\/workspaces\/[^/]+\/academic-projects$/.test(new URL(response.url()).pathname));
  await page.getByRole("button", { name: "Save and prepare plan", exact: true }).click();
  const projectId: string = (await (await creation).json()).project.projectId;
  expect(projectId).toMatch(/^[\da-f-]{36}$/i);
  await expect(page.getByRole("heading", { name: "Research plan for review", exact: true })).toBeVisible();
  await openDisclosure(page, "Scope, questions and chapter outline");
  const savedPlanArtifact = page.getByRole("heading", { name: "Research plan for review", exact: true }).locator("..");
  await expect(savedPlanArtifact.locator("p").filter({ hasText: researchQuestion })).toContainText(researchQuestion);
  await expect(savedPlanArtifact.locator("p").filter({ hasText: keywords })).toContainText(keywords);
  await openDisclosure(page, "Suggested scholarly search queries");
  await expect(savedPlanArtifact.locator("details[open] li").filter({ hasText: /scholarly records/i }).first()).toBeVisible();
  await expect(page.getByRole("button", { name: "Approve plan and search", exact: true })).toBeVisible();

  // The panel reloads the latest saved workspace project after navigation;
  // assert that the Plan and the entire keyword list came back from persistence.
  await page.reload();
  await expect(page).toHaveURL(/\/create\/research\/academic$/);
  await expect(page.getByRole("heading", { name: "Academic Research Studio" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Research plan for review", exact: true })).toBeVisible();
  await openDisclosure(page, "Scope, questions and chapter outline");
  const reloadedPlanArtifact = page.getByRole("heading", { name: "Research plan for review", exact: true }).locator("..");
  await expect(reloadedPlanArtifact.locator("p").filter({ hasText: keywords })).toContainText(keywords);
  await expect(page.getByRole("button", { name: "Approve plan and search", exact: true })).toBeVisible();

  const approve = (name: string) => page.getByRole("button", { name, exact: true });
  const discoveryResult = page.waitForResponse(response => response.request().method() === "POST"
    && new URL(response.url()).pathname === `/api/academic-projects/${projectId}/run`, { timeout: 120_000 });
  await approve("Approve plan and search").click();
  const discoveryResponse = await discoveryResult;
  const outcome = await discoveryResponse.json();
  const records: { sourceType: string; screening: string }[] = Array.isArray(outcome.sources) ? outcome.sources : [];
  const code = typeof outcome.error?.code === "string" && /^[A-Z0-9_]{1,80}$/.test(outcome.error.code) ? outcome.error.code : null;
  const discoveryEvidence = {
    catalogMode: liveCatalogs ? "live" : "fixture",
    httpStatus: discoveryResponse.status(), code,
    partial: typeof outcome.discoveryPartial === "boolean" ? outcome.discoveryPartial : null,
    books: records.filter(row => row.sourceType === "book").length,
    journalArticles: records.filter(row => row.sourceType === "journal_article").length,
    eligibleRecords: records.filter(row => row.screening === "Included").length,
  };
  console.info("Academy discovery", JSON.stringify(discoveryEvidence));
  await testInfo.attach("discovery", { body: JSON.stringify(discoveryEvidence), contentType: "application/json" });
  expect(discoveryResponse.status()).toBe(200);
  const reviews = page.getByRole("group", { name: "Review sources", exact: true });
  await expect(reviews).toBeVisible({ timeout: liveCatalogs ? 120_000 : 15_000 });
  await expect(approve("Approve sources and build evidence")).toBeDisabled();
  await expect(reviews.getByText(/^Book · /).first()).toBeVisible();
  await expect(reviews.getByText(/^Journal article · /i).first()).toBeVisible();
  if (!liveCatalogs) {
    await expect(reviews.getByRole("checkbox", { name: bookTitle, exact: true })).toBeDisabled();
    await expect(reviews.getByRole("checkbox", { name: "Pharmaceutical market access policy handbook", exact: true })).toBeDisabled();
  }
  const source = liveCatalogs ? reviews.locator('input[type="checkbox"]:enabled').first()
    : reviews.getByRole("checkbox", { name: journalTitle, exact: true });
  await expect(source).toBeEnabled();
  const selectedTitle = (await source.locator("..").innerText()).trim();
  expect(selectedTitle).toBeTruthy();
  const sourceRow = source.locator("..").locator("..");
  await sourceRow.getByText("Read abstract", { exact: true }).click();
  await expect(sourceRow.locator("details[open] p")).toHaveText(/\S/);
  await source.check();
  await approve("Approve sources and build evidence").click();
  await approve("Approve evidence and draft report").click();
  const draft = approve("Approve draft and verify citations");
  const final = approve("Approve and save report");
  await expect(draft.or(final)).toBeVisible();
  if (await draft.isVisible()) await draft.click();
  await final.click();
  await expect(step(page, "Chapters")).toHaveAttribute("aria-selected", "true");
  await showSavedReport(page);

  const exportLink = page.getByRole("link", { name: "Choose a template and export", exact: true });
  await expect(exportLink).toBeVisible();
  const exportHref = await exportLink.getAttribute("href");
  const jobId = new URL(exportHref!, page.url()).searchParams.get("job");
  expect(jobId).toMatch(/^[\da-f-]{36}$/i);
  const report = page.getByRole("article").filter({ has: page.getByRole("heading", { name: "Evidence report", exact: true }) });
  await expect(report).toContainText(selectedTitle);
  const displayedReport = await report.innerText();

  async function reopenProject() {
    await page.goto("/create/research");
    await page.getByRole("link", { name: /academic research/i }).click();
    await loadSavedPlan(page, projectId);
    await expect(step(page, "Chapters")).toHaveAttribute("aria-selected", "true");
    await showSavedReport(page);
    await expect(exportLink).toHaveAttribute("href", exportHref!);
  }
  await reopenProject();
  await expect(report).toHaveText(displayedReport, { useInnerText: true });
  const projectPath = `/api/academic-projects/${projectId}`;
  const original = await apiJson<AcademicProjectDto>(page.request, "GET", projectPath);
  expect(original.reportJobId).toBe(jobId);
  expect(original.writingMode).toBe("original");
  const reviewedSource = original.sources?.find(row => row.title === selectedTitle);
  expect(reviewedSource).toBeTruthy();
  const quotedPassage = original.evidence?.map(entry => entry.content)
    .find(content => content.trim().length > 0 && normalize(displayedReport).includes(normalize(content)));
  expect(quotedPassage, "The saved report quotes evidence reviewed by this student").toBeTruthy();
  const approvedStructure = (project: AcademicProjectDto) => project.chapters?.map(chapter => ({
    heading: chapter.heading,
    citations: chapter.blocks.map(block => block.citationSourceIds),
  }));
  const summaryPath = `/api/academic-export/jobs/${jobId}/report`;
  const saved = await apiJson<AcademicReportSummary>(page.request, "GET", summaryPath);
  expect(saved.jobId).toBe(jobId);
  expect(saved.title).toBe(workingTitle);
  expect(saved.sectionCount).toBeGreaterThan(0);
  expect(saved.sourceContentHash).toBeTruthy();
  const citation = saved.sources.find(row => row.title === selectedTitle);
  expect(citation?.citationId).toBeTruthy();
  expect(citation?.fullTextAccessed).toBe(false);
  expect(saved.fullTextSourceCount).toBe(0);
  expect(saved.assessment?.kind).toBe("PreliminaryEvidenceBrief");
  expect(saved.assessment?.reviewedSourceCount).toBe(1);
  expect(displayedReport).not.toMatch(/exact (?:keyword |wording|phrase)|relationship to the research question remains open/i);

  async function exportAccounting() {
    const jobs = await apiJson<{ totalCount: number }>(page.request, "GET",
      `/api/generation/jobs?workspaceId=${auth.personalWorkspace.id}&jobType=research.generate&pageSize=1`);
    const account = await apiJson<{ credits: { totalRemaining: number }; transactions: { id: string }[] }>(
      page.request, "GET", `/api/workspaces/${auth.personalWorkspace.id}/billing`);
    return { reports: jobs.totalCount, remaining: account.credits.totalRemaining, ledger: account.transactions.map(entry => entry.id) };
  }
  const beforeExport = await exportAccounting();
  const disclosure = "Catalog abstracts were reviewed for this synthetic acceptance report.";
  async function verifyDownloads(version: "original" | "revised", expectedNarrative: string) {
    await exportLink.click();
    await expect(page.getByLabel("Saved report", { exact: true })).toHaveValue(jobId!);
    await page.getByLabel("AI-use disclosure", { exact: true }).fill(disclosure);
    await page.getByRole("combobox", { name: /^Direction/i }).selectOption("ltr");
    await page.getByRole("button", { name: /synthetic layout preview for/i }).first().click();
    for (const format of ["docx", "pdf"] as const) {
      const downloadPromise = page.waitForEvent("download");
      const responsePromise = page.waitForResponse(response =>
        response.request().method() === "POST" && new URL(response.url()).pathname === `/api/academic-export/jobs/${jobId}/export`);
      await approve(`Export as ${format.toUpperCase()}`).click();
      const response = await responsePromise;
      expect(response.status()).toBe(200);
      const download = await downloadPromise;
      expect(download.suggestedFilename()).toMatch(new RegExp(`\\.${format}$`));
      const file = testInfo.outputPath(`${version}-report.${format}`);
      await download.saveAs(file);
      const text = normalize(await documentText(file, format));
      expect(text).toContain(normalize(saved.title));
      expect(text).toContain(normalize(expectedNarrative));
      expect(text).toContain(normalize(quotedPassage!));
      expect(text).toContain(normalize(selectedTitle));
      expect(text).toContain(normalize(disclosure));
      const bibliographyStart = text.lastIndexOf("References");
      expect(bibliographyStart).toBeGreaterThan(0);
      expect(citation!.inTextCitation).toBeTruthy();
      expect(text.slice(0, bibliographyStart)).toContain(normalize(citation!.inTextCitation!));
      expect(text).not.toContain(`[${citation!.citationId}]`);
      expect(text).toContain(normalize(saved.subtitle!));
      const bibliographyEntry = text.slice(bibliographyStart);
      expect(bibliographyEntry).toContain(normalize(selectedTitle));
      if (reviewedSource?.doi) expect(bibliographyEntry).toContain(normalize(reviewedSource.doi));
      else if (reviewedSource?.isbn) expect(bibliographyEntry).toContain(normalize(reviewedSource.isbn));
      if (!liveCatalogs) expect(bibliographyEntry).toContain("Author");
      if (!liveCatalogs) expect(text).toContain(normalize("Medicine availability varied across the surveyed clinics."));
    }
  }

  const writingPath = `${projectPath}/writing`;
  const preview = page.getByRole("region", { name: "Writing preview", exact: true });
  await approve("Humanize writing").click();
  await expect(preview).toBeVisible();
  const available = await apiJson<AcademicWritingPreview>(page.request, "GET", writingPath);
  expect(available.mode).toBe("original");
  expect(available.reportJobId).toBe(jobId);
  const change = available.changes.find(item =>
    normalize(item.originalText) !== normalize(item.humanizedText)
    && normalize(displayedReport).includes(normalize(item.originalText)));
  expect(change, "The preview offers a concrete revision to the original narrative").toBeTruthy();
  await expect(preview).toContainText(change!.originalText);
  await expect(preview).toContainText(change!.humanizedText);
  await preview.getByRole("button", { name: "Cancel", exact: true }).click();
  await expect(preview).toBeHidden();
  expect((await apiJson<AcademicWritingPreview>(page.request, "GET", writingPath)).mode).toBe("original");
  await verifyDownloads("original", change!.originalText);
  expect(await apiJson<AcademicReportSummary>(page.request, "GET", summaryPath)).toEqual(saved);

  await reopenProject();
  await approve("Humanize writing").click();
  await preview.getByRole("button", { name: "Apply revised writing", exact: true }).click();
  await expect(approve("Restore original writing")).toBeVisible();
  await reopenProject();
  await expect(report).toContainText(change!.humanizedText);
  await expect(report).toContainText(quotedPassage!);
  const revisedProject = await apiJson<AcademicProjectDto>(page.request, "GET", projectPath);
  expect(revisedProject.reportJobId).toBe(jobId);
  expect(revisedProject.writingMode).toBe("humanized");
  expect(approvedStructure(revisedProject)).toEqual(approvedStructure(original));
  expect(revisedProject.evidence).toEqual(original.evidence);
  expect(revisedProject.sources).toEqual(original.sources);
  expect((await apiJson<AcademicWritingPreview>(page.request, "GET", writingPath)).mode).toBe("humanized");
  const revised = await apiJson<AcademicReportSummary>(page.request, "GET", summaryPath);
  expect(revised.sourceContentHash).not.toBe(saved.sourceContentHash);
  expect(revised.sources).toEqual(saved.sources);
  await verifyDownloads("revised", change!.humanizedText);
  expect(await apiJson<AcademicReportSummary>(page.request, "GET", summaryPath)).toEqual(revised);

  await reopenProject();
  await approve("Restore original writing").click();
  await preview.getByRole("button", { name: "Confirm restore", exact: true }).click();
  await expect(approve("Humanize writing")).toBeVisible();
  await reopenProject();
  await expect(report).toHaveText(displayedReport, { useInnerText: true });
  expect((await apiJson<AcademicWritingPreview>(page.request, "GET", writingPath)).mode).toBe("original");
  const restored = await apiJson<AcademicReportSummary>(page.request, "GET", summaryPath);
  expect(restored.jobId).toBe(jobId);
  expect(restored.sourceContentHash).toBe(saved.sourceContentHash);
  expect(restored.sources).toEqual(saved.sources);
  expect(await exportAccounting()).toEqual(beforeExport);
  const savedExportPath = `${E2E_API_URL}/api/academic-export/jobs/${jobId}/export`;
  const missingToken = await page.request.post(savedExportPath, { data: { format: "pdf", configurationId: "unknown-template" } });
  expect(missingToken.status()).toBe(400);
  const csrf = await apiJson<{ token: string }>(page.request, "GET", "/api/auth/csrf");
  const submitUnknownTemplate = () => page.request.post(savedExportPath, {
    data: { format: "pdf", configurationId: "unknown-template" }, headers: { "X-CSRF-TOKEN": csrf.token },
  });
  let invalidTemplate = await submitUnknownTemplate();
  if (invalidTemplate.status() === 429) {
    expect((await invalidTemplate.json()).error.code).toBe("RATE_LIMITED");
    const seconds = Number(invalidTemplate.headers()["retry-after"]);
    expect(seconds).toBeGreaterThan(0);
    expect(seconds).toBeLessThanOrEqual(60);
    await new Promise(resolve => setTimeout(resolve, seconds * 1000));
    invalidTemplate = await submitUnknownTemplate();
  }
  expect(invalidTemplate.status()).toBe(404);
  expect((await invalidTemplate.json()).error.code).toBe("ACADEMIC_TEMPLATE_NOT_FOUND");
  expect(await exportAccounting()).toEqual(beforeExport);
});

test("saved Academy project replaces reviewed sources by exact title or DOI and a verified PDF page", async ({ page }, testInfo) => {
  test.setTimeout(liveCatalogs ? 300_000 : 150_000);
  const button = (name: string) => page.getByRole("button", { name, exact: true });
  const title = liveCatalogs ? "Network interactions for pharmaceutical market access: findings from an explorative research" :
    "Industry decisions about pharmaceutical market access";
  const doi = liveCatalogs ? "10.1108/JBIM-07-2020-0371" : "10.5555/academy-supplied-source";
  const managementTitle = "A strategic management process: the role of decision-making style and organisational performance";
  const managementDoi = "10.1108/jwam-10-2022-0074";
  const workingTitle = `Academic source review ${randomUUID().slice(0, 8)}`;
  const pdfTitle = "Synthetic market-access interview exercise";
  const passage = "In this synthetic example, regulatory affairs staff reviewed the launch timeline.";
  const unrelated = "This unrelated cover-page sentence was never selected as evidence.";
  const rationale = "The proposed study will examine when regulatory advice changes a company's market-access decision.";
  const methods = "The proposed study will use purposive sampling, semi-structured interviews and thematic analysis.";

  await page.goto("/create/research");
  await page.getByRole("link", { name: /academic research/i }).click();
  await newBrief(page);
  await openDisclosure(page, "Study and citation settings");
  await page.getByLabel(/discipline/i).selectOption("business_and_management");
  await page.getByLabel("Research deliverable", { exact: true }).selectOption("ResearchProposal");
  await page.getByLabel("Research rationale and expected contribution", { exact: true }).fill(rationale);
  await page.getByLabel("Planned methods", { exact: true }).fill(methods);
  await page.getByRole("checkbox", { name: "Qualitative", exact: false }).check();
  await page.getByLabel("Working title", { exact: true }).fill(workingTitle);
  await page.getByLabel(/research question/i).fill(
    "How do Regulatory Affairs professionals and interactions with regulatory authorities inform pharmaceutical companies’ strategic decision-making for market access in the Kurdistan Region of Iraq?");
  await openDisclosure(page, "Scope and search terms");
  await page.getByLabel("Geographic scope", { exact: true }).fill("Kurdistan Region of Iraq");
  await page.getByLabel("Population or context", { exact: true }).fill(
    "Pharmaceutical company Regulatory Affairs staff, commercial and market-access managers, and Kurdistan Medicines Control Authority officials and policymakers.");
  await page.getByLabel("Keywords", { exact: true }).fill(
    "pharmaceutical market access, regulatory affairs, Kurdistan Region of Iraq, strategic decision-making, pharmaceutical companies, regulatory authorities, stakeholder engagement, Kurdistan Medicines Control Authority");
  const created = page.waitForResponse(response => response.request().method() === "POST"
    && /\/workspaces\/[^/]+\/academic-projects$/.test(new URL(response.url()).pathname));
  await button("Save and prepare plan").click();
  const id: string = (await (await created).json()).project.projectId;
  const projectPath = `/api/academic-projects/${id}`;
  const post = (suffix: string) => page.waitForResponse(response => response.request().method() === "POST"
    && new URL(response.url()).pathname === projectPath + suffix, { timeout: 90_000 });
  async function reopen() {
    await page.reload();
    await loadSavedPlan(page, id);
  }

  // Saving the brief also runs Plan. Wait for that checkpoint so this listener
  // captures discovery after approval and its actual source records.
  await expect(button("Approve plan and search")).toBeVisible();
  const discovery = post("/run");
  await button("Approve plan and search").click();
  const discovered = await discovery;
  expect(discovered.status()).toBe(200);
  const firstReview = await discovered.json() as AcademicProjectDto;
  if (liveCatalogs) {
    const automatic = firstReview.sources ?? [];
    const subject = /pharma(?:ceutical|cy|cies)|medicines?|medications?|drugs?/i;
    const policy = /regulat|market|registration|pricing|access|procurement|reimbursement|polic(?:y|ies)/i;
    const geography = /\b(?:Iraq(?:i)?|Kurdist[aâ]n|Erbil|D[uo]h[ou]k|Sul[ae]imani\w*)\b/i;
    const sectorLeads = automatic.filter(source => subject.test(source.title) && policy.test(source.title));
    const regionalLeads = sectorLeads.filter(source => geography.test(source.title + " " + (source.abstract ?? "")));
    const describe = (source: (typeof automatic)[number]) => ({
      title: source.title, doi: source.doi, isbn: source.isbn, url: source.url, accessLevel: source.accessLevel,
    });
    await writeFile(testInfo.outputPath("automatic-catalog-records.json"), JSON.stringify({
      geographicScope: firstReview.plan?.geographicScope, searchQueries: firstReview.plan?.searchStrategy,
      sourceCount: automatic.length, partial: firstReview.discoveryPartial,
      records: automatic.slice(0, 4).map(describe), regionalLeads: regionalLeads.map(describe),
      topicLeads: sectorLeads.slice(0, 6).map(describe),
    }, null, 2));
    expect(automatic.length).toBeLessThanOrEqual(firstReview.maxDiscoverySources!);
    expect(automatic.every(source => !source.userProvided)).toBe(true);
    expect(regionalLeads.some(source => source.doi || source.isbn || source.url),
      "Plan approval should find a verifiable Iraqi medicines-policy or pharmaceutical-market work before anyone adds a source.").toBe(true);
  }

  // Use both public lookup paths. Select the exact work, even if discovery also
  // happened to return it. The accepted catalogue identity must survive a reload.
  await button("Find by title or DOI").click();
  const field = page.getByLabel("Article or book title, or DOI", { exact: true });
  async function lookup(query: string, expectedTitle: string, expectedDoi: string) {
    await field.fill(query);
    const pending = post("/sources/lookup");
    await button("Find source").click();
    const response = await pending;
    expect(response.status()).toBe(200);
    const result = await response.json() as AcademicCatalogLookup;
    const match = result.candidates.find(candidate => candidate.doi?.toLowerCase() === expectedDoi.toLowerCase() &&
      candidate.title.toLowerCase() === expectedTitle.toLowerCase());
    expect(match, `Catalog match for ${expectedDoi}`).toBeTruthy();
    return match!;
  }
  const card = (name: string) => page.getByRole("article", { name, exact: true });
  await lookup(title, title, doi);
  const original = await lookup(doi, title, doi);
  if (liveCatalogs) expect(original.hasAuthorByline, "Registered publisher byline for the exact DOI").toBe(true);
  const existing = firstReview.sources?.find(source => source.sourceId === original.sourceId ||
    source.doi?.toLowerCase() === doi.toLowerCase());
  if (existing && (!original.hasAuthorByline || existing.hasAuthorByline) &&
      (existing.abstract || existing.reviewedPdf || original.accessLevel !== "Abstract")) {
    await expect(card(original.title).getByRole("button", { name: "Already in project", exact: true })).toBeDisabled();
  } else {
    const added = post("/sources/catalog");
    await card(original.title).getByRole("button", { name: existing ? "Update source" : "Add to project", exact: true }).click();
    expect((await added).status()).toBe(200);
  }

  await reopen();
  const review = page.getByRole("group", { name: "Review sources", exact: true });
  const publication = review.getByRole("checkbox", { name: original.title, exact: true });
  await expect(publication).toBeEnabled();
  await publication.check();

  await button("Find by title or DOI").click();
  const target = await lookup(managementTitle, managementTitle, managementDoi);
  const targetCard = card(target.title);
  const beforeAdd = await apiJson<AcademicProjectDto>(page.request, "GET", projectPath);
  expect(beforeAdd.sources?.some(source => source.sourceId === target.sourceId)).toBe(false);
  const pendingAdd = post("/sources/catalog");
  await targetCard.getByRole("button", { name: "Add to project", exact: true }).click();
  const response = await pendingAdd;
  expect(response.status()).toBe(200);
  const afterAdd = await response.json() as AcademicProjectDto;
  expect(afterAdd.sourceCount).toBe(beforeAdd.sourceCount + 1);
  const savedTarget = (project: AcademicProjectDto) => project.sources?.filter(source => source.doi?.toLowerCase() === managementDoi);
  expect(savedTarget(afterAdd)?.map(source => source.sourceId)).toEqual([target.sourceId]);
  const receipt = targetCard.getByRole("button", { name: "Added to project", exact: true });
  await expect(receipt).toBeVisible();
  await expect(receipt).toBeInViewport();
  await expect(receipt).toBeDisabled();
  await expect(publication).toBeChecked();
  await targetCard.getByRole("link", { name: "Review this source", exact: true }).click();
  const managementChoice = review.getByRole("checkbox", { name: target.title, exact: true });
  await expect(managementChoice).toBeFocused();
  await expect(managementChoice).not.toBeChecked();
  await expect(publication).toBeChecked();

  await reopen();
  await expect(managementChoice).toHaveCount(1);
  await button("Find by title or DOI").click();
  const repeated = await lookup(managementDoi, managementTitle, managementDoi);
  expect(repeated.sourceId).toBe(target.sourceId);
  let savedRevision = afterAdd.project.revision;
  if (repeated.hasAuthorByline && !savedTarget(afterAdd)?.[0]?.hasAuthorByline) {
    const pendingUpdate = post("/sources/catalog");
    await targetCard.getByRole("button", { name: "Update source", exact: true }).click();
    const updatedResponse = await pendingUpdate;
    expect(updatedResponse.status()).toBe(200);
    const updated = await updatedResponse.json() as AcademicProjectDto;
    expect(updated.sourceCount).toBe(afterAdd.sourceCount);
    expect(savedTarget(updated)?.[0]?.hasAuthorByline).toBe(true);
    savedRevision = updated.project.revision;
    await reopen();
    await button("Find by title or DOI").click();
    await lookup(managementDoi, managementTitle, managementDoi);
  }
  await expect(targetCard.getByRole("button", { name: "Already in project", exact: true })).toBeDisabled();
  const reloaded = await apiJson<AcademicProjectDto>(page.request, "GET", projectPath);
  expect(reloaded.project.revision).toBe(savedRevision);
  expect(savedTarget(reloaded)?.map(source => source.sourceId)).toEqual([target.sourceId]);
  await writeFile(testInfo.outputPath("catalog-add-receipt.json"), JSON.stringify({
    catalog: liveCatalogs ? "live" : "fixture", title: target.title, doi: target.doi, projectId: id,
    sourceId: target.sourceId, sourceCountBefore: beforeAdd.sourceCount, sourceCountAfter: reloaded.sourceCount,
    savedRevision: reloaded.project.revision, returnedMatches: savedTarget(reloaded)?.length,
  }, null, 2));

  await publication.check();
  await button("Approve sources and build evidence").click();
  await expect(button("Approve evidence and draft report")).toBeVisible();
  await step(page, "Sources").click();
  await button("Review source selection again").click();
  await expect(review).toBeVisible();

  // Upload a private two-page PDF. The approved quote is
  // unique to page two, and the unselected text on page one must stay out of exports.
  await button("Add a PDF").click();
  await page.getByLabel("PDF file", { exact: true })
    .setInputFiles(join(__dirname, "fixtures", "academic-market-access-exercise.pdf"));
  const uploaded = post("/sources/pdf/preview");
  await button("Preview PDF").click();
  const preview = await uploaded;
  expect(preview.status()).toBe(200);
  const previewJson = await preview.json() as { pages: { pageNumber: number; text: string }[] };
  expect(normalize(previewJson.pages.find(p => p.pageNumber === 2)?.text ?? "")).toContain(normalize(passage));
  await page.getByRole("combobox", { name: "PDF page", exact: true }).selectOption("2");
  await page.getByLabel("Passage to cite", { exact: true }).fill(passage);
  await page.getByLabel("Source title", { exact: true }).fill(pdfTitle);
  await page.getByLabel("Authors", { exact: true }).fill("Synthetic Acceptance Reviewer");
  await page.getByLabel("Publication year", { exact: true }).fill("2026");
  const imported = post("/sources/pdf");
  await button("Add PDF to project").click();
  expect((await imported).status()).toBe(200);
  await reopen();

  // The student decides what stays after changing the source library.
  for (const choice of await review.getByRole("checkbox", { checked: true }).all()) await choice.uncheck();
  await publication.check();
  await review.getByRole("checkbox", { name: pdfTitle, exact: true }).check();
  await button("Approve sources and build evidence").click();
  await expect(button("Approve evidence and draft report")).toBeVisible();
  const selected = await apiJson<AcademicProjectDto>(page.request, "GET", projectPath);
  const pdfSource = selected.sources?.find(row => row.title === pdfTitle);
  const article = selected.sources?.find(row => row.doi?.toLowerCase() === doi.toLowerCase());
  expect(pdfSource?.reviewedPdf?.pageNumber).toBe(2);
  expect(pdfSource?.reviewedPdf?.passage).toBe(passage);
  expect(article?.sourceId).toBeTruthy();
  expect(pdfSource?.sourceId).toBeTruthy();
  expect(selected.evidence?.some(item => item.sourceId === pdfSource!.sourceId && item.content === passage)).toBe(true);
  expect(selected.evidence?.some(item => item.sourceId === article!.sourceId)).toBe(true);
  const selectedIds = [article!.sourceId, pdfSource!.sourceId].sort();
  expect([...new Set(selected.evidence?.map(item => item.sourceId))].sort()).toEqual(selectedIds);
  await button("Approve evidence and draft report").click();
  const draft = button("Approve draft and verify citations");
  const finish = button("Approve and save report");
  await expect(draft.or(finish)).toBeVisible();
  if (await draft.isVisible()) await draft.click();
  await finish.click();
  await expect(step(page, "Chapters")).toHaveAttribute("aria-selected", "true");
  await showSavedReport(page);
  const exportLink = page.getByRole("link", { name: "Choose a template and export", exact: true });
  await expect(exportLink).toBeVisible();
  await reopen();
  await expect(step(page, "Chapters")).toHaveAttribute("aria-selected", "true");
  await showSavedReport(page);
  await exportLink.click();
  await expect(page.getByLabel("Saved report", { exact: true })).toHaveValue(id);
  const saved = await apiJson<AcademicReportSummary>(page.request, "GET", `/api/academic-export/jobs/${id}/report`);
  expect(saved.sources.map(s => s.citationId).sort()).toEqual(selectedIds);
  expect(saved.sources.find(s => s.citationId === pdfSource!.sourceId)?.fullTextAccessed).toBe(true);
  expect(saved.assessment?.kind).toBe("ResearchProposal");
  expect(saved.assessment?.reviewedSourceCount).toBe(2);
  expect(saved.assessment?.isPreliminary).toBe(true);
  await page.getByRole("button", { name: /synthetic layout preview for/i }).first().click();
  for (const format of ["docx", "pdf"] as const) {
    const downloaded = page.waitForEvent("download");
    await button(`Export as ${format.toUpperCase()}`).click();
    const file = testInfo.outputPath(`project-sources.${format}`);
    await (await downloaded).saveAs(file);
    const output = normalize(await documentText(file, format));
    const cover = normalize(await documentText(file, format, true));
    expect(cover).toContain(normalize(saved.title));
    expect(cover).toContain(normalize("Research proposal · The evidence is preliminary."));
    expect(output).toContain(normalize(passage));
    expect(output).not.toContain(normalize(unrelated));
    expect(output).toContain(normalize(pdfTitle));
    expect(output).toMatch(/(?:PDFp\.|p\.)2/);
    expect(output.toLowerCase()).toContain(normalize(doi).toLowerCase());
    expect(output).toContain(normalize(rationale));
    expect(output).toContain(normalize(methods));
    expect(output).toContain(normalize(saved.subtitle!));
    expect(output).not.toMatch(/Findings\/Results|theexactwording|noneoftheselectedpassagesusestheexactphrase/i);
    const bibliographyStart = output.lastIndexOf("References");
    expect(bibliographyStart).toBeGreaterThan(0);
    for (const source of saved.sources) {
      expect(output).not.toContain(`[${source.citationId}]`);
      expect(source.inTextCitation).toBeTruthy();
      expect(output.slice(0, bibliographyStart)).toContain(normalize(source.inTextCitation!));
      expect(output.slice(bibliographyStart)).toContain(normalize(source.title));
    }
  }

  await page.goto("/create/research/academic");
  await reopen();
  await step(page, "Plan").click();
  await openDisclosure(page, "Create a new report from this brief");
  const revision = post("/revision");
  await button("Start a new project from this plan").click();
  const revisionResponse = await revision;
  expect([200, 201]).toContain(revisionResponse.status());
  const revised = await revisionResponse.json() as AcademicProjectDto;
  expect(revised.project.projectId).not.toBe(id);
  await expect(button("Approve plan and search")).toBeVisible();
  const newPlan = await apiJson<AcademicProjectDto>(page.request, "GET", `/api/academic-projects/${revised.project.projectId}`);
  expect(newPlan.pendingApproval?.kind).toBe("Plan");
  expect(newPlan.plan?.workingTitle).toBe(workingTitle);
  expect(newPlan.sourceCount).toBe(0);
  await reopen();
  await expect(step(page, "Chapters")).toHaveAttribute("aria-selected", "true");
  await showSavedReport(page);
  await expect(exportLink).toBeVisible();
  const preserved = await apiJson<AcademicReportSummary>(page.request, "GET", `/api/academic-export/jobs/${id}/report`);
  expect(preserved.sources.map(s => s.citationId).sort()).toEqual(selectedIds);

  // A completed report can acquire new dissertation evidence without creating
  // a replacement project or altering the bibliography the researcher approved.
  await step(page, "Sources").click();
  await expect(page.getByRole("heading", { name: "Add evidence to your dissertation" })).toBeVisible();
  await button("Find by title or DOI").click();
  await page.getByLabel("Article or book title, or DOI", { exact: true }).fill(managementDoi);
  await button("Find source").click();
  const supplemental = page.getByRole("article").filter({ hasText: target.title });
  const abstract = (await supplemental.getByRole("textbox", { name: "Read abstract" }).inputValue()).trim();
  const excerpt = abstract.split(/\s+/u).slice(0, 12).join(" ");
  expect(excerpt.length).toBeGreaterThan(10);
  await supplemental.getByRole("textbox", { name: /passage/i }).fill(excerpt);
  await supplemental.getByRole("button", { name: "Save reviewed passage" }).click();
  await expect(page.getByRole("status").filter({ hasText: "Available in the chapter editor" })).toBeVisible();
  await reopen();
  const expanded = await apiJson<Manuscript>(page.request, "GET", `${projectPath}/manuscript`);
  expect(expanded.sources.some(source => source.title === target.title)).toBe(true);
  expect(await apiJson<AcademicReportSummary>(page.request, "GET", `/api/academic-export/jobs/${id}/report`)).toEqual(preserved);
});

test("a signed-in researcher writes, reopens and exports the same 20,006-word dissertation across six chapters", async ({ page }, testInfo) => {
  test.setTimeout(liveCatalogs ? 300_000 : 180_000);
  const button = (name: string) => page.getByRole("button", { name, exact: true });
  await page.goto("/create/research/academic", { waitUntil: "domcontentloaded" });
  await newBrief(page);
  await studioScreenshots(page, "research-brief");
  await openDisclosure(page, "Study and citation settings");
  await page.getByLabel("Citation style", { exact: false }).selectOption("ieee");
  const title = `Medicine availability and market access · Study ${randomUUID().slice(0, 8)}`;
  await page.getByLabel("Working title", { exact: true }).fill(title);
  await page.getByLabel("Research question", { exact: false }).fill("What affects access to essential medicines?");
  await page.getByRole("checkbox", { name: /qualitative/i }).check();
  const created = page.waitForResponse(response => response.request().method() === "POST"
    && /\/workspaces\/[^/]+\/academic-projects$/.test(new URL(response.url()).pathname));
  await button("Save and prepare plan").click();
  const { project: { projectId } } = await (await created).json() as AcademicProjectDto;
  await button("Approve plan and search").click();
  const review = page.getByRole("group", { name: "Review sources", exact: true });
  const choice = liveCatalogs ? review.locator('input[type="checkbox"]:enabled').first()
    : review.getByRole("checkbox", { name: journalTitle, exact: true });
  await choice.check();
  await button("Approve sources and build evidence").click();
  await expect(button("Approve evidence and draft report")).toBeVisible();
  await step(page, "Chapters").click();
  const path = `/api/academic-projects/${projectId}/manuscript`;
  const initial = await apiJson<Manuscript>(page.request, "GET", path);
  expect(initial.title).toBe(title);
  expect(initial.targetWords).toBe(20_000);
  expect(initial.chapters).toHaveLength(6);
  expect(initial.sources.length).toBeGreaterThan(0);
  const source = initial.sources[0];
  const chaptersNav = page.getByRole("navigation", { name: "Manuscript chapters" });
  const field = page.getByLabel("Chapter text", { exact: true });
  const target = page.getByLabel("Writing target", { exact: true });
  const chapterButton = (heading: string) => chaptersNav.getByRole("button").filter({ hasText: heading });
  const savedText = new Map<string, string>();
  const words: string[] = [];
  const counts = [2001, 5001, 3001, 4501, 4001, 1501];
  const digest = (value: string) => createHash("sha256").update(value).digest("hex");

  // An empirical chapter needs the researcher's observations before assisted drafting.
  await chapterButton(initial.chapters[3].heading).click();
  await button("Draft a passage").click();
  const guarded = page.waitForResponse(r => r.request().method() === "POST" && new URL(r.url()).pathname.endsWith("/suggest"));
  await button("Generate passage").click();
  const noFieldwork = await guarded;
  expect(noFieldwork.status()).toBe(422);
  expect((await noFieldwork.json()).error.code).toBe("ACADEMIC_DRAFT_NEEDS_FIELDWORK");
  await expect(page.getByRole("alert").filter({ hasText: /fieldwork/i })).toBeVisible();

  // When a real paid drafting provider is provisioned for acceptance, verify a
  // single grounded paragraph can be previewed and adopted using this test project.
  if (process.env.ACADEMY_E2E_DRAFT_PASSAGE === "1") {
    await chapterButton(initial.chapters[1].heading).click();
    await button("Draft a passage").click();
    await page.getByLabel("What should this passage cover?", { exact: true }).fill("Explain what the reviewed passage says and identify a limitation.");
    const suggested = page.waitForResponse(r => r.request().method() === "POST" && new URL(r.url()).pathname.endsWith("/suggest"), { timeout: 90_000 });
    await button("Generate passage").click();
    const result = await suggested;
    expect(result.status()).toBe(200);
    const proposal = await result.json() as { text: string; paragraphs: { citationSourceIds: string[] }[] };
    expect(proposal.paragraphs.some(paragraph => paragraph.citationSourceIds.includes(source.id))).toBe(true);
    await button("Add to chapter").click();
    expect((await field.inputValue()).length).toBeGreaterThan(150);
    await button("Save chapter").click();
    await expect(button("Save chapter")).toBeDisabled();
  }

  // Length alone would miss swapped or duplicated pages. Distinct contiguous
  // word IDs identify every saved word through both document renderers.
  await button("Edit target").click();
  await target.fill("20006");
  await button("Save target").click();
  for (const [index, chapter] of initial.chapters.entries()) {
    await chapterButton(chapter.heading).click();
    const start = words.length;
    const chapterWords = Array.from({ length: counts[index] }, (_, offset) => `w${String(start + offset + 1).padStart(5, "0")}`);
    words.push(...chapterWords);
    const paragraphs: string[] = [];
    for (let pos = 0; pos < chapterWords.length; pos += 65) paragraphs.push(chapterWords.slice(pos, pos + 65).join(" "));
    const body = paragraphs.join("\n\n");
    await field.fill(body);
    if (index === 1) {
      // Headless Chromium keeps background pages visible. Deliver the foreground
      // events a browser sends when the researcher returns to this tab.
      const sessionProbe = page.waitForResponse(r => new URL(r.url()).pathname === "/api/auth/me");
      await page.evaluate(() => {
        document.dispatchEvent(new Event("visibilitychange"));
        window.dispatchEvent(new FocusEvent("focus"));
      });
      expect((await sessionProbe).status()).toBe(200);
      await expect(step(page, "Chapters")).toHaveAttribute("aria-selected", "true");
      await expect(chapterButton(chapter.heading)).toHaveAttribute("aria-current", "step");
      await expect(field).toHaveValue(body);
      await expect(button("Save chapter")).toBeEnabled();
    }
    if (index === 0) {
      await field.press("ControlOrMeta+End");
      await button("Insert citation").click();
      await page.getByLabel("Source to cite", { exact: true }).selectOption(source.id);
      await button("Insert selected citation").click();
      await expect(field).toHaveValue(/⟦\d+⟧/);
    }
    savedText.set(chapter.id, (await field.inputValue()).replace(/⟦\d+⟧/g, `[[cite:${source.id}]]`));
    const response = page.waitForResponse(r => r.request().method() === "PUT" && new URL(r.url()).pathname === `${path}/chapters/${chapter.id}`);
    await button("Save chapter").click();
    expect((await response).status()).toBe(200);
    await expect(button("Save chapter")).toBeDisabled();
    if (index === 2) {
      await page.reload();
      await expect(button("Approve evidence and draft report")).toBeVisible();
      await step(page, "Chapters").click();
      await chapterButton(initial.chapters[0].heading).click();
      await expect(field).toHaveValue(/w02001[\s\S]*⟦\d+⟧/);
      // Save a short discussion draft first, then replace it when its turn comes.
      // This checks that editing a previously saved chapter replaces its content.
      await chapterButton(initial.chapters[4].heading).click();
      await field.fill("The route from registration to medicine availability is the central question in this study. The analysis will compare what published sources describe with what participants report about their decisions.\n\nOne question for the discussion is where the accounts agree and where differences in roles or access to information may explain a different interpretation.");
      await button("Save chapter").click();
      await expect(button("Save chapter")).toBeDisabled();
      await studioScreenshots(page, "chapter-editor");
      await studioScreenshots(page, "chapter-editor-detail", field);
    }
  }
  await page.goto("/create/research");
  await page.getByRole("link", { name: /academic research/i }).click();
  await loadSavedPlan(page, projectId);
  await expect(button("Approve evidence and draft report")).toBeVisible();
  await step(page, "Chapters").click();
  const persisted = await apiJson<Manuscript>(page.request, "GET", path);
  expect(persisted.targetWords).toBe(20_006);
  expect(persisted.wordCount).toBe(20_006);
  expect(persisted.chapters.map(chapter => chapter.wordCount)).toEqual(counts);
  for (const chapter of persisted.chapters) {
    expect(digest(chapter.text), chapter.heading).toBe(digest(savedText.get(chapter.id)!));
    await chapterButton(chapter.heading).click();
    expect(digest((await field.inputValue()).replace(/⟦\d+⟧/g, `[[cite:${source.id}]]`))).toBe(digest(chapter.text));
  }

  await step(page, "Export").click();
  await studioScreenshots(page, "manuscript-export");
  const csrf = await apiJson<{ token: string }>(page.request, "GET", "/api/auth/csrf");
  const staleExport = await page.request.post(`${E2E_API_URL}${path}/export`, {
    data: { expectedRevision: initial.revision, format: "pdf" }, headers: { "X-CSRF-TOKEN": csrf.token },
  });
  expect(staleExport.status()).toBe(409);
  expect((await staleExport.json()).error.code).toBe("ACADEMIC_MANUSCRIPT_CONFLICT");
  for (const [format, action] of [["docx", "Export Word"], ["pdf", "Export PDF"]] as const) {
    const response = page.waitForResponse(r => r.request().method() === "POST" && new URL(r.url()).pathname === `${path}/export`);
    const download = page.waitForEvent("download");
    await button(action).click();
    const artifact = await response;
    expect(artifact.status()).toBe(200);
    expect(artifact.request().postDataJSON().expectedRevision).toBe(persisted.revision);
    const file = testInfo.outputPath(`dissertation.${format}`);
    await (await download).saveAs(file);
    const output = await documentText(file, format);
    const writtenWords = output.match(/w\d{5}/g) ?? [];
    expect(writtenWords).toHaveLength(words.length);
    expect(digest(writtenWords.join(" "))).toBe(digest(words.join(" ")));
    const compact = normalize(output);
    expect(compact).toContain(normalize(title));
    for (const chapter of persisted.chapters) expect(compact).toContain(normalize(chapter.heading));
    const references = compact.lastIndexOf("References");
    expect(references).toBeGreaterThan(0);
    expect(compact.slice(0, references)).toContain("w02001[1]");
    expect(compact.slice(references)).toContain(normalize(source.title));
    expect(output).not.toContain("[[cite:");
    expect(output).not.toContain("⟦");
  }
});

test("delete only the selected saved plan when two plans have the same research question", async ({ page }) => {
  test.setTimeout(150_000);
  const button = (name: string) => page.getByRole("button", { name, exact: true });
  const picker = page.getByRole("combobox", { name: /^Saved plans/i });
  const dialog = page.getByRole("dialog", { name: "Delete saved plan?", exact: true });
  const question = `Which planning choices improve collaboration? (Disposable Academy QA ${randomUUID()})`;
  const title = `Saved plan deletion test · ${randomUUID().slice(0, 8)}`;
  const studio = "/create/research/academic";
  const created: string[] = [];

  async function createPlan() {
    if (created.length === 0) await newBrief(page);
    else await button("New project").click();
    await page.getByLabel("Research deliverable", { exact: true }).selectOption("EvidenceReview");
    await page.getByLabel("Working title", { exact: true }).fill(title);
    await page.getByLabel(/research question/i).fill(question);
    await page.getByRole("checkbox", { name: /^qualitative\b/i }).check();
    const posted = page.waitForResponse(response => response.request().method() === "POST"
      && /\/workspaces\/[^/]+\/academic-projects$/.test(new URL(response.url()).pathname));
    await button("Save and prepare plan").click();
    const saved = await posted;
    expect(saved.ok()).toBe(true);
    const { project } = await saved.json() as AcademicProjectDto;
    expect(project.researchQuestion).toBe(question);
    await expect(page.getByRole("heading", { name: "Research plan for review", exact: true })).toBeVisible();
    created.push(project.projectId);
    return project.projectId;
  }

  const option = (id: string) => picker.locator(`option[value="${id}"]`);
  const getProject = (id: string) => page.request.get(`${E2E_API_URL}/api/academic-projects/${id}`);
  async function confirmDeletion(id: string) {
    // Even a shared acceptance account may have existing research. Only the two
    // records created in this run may be selected for a destructive action.
    expect(created).toContain(id);
    await expect(picker).toHaveValue(id);
    await expect(dialog).toContainText(question);
    await expect(dialog).toContainText(`#${id.slice(0, 8)}`);
    const response = page.waitForResponse(r => r.request().method() === "DELETE"
      && new URL(r.url()).pathname === `/api/academic-projects/${id}`);
    await dialog.getByRole("button", { name: "Delete plan", exact: true }).click();
    expect((await response).status()).toBe(204);
    await expect(dialog).toBeHidden();
    await expect(option(id)).toHaveCount(0);
  }

  await page.goto(studio);
  const first = await createPlan();
  const second = await createPlan();
  expect(first).not.toBe(second);
  await page.goto(`${studio}?project=${first}&from=plan-test`);
  await expect(picker).toHaveValue(first);
  await expect(page.getByRole("heading", { name: title, exact: true })).toBeVisible();
  const firstLabel = await option(first).textContent();
  const secondLabel = await option(second).textContent();
  expect(firstLabel).toContain(question);
  expect(secondLabel).toContain(question);
  expect(firstLabel).toContain(`#${first.slice(0, 8)}`);
  expect(secondLabel).toContain(`#${second.slice(0, 8)}`);
  expect(firstLabel).not.toBe(secondLabel);

  // Choose the other project but do not load it, then cancel.
  await picker.selectOption(second);
  await button("Delete saved plan").click();
  await expect(dialog).toContainText(question);
  const cancel = dialog.getByRole("button", { name: "Cancel", exact: true });
  await expect(cancel).toBeFocused();
  await cancel.click();
  await expect(dialog).toBeHidden();
  expect((await getProject(first)).status()).toBe(200);
  expect((await getProject(second)).status()).toBe(200);

  await button("Delete saved plan").click();
  await confirmDeletion(second);
  await expect(picker).toHaveValue(first);
  await expect(page.getByRole("heading", { name: title, exact: true })).toBeVisible();
  expect((await getProject(second)).status()).toBe(404);
  await page.goto(`${studio}?project=${first}&from=plan-test`);
  await expect(picker).toHaveValue(first);
  await expect(page.getByRole("heading", { name: title, exact: true })).toBeVisible();
  await expect(option(second)).toHaveCount(0);

  await button("Delete saved plan").click();
  await confirmDeletion(first);
  await expect.poll(() => new URL(page.url()).searchParams.get("project")).toBeNull();
  expect(new URL(page.url()).searchParams.get("from")).toBe("plan-test");
  expect((await getProject(first)).status()).toBe(404);
  const reloadedList = page.waitForResponse(r => r.request().method() === "GET"
    && /\/workspaces\/[^/]+\/academic-projects$/.test(new URL(r.url()).pathname));
  await page.reload({ waitUntil: "domcontentloaded" });
  const projects = await (await reloadedList).json() as { projectId: string }[];
  const remaining = projects.map(project => project.projectId);
  expect(remaining).not.toContain(first);
  expect(remaining).not.toContain(second);
  await expect(option(first)).toHaveCount(0);
  await expect(option(second)).toHaveCount(0);
});
