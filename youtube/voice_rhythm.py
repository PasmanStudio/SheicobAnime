"""Párrafos de voz (block_NNN.wav + .json) → los mismos párrafos con el ritmo elegido por el usuario (dic-2026).

El ritmo salió de medir su propio video: ~200 palabras por minuto, 13-14 % de silencio y ninguna pausa de más
de 0,4 s. Cada pausa se lleva al rango de su signo; donde el texto no tiene signo, casi no se para.

Con --rate la velocidad se empareja frase por frase, en lugar de aplicar --tempo a todo: VoxCPM2 dice unas frases a
7 sílabas por segundo y otras a 10, y las rápidas se notan aunque el promedio esté bien (video de Sae, 29-dic-2026).
El valor son sílabas por segundo HABLADO, sin contar los silencios. Ninguna frase se acelera ni baja de TEMPO_MIN.

Uso: python voice_rhythm.py <carpeta con las tomas elegidas> <carpeta del render> [--tempo 0.96 | --rate 7.8] [--blocks 001,002]
Escribe en el render block_NNN.wav (24 kHz o la original, ya a la velocidad final) y block_NNN.json con "paced": true:
con esa marca, Scripts/voice_blocks.py y el render no vuelven a tocar pausas, volumen ni velocidad.
La transcripción de cada párrafo queda en words_NNN.json y se reutiliza: borrarla si se cambia la toma.
"""
import argparse
import difflib
import glob
import json
import os
import re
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
TEMPO_MIN = .82
SENTENCE_WEIGHT = 1.5  # segundos: una frase corta sola se mide mal, así que cuenta también el resto del párrafo


def syllables(text):
    """Sílabas aproximadas: grupos de vocales, con los hiatos de vocal abierta o con tilde separados."""
    text = re.sub(r"gu(?=[eiéí])", "g", re.sub(r"qu(?=[eiéí])", "k", text.lower()))
    words = [re.sub(r"y$", "i", w) for w in re.findall(r"[a-záéíóúüñ]+", text)]
    return sum(max(1, len(re.findall(r"[iuü]?[aeoáéó](?:[iuü](?![aeoáéó]))?|[íú]|[iuü]+", w))) for w in words)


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
    """Tramos callados de 40 ms o más, sin contar las puntas: [desde, hasta, signo, palabra] en centésimas."""
    runs, k = [], 0
    while k < len(quiet):
        e = k
        while e < len(quiet) and quiet[e] == quiet[k]:
            e += 1
        if quiet[k] and e - k >= 4 and k > 0 and e < len(quiet):
            runs.append([k, e, None, None])
        k = e
    return runs


def signed_silences(x, sr, script, words):
    """(callado por centésima, tramos callados con el signo que les toca y el índice de su palabra)."""
    pairs = {i + k: j + k for i, j, n in difflib.SequenceMatcher(
        None, [fold(t) for t in script], [fold(w[0]) for w in words], autojunk=False).get_matching_blocks() for k in range(n)}
    hop = sr // 100
    n = len(x) // hop
    rms = np.sqrt((x[:n * hop].reshape(n, hop) ** 2).mean(1))
    quiet = rms < rms.max() * .04
    runs = silences(quiet)
    for i, token in enumerate(script[:-1]):
        if token[-1] not in PAUSES:
            continue
        t = words[pairs[i]][2] if i in pairs else words[pairs[i + 1]][1] if i + 1 in pairs else None
        near = [] if t is None else [r for r in runs if r[2] is None and r[0] / 100 - .3 < t < r[1] / 100 + .35]
        if near:
            max(near, key=lambda r: r[1] - r[0])[2:] = token[-1], i
    return quiet, runs


