import type { QuickSpeaker } from "./movieOutput";

export const pursuit = "One continuous 10-second tracking shot on a wet Erbil street at dusk. An adult courier in a red jacket runs toward the camera as a car accelerates behind her. At 2 seconds she reaches a steel gate. Keep the courier Dilan’s face visible while she calls for help. Any other speakers are off screen over the radio. Keep Dilan’s lips still during their lines. At 7 seconds the car skids to a halt. At 8.7 seconds the gate slams shut between her and the car. Maintain identity, screen direction, realistic foot contact, weight and reflections. No cuts, captions or music.";

export const chaseScripts = [
  { code: "ar", label: "Iraqi Arabic", dialect: "Iraqi", text: "افتح الباب بسرعة! السيارة ورانا!" },
  { code: "en", label: "English", dialect: "", text: "Open the gate! The car's behind us!" },
  { code: "ku", label: "Kurdish", dialect: "Erbil Sorani", text: "خێرا دەرگاکە بکەرەوە! ئۆتۆمبێلەکە لە دواوەمانە!" },
] as const;

// Cast and approval remain explicit. No generated audio or model ID comes from a URL.
export function actionBrief(code: string | null) {
  if (code === "mixed") {
    const speakers: QuickSpeaker[] = [
      { name:"Ali", language:"ar", dialect:"Iraqi", voice:"", text:"ديري بالج!", startMilliseconds:450, endMilliseconds:2000 },
      { name:"Dilan", language:"ckb", dialect:"Erbil Sorani", voice:"", text:"دەرگاکە بکەرەوە!", startMilliseconds:2300, endMilliseconds:4550 },
      { name:"Alex", language:"en", dialect:"", voice:"", text:"Get inside!", startMilliseconds:4800, endMilliseconds:6650 },
    ];
    return { title:"Gate chase · Three languages", language:"ku", description:pursuit, speakers };
  }
  const script = chaseScripts.find(s => s.code === code);
  if (!script) return null;
  const speaker: QuickSpeaker = {
    name: "Dilan", language: code === "ku" ? "ckb" : script.code, voice: "", dialect: script.dialect,
    text: script.text, startMilliseconds: 2200, endMilliseconds: 6700,
  };
  return { title: "Gate chase · " + script.label, language: script.code, description: pursuit, speakers: [speaker] };
}
