"""Genera la voz clonada (Qwen3-TTS) de UNA PARTE de las escenas de un plan.

El workflow youtube-video.yml lo corre en N runners en paralelo: cada uno toma
su parte, así un video de 10 minutos sale en ~15 min en vez de ~2 h (benchmark
del 24-nov-2026 en un runner de 4 CPU: 12,3 s de cómputo por segundo de audio).

La voz se genera por PÁRRAFOS (varias escenas seguidas, hasta ~BLOCK_LETTERS letras)
y no frase por frase: con una toma por frase la entonación caía al final de cada
una y la siguiente arrancaba ~2,8 dB más fuerte, justo donde cambia la imagen
(medido el 15-dic-2026 en 156 empalmes). Scripts/voice_blocks.py parte después cada
párrafo en escenas sin perder una muestra.

Con modelo=voxcpm2 (receta "F" elegida el 18-dic-2026): VoxCPM2 toma el TIMBRE de <ref.wav>
y copia la pronunciación y el ritmo del molde PRON_WAV/PRON_TXT (variables de entorno; si
faltan, el mismo ref). También va por párrafos: frase por frase cada una salía en otro
registro. De cada párrafo se hacen TAKES tomas (3) y voice_takes.py elige la mejor; las
demás quedan como alt_NNN_K.wav y los puntajes en takes_NNN.json.

Receta de voxcpm2: "voice" en el plan, por ejemplo {"steps": 30, "cfg": 1.6, "dtype": "float32", "timbre": "pron"}.
  steps   pasos de difusión (10 por defecto; la guía oficial recomienda de 4 a 30: más pasos, más detalle)
  cfg     cuánto se pega al texto (2.0; más bajo es más estable y con menos zumbido en textos largos)
  dtype   "float32" = precisión completa (en CPU el modelo corre en bfloat16 si no se pide)
  timbre  "pron" = el timbre sale también del molde de pronunciación, en vez de <ref.wav>
  promptTempo  velocidad del molde de pronunciación (0.9 = 10 % más lento). El modelo copia el ritmo del molde: así
          habla más pausado de origen, sin estirar después la voz ya generada, que la distorsiona.
  spellings  grafías que se turnan entre las tomas, por ejemplo {"Sa-é": ["Sa-é", "Saë"]}. Es para un nombre que el modelo
          dice bien solo a veces: cada aparición suma 2 tomas al párrafo (hasta 6), así hay de dónde elegir.
Para comparar recetas: "voiceByBlock" (una por párrafo, pisa a "voice") y "sceneIsBlock": true (cada escena, un párrafo).

Uso: python tts_shard.py <plan.json> <ref.wav> <ref.txt> <out_dir> <shard> <shards> [modelo=1.7B|voxcpm2]
Escribe out_dir/block_NNN.wav + block_NNN.json ({"scenes": [1, 2, 3], "texts": [...]}).
Un párrafo ya generado con el mismo texto no se repite.
"""
import json
import re
import os
import sys
import time


# ~22 s de voz: más corto vuelve a oírse por pedazos; más largo, Qwen3 empieza a saltear texto.
BLOCK_LETTERS = 340


def blocks(lengths, limit=BLOCK_LETTERS):
    """Índices de escenas seguidas agrupados en párrafos de hasta `limit` letras,
    parejos entre sí (sin un último párrafo de una frase suelta)."""
    total = sum(lengths)
    if not total:
        return []
    target = total / max(1, round(total / limit))
    out, cur, acc, done = [], [], 0, 0
    for i, n in enumerate(lengths):
        cur.append(i)
        acc += n
        if done + acc >= target * (len(out) + 1) - n / 2 or acc >= limit * 1.25:
            out.append(cur)
            done += acc
            cur, acc = [], 0
    if cur:
        if out and acc < limit * 0.35:
            out[-1].extend(cur)
        else:
            out.append(cur)
    return out


def assign(lengths, shards):
    """Reparte escenas entre runners equilibrando letras (lo que cuesta generar):
    la escena más larga va al runner con menos carga. Determinístico: todos los
    runners calculan el mismo reparto sin coordinarse."""
    load = [0] * shards
    owner = {}
    for i in sorted(range(len(lengths)), key=lambda k: (-lengths[k], k)):
        target = min(range(shards), key=lambda s: (load[s], s))
        owner[i] = target
        load[target] += lengths[i]
    return owner


def takes_for(text, base, spellings=None, **_):
    """Tomas del párrafo: las pedidas, más 2 por cada nombre difícil que trae (hasta 6 más)."""
    return base + min(6, 2 * sum(text.count(s) for s in spellings or {}))


