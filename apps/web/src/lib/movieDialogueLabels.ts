import type { Locale } from "./i18n";

const labels = {
  "castVoice": {
    "en": "Character voice",
    "ar": "صوت الشخصية",
    "ku": "دەنگی کارەکتەر"
  },
  "pick": {
    "en": "Choose a voice",
    "ar": "اختر صوتاً",
    "ku": "دەنگێک هەڵبژێرە"
  },
  "catalogDown": {
    "en": "Voice catalog unavailable.",
    "ar": "قائمة الأصوات غير متاحة.",
    "ku": "لیستی دەنگەکان بەردەست نییە."
  },
  "castHelp": {
    "en": "New dialogue takes across this movie use this voice.",
    "ar": "تستخدم تسجيلات الشخصية الجديدة هذا الصوت في جميع المشاهد.",
    "ku": "هەموو تۆمارە نوێکانی ئەم کارەکتەرە لە فیلمەکەدا بەم دەنگە دەبن."
  },
  "room": {
    "en": "Character dialogue",
    "ar": "حوار الشخصيات",
    "ku": "دیالۆگی کارەکتەرەکان"
  },
  "scene": {
    "en": "Scene",
    "ar": "المشهد",
    "ku": "دیمەن"
  },
  "shot": {
    "en": "Shot",
    "ar": "اللقطة",
    "ku": "گرتە"
  },
  "panel": {
    "en": "Dialogue & voice",
    "ar": "الحوار والصوت",
    "ku": "دیالۆگ و دەنگ"
  },
  "scripted": {
    "en": "Scripted",
    "ar": "يوجد نص",
    "ku": "دەقی هەیە"
  },
  "instructions": {
    "en": "Cast a character once, then record each spoken line. Selected takes follow their shots into the master export.",
    "ar": "اختر صوت الشخصية مرة واحدة، ثم سجّل جملها. تُضمَّن التسجيلات المختارة مع لقطاتها عند تصدير الفيلم.",
    "ku": "جارێک دەنگی کارەکتەر هەڵبژێرە، دواتر هەر ڕستەیەک تۆمار بکە. تۆمارە هەڵبژێردراوەکان لەگەڵ گرتەکانیان دەچنە فیلمەکە."
  },
  "speaker": {
    "en": "Speaker",
    "ar": "المتحدث",
    "ku": "قسەکەر"
  },
  "chooseActor": {
    "en": "Choose a cast member",
    "ar": "اختر شخصية",
    "ku": "کارەکتەرێک هەڵبژێرە"
  },
  "language": {
    "en": "Spoken language",
    "ar": "لغة الحوار",
    "ku": "زمانی قسەکردن"
  },
  "words": {
    "en": "Spoken words",
    "ar": "النص المنطوق",
    "ku": "دەقی قسە"
  },
  "notes": {
    "en": "Delivery notes",
    "ar": "ملاحظات الأداء",
    "ku": "تێبینییەکانی ئەدا"
  },
  "start": {
    "en": "Start in shot (s)",
    "ar": "البداية ضمن اللقطة (ث)",
    "ku": "سەرەتا لە گرتەدا (چرکە)"
  },
  "end": {
    "en": "End in shot (s)",
    "ar": "النهاية ضمن اللقطة (ث)",
    "ku": "کۆتایی لە گرتەدا (چرکە)"
  },
  "save": {
    "en": "Save dialogue line",
    "ar": "حفظ جملة الحوار",
    "ku": "پاشەکەوتکردنی ڕستە"
  },
  "loading": {
    "en": "Loading dialogue…",
    "ar": "جارٍ تحميل الحوار…",
    "ku": "دیالۆگ بار دەکرێت…"
  },
  "approve": {
    "en": "Approve voice take",
    "ar": "اعتماد التسجيل",
    "ku": "پەسەندکردنی تۆمار"
  },
  "select": {
    "en": "Select for movie",
    "ar": "اختيار للفيلم",
    "ku": "هەڵبژاردن بۆ فیلم"
  },
  "missing": {
    "en": "Choose this character’s voice in Cast to record the line.",
    "ar": "اختر صوت الشخصية في قسم الشخصيات لتسجيل الجملة.",
    "ku": "بۆ تۆمارکردنی ڕستەکە لە بەشی کارەکتەرەکان دەنگێک هەڵبژێرە."
  },
  "down": {
    "en": "Voice generation is unavailable.",
    "ar": "توليد الصوت غير متاح.",
    "ku": "بەرهەمهێنانی دەنگ بەردەست نییە."
  },
  "confirm": {
    "en": "Confirm voice estimate",
    "ar": "تأكيد التكلفة التقديرية للصوت",
    "ku": "پشتڕاستکردنەوەی تێچووی خەمڵێنراوی دەنگ"
  },
  "cancel": {
    "en": "Cancel",
    "ar": "إلغاء",
    "ku": "هەڵوەشاندنەوە"
  },
  "price": {
    "en": "Price a voice take",
    "ar": "عرض تكلفة تسجيل الجملة",
    "ku": "پیشاندانی تێچووی تۆمار"
  },
  "noPrice": {
    "en": "Voice generation has no available price for this line.",
    "ar": "تعذّر تسعير هذه الجملة.",
    "ku": "نرخی ئەم ڕستەیە بەردەست نییە."
  },
  "loadError": {
    "en": "Could not load dialogue.",
    "ar": "تعذّر تحميل الحوار.",
    "ku": "دیالۆگ بار نەکرا."
  },
  "failed": {
    "en": "The dialogue action failed.",
    "ar": "تعذّر تنفيذ إجراء الحوار.",
    "ku": "کارەکە سەرکەوتوو نەبوو."
  },
  "export": {
    "en": "Include selected dialogue takes",
    "ar": "تضمين تسجيلات الحوار المختارة",
    "ku": "زیادکردنی تۆمارە هەڵبژێردراوەکان"
  },
  "picture": {
    "en": "This picture pass has a separate dialogue track. Open Dialogue & voice to record and review the scripted lines.",
    "ar": "لهذه اللقطة مسار حوار منفصل. افتح الحوار والصوت لتسجيل الجمل ومراجعتها.",
    "ku": "ئەم گرتەیە تراکێکی جیاوازی دیالۆگی هەیە. بەشی دیالۆگ و دەنگ بکەرەوە بۆ تۆمار و پێداچوونەوە."
  },
  "preview": {
    "en": "Preview picture with selected voices",
    "ar": "معاينة الصورة مع الأصوات المختارة",
    "ku": "پێشبینینی گرتە لەگەڵ دەنگە هەڵبژێردراوەکان"
  },
  "retry": {
    "en": "Reload dialogue",
    "ar": "إعادة تحميل الحوار",
    "ku": "دووبارە بارکردنی دیالۆگ"
  },
  "audioPlayError": {
    "en": "The browser could not play a voice track. Use the audio player below to review it.",
    "ar": "تعذّر تشغيل أحد مسارات الصوت. استمع إليه في مشغّل الصوت أدناه.",
    "ku": "وێبگەڕەکە نەیتوانی تراکێکی دەنگ لێ بدات. خوارەوە گوێی لێ بگرە."
  },
  "chooseLanguage": {
    "en": "Choose a language",
    "ar": "اختر اللغة",
    "ku": "زمانێک هەڵبژێرە"
  }
} as const;

export function movieDialogueLabel(locale: Locale, key: keyof typeof labels) { return labels[key][locale]; }
