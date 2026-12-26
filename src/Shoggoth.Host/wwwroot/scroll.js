// ── Скролл чата ──────────────────────────────────────────────────────────────
//
// Две механики (CHAT_VISUALS волна 1):
//
//   chatPin (ниже) — клиентский pin-скролл, основная механика автоскролла
//     чата и лога ноды /workspace: 🔒 замок — чат следует за ЛЮБЫМ ростом
//     контента, пока пользователь у низа; 🔓 — чат сам не двигается, вместо
//     этого появляется пилюля «↓ N новых».
//
//   scrollToBottom — разовый прыжок к концу: первая загрузка чата (фолбэк
//     T-13) и отправка сообщения. rAF-петля (≤30 кадров, ~500 мс) докручивает
//     низ, пока высота ещё растёт (картинки, подсветка кода); любое ручное
//     движение (колесо/тач/клавиши) отменяет докручивание.

window.scrollToBottom = function (id) {
    const el = document.getElementById(id);
    if (!el) return;

    const settle = () => { el.scrollTop = el.scrollHeight; };
    settle();

    // Двойной rAF: первый кадр — Blazor ещё не вставил новый узел, второй —
    // уже вставил; петля добивает низ, пока высота не стабилизируется.
    let frames = 0;
    let lastHeight = -1;
    let cancelled = false;

    const cancel = () => { cancelled = true; };
    const opts = { passive: true, capture: true };
    window.addEventListener('wheel', cancel, opts);
    window.addEventListener('touchstart', cancel, opts);
    window.addEventListener('keydown', cancel, opts);

    const cleanup = () => {
        window.removeEventListener('wheel', cancel, opts);
        window.removeEventListener('touchstart', cancel, opts);
        window.removeEventListener('keydown', cancel, opts);
    };

    const tick = () => {
        if (cancelled) { cleanup(); return; }
        if (++frames > 30) { cleanup(); return; } // ~500 мс при 60 fps
        if (el.scrollHeight !== lastHeight) {
            lastHeight = el.scrollHeight;
            settle();
        } else if (frames > 2) {
            // Высота стабильна пару кадров — докрутили, отцепляемся.
            cleanup();
            return;
        }
        requestAnimationFrame(tick);
    };
    requestAnimationFrame(() => requestAnimationFrame(tick));
};