def even(x, sr, script, words, rate):
    """La voz y sus palabras con todas las frases a `rate` sílabas por segundo hablado, cortando en medio de las pausas."""
    quiet, runs = signed_silences(x, sr, script, words)
    ends = [r for r in runs if r[2] in (".", "?", "!")]
    cuts = [0] + [(r[0] + r[1]) // 2 for r in ends] + [len(quiet)]
    marks = [0] + [r[3] + 1 for r in ends] + [len(script)]
    count = [syllables(" ".join(script[a:b])) for a, b in zip(marks, marks[1:])]
    voiced = [float((~quiet[a:b]).sum()) / 100 for a, b in zip(cuts, cuts[1:])]
    mean, hop = sum(count) / sum(voiced), sr // 100
    out, moved, at = [], [], 0.0
    for k, (n, v) in enumerate(zip(count, voiced)):
        now = (n + mean * SENTENCE_WEIGHT) / (v + SENTENCE_WEIGHT)
        tempo = round(min(1.0, max(TEMPO_MIN, rate / now)), 3)
        last = k == len(count) - 1
        piece = x[cuts[k] * hop:None if last else cuts[k + 1] * hop]
        piece = np.frombuffer(subprocess.run(
            ["ffmpeg", "-v", "error", "-f", "f32le", "-ar", str(sr), "-ac", "1", "-i", "-", "-af", f"atempo={tempo}", "-f", "f32le", "-"],
            input=piece.astype("<f4").tobytes(), capture_output=True, check=True).stdout, "<f4")
        start = cuts[k] / 100
        moved += [[w, at + (s - start) / tempo, at + (e - start) / tempo] for w, s, e in words
                  if start <= (s + e) / 2 and (last or (s + e) / 2 < cuts[k + 1] / 100)]
        out.append(piece)
        at += len(piece) / sr
    return np.concatenate(out), moved


def soft(piece, sr, start, end):
    """Bordes suavizados (6 ms): cortar la onda en seco dentro de una pausa se oye como un clic."""
    piece, n = piece.copy(), min(int(sr * .006), len(piece) // 2)
    if start and n:
        piece[:n] *= np.linspace(0, 1, n, dtype=np.float32)
    if end and n:
        piece[-n:] *= np.linspace(1, 0, n, dtype=np.float32)
    return piece


def pace(x, sr, script, words, tempo):
    """La voz con cada pausa en el rango de su signo (todavía sin aplicar `tempo`)."""
    quiet, runs = signed_silences(x, sr, script, words)
    hop = sr // 100
    x = x * (10 ** (TARGET_DB / 20) / np.sqrt((x[:len(quiet) * hop][np.repeat(~quiet, hop)] ** 2).mean()))
    out, at = [], 0
    for start, end, sign, _ in runs:
        now = (end - start) / 100 / tempo
        low, high = PAUSES.get(sign, NO_SIGN)
        want = min(max(now, low), high)
        if abs(want - now) < .01:
            continue
        keep = int(min(want, now) * tempo * sr)
        out += [soft(x[at:start * hop + keep // 2], sr, at > 0, True), np.zeros(int(max(0, want - now) * tempo * sr), np.float32)]
        at = end * hop - (keep - keep // 2)
    return np.concatenate(out + [soft(x[at:], sr, at > 0, True), np.zeros(int(BLOCK_END * tempo * sr), np.float32)])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("source")
    ap.add_argument("render")
    ap.add_argument("--tempo", type=float, default=.96)
    ap.add_argument("--rate", type=float, default=0)
    ap.add_argument("--blocks", default="")
    a = ap.parse_args()
    if a.rate:
        a.tempo = 1.0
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
        script = " ".join(info["texts"]).split()
        if a.rate:
            x, words = even(x, sr, script, words, a.rate)
        y = np.clip(pace(x, sr, script, words, a.tempo), -.98, .98)
        out = os.path.join(a.render, f"block_{name}.wav")
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "s16le", "-ar", str(sr), "-ac", "1", "-i", "-",
                        "-af", f"atempo={a.tempo}", "-c:a", "pcm_s16le", out], input=(y * 32767).astype("<i2").tobytes(), check=True)
        with open(out[:-4] + ".json", "w", encoding="utf-8") as f:
            json.dump({**info, "paced": True}, f, ensure_ascii=False)
        total += len(y) / sr / a.tempo
    print(f"voice_rhythm: {len(names)} párrafos, {total:.1f}s")


if __name__ == "__main__":
    main()
