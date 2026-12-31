// Krótka notatka głosowa z listą towarów. Plik czyta potem biblioteka Takt, więc zostaje w formacie przeglądarki.
window.goodsRecorder = (() => {
  let recorder = null;
  let chunks = [];

  const release = () => {
    recorder?.stream.getTracks().forEach(track => track.stop());
    recorder = null;
  };

  return {
    async start() {
      if (!navigator.mediaDevices?.getUserMedia || !window.MediaRecorder) return 'unsupported';
      release();
      let stream;
      try {
        stream = await navigator.mediaDevices.getUserMedia({ audio: true });
      } catch (error) {
        return error.name === 'NotFoundError' ? 'missing' : 'denied';
      }
      chunks = [];
      recorder = new MediaRecorder(stream, { audioBitsPerSecond: 32000 });
      recorder.ondataavailable = event => event.data.size > 0 && chunks.push(event.data);
      recorder.start();
      return 'ok';
    },
    async stop() {
      const current = recorder;
      if (!current) return new Blob([]);
      if (current.state !== 'inactive') {
        const stopped = new Promise(resolve => current.addEventListener('stop', resolve, { once: true }));
        current.stop();
        await stopped;
      }
      release();
      return new Blob(chunks);
    },
    cancel: release
  };
})();
