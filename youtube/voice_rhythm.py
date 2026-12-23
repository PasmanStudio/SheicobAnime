"""Párrafos de voz (block_NNN.wav + .json) → los mismos párrafos con el ritmo elegido por el usuario (dic-2026).

El ritmo salió de medir su propio video: ~200 palabras por minuto, 13-14 % de silencio y ninguna pausa de más
de 0,4 s. Cada pausa se lleva al rango de su signo; donde el texto no tiene signo, casi no se para.

Uso: python voice_rhythm.py <carpeta con las tomas elegidas> <carpeta del render> [--tempo 0.96] [--blocks 001,002]
Escribe en el render block_NNN.wav (24 kHz o la original, ya a la velocidad final) y block_NNN.json con "paced": true:
con esa marca, Scripts/voice_blocks.py y el render no vuelven a tocar pausas, volumen ni velocidad.
La transcripción de cada párrafo queda en words_NNN.json y se reutiliza: borrarla si se cambia la toma.
"""
import argparse
import difflib
import glob
import json
import os
import subprocess
import sys
import wave

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from voice_takes import fold  # noqa: E402

# Signo → (mín, máx) de la pausa en segundos, ya a la velocidad final.
PAUSES = {"?": (.30, .40), ".": (.18, .30), "!": (.18, .30), ":": (.18, .28), ",": (.15, .28), ";": (.16, .28)}
NO_SIGN = (0, .14)
BLOCK_END = .13
TARGET_DB = -20


def words_of(wav, cache, model):
    if not os.path.exists(cache):
        if not model:
            from faster_whisper import WhisperModel
            model.append(WhisperModel("small", device="cpu", compute_type="int8", cpu_threads=2))
        segments = model[0].transcribe(wav, language="es", beam_size=1, word_timestamps=True)[0]
        with open(cache, "w", encoding="utf-8") as f:
            json.dump([[w.word, w.start, w.end] for s in segments for w in s.words], f)
    with open(cache, encoding="utf-8") as f:
        return json.load(f)


def silences(quiet):
    """Tramos callados de 40 ms o más, sin contar las puntas: [desde, hasta, signo] en centésimas."""
    runs, k = [], 0
    while k < len(quiet):
        e = k
        while e < len(quiet) and quiet[e] == quiet[k]:
            e += 1
        if quiet[k] and e - k >= 4 and k > 0 and e < len(quiet):
            runs.append([k, e, None])
        k = e
    return runs


def pace(x, sr, script, words, tempo):
    """La voz con cada pausa en el rango de su signo (todavía sin aplicar `tempo`)."""
    pairs = {i + k: j + k for i, j, n in difflib.SequenceMatcher(
        None, [fold(t) for t in script], [fold(w[0]) for w in words], autojunk=False).get_matching_blocks() for k in range(n)}
    hop = sr // 100
    n = len(x) // hop
    rms = np.sqrt((x[:n * hop].reshape(n, hop) ** 2).mean(1))
    quiet = rms < rms.max() * .04
    x = x * (10 ** (TARGET_DB / 20) / np.sqrt((x[:n * hop][np.repeat(~quiet, hop)] ** 2).mean()))
    runs = silences(quiet)
    for i, token in enumerate(script[:-1]):
        if token[-1] not in PAUSES:
            continue
        t = words[pairs[i]][2] if i in pairs else words[pairs[i + 1]][1] if i + 1 in pairs else None
        near = [] if t is None else [r for r in runs if r[2] is None and r[0] / 100 - .3 < t < r[1] / 100 + .35]
        if near:
            max(near, key=lambda r: r[1] - r[0])[2] = token[-1]
    out, at = [], 0
    for start, end, sign in runs:
        now = (end - start) / 100 / tempo
        low, high = PAUSES.get(sign, NO_SIGN)
        want = min(max(now, low), high)
        if abs(want - now) < .01:
            continue
        keep = int(min(want, now) * tempo * sr)
        out += [x[at:start * hop + keep // 2], np.zeros(int(max(0, want - now) * tempo * sr), np.float32)]
        at = end * hop - (keep - keep // 2)
    return np.concatenate(out + [x[at:], np.zeros(int(BLOCK_END * tempo * sr), np.float32)])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("source")
    ap.add_argument("render")
    ap.add_argument("--tempo", type=float, default=.96)
    ap.add_argument("--blocks", default="")
    a = ap.parse_args()
    names = a.blocks.split(",") if a.blocks else [os.path.basename(f)[6:9] for f in sorted(glob.glob(os.path.join(a.source, "block_*.json")))]
    model, total = [], 0.0
    for name in names:
        wav = os.path.join(a.source, f"block_{name}.wav")
        with open(wav[:-4] + ".json", encoding="utf-8") as f:
            info = json.load(f)
        with wave.open(wav, "rb") as w:
            sr = w.getframerate()
            x = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float32) / 32768
        words = words_of(wav, os.path.join(a.source, f"words_{name}.json"), model)
        y = np.clip(pace(x, sr, " ".join(info["texts"]).split(), words, a.tempo), -.98, .98)
        out = os.path.join(a.render, f"block_{name}.wav")
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "s16le", "-ar", str(sr), "-ac", "1", "-i", "-",
                        "-af", f"atempo={a.tempo}", "-c:a", "pcm_s16le", out], input=(y * 32767).astype("<i2").tobytes(), check=True)
        with open(out[:-4] + ".json", "w", encoding="utf-8") as f:
            json.dump({**info, "paced": True}, f, ensure_ascii=False)
        total += len(y) / sr / a.tempo
    print(f"voice_rhythm: {len(names)} párrafos, {total:.1f}s")


if __name__ == "__main__":
    main()
