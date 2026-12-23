"""Párrafos de voz (block_NNN.wav + .json, de youtube/tts_shard.py) → scene_NN.wav seguidas, sin empalmes.

Cada párrafo se generó de una sola vez: adentro la entonación es continua. Acá solo se
parte en escenas (para saber cuándo empieza cada una) en el punto más silencioso entre
la última palabra de una y la primera de la siguiente. Las partes pegadas dan EXACTAMENTE
el párrafo: sin fundidos, sin recortes, sin cambios de volumen en el corte.

Antes de partir, por párrafo:
  - se recorta el silencio de las puntas y se acortan las pausas largas (> 0,36 s);
  - se lleva al mismo volumen que los demás, y una ganancia lenta (~0,6 s) empareja el
    final de las frases, que cae solo. No es un compresor: no toca sílabas ni consonantes.

Si el párrafo trae "paced": true (youtube/voice_rhythm.py) no se hace nada de eso: solo se parte.

Uso: python voice_blocks.py <carpeta>
Lee block_*.json ({"scenes":[1,2,3],"texts":["…"]}), escribe scene_NN.wav (24 kHz mono) y voice_blocks.json.
"""
import glob
import json
import os
import sys
import wave

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # python -I no agrega la carpeta del script
import word_times as wt  # noqa: E402

TARGET_DB = -20.0
PAUSE_MAX, PAUSE_KEEP = 0.36, 0.26
HEAD, TAIL = 0.05, 0.20


def read(path):
    with wave.open(path, "rb") as w:
        if w.getsampwidth() != 2:
            raise ValueError(f"{path}: se esperaba PCM de 16 bits")
        x = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float32) / 32768
        return (x.reshape(-1, w.getnchannels()).mean(axis=1) if w.getnchannels() > 1 else x), w.getframerate()


def write(path, x, sr):
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(sr)
        w.writeframes((np.clip(x, -1, 1) * 32767).astype("<i2").tobytes())


def level(x, sr, step=0.01, window=0.05):
    """Nivel en dB cada `step` s."""
    hop, n = int(sr * step), int(sr * window)
    power = np.convolve(x ** 2, np.ones(n) / n, mode="same")[::hop]
    return 10 * np.log10(power + 1e-10)


def speech(db):
    """Dónde hay voz: hasta 32 dB debajo de lo más fuerte."""
    return db > np.percentile(db, 95) - 32


def tighten(x, sr):
    """Silencio de las puntas y pausas largas → cortas, con un cruce de 12 ms."""
    db = level(x, sr)
    on = np.flatnonzero(speech(db))
    if len(on) == 0:
        return x
    hop = int(sr * 0.01)
    x = x[max(0, on[0] * hop - int(HEAD * sr)):min(len(x), (on[-1] + 1) * hop + int(TAIL * sr))]
    quiet = ~speech(level(x, sr))
    out, at, i, fade = [], 0, 0, int(0.012 * sr)
    while i < len(quiet):
        if not quiet[i]:
            i += 1
            continue
        j = i
        while j < len(quiet) and quiet[j]:
            j += 1
        if i > 0 and j < len(quiet) and (j - i) * 0.01 > PAUSE_MAX:
            a = i * hop + int(PAUSE_KEEP / 2 * sr)
            b = j * hop - int(PAUSE_KEEP / 2 * sr)
            out.append((x[at:a], x[a:a + fade], x[b - fade:b]))
            at = b
        i = j
    pieces = []
    ramp = np.linspace(0, 1, fade, dtype=np.float32)
    for part, tail, head in out:
        pieces += [part, tail * (1 - ramp) + head * ramp]
    return np.concatenate(pieces + [x[at:]])


