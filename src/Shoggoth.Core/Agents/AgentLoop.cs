using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Agents;

/// <summary>
/// Агентный цикл: стриминг → сборка assistant-сообщения → исполнение тулз → повтор
/// (DESIGN.md §4.3, §16.1). Завершается, когда: модель ответила без тулзов,
/// вызвана терминальная тулза или исчерпан лимит итераций.
/// Цикл не знает про канбан и директора — только эмитит события; маршрутизация
/// наделена супервайзеру (§3.3: рантайм — детерминированный код).
/// </summary>
public sealed class AgentLoop
{
    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentLoopRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var conversation = request.Conversation;
        var mcpSearch = McpToolSearch.ForTurn(request);
        // Части промпта — мутабельные локалы: RefreshPrompt подменяет их при
        // изменении полок в середине хода (TOOL_SHELVES: активация действует
        // сразу, не дожидаясь следующего хода).
        var tools = request.Tools;
        var systemPrompt = request.SystemPrompt;
        var turnContext = request.TurnContext;
        var activeShelves = request.ActiveShelves;
        var toolCallsExecuted = 0;
        var emptyRerolls = 0; // волна 4: счётчик рероллов пустого ответа.
        var retryingEmptyAnswer = false;

        // TOOL_SHELVES: имя → группа тулз для гейта исполнения (снапшот реестра
        // на старте хода; тулзы без группы — Core, гейт их не касается).
        var toolGroups = new Dictionary<string, ToolGroup?>(StringComparer.OrdinalIgnoreCase);
        if (request.ToolRegistry is { } groupRegistry)
        {
            foreach (var definition in groupRegistry.Definitions)
            {
                toolGroups[definition.Name] = definition.Group;
            }
        }

