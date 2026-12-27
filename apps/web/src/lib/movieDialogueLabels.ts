import type { Locale } from "./i18n";

const labels = {
  "playSample": {
    "en": "Play sample",
    "ar": "تشغيل العينة",
    "ku": "لێدانی نموونە"
  },
  "stopSample": {
    "en": "Stop sample",
    "ar": "إيقاف العينة",
    "ku": "وەستاندنی نموونە"
  },
  "sampleFailed": {
    "en": "The sample could not play. Try again.",
    "ar": "تعذّر تشغيل العينة. حاول مرة أخرى.",
    "ku": "نموونەکە لێ نەدرا. دووبارە هەوڵ بدەوە."
  },
  "privateVoice": {
    "en": "Private voice",
    "ar": "صوت خاص",
    "ku": "دەنگی تایبەت"
  },
  "stockVoices": {
    "en": "Preset voices",
    "ar": "الأصوات الجاهزة",
    "ku": "دەنگە ئامادەکان"
  },
  "myVoices": {
    "en": "My private voices",
    "ar": "أصواتي الخاصة",
    "ku": "دەنگە تایبەتەکانم"
  },
  "voiceFailed": {
    "en": "Creation failed",
    "ar": "تعذّر الإنشاء",
    "ku": "دروستکردن سەرکەوتوو نەبوو"
  },
  "processingVoice": {
    "en": "Preparing",
    "ar": "قيد التجهيز",
    "ku": "لە ئامادەکردندایە"
  },
  "processingHint": {
    "en": "Preparing your private voice. It will appear in My private voices when ready.",
    "ar": "يجري تجهيز صوتك. سيظهر في «أصواتي الخاصة» عندما يصبح جاهزاً.",
    "ku": "دەنگە تایبەتەکەت ئامادە دەکرێت و لە دەنگە تایبەتەکانم دەردەکەوێت."
  },
  "addVoice": {
    "en": "Add private voice",
    "ar": "إضافة صوت خاص",
    "ku": "زیادکردنی دەنگی تایبەت"
  },
  "voiceName": {
    "en": "Voice name",
    "ar": "اسم الصوت",
    "ku": "ناوی دەنگ"
  },
  "recordingHelp": {
    "en": "Upload an MP3 or record 10–90 seconds of clear speech. Only your account can cast this voice.",
    "ar": "ارفع ملف MP3 أو سجّل كلاماً واضحاً لمدة 10 إلى 90 ثانية. استخدام الصوت متاح لحسابك فقط.",
    "ku": "فایلێکی MP3 هەڵبگرە یان ١٠ تا ٩٠ چرکە قسەی ڕوون تۆمار بکە. تەنها هەژمارەکەت دەتوانێت ئەم دەنگە بەکاربهێنێت."
  },
  "uploadVoice": {
    "en": "Upload recording",
    "ar": "رفع تسجيل",
    "ku": "بارکردنی تۆمار"
  },
  "recordVoice": {
    "en": "Record with microphone",
    "ar": "التسجيل بالميكروفون",
    "ku": "تۆمارکردن بە مایکرۆفۆن"
  },
  "stopRecording": {
    "en": "Stop recording",
    "ar": "إيقاف التسجيل",
    "ku": "وەستاندنی تۆمار"
  },
  "recording": {
    "en": "Recording…",
    "ar": "جارٍ التسجيل…",
    "ku": "تۆمار دەکرێت…"
  },
  "yourSample": {
    "en": "Your voice sample",
    "ar": "عيّنة صوتك",
    "ku": "نموونەی دەنگەکەت"
  },
  "voiceConsent": {
    "en": "I own this voice or have the speaker’s permission to share this recording with an external voice service to create a private voice.",
    "ar": "هذا صوتي أو لدي إذن المتحدث لمشاركة التسجيل مع خدمة صوتية خارجية لإنشاء صوت خاص.",
    "ku": "ئەم دەنگە هی منە یان مۆڵەتی قسەکەرم هەیە بۆ ناردنی تۆمارەکە بۆ خزمەتگوزارییەکی دەرەکیی دەنگ بۆ دروستکردنی دەنگێکی تایبەت."
  },
  "voicePrice": {
    "en": "Review creation price",
    "ar": "عرض تكلفة إنشاء الصوت",
    "ku": "بینینی نرخی دروستکردن"
  },
  "confirmVoice": {
    "en": "Confirm and create voice",
    "ar": "تأكيد وإنشاء الصوت",
    "ku": "پشتڕاستکردنەوە و دروستکردنی دەنگ"
  },
  "invalidRecording": {
    "en": "Choose a playable recording with 10–90 seconds of speech, up to 32 MB.",
    "ar": "اختر تسجيلاً قابلاً للتشغيل مدته 10 إلى 90 ثانية وحجمه حتى 32 ميغابايت.",
    "ku": "تۆمارێکی ١٠ تا ٩٠ چرکە هەڵبژێرە، تا ٣٢ مێگابایت."
  },
  "microphoneError": {
    "en": "Microphone unavailable. Allow microphone access or upload an audio file.",
    "ar": "تعذّر استخدام الميكروفون. اسمح بالوصول إليه أو ارفع ملفاً صوتياً.",
    "ku": "مایکرۆفۆن بەردەست نییە. مۆڵەت بدە یان فایلێکی دەنگی هەڵبگرە."
  },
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
    "en": "This shot uses a separate dialogue track.",
    "ar": "لهذه اللقطة مسار حوار منفصل.",
    "ku": "ئەم گرتەیە تراکێکی جیاوازی دیالۆگی هەیە."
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
  "playVoicedPreview": {
    "en": "Play with dialogue",
    "ar": "تشغيل مع الحوار",
    "ku": "لێدان لەگەڵ دیالۆگ"
  },
  "pausePreview": {
    "en": "Pause preview",
    "ar": "إيقاف المعاينة مؤقتًا",
    "ku": "ڕاگرتنی پێشبینین"
  },
  "mutePreview": {
    "en": "Mute preview",
    "ar": "كتم صوت المعاينة",
    "ku": "بێدەنگکردنی پێشبینین"
  },
  "unmutePreview": {
    "en": "Unmute preview",
    "ar": "إلغاء كتم صوت المعاينة",
    "ku": "چالاککردنی دەنگی پێشبینین"
  },
  "preparingAudio": {
    "en": "Loading selected voices…",
    "ar": "جارٍ تحميل الأصوات المختارة…",
    "ku": "دەنگە هەڵبژێردراوەکان بار دەکرێن…"
  },
  "retryAudio": {
    "en": "Retry loading voices",
    "ar": "إعادة تحميل الأصوات",
    "ku": "دووبارە بارکردنی دەنگەکان"
  },
  "audioLoadError": {
    "en": "A selected voice recording could not be loaded. Retry to play the picture with dialogue.",
    "ar": "تعذّر تحميل أحد التسجيلات المختارة. أعد المحاولة لتشغيل الصورة مع الحوار.",
    "ku": "یەکێک لە تۆمارە هەڵبژێردراوەکان بار نەکرا. بۆ لێدانی وێنە لەگەڵ دیالۆگ دووبارە هەوڵ بدەوە."
  },
  "audioPlayError": {
    "en": "Playback stopped. Press Play with dialogue to start the picture and voices together.",
    "ar": "توقفت المعاينة. اضغط على «تشغيل مع الحوار» لتشغيل الصورة والأصوات معًا.",
    "ku": "پێشبینین وەستا. «لێدان لەگەڵ دیالۆگ» دابگرە بۆ لێدانی وێنە و دەنگەکان پێکەوە."
  },
  "chooseLanguage": {
    "en": "Choose a language",
    "ar": "اختر اللغة",
    "ku": "زمانێک هەڵبژێرە"
  }
} as const;

export function movieDialogueLabel(locale: Locale, key: keyof typeof labels) { return labels[key][locale]; }
