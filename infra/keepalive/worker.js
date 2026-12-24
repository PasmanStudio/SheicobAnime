/**
 * Keep-alive del API de SheicobAnime en Render (plan free).
 *
 * Corre por Cron Trigger de Cloudflare (ver wrangler.jsonc). Su único trabajo
 * es que la instancia no llegue a los 15 min de inactividad que la duermen.
 *
 * Detalle que importa: cuando la instancia está dormida, el PRIMER request no
 * la despierta a tiempo — el edge de Render devuelve 502/503 mientras arranca
 * el contenedor, y el arranque medido tarda 20-36 s. Por eso el ping reintenta
 * en vez de darse por vencido: el intento fallido es justamente el que dispara
 * el arranque, y el siguiente la encuentra viva. El keep-alive viejo en GitHub
 * Actions hacía un `curl` único y contaba como "fallido" exactamente esos
 * despertares (2 de los últimos 22 runs terminaron en `curl: (22) ... 503`).
 *
 * Segundo trabajo (dic-2026): disparar las corridas de noticias de Instagram a
 * su hora. Ver `dispatchNews`.
 */

// Tiene que ser IDÉNTICO al cron de wrangler.jsonc: Cloudflare manda en
// `event.cron` la expresión que disparó, y así se distingue del keep-alive.
const NEWS_CRON = "0 1,3,11,13,15,17,19,21,23 * * *";

// Horarios fijos (12, 14, 16 y 20 h de Argentina): publican siempre que haya una
// noticia con video. En los demás la corrida es "express": publica solo si un
// canal oficial japonés acaba de subir un anuncio fuerte. Los mismos 4 que el
// cron de respaldo de news-cron.yml.
const NEWS_SLOTS_UTC = [15, 17, 19, 23];

export function newsFormat(scheduledTime) {
  return NEWS_SLOTS_UTC.includes(new Date(scheduledTime).getUTCHours()) ? "reel" : "express";
}

const NEWS_DISPATCH_URL =
  "https://api.github.com/repos/PasmanStudio/SheicobAnime/actions/workflows/news-cron.yml/dispatches";

const ATTEMPT_TIMEOUTS_MS = [10_000, 25_000, 25_000];
const BACKOFF_MS = [1_000, 3_000];

async function ping(url, timeoutMs) {
  const started = Date.now();
  const res = await fetch(url, {
    headers: { "User-Agent": "SheicobAnime-KeepAlive/2.0" },
    signal: AbortSignal.timeout(timeoutMs),
  });
  return { status: res.status, ok: res.ok, ms: Date.now() - started };
}

async function wake(baseUrl) {
  let last = null;
  for (let attempt = 0; attempt < ATTEMPT_TIMEOUTS_MS.length; attempt++) {
    try {
      const r = await ping(`${baseUrl}/health`, ATTEMPT_TIMEOUTS_MS[attempt]);
      last = r;
      if (r.ok) return { ...r, attempts: attempt + 1, coldStart: attempt > 0 };
    } catch (err) {
      last = { status: 0, ok: false, ms: -1, error: String(err && err.message) };
    }
    if (attempt < ATTEMPT_TIMEOUTS_MS.length - 1) {
      await new Promise((r) => setTimeout(r, BACKOFF_MS[attempt]));
    }
  }
  return { ...last, attempts: ATTEMPT_TIMEOUTS_MS.length, coldStart: true };
}

/**
 * Calienta las rutas calientes. Best-effort puro: si fallan no pasa nada, el
 * objetivo (proceso vivo) ya se cumplió en `wake`.
 */
async function warm(baseUrl, paths) {
  const results = {};
  await Promise.all(
    paths.map(async (path) => {
      try {
        const r = await ping(`${baseUrl}${path}`, 25_000);
        results[path] = `${r.status} in ${r.ms}ms`;
      } catch (err) {
        results[path] = `error: ${String(err && err.message)}`;
      }
    }),
  );
  return results;
}