        // MaxIterations < 0 — без потолка итераций: глобальная настройка
        // (HostRuntimeOptions.MaxTurns) отвечает за то, чем зацикливание ловят
        // вместо потолка (sanity-check, отмена, idle-таймаут стрима).
        for (var iteration = 0; request.MaxIterations < 0 || iteration < request.MaxIterations; iteration++)
        {
            // TOOL_SHELVES: mid-turn refresh — если полки изменились с прошлой
            // итерации (activate_shelf/deactivate_shelf/тумблер в UI), следующий
            // вызов модели получает новые тулзы/индекс/гейт: активация полки
            // действует сразу, модель продолжает работу в этом же ходе.
            if (request.RefreshPrompt is { } refreshPrompt
                && refreshPrompt(activeShelves) is { } refreshed)
            {
                tools = refreshed.Tools;
                turnContext = refreshed.GatewayCatalog;
                systemPrompt = refreshed.SystemPrompt;
                activeShelves = refreshed.ActiveShelves;
                mcpSearch = McpToolSearch.ForTurn(request.Profile, request.ToolRegistry, tools);
            }

            // Mid-turn инъекция (QP QueuedMessageProvider, «отправить при
            // следующей возможности»): сообщения, пришедшие за время предыдущей
            // итерации, сливаются в разговор ЗДЕСЬ — модель увидит их следующим
            // вызовом, не дожидаясь конца всего хода. Первая итерация —
            // исключение: ход только начался, inbox уже слит на входе хода
            // (DrainInbox в RunClaimedTurnAsync).
            if (iteration > 0)
                request.QueuedMessageProvider?.Invoke();

            IReadOnlyList<ChatMessage> messages = conversation;
            if (systemPrompt is { Length: > 0 } || turnContext is { Length: > 0 })
            {
                List<ChatMessage> copy;
                lock (request.ConversationGate ?? conversation)
                    copy = new List<ChatMessage>(conversation);
                if (systemPrompt is { Length: > 0 } prompt)
                {
                    // Собранный на ход промпт (SHELF_PROMPT): производный, историю
                    // не мутируем — заменяем только ведущие system-сообщения копии.
                    var leadingSystems = copy.TakeWhile(m => m.Role == ChatRole.System).Count();
                    copy.RemoveRange(0, leadingSystems);
                    copy.Insert(0, new ChatMessage
                    {
                        Id = request.MessageIds.Next++,
                        Role = ChatRole.System,
                        Content = prompt,
                        Timestamp = DateTimeOffset.UtcNow,
                    });
                }
                if (turnContext is { Length: > 0 } note)
                {
                    // Сохраняем задание последним и не разделяем assistant/tool при продолжении хода.
                    var index = copy.FindLastIndex(m => m.Role == ChatRole.User);
                    if (index < 0) index = copy.TakeWhile(m => m.Role == ChatRole.System).Count();
                    copy.Insert(index, new ChatMessage
                    {
                        Id = request.MessageIds.Next++,
                        Role = ChatRole.User,
                        Content = note,
                        From = Actors.Runtime,
                        Timestamp = DateTimeOffset.UtcNow,
                    });
                }
                messages = copy;
            }
            // Снапшот промпта этой итерации (настройка SavePrompts, дефолт выкл —
            // промпт жжёт память). Рендерим ДО вызова: разговор — растущий список,
            // следующие итерации допишут в него. После инъекции очереди — снапшот
            // честно включает вставленное сообщение.
            var promptSnapshot = request.SavePrompts
                ? PromptSnapshot.Render(messages)
                : null;

            var llmRequest = new LlmRequest
            {
                Messages = messages,
                Model = request.Model,
                Tools = mcpSearch?.Tools ?? tools,
                Temperature = request.Temperature,
                MaxTokens = request.MaxTokens,
                TopP = request.TopP,
                TopK = request.TopK,
                PresencePenalty = request.PresencePenalty,
                FrequencyPenalty = request.FrequencyPenalty,
                RepetitionPenalty = request.RepetitionPenalty,
                MinP = request.MinP,
                Seed = request.Seed,
                ReasoningEffort = request.ReasoningEffort,
                ChatTemplateKwargs = BuildTemplateKwargs(request),
                AllowImages = request.AllowImages,
            };

            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            var builders = new SortedDictionary<int, ToolCallBuilder>();

            if (retryingEmptyAnswer) request.OnEmptyRetry?.Invoke();
            retryingEmptyAnswer = false;

            // Расход токенов этой итерации (Final-чанк): пришиваем к
            // assistant-сообщению — пер-сообщение видимость токенов (QP-паттерн
            // TokenInfo, MessageViewModel.ApplyParsed). Null — сервер не слал.
            LlmUsage? usage = null;
            var lengthLimit = false;

            var started = Stopwatch.GetTimestamp();
            await foreach (var chunk in request.Llm.StreamAsync(llmRequest, cancellationToken))
            {
                switch (chunk.Kind)
                {
                    case LlmChunkKind.ContentDelta:
                        var text = chunk.Text ?? string.Empty;
                        content.Append(text);
                        yield return new TokenEvent(text);
                        break;

                    case LlmChunkKind.ReasoningDelta:
                        var thought = chunk.Text ?? string.Empty;
                        reasoning.Append(thought);
                        yield return new ReasoningEvent(thought);
                        break;

                    case LlmChunkKind.ToolCallStart:
                        // Билдер создаём только при отсутствии и мержим id/name
                        // (волна 2, P3-12): сервер, продублировавший id/name в
                        // последующих дельтах одного вызова, не должен затирать
                        // накопленные аргументы.
                        if (!builders.TryGetValue(chunk.ToolCallIndex, out var callBuilder))
                        {
                            callBuilder = new ToolCallBuilder { Index = chunk.ToolCallIndex };
                            builders[chunk.ToolCallIndex] = callBuilder;
                        }

                        if (chunk.ToolCallId is not null)
                        {
                            callBuilder.Id = chunk.ToolCallId;
                        }

                        if (chunk.ToolCallName is not null)
                        {
                            callBuilder.Name = chunk.ToolCallName;
                        }

                        break;

                    case LlmChunkKind.ToolCallArguments:
                        // Аудит 2026-12-23 (раунд 2) #1: сервер, приславший
                        // фрагмент аргументов РАНЬШЕ ToolCallStart (id/name),
                        // не должен их терять — билдер создаём здесь же. Если
                        // Start не придёт вовсе, вызов деградирует в «unknown»
                        // (ToToolCall), а не пропадает целиком.
                        if (!builders.TryGetValue(chunk.ToolCallIndex, out var builder))
                        {
                            builder = new ToolCallBuilder { Index = chunk.ToolCallIndex };
                            builders[chunk.ToolCallIndex] = builder;
                        }

                        builder.Arguments.Append(chunk.ArgumentsDelta);
                        break;

                    case LlmChunkKind.Final:
                        lengthLimit |= string.Equals(chunk.FinishReason, "length", StringComparison.OrdinalIgnoreCase);
                        if (string.Equals(chunk.FinishReason, "error", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new LlmStreamTruncatedException("LLM завершила генерацию с ошибкой");
                        }

                        if (chunk.Usage is { } chunkUsage)
                        {
                            usage = chunkUsage;
                            yield return new TokenUsageEvent(chunkUsage);
                        }

                        break;
                }
            }

            // Loop guard: дедупликация в пределах одного сообщения ДО входа в разговор.
            var toolCalls = LoopGuard.RemoveDuplicates(
                builders.Values.Select(builder => builder.ToToolCall()).ToList());

            // Пустой ответ (DIRECTOR_PROTOCOL, волна 4): модель не дала ни текста,
            // ни тулзов. Пустое assistant-сообщение засорило бы разговор (поломка
            // well-formedness) — НЕ добавляем его, рероллим запрос. Счётчик:
            // MaxEmptyRerolls раз, потом ошибка (иначе сломанная модель зациклит ход).
            if (toolCalls.Count == 0 && string.IsNullOrWhiteSpace(content.ToString()))
            {
                // MaxEmptyRerolls < 0 — рероллы без лимита (профиль отвечает за то,
                // чем зацикливание сломанной модели ловят вместо потолка).
                if (request.MaxEmptyRerolls >= 0 && emptyRerolls >= request.MaxEmptyRerolls)
                {
                    yield return new AgentErrorEvent(
                        $"модель вернула пустой ответ ({emptyRerolls + 1} раз подряд)");
                    yield break;
                }

                emptyRerolls++;
                retryingEmptyAnswer = true;
                continue; // реролл: тот же разговор, пустое сообщение не добавлено.
            }

            var message = new ChatMessage
            {
                Id = request.MessageIds.Next++,
                Role = ChatRole.Assistant,
                Content = content.ToString(),
                Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null,
                Usage = usage,
                DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Timestamp = DateTimeOffset.UtcNow,
                PromptSnapshot = promptSnapshot,
                Evidence = new(1, CallOutcome.Generation,
                    RemovedDuplicates: builders.Count - toolCalls.Count, LengthLimit: lengthLimit),
                // CHAT_STYLE_EDGES (волна 2): кто реально сгенерировал — слот
                // и модель хода. Подпись «{модель}@{слот}» в UI; null при
                // прямом запуске цикла (тесты) — деградация мягкая.
                ServerId = request.ServerId,
                Model = request.Model,
            };
            foreach (var call in toolCalls)
            {
                message.ToolCalls.Add(call);
            }

            AddToConversation(request, message);
            yield return new AssistantMessageEvent(message);

            if (toolCalls.Count == 0)
            {
                // Модель ответила текстом — финальный ответ хода.
                yield return new AgentDoneEvent(message.Content);
                yield break;
            }

            // ROSLYN.md волна 1: батчевая диагностика. Результаты буферизуются (не
            // добавляются по одному), чтобы диагностику можно было приклеить к
            // результату ПОСЛЕДНЕГО .cs-эдитора до AddToolResponse (AutoCap
            // применяется к объединению «правка + диагностика»). CsEditsInBatch
            // очищается на старте батча — тулзы помечают .cs-правки там.
            request.Context.CsEditsInBatch.Clear();
            var batch = new List<BatchResult>();
            var lastCsEditorIndex = -1;

            // Сервис диагностики — один раз на батч. ROSLYN.md волна 4: цель
            // резолвится через per-agent трек (csharp.json в папке данных
            // агента): есть трек — диагностируем трекаемый проект (ошибки по
            // всему его солюшену, как QP EditDiagnostics); нет трека + home —
            // домашний солюшен; нет трека + внешний WorkDir — честная ошибка
            // (Service=null, диагностика пропускается, без fallback на дом).
            // RoslynTarget не прокинут — домашний солюшен (прежнее поведение).
            // Дом не инициализирован (прямой запуск без InitializeHome) —
            // диагностика недоступна, ход не роняем (best-effort, ROSLYN.md).
            RoslynService? roslyn = null;
            if (request.Roslyn is { Enabled: true })
            {
                try
                {
                    roslyn = request.RoslynTarget is { } roslynTarget
                        ? roslynTarget.Resolve(request.Context).Service
                        : request.RoslynHome ?? RoslynService.Shared;
                }
                catch (InvalidOperationException)
                {
                    // RoslynService.Shared не инициализирован.
                }
            }

            for (var i = 0; i < toolCalls.Count; i++)
            {
                var call = toolCalls[i];
                if (TerminalTools.IsTerminal(call.Name))
                {
                    // Новое finding (верификация волны 4): терминальные тулзы
                    // тоже под политикой профиля — запрещённая DeniedTools не
                    // должна маршрутизироваться (H-1 закрыт полностью).
                    if (request.Profile is { } deniedProfile
                        && !ToolPolicy.IsTerminalAllowed(deniedProfile, call.Name))
                    {
                        batch.Add(new BatchResult
                        {
                            CallId = call.Id,
                            CallName = call.Name,
                            Result = $"Error: tool '{call.Name}' не разрешена профилем '{deniedProfile.Id}'",
                            Outcome = CallOutcome.Denied,
                        });
                        continue;
                    }

                    // Сначала модель должна увидеть результат делегирования. Иначе при
                    // ошибке спавна она уснёт без исполнителя или пропустит хвост батча.
                    if (call.Name == TerminalTools.YieldUntilMessage
                        && (request.Profile is null || toolCalls.Count != 1 || !HasEmptyArguments(call)))
                    {
                        batch.Add(new BatchResult
                        {
                            CallId = call.Id,
                            CallName = call.Name,
                            Result = "Error: yield_until_message requires a manager or director. Call it alone with {}.",
                            Outcome = CallOutcome.InvalidArguments,
                        });
                        continue;
                    }

                    // Плейсхолдер-ответ, чтобы разговор оставался well-formed
                    // (модель видит, что вызов маршрутизирован, а не повис).
                    // Добиваем ВСЕ оставшиеся вызовы батча (волна 2, P1-1):
                    // assistant-сообщение уже имеет N tool_calls, и без ответов
                    // на все сервер отклонит следующий запрос (400). Терминальная
                    // тулза может быть не последней — Qwen-модели батчат вызовы
                    // в произвольном порядке.
                    // Терминальная тулза: ход намеренно завершён — батчевая диагностика
                    // пропускается (ROSLYN.md). Но буферизованные результаты (вызовы до
                    // терминальной) обязаны утекти flush'ом, иначе разговор malformatted
                    // (нет ответов на tool_calls).
                    foreach (var e in FlushBatch(request, batch))
                    {
                        yield return e;
                    }

                    AddToolResponse(request, call.Id, $"(call routed: {call.Name})", CallOutcome.Routed);
                    for (var j = i + 1; j < toolCalls.Count; j++)
                    {
                        AddToolResponse(
                            request, toolCalls[j].Id,
                            "(пропущено: ход завершён терминальной тулзой)", CallOutcome.SkippedTerminal);
                    }

                    yield return new TerminalToolCalledEvent(call.Name, call.ArgumentsJson);
                    yield return new AgentDoneEvent(null);
                    yield break;
                }

                // MaxToolCalls < 0 — без потолка вызовов (см. MaxIterations).
                if (request.MaxToolCalls >= 0 && toolCallsExecuted >= request.MaxToolCalls)
                {
                    // Остальные вызовы получают ответ-заглушку: assistant-сообщение
                    // с tool_calls уже в разговоре, и без ответов на все вызовы
                    // сервер отклонит следующий запрос (400).
                    foreach (var e in FlushBatch(request, batch))
                    {
                        yield return e;
                    }

                    for (var j = i; j < toolCalls.Count; j++)
                    {
                        AddToolResponse(
                            request, toolCalls[j].Id,
                            "(пропущено: достигнут лимит вызовов за ход)", CallOutcome.SkippedLimit);
                    }

                    yield return new AgentErrorEvent(
                        $"tool call limit reached ({request.MaxToolCalls})");
                    yield break;
                }

                yield return new ToolCallStartedEvent(call.Name, call.ArgumentsJson);

                var stopOnFailure = request.Profile?.Limits.StopOnToolFailure == true;
                request.Context.Failure = ToolFailure.None;
                request.Context.AllowEditHint = stopOnFailure &&
                    ToolPolicy.IsRegistryAllowed(request.Profile!, ToolNames.ReadFile);

                // Живая консоль (TOOL_VISIBILITY волна 3): ReportOutput привязан
                // к callId ЭТОГО вызова. Вызовы последовательны — мутация общего
                // контекста между ними безопасна; sink null → стрим не привязан.
                request.Context.ReportOutput = request.ToolOutputSink is { } sink
                    ? chunk => sink(call.Id, chunk)
                    : null;

                // ROSLYN.md: счётчик .cs-меток до вызова — если после вызова вырос,
                // этот вызов правил .cs (кандидат на «последний .cs-эдитор»).
                var editsBefore = request.Context.CsEditsInBatch.Count;

                string result;
                long? durationMs = null;
                var deniedBy = CallOutcome.Denied;
                var gateway = mcpSearch?.Handles(call.Name) == true;
                if (!gateway && request.Profile is { } profile && !ToolPolicy.IsRegistryAllowed(profile, call.Name))
                {
                    // H-1: политика профиля применяется ПРИ ИСПОЛНЕНИИ — запрещённый
                    // тул не исполняется, даже если модель его «придумала»
                    // (галлюцинация/prompt-инъекция). Разговор остаётся well-formed.
                    result = $"Error: tool '{call.Name}' не разрешена профилем '{profile.Id}'";
                    request.Context.Failure = ToolFailure.Denied;
                }
                else if (!gateway
                         && toolGroups.TryGetValue(call.Name, out var callGroup)
                         && callGroup is { } shelf && shelf != ToolGroup.Core
                         && !activeShelves.Contains(shelf.ToString(), StringComparer.OrdinalIgnoreCase))
                {
                    // TOOL_SHELVES: сгруппированная тулза с неактивной полкой не
                    // исполняется (инвариант «рекламируется = разрешено»): модель
                    // могла вызвать её по памяти/галлюцинации. Агент подсказан путь.
                    var shelfName = shelf.ToString().ToLowerInvariant();
                    deniedBy = CallOutcome.InactiveShelf;
                    result = $"Error: tool '{call.Name}' — полка '{shelfName}' не активна. " +
                             $"Активируй: activate_shelf(group='{shelfName}').";
                    request.Context.Failure = ToolFailure.Denied;
                }
                else
                {
                    // Длительность тулза — факт (волна 3): персистится в tool-сообщение.
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        if (gateway)
                        {
                            result = await mcpSearch!.ExecuteAsync(
                                call.Name, call.ArgumentsJson, request.Context, cancellationToken);
                        }
                        else
                        {
                            result = request.ToolRegistry is null
                                ? $"Error: tool '{call.Name}' is not available"
                                : await request.ToolRegistry.ExecuteAsync(
                                    call.Name, call.ArgumentsJson, request.Context, cancellationToken);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Ход отменён (кнопка «отменить»): заглушки на текущий вызов
                        // и оставшиеся — разговор остаётся well-formed для следующего хода.
                        // Буферизованные результаты сливаем без событий (в catch нельзя
                        // yield, а бросок всё равно завершает ход).
                        foreach (var b in batch)
                        {
                            SaveResult(request, b);
                        }
                        AddToolResponse(request, call.Id, "(отменено)", CallOutcome.Canceled);
                        for (var j = i + 1; j < toolCalls.Count; j++)
                        {
                            AddToolResponse(request, toolCalls[j].Id, "(отменено)", CallOutcome.Canceled);
                        }

                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Реестр сам превращает исключения в текст; сюда попадаем,
                        // если кастомный реестр пробросил — фиксируем как ошибку тулзы,
                        // чтобы не оставить tool_call без ответа.
                        result = request.Context.Fail($"Error: {ex.Message}");
                    }

                    // При отмене следующего вызова FlushBatch не пришлёт событие.
                    // Фиксируем завершённый замер здесь, до буферизации и заглушек.
                    durationMs = sw.ElapsedMilliseconds;
                    request.OnToolMeasured?.Invoke(durationMs.Value);
                }

                // ROSLYN.md: результат буферизуется — диагностика приклеится к
                // последнему .cs-эдитору до flush (AutoCap применяется к объединению
                // на flush'е). Кандидат — правка ВНУТРИ цели диагностики (волна 4:
                // трекаемый проект либо домашний солюшен, см. Resolve выше): .cs
                // вне цели чужих ошибок не даёт — к такой правке диагностика не
                // прилипает, и workspace зря не грузится.
                if (roslyn is not null
                    && request.Context.CsEditsInBatch.Count > editsBefore
                    && roslyn.ContainsSourceFile(request.Context.CsEditsInBatch[^1]))
                {
                    lastCsEditorIndex = batch.Count;
                }
                batch.Add(new BatchResult
                {
                    CallId = call.Id,
                    CallName = call.Name,
                    Result = result,
                    DurationMs = durationMs,
                    Outcome = request.Context.Failure switch
                    {
                        ToolFailure.Denied => deniedBy,
                        ToolFailure.Timeout => CallOutcome.Timeout,
                        ToolFailure.ExitCode => CallOutcome.ExitCode,
                        _ when !gateway && request.ToolRegistry is null => CallOutcome.MissingRegistry,
                        _ when !gateway && !toolGroups.ContainsKey(call.Name) => CallOutcome.UnknownTool,
                        ToolFailure.Operation => CallOutcome.Operation,
                        _ => CallOutcome.None,
                    },
                });
                toolCallsExecuted++;

                // У модели нет графа зависимостей между вызовами. После сбоя
                // возвращаем ей решение о повторе всей оставшейся части ответа.
                if (stopOnFailure && StopsBatch(call.Name) &&
                    (request.Context.Failure != ToolFailure.None || request.ToolRegistry is null))
                {
                    for (var j = i + 1; j < toolCalls.Count; j++)
                    {
                        batch.Add(new BatchResult
                        {
                            CallId = toolCalls[j].Id,
                            CallName = toolCalls[j].Name,
                            Result = $"(пропущено: ошибка {call.Name}, tool_call_id={call.Id})",
                            Outcome = CallOutcome.SkippedFailure,
                        });
                    }

                    break;
                }
            }

            // ROSLYN.md волна 1: батчевая диагностика — один раз на батч, приклеивается
            // к результату последнего .cs-эдитора (если были .cs-правки в домашнем
            // солюшене и диагностика включена). Затем flush буферизованных результатов
            // (AutoCap — к объединению).
            if (roslyn is not null && lastCsEditorIndex >= 0)
            {
                try
                {
                    // request.Roslyn не null: roslyn проставляется только при Enabled=true.
                    var errors = await RoslynDiagnostics.CollectErrorsAsync(
                        roslyn, request.Roslyn!.TimeoutSeconds, cancellationToken);
                    if (errors is not null)
                    {
                        batch[lastCsEditorIndex].Result += "\n\n[roslyn errors]\n" + errors;
                    }
                }
                catch (OperationCanceledException)
                {
                    // Отмена во время диагностики: буферизованные результаты обязаны
                    // утечь в разговор (тот же путь, что у отмены внутри тулзы), иначе
                    // assistant(tool_calls) останется без tool-ответов → сервер
                    // отклонит следующий ход (400). События не эмитим — ход и так
                    // завершается броском.
                    foreach (var b in batch)
                    {
                        SaveResult(request, b);
                    }
                    throw;
                }
                catch
                {
                    // Диагностика недоступна — батч завершается штатно (best-effort, ROSLYN.md).
                }
            }

            foreach (var e in FlushBatch(request, batch))
            {
                yield return e;
            }

            // «Глаза модели» (TOOL_EXPANSION волна E, MULTIMODAL волна 3): картинки,
            // стейдженые тулзами батча (load_image), инжектятся ОДНИМ user-сообщением
            // после ВСЕХ tool-ответов (well-formedness: assistant(tool_calls) →
            // tool×N → user). Картинки только в user-роли — MULTIMODAL правило 3;
            // tool-роль картинку нести не может. До сюда доходим только при нормальном
            // завершении батча: терминальная тулза/лимит/отмена завершают ход раньше
            // (картинки батча теряются — осознанно, ход и так закончен).
            if (request.Context.StagedImages.Count > 0)
            {
                var staged = request.Context.StagedImages;
                AddToConversation(request, new ChatMessage
                {
                    Id = request.MessageIds.Next++,
                    Role = ChatRole.User,
                    Content = "[изображения из load_image]",
                    From = Actors.Runtime,
                    Timestamp = DateTimeOffset.UtcNow,
                    Attachments = [.. staged],
                });
                staged.Clear();
            }
        }

        yield return new AgentErrorEvent($"reached iteration limit ({request.MaxIterations})");
    }