// Рабочая область может быть масштабирована. offsetTop/offsetHeight и
// scrollTop измеряются в одних и тех же CSS-пикселях до transform.
window.observeHistory = function (root, owner, estimate) {
    if (!root?.isConnected) return { disconnect() {} };
    const log = root.parentElement;
    // Оболочка чата остаётся на канве при размонтировании строк.
    const saved = log.historyPosition;
    let pending = false;
    let anchor = null;
    let frame = 0;
    const atBottom = () => log.scrollHeight - log.clientHeight - log.scrollTop <= 24;

    function update() {
        frame = 0;
        if (!root.isConnected || !root.children.length || !log.clientHeight) return;
        const rows = [...root.children];
        const start = Number(root.dataset.start);
        const tail = Number(root.dataset.count) - rows.length;
        const top = log.scrollTop - root.offsetTop;
        const bottom = top + log.clientHeight;
        const first = rows.find(row => row.offsetTop + row.offsetHeight > top);
        const last = rows.at(-1);
        anchor = first && first.offsetTop < bottom
            ? { row: first, offset: first.offsetTop - log.scrollTop } : null;
        if (pending) return;
        log.historyPosition = atBottom() ? null : { start, top: log.scrollTop };

        let next = start;
        if (atBottom()) next = tail;
        else if (bottom <= rows[0].offsetTop) next = Math.floor(top / estimate) - 5;
        else if (top >= last.offsetTop + last.offsetHeight && start < tail)
            next = start + rows.length + Math.floor((top - last.offsetTop - last.offsetHeight) / estimate) - 5;
        else {
            // Сдвиг только при наличии запаса с другой стороны. На высоком
            // экране обе границы могут попасть в кадр одновременно.
            const above = rows.filter(row => row.offsetTop + row.offsetHeight <= top).length;
            const below = rows.filter(row => row.offsetTop >= bottom).length;
            if (above <= 2 && start > 0 && below > 2) next -= Math.min(8, below - 2);
            else if (below <= 2 && start < tail && above > 2) next += Math.min(8, above - 2);
        }
        next = Math.min(tail, Math.max(0, next));
        if (next === start) return;
        requestWindow(next);
    }

    function requestWindow(next) {
        pending = true;
        owner.invokeMethodAsync('ShowWindow', next)
            .catch(error => { if (root.isConnected) console.warn(error); })
            .finally(() => { pending = false; });
    }

    function schedule() {
        if (!frame) frame = requestAnimationFrame(update);
    }

    const observer = new MutationObserver(changes => {
        const pin = window.chatPin._states.get(log.id);
        const followed = pin?.follow && pin.stick;
        const tailChange = changes.find(change => change.attributeName === 'data-tail');
        if (tailChange && pin && !followed) {
            // Дельта data-tail = число сообщений, дописанных в конец (id
            // последовательны, MessageIdState.Next++). Раньше (до окон) счёт
            // шёл по каждому добавленному .chat-message — пачка из N сообщений
            // давала N; инкремент на запись давал бы 1 и занижал пилюлю.
            // oldValue === null — атрибут появился впервые (история из пустой
            // стала непустой): дельта неизвестна, считаем 1 (низкая оценка).
            const delta = tailChange.oldValue === null
                ? 1
                : Number(root.dataset.tail) - Number(tailChange.oldValue);
            if (delta > 0) {
                pin.unread += delta;
                window.chatPin._renderPill(pin);
            }
        }
        if (followed) log.scrollTop = log.scrollHeight;
        else if (anchor && root.contains(anchor.row))
            log.scrollTop = anchor.row.offsetTop - anchor.offset;
        log.historyPosition = atBottom() ? null : { start: Number(root.dataset.start), top: log.scrollTop };
        schedule();
    });
    observer.observe(root, { attributes: true, attributeOldValue: true, attributeFilter: ['data-start', 'data-tail'] });
    log.addEventListener('scroll', schedule, { passive: true });
    if (log.classList.contains('ws-node-body')) {
        log.scrollTop = saved?.top ?? log.scrollHeight;
        if (saved && saved.start !== Number(root.dataset.start)) {
            const pin = window.chatPin._states.get(log.id);
            if (pin) window.chatPin._onScroll(pin);
            requestWindow(saved.start);
        }
    }
    return {
        disconnect() {
            observer.disconnect();
            log.removeEventListener('scroll', schedule);
            cancelAnimationFrame(frame);
        }
    };
};

