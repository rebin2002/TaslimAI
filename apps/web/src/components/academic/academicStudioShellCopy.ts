const english = {
  create: "Create",
  savedReports: "Saved reports",
  intro: "Shape your research question, review the evidence and write your dissertation one chapter at a time.",
  journey: "Research workflow",
  plan: "Define your research",
  sources: "Find books and articles",
  evidence: "Review relevant passages",
  chapters: "Write and edit",
  export: "Export",
  exportHint: "Check and download",
  scope: "Scope and search terms",
  settings: "Study and citation settings",
  discard: "Leave this chapter and discard your unsaved edits?",
  reset: "Clear the brief and notes saved on this device?",
  questionHint: "What question will your research answer?",
  keyHint: "Add the main concepts, separated by commas",
  ready: "Save a research plan to add project sources, write chapters and export your manuscript.",
  backToPlan: "Go to plan",
  notebook: "Notebook on this device",
};

type ShellCopy = typeof english;

const translations: Record<string, ShellCopy> = {
  en: english,
  ar: {
    create: "إنشاء", savedReports: "التقارير المحفوظة", intro: "حدّد سؤال بحثك، وراجع الأدلة، واكتب رسالتك فصلاً تلو الآخر.",
    journey: "خطوات البحث", plan: "حدّد موضوع البحث", sources: "ابحث عن كتب ومقالات",
    evidence: "راجع المقاطع ذات الصلة", chapters: "اكتب وحرّر", export: "تصدير", exportHint: "راجع ونزّل الملف", scope: "النطاق ومصطلحات البحث", settings: "إعدادات الدراسة والتوثيق",
    discard: "هل تريد مغادرة الفصل والتخلي عن التعديلات غير المحفوظة؟", reset: "هل تريد مسح الموجز والملاحظات المحفوظة على هذا الجهاز؟",
    questionHint: "عن أي سؤال سيجيب بحثك؟", keyHint: "أضف المفاهيم الأساسية وافصل بينها بفواصل", ready: "احفظ خطة بحث لإضافة مصادر المشروع وكتابة فصول رسالتك وتصديرها.", backToPlan: "انتقل إلى الخطة", notebook: "دفتر ملاحظات هذا الجهاز",
  },
  ku: {
    create: "دروستکردن", savedReports: "ڕاپۆرتە پاشەکەوتکراوەکان", intro: "پرسیاری توێژینەوەکەت دابڕێژە، بەڵگەکان بپێداچۆرەوە و نامەکەت بەش بە بەش بنووسە.",
    journey: "هەنگاوەکانی توێژینەوە", plan: "توێژینەوەکەت دیاری بکە", sources: "کتێب و وتار بدۆزەوە",
    evidence: "پێداچوونەوە بە دەقە پەیوەندیدارەکان", chapters: "بنووسە و دەستکاری بکە", export: "هەناردەکردن", exportHint: "بپشکنە و دایبگرە", scope: "مەودا و وشەکانی گەڕان", settings: "ڕێکخستنەکانی خوێندن و ئاماژەدان",
    discard: "بەشەکە جێ دەهێڵیت و دەستکارییە پاشەکەوتنەکراوەکان لادەبەیت؟", reset: "پوختە و تێبینییە پاشەکەوتکراوەکانی ئەم ئامێرە بسڕیتەوە؟",
    questionHint: "توێژینەوەکەت وەڵامی چ پرسیارێک دەداتەوە؟", keyHint: "چەمکە سەرەکییەکان بە کۆما لێک جیا بکەوە", ready: "پلانێک پاشەکەوت بکە بۆ زیادکردنی سەرچاوە، نووسینی بەشەکان و هەناردەکردنی نامەکەت.", backToPlan: "بڕۆ بۆ پلان", notebook: "دەفتەری تێبینی ئەم ئامێرە",
  },
  zh: {
    create: "创作", savedReports: "已保存的报告", intro: "确定研究问题，审阅证据，逐章撰写学位论文。",
    journey: "研究流程", plan: "确定研究计划", sources: "查找书籍和文章", evidence: "审阅相关段落", chapters: "撰写与编辑",
    export: "导出", exportHint: "检查并下载", scope: "范围和检索词", settings: "研究与引用设置",
    discard: "离开本章并放弃未保存的修改？", reset: "清除此设备上保存的研究概要和笔记？",
    questionHint: "你的研究将回答什么问题？", keyHint: "输入主要概念，用逗号分隔", ready: "保存研究计划，即可添加项目来源、撰写章节和导出论文。", backToPlan: "前往计划", notebook: "本机笔记本",
  },
};

export function academicStudioShellCopy(locale: string) {
  return translations[locale] ?? english;
}