def respell(text, spellings, take):
    """El texto con la grafía que le toca a esta toma."""
    for word, forms in (spellings or {}).items():
        text = text.replace(word, forms[take % len(forms)])
    return text


def for_speech(text, pron):
    """Igual que VideoPlan.ForSpeech en C#: palabra completa, términos largos primero."""
    for term in sorted(pron, key=len, reverse=True):
        text = re.sub(rf"(?<![\w]){re.escape(term)}(?![\w])", pron[term], text)
    return text


def trim(wav, sr):
    """Saca el silencio de las puntas y suaviza los bordes para que no hagan clic."""
    import numpy as np
    hop = int(sr * 0.01)
    n = len(wav) // hop
    if n == 0:
        return wav
    rms = np.sqrt(np.mean(wav[: n * hop].reshape(n, hop) ** 2, axis=1))
    voiced = np.where(rms > rms.max() * 0.03)[0]
    if len(voiced) == 0:
        return wav
    out = wav[max(0, (voiced[0] - 8) * hop): min(len(wav), (voiced[-1] + 12) * hop)].copy()
    fade = min(int(sr * 0.005), len(out) // 2)
    out[:fade] *= np.linspace(0, 1, fade)
    out[-fade:] *= np.linspace(1, 0, fade)
    return out


def qwen3_voice(size, ref_wav, ref_text):
    import torch
    from qwen_tts import Qwen3TTSModel
    model = Qwen3TTSModel.from_pretrained(
        f"Qwen/Qwen3-TTS-12Hz-{size}-Base", device_map="cpu", dtype=torch.float32, attn_implementation="sdpa")
    prompt = model.create_voice_clone_prompt(ref_audio=ref_wav, ref_text=ref_text, x_vector_only_mode=False)

    def say(texts, stem, **_):
        wavs, sr = model.generate_voice_clone(text=" ".join(texts), language="Spanish", voice_clone_prompt=prompt)
        return wavs[0], sr
    return say


def slower(path, tempo):
    """El molde a otra velocidad y con el mismo tono, en un wav temporal (con el FFmpeg que trae faster-whisper)."""
    import tempfile
    import av
    import numpy as np
    import soundfile as sf
    x, sr = sf.read(path, dtype="float32")
    x = x if x.ndim == 1 else x.mean(1)
    graph = av.filter.Graph()
    nodes = [graph.add_abuffer(sample_rate=sr, layout="mono", format="flt"), graph.add("atempo", str(tempo)), graph.add("abuffersink")]
    for a, b in zip(nodes, nodes[1:]):
        a.link_to(b)
    graph.configure()
    frame = av.AudioFrame.from_ndarray(x[None].astype(np.float32), format="flt", layout="mono")
    frame.sample_rate = sr
    graph.push(frame)
    graph.push(None)
    out = []
    while True:
        try:
            out.append(graph.pull().to_ndarray().reshape(-1))
        except (av.error.EOFError, av.error.BlockingIOError):
            break
    path = os.path.join(tempfile.mkdtemp(), "molde.wav")
    sf.write(path, np.concatenate(out), sr, subtype="FLOAT")
    return path


def voxcpm2_voice(timbre_wav, pron_wav, pron_text, dtype=None):
    import numpy as np
    import soundfile as sf
    import torch
    from faster_whisper import WhisperModel
    from voxcpm import VoxCPM
    import voice_takes
    if dtype:
        import voxcpm.model.voxcpm2 as vox
        vox.pick_runtime_dtype = lambda device, configured: dtype
    model = VoxCPM.from_pretrained("openbmb/VoxCPM2", load_denoiser=False)
    asr = WhisperModel("small", device="cpu", compute_type="int8")
    sr = model.tts_model.sample_rate
    base = max(1, int(os.environ.get("TAKES") or 3))
    prompts = {1.0: pron_wav}

    def say(texts, stem, steps=10, cfg=2.0, timbre=None, promptTempo=1.0, spellings=None, **_):
        if promptTempo not in prompts:
            prompts[promptTempo] = slower(pron_wav, promptTempo)
        text, seed, done = " ".join(texts), torch.initial_seed(), []
        for k in range(takes_for(text, base, spellings)):
            torch.manual_seed(seed + 7919 * k)
            wav = trim(np.asarray(model.generate(
                text=respell(text, spellings, k), prompt_wav_path=prompts[promptTempo], prompt_text=pron_text,
                reference_wav_path=pron_wav if timbre == "pron" else timbre_wav,
                cfg_value=cfg, inference_timesteps=steps), dtype=np.float32), sr)
            n = int(len(wav) * 16000 / sr)
            heard = " ".join(p.text for p in asr.transcribe(
                np.interp(np.arange(n) * (sr / 16000), np.arange(len(wav)), wav).astype(np.float32),
                language="es", beam_size=2, condition_on_previous_text=False)[0])
            points, detail = voice_takes.score(wav, sr, text, heard)
            done.append((points, k, wav, {**detail, "oido": heard.strip()}))
            print(f"  toma {k + 1}: {points:.1f} {detail}", flush=True)
        done.sort(key=lambda d: d[:2])
        folder, name = os.path.split(stem)
        number = name.split("_")[-1]
        with open(os.path.join(folder, f"takes_{number}.json"), "w", encoding="utf-8") as f:
            json.dump([{"toma": k + 1, "puntaje": round(p, 1), **d} for p, k, _, d in done], f, ensure_ascii=False, indent=1)
        for p, k, wav, _ in done[1:]:
            sf.write(os.path.join(folder, f"alt_{number}_{k + 1}.wav"), wav, sr)
        return done[0][2], sr
    return say


def main():
    plan_path, ref_wav, ref_txt, out_dir = sys.argv[1:5]
    shard, shards = int(sys.argv[5]), int(sys.argv[6])
    size = sys.argv[7] if len(sys.argv) > 7 else "1.7B"

    plan = json.load(open(plan_path, encoding="utf-8"))
    pron = {k: v for k, v in (plan.get("pronunciations") or {}).items() if not k.startswith("_") and v}
    glossary = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pronunciations.json")
    if os.path.exists(glossary):  # el glosario del repo pisa lo que sugirió Gemini
        pron.update({k: v for k, v in json.load(open(glossary, encoding="utf-8")).items() if not k.startswith("_") and v})
    texts = [for_speech(s["narration"].strip(), pron) for s in plan["scenes"] if s.get("narration", "").strip()]
    groups = [[i] for i in range(len(texts))] if plan.get("sceneIsBlock") else blocks([len(t) for t in texts])
    recipe = lambda b: {**plan.get("voice", {}), **(plan["voiceByBlock"][b] if plan.get("voiceByBlock") else {})}
    takes = lambda b: takes_for(" ".join(texts[i] for i in groups[b]), max(1, int(os.environ.get("TAKES") or 3)), **recipe(b)) if size == "voxcpm2" else 1
    owner = assign([takes(b) * sum(len(texts[i]) for i in g) for b, g in enumerate(groups)], shards)
    mine = [b for b in range(len(groups)) if owner[b] == shard]
    print(f"runner {shard + 1}/{shards}: {len(mine)} de {len(groups)} párrafos, "
          f"{sum(len(texts[i]) for b in mine for i in groups[b])} letras, {sum(takes(b) for b in mine)} tomas", flush=True)
    if not mine:
        return

    import soundfile as sf
    import torch

    torch.set_num_threads(os.cpu_count() or 4)
    os.makedirs(out_dir, exist_ok=True)
    t0 = time.time()
    vox = size == "voxcpm2"
    with open((os.environ.get("PRON_TXT") if vox else None) or ref_txt, encoding="utf-8") as f:
        text = f.read().strip()
    say = voxcpm2_voice(ref_wav, os.environ.get("PRON_WAV") or ref_wav, text, recipe(mine[0]).get("dtype")) if vox else qwen3_voice(size, ref_wav, text)
    print(f"modelo {size} + molde de voz listos en {time.time() - t0:.0f}s", flush=True)

    for b in mine:
        stem = os.path.join(out_dir, f"block_{b + 1:03d}")
        info = {"scenes": [i + 1 for i in groups[b]], "texts": [texts[i] for i in groups[b]]}
        if os.path.exists(stem + ".json") and json.load(open(stem + ".json", encoding="utf-8")) == info:
            continue
        t = time.time()
        torch.manual_seed(1000 + b)
        wav, sr = say(info["texts"], stem, **recipe(b))
        sf.write(stem + ".wav", wav, sr)
        json.dump(info, open(stem + ".json", "w", encoding="utf-8"), ensure_ascii=False)
        audio = len(wav) / sr
        print(f"párrafo {b + 1} (escenas {info['scenes'][0]}-{info['scenes'][-1]}): "
              f"{audio:.1f}s de audio en {time.time() - t:.0f}s", flush=True)


if __name__ == "__main__":
    main()
