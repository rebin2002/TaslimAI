import { inLanguage } from "@/components/retail/copy";

// Store readable camera directions in the existing guide/shot, never in dialogue.
// Keep these stable across UI language changes and treat every other string as custom.
export function cameraMoves(pack: string) {
  const l = inLanguage(pack);
  return [
    { id:"static", name:l("Static","ثابتة","جێگیر","固定"), text:"Keep the camera locked on a tripod. No pan, tilt or zoom." },
    { id:"handheld", name:l("Handheld","محمولة باليد","بە دەست","手持"), text:"Use a handheld camera with subtle natural sway and small corrections." },
    { id:"zoom-in", name:l("Zoom in","تقريب بصري","زووم بۆ ناوەوە","镜头拉近"), text:"Zoom in optically. Keep the camera in place and lengthen the focal length." },
    { id:"zoom-out", name:l("Zoom out","إبعاد بصري","زووم بۆ دەرەوە","镜头拉远"), text:"Zoom out optically. Keep the camera in place and widen the field of view." },
    { id:"follow", name:l("Follow subject","تتبّع الهدف","شوێنکەوتن","跟拍"), text:"Track the moving subject with the camera, matching its pace and keeping it framed." },
    { id:"dolly-zoom", name:l("Dolly zoom","دولي زوم","دۆلی زووم","滑动变焦"), text:"Move the camera forward while zooming out to keep the subject the same size as perspective shifts." },
    { id:"pan-left", name:l("Pan left","دوران لليسار","سووڕان بۆ چەپ","向左摇"), text:"Pan the camera left from a fixed position. Keep the horizon level." },
    { id:"pan-right", name:l("Pan right","دوران لليمين","سووڕان بۆ ڕاست","向右摇"), text:"Pan the camera right from a fixed position. Keep the horizon level." },
    { id:"tilt-up", name:l("Tilt up","إمالة للأعلى","لارکردن بۆ سەرەوە","向上摇"), text:"Tilt the camera upward from a fixed position without changing its height." },
    { id:"tilt-down", name:l("Tilt down","إمالة للأسفل","لارکردن بۆ خوارەوە","向下摇"), text:"Tilt the camera downward from a fixed position without changing its height." },
    { id:"dolly-in", name:l("Dolly in","تقدّم بالكاميرا","چوون بۆ پێشەوە","向前推"), text:"Dolly in toward the subject, physically moving the camera forward at a fixed focal length." },
    { id:"dolly-out", name:l("Dolly out","تراجع بالكاميرا","گەڕانەوە بۆ دواوە","向后拉"), text:"Dolly out away from the subject, physically moving the camera backward at a fixed focal length." },
    { id:"truck-left", name:l("Slide left","انزلاق لليسار","جوڵان بۆ چەپ","向左平移"), text:"Slide the camera sideways to the left. Keep its orientation and focal length fixed." },
    { id:"truck-right", name:l("Slide right","انزلاق لليمين","جوڵان بۆ ڕاست","向右平移"), text:"Slide the camera sideways to the right. Keep its orientation and focal length fixed." },
    { id:"orbit-left", name:l("Orbit left","التفاف يسارًا","خولان بە چەپ","向左环绕"), text:"Arc the camera to the left around the subject, keeping it centered at a constant distance." },
    { id:"orbit-right", name:l("Orbit right","التفاف يمينًا","خولان بە ڕاست","向右环绕"), text:"Arc the camera to the right around the subject, keeping it centered at a constant distance." },
    { id:"crane-up", name:l("Crane up","رفع الكاميرا","بەرزکردنەوە","升镜头"), text:"Raise the camera vertically on a crane and tilt down to keep the subject framed." },
    { id:"crane-down", name:l("Crane down","خفض الكاميرا","دابەزاندن","降镜头"), text:"Lower the camera vertically on a crane and tilt up to keep the subject framed." },
  ] as const;
}

export const paces = {
  auto: "",
  slow: " Move the camera slowly and smoothly.",
  fast: " Move the camera briskly with controlled motion.",
};
export type Pace = keyof typeof paces;
export type CameraId = ReturnType<typeof cameraMoves>[number]["id"] | "auto" | "custom";
export function cameraSelection(value: string, pack: string) {
  const l = inLanguage(pack);
  for (const item of cameraMoves(pack)) {
    for (const pace of Object.keys(paces) as Pace[]) {
      if (item.text + paces[pace] === value) return { id:item.id, name:item.name, pace };
    }
  }
  return value.trim()
    ? { id:"custom" as const, name:l("Custom","مخصّص","تایبەت","自定义"), pace:"auto" as const }
    : { id:"auto" as const, name:l("Auto","تلقائي","خۆکار","自动"), pace:"auto" as const };
}
export const cameraContext = (...parts: (string|null|undefined)[]) => parts.filter(Boolean).join("\n").slice(0,8000);
