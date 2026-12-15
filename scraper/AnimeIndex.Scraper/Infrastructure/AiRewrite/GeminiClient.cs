using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AnimeIndex.Scraper.Infrastructure.AiRewrite;

/// <summary>
/// Thin wrapper over Google Gemini's generateContent endpoint (free tier).
/// Returns the model's raw text output; JSON parsing is the caller's job.
///
/// Two modes:
///   • Web search ON  → attaches the google_search tool for grounding. The API forbids
///                       responseMimeType=application/json alongside tools, so JSON is
///                       requested via the prompt and parsed tolerantly by the caller.
///   • Web search OFF → sets responseMimeType=application/json for a guaranteed JSON body.
///
/// Isolated on purpose: swapping providers later only touches this file.
/// </summary>
public class GeminiClient(
    IHttpClientFactory httpFactory,
    AiSettings settings,
    ILogger<GeminiClient> logger)
{
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models";

    /// <summary>
    /// Sends one prompt and returns the concatenated text of the first candidate.
    /// Throws on HTTP error, safety block, or empty response. Si el modelo
    /// principal agota su cuota free tier (429 — pasa a diario: Google recortó
    /// el límite a ~20 req/día en jul-2026 y las corridas de la noche quedaban
    /// sin IA), reintenta UNA vez con <see cref="AiSettings.FallbackModel"/>
    /// (Gemma: cuota separada y enorme, sin grounding).
    /// </summary>
    // Fallback descubierto vía ListModels cuando el configurado devuelve 404
    // (Google renombra los Gemma entre generaciones: gemma-3-27b-it dio 404 en
    // jul-2026 y todas las corridas cayeron a heurística). Se resuelve una vez
    // por proceso.
    private string? _resolvedFallback;

    public async Task<string> GenerateAsync(
        string systemInstruction,
        string userPrompt,
        bool useWebSearch,
        CancellationToken ct = default)
        => (await GenerateDetailedAsync(systemInstruction, userPrompt, useWebSearch, false, ct)).Text;

    /// <summary>
    /// Igual que <see cref="GenerateAsync"/> pero dice QUÉ modelo respondió y
    /// si respondió con grounding. Los callers que loguean el modelo tienen que
    /// usar esto: imprimir <c>settings.Model</c> miente cada vez que entra el
    /// fallback, y en sep-2026 eso ocultó que TODOS los rewrites corrían en
    /// Gemma.
    ///
    /// <paramref name="groundingEssential"/>: el grounding no es un extra sino
    /// el punto de la llamada (buscar un post real en X). Con eso en true, un
    /// 429 no baja a Gemma —que no tiene grounding y solo devolvería una URL
    /// inventada— sino que propaga para que el caller degrade.
    /// </summary>
    public async Task<GeminiResult> GenerateDetailedAsync(
        string systemInstruction,
        string userPrompt,
        bool useWebSearch,
        bool groundingEssential = false,
        CancellationToken ct = default)
    {
        // Las llamadas con grounding van al modelo que lo tiene en el free tier
        // (ver AiSettings.GroundingModel); si ese también da 429, el resto de la
        // cadena sigue igual que antes: sin grounding en el principal, o error
        // si el grounding es esencial.
        var model = useWebSearch && !string.IsNullOrWhiteSpace(settings.GroundingModel)
            ? settings.GroundingModel
            : settings.Model;
        try
        {
            return new GeminiResult(
                await GenerateWithModelAsync(model, systemInstruction, userPrompt, useWebSearch, ct),
                model, useWebSearch);
        }
        catch (GeminiQuotaException) when (useWebSearch && !groundingEssential)
        {
            // El 429 del free tier es del GROUNDING, no de la cuota diaria del
            // modelo: verificado el 5-sep-2026 sobre 40 corridas de news-cron —
            // toda llamada con google_search dio 429 (primera del día incluida,
            // post-reset) y la siguiente SIN grounding pasó en el mismo run,
            // segundos después. Antes de resignar el modelo bueno se reintenta
            // sin la herramienta: el grounding es "contexto extra si el artículo
            // viene flaco", no un requisito.
            logger.LogWarning(
                "Gemini {Model} sin cuota de grounding (429) — reintento SIN google_search en {Main}",
                model, settings.Model);
            try
            {
                return new GeminiResult(
                    await GenerateWithModelAsync(settings.Model, systemInstruction, userPrompt, false, ct),
                    settings.Model, false);
            }
            catch (GeminiQuotaException ungrounded)
            {
                // Sin grounding y IGUAL 429 → ahora sí es la cuota del modelo.
                return await FallbackAsync(systemInstruction, userPrompt, false, ungrounded, ct);
            }
        }
        catch (GeminiQuotaException) when (groundingEssential)
        {
            // Gemma no tiene grounding: mandarle esta llamada solo produce una
            // respuesta inventada que el caller descarta igual (8 de 8 corridas
            // → "la IA no encontró post de X usable"). Mejor decir la verdad.
            logger.LogWarning(
                "Gemini {Model} sin cuota de grounding (429) y esta llamada LO NECESITA — sin fallback",
                model);
            throw;
        }
        catch (GeminiQuotaException quota)
        {
            return await FallbackAsync(systemInstruction, userPrompt, useWebSearch, quota, ct);
        }
        catch (GeminiModelNotFoundException) when (model != settings.Model)
        {
            // Google retira modelos viejos: si el de grounding desaparece, la
            // llamada no puede quedarse sin respuesta por eso.
            logger.LogWarning("Gemini {Model} no existe (404) — sin grounding en {Main}", model, settings.Model);
            if (groundingEssential) throw;
            return new GeminiResult(
                await GenerateWithModelAsync(settings.Model, systemInstruction, userPrompt, false, ct),
                settings.Model, false);
        }
        catch (GeminiBlockedException blocked)
        {
            // Falso positivo del filtro de seguridad sobre una noticia de anime
            // normal. Gemma tiene otros umbrales, así que lo que un modelo
            // bloquea el otro suele escribirlo — y la diferencia entre que
            // conteste o no es un caption editorial completo contra el heurístico
            // pelado (caso real "Witch on the Holy Night", 10-sep-2026).
            logger.LogWarning(
                "Gemini {Model} bloqueó el prompt por seguridad — reintento en el modelo de respaldo. {Reason}",
                settings.Model, blocked.Message);
            return await FallbackAsync(systemInstruction, userPrompt, useWebSearch, blocked, ct);
        }
    }

    /// <summary>
    /// Reintento en el modelo de respaldo (Gemma: cuota separada, otros umbrales
    /// de seguridad, sin grounding). Lo disparan tanto el 429 de cuota como un
    /// bloqueo del filtro de seguridad. Sin fallback utilizable se propaga la
    /// excepción ORIGINAL —con el cuerpo que devolvió la API— en vez de una nueva
    /// que la tape.
    /// </summary>
    private async Task<GeminiResult> FallbackAsync(
        string systemInstruction, string userPrompt, bool useWebSearch,
        Exception original, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.FallbackModel)
            || string.Equals(settings.FallbackModel, settings.Model, StringComparison.OrdinalIgnoreCase))
            throw original;

        var fallback = _resolvedFallback ?? settings.FallbackModel;
        logger.LogWarning("Gemini {Model} no pudo responder — fallback a {Fallback}. Causa: {Causa}",
            settings.Model, fallback, original.Message);
        try
        {
            return new GeminiResult(
                await GenerateWithModelAsync(fallback, systemInstruction, userPrompt, useWebSearch, ct),
                fallback, false);
        }
        catch (GeminiModelNotFoundException) when (_resolvedFallback is null)
        {
            var discovered = await DiscoverFallbackModelAsync(ct);
            if (discovered is null
                || string.Equals(discovered, fallback, StringComparison.OrdinalIgnoreCase))
                throw;

            _resolvedFallback = discovered;
            logger.LogWarning(
                "Fallback {Fallback} no existe (404) — usando {Discovered} descubierto vía ListModels",
                fallback, discovered);
            return new GeminiResult(
                await GenerateWithModelAsync(discovered, systemInstruction, userPrompt, useWebSearch, ct),
                discovered, false);
        }
    }

    /// <summary>
    /// Pregunta a la API qué modelos Gemma existen HOY para esta key (GET
    /// ListModels) y elige el más grande instruction-tuned. Los Gemma son la
    /// familia con cuota free tier separada — el nombre exacto cambia entre
    /// generaciones, así que descubrirlo es más robusto que hardcodearlo.
    /// </summary>
    private async Task<string?> DiscoverFallbackModelAsync(CancellationToken ct)
    {
        try
        {
            var http = httpFactory.CreateClient("gemini");
            var body = await http.GetStringAsync(
                $"{BaseUrl}?key={Uri.EscapeDataString(settings.ApiKey)}&pageSize=1000", ct);
            return PickFallbackFromModelList(body);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "ListModels para descubrir el modelo de fallback falló");
            return null;
        }
    }

    /// <summary>
    /// Del JSON de ListModels, elige el mejor Gemma que soporte generateContent:
    /// instruction-tuned (-it) primero, después el de más parámetros (…27b/31b).
    /// Público estático para tests.
    /// </summary>
    public static string? PickFallbackFromModelList(string modelsJson)
    {
        using var doc = JsonDocument.Parse(modelsJson);
        if (!doc.RootElement.TryGetProperty("models", out var models)) return null;

        string? best = null;
        var bestRank = -1;
        foreach (var model in models.EnumerateArray())
        {
            var name = model.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (!name.Contains("gemma", StringComparison.OrdinalIgnoreCase)) continue;
            if (!model.TryGetProperty("supportedGenerationMethods", out var methods)
                || !methods.EnumerateArray().Any(m => m.GetString() == "generateContent"))
                continue;

            var id = name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : name;
            var size = System.Text.RegularExpressions.Regex.Match(id, @"(\d+)b");
            var rank = size.Success ? int.Parse(size.Groups[1].Value) : 0;
            if (id.EndsWith("-it", StringComparison.OrdinalIgnoreCase)) rank += 1000;

            if (rank > bestRank)
            {
                bestRank = rank;
                best = id;
            }
        }
        return best;
    }

    /// <summary>
    /// Una llamada con imágenes (JPEG/PNG inline, base64) y respuesta JSON, sin
    /// grounding. La usa el catálogo de planos del video largo (Gemini Vision sobre
    /// hojas de contacto). Ante 429 o bloqueo, el mismo respaldo que el texto (Gemma
    /// también lee imágenes).
    /// </summary>
    public async Task<GeminiResult> GenerateWithImagesAsync(
        string systemInstruction, string userPrompt, IReadOnlyList<GeminiImage> images, CancellationToken ct = default)
    {
        try
        {
            return new GeminiResult(
                await GenerateWithModelAsync(settings.Model, systemInstruction, userPrompt, false, ct, images),
                settings.Model, false);
        }
        catch (Exception ex) when (ex is GeminiQuotaException or GeminiBlockedException
                                   && !string.IsNullOrWhiteSpace(settings.FallbackModel)
                                   && !string.Equals(settings.FallbackModel, settings.Model, StringComparison.OrdinalIgnoreCase))
        {
            var fallback = _resolvedFallback ?? settings.FallbackModel;
            logger.LogWarning("Gemini {Model} no pudo responder (con imágenes) — fallback a {Fallback}. Causa: {Causa}",
                settings.Model, fallback, ex.Message);
            return new GeminiResult(
                await GenerateWithModelAsync(fallback, systemInstruction, userPrompt, false, ct, images), fallback, false);
        }
    }

    private async Task<string> GenerateWithModelAsync(
        string model,
        string systemInstruction,
        string userPrompt,
        bool useWebSearch,
        CancellationToken ct,
        IReadOnlyList<GeminiImage>? images = null)
    {
        // Los Gemma no soportan system_instruction, tools (grounding) ni JSON
        // mode nativo — se adapta el payload: instrucción fusionada al prompt
        // y JSON pedido por prompt (los callers ya lo piden y parsean tolerante).
        var isGemma = model.StartsWith("gemma", StringComparison.OrdinalIgnoreCase);

        var generationConfig = new Dictionary<string, object?>
        {
            ["temperature"] = settings.Temperature,
        };
        // Tools + structured-output MIME type are mutually exclusive in the Gemini API.
        if (!useWebSearch && !isGemma)
            generationConfig["responseMimeType"] = "application/json";

        var userText = isGemma ? $"{systemInstruction}\n\n---\n\n{userPrompt}" : userPrompt;
        var parts = new List<object>();
        foreach (var image in images ?? [])
            parts.Add(new { inline_data = new { mime_type = image.MimeType, data = Convert.ToBase64String(image.Data) } });
        parts.Add(new { text = userText });
        var payload = new Dictionary<string, object?>
        {
            ["contents"]         = new[] { new { role = "user", parts } },
            ["generationConfig"] = generationConfig,
        };
        if (!isGemma)
            payload["system_instruction"] = new { parts = new[] { new { text = systemInstruction } } };
        if (useWebSearch && !isGemma)
            payload["tools"] = new[] { new { google_search = new { } } };

        var json = JsonSerializer.Serialize(payload);
        var url  = $"{BaseUrl}/{model}:generateContent?key={Uri.EscapeDataString(settings.ApiKey)}";
        var http = httpFactory.CreateClient("gemini");

        // Retry only on 503 ("high demand") — that's transient. NOT on 429: that's a daily/quota
        // limit that won't clear in seconds, and retrying would just burn more of the free quota.
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
            {
                var text = ExtractText(body);
                logger.LogDebug("Gemini {Model} ok ({Chars} chars, websearch={Ws}, attempt={Attempt})",
                    model, text.Length, useWebSearch, attempt);
                return text;
            }

            var transient = resp.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable;
            if (transient && attempt < maxAttempts)
            {
                logger.LogDebug("Gemini {Model} {Code} (attempt {Attempt}) — retrying",
                    model, (int)resp.StatusCode, attempt);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                continue;
            }

            var message = $"Gemini {model} failed ({(int)resp.StatusCode}): {Truncate(body, 400)}";
            throw resp.StatusCode switch
            {
                System.Net.HttpStatusCode.TooManyRequests => new GeminiQuotaException(message),
                System.Net.HttpStatusCode.NotFound        => new GeminiModelNotFoundException(message),
                _                                         => new InvalidOperationException(message),
            };
        }
    }

    /// <summary>429 del free tier — dispara el fallback de modelo.</summary>
    private sealed class GeminiQuotaException(string message) : InvalidOperationException(message);

    /// <summary>404: el modelo no existe (Google lo renombró/retiró) — dispara el descubrimiento.</summary>
    private sealed class GeminiModelNotFoundException(string message) : InvalidOperationException(message);

    /// <summary>
    /// El filtro de seguridad de Gemini rechazó el prompt. NO es un error nuestro
    /// ni de cuota: es un falso positivo del clasificador sobre una noticia de
    /// anime perfectamente normal. Caso real del 10-sep-2026: "La película Witch
    /// on the Holy Night anuncia su estreno mundial" → PROHIBITED_CONTENT, y el
    /// reel salió con el caption pobre del heurístico.
    ///
    /// Vale la pena reintentar en el modelo de respaldo porque Gemma tiene otros
    /// umbrales de seguridad, así que lo que un modelo bloquea el otro suele
    /// escribirlo sin problema.
    /// </summary>
    private sealed class GeminiBlockedException(string message) : InvalidOperationException(message);

    /// <summary>Pulls candidates[0].content.parts[*].text out of the Gemini response envelope.</summary>
    private static string ExtractText(string responseBody)
    {
        using var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;

        if (root.TryGetProperty("promptFeedback", out var fb)
            && fb.TryGetProperty("blockReason", out var reason))
            throw new GeminiBlockedException($"Gemini blocked the prompt: {reason.GetString()}");

        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            throw new InvalidOperationException("Gemini returned no candidates");

        var sb = new StringBuilder();
        if (candidates[0].TryGetProperty("content", out var content)
            && content.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
                if (part.TryGetProperty("text", out var text))
                    sb.Append(text.GetString());
        }

        var result = StripCodeFences(sb.ToString());
        if (result.Length == 0)
            throw new InvalidOperationException("Gemini candidate had no text");
        return result;
    }

    /// <summary>
    /// Quita el fence markdown (```json … ```) que envuelve la respuesta cuando
    /// el modelo no soporta JSON mode nativo (Gemma, o Gemini con tools). Los
    /// callers hacen JsonDocument.Parse directo — sin esto, el fence rompe el
    /// parseo y la corrida cae a heurística. Público estático para tests.
    /// </summary>
    public static string StripCodeFences(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal)) return t;

        var firstNewline = t.IndexOf('\n');
        if (firstNewline < 0) return t;
        t = t[(firstNewline + 1)..];

        var closing = t.LastIndexOf("```", StringComparison.Ordinal);
        if (closing >= 0) t = t[..closing];
        return t.Trim();
    }

    /// <summary>
    /// Recorta la respuesta del modelo al primer objeto JSON BALANCEADO, quitando
    /// antes el fence markdown. Gemma envuelve el JSON en prosa (respuestas que
    /// arrancan con "*…"), y hasta Gemini con JSON mode devolvió texto extra
    /// después del objeto (visto en prod 16-17 jul-2026: la decisión de video
    /// parseaba crudo y caía a la heurística en 4 corridas).
    ///
    /// El balanceo importa: la versión vieja tomaba del primer '{' al ÚLTIMO '}'
    /// y eso se rompe cuando la prosa trae MÁS de una llave — que es siempre el
    /// caso con grounding (useWebSearch), donde el modelo devuelve un plan en
    /// markdown con el JSON entre backticks y encima repite el esquema. Resultado
    /// en prod: `{"url": null}` + backtick + el resto → JsonReaderException, y la
    /// búsqueda del video en X falló en 13 de 13 corridas (17-21 ago-2026).
    ///
    /// Se prueba cada '{' hasta encontrar uno que cierre balanceado (respetando
    /// strings y escapes). Sin objeto JSON devuelve el texto tal cual (el Parse
    /// del caller falla y maneja el error). Público estático para tests.
    /// </summary>
    public static string ExtractJsonObject(string text)
    {
        var t = StripCodeFences(text);

        for (var start = t.IndexOf('{'); start >= 0; start = t.IndexOf('{', start + 1))
        {
            var end = FindMatchingBrace(t, start);
            if (end > start) return t[start..(end + 1)];
        }
        return t;
    }

    /// <summary>
    /// Índice del '}' que cierra el '{' de <paramref name="start"/>, o -1 si el
    /// objeto queda abierto. Ignora las llaves que viven dentro de un string JSON
    /// (y los caracteres escapados dentro de ese string).
    /// </summary>
    private static int FindMatchingBrace(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];

            if (escaped) { escaped = false; continue; }
            if (c == '\\' && inString) { escaped = true; continue; }
            if (c == '"') { inString = !inString; continue; }
            if (inString) continue;

            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i;
        }
        return -1;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}

/// <summary>
/// Respuesta del modelo junto con QUIÉN la produjo: <paramref name="Model"/> es
/// el modelo que realmente contestó (puede ser el fallback) y
/// <paramref name="Grounded"/> dice si salió con google_search. Existe para que
/// los logs no afirmen el modelo configurado cuando contestó otro.
/// </summary>
public sealed record GeminiResult(string Text, string Model, bool Grounded);

/// <summary>Imagen que viaja inline en el pedido (image/jpeg o image/png).</summary>
public sealed record GeminiImage(string MimeType, byte[] Data);
