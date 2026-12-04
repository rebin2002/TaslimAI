const en = {
  title: "Prepaid provider statements", account: "Provider billing account", noAccounts: "No provider billing accounts are available.",
  loading: "Loading statements…", empty: "No statements recorded for this account.", error: "Could not load this information.",
  forbidden: "Finance access is required.", retry: "Refresh", add: "Record statement", correct: "Correct statement",
  cancel: "Cancel", save: "Save statement", reason: "Reason for correction", statementReference: "Statement identifier",
  periodStart: "Period start (UTC)", periodEnd: "Period end (UTC)", evidenceReference: "Supplier statement evidence reference",
  topUpEvidenceReference: "Payment evidence for cash top-ups", openingUsd: "Opening balance", cashTopUpsUsd: "Cash top-ups",
  creditsUsd: "Noncash credits", usageUsd: "Supplier-reported usage", otherDebitsUsd: "Other debits, refunds or expiries",
  closingUsd: "Reported closing balance", expected: "Calculated closing balance", variance: "Reported less calculated",
  carry: "Opening less previous closing", matched: "Balances match", review: "Review difference", newer: "Newer", older: "Older",
  conflict: "The identifier, dates, or revision conflict with a saved statement. Refresh and check the original.",
  invalid: "Check the dates, amounts and evidence references. Cash top-ups require payment evidence.",
  failed: "The save could not be confirmed. Refresh before retrying.", basis: "Enter the supplier's USD statement totals. Cash top-ups require a payment reference.",
};
type Copy = Record<keyof typeof en, string>;
const ar: Copy = {
  title: "كشوف أرصدة المزوّدين المدفوعة مقدماً", account: "حساب الفوترة لدى المزوّد", noAccounts: "لا توجد حسابات فوترة متاحة.",
  loading: "جارٍ تحميل الكشوف…", empty: "لم تُسجّل كشوف لهذا الحساب.", error: "تعذّر تحميل المعلومات.", forbidden: "يتطلب الوصول صلاحية المالية.",
  retry: "تحديث", add: "تسجيل كشف", correct: "تصحيح الكشف", cancel: "إلغاء", save: "حفظ الكشف", reason: "سبب التصحيح",
  statementReference: "رقم الكشف", periodStart: "بداية الفترة (UTC)", periodEnd: "نهاية الفترة (UTC)", evidenceReference: "مرجع مستند كشف المزوّد",
  topUpEvidenceReference: "مرجع إثبات الدفع لشحن الرصيد", openingUsd: "الرصيد الافتتاحي", cashTopUpsUsd: "شحنات الرصيد المدفوعة",
  creditsUsd: "إضافات رصيد غير نقدية", usageUsd: "الاستخدام وفقاً للمزوّد", otherDebitsUsd: "خصومات أخرى أو مبالغ مستردة أو أرصدة منتهية",
  closingUsd: "الرصيد الختامي وفقاً للكشف", expected: "الرصيد الختامي المحسوب", variance: "الرصيد المبيّن ناقص المحسوب",
  carry: "الرصيد الافتتاحي ناقص الرصيد الختامي السابق", matched: "الأرصدة متطابقة", review: "مراجعة الفرق", newer: "الأحدث", older: "الأقدم",
  conflict: "يتعارض الرقم أو الفترة أو الإصدار مع كشف محفوظ. حدّث الصفحة وراجع الكشف الأصلي.", invalid: "تحقّق من التواريخ والمبالغ ومراجع الإثبات. يتطلب الشحن مرجع دفع.",
  failed: "تعذّر تأكيد الحفظ. حدّث الصفحة قبل المحاولة مجدداً.", basis: "أدخل إجماليات كشف المزوّد بالدولار الأمريكي. يتطلب شحن الرصيد مرجع إثبات الدفع.",
};
const ckb: Copy = {
  title: "کەشفی باڵانسی پێش‌پارەی دابینکەران", account: "هەژماری پسوولەی دابینکەر", noAccounts: "هیچ هەژمارێکی دابینکەر بەردەست نییە.",
  loading: "کەشفەکان باردەکرێن…", empty: "هیچ کەشفێک بۆ ئەم هەژمارە تۆمار نەکراوە.", error: "بارکردنی زانیارییەکان سەرکەوتوو نەبوو.",
  forbidden: "مۆڵەتی دارایی پێویستە.", retry: "نوێکردنەوە", add: "تۆمارکردنی کەشف", correct: "ڕاستکردنەوەی کەشف", cancel: "پاشگەزبوونەوە",
  save: "پاشەکەوتکردنی کەشف", reason: "هۆکاری ڕاستکردنەوە", statementReference: "ژمارەی کەشف", periodStart: "سەرەتای ماوە (UTC)", periodEnd: "کۆتایی ماوە (UTC)",
  evidenceReference: "سەرچاوەی بەڵگەی کەشفی دابینکەر", topUpEvidenceReference: "بەڵگەی پارەدان بۆ زیادکردنی باڵانس", openingUsd: "باڵانسی سەرەتا",
  cashTopUpsUsd: "زیادکردنی باڵانس بە پارە", creditsUsd: "باڵانسی زیادکراوی نانەخت", usageUsd: "بەکارهێنان بەپێی کەشفی دابینکەر",
  otherDebitsUsd: "کەمکردنەوە، گەڕاندنەوە یان بەسەرچوونی باڵانس", closingUsd: "باڵانسی کۆتایی لە کەشفدا", expected: "باڵانسی کۆتایی حیسابکراو",
  variance: "باڵانسی کەشف کەم باڵانسی حیسابکراو", carry: "باڵانسی سەرەتا کەم باڵانسی کۆتایی پێشوو", matched: "باڵانسەکان یەکسانن", review: "پێداچوونەوە بە جیاوازی",
  newer: "نوێتر", older: "کۆنتر", conflict: "ژمارە، بەروار یان وەشان لەگەڵ کەشفێکی تۆمارکراو ناکۆکە. نوێ بکەرەوە و کەشفی سەرەکی بپشکنە.",
  invalid: "بەروار، بڕ و بەڵگەکان بپشکنە. زیادکردنی باڵانس بەڵگەی پارەدانی دەوێت.", failed: "پاشەکەوتکردن پشتڕاست نەکرایەوە. پێش دووبارەکردنەوە نوێی بکەرەوە.",
  basis: "کۆی بڕەکانی کەشفی دابینکەر بە دۆلاری ئەمریکی بنووسە. بۆ زیادکردنی باڵانس بەڵگەی پارەدان پێویستە.",
};
const zh: Copy = {
  title: "供应商预付账户对账单", account: "供应商账单账户", noAccounts: "暂无可用的供应商账单账户。", loading: "正在加载对账单…",
  empty: "此账户暂无对账单。", error: "无法加载此信息。", forbidden: "需要财务访问权限。", retry: "刷新", add: "录入对账单", correct: "更正对账单",
  cancel: "取消", save: "保存对账单", reason: "更正原因", statementReference: "对账单编号", periodStart: "起始日期（UTC）", periodEnd: "结束日期（UTC）",
  evidenceReference: "供应商对账凭据编号", topUpEvidenceReference: "充值付款凭据编号", openingUsd: "期初余额", cashTopUpsUsd: "已付款充值", creditsUsd: "非现金入账",
  usageUsd: "供应商报告的用量费用", otherDebitsUsd: "其他扣款、退款或到期余额", closingUsd: "账单期末余额", expected: "计算期末余额", variance: "账单余额减计算余额",
  carry: "期初余额减上期末余额", matched: "余额一致", review: "需核对差额", newer: "较新", older: "较早",
  conflict: "编号、期间或版本与已保存对账单冲突。请刷新并核对原始记录。", invalid: "请检查日期、金额和凭据编号。现金充值需要付款凭据。",
  failed: "未能确认保存结果。请刷新后再试。", basis: "请按美元录入供应商对账单汇总金额。现金充值须填写付款凭据编号。",
};
export function walletCopy(languagePackId: string): Copy {
  if (languagePackId === "ar") return ar;
  if (languagePackId === "ckb" || languagePackId === "ku") return ckb;
  if (languagePackId === "zh-CN") return zh;
  return en;
}