    // Не подтверждаем ожидание с неподдерживаемым таймером или фильтром сообщений.
    private static bool HasEmptyArguments(ToolCall call)
    {
        try
        {
            using var arguments = ToolArguments.Parse(call.ArgumentsJson);
            return arguments.RootElement.ValueKind == JsonValueKind.Object
                && !arguments.RootElement.EnumerateObject().Any();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool StopsBatch(string name) =>
        name.Equals(ToolNames.EditFile, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(ToolNames.WriteFile, StringComparison.OrdinalIgnoreCase) ||
        name.Equals(ToolNames.Shell, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Автокаппинг tool-вывода (порт QP CapToolOutput, DESIGN.md §18): вывод крупнее
    /// порога → attachment-файл, в разговор превью по границе строки + тег
    /// &lt;attachment path&gt;. Контекст не раздувается, данные не теряются.
    ///
    /// Исключения и правила:
    /// - read_file НЕ каппим: его вывод — сам файл проекта, копия в attachment
    ///   бессмысленна (капы у него свои, внутри тулзы);
    /// - каппинг никогда не бросает: сбой сохранения не ломает ход (вывод как есть);
    /// - SaveAttachment нет (тесты/прямой запуск) — вывод остаётся полным.
    /// </summary>
    private static string ApplyOutputCap(AgentLoopRequest request, string toolName, string result, out OutputReceipt? output)
    {
        output = null;
        var caps = request.ToolOutputCaps;
        if (caps is not { Enabled: true } || toolName == ToolNames.ReadFile)
        {
            return result;
        }

        if (result.Length <= caps.ThresholdChars)
        {
            return result;
        }

        var save = request.Context.SaveAttachment;
        if (save is null)
        {
            return result;
        }

        try
        {
            var path = save(result);
            var cut = Math.Min(caps.PreviewChars, result.Length);
            var lastNewline = result.LastIndexOf('\n', cut);
            if (lastNewline > caps.PreviewChars / 2)
            {
                cut = lastNewline;
            }

            var lines = result.Split('\n').Length;
            var preview = result[..cut]
                + $"\n\n[Вывод обрезан — полный ({result.Length / 1024} КБ, {lines} строк) сохранён в файл.]"
                + $"\n<attachment path=\"{path}\">";
            output = OutputReceipt.FromSave(path, result, preview);
            return preview;
        }
        catch
        {
            // Сбой каппинга не ломает ход: вывод остаётся как есть (урок QP).
            return result;
        }
    }

    /// <summary>
    /// ROSLYN.md волна 1: flush буферизованных результатов батча — ApplyOutputCap
    /// (к объединению «правка + диагностика»), AddToolResponse, ToolCallFinishedEvent.
    /// Вызывается при нормальном завершении батча и на ранних выходах (терминальная
    /// тулза / лимит вызовов), чтобы разговор не остался malformatted (нет ответов
    /// на tool_calls).
    /// </summary>
    private static IEnumerable<AgentEvent> FlushBatch(
        AgentLoopRequest request, List<BatchResult> batch)
    {
        foreach (var b in batch)
        {
            var capped = SaveResult(request, b);
            yield return new ToolCallFinishedEvent(b.CallName, capped, b.DurationMs);
        }
    }

    /// <summary>Буферизованный результат батча (ROSLYN.md волна 1): вызов + результат,
    /// сливается после приклейки диагностики.</summary>
    private sealed class BatchResult
    {
        public required CallOutcome Outcome { get; init; }
        public required string CallId { get; init; }
        public required string CallName { get; init; }
        public required string Result { get; set; }
        public long? DurationMs { get; init; }
    }

    private static string SaveResult(AgentLoopRequest request, BatchResult result)
    {
        var saved = ApplyOutputCap(request, result.CallName, result.Result, out var output);
        AddToolResponse(request, result.CallId, saved, result.Outcome, result.DurationMs, result.Result.Length, output);
        return saved;
    }

    private static void AddToolResponse(
        AgentLoopRequest request,
        string toolCallId,
        string content,
        CallOutcome outcome,
        long? durationMs = null,
        int? originalChars = null,
        OutputReceipt? output = null) => AddToConversation(request, new ChatMessage
        {
            Id = request.MessageIds.Next++,
            Role = ChatRole.Tool,
            Evidence = new(1, outcome, originalChars ?? content.Length, content.Length),
            OutputReceipt = output,
            ToolCallId = toolCallId,
            Content = content,
            DurationMs = durationMs,
            Timestamp = DateTimeOffset.UtcNow,
        });

    /// <summary>
    /// Добавление в разговор под gate сессии (волна 2, P1-3): UI-читатели берут
    /// снимок под тем же локом, иначе перечисление List падает на конкурентной
    /// мутации. Gate может быть null (тесты/прямой запуск цикла).
    /// </summary>
    private static void AddToConversation(AgentLoopRequest request, ChatMessage message)
    {
        if (request.ConversationGate is { } gate)
        {
            lock (gate)
            {
                request.Conversation.Add(message);
            }
        }
        else
        {
            request.Conversation.Add(message);
        }
    }

    private sealed class ToolCallBuilder
    {
        public int Index { get; init; }

        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Arguments { get; } = new();

        public ToolCall ToToolCall() => new()
        {
            Id = Id ?? $"call_{Index}",
            Name = Name ?? "unknown",
            ArgumentsJson = Arguments.Length > 0 ? Arguments.ToString() : "{}",
        };
    }

    /// <summary>chat_template_kwargs для llama.cpp/vLLM (enable/preserve_thinking).</summary>
    private static IReadOnlyDictionary<string, object>? BuildTemplateKwargs(AgentLoopRequest request)
    {
        Dictionary<string, object>? kwargs = null;
        if (request.EnableThinking is { } enable)
        {
            kwargs ??= [];
            kwargs["enable_thinking"] = enable;
        }

        // preserve_thinking: дефолт true (карточка Qwen4 — размышления копятся
        // в истории между ходами); опция профиля позволяет выключить.
        kwargs ??= [];
        kwargs["preserve_thinking"] = request.PreserveThinking ?? true;

        // Qwen4 (карточка HF): reasoning_effort читается шаблоном из
        // chat_template_kwargs (llama.cpp верхний уровень не подхватывает);
        // верхний уровень payload'а уходит параллельно — для vLLM/OpenAI-
        // совместимых серверов. Одно и то же значение — конфликта нет.
        if (request.ReasoningEffort is { Length: > 0 } effort)
        {
            kwargs ??= [];
            kwargs["reasoning_effort"] = effort;
        }

        return kwargs;
    }
}
