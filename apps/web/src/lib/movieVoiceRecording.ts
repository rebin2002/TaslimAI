// Normalize both uploaded audio and the browser's recorder format before sending a sample.
export async function prepareVoiceRecording(file: Blob): Promise<Blob> {
  if (!file.size || file.size > 32 * 1024 * 1024) throw new Error("file");
  const audio = new OfflineAudioContext(1, 1, 16000);
  const decoded = await audio.decodeAudioData(await file.arrayBuffer());
  if (decoded.duration < 10 || decoded.duration > 90) throw new Error("duration");
  const mix = new OfflineAudioContext(1, decoded.length, 16000);
  const source = mix.createBufferSource();
  source.buffer = decoded;
  source.connect(mix.destination);
  source.start();
  const samples = (await mix.startRendering()).getChannelData(0);
  const buffer = new ArrayBuffer(44 + samples.length * 2);
  const view = new DataView(buffer);
  const ascii = (position: number, value: string) => {
    for (let i = 0; i < value.length; i++) view.setUint8(position + i, value.charCodeAt(i));
  };
  ascii(0, "RIFF"); view.setUint32(4, buffer.byteLength - 8, true); ascii(8, "WAVE");
  ascii(12, "fmt "); view.setUint32(16, 16, true); view.setUint16(20, 1, true);
  view.setUint16(22, 1, true); view.setUint32(24, 16000, true); view.setUint32(28, 32000, true);
  view.setUint16(32, 2, true); view.setUint16(34, 16, true); ascii(36, "data");
  view.setUint32(40, buffer.byteLength - 44, true);
  for (let i = 0; i < samples.length; i++) {
    const sample = Math.max(-1, Math.min(1, samples[i]));
    view.setInt16(44 + i * 2, Math.round(sample * (sample < 0 ? 32768 : 32767)), true);
  }
  return new Blob([buffer], { type: "audio/wav" });
}