async function run(env) {
  const baseUrl = (env.API_BASE_URL || "").replace(/\/$/, "");
  if (!baseUrl) {
    console.error(JSON.stringify({ event: "keepalive_misconfigured", reason: "API_BASE_URL vacío" }));
    return { ok: false, reason: "API_BASE_URL vacío" };
  }

  const health = await wake(baseUrl);
  const paths = (env.WARM_PATHS || "")
    .split(",")
    .map((p) => p.trim())
    .filter(Boolean);
  const warmed = health.ok && paths.length > 0 ? await warm(baseUrl, paths) : {};

  // Log estructurado → queda en Workers Logs (observability habilitado). Es la
  // serie temporal que antes no existía: permite ver desde afuera cuántos
  // despertares hubo y cuánto tarda realmente un cold start.
  const line = { event: "keepalive", ...health, warmed };
  if (health.ok) console.log(JSON.stringify(line));
  else console.error(JSON.stringify(line));

  return { ok: health.ok, health, warmed };
}

/**
 * Dispara `news-cron.yml` por workflow_dispatch.
 *
 * El cron de GitHub Actions se fue atrasando hasta pasar las 10 horas: en
 * dic-2026 los horarios de 10 a 20 h de Argentina corrían entre la 1 y las 9. Un
 * workflow_dispatch, en cambio, arranca en segundos.
 *
 * Sin GITHUB_DISPATCH_TOKEN no hace nada: el cron de GitHub sigue como respaldo
 * (ver el job `gate` de news-cron.yml).
 *
 * Solo se reintenta ante 429 o 503, que son rechazos. Un timeout, 500, 502 o 504
 * NO se reintenta: GitHub pudo haber aceptado el pedido y saldrían dos
 * publicaciones.
 */
async function dispatchNews(env, format) {
  if (!env.GITHUB_DISPATCH_TOKEN) {
    console.warn(JSON.stringify({ event: "news_dispatch_skipped", reason: "sin GITHUB_DISPATCH_TOKEN" }));
    return false;
  }

  let status = 0;
  let error;
  for (let attempt = 1; attempt <= 3; attempt++) {
    try {
      const res = await fetch(NEWS_DISPATCH_URL, {
        method: "POST",
        headers: {
          Authorization: `Bearer ${env.GITHUB_DISPATCH_TOKEN}`,
          Accept: "application/vnd.github+json",
          "Content-Type": "application/json",
          "User-Agent": "SheicobAnime-NewsTrigger/1.0",
          "X-GitHub-Api-Version": "2022-11-28",
        },
        body: JSON.stringify({ ref: "main", inputs: { format, origin: "cloudflare" } }),
        signal: AbortSignal.timeout(15_000),
      });
      status = res.status;
      if (res.ok) {
        console.log(JSON.stringify({ event: "news_dispatch", format, status, attempt }));
        return true;
      }
      if (status !== 503 && status !== 429) break;
    } catch (err) {
      error = String(err && err.message);
      break;
    }
    if (attempt < 3) await new Promise((r) => setTimeout(r, 5_000));
  }
  // 401/403 = token vencido o sin permiso de Actions.
  console.error(JSON.stringify({ event: "news_dispatch_failed", status, error }));
  return false;
}

export default {
  async scheduled(event, env, ctx) {
    ctx.waitUntil(event.cron === NEWS_CRON ? dispatchNews(env, newsFormat(event.scheduledTime)) : run(env));
  },

  // Invocación manual, para probar sin esperar al cron.
  //
  // Defensa en profundidad: `workers_dev` está en false, así que en condiciones
  // normales este handler no es alcanzable. Igual pide un secreto, porque una
  // ruta agregada por error en el dashboard no debería convertir esto en un
  // botón anónimo para quemar las horas de instancia de Render.
  //
  // Setear con: wrangler secret put KEEPALIVE_TRIGGER_SECRET
  // Llamar con: curl -H "x-keepalive-secret: <valor>" <url>
  async fetch(request, env) {
    const expected = env.KEEPALIVE_TRIGGER_SECRET;
    if (!expected || request.headers.get("x-keepalive-secret") !== expected) {
      return new Response("Not found", { status: 404 });
    }

    const result = await run(env);
    return new Response(JSON.stringify(result, null, 2), {
      status: result.ok ? 200 : 503,
      headers: { "Content-Type": "application/json" },
    });
  },
};