// ── CHAT_VISUALS волна 1: pin-скролл (замок 🔒/🔓) ───────────────────────────
//
// Скролл живёт на клиенте: сервер сообщает только состояние замка (follow),
// остальное — в браузере. Смыслы:
//   follow=true (🔒): пока пользователь у низа («stick»), чат следует за ЛЮБЫМ
//     ростом контента (новые сообщения, тики стрима, дорисовавшиеся картинки) —
//     без 500-мс потолков старой rAF-петли;
//   follow=false (🔓): чат сам не двигается вовсе;
//   в обоих случаях, если пользователь поднят вверх и пришёл новый контент,
//     появляется пилюля «↓ N новых» (клик = прыжок вниз + сброс счётчика).
// Детект роста: MutationObserver (DOM: новые сообщения, правки, раскрытия) +
// capture-слушатель 'load' (дорисовавшиеся картинки). Счётчик «новых» — только
// по добавленным узлам .chat-message (тики стрима его не пухнут).
window.chatPin = {
    _states: new Map(),

    attach(id, follow) {
        const el = document.getElementById(id);
        const existing = this._states.get(id);
        // Идемпотентность: тот же живой элемент — лишь обновить follow, не
        // сбрасывая stick/unread и не пересоздавая наблюдателя. Иначе
        // переприцеп на каждый рендер обнулял бы счётчик «новых» и дёргал
        // позицию (нода перерисовывается на каждый hub-тик).
        if (existing && el && existing.el === el) {
            existing.follow = follow;
            return;
        }
        this.detach(id);
        // Свип мёртвых состояний: элементы, удалённые из DOM (уход со страницы,
        // убийство ноды), — иначе MutationObserver'ы и ссылки на detached DOM
        // накапливаются в карте до конца жизни вкладки.
        for (const [key, st] of this._states) {
            if (!st.el.isConnected) this.detach(key);
        }
        if (!el) return;
        const st = {
            el, follow, unread: 0, lastHeight: el.scrollHeight,
            // stick — от фактической позиции: после реконнекта circuit'а
            // пользователь мог быть поднят вверх, и первый же рост контента
            // не должен дёргать его вниз.
            stick: el.scrollHeight - el.scrollTop - el.clientHeight <= 24,
            pill: null, mo: null, onLoad: null, onScroll: null,
        };
        st.mo = new MutationObserver((muts) => this._onMutations(st, muts));
        st.mo.observe(el, { childList: true, subtree: true, characterData: true });
        st.onLoad = () => this._check(st);
        st.onScroll = () => this._onScroll(st);
        el.addEventListener('load', st.onLoad, true);
        el.addEventListener('scroll', st.onScroll, { passive: true });
        this._states.set(id, st);
        this._renderPill(st);
    },

    setFollow(id, follow) {
        const st = this._states.get(id);
        if (st) st.follow = follow;
    },

    detach(id) {
        const st = this._states.get(id);
        if (!st) return;
        st.mo?.disconnect();
        // Слушатели снимаем явно: иначе при повторном attach на тот же элемент
        // (реконнект circuit'а) они накапливаются.
        if (st.onLoad) st.el.removeEventListener('load', st.onLoad, true);
        if (st.onScroll) st.el.removeEventListener('scroll', st.onScroll);
        st.pill?.remove();
        this._states.delete(id);
    },

    _onScroll(st) {
        const el = st.el;
        st.stick = el.scrollHeight - el.scrollTop - el.clientHeight <= 24;
        if (st.stick && st.unread > 0) {
            st.unread = 0;
            this._renderPill(st);
        }
    },

    _onMutations(st, muts) {
        // Счётчик новых сообщений: добавленные узлы .chat-message (или их
        // потомки). Рост высоты без новых сообщений (тики стрима, картинки)
        // не считается «новым», но всё равно докручивается при stick.
        let added = 0;
        for (const m of muts) {
            for (const node of m.addedNodes) {
                if (node.nodeType !== 1 || node.closest('.chat-history')) continue;
                if (node.classList?.contains('chat-message')) added++;
                else added += node.querySelectorAll?.('.chat-message')?.length ?? 0;
            }
        }
        if (added > 0 && !(st.follow && st.stick)) {
            st.unread += added;
            this._renderPill(st);
        }
        this._check(st);
    },

    _check(st) {
        const el = st.el;
        if (el.scrollHeight === st.lastHeight) return;
        st.lastHeight = el.scrollHeight;
        if (st.follow && st.stick) {
            el.scrollTop = el.scrollHeight;
        }
    },

    _renderPill(st) {
        const host = st.el.parentElement || st.el;
        if (st.unread <= 0) {
            st.pill?.remove();
            st.pill = null;
            return;
        }
        if (!st.pill) {
            st.pill = document.createElement('button');
            st.pill.type = 'button';
            st.pill.className = 'chat-pin-pill';
            st.pill.title = 'Новые сообщения ниже — клик прокрутит вниз';
            st.pill.addEventListener('click', () => {
                st.el.scrollTop = st.el.scrollHeight;
                st.stick = true;
                st.unread = 0;
                this._renderPill(st);
            });
            host.appendChild(st.pill);
        }
        st.pill.textContent = `↓ ${st.unread} новых`;
    },
};