def even(x, sr, strength=0.9, limit=6.0):
    """Mismo volumen para todos los párrafos y, adentro, una ganancia lenta que sostiene los finales de frase."""
    db = level(x, sr, window=0.05)
    on = speech(db)
    power = 10 ** (db / 10)
    overall = 10 * np.log10(power[on].mean())
    # Nivel local: media de ~0,6 s SOLO de lo hablado; en las pausas sigue el valor vecino.
    k = np.hanning(57)
    num, den = np.convolve(power * on, k, mode="same"), np.convolve(on.astype(float), k, mode="same")
    good = den > 5
    local = np.interp(np.arange(len(db)), np.flatnonzero(good), 10 * np.log10(num[good] / den[good] + 1e-10))
    gain = np.clip((overall - local) * strength, -limit, limit)
    gain = np.convolve(np.pad(gain, 15, mode="edge"), np.hanning(31) / np.hanning(31).sum(), mode="valid") + (TARGET_DB - overall)
    return x * 10 ** (np.interp(np.arange(len(x)), np.arange(len(gain)) * int(sr * 0.01), gain) / 20).astype(np.float32)


def boundaries(words, counts, x, sr):
    """Muestra donde empieza cada escena menos la primera: el punto más callado antes de su primera palabra."""
    db, cuts, at = level(x, sr, window=0.02), [], 0
    for n in counts[:-1]:
        at += n
        prev, start = words[at - 1], words[at]
        a, b = int(max(prev[1] + 0.04, start[1] - 0.6) * 100), int(start[1] * 100) + 1
        cuts.append((a + int(np.argmin(db[a:max(b, a + 1)]))) * int(sr * 0.01))
    return cuts


def main():
    folder = sys.argv[1]
    files = sorted(glob.glob(os.path.join(folder, "block_*.json")))
    if not files:
        sys.exit(f"voice_blocks: no hay block_*.json en {folder}")
    import torch
    torch.set_num_threads(os.cpu_count() or 4)
    processor = wt.Wav2Vec2Processor.from_pretrained(wt.MODEL, revision=wt.REVISION)
    model = wt.Wav2Vec2ForCTC.from_pretrained(wt.MODEL, revision=wt.REVISION).eval()
    vocab = processor.tokenizer.get_vocab()
    report, total = [], 0.0
    for path in files:
        info = json.load(open(path, encoding="utf-8"))
        x, sr = read(path[:-5] + ".wav")
        if not info.get("paced"):  # con ritmo ya puesto (youtube/voice_rhythm.py) la voz va tal cual
            x = even(tighten(x, sr), sr)
        # wav2vec2 trabaja a 16 kHz: interpolación simple, solo para alinear.
        low = np.interp(np.arange(0, len(x), sr / wt.RATE), np.arange(len(x)), x).astype(np.float32)
        words, confidence = wt.align(model, processor, low, " ".join(info["texts"]))
        counts = [sum(1 for w in t.split() if wt.normalize_word(w, vocab)) for t in info["texts"]]
        if len(words) != sum(counts):
            sys.exit(f"voice_blocks: {os.path.basename(path)}: {len(words)} palabras alineadas de {sum(counts)}")
        cuts = [0] + boundaries(words, counts, x, sr) + [len(x)]
        for scene, a, b in zip(info["scenes"], cuts, cuts[1:]):
            if b - a < sr * 0.15:
                sys.exit(f"voice_blocks: la escena {scene} quedó de {(b - a) / sr:.2f}s: el párrafo {os.path.basename(path)} salió mal")
            write(os.path.join(folder, f"scene_{scene:02d}.wav"), x[a:b], sr)
        letters = sum(len(t) for t in info["texts"])
        report.append({"block": os.path.basename(path), "scenes": info["scenes"], "seconds": round(len(x) / sr, 2),
                       "lettersPerSecond": round(letters / (len(x) / sr), 1), "confidence": round(confidence, 2)})
        total += len(x) / sr
        flag = "  <- DUDOSO" if confidence < wt.LOW_CONFIDENCE else ""
        print(f"voice_{report[-1]['block']}: {len(info['scenes'])} escenas, {len(x) / sr:.1f}s, confianza {confidence:.2f}{flag}",
              file=sys.stderr, flush=True)
    json.dump(report, open(os.path.join(folder, "voice_blocks.json"), "w", encoding="utf-8"), indent=1)
    print(f"voice_blocks: {len(files)} párrafos, {total:.1f}s", flush=True)


if __name__ == "__main__":
    main()
