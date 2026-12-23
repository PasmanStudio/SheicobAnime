#!/usr/bin/env bash
# Deja lista una salida a internet que YouTube NO bloquee, sin intervención.
#
# El "Sign in to confirm you're not a bot" es por IP y es todo o nada: en 28
# corridas del 15 al 22-dic-2026 ninguna mezcló descargas buenas con bloqueos.
# Por eso se prueba la IP con un video real ANTES de gastar noticias, y si está
# bloqueada se reinicia el túnel de WARP por otro puerto para buscar otra. Con
# cada IP se prueba también sin cookies: un jar vencido no tiene que estorbar.
#
# Escribe en $GITHUB_ENV: YTDLP_PROXY, YTDLP_COOKIES y YT_EGRESS (ok | blocked).
# Siempre sale con 0: qué hacer con un "blocked" lo decide el workflow.
set -u

MAX_IPS="${MAX_IPS:-5}"
BUDGET_SECONDS="${BUDGET_SECONDS:-180}"
WARP_WAIT_SECONDS="${WARP_WAIT_SECONDS:-20}"
# Dos videos: si el primero se borra o se restringe, decide el segundo.
PROBE_VIDEOS="${PROBE_VIDEOS:-81NKxsWgdvM jNQXAC9IVRw}"
# Puertos UDP en los que atiende WARP (2408 es el normal).
WARP_PORTS=(2408 500 1701 4500)
SOCKS="socks5h://127.0.0.1:1080"
COOKIES_FILE="$RUNNER_TEMP/yt-cookies.txt"

cd "$RUNNER_TEMP" || exit 0

finish() { # estado proxy cookies
  {
    echo "YT_EGRESS=$1"
    echo "YTDLP_PROXY=$2"
    echo "YTDLP_COOKIES=$3"
  } >> "$GITHUB_ENV"
  echo "Salida a YouTube: $1 (cookies: $([ -n "$3" ] && echo sí || echo no))"
  exit 0
}

# 0 = YouTube responde, 1 = bot-check, 2 = no se pudo saber.
probe() { # proxy cookies
  local args=(--simulate --quiet --no-warnings --js-runtimes node --socket-timeout 15) out video
  [ -n "$1" ] && args+=(--proxy "$1")
  if [ -n "$2" ]; then
    # Copia: yt-dlp reescribe el jar, y una prueba no tiene que tocar el original.
    cp "$2" probe-cookies.txt
    args+=(--cookies probe-cookies.txt)
  fi
  for video in $PROBE_VIDEOS; do
    if out=$(timeout 40 yt-dlp "${args[@]}" "https://www.youtube.com/watch?v=$video" 2>&1); then
      return 0
    fi
    case "$out" in *"Sign in to confirm"*bot*) return 1 ;; esac
    echo "  prueba con $video no concluyente: $(printf '%s' "$out" | tail -n 1 | cut -c1-160)"
  done
  return 2
}

start_warp() { # puerto
  pkill -f '[w]ireproxy -c' 2>/dev/null || true
  sleep 1
  sed -E "s/^([[:space:]]*Endpoint[[:space:]]*=.*:)[0-9]+[[:space:]]*$/\1$1/" wp-base.conf > wp.conf
  nohup ./wireproxy -c wp.conf > wireproxy.log 2>&1 &
  local deadline=$((SECONDS + WARP_WAIT_SECONDS))
  while [ "$SECONDS" -lt "$deadline" ]; do
    WARP_IP=$(curl -s -m 5 --proxy "$SOCKS" https://ifconfig.me || true)
    [ -n "$WARP_IP" ] && return 0
    sleep 1
  done
  return 1
}

COOKIES=""
if [ -n "${YOUTUBE_COOKIES:-}" ]; then
  (umask 077 && printf '%s' "$YOUTUBE_COOKIES" > "$COOKIES_FILE")
  COOKIES="$COOKIES_FILE"
fi

if [ -z "${WARP_WIREGUARD_CONFIG:-}" ]; then
  echo "::warning::Falta el secret WARP_WIREGUARD_CONFIG — YouTube va a bloquear al runner"
  finish blocked "" "$COOKIES"
fi

if [ ! -x ./wireproxy ]; then
  # Versión pineada con URL directa (la API de releases devolvía null desde CI).
  curl -sL -o wireproxy.tar.gz \
    "https://github.com/whyvl/wireproxy/releases/download/v1.1.2/wireproxy_linux_amd64.tar.gz"
  tar -xzf wireproxy.tar.gz
fi
(umask 077 && printf '%s\n\n[Socks5]\nBindAddress = 127.0.0.1:1080\n' "$WARP_WIREGUARD_CONFIG" | tr -d '\r' > wp-base.conf)

UNSURE=""
START=$SECONDS
for ((i = 0; i < MAX_IPS; i++)); do
  if [ $((SECONDS - START)) -ge "$BUDGET_SECONDS" ]; then
    echo "se agotaron los $BUDGET_SECONDS s para buscar IP"
    break
  fi
  port=${WARP_PORTS[$((i % ${#WARP_PORTS[@]}))]}
  if ! start_warp "$port"; then
    echo "intento $((i + 1)) (puerto $port): WARP no respondió"
    continue
  fi
  UNSURE=""
  echo "intento $((i + 1)) (puerto $port): WARP arriba, IP de salida $WARP_IP"

  for jar in ${COOKIES:+"$COOKIES"} ""; do
    probe "$SOCKS" "$jar"
    case $? in
      0) finish ok "$SOCKS" "$jar" ;;
      1) echo "  bloqueada $([ -n "$jar" ] && echo con || echo sin) cookies" ;;
      *) UNSURE=1 ;;
    esac
  done
done

# Prueba no concluyente (videos de prueba caídos, yt-dlp roto): no es un bloqueo
# demostrado, así que se sigue con el túnel en vez de relanzar en vano.
if [ -n "$UNSURE" ]; then
  echo "::warning::No se pudo comprobar si YouTube bloquea esta IP — se sigue igual"
  finish ok "$SOCKS" "$COOKIES"
fi

if curl -s -m 5 --proxy "$SOCKS" https://ifconfig.me > /dev/null; then
  finish blocked "$SOCKS" "$COOKIES"
fi
finish blocked "" "$COOKIES"