// ── CHAT_VISUALS волна 4: профайлер чата ─────────────────────────────────────
//
// Отвечает на «чат тормозит — что именно»: браузерная сторона (DOM-узлы
// скроллера, longtasks > 50 мс) и серверная (время рендера, Hub-события —
// считает C#-сторона). longtask-наблюдатель регистрируется один раз на окно.
window.chatProfiler = {
    _longtasks: 0,
    _longtaskMs: 0,
    _obs: null,

    start() {
        if (this._obs) return;
        try {
            this._obs = new PerformanceObserver((list) => {
                for (const entry of list.getEntries()) {
                    this._longtasks++;
                    this._longtaskMs += Math.round(entry.duration);
                }
            });
            this._obs.observe({ entryTypes: ['longtask'] });
        } catch {
            // Браузер без 'longtask' (Firefox/Safari) — профайлер работает без
            // браузерной половины; наружу не бросаем (interop-вызов не должен
            // ронять circuit страницы).
            this._obs = null;
        }
    },

    stats(elId) {
        const el = document.getElementById(elId);
        this.start();
        return {
            domNodes: el ? el.querySelectorAll('*').length : 0,
            longtasks: this._longtasks,
            longtaskMs: this._longtaskMs,
        };
    },

    // Виджет «Чат» на релсе: DOM-узлы всех логов нод по селектору + longtasks.
    domStats(selector) {
        this.start();
        let nodes = 0;
        document.querySelectorAll(selector).forEach((el) => {
            nodes += el.querySelectorAll('*').length;
        });
        return {
            domNodes: nodes,
            longtasks: this._longtasks,
            longtaskMs: this._longtaskMs,
        };
    },
};

// ── localStorage-хелперы ─────────────────────────────────────────────────────

window.getStoredSet = function (key) {
    try {
        return JSON.parse(localStorage.getItem(key) || '[]');
    } catch {
        return [];
    }
};

window.setStoredSet = function (key, value) {
    try {
        localStorage.setItem(key, JSON.stringify(value));
    } catch {
        // localStorage недоступен (приватный режим/квота) — не роняем вызывающего.
    }
};

window.setItem = function (key, value) {
    try {
        localStorage.setItem(key, value);
        if (key === 'shoggoth.ui-prefs-v1') {
            window.dispatchEvent(new CustomEvent('shoggoth:ui-prefs', { detail: value }));
        }
    } catch {
        // localStorage недоступен (приватный режим/квота) — драфт не критичен
    }
};

// Подписка NotificationPanel на смену UiPrefs: свой CustomEvent (запись в этом
// же окне) + storage (соседняя вкладка). Обработчик один — панель в layout одна.
window.uiPrefs = {
    _handler: null,
    subscribe: function (dotNetRef) {
        this.unsubscribe();
        const notify = value => {
            dotNetRef.invokeMethodAsync('OnUiPrefsChanged', value ?? null).catch(() => {});
        };
        const onPrefs = e => notify(e.detail);
        const onStorage = e => {
            if (e.key === 'shoggoth.ui-prefs-v1') notify(e.newValue);
        };
        this._handler = { onPrefs, onStorage };
        window.addEventListener('shoggoth:ui-prefs', onPrefs);
        window.addEventListener('storage', onStorage);
    },
    unsubscribe: function () {
        if (!this._handler) return;
        window.removeEventListener('shoggoth:ui-prefs', this._handler.onPrefs);
        window.removeEventListener('storage', this._handler.onStorage);
        this._handler = null;
    }
};

window.getItem = function (key) {
    try {
        return localStorage.getItem(key);
    } catch {
        return null;
    }
};

window.removeItem = function (key) {
    try {
        localStorage.removeItem(key);
    } catch {
        // см. выше
    }
};

// ── Буфер обмена и файлы ─────────────────────────────────────────────────────

window.copyToClipboard = function (text) {
    if (navigator.clipboard && window.isSecureContext) {
        return navigator.clipboard.writeText(text);
    }
    // Запасной путь для http:// на хостовой машине.
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    document.execCommand('copy');
    document.body.removeChild(ta);
    return Promise.resolve();
};

// ── Cross-link'и карточек тулз (TOOL_VISIBILITY волна 1) ──────────────────────

