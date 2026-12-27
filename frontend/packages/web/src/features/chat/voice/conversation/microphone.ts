const FRAME_SIZE = 1024;

export interface Microphone {
  sampleRate: number;
  close: () => void;
}

/** Opens the microphone and hands over its samples in pieces of about 20 ms. `close` switches it off. */
export async function openMicrophone(onFrame: (samples: Float32Array) => void): Promise<Microphone> {
  const stream = await navigator.mediaDevices.getUserMedia({
    audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true },
  });
  const release = () => stream.getTracks().forEach((track) => track.stop());
  try {
    const context = new AudioContext();
    const source = context.createMediaStreamSource(stream);
    // A script processor needs no separate worklet file, which the page's security policy would have to allow.
    const processor = context.createScriptProcessor(FRAME_SIZE, 1, 1);
    processor.onaudioprocess = (event) => onFrame(new Float32Array(event.inputBuffer.getChannelData(0)));
    source.connect(processor);
    processor.connect(context.destination);
    void context.resume?.();
    return {
      sampleRate: context.sampleRate,
      close: () => {
        processor.onaudioprocess = null;
        processor.disconnect();
        source.disconnect();
        release();
        void context.close().catch(() => undefined);
      },
    };
  } catch (error) {
    release();
    throw error;
  }
}
