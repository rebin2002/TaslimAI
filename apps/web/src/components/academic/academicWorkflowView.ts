import type { AcademicProjectDto } from "@/lib/api";

export type AcademicWorkflowSection = "plan" | "sources" | "evidence" | "chapters" | "export";

const approvalSection: Record<string, AcademicWorkflowSection> = {
  Plan: "plan", SourceLibrary: "sources", Synthesis: "evidence", ChapterDraft: "chapters", FinalVerification: "export",
};
const stageSection: Record<string, AcademicWorkflowSection> = {
  Plan: "plan", Discover: "sources", Screen: "sources", Extract: "evidence", Synthesize: "evidence",
  DraftChapter: "chapters", Verify: "export",
};

export function currentResearchSection(project: AcademicProjectDto): AcademicWorkflowSection {
  if (project.pendingApproval) return approvalSection[project.pendingApproval.kind] ?? "plan";
  if (project.project.state === "Completed") return "chapters";
  const stage = project.stages.find(item => item.state !== "Completed");
  return stage ? stageSection[stage.stage] ?? "plan" : "export";
}

const en = {
  unsavedWriting: "Unsaved writing", recoverDraft: "This plan is no longer available. Copy your unsaved text before leaving this page.", dismissDraft: "I’ve copied my text",
  deletePlan: "Delete saved plan", deleteTitle: "Delete saved plan?", confirmDelete: "Delete plan", cancelDelete: "Cancel",
  deleteScope: "This permanently removes the plan, its project evidence and its editable chapters. Separately saved reports and assets stay available.",
  deleted: "Saved plan deleted.", unavailable: "This saved plan is no longer available.",
  deleteConflict: "This plan has changed. Review the latest version before deleting it.", deleteBusy: "A research step is running. Try again when it finishes.",
  manuscriptSources: "Add evidence to your dissertation", manuscriptHint: "Save a passage from a catalog abstract or a PDF. You can then cite it while editing your chapters.",
  excerptHint: "Select or paste up to 25 words from this abstract.", savePassage: "Save reviewed passage", alreadySaved: "Available in the chapter editor",
  switchProject: "Switch project", newProject: "New project", plan: "Plan", sources: "Sources", evidence: "Evidence", chapters: "Chapters", export: "Export",
  planDetails: "Scope, questions and chapter outline", criteria: "Review criteria and programme requirements",
  recordNotes: "Access and screening notes", comparisons: "Comparisons and gaps", checks: "Citation check details",
  sourceEmpty: "Approve the research plan to start searching for books and journal articles.",
  evidenceEmpty: "Choose your sources and approve the selection to review the evidence here.",
  report: "Evidence report", savedReport: "Saved report", reviewHistory: "Source review history",
  reportHint: "This is the report from source review. Open Chapters to write and edit your dissertation.",
  project: "Research project", waiting: "Open the selected project to continue.",
  choose: "Go to", selected: "Selected",
};
const ar: typeof en = {
  unsavedWriting: "كتابة غير محفوظة", recoverDraft: "لم تعد الخطة متاحة. انسخ نصك غير المحفوظ قبل مغادرة هذه الصفحة.", dismissDraft: "نسخت النص",
  deletePlan: "حذف الخطة المحفوظة", deleteTitle: "هل تريد حذف الخطة المحفوظة؟", confirmDelete: "حذف الخطة", cancelDelete: "إلغاء",
  deleteScope: "سيتم حذف الخطة وأدلة المشروع وفصوله القابلة للتحرير نهائيًا. ستبقى التقارير والأصول المحفوظة بشكل منفصل متاحة.",
  deleted: "تم حذف الخطة المحفوظة.", unavailable: "لم تعد هذه الخطة المحفوظة متاحة.",
  deleteConflict: "تغيّرت هذه الخطة. راجع أحدث نسخة قبل حذفها.", deleteBusy: "هناك خطوة بحث قيد التنفيذ. أعد المحاولة عند انتهائها.",
  manuscriptSources: "إضافة أدلة إلى رسالتك", manuscriptHint: "احفظ مقطعًا من ملخص أو ملف PDF للاستشهاد به عند تحرير فصولك.",
  excerptHint: "حدد أو الصق حتى 25 كلمة من هذا الملخص.", savePassage: "حفظ المقطع المراجع", alreadySaved: "متاح في محرر الفصول",
  switchProject: "تبديل المشروع", newProject: "مشروع جديد", plan: "الخطة", sources: "المصادر", evidence: "الأدلة", chapters: "الفصول", export: "التصدير",
  planDetails: "النطاق والأسئلة ومخطط الفصول", criteria: "معايير المراجعة ومتطلبات البرنامج",
  recordNotes: "ملاحظات الوصول والفرز", comparisons: "المقارنات والفجوات", checks: "تفاصيل التحقق من الاستشهادات",
  sourceEmpty: "اعتمد خطة البحث لبدء البحث عن الكتب والمقالات العلمية.",
  evidenceEmpty: "اختر مصادرك واعتمد الاختيار لمراجعة الأدلة هنا.",
  report: "تقرير الأدلة", savedReport: "التقرير المحفوظ", reviewHistory: "سجل مراجعة المصادر",
  reportHint: "هذا تقرير مراجعة المصادر. افتح الفصول لكتابة رسالتك وتحريرها.",
  project: "مشروع البحث", waiting: "افتح المشروع المحدد للمتابعة.",
  choose: "انتقل إلى", selected: "المحددة",
};
const ku: typeof en = {
  unsavedWriting: "نووسینی پاشەکەوتنەکراو", recoverDraft: "ئەم پلانە چیتر بەردەست نییە. پێش جێهێشتنی ئەم پەڕەیە دەقە پاشەکەوتنەکراوەکەت کۆپی بکە.", dismissDraft: "دەقەکەم کۆپی کرد",
  deletePlan: "سڕینەوەی پلانی پاشەکەوتکراو", deleteTitle: "پلانی پاشەکەوتکراو بسڕیتەوە؟", confirmDelete: "سڕینەوەی پلان", cancelDelete: "پاشگەزبوونەوە",
  deleteScope: "پلانەکە، بەڵگەکانی پڕۆژەکە و بەشە دەستکاریکراوەکانی بۆ هەمیشە دەسڕدرێنەوە. ئەو ڕاپۆرت و فایلانەی بە جیا پاشەکەوت کراون بەردەست دەمێننەوە.",
  deleted: "پلانی پاشەکەوتکراو سڕایەوە.", unavailable: "ئەم پلانە پاشەکەوتکراوە چیتر بەردەست نییە.",
  deleteConflict: "پلانەکە گۆڕاوە. پێش سڕینەوە، نوێترین وەشانەکە بپشکنە.", deleteBusy: "هەنگاوێکی توێژینەوە بەڕێوە دەچێت. دوای تەواوبوونی دووبارە هەوڵ بدەوە.",
  manuscriptSources: "زیادکردنی بەڵگە بۆ نامەکەت", manuscriptHint: "بڕگەیەک لە پوختە یان PDF پاشەکەوت بکە بۆ ئاماژەپێدان لە بەشەکانت.",
  excerptHint: "تا ٢٥ وشە لەم پوختەیە هەڵبژێرە یان بیلکێنە.", savePassage: "پاشەکەوتکردنی بڕگەکە", alreadySaved: "لە دەستکاریکەری بەشەکان بەردەستە",
  switchProject: "گۆڕینی پڕۆژە", newProject: "پڕۆژەی نوێ", plan: "پلان", sources: "سەرچاوەکان", evidence: "بەڵگەکان", chapters: "بەشەکان", export: "هەناردەکردن",
  planDetails: "سنوور و پرسیارەکان و پلانی بەشەکان", criteria: "پێوەرەکانی پێداچوونەوە و داواکارییەکانی بەرنامە",
  recordNotes: "تێبینییەکانی دەستگەیشتن و پشکنین", comparisons: "بەراورد و بۆشاییەکان", checks: "وردەکاریی پشکنینی ئاماژەکان",
  sourceEmpty: "پلانی توێژینەوەکە پەسەند بکە بۆ گەڕان بەدوای کتێب و وتاری زانستی.",
  evidenceEmpty: "سەرچاوەکانت هەڵبژێرە و پەسەندیان بکە بۆ پێداچوونەوە بە بەڵگەکان لێرە.",
  report: "ڕاپۆرتی بەڵگەکان", savedReport: "ڕاپۆرتی پاشەکەوتکراو", reviewHistory: "مێژووی پێداچوونەوە بە سەرچاوەکان",
  reportHint: "ئەمە ڕاپۆرتی پێداچوونەوە بە سەرچاوەکانە. بەشەکان بکەرەوە بۆ نووسین و دەستکاریی نامەکەت.",
  project: "پڕۆژەی توێژینەوە", waiting: "پڕۆژە هەڵبژێردراوەکە بکەرەوە بۆ بەردەوامبوون.",
  choose: "بڕۆ بۆ", selected: "هەڵبژێردراو",
};
const zh: typeof en = {
  unsavedWriting: "未保存的内容", recoverDraft: "此计划已无法访问。请在离开此页前复制未保存的文字。", dismissDraft: "我已复制文字",
  deletePlan: "删除已保存的计划", deleteTitle: "删除已保存的计划？", confirmDelete: "删除计划", cancelDelete: "取消",
  deleteScope: "此操作将永久删除该计划、项目证据和可编辑章节。单独保存的报告和资料仍可使用。",
  deleted: "已删除保存的计划。", unavailable: "此计划已无法访问。",
  deleteConflict: "此计划已更改。请先查看最新版本，再确认删除。", deleteBusy: "研究步骤正在进行中。请在完成后重试。",
  manuscriptSources: "为学位论文添加证据", manuscriptHint: "保存目录摘要或 PDF 中的段落，即可在编辑论文章节时引用。",
  excerptHint: "从此摘要中选择或粘贴不超过 25 个词的原文。", savePassage: "保存已审核的段落", alreadySaved: "可在章节编辑器中引用",
  switchProject: "切换项目", newProject: "新建项目", plan: "计划", sources: "来源", evidence: "证据", chapters: "章节", export: "导出",
  planDetails: "研究范围、问题和章节大纲", criteria: "筛选标准与院校要求",
  recordNotes: "获取与筛选记录", comparisons: "对比与研究空白", checks: "引文检查详情",
  sourceEmpty: "批准研究计划后即可检索图书和期刊文章。", evidenceEmpty: "选择并确认来源后，可在此审核证据。",
  report: "证据报告", savedReport: "已保存的报告", reviewHistory: "来源审核记录",
  reportHint: "此报告基于来源审核。打开“章节”即可撰写或编辑学位论文。",
  project: "研究项目", waiting: "打开所选项目以继续。", choose: "前往", selected: "已选",
};
export function workflowCopy(language: string) {
  const locale = language.toLowerCase().split(/[-_]/)[0];
  return locale === "zh" ? zh : locale === "ar" ? ar : locale === "ku" || locale === "ckb" ? ku : en;
}