// Скролл к сообщению + короткая подсветка («↑ вызов» / «↓ результат»).
// Повторный клик перезапускает анимацию (remove + reflow + add).
window.flashMessage = function (id, root) {
    const el = root ? root.querySelector("#" + id) : document.getElementById(id);
    if (!el) return;
    // Плавный переход через пустой промежуток запросил бы другое окно
    // раньше, чем мы достигнем цели.
    const virtual = el.closest('.chat-history');
    el.scrollIntoView({ behavior: virtual ? 'instant' : 'smooth', block: 'center' });
    el.classList.remove('flash');
    void el.offsetWidth;
    el.classList.add('flash');
    setTimeout(() => el.classList.remove('flash'), 1000);
};

// Принудительное состояние <details> для кнопки «развернуть/свернуть»:
// нативный toggle summary не связать с Blazor-состоянием без рассинхрона.
window.setDetailsOpen = function (el, open) {
    if (el) el.open = open;
};

// Скачать текст как файл (экспорт чата — обход «буфер режет длинное»).
window.downloadFile = function (filename, content) {
    const blob = new Blob([content], { type: 'text/markdown;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
    URL.revokeObjectURL(url);
};

// ── Вставка и перетаскивание файлов в поле ввода чата (Ctrl+V / drag&drop) ────
//
// Blazor-события не несут данные буфера обмена, поэтому paste перехватывается
// здесь: ЛЮБОЙ файл (картинка, документ из проводника, скриншот) грузится на
// сервер HTTP-запросом (multipart → /api/agents/<id>/attachments). Картинка из
// whitelist станет multimodal-вложением, прочее — анонсом <attachment> (агент
// читает read_file'ом). Валидация (размер) и сохранение в uploads/ — на
// сервере. Текст/выделение не трогаем — обычная вставка работает как обычно.
//
// Файлы, перетащенные в поле (drag&drop), идут тем же путём загрузки
// (uploadFilesToComposer) — отдельный транспорт не нужен.
//
// Два режима привязки:
// - пер-элементный: chatPaste.attach(el, ref) — страница чата агента
//   (AgentChat.razor), один композер, ref → OnUploadedFile(path, mime, size,
//   name);
// - page-level: chatPaste.attachPage(ref) + атрибут data-paste-agent="<id>"
//   на textarea — страницы с несколькими композерами (Agents.razor,
//   Workspace.razor): JS маршрутизирует по атрибуту → OnUploadedFileForAgent(
//   agentId, path, mime, size, name). Атрибут живёт вместе с элементом —
//   перерисовка списка нод/карточек привязку не ломает.
//
// Слушатель — делегированный (document), как autogrow/Enter выше: элемент
// поля пересоздаётся при перерисовке страницы, ссылка на него не живуча.
// Привязка (attach/attachPage) идемпотентна — страницы вызывают её после рендера.
//
// ТРАНСПОРТ (фикс падения на больших скриншотах): файл уходит HTTP-загрузкой
// (fetch multipart → /api/agents/<id>/attachments, сервер пишет стримом), а не
// base64-строкой через SignalR: мегабайтный PNG в одном WebSocket-сообщении
// ронял цикл (лимит SignalR + ×4 объёма в JS-строках). Blazor получает только
// метаданные (путь/MIME/размер/имя) — чип вложения создаётся из них.

window.chatPaste = {
    _pageRef: null,

    attach(el, dotNetRef) {
        if (el) {
            el.__chatPasteRef = dotNetRef;
        }
    },

    attachPage(dotNetRef) {
        this._pageRef = dotNetRef;
    },
};

// Мостик к глобальной доске уведомлений (NotificationService через
// NotificationPanel): .NET-сторона регистрируется здесь, а JS постит подсказки,
// не зная про страницы/компоненты. Не зарегистрирован — тихий no-op. Используется,
// например, для подсказки «файл из буфера не читается» при вставке в чат.
window.chatNotify = {
    _ref: null,
    register(ref) {
        this._ref = ref;
    },
    unregister() {
        this._ref = null;
    },
    notify(source, text, severity) {
        if (this._ref) {
            this._ref.invokeMethodAsync('Notify', source, text, severity)
                .catch(() => { /* circuit мёртв — подсказка не критична */ });
        }
    },
};

// Общая загрузка файлов в буфер вложений — используется и Ctrl+V (paste), и
// drag&drop. Разрешает целевого агента (data-paste-agent) и способ доставки
// метаданных: пер-элементный ref (AgentChat → OnUploadedFile) либо page-level
// (Agents/Workspace → OnUploadedFileForAgent). Сервер валидирует размер и
// пишет файл в uploads/, сюда приходят только метаданные.
async function uploadFilesToComposer(files, el) {
    const elementRef = el.__chatPasteRef;
    const target = el.dataset.pasteAgent;
    const pageRef = window.chatPaste._pageRef;
    // Целевой агент нужен для URL загрузки; доставить метаданные — пер-элементным
    // ref либо page-level. Нет цели или некуда доставить — загружать некуда.
    if (!target || (!elementRef && !pageRef)) {
        return;
    }

    // Состояние загрузки (#101): счётчик на стороне компонента — блокирует
    // отправку на время загрузки, рисует спиннер, показывает ошибки. receiver =
    // elementRef (AgentChat) либо pageRef (Agents/Workspace). owner — элемент для
    // остановки пакета: у AgentChat это сам textarea (отваливается, когда сессию
    // убрали/компонент размонтирован), у page-level — контейнер ВСЕЙ страницы
    // (.agent-grid/.ws-world): переживает сворачивание карточки (textarea
    // исчезает, а черновик и догрузка живут на странице) и удаление отдельного
    // агента; отваливается только при уходе со страницы.
    const receiver = elementRef || pageRef;
    const owner = elementRef ? el : (el.closest('.agent-grid, .ws-world') || el);
    const signal = (started, error) => receiver
        .invokeMethodAsync('OnUploadState', target, started, error)
        .catch(() => { /* circuit мёртв */ });
    await signal(true, null);

    // Счётчик сбалансирован: signal(true) выше отработал безусловно (его .catch
    // глотает только мёртвый circuit, где финишный сигнал всё равно ни к чему).
    const errors = [];
    for (const file of files) {
        // Композер закрыли (чат/карточку свернули, агента убили) — остаток пакета
        // не трогаем, но именно break, НЕ return: нужно дойти до signal(false) в
        // конце функции, иначе счётчик компонента останется >0 и отправка будет
        // заблокирована. Устаревшие сигналы отсекает agentId-гард в OnUploadState,
        // мёртвый circuit/disposed-компонент проглотит .catch.
        if (!owner.isConnected) break;
        try {
            const form = new FormData();
            form.append('file', file, file.name || 'paste');
            const response = await fetch(`/api/agents/${encodeURIComponent(target)}/attachments`, {
                method: 'POST',
                body: form,
            });
            if (!response.ok) {
                // Лимит/агент — сервер вернул JSON {error}; показываем его.
                let message = `HTTP ${response.status}`;
                try {
                    const body = await response.json();
                    if (body && body.error) {
                        message = body.error;
                    }
                } catch { /* не-JSON — оставляем статус */ }
                throw new Error(message);
            }

            const info = await response.json();
            if (!owner.isConnected) break;
            if (elementRef) {
                await elementRef.invokeMethodAsync(
                    'OnUploadedFile', info.path, info.mime, info.size, info.name);
            } else {
                await pageRef.invokeMethodAsync(
                    'OnUploadedFileForAgent', target, info.path, info.mime, info.size, info.name);
            }
        } catch (err) {
            if (!owner.isConnected) break;
            errors.push(`Не удалось прикрепить ${file.name}: ${err.message}`);
            console.error('chatPaste: не удалось загрузить файл в буфер вложений', err);
        }
    }

    // Разряд счётчика ВСЕГДА (и при нормальном финише, и при досрочном break):
    // signal(true) выше отработал безусловно, иначе баланс счётчика собьётся.
    await signal(false, errors.join(' ') || null);
}

document.addEventListener('paste', async (e) => {
    const el = e.target;
    if (!(el instanceof HTMLTextAreaElement)) {
        return;
    }

    const items = e.clipboardData ? e.clipboardData.items : null;
    if (!items) {
        return;
    }

    // Файлы из буфера: копия из проводника, скриншоты — всё приходит как file.
    const files = [];
    let sawFileItem = false;
    for (const item of items) {
        if (item.kind !== 'file') {
            continue;
        }
        sawFileItem = true;
        const file = item.getAsFile();
        if (file) {
            files.push(file);
        }
    }
    if (files.length === 0) {
        // Браузер сообщил о файле, но байты не отдал (буфер вернул ссылку, а не
        // данные) — подсказка про кнопку 📄 через глобальную доску. Обычная
        // вставка текста (file-item'ов нет) — не наш случай, молча выходим.
        if (sawFileItem) {
            window.chatNotify?.notify('Вложения',
                'Браузер не отдал файл из буфера — прикрепите его кнопкой 📄.',
                'warning');
        }
        return;
    }

    // Файлы — в вложения, не в текст: гасим дефолтную вставку.
    e.preventDefault();
    await uploadFilesToComposer(files, el);
});

// Drag&drop файлов в поле ввода — тот же путь загрузки, что и у Ctrl+V.
// dragover обязан preventDefault'иться, иначе браузер не разрешит drop.
// Реагируем только на привязанные композеры (есть ref или data-paste-agent),
// чтобы не мешать перетаскиванию нод в Workspace.

// Визуальная подсветка поля: класс вешаем на dragover (только когда тащат
// ФАЙЛЫ), снимаем на dragleave/drop/dragend — куда бы перетаскивание ни
// закончилось. Стиль — textarea.paste-drop-hover в app.css.
let dropHoverEl = null;

function setDropHover(el) {
    if (dropHoverEl === el) {
        return;
    }
    if (dropHoverEl) {
        dropHoverEl.classList.remove('paste-drop-hover');
    }
    dropHoverEl = el;
    if (dropHoverEl) {
        dropHoverEl.classList.add('paste-drop-hover');
    }
}

document.addEventListener('dragover', (e) => {
    const el = e.target;
    if (!(el instanceof HTMLTextAreaElement)) {
        return;
    }
    if (!el.__chatPasteRef && !el.dataset.pasteAgent) {
        return;
    }
    e.preventDefault();
    if (e.dataTransfer) {
        e.dataTransfer.dropEffect = 'copy';
    }
    // Подсвечиваем только файловый drag: types читаемы во время перетаскивания
    // (getData — уже только на drop), Files там нет при drag текста/нод.
    if (e.dataTransfer && Array.from(e.dataTransfer.types).includes('Files')) {
        setDropHover(el);
    }
});

document.addEventListener('dragleave', (e) => {
    if (e.target === dropHoverEl) {
        setDropHover(null);
    }
});

// Перетаскивание закончилось где угодно (drop мимо поля, Escape, выход за
// окно) — гасим подсветку. dragend всплывает до document.
document.addEventListener('dragend', () => setDropHover(null));

document.addEventListener('drop', async (e) => {
    const el = e.target;
    if (!(el instanceof HTMLTextAreaElement)) {
        return;
    }
    if (!el.__chatPasteRef && !el.dataset.pasteAgent) {
        return;
    }
    if (!e.dataTransfer || !e.dataTransfer.files || e.dataTransfer.files.length === 0) {
        return;
    }
    e.preventDefault();
    setDropHover(null);
    await uploadFilesToComposer(Array.from(e.dataTransfer.files), el);
});

// ── Автовысота поля ввода сообщения ──────────────────────────────────────────
// textarea растит высоту по контенту (перенос строк вместо горизонтального
// скролла). Поле стоит внизу ноды/чата — когда растёт, «съедает» область
// сообщений (flex:1), т.е. визуально увеличивается ВВЕРХ. Делегирование события:
// не нужен @ref на каждую ноду. Потолок высоты — в CSS (max-height + скролл).

function autoGrow(el) {
    // Сброс в auto — иначе scrollHeight меряется от текущей (большой) высоты.
    el.style.height = 'auto';
    el.style.height = el.scrollHeight + 'px';
}

document.addEventListener('input', (e) => {
    const el = e.target;
    if (el instanceof HTMLTextAreaElement && el.hasAttribute('data-autogrow')) {
        autoGrow(el);
        // Драфт персистит C#-сторона (AgentDraftStore) — единственный писатель.
        // JS здесь только про высоту поля; раньше он дублировал запись в
        // localStorage и гонялся с interop-сейвом ChatComposer (#129).
    }
});

// Enter в композере = отправка (@onkeydown на стороне Blazor), а не перенос
// строки. Иначе дефолт-действие вставляет «\n», генерирует oninput, и он перезаписывает
// уже очищенный драфт текстом «отправленное\n» — поле остаётся «неочищенным».
// В Blazor Server preventDefault из C#-обработчика приходит слишком поздно (дефолт
// выполняется до ответа сервера), поэтому гасим его здесь, на клиенте, синхронно.
// Shift+Enter — обычный перенос строки; IME-композицию (isComposing) не трогаем.
document.addEventListener('keydown', (e) => {
    if (e.key !== 'Enter' || e.shiftKey || e.isComposing) return;
    const el = e.target;
    if (el instanceof HTMLTextAreaElement && el.hasAttribute('data-autogrow')) {
        e.preventDefault();
    }
});

// Первичная подгонка после отрисовки (драфт, загруженный из localStorage).
window.autoGrowAll = function (selector) {
    document.querySelectorAll(selector).forEach((el) => {
        if (el instanceof HTMLTextAreaElement) {
            autoGrow(el);
        }
    });
};

// ── T-13: сохранение/восстановление позиции скролла ─────────────────────────
// Сохраняет позицию скролла в localStorage при прокрутке (debounced 500ms).
// Восстанавливает при загрузке страницы. Ключ: shoggoth.scroll.{elementId}

// Делегированный слушатель: scroll не всплывает, но ловится на document
// через capture:true. Вместо @onscroll в Blazor Server — иначе каждый тик
// прокрутки был бы round-trip'ом на сервер (событие circuit + вызов JS
// interop). Элемент помечается атрибутом data-scroll-save (идемпотентно
// переживает пересоздание DOM — в отличие от привязки к конкретному узлу).
document.addEventListener('scroll', (e) => {
    const el = e.target;
    if (el instanceof HTMLElement && el.hasAttribute('data-scroll-save')) {
        window.saveScrollPosition(el.id);
    }
}, { capture: true, passive: true });

let scrollSaveTimers = new Map();

window.saveScrollPosition = function (elementId) {
    const el = document.getElementById(elementId);
    if (!el) return;

    // Debounce: сохраняем только после остановки прокрутки (500ms).
    if (scrollSaveTimers.has(elementId)) {
        clearTimeout(scrollSaveTimers.get(elementId));
    }

    const timer = setTimeout(() => {
        try {
            localStorage.setItem(`shoggoth.scroll.${elementId}`, el.scrollTop.toString());
        } catch (e) {
            // localStorage может быть недоступен (приватный режим, quota).
        }
        scrollSaveTimers.delete(elementId);
    }, 500);

    scrollSaveTimers.set(elementId, timer);
};

window.restoreScrollPosition = function (elementId) {
    const el = document.getElementById(elementId);
    if (!el) return false;

    try {
        const saved = localStorage.getItem(`shoggoth.scroll.${elementId}`);
        if (saved !== null) {
            const pos = parseInt(saved, 10);
            if (!isNaN(pos) && pos >= 0) {
                el.scrollTop = pos;
                return true;
            }
        }
    } catch (e) {
        // localStorage может быть недоступен.
    }
    return false;
};

window.clearScrollPosition = function (elementId) {
    try {
        localStorage.removeItem(`shoggoth.scroll.${elementId}`);
    } catch (e) {
        // Игнорируем.
    }
};
