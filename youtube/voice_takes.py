"""Puntúa las tomas de un párrafo de voz para quedarse con la mejor (la usa tts_shard.py).

VoxCPM2 no es estable: en la revisión del 22-dic-2026, con una toma por frase, 41 de 141
empalmes saltaban más de 3 semitonos y 44 de 176 frases arrancaban sin aire, con la
primera sílaba comida. Acá se mide cada toma y gana la de MENOR puntaje:
  - texto:    letras que Whisper no reconoce, y el doble si faltan al principio o al final;
  - tono:     distancia al tono de la voz (para que un párrafo pegue con el otro);
  - salto:    cambios de registro mayores a los de una narración real;
  - plano:    la melodía se mueve menos que la de la voz real;
  - arranque: empieza ya con voz, sin aire previo;
  - ritmo:    demasiado rápida o demasiado lenta.
"""
import difflib
import re
import unicodedata

import numpy as np

TARGET_HZ = 142.0          # mediana de la voz elegida (receta F)
# Medidos el 23-dic-2026 en 18 min de narración real de la misma persona, por ventanas de 17 s:
# salto mediano 7,4 st (p75 8,7) y desvío mediano 4,5 st. Con el tope de 3 st que había antes
# ganaban las tomas más planas.
JUMP_MAX, SPREAD_MIN = 8.7, 4.5
RATE_LOW, RATE_HIGH = 12.0, 18.5  # letras por segundo, con pausas


def fold(text):
    """Letras como suenan en español latino, para no castigar ortografía (Riko/Rico, Ozen/Osen)."""
    if re.search(r"\d", text):  # Whisper escribe 1900 donde el guion dice "mil novecientos"
        from num2words import num2words
        text = re.sub(r"\d+(?:[.\s]\d{3})*(?!\d)", lambda m: num2words(int(re.sub(r"\D", "", m[0])), lang="es"), text)
    t = "".join(c for c in unicodedata.normalize("NFD", text.lower()) if not unicodedata.combining(c))
    for a, b in (("qu", "k"), ("ph", "f"), ("ll", "y"), ("h", ""), ("v", "b"), ("z", "s"), ("w", "u")):
        t = t.replace(a, b)
    t = re.sub(r"c(?=[ei])", "s", t).replace("c", "k").replace("x", "s")
    return re.sub(r"[^a-z0-9]", "", t)


def text_error(expected, heard):
    """Porcentaje de letras distintas; los bordes pesan aparte porque ahí se come sílabas."""
    a, b = fold(expected), fold(heard)
    if not a or not b:
        return 100.0
    ratio = lambda x, y: difflib.SequenceMatcher(None, x, y, autojunk=False).ratio()
    edge = 2 - ratio(a[:10], b[:10]) - ratio(a[-10:], b[-10:])
    return 100 * (1 - ratio(a, b)) + 10 * edge


def pitch(x, sr):
    """Tono (Hz) cada 10 ms por autocorrelación normalizada; NaN donde no hay voz."""
    rate, w, lo, hi = 12000, 480, 37, 171  # 70-320 Hz
    n = int(len(x) * rate / sr)
    y = np.interp(np.arange(n) * (sr / rate), np.arange(len(x)), x)
    if len(y) < w + hi + 120:
        return np.array([np.nan])
    f = np.lib.stride_tricks.sliding_window_view(y, w + hi)[::120].copy()
    f -= f.mean(1, keepdims=True)
    level = np.sqrt((f[:, :w] ** 2).mean(1))
    c = np.fft.irfft(np.fft.rfft(f, 1024) * np.conj(np.fft.rfft(f[:, :w], 1024)), 1024)[:, :hi + 1]
    e = np.concatenate([np.zeros((len(f), 1)), np.cumsum(f ** 2, 1)], 1)
    r = c / (np.sqrt(e[:, w:w + hi + 1] - e[:, :hi + 1]) * np.sqrt(e[:, w:w + 1]) + 1e-9)
    mid = r[:, lo:hi]
    peak = (mid > r[:, lo - 1:hi - 1]) & (mid >= r[:, lo + 1:hi + 1])
    top = np.where(peak, mid, -1).max(1)
    k = np.argmax(peak & (mid > 0.9 * top[:, None]), 1) + lo
    return np.where((top > 0.6) & (level > 0.05 * np.percentile(level, 95)), rate / k, np.nan)


def measure(x, sr):
    f = pitch(x, sr)
    v = f[~np.isnan(f)]
    if len(v) < 20:
        return None
    # mediana por tramos de ~1,5 s: un cambio de registro se ve entre tramos vecinos
    parts = [f[i:i + 150] for i in range(0, max(1, len(f) - 75), 150)]
    meds = [np.nanmedian(p) for p in parts if np.sum(~np.isnan(p)) >= 25]
    jumps = [abs(12 * np.log2(b / a)) for a, b in zip(meds, meds[1:])]
    hop = sr // 100
    n = len(x) // hop
    rms = np.sqrt(np.mean(np.asarray(x[:n * hop], np.float64).reshape(n, hop) ** 2, axis=1))
    voiced = np.where(rms > rms.max() * 0.03)[0]
    return {"hz": float(np.median(v)), "spread": float(np.std(12 * np.log2(v / np.median(v)))),
            "jump": float(max(jumps, default=0.0)),
            "lead": int(voiced[0]), "seconds": (voiced[-1] - voiced[0] + 1) / 100}


def score(x, sr, expected, heard=None):
    """(puntaje, detalle). `heard` = lo que transcribió Whisper; None = sin esa parte."""
    m = measure(x, sr)
    if m is None:
        return 1000.0, {"error": "sin voz"}
    rate = len(expected) / m["seconds"]
    parts = {
        "texto": text_error(expected, heard) if heard is not None else 0.0,
        "tono": 3.0 * max(0.0, abs(12 * np.log2(m["hz"] / TARGET_HZ)) - 0.7),
        "salto": 2.0 * max(0.0, m["jump"] - JUMP_MAX),
        "plano": 6.0 * max(0.0, SPREAD_MIN - m["spread"]),
        "arranque": 4.0 if m["lead"] < 2 else 0.0,
        "ritmo": 3.0 * (max(0.0, rate - RATE_HIGH) + max(0.0, RATE_LOW - rate)),
    }
    return float(sum(parts.values())), {**{k: round(float(v), 1) for k, v in parts.items()},
                                        **{k: round(float(v), 2) for k, v in m.items()}, "letras_s": round(rate, 1)}
