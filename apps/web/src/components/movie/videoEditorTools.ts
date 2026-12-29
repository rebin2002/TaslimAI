import { Crop, Eraser, FastForward, Gauge, Layers, Scaling, Sun, WandSparkles } from "lucide-react";
import { inLanguage } from "../retail/copy";

export type Tool = "edit" | "extend" | "reframe" | "upscale" | "remove" | "hdr" | "fps" | "depth";
export type Availability = {local:boolean; owner:boolean; generation:boolean; kit:boolean};
export type Run = {id:string; tool:Tool; phase:string; startedAt:string};
export type Quote = {id:string; token:string; estimate:number; reserve:number; expiresUtc:string};
export const limit = 24 * 1024 * 1024;
export const base = "/api/movie-studio/video-tools";
export const initial = {edit:"standard",extend:"standard",reframe:"9:16",upscale:"1080",remove:"green",hdr:"hlg",fps:"60",depth:"relative"};
export const generative = (tool:Tool) => tool === "edit" || tool === "extend";
export const chargeable = (tool:Tool,value:string) => generative(tool) || tool === "depth" || (tool === "remove" && value === "person");

export function enabled(tool:Tool,value:string,availability:Availability) {
  if (!availability.local) return false;
  if (!chargeable(tool,value)) return true;
  return availability.owner && (generative(tool) ? availability.generation : availability.kit);
}

// Use the same even crop grid as the exported MP4. Positions always refer to the picture, including in RTL.
export function cropBox(w:number, h:number, ratio:string, offset:number) {
  const [p,q] = ratio.split(":").map(Number);
  const unit = Math.floor(Math.min(w/p,h/q)/2)*2;
  const width = p*unit, height = q*unit;
  return {left:Math.floor((w-width)*offset/200)*200/w+"%",top:Math.floor((h-height)*offset/200)*200/h+"%",
    width:width*100/w+"%",height:height*100/h+"%"};
}

export function toolsFor(pack:string) {
  const t=inLanguage(pack);
  return {
    edit:{icon:WandSparkles,name:t("Edit video","تعديل الفيديو","دەستکاری ڤیدیۆ","编辑视频"),
      hint:t("Describe a visual change. Keep the original soundtrack.","صف التغيير البصري مع الحفاظ على الصوت الأصلي.","گۆڕانکارییە بینراوەکە باس بکە. دەنگی ڕەسەن دەمێنێتەوە.","描述画面修改，保留原声。")},
    extend:{icon:FastForward,name:t("Extend video","تمديد الفيديو","درێژکردنەوە","续写视频"),
      hint:t("Continue the action with a new silent ending.","أكمل الحركة بنهاية جديدة صامتة.","جووڵەکە بە کۆتاییەکی نوێی بێدەنگ درێژ بکەوە.","生成无声续段并拼接到原片。")},
    reframe:{icon:Crop,name:t("Reframe","إعادة التأطير","گۆڕینی چوارچێوە","重新构图"),
      hint:t("Choose a format and position the crop.","اختر الأبعاد وموضع القص.","قەبارە و شوێنی بڕین دیاری بکە.","选择画幅并调整裁切位置。")},
    upscale:{icon:Scaling,name:t("Upscale","رفع الدقة","بەرزکردنەوەی وردی","提升分辨率"),
      hint:t("Resize with Lanczos and gentle sharpening.","تكبير الصورة مع تحسين طفيف للحدة.","قەبارەی وێنە گەورە بکە و کەمێک تیژی بکە.","使用 Lanczos 放大并轻度锐化。")},
    remove:{icon:Eraser,name:t("Remove background","إزالة الخلفية","سڕینەوەی پاشبنەما","移除背景"),
      hint:t("Cut out a subject and export transparent WebM.","اعزل العنصر وصدّر فيديو WebM شفافاً.","بابەتەکە جیابکەوە و بە WebM بە پاشبنەمای شەفاف هەناردە بکە.","抠出主体，导出透明 WebM。")},
    hdr:{icon:Sun,name:"SDR → HDR",
      hint:t("Convert Rec. 709 to 10-bit HLG. Requires HEVC playback. Clipped highlights remain clipped.","تحويل Rec. 709 إلى HLG بعمق 10 بت. يتطلب تشغيل HEVC ولا يستعيد تفاصيل الإضاءة المفقودة.","گۆڕینی Rec. 709 بۆ HLG ـی ١٠ بیت. پێویستی بە HEVC هەیە و وردەکاریی ونبوو ناگەڕێنێتەوە.","将 Rec.709 转为 10 位 HLG。需要 HEVC 播放支持，无法还原过曝细节。")},
    fps:{icon:Gauge,name:t("FPS boost","زيادة معدل الإطارات","زیادکردنی فرەیم","提高帧率"),
      hint:t("Interpolate frames without changing speed. Choose a rate above the original.","إضافة إطارات دون تغيير السرعة. اختر معدلاً أعلى من الأصلي.","بێ گۆڕینی خێرایی فرەیم زیاد بکە. ژمارەیەکی بەرزتر هەڵبژێرە.","通过插帧保持原速，请选择高于原片的帧率。")},
    depth:{icon:Layers,name:t("Depth map","خريطة العمق","نەخشەی قووڵایی","深度图"),
      hint:t("Export relative depth as a silent grayscale video.","تصدير العمق النسبي كفيديو صامت بتدرج رمادي.","قووڵایی ڕێژەیی بە ڤیدیۆی ڕەساسیی بێدەنگ هەناردە بکە.","将相对深度导出为无声灰度视频。")},
  };
}
