import type { Locale } from "./i18n";

const labels = {
  "playSample": {
    "zh-CN": "播放示例",
    "en": "Play sample",
    "ar": "تشغيل العينة",
    "ku": "لێدانی نموونە"
  },
  "stopSample": {
    "zh-CN": "停止播放",
    "en": "Stop sample",
    "ar": "إيقاف العينة",
    "ku": "وەستاندنی نموونە"
  },
  "sampleFailed": {
    "zh-CN": "示例播放失败，请重试。",
    "en": "The sample could not play. Try again.",
    "ar": "تعذّر تشغيل العينة. حاول مرة أخرى.",
    "ku": "نموونەکە لێ نەدرا. دووبارە هەوڵ بدەوە."
  },
  "privateVoice": {
    "zh-CN": "私人音色",
    "en": "Private voice",
    "ar": "صوت خاص",
    "ku": "دەنگی تایبەت"
  },
  "stockVoices": {
    "zh-CN": "预设音色",
    "en": "Preset voices",
    "ar": "الأصوات الجاهزة",
    "ku": "دەنگە ئامادەکان"
  },
  "myVoices": {
    "zh-CN": "我的私人音色",
    "en": "My private voices",
    "ar": "أصواتي الخاصة",
    "ku": "دەنگە تایبەتەکانم"
  },
  "voiceFailed": {
    "zh-CN": "创建失败",
    "en": "Creation failed",
    "ar": "تعذّر الإنشاء",
    "ku": "دروستکردن سەرکەوتوو نەبوو"
  },
  "processingVoice": {
    "zh-CN": "准备中",
    "en": "Preparing",
    "ar": "قيد التجهيز",
    "ku": "لە ئامادەکردندایە"
  },
  "processingHint": {
    "zh-CN": "正在准备私人音色，就绪后将显示在我的私人音色中。",
    "en": "Preparing your private voice. It will appear in My private voices when ready.",
    "ar": "يجري تجهيز صوتك. سيظهر في «أصواتي الخاصة» عندما يصبح جاهزاً.",
    "ku": "دەنگە تایبەتەکەت ئامادە دەکرێت و لە دەنگە تایبەتەکانم دەردەکەوێت."
  },
  "addVoice": {
    "zh-CN": "添加私人音色",
    "en": "Add private voice",
    "ar": "إضافة صوت خاص",
    "ku": "زیادکردنی دەنگی تایبەت"
  },
  "voiceName": {
    "zh-CN": "音色名称",
    "en": "Voice name",
    "ar": "اسم الصوت",
    "ku": "ناوی دەنگ"
  },
  "recordingHelp": {
    "zh-CN": "上传 MP3 或录制 10 至 90 秒的清晰语音。仅你的账户可使用此音色。",
    "en": "Upload an MP3 or record 10–90 seconds of clear speech. Only your account can cast this voice.",
    "ar": "ارفع ملف MP3 أو سجّل كلاماً واضحاً لمدة 10 إلى 90 ثانية. استخدام الصوت متاح لحسابك فقط.",
    "ku": "فایلێکی MP3 هەڵبگرە یان ١٠ تا ٩٠ چرکە قسەی ڕوون تۆمار بکە. تەنها هەژمارەکەت دەتوانێت ئەم دەنگە بەکاربهێنێت."
  },
  "uploadVoice": {
    "zh-CN": "上传录音",
    "en": "Upload recording",
    "ar": "رفع تسجيل",
    "ku": "بارکردنی تۆمار"
  },
  "recordVoice": {
    "zh-CN": "使用麦克风录制",
    "en": "Record with microphone",
    "ar": "التسجيل بالميكروفون",
    "ku": "تۆمارکردن بە مایکرۆفۆن"
  },
  "stopRecording": {
    "zh-CN": "停止录音",
    "en": "Stop recording",
    "ar": "إيقاف التسجيل",
    "ku": "وەستاندنی تۆمار"
  },
  "recording": {
    "zh-CN": "录音中…",
    "en": "Recording…",
    "ar": "جارٍ التسجيل…",
    "ku": "تۆمار دەکرێت…"
  },
  "yourSample": {
    "zh-CN": "你的语音样本",
    "en": "Your voice sample",
    "ar": "عيّنة صوتك",
    "ku": "نموونەی دەنگەکەت"
  },
  "voiceConsent": {
    "zh-CN": "我拥有此声音或已获说话者授权，可将此录音提供给外部语音服务以创建私人音色。",
    "en": "I own this voice or have the speaker’s permission to share this recording with an external voice service to create a private voice.",
    "ar": "هذا صوتي أو لدي إذن المتحدث لمشاركة التسجيل مع خدمة صوتية خارجية لإنشاء صوت خاص.",
    "ku": "ئەم دەنگە هی منە یان مۆڵەتی قسەکەرم هەیە بۆ ناردنی تۆمارەکە بۆ خزمەتگوزارییەکی دەرەکیی دەنگ بۆ دروستکردنی دەنگێکی تایبەت."
  },
  "voicePrice": {
    "zh-CN": "查看创建费用",
    "en": "Review creation price",
    "ar": "عرض تكلفة إنشاء الصوت",
    "ku": "بینینی نرخی دروستکردن"
  },
  "confirmVoice": {
    "zh-CN": "确认并创建音色",
    "en": "Confirm and create voice",
    "ar": "تأكيد وإنشاء الصوت",
    "ku": "پشتڕاستکردنەوە و دروستکردنی دەنگ"
  },
  "invalidRecording": {
    "zh-CN": "请选择可播放的录音，语音时长 10 至 90 秒，文件不超过 32 MB。",
    "en": "Choose a playable recording with 10–90 seconds of speech, up to 32 MB.",
    "ar": "اختر تسجيلاً قابلاً للتشغيل مدته 10 إلى 90 ثانية وحجمه حتى 32 ميغابايت.",
    "ku": "تۆمارێکی ١٠ تا ٩٠ چرکە هەڵبژێرە، تا ٣٢ مێگابایت."
  },
  "microphoneError": {
    "zh-CN": "麦克风不可用。请允许使用麦克风或上传音频文件。",
    "en": "Microphone unavailable. Allow microphone access or upload an audio file.",
    "ar": "تعذّر استخدام الميكروفون. اسمح بالوصول إليه أو ارفع ملفاً صوتياً.",
    "ku": "مایکرۆفۆن بەردەست نییە. مۆڵەت بدە یان فایلێکی دەنگی هەڵبگرە."
  },
  "castVoice": {
    "zh-CN": "角色音色",
    "en": "Character voice",
    "ar": "صوت الشخصية",
    "ku": "دەنگی کارەکتەر"
  },
  "pick": {
    "zh-CN": "选择音色",
    "en": "Choose a voice",
    "ar": "اختر صوتاً",
    "ku": "دەنگێک هەڵبژێرە"
  },
  "catalogDown": {
    "zh-CN": "音色目录不可用。",
    "en": "Voice catalog unavailable.",
    "ar": "قائمة الأصوات غير متاحة.",
    "ku": "لیستی دەنگەکان بەردەست نییە."
  },
  "castHelp": {
    "zh-CN": "此影片中新生成的该角色台词将使用此音色。",
    "en": "New dialogue takes across this movie use this voice.",
    "ar": "تستخدم تسجيلات الشخصية الجديدة هذا الصوت في جميع المشاهد.",
    "ku": "هەموو تۆمارە نوێکانی ئەم کارەکتەرە لە فیلمەکەدا بەم دەنگە دەبن."
  },
  "room": {
    "zh-CN": "角色对白",
    "en": "Character dialogue",
    "ar": "حوار الشخصيات",
    "ku": "دیالۆگی کارەکتەرەکان"
  },
  "scene": {
    "zh-CN": "场景",
    "en": "Scene",
    "ar": "المشهد",
    "ku": "دیمەن"
  },
  "shot": {
    "zh-CN": "镜头",
    "en": "Shot",
    "ar": "اللقطة",
    "ku": "گرتە"
  },
  "panel": {
    "zh-CN": "对白与配音",
    "en": "Dialogue & voice",
    "ar": "الحوار والصوت",
    "ku": "دیالۆگ و دەنگ"
  },
  "scripted": {
    "zh-CN": "已写入剧本",
    "en": "Scripted",
    "ar": "يوجد نص",
    "ku": "دەقی هەیە"
  },
  "instructions": {
    "zh-CN": "先为角色分配音色，再逐句录制。选用的录音将随镜头一起导出。",
    "en": "Cast a character once, then record each spoken line. Selected takes follow their shots into the master export.",
    "ar": "اختر صوت الشخصية مرة واحدة، ثم سجّل جملها. تُضمَّن التسجيلات المختارة مع لقطاتها عند تصدير الفيلم.",
    "ku": "جارێک دەنگی کارەکتەر هەڵبژێرە، دواتر هەر ڕستەیەک تۆمار بکە. تۆمارە هەڵبژێردراوەکان لەگەڵ گرتەکانیان دەچنە فیلمەکە."
  },
  "speaker": {
    "zh-CN": "说话者",
    "en": "Speaker",
    "ar": "المتحدث",
    "ku": "قسەکەر"
  },
  "chooseActor": {
    "zh-CN": "选择角色",
    "en": "Choose a cast member",
    "ar": "اختر شخصية",
    "ku": "کارەکتەرێک هەڵبژێرە"
  },
  "language": {
    "zh-CN": "口语语言",
    "en": "Spoken language",
    "ar": "لغة الحوار",
    "ku": "زمانی قسەکردن"
  },
  "words": {
    "zh-CN": "台词原文",
    "en": "Spoken words",
    "ar": "النص المنطوق",
    "ku": "دەقی قسە"
  },
  "notes": {
    "zh-CN": "表达提示",
    "en": "Delivery notes",
    "ar": "ملاحظات الأداء",
    "ku": "تێبینییەکانی ئەدا"
  },
  "start": {
    "zh-CN": "镜头内开始时间（秒）",
    "en": "Start in shot (s)",
    "ar": "البداية ضمن اللقطة (ث)",
    "ku": "سەرەتا لە گرتەدا (چرکە)"
  },
  "end": {
    "zh-CN": "镜头内结束时间（秒）",
    "en": "End in shot (s)",
    "ar": "النهاية ضمن اللقطة (ث)",
    "ku": "کۆتایی لە گرتەدا (چرکە)"
  },
  "save": {
    "zh-CN": "保存台词",
    "en": "Save dialogue line",
    "ar": "حفظ جملة الحوار",
    "ku": "پاشەکەوتکردنی ڕستە"
  },
  "loading": {
    "zh-CN": "正在加载对白…",
    "en": "Loading dialogue…",
    "ar": "جارٍ تحميل الحوار…",
    "ku": "دیالۆگ بار دەکرێت…"
  },
  "approve": {
    "zh-CN": "批准录音",
    "en": "Approve voice take",
    "ar": "اعتماد التسجيل",
    "ku": "پەسەندکردنی تۆمار"
  },
  "select": {
    "zh-CN": "选用于影片",
    "en": "Select for movie",
    "ar": "اختيار للفيلم",
    "ku": "هەڵبژاردن بۆ فیلم"
  },
  "missing": {
    "zh-CN": "请先在角色设置中选择该角色的音色，再录制台词。",
    "en": "Choose this character’s voice in Cast to record the line.",
    "ar": "اختر صوت الشخصية في قسم الشخصيات لتسجيل الجملة.",
    "ku": "بۆ تۆمارکردنی ڕستەکە لە بەشی کارەکتەرەکان دەنگێک هەڵبژێرە."
  },
  "down": {
    "zh-CN": "语音生成暂不可用。",
    "en": "Voice generation is unavailable.",
    "ar": "توليد الصوت غير متاح.",
    "ku": "بەرهەمهێنانی دەنگ بەردەست نییە."
  },
  "confirm": {
    "zh-CN": "确认配音预估费用",
    "en": "Confirm voice estimate",
    "ar": "تأكيد التكلفة التقديرية للصوت",
    "ku": "پشتڕاستکردنەوەی تێچووی خەمڵێنراوی دەنگ"
  },
  "cancel": {
    "zh-CN": "取消",
    "en": "Cancel",
    "ar": "إلغاء",
    "ku": "هەڵوەشاندنەوە"
  },
  "price": {
    "zh-CN": "试录对白 · 查看费用",
    "en": "Test dialogue · Check price",
    "ar": "تجربة الحوار · عرض السعر",
    "ku": "تاقیکردنەوەی دیالۆگ · بینینی نرخ"
  },
  "voiceOnly": {
    "zh-CN": "确认后仅录制这句台词并收取录音费，不会生成视频。",
    "en": "Confirm to pay for this line and hear the recording. This will not generate a video.",
    "ar": "أكّد لدفع تكلفة تسجيل هذه الجملة والاستماع إليها. لن يتم إنشاء فيديو.",
    "ku": "پشتڕاستی بکەرەوە بۆ دانی تێچووی ئەم دێڕە و گوێگرتن لە تۆمارەکە. ڤیدیۆ دروست ناکرێت."
  },
  "noPrice": {
    "zh-CN": "此句暂无配音报价。",
    "en": "Voice generation has no available price for this line.",
    "ar": "تعذّر تسعير هذه الجملة.",
    "ku": "نرخی ئەم ڕستەیە بەردەست نییە."
  },
  "loadError": {
    "zh-CN": "无法加载对白。",
    "en": "Could not load dialogue.",
    "ar": "تعذّر تحميل الحوار.",
    "ku": "دیالۆگ بار نەکرا."
  },
  "failed": {
    "zh-CN": "对白操作失败。",
    "en": "The dialogue action failed.",
    "ar": "تعذّر تنفيذ إجراء الحوار.",
    "ku": "کارەکە سەرکەوتوو نەبوو."
  },
  "export": {
    "zh-CN": "包含已选配音",
    "en": "Include selected dialogue takes",
    "ar": "تضمين تسجيلات الحوار المختارة",
    "ku": "زیادکردنی تۆمارە هەڵبژێردراوەکان"
  },
  "picture": {
    "zh-CN": "此镜头使用独立对白音轨。",
    "en": "This shot uses a separate dialogue track.",
    "ar": "لهذه اللقطة مسار حوار منفصل.",
    "ku": "ئەم گرتەیە تراکێکی جیاوازی دیالۆگی هەیە."
  },
  "preview": {
    "zh-CN": "预览画面与所选配音",
    "en": "Preview picture with selected voices",
    "ar": "معاينة الصورة مع الأصوات المختارة",
    "ku": "پێشبینینی گرتە لەگەڵ دەنگە هەڵبژێردراوەکان"
  },
  "retry": {
    "zh-CN": "重新加载对白",
    "en": "Reload dialogue",
    "ar": "إعادة تحميل الحوار",
    "ku": "دووبارە بارکردنی دیالۆگ"
  },
  "playVoicedPreview": {
    "zh-CN": "播放画面和对白",
    "en": "Play with dialogue",
    "ar": "تشغيل مع الحوار",
    "ku": "لێدان لەگەڵ دیالۆگ"
  },
  "pausePreview": {
    "zh-CN": "暂停预览",
    "en": "Pause preview",
    "ar": "إيقاف المعاينة مؤقتًا",
    "ku": "ڕاگرتنی پێشبینین"
  },
  "mutePreview": {
    "zh-CN": "静音",
    "en": "Mute preview",
    "ar": "كتم صوت المعاينة",
    "ku": "بێدەنگکردنی پێشبینین"
  },
  "unmutePreview": {
    "zh-CN": "取消静音",
    "en": "Unmute preview",
    "ar": "إلغاء كتم صوت المعاينة",
    "ku": "چالاککردنی دەنگی پێشبینین"
  },
  "preparingAudio": {
    "zh-CN": "正在加载已选配音…",
    "en": "Loading selected voices…",
    "ar": "جارٍ تحميل الأصوات المختارة…",
    "ku": "دەنگە هەڵبژێردراوەکان بار دەکرێن…"
  },
  "retryAudio": {
    "zh-CN": "重新加载配音",
    "en": "Retry loading voices",
    "ar": "إعادة تحميل الأصوات",
    "ku": "دووبارە بارکردنی دەنگەکان"
  },
  "audioLoadError": {
    "zh-CN": "无法加载所选录音。请重试以播放画面和对白。",
    "en": "A selected voice recording could not be loaded. Retry to play the picture with dialogue.",
    "ar": "تعذّر تحميل أحد التسجيلات المختارة. أعد المحاولة لتشغيل الصورة مع الحوار.",
    "ku": "یەکێک لە تۆمارە هەڵبژێردراوەکان بار نەکرا. بۆ لێدانی وێنە لەگەڵ دیالۆگ دووبارە هەوڵ بدەوە."
  },
  "audioPlayError": {
    "zh-CN": "播放已停止。请按“播放画面和对白”同步开始播放。",
    "en": "Playback stopped. Press Play with dialogue to start the picture and voices together.",
    "ar": "توقفت المعاينة. اضغط على «تشغيل مع الحوار» لتشغيل الصورة والأصوات معًا.",
    "ku": "پێشبینین وەستا. «لێدان لەگەڵ دیالۆگ» دابگرە بۆ لێدانی وێنە و دەنگەکان پێکەوە."
  },
  "chooseLanguage": {
    "zh-CN": "选择语言",
    "en": "Choose a language",
    "ar": "اختر اللغة",
    "ku": "زمانێک هەڵبژێرە"
  }
} as const;

export function movieDialogueLabel(locale: Locale | "zh-CN", key: keyof typeof labels) { return labels[key][locale]; }
