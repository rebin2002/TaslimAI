const en = {
  title: "WhatsApp registration codes", limit: "Platform limit", used: "Attempts in the last 24 hours",
  left: "Remaining", edit: "New 24-hour limit", review: "Review change", confirm: "Confirm limit", cancel: "Cancel",
  hint: "All new accounts share this limit. Resends and failed sends count. Each attempt drops out after 24 hours.",
  cost: "This takes effect immediately. Increasing the limit can increase ARQAM charges.",
  stop: "New codes will be blocked until usage falls below the new limit.",
  paused: "Sending is disabled in the server configuration.", history: "Recent changes",
  invalid: "Enter a positive whole number up to 2,147,483,647.", saved: "Limit saved.",
  conflict: "Settings changed. Refresh to see the current limit before editing.",
  failure: "Could not verify the current limit. Refresh to try again.", refresh: "Refresh",
};
const ar: typeof en = {
  title: "رموز التسجيل عبر واتساب", limit: "حد المنصة", used: "المحاولات خلال آخر ٢٤ ساعة",
  left: "المتبقي", edit: "الحد الجديد لكل ٢٤ ساعة", review: "مراجعة التغيير", confirm: "تأكيد الحد", cancel: "إلغاء",
  hint: "تشترك جميع الحسابات الجديدة في هذا الحد. تُحسب إعادة الإرسال والمحاولات الفاشلة. تُستبعد كل محاولة بعد ٢٤ ساعة.",
  cost: "يسري التغيير فوراً. قد تؤدي زيادة الحد إلى ارتفاع رسوم ARQAM.",
  stop: "سيتوقف إرسال الرموز حتى ينخفض الاستخدام عن الحد الجديد.",
  paused: "الإرسال معطّل في إعدادات الخادم.", history: "آخر التغييرات",
  invalid: "أدخل عدداً صحيحاً موجباً لا يتجاوز 2,147,483,647.", saved: "تم حفظ الحد.",
  conflict: "تغيّرت الإعدادات. حدّث البيانات لمراجعة الحد الحالي قبل التعديل.",
  failure: "تعذّر التحقق من الحد الحالي. حدّث البيانات للمحاولة مجدداً.", refresh: "تحديث",
};
const ku: typeof en = {
  title: "کۆدەکانی تۆمارکردن بە واتساپ", limit: "سنووری پلاتفۆرم", used: "هەوڵەکان لە ٢٤ کاتژمێری ڕابردوودا",
  left: "ماوە", edit: "سنووری نوێ بۆ ٢٤ کاتژمێر", review: "پێداچوونەوە", confirm: "پشتڕاستکردنەوەی سنوور", cancel: "هەڵوەشاندنەوە",
  hint: "ئەم سنوورە بۆ هەموو هەژمارە نوێیەکانە. دووبارە ناردنەوە و هەوڵە سەرنەکەوتووەکان دەژمێردرێن. هەر هەوڵێک دوای ٢٤ کاتژمێر لە ژماردن دەردەچێت.",
  cost: "گۆڕانکارییەکە دەستبەجێ کارا دەبێت. زیادکردنی سنوور لەوانەیە تێچووی ARQAM زیاد بکات.",
  stop: "تا بەکارهێنان لە سنووری نوێ کەمتر نەبێتەوە، کۆدی نوێ نانێردرێت.",
  paused: "ناردن لە ڕێکخستنەکانی سێرڤەر ناچالاک کراوە.", history: "دوایین گۆڕانکارییەکان",
  invalid: "ژمارەیەکی تەواوی ئەرێنی تا 2,147,483,647 بنووسە.", saved: "سنوورەکە پاشەکەوت کرا.",
  conflict: "ڕێکخستنەکان گۆڕاون. پێش دەستکاریکردن داتاکان نوێ بکەرەوە.",
  failure: "نەتوانرا سنووری ئێستا بپشکنرێت. دووبارە نوێ بکەرەوە.", refresh: "نوێکردنەوە",
};
const zh: typeof en = {
  title: "WhatsApp 注册验证码", limit: "全平台限额", used: "过去 24 小时的发送尝试",
  left: "剩余额度", edit: "新的 24 小时限额", review: "核对更改", confirm: "确认限额", cancel: "取消",
  hint: "所有新账号共用此限额。重发和失败的发送均计入，每次尝试在 24 小时后自动移出统计。",
  cost: "更改立即生效。提高限额可能会增加 ARQAM 费用。",
  stop: "用量降至新限额以下之前将暂停发送新验证码。",
  paused: "服务器已禁用发送功能。", history: "最近更改",
  invalid: "请输入不超过 2,147,483,647 的正整数。", saved: "已保存限额。",
  conflict: "设置已更改。请刷新以查看当前限额后再编辑。",
  failure: "无法确认当前限额。请刷新重试。", refresh: "刷新",
};
export function signupOtpCopy(locale: string) {
  return locale === "ar" ? ar : locale === "ku" || locale === "ckb" ? ku : locale === "zh-CN" ? zh : en;
}
