#!/usr/bin/env bash
# Instala ffmpeg y ffprobe sin depender de los mirrors de Ubuntu.
#
# `apt-get install ffmpeg` baja ~70 MB en 60 paquetes. Suele tardar 15-60 s,
# pero el 22 y 23-dic-2026 el mirror se arrastró a 64 kB/s: 5 corridas tardaron
# entre 11 y 20 minutos y dos se cancelaron por el límite del job sin publicar.
#
# Acá se baja UN archivo compilado desde GitHub Releases (la misma red que el
# runner), con versión fija y SHA-256 verificado. Si la descarga se arrastra, se
# corta y se reintenta; apt queda de último recurso, también con tope.
#
# Actualizar: usar el release del último día de un mes (los demás se borran a
# las dos semanas) y cambiar URL y SHA256 juntos.
set -u

URL="${FFMPEG_URL:-https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-11-30-12-45/ffmpeg-n8.1.3-1018-g945159fc5b-linux64-gpl-8.1.tar.xz}"
SHA256="${FFMPEG_SHA256:-3bd3f0fbc19de29dc1ab395ca8539cd4f202d6a95be6a7ff7a8e2ddb966f92da}"
APT_MAX_SECONDS="${APT_MAX_SECONDS:-240}"
DEST="$RUNNER_TEMP/ffmpeg-static"

# Lo que usan los reels: si a un binario le falta algo, no sirve aunque arranque.
usable() { # ffmpeg ffprobe
  local filters encoders name
  "$2" -version > /dev/null 2>&1 || return 1
  filters=$("$1" -hide_banner -filters 2> /dev/null) || return 1
  encoders=$("$1" -hide_banner -encoders 2> /dev/null) || return 1
  for name in subtitles loudnorm zoompan overlay; do
    grep -qE "[[:space:]]${name}[[:space:]]" <<< "$filters" || { echo "Falta el filtro $name"; return 1; }
  done
  for name in libx264 aac; do
    grep -qE "[[:space:]]${name}[[:space:]]" <<< "$encoders" || { echo "Falta el encoder $name"; return 1; }
  done
}

from_release() {
  local archive="$RUNNER_TEMP/ffmpeg.tar.xz"
  # Menos de 1 MB/s durante 10 s seguidos = trabada: se corta y se reintenta.
  curl -fsSL --connect-timeout 10 --max-time 75 --speed-limit 1000000 --speed-time 10 \
    -o "$archive" "$URL" || return 1
  echo "$SHA256  $archive" | sha256sum --check --status || { echo "::warning::La huella de ffmpeg no coincide"; return 1; }
  rm -rf "$DEST" && mkdir -p "$DEST" || return 1
  tar -xJf "$archive" -C "$DEST" --strip-components=1 --wildcards '*/bin/ffmpeg' '*/bin/ffprobe' || return 1
  rm -f "$archive"
  usable "$DEST/bin/ffmpeg" "$DEST/bin/ffprobe"
}

for attempt in 1 2; do
  if from_release; then
    echo "$DEST/bin" >> "$GITHUB_PATH"
    echo "ffmpeg listo en ${SECONDS}s (release, intento $attempt)"
    "$DEST/bin/ffmpeg" -version | head -1
    exit 0
  fi
  echo "::warning::No se pudo usar el ffmpeg del release (intento $attempt)"
done

# El tope va dentro de sudo: sin root, timeout no puede cortar procesos de root.
if sudo timeout -k 10 "$APT_MAX_SECONDS" bash -c 'apt-get update && apt-get install -y ffmpeg' \
   && usable ffmpeg ffprobe; then
  echo "ffmpeg listo en ${SECONDS}s (apt)"
  exit 0
fi

echo "::error::No se pudo instalar ffmpeg ni desde GitHub ni con apt"
exit 1
