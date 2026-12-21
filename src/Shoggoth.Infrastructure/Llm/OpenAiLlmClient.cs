using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Infrastructure.Llm;

/// <summary>
/// Клиент v1/chat/completions (OpenAI-compatible), SSE-стриминг (DESIGN.md §5.1).
/// Основной эндпоинт — chat/completions; дополнительно /tokenize (ITokenCounter —
/// точный бюджет компакции, QP-паттерн; отсутствие эндпоинта деградирует в null).
/// Шов для тестов: инъекция HttpMessageHandler (паттерн ICompletionSource, §16.2).
/// </summary>
public sealed partial class OpenAiLlmClient : ILlmClient, ITokenCounter, IContextProber, IDisposable
{
    /// <summary>
    /// Дефолтный idle-таймаут стрима: нет данных 120с — обрыв (волна 2, P2-6).
    /// Значение — из <see cref="HostRuntimeOptions.DefaultLlmStreamIdleTimeoutSeconds"/>
    /// (единый источник с настройкой config/settings.json).
    /// </summary>
    public static readonly TimeSpan DefaultIdleTimeout =
        TimeSpan.FromSeconds(HostRuntimeOptions.DefaultLlmStreamIdleTimeoutSeconds);

    private readonly HttpClient _http;
    private readonly bool _gateway;
    private readonly bool _disposeHttp;
    private readonly TimeSpan _idleTimeout;

    /// <summary>
    /// MULTIMODAL (волна 1): resolver data-root-относительного пути вложения в
    /// байты ( host провязывает с data-каталогом + песочницей). Null — вложения
    /// не инлайнятся (деградируют в заглушку). Читается ТОЛЬКО когда endpoint
    /// имеет зрение (request.AllowImages) — без зрения файл не открываем.
    /// </summary>
    private readonly Func<string, byte[]?>? _attachmentResolver;

