"""Comparación de modelos de voz con la voz clonada del canal (17-dic-2026).

Uso: python bench.py <modelo> <ref.wav> <ref.txt> <textos.json> <carpeta-salida>
Modelos: qwen3, voxcpm2, chatterbox-v3, chatterbox-latam, cosyvoice3.
Deja <salida>/<modelo>/<id>.wav y <salida>/<modelo>/tiempos.json (segundos de
audio, segundos de cómputo, error si lo hubo). Un modelo que no carga no frena a
los demás: el workflow corre uno por job.
"""
import json
import os
import sys
import time
import traceback


def log(msg):
    print(f"bench: {msg}", flush=True)


def qwen3(ref_wav, ref_txt):
    import torch
    from qwen_tts import Qwen3TTSModel
    torch.set_num_threads(os.cpu_count() or 4)
    model = Qwen3TTSModel.from_pretrained("Qwen/Qwen3-TTS-12Hz-1.7B-Base", device_map="cpu",
                                          dtype=torch.float32, attn_implementation="sdpa")
    prompt = model.create_voice_clone_prompt(ref_audio=ref_wav, ref_text=ref_txt, x_vector_only_mode=False)

    def say(text):
        wavs, sr = model.generate_voice_clone(text=text, language="Spanish", voice_clone_prompt=prompt)
        return wavs[0], sr
    return say


def voxcpm2(ref_wav, ref_txt):
    from voxcpm import VoxCPM
    model = VoxCPM.from_pretrained("openbmb/VoxCPM2", load_denoiser=False)
    sr = model.tts_model.sample_rate

    def say(text):
        wav = model.generate(text=text, prompt_wav_path=ref_wav, prompt_text=ref_txt,
                             reference_wav_path=ref_wav, cfg_value=2.0, inference_timesteps=10)
        return wav, sr
    return say


def _chatterbox(latam):
    def build(ref_wav, ref_txt):
        import inspect
        from chatterbox.mtl_tts import ChatterboxMultilingualTTS
        try:
            m = ChatterboxMultilingualTTS.from_pretrained(device="cpu", t3_model="v3")
        except TypeError:
            log("from_pretrained no acepta t3_model: se usa el multilingüe por defecto")
            m = ChatterboxMultilingualTTS.from_pretrained(device="cpu")
        if latam:
            from huggingface_hub import snapshot_download
            path = snapshot_download("ResembleAI/Chatterbox-Multilingual-es-mx-latam")
            files = [os.path.relpath(os.path.join(d, f), path) for d, _, fs in os.walk(path) for f in fs]
            log(f"archivos del afinado LatAm: {files}")
            t3 = [f for f in files if f.endswith(".safetensors") and "t3" in f.lower()] \
                or [f for f in files if f.endswith(".safetensors")]
            if not t3:
                raise RuntimeError("el repo LatAm no trae un .safetensors para el T3")
            from safetensors.torch import load_file
            state = load_file(os.path.join(path, t3[0]))
            missing, unexpected = m.t3.load_state_dict(state, strict=False)
            log(f"T3 LatAm {t3[0]}: faltan {len(missing)}, sobran {len(unexpected)}")
        params = inspect.signature(m.generate).parameters
        log(f"generate{tuple(params)}")
        cfg_name = "cfg_weight" if "cfg_weight" in params else "cfg"

        def say(text):
            wav = m.generate(text, language_id="es", audio_prompt_path=ref_wav,
                             exaggeration=0.5, **{cfg_name: 0.3})
            return wav.squeeze(0).cpu().numpy(), m.sr
        return say
    return build


def cosyvoice3(ref_wav, ref_txt):
    sys.path.insert(0, os.environ["COSYVOICE_DIR"])
    sys.path.insert(0, os.path.join(os.environ["COSYVOICE_DIR"], "third_party", "Matcha-TTS"))
    from cosyvoice.cli.cosyvoice import AutoModel
    cv = AutoModel(model_dir=os.environ["COSYVOICE_MODEL"])
    prompt_text = "You are a helpful assistant.<|endofprompt|>" + ref_txt

    def say(text):
        import numpy as np
        parts = [j["tts_speech"].squeeze(0).cpu().numpy()
                 for j in cv.inference_zero_shot(text, prompt_text, ref_wav, stream=False)]
        return np.concatenate(parts), cv.sample_rate
    return say


MODELS = {"qwen3": qwen3, "voxcpm2": voxcpm2, "chatterbox-v3": _chatterbox(False),
          "chatterbox-latam": _chatterbox(True), "cosyvoice3": cosyvoice3}


def main():
    name, ref_wav, ref_txt_path, texts_path, out = sys.argv[1:6]
    import soundfile as sf
    with open(ref_txt_path, encoding="utf-8") as f:
        ref_txt = f.read().strip()
    with open(texts_path, encoding="utf-8") as f:
        items = json.load(f)["items"]
    folder = os.path.join(out, name)
    os.makedirs(folder, exist_ok=True)
    report = {"model": name, "items": []}
    t0 = time.time()
    try:
        say = MODELS[name](ref_wav, ref_txt)
        report["load_seconds"] = round(time.time() - t0, 1)
        log(f"{name} cargado en {report['load_seconds']}s")
        for item in items:
            t = time.time()
            try:
                wav, sr = say(item["text"])
                path = os.path.join(folder, item["id"] + ".wav")
                sf.write(path, wav, sr)
                audio = len(wav) / sr
                entry = {"id": item["id"], "audio_seconds": round(audio, 2), "compute_seconds": round(time.time() - t, 1)}
                log(f"{item['id']}: {audio:.1f}s de audio en {entry['compute_seconds']}s")
            except Exception as ex:  # un texto que falla no corta los otros
                entry = {"id": item["id"], "error": f"{type(ex).__name__}: {ex}"}
                log(f"{item['id']} falló: {entry['error']}\n{traceback.format_exc()}")
            report["items"].append(entry)
    except Exception as ex:
        report["error"] = f"{type(ex).__name__}: {ex}"
        log(f"{name} no cargó: {report['error']}\n{traceback.format_exc()}")
    with open(os.path.join(folder, "tiempos.json"), "w", encoding="utf-8") as f:
        json.dump(report, f, ensure_ascii=False, indent=1)
    return 0


if __name__ == "__main__":
    sys.exit(main())
