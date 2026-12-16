const en = {
  phone: "Mobile number with country code", code: "6-digit verification code",
  send: "Send code via WhatsApp", resend: "Send another code", wait: "Resend in",
  hint: "One mobile number can be used for one Free account.",
  sent: "If this number is eligible, the code will arrive shortly. It expires in five minutes. Already registered? Sign in instead.",
  invalid: "Enter a valid mobile number starting with + and your country code.",
  rejected: "Check the code or request a new one. If you already have an account, sign in.",
  limited: "Too many attempts. Wait before requesting a new code.",
  unavailable: "Phone verification is temporarily unavailable. Please try again later.",
};
const ar: typeof en = {
  phone: "رقم الهاتف مع رمز الدولة", code: "رمز التحقق المكوّن من 6 أرقام",
  send: "إرسال الرمز عبر واتساب", resend: "إرسال رمز جديد", wait: "إعادة الإرسال بعد",
  hint: "يمكن استخدام كل رقم هاتف لحساب مجاني واحد فقط.",
  sent: "إذا كان الرقم مؤهلاً، سيصلك الرمز قريباً. تنتهي صلاحيته خلال خمس دقائق. لديك حساب؟ سجّل الدخول.",
  invalid: "أدخل رقم هاتف صالحاً يبدأ بعلامة + ورمز الدولة.",
  rejected: "تحقق من الرمز أو اطلب رمزاً جديداً. إذا كان لديك حساب، سجّل الدخول.",
  limited: "محاولات كثيرة. انتظر قبل طلب رمز جديد.",
  unavailable: "التحقق من الهاتف غير متاح مؤقتاً. حاول لاحقاً.",
};
const ku: typeof en = {
  phone: "ژمارەی مۆبایل لەگەڵ کۆدی وڵات", code: "کۆدی پشتڕاستکردنەوەی ٦ ژمارەیی",
  send: "ناردنی کۆد بە واتساپ", resend: "ناردنی کۆدێکی نوێ", wait: "دووبارە ناردنەوە دوای",
  hint: "هەر ژمارەیەکی مۆبایل تەنها بۆ یەک هەژماری بەخۆڕایی بەکاردێت.",
  sent: "ئەگەر ژمارەکە شیاو بێت، بەم زووانە کۆدەکەت پێدەگات. کۆدەکە بۆ پێنج خولەک کار دەکات. هەژمارت هەیە؟ بچۆ ژوورەوە.",
  invalid: "ژمارەیەکی دروستی مۆبایل بنووسە کە بە + و کۆدی وڵات دەست پێ بکات.",
  rejected: "کۆدەکە بپشکنە یان داوای کۆدێکی نوێ بکە. ئەگەر هەژمارت هەیە، بچۆ ژوورەوە.",
  limited: "هەوڵی زۆرت داوە. پێش داواکردنی کۆدێکی نوێ چاوەڕێ بکە.",
  unavailable: "پشتڕاستکردنەوەی مۆبایل کاتێکی کورت بەردەست نییە. دواتر هەوڵ بدەوە.",
};
const zh: typeof en = {
  phone: "手机号（含国家或地区代码）", code: "6 位验证码",
  send: "通过 WhatsApp 发送验证码", resend: "重新发送验证码", wait: "重新发送倒计时",
  hint: "每个手机号只能注册一个免费账户。",
  sent: "如果该号码符合条件，你将很快收到验证码。验证码在五分钟内有效。已有账户？请直接登录。",
  invalid: "请输入以 + 和国家或地区代码开头的有效手机号。",
  rejected: "请检查验证码或重新获取。如果已有账户，请登录。",
  limited: "尝试次数过多，请稍后再试。", unavailable: "手机验证暂时不可用，请稍后再试。",
};
export function phoneRegistrationCopy(locale: string) {
  return locale === "ar" ? ar : locale === "ku" || locale === "ckb" ? ku : locale === "zh-CN" ? zh : en;
}

export function asciiDigits(input: string) {
  return input.replace(/[٠-٩۰-۹]/g, digit => String(digit.charCodeAt(0) % 16));
}