    public OpenAiLlmClient(
        string baseUrl,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        TimeSpan? idleTimeout = null,
        Func<string, byte[]?>? attachmentResolver = null,
        string? apiKey = null,
        bool gateway = false)
    {
        _gateway = gateway;
        _http = handler is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = !gateway })
                                : new HttpClient(handler, disposeHandler: false);
        _disposeHttp = handler is null;
        _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        // ResponseHeadersRead ограничивает отправку и ожидание заголовков.
        // Внешний токен хода действует на всех этапах, включая чтение SSE.
        if (gateway)
        {
            var headersTimeout = timeout ?? TimeSpan.FromSeconds(HostRuntimeOptions.DefaultGatewayHeadersTimeoutSeconds);
            if (headersTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
            _http.Timeout = headersTimeout;
        }
        else if (timeout.HasValue)
        {
            _http.Timeout = timeout.Value;
        }

        // Bearer-авторизация (OpenRouter/прокси с токеном). Пустой ключ —
        // заголовок не ставим (локальные серверы без авторизации).
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation(
                "Authorization", "Bearer " + apiKey);
        }

        // Idle-таймаут стрима: null — дефолт 120с; <= 0 — ВЫКЛ (конфиг -1:
        // ждать сколько нужно; отмена хода всё равно убивает запрос).
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _attachmentResolver = attachmentResolver;
    }

    public IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_gateway && request.Assignment is null)
            return StreamPooledGatewayAsync(request, cancellationToken);

        return StreamCoreAsync(request, cancellationToken);
    }

    // В общем пуле новый POST создаёт новое задание даже при обрыве до первого чанка.
    // Сообщаем об этом до сетевых повторов и повторов хода. Для адресной отправки
    // исход определяет SlotManager по маркеру ExactSlot и подтверждённому отказу.
    private async IAsyncEnumerable<LlmChunk> StreamPooledGatewayAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = StreamCoreAsync(request, cancellationToken).GetAsyncEnumerator();
        while (true)
        {
            bool moved;
            try
            {
                moved = await stream.MoveNextAsync();
            }
            catch (Exception ex) when (IsUnknownGatewayOutcome(ex, cancellationToken))
            {
                throw new UnknownGenerationException(ex);
            }
            if (!moved) yield break;
            yield return stream.Current;
        }
    }

    private static bool IsUnknownGatewayOutcome(Exception error, CancellationToken token) =>
        error switch
        {
            LlmStreamErrorException => false, // Явная ошибка движка уже содержит диагностику.
            OperationCanceledException => !token.IsCancellationRequested,
            LlmHttpStatusException status => status.StatusCode is 408 or >= 500,
            HttpRequestException or IOException or LlmStreamTruncatedException or LlmStreamTimeoutException => true,
            _ => false,
        };

    private async IAsyncEnumerable<LlmChunk> StreamCoreAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var assignment = request.Assignment;
        if (assignment is not null && !_gateway)
            throw new InvalidOperationException("Адрес слота разрешён только на шлюзе.");
        var path = assignment is null ? "chat/completions" : $"slots/{assignment.Id}/chat/completions";
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(BuildPayload(request)),
                Encoding.UTF8,
                "application/json"),
        };

        if (assignment is not null)
        {
            httpRequest.Headers.Add("X-Shoggoth-Slot-Generation", assignment.Generation);
            if (assignment.LoadModel) httpRequest.Headers.Add("X-Shoggoth-Load-Model", "1");
            assignment.Begin(cancellationToken);
        }
        using var response = assignment is null
            ? await SendForStreamAsync(httpRequest, request.ReportGatewayPosition, cancellationToken)
            : await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Статуса достаточно для диагностики, тело ошибки может зависнуть.
            if (_gateway && response.StatusCode == System.Net.HttpStatusCode.GatewayTimeout)
                throw new LlmHttpStatusException(504, "Шлюз вернул HTTP 504.");

            // Тело ошибки сервера — ценная диагностика (400 с описанием проблемы
            // запроса); без него остаётся только «StatusCode: 400».
            var body = _gateway
                ? await ReadGatewayErrorAsync(response, cancellationToken)
                : await response.Content.ReadAsStringAsync(cancellationToken);
            if (_gateway && response.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                && AllGatewaySlotsBusy(body))
            {
                throw new LlmHttpStatusException(429, "HTTP 429. Все слоты модели на шлюзе заняты.")
                {
                    GatewayBusyRetryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero,
                };
            }

            var snippet = body.Length > 500 ? body[..500] : body;
            if (assignment is not null && response.StatusCode == System.Net.HttpStatusCode.Conflict
                && RejectedBeforeDispatch(body))
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.Zero;
                throw new SlotRejectedException(delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
            }
            throw new LlmHttpStatusException(
                (int)response.StatusCode,
                $"LLM-сервер вернул HTTP {(int)response.StatusCode}: {snippet}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        // Idle-таймаут стрима (волна 2, P2-6): HttpClient.Timeout с
        // ResponseHeadersRead покрывает только получение заголовков — зависший
        // SSE-стрим после заголовков висел бы вечно, удерживая слот.
        // _idleTimeout <= 0 — таймаут выключен настройкой (config/settings.json, -1).
        Guid? requestId = _gateway
            && response.Headers.TryGetValues("X-Request-Id", out var ids)
            && Guid.TryParseExact(ids.FirstOrDefault(), "D", out var parsedId)
                ? parsedId : null;
        var sawDone = false;
        var sawFinishReason = false;
        while (true)
        {
            string? line;
            try
            {
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (_idleTimeout > TimeSpan.Zero)
                {
                    idleCts.CancelAfter(_idleTimeout);
                }
                line = await reader.ReadLineAsync(idleCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LlmStreamTimeoutException(
                    $"LLM-стрим молчит {_idleTimeout.TotalSeconds:F0}с — соединение оборвано");
            }

            if (line is null)
            {
                break; // EOF
            }

            // Строгий SSE допускает и "data:{...}" без пробела — принимаем оба
            // варианта (иначе поток с сервером без пробела «оборвётся» без
            // finish_reason и ход завершится ошибкой).
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line["data:".Length..].TrimStart(' ');
            if (data == "[DONE]")
            {
                sawDone = true;
                break;
            }

            foreach (var chunk in ParseChunks(data, requestId, assignment is not null))
            {
                if (chunk.Kind == LlmChunkKind.Final && chunk.FinishReason is not null
                    && (assignment is null || !string.IsNullOrWhiteSpace(chunk.FinishReason)))
                {
                    sawFinishReason = true;
                }

                yield return chunk.Usage is { } usage
                    ? chunk with { Usage = usage with { ToolBytes = ToolArrayBytes(request.Tools) } }
                    : chunk;
            }
        }

        // Детекция обрыва стрима (волна 2, P2-5): EOF без [DONE] и без
        // finish_reason — частичный ответ не должен молча становиться «финальным».
        if (!sawDone && !sawFinishReason)
        {
            throw new LlmStreamTruncatedException(
                "LLM-стрим оборвался без finish_reason (EOF без [DONE])");
        }
    }

    // ResponseHeadersRead уже остановил HTTP-таймер. Не держим слот ради
    // диагностики и не разбираем обрезанный JSON как разрешение на повтор.
    private async Task<string> ReadGatewayErrorAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var limit = TimeSpan.FromSeconds(5);
        deadline.CancelAfter(_http.Timeout < limit ? _http.Timeout : limit);
        try
        {
            await response.Content.LoadIntoBufferAsync(64 * 1024, deadline.Token);
            return await response.Content.ReadAsStringAsync(deadline.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            token.ThrowIfCancellationRequested();
            var status = (int)response.StatusCode;
            throw new LlmHttpStatusException(status, $"Шлюз вернул HTTP {status}. Тело ошибки не получено полностью.");
        }
    }

    /// <summary>
    /// Точный счёт токенов (llama.cpp POST /tokenize → {"tokens": [...]},
    /// vLLM POST /tokenize → {"tokens": [...], "count": ...}). Null при
    /// отсутствии поддержки (404/405/501), сетевом сбое или unexpected-формате —
    /// гвард компакции деградирует до chars/4. Отмена наружу НЕ глотается.
    /// </summary>
    public async Task<int?> CountTokensAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        // Шлюз не реализует /tokenize. Не передаём ему исходный текст вторым путём.
        if (_gateway) return null;
        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, TokenizeUri())
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { content = text }),
                    Encoding.UTF8,
                    "application/json"),
            };
            using var response = await _http.SendAsync(httpRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null; // сервер без счётчика — фолбэк chars/4
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("tokens", out var tokens) ||
                tokens.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return tokens.GetArrayLength();
        }
        catch (HttpRequestException)
        {
            return null; // сеть легла — фолбэк chars/4
        }
        catch (JsonException)
        {
            return null; // unexpected-формат — фолбэк chars/4
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // таймаут HttpClient — фолбэк chars/4
        }
    }

    /// <summary>
    /// URL для /tokenize: эндпоинт живёт в КОРНЕ сервера (llama.cpp, vLLM),
    /// а не под OpenAI-алиасом /v1 — срезаем /v1-суффикс из BaseAddress
    /// (иначе llama.cpp отвечает 404 и счётчик молча деградирует в chars/4).
    /// Суффикса нет — берём базу как есть.
    /// </summary>
    private Uri TokenizeUri()
    {
        var root = _http.BaseAddress!.AbsoluteUri.TrimEnd('/');
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            root = root[..^3];
        }

        return new Uri(root + "/tokenize");
    }

    // ── IContextProber: реальный n_ctx сервера (llama.cpp /props) ──────────

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int? Ctx, DateTime At)> _ctxCache = new();
    private static readonly TimeSpan CtxCacheTtl = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Реальный n_ctx сервера (QP EffectiveContextSize): /props → n_ctx (верхний
    /// уровень или default_generation_settings). Кэш на 10 минут (маркер живёт с
    /// процессом сервера). Null — сервер без /props (не llama.cpp / шлюз / сеть):
    /// гвард использует настроенное окно.
    /// </summary>
    public async Task<int?> ProbeContextTokensAsync(CancellationToken cancellationToken = default)
    {
        if (_gateway) return null;

        var key = _http.BaseAddress!.AbsoluteUri;
        if (_ctxCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < CtxCacheTtl)
        {
            return cached.Ctx;
        }

        int? ctx = null;
        try
        {
            using var response = await _http.GetAsync(PropsUri(), cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(cancellationToken));
                ctx = ReadPositiveInt(document.RootElement, "n_ctx")
                      ?? ReadNestedPositiveInt(document.RootElement, "default_generation_settings", "n_ctx");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            ctx = null; // нет /props — гвард живёт на настроенном окне
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ctx = null; // таймаут HttpClient — не роняем гвард
        }

        _ctxCache[key] = (ctx, DateTime.UtcNow);
        return ctx;
    }

    private Uri PropsUri()
    {
        var root = _http.BaseAddress!.AbsoluteUri.TrimEnd('/');
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            root = root[..^3];
        }

        return new Uri(root + "/props");
    }

    private static int? ReadPositiveInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
        && number > 0
            ? number
            : null;

    private static int? ReadNestedPositiveInt(JsonElement element, string nested, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(nested, out var child)
        ? ReadPositiveInt(child, property)
        : null;

    private static bool RejectedBeforeDispatch(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 2
                && root.TryGetProperty("accepted", out var accepted) && accepted.ValueKind == JsonValueKind.False
                && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.EnumerateObject().Count() == 1 && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String && message.GetString() is "slot_busy" or "slot_changed";
        }
        catch (JsonException) { return false; }
    }

    private JsonObject BuildPayload(LlmRequest request)
    {
        var payload = new JsonObject
        {
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
            ["max_tokens"] = request.MaxTokens,
        };

        // Цепочка «агент → профиль → сервер → дефолт»: запрос приходит уже
        // разрешённым до серверного уровня; последний звено — дефолты карточки
        // Qwen4 (SamplingDefaults), когда не задано ничего.
        payload["temperature"] = request.Temperature ?? SamplingDefaults.Temperature;

        // D-10 (волна 4): модель из конфига endpoint'а. Без неё vLLM с
        // --served-model-name, OpenRouter и мульти-модельные серверы отвергают
        // запрос или уводят его на дефолтную модель сервера.
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            payload["model"] = request.Model;
        }

        // Семплер: дефолты карточки Qwen4 на unset-поля (частый случай —
        // ничего не задано на уровнях цепочки); frequency/seed без дефолта —
        // null означает «не отправлять».
        payload["top_p"] = request.TopP ?? SamplingDefaults.TopP;
        payload["top_k"] = request.TopK ?? SamplingDefaults.TopK;
        payload["presence_penalty"] = request.PresencePenalty ?? SamplingDefaults.PresencePenalty;
        if (request.FrequencyPenalty is { } fp) payload["frequency_penalty"] = fp;
        payload["repetition_penalty"] = request.RepetitionPenalty ?? SamplingDefaults.RepetitionPenalty;
        payload["min_p"] = request.MinP ?? SamplingDefaults.MinP;
        if (request.Seed is { } seed) payload["seed"] = seed;
        if (request.ReasoningEffort is { } effort) payload["reasoning_effort"] = effort;

        if (request.ChatTemplateKwargs is { Count: > 0 } kwargs)
        {
            var template = new JsonObject();
            foreach (var (key, value) in kwargs)
            {
                template[key] = value is bool b
                    ? JsonValue.Create(b)
                    : JsonValue.Create(value.ToString() ?? string.Empty);
            }

            payload["chat_template_kwargs"] = template;
        }

        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            messages.Add(BuildMessage(message, request.AllowImages, request.Assignment is not null));
        }

        payload["messages"] = messages;

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                tools.Add(EncodeTool(tool).Json);
            }

            payload["tools"] = tools;
        }

        if (_gateway) GatewayRedaction.Scrub(payload);
        return payload;
    }

    // Определения неизменяемы. Реестр при reload создаёт новые экземпляры,
    // поэтому сохраняем сериализацию по ссылке, не удерживая старый каталог.
    private sealed record EncodedTool(JsonElement Json, int Bytes);
    private static readonly ConditionalWeakTable<ToolDefinition, EncodedTool> EncodedTools = new();

    private static EncodedTool EncodeTool(ToolDefinition tool) => EncodedTools.GetValue(tool, static definition =>
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            type = "function",
            function = new
            {
                name = definition.Name,
                description = definition.Description,
                parameters = JsonNode.Parse(definition.ParametersJsonSchema),
            },
        });
        return new EncodedTool(json, Encoding.UTF8.GetByteCount(json.GetRawText()));
    });

    public static int ToolBytes(ToolDefinition tool) => EncodeTool(tool).Bytes;

    /// <summary>Скобки и разделители учитываются. Пустой массив клиент не отправляет.</summary>
    public static int ToolArrayBytes(IReadOnlyList<ToolDefinition> tools) =>
        tools.Count == 0 ? 0 : tools.Sum(ToolBytes) + tools.Count + 1;

    private JsonObject BuildMessage(ChatMessage message, bool allowImages, bool requireImages)
    {
        var obj = new JsonObject { ["role"] = RoleName(message.Role) };

        if (message.Role == ChatRole.Tool)
        {
            obj["tool_call_id"] = message.ToolCallId;
            obj["content"] = message.Content;
            return obj;
        }

        // MULTIMODAL (волна 1): вложения → content-parts массив. Без вложений —
        // строка (байт-в-байт старый формат: обратная совместимость с серверами,
        // чокящимися на массивы, и со старыми тестами). Картинки — только в
        // user-сообщениях; tool-роль выше вернулась строкой.
        if (message.Attachments is { Count: > 0 })
        {
            obj["content"] = BuildContentParts(message, allowImages, requireImages);
        }
        else
        {
            obj["content"] = message.Content;
        }

        if (message.ToolCalls.Count > 0)
        {
            var calls = new JsonArray();
            foreach (var call in message.ToolCalls)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = call.Name,
                        ["arguments"] = call.ArgumentsJson,
                    },
                });
            }

            obj["tool_calls"] = calls;
        }

        return obj;
    }

    /// <summary>
    /// Content-parts массив: text-часть (если есть контент) + image_url-часть на
    /// каждое вложение. Деградация (endpoint без зрения / нет resolver'а / файл
    /// пропал) — текстовая заглушка вместо image-части; запрос НЕ падает.
    /// </summary>
    private JsonArray BuildContentParts(ChatMessage message, bool allowImages, bool requireImages)
    {
        var parts = new JsonArray();

        if (!string.IsNullOrEmpty(message.Content))
        {
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
        }

        foreach (var attachment in message.Attachments!)
        {
            // Без зрения файл даже не открываем — сразу заглушка.
            var dataUrl = allowImages ? TryBuildDataUrl(attachment) : null;
            if (requireImages && dataUrl is null)
                throw new InvalidOperationException("Не удалось передать вложение модели шлюза.");
            if (dataUrl is not null)
            {
                parts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = dataUrl },
                });
            }
            else
            {
                parts.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"[изображение недоступно: {attachment.Path} ({attachment.SizeBytes} байт)]",
                });
            }
        }

        return parts;
    }

    /// <summary>
    /// data URL для вложения (image/{mime};base64,…). Null — инлайн невозможен
    /// (нет resolver'а / файла / пустой файл): вызывающий шлёт заглушку.
    /// Исключения resolver'а глотаем — битый файл не должен ронять запрос.
    /// </summary>
    private string? TryBuildDataUrl(ChatAttachment attachment)
    {
        if (_attachmentResolver is null)
        {
            return null;
        }

        byte[]? bytes;
        try
        {
            bytes = _attachmentResolver(attachment.Path);
        }
        catch (Exception)
        {
            return null;
        }

        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        return $"data:{attachment.Mime};base64,{Convert.ToBase64String(bytes)}";
    }

    // Только явный отказ при приёме задания. Сам движок тоже может вернуть 429.
    private static bool AllGatewaySlotsBusy(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.EnumerateObject().Count() == 1
                && json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.EnumerateObject().Count() == 1
                && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String
                && message.ValueEquals("all_slots_busy");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string RoleName(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };

    // Движок может процитировать весь запрос. В чат и журнал попадают
    // только известная причина и проверенный идентификатор запроса шлюза.
    private static LlmStreamErrorException StreamError(JsonNode? error, Guid? requestId)
    {
        var detail = error is JsonObject obj ? obj["message"] : error;
        var lowMemory = detail is JsonValue value && value.TryGetValue<string>(out var text)
            && System.Text.RegularExpressions.Regex.IsMatch(text, @"(?i)\bRAM (low|critical)\b");
        var message = lowMemory
            ? "Движку модели не хватает оперативной памяти (RAM)."
            : "LLM вернула ошибку внутри SSE-потока";
        if (requestId is { } id)
            message += $" Запрос шлюза {id:D}";
        return new LlmStreamErrorException(message);
    }

    private static IEnumerable<LlmChunk> ParseChunks(string json, Guid? requestId, bool addressed)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException) when (!addressed)
        {
            yield break; // не-JSON в стриме — пропускаем
        }

        if (node is not JsonObject obj)
        {
            yield break;
        }

        // HTTP 200 не гарантирует завершение генерации. Ошибка может прийти
        // отдельным SSE-кадром после уже собранного вызова инструмента.
        if (obj["error"] is not null)
        {
            throw StreamError(obj["error"], requestId);
        }

        var usageNode = obj["usage"] as JsonObject;

        if (obj["choices"] is not JsonArray choices || choices.Count == 0)
        {
            // Чанк только с usage (приходит после последнего choice при include_usage).
            if (usageNode is not null)
            {
                yield return new LlmChunk
                {
                    Kind = LlmChunkKind.Final,
                    Usage = ParseUsage(usageNode),
                    FinishReason = addressed ? null : "stop",
                };
            }

            yield break;
        }

        if (choices[0] is not JsonObject choice)
        {
            yield break;
        }

        var finishReason = choice["finish_reason"]?.GetValue<string>();
        if (choice["error"] is not null || string.Equals(finishReason, "error", StringComparison.OrdinalIgnoreCase))
        {
            throw StreamError(choice["error"], requestId);
        }
        var delta = choice["delta"] as JsonObject;

        if (delta?["tool_calls"] is JsonArray toolCalls)
        {
            // Все элементы дельты, а не только первый: некоторые серверы пачкают
            // несколько tool-вызовов (или id+аргументы одного) в один chunk.
            foreach (var item in toolCalls.OfType<JsonObject>())
            {
                var index = item["index"]?.GetValue<int>() ?? 0;
                var id = item["id"]?.GetValue<string>();
                var name = item["function"]?["name"]?.GetValue<string>();
                var arguments = item["function"]?["arguments"]?.GetValue<string>();

                if (id is not null || name is not null)
                {
                    yield return new LlmChunk
                    {
                        Kind = LlmChunkKind.ToolCallStart,
                        ToolCallIndex = index,
                        ToolCallId = id,
                        ToolCallName = name,
                    };
                }

                if (arguments is not null)
                {
                    yield return new LlmChunk
                    {
                        Kind = LlmChunkKind.ToolCallArguments,
                        ToolCallIndex = index,
                        ArgumentsDelta = arguments,
                    };
                }
            }
        }

        var content = delta?["content"]?.GetValue<string>();
        if (content is not null)
        {
            yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = content };
        }

        // Размышления: llama.cpp/vLLM шлют reasoning_content (OpenAI-совместимо);
        // некоторые серверы — reasoning. Нет поля — чанк просто отсутствует.
        var reasoning = delta?["reasoning_content"]?.GetValue<string>()
                        ?? delta?["reasoning"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(reasoning))
        {
            yield return new LlmChunk { Kind = LlmChunkKind.ReasoningDelta, Text = reasoning };
        }

        if (finishReason is not null || usageNode is not null)
        {
            yield return new LlmChunk
            {
                Kind = LlmChunkKind.Final,
                FinishReason = finishReason,
                Usage = usageNode is not null ? ParseUsage(usageNode) : null,
            };
        }
    }

    private static LlmUsage ParseUsage(JsonObject obj)
    {
        static int? Read(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<int>(out var n) && n >= 0 ? n : null;

        var prompt = Read(obj["prompt_tokens"]);
        var completion = Read(obj["completion_tokens"]);
        var cached = (obj["prompt_tokens_details"] as JsonObject)?["cached_tokens"] as JsonValue;
        return new LlmUsage(prompt ?? 0, completion ?? 0)
        {
            HasPrompt = prompt.HasValue,
            HasCompletion = completion.HasValue,
            CachedTokens = cached is not null && cached.TryGetValue<int>(out var hits) && hits >= 0 && hits <= prompt
                ? hits
                : null,
        };
    }

    public void Dispose()
    {
        if (_disposeHttp)
        {
            _http.Dispose();
        }
    }
}
