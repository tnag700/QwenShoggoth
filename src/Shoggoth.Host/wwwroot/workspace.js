// Рабочее пространство V2 (WORKSPACE_V2.md): холст с нодами-чатами.
// Позиции нод: .NET рендерит auto-layout в data-auto-x/y + style.left/top;
// JS применяет сохранённые оверрайды (localStorage), тащит ноды, рисует рёбра,
// панорамирует и зумит. .NET-перерисовки переживают через MutationObserver.
// WS_TIDY (2026-12-11): умный спавн (новая нода ищет свободное место спиралью
// от родительства, подъём z-index, панорама к ней) и кнопка «Навести
// порядок» — тидай по фактическим размерам нод с анимацией, авто-впиской и
// тостом «Отменить» (снапшот прошлой раскладки в localStorage).
(function () {
    'use strict';

    const STORAGE_KEY = 'shoggoth.workspace-layout-v1';
    const PREV_KEY = 'shoggoth.workspace-layout-prev-v1'; // снапшот для «Отменить»
    const EDGE_STYLE_KEY = 'shoggoth.workspace-edge-style-v1';
    // Фон канвы: {style, anchor, dustCount, gridMajor}. style — из реестра
    // BG_STYLES; anchor — 'world' (двигается/зумится вместе с нодами) или
    // 'screen' (стоит на месте); dustCount — число частиц пыли; gridMajor —
    // каждая 10-я линия сетки жирнее. Пыль живёт в координатах графа, поэтому
    // для неё anchor всегда 'world' (принудительно в setBg/loadBg).
    const BG_KEY = 'shoggoth.workspace-bg-v1';
    // Расталкивание перекрывающихся нод (separation): '1'/'0'. Поведенческий
    // параметр + производительность: выключено — ноды могут перекрываться.
    const SEP_KEY = 'shoggoth.workspace-sep-v1';
    // Стиль спавна нод (WORKSPACE_AESTHETICS волна 1): имя пресета из реестра
    // SPAWN_STYLES. Выбор переживает перезагрузку (localStorage).
    const SPAWN_KEY = 'shoggoth.workspace-spawn-v1';
    // Анимации рождения/смерти нод (WORKSPACE_AESTHETICS волна 2): '1'/'0'.
    const ANIM_KEY = 'shoggoth.workspace-anim-v1';
    // Экономный режим щупалец (Настройки → Производительность интерфейса):
    // '1' — кап ~30 fps физики squirm (щупальца качаются медленно, 60 кадров
    // неотличимы от 30, цена кадра вдвое); '0'/отсутствует — плавные 60 fps.
    const SQUIRM_ECO_KEY = 'shoggoth.workspace-squirm-eco-v1';
    // Стаггер массового спавна (воркфлоу): задержка рождения следующей ноды.
    const SPAWN_STAGGER_MS = 90;
    // Личные настройки UI — зеркалирует UiPrefs.StorageKey (C#, Settings →
    // Анимации). Поменяли ключ на стороне C# — поменяйте и здесь.
    const UI_PREFS_KEY = 'shoggoth.ui-prefs-v1';
    const FRESH_WINDOW_MS = 10000; // свежесть рёбер-потоков («пульс щупальца»)
    const PULSE_DUR_MS = 1100;     // длительность бегущего импульса по щупальцу
    // Раскадровка рождения/смерти (WORKSPACE_AESTHETICS §4, эскиз владельца):
    // рождение — щупальце растёт → на кончике зерно → зерно раскрывается в окно;
    // смерть симметрична — окно сжимается в зерно у места касания щупальца →
    // щупальце втягивается в родителя (зерно едет по кончику обратно).
    // Длительности роста щупальца при рождении (все стили рёбер). Момент
    // появления зерна зашит в CSS (.ws-node--birthing / ws-birth) — держим в
    // синхроне: BIRTH_SEED_AT_MS ≈ 40% от ws-birth (760ms) ≈ 300ms.
    const BIRTH_TENTACLE_MS = 300;  // рост щупальца родитель→ребёнок
    const DEATH_SHRINK_MS = 280;    // сжатие окна в зерно (на месте, у касания)
    const DEATH_RETRACT_MS = 420;   // втягивание щупальца с зерном в родителя

    // Реестр пресетов рёбер (CHAT_STYLE_EDGES волна 4): один пресет = один
    // класс + одна функция пути. Селектор — в «Настройках → Интерфейс →
    // Пространство», выбор переживает перезагрузку (localStorage). Без
    // конструкторов из комбинаций — иначе утонем в декартовом произведении.
    //
    // Функции пути получают якоря {x, y, dx, dy} — точки на периметре нод и
    // направление «центр → центр» (см. edgeBetween). Форма кривой зависит от
    // взаимного положения нод; якорь скользит по периметру непрерывно.
    const EDGE_STYLES = {
        line: {
            cls: 'ws-edge ws-edge--line',
            path: (a, b) => `M ${a.x} ${a.y} L ${b.x} ${b.y}`,
        },
        // Статичное щупальце: ЗАЛИТЫЙ сужающийся конус (tentacleOutline по
        // сэмплированной Безье со статичным изгибом) — тот же язык формы,
        // что у squirm, но без физики. flowPath: рёбра-потоки остаются
        // тонкими штрихами — конус только для иерархии.
        tentacle: {
            cls: 'ws-edge ws-edge--tentacle',
            path: staticTentacle,
            flowPath: tentaclePath,
            filled: true,
        },
        pulse: {
            cls: 'ws-edge ws-edge--pulse',
            path: tentaclePath,
        },
        glow: {
            cls: 'ws-edge ws-edge--glow',
            path: tentaclePath,
        },
        // Живое щупальце: путь считается не функцией, а физикой — цепочка
        // Верле (см. SQUIRM/syncSquirm ниже). live: true — drawEdges
        // делегирует симуляции, rAF обновляет только атрибут d. path —
        // статичный фолбэк для prefers-reduced-motion.
        squirm: {
            cls: 'ws-edge ws-edge--squirm',
            path: tentaclePath,
            live: true,
        },
    };

    // Реестр фонов канвы (Настройки → Интерфейс → Пространство → Фон канвы).
    // kind 'css' — паттерн через data-ws-bg на .ws-canvas (правила в app.css),
    // cell — шаг паттерна в px (JS масштабирует его в --ws-bg-size, когда фон
    // привязан к графу). kind 'canvas' — сцена на слое <canvas> (rAF;
    // prefers-reduced-motion → статичный кадр). Выбор переживает перезагрузку
    // (localStorage), применяется на ходу — как EDGE_STYLES.
    const BG_STYLES = {
        dots: { kind: 'css', cell: 24 },
        grid: { kind: 'css', cell: 28 },
        dust: { kind: 'canvas', draw: drawDust },
    };

    // Производительность слоя фона (canvas-сцены):
    // BG_MAX_DPR — кап разрешения backing store: пыль мягкая, на 1.25x не
    //   заметимы, а пикселей в ~2.5 раза меньше, чем на 2x (стоимость кадра
    //   растёт как dpr²);
    // BG_MIN_FRAME_MS — кап 30 fps: пыль всплывает медленно (4–24 px/с),
    //   60 кадров неотличимы от 30, цена кадра вдвое;
    // BG_COLORS_TTL_MS — как часто перечитывать CSS-переменные темы
    //   (getComputedStyle дорогой, каждый кадр не нужен).
    const BG_MAX_DPR = 1.25;
    const BG_MIN_FRAME_MS = 33;
    const BG_COLORS_TTL_MS = 1000;

    // ── Живое щупальце (squirm): физика Верле ─────────────────────────────
    // Каждое ребро = цепочка из SQUIRM.points точек с ограничениями
    // расстояния; концы прибиты к якорям на периметрах нод. «Пловецкая»
    // волна (две гармоники, случайная фаза на ребро) + лёгкая гравитация —
    // щупальца покачиваются и провисают; при драге ноды цепочка хлещет
    // следом (Верле сам даёт инерцию и запаздывание).
    const SQUIRM = {
        points: 12,      // звеньев цепочки
        slack: 1.06,     // провис: сумма звеньев чуть длиннее расстояния
        iterations: 3,   // итераций релаксации ограничений на кадр
        damping: 0.94,   // затухание скорости Верле
        gravity: 26,     // px/s² — «тонет в бездне»
        waveAmp: 150,    // px/s² — амплитуда «пловецкой» волны
        waveSpeed: 1.9,  // рад/с
    };
    // Экономный режим (SQUIRM_ECO_KEY): кап ~30 fps физики squirm — те же 33 мс,
    // что у пыли (BG_MIN_FRAME_MS): органичное медленное движение не требует 60.
    const SQUIRM_ECO_MIN_FRAME_MS = 33;
    // Геометрический каллинг щупальцев: запас (ЭКРАННЫХ px) вокруг bbox ребра —
    // если цепочка точек + якоря (с этим запасом) не пересекает видимый world-
    // прямоугольник, физику на кадр пропускаем. Запас укрывает толщину щупальца
    // (основание ~6 px) и качание средних звеньев, чтобы частично видимое ребро
    // не замирало. Делится на scale — запас постоянен в ЭКРАННЫХ пикселях.
    const SQUIRM_CULL_MARGIN = 32;

    // Щупальце: кубическая Безье. Управляющие точки оттягиваются от якоря по
    // направлению «центр своей ноды → центр чужой», поэтому кривая органична
    // при любом взаимном положении нод: ребёнок снизу «висит» как раньше,
    // ребёнок сверху «тянется» вверх, сосед сбоку соединяется горизонтально.
    // k клампим: короткие рёбра не скручиваются, длинные не превращаются в петлю.
    function tentaclePath(a, b) {
        const k = Math.min(130, Math.max(26, Math.hypot(b.x - a.x, b.y - a.y) * 0.42));
        const c1 = { x: a.x + a.dx * k, y: a.y + a.dy * k };
        const c2 = { x: b.x + b.dx * k, y: b.y + b.dy * k };
        return `M ${a.x} ${a.y} C ${c1.x} ${c1.y}, ${c2.x} ${c2.y}, ${b.x} ${b.y}`;
    }

    // Прямоугольник ноды в мировых координатах.
    function rectOf(node) {
        const p = pos(node);
        return { x: p.x, y: p.y, w: node.offsetWidth, h: node.offsetHeight };
    }

    // Якорь на границе ноды: точка периметра в направлении центра второй ноды
    // + единичное направление (для управляющих точек Безье). Якорь —
    // непрерывная функция направления: при перетаскивании ноды он СКОЛЬЗИТ
    // по периметру, а не прыгает между сторонами. «Перепрыгивание» происходит
    // ровно в углу, где сходятся два ребра, — и там оно незаметно: позиции
    // на обоих ребрах совпадают. Нормировка: луч из центра выходит за
    // периметр там, где max(|dx|/hw, |dy|/hh) = 1 — это и есть «нормализованное
    // значение» до смены ребра.
    function perimeterAnchor(rect, tx, ty) {
        const cx = rect.x + rect.w / 2;
        const cy = rect.y + rect.h / 2;
        let dx = tx - cx;
        let dy = ty - cy;
        if (dx === 0 && dy === 0) { dx = 0; dy = 1; } // центры совпали — вырожденный случай
        const len = Math.hypot(dx, dy);
        dx /= len;
        dy /= len;
        const t = 1 / Math.max(Math.abs(dx) / (rect.w / 2), Math.abs(dy) / (rect.h / 2));
        return { x: cx + dx * t, y: cy + dy * t, dx, dy };
    }

    // Ребро между двумя нодами: якоря на периметрах + направления «центр → центр».
    function edgeBetween(a, b) {
        const ca = { x: a.x + a.w / 2, y: a.y + a.h / 2 };
        const cb = { x: b.x + b.w / 2, y: b.y + b.h / 2 };
        return {
            from: perimeterAnchor(a, cb.x, cb.y),
            to: perimeterAnchor(b, ca.x, ca.y),
        };
    }

    let container = null; // .ws-canvas (viewport)
    let world = null;     // .ws-world (трансформируемый слой)
    let edgesSvg = null;  // svg для рёбер

    const state = {
        scale: 1,
        ox: 0,
        oy: 0,
        saved: {},        // id -> {x, y, w, h} оверрайды из localStorage
        dragging: null,
        resizing: null,
        panning: null,
        edgeStyle: 'line', // пресет рёбер (реестр выше)
        spawnStyle: 'tree', // стиль спавна нод (реестр SPAWN_STYLES ниже)
        animEnabled: true, // анимации рождения/смерти (настройка ANIM_KEY)
        nodeSnapshots: {}, // снимки живых нод для «оболочки» при смерти
        birthingEdges: new Map(), // рёбра, растущие при рождении: "parent:child" → задержка стаггера (мс)
        edgeTimer: null,   // id интервала перерисовки рёбер (гасится, audit)
        liveEdges: new Map(), // squirm: ключ ребра → {path, pts, якоря, фаза}
        liveRaf: null,        // squirm: id requestAnimationFrame
        liveLast: 0,          // squirm: метка времени предыдущего кадра
        liveLastDraw: 0,      // squirm: метка последнего ПРОРИСОВАНного кадра (эко-кап fps)
        squirmEco: false,     // squirm: экономный режим (кап ~30 fps, настройка)
        lastSnapshotT: 0,     // снимки нод для «оболочки» смерти: троттл ~1/с
        topZ: 0,             // z-order: взаимодействие с нодой поднимает её
        knownIds: new Set(), // реестр нод для детекта спавна (observe)
        panAnim: null,       // rAF авто-панорамы к только что заспавненной ноде
        bgStyle: 'dust', // пресет фона канвы (реестр BG_STYLES выше)
        bgAnchor: 'world',    // 'world' — фон едет с нодами, 'screen' — стоит
        bgDustCount: 150,     // число частиц пыли (настройка, слайдер)
        bgDustLife: 20,       // время жизни частицы, сек (настройка, слайдер)
        bgGridMajor: true,    // каждая 10-я линия сетки жирнее (настройка)
        // BIOLUMINESCENCE: свечение активных нод в пыли бездны (только тёмная
        // тема). bgBio — мастер; bgBioHalo — видимый ореол вокруг ноды;
        // bgBioColorMode — 'accent' (цвет рамки агента) | 'custom' (bgBioColor);
        // bgBubbleGap — базовая пауза между выбросами пузырей, сек (слайдер).
        bgBio: true,
        bgBioHalo: true,
        bgBioColorMode: 'accent',
        bgBioColor: '#67e8f9',
        bgBubbleGap: 60,
        bgParticles: [],      // частицы пыли: мировые координаты + скорость
        bgBubbles: [],        // пузыри «выбросов» (эстетика погружения в бездну)
        nextBurstT: 0,        // момент следующего выброса пузырей (сек, 0 — не задан)
        bgLastT: 0,           // время предыдущего кадра пыли (сек) для dt
        bgCanvas: null,       // <canvas> слоя фона (только kind 'canvas')
        bgCtx: null,          // 2d-контекст слоя фона
        bgRaf: null,          // id rAF-цикла фона (гасится при смене стиля)
        bgLastDrawTs: 0,      // метка последнего нарисованного кадра (кап 30 fps)
        bgWorkEMA: 0,         // EMA времени отрисовки (мс) — адаптив частиц
        bgPerfScale: 1,       // адаптивный множитель числа частиц (0.3..1)
        sepEnabled: true,     // расталкивание перекрывающихся нод (настройка)
    };

    function init(canvasId) {
        container = document.getElementById(canvasId);
        if (!container) return;
        world = container.querySelector('.ws-world');
        edgesSvg = container.querySelector('.ws-edges');
        stopSquirm(); // audit: реинит после навигации — старая Map ссылается на мёртвый DOM
        stopBgLoop(); // audit: то же для rAF-цикла фона прошлой навигации
        hideToast(); // тост прошлой навигации висел в мёртвом DOM
        // audit: авто-панорам спавна (animatePan) — гасим при реините, иначе
        // хвост анимации спорил бы с вьюпортом новой страницы.
        if (state.panAnim) {
            cancelAnimationFrame(state.panAnim);
            state.panAnim = null;
        }
        loadSaved();
        loadEdgeStyle();
        loadSpawnStyle();
        loadAnim();
        loadSquirmEco();
        loadBg();
        loadSep();
        applyMotionSettings();
        applyBg();
        applySaved();
        // Реестр «уже видимых» нод: детект спавна (detectSpawns) срабатывает
        // только на реально новые ноды, а не на всё, что есть при загрузке.
        state.knownIds = new Set(nodes().map(n => n.dataset.agentId));
        // Снимки прошлой навигации — мусор: knownIds сброшен, «смерти» старых
        // нод detectSpawns не увидит и снимки копились бы вечно.
        state.nodeSnapshots = {};
        drawEdges();
        applyTransform();
        bind();
        observe();
        bindReducedMotion();

        // Периодическая перерисовка рёбер: «свежесть» потоков затухает по
        // времени, а data-атрибуты обновляются только при перерисовке .NET.
        // 3 c — пульс гаснет сам, без опроса сервера.
        // Аудит: таймер гасится сам, когда канвас отсоединён от DOM (уход со
        // страницы), и пересоздаётся при повторном init (навигация туда-обратно
        // без дублирования интервалов).
        if (state.edgeTimer) {
            clearInterval(state.edgeTimer);
            state.edgeTimer = null;
        }
        state.edgeTimer = setInterval(() => {
            if (!container || !container.isConnected) {
                clearInterval(state.edgeTimer);
                state.edgeTimer = null;
                return;
            }
            drawEdges();
        }, 3000);
    }

    function loadEdgeStyle() {
        try {
            const saved = localStorage.getItem(EDGE_STYLE_KEY);
            if (saved && EDGE_STYLES[saved]) state.edgeStyle = saved;
        } catch {
            // localStorage недоступен — дефолт (прямые линии).
        }
    }

    function loadSpawnStyle() {
        try {
            const saved = localStorage.getItem(SPAWN_KEY);
            // Object.hasOwn — не «истинностное» значение: битое/подставное
            // значение из localStorage ('constructor'/'toString' и т.п.) не
            // должно приниматься за валидный пресет (иначе placeSpawn упадёт).
            if (saved && Object.hasOwn(SPAWN_STYLES, saved)) state.spawnStyle = saved;
        } catch {
            // localStorage недоступен — дефолт (дерево).
        }
    }

    function loadAnim() {
        state.animEnabled = true;
        try {
            const saved = localStorage.getItem(ANIM_KEY);
            if (saved !== null) state.animEnabled = saved === '1';
        } catch {
            // localStorage недоступен — дефолт (включено).
        }
    }

    function loadSquirmEco() {
        state.squirmEco = false;
        try {
            const saved = localStorage.getItem(SQUIRM_ECO_KEY);
            if (saved !== null) state.squirmEco = saved === '1';
        } catch {
            // localStorage недоступен — дефолт (плавные 60 fps).
        }
    }

    function loadSep() {
        state.sepEnabled = true;
        try {
            const saved = localStorage.getItem(SEP_KEY);
            if (saved !== null) state.sepEnabled = saved === '1';
        } catch {
            // localStorage недоступен — дефолт (включено).
        }
    }

    function loadSaved() {
        try {
            state.saved = JSON.parse(localStorage.getItem(STORAGE_KEY) || '{}');
        } catch {
            state.saved = {};
        }
    }

    function saveSaved() {
        try {
            localStorage.setItem(STORAGE_KEY, JSON.stringify(state.saved));
        } catch {
            // localStorage недоступен/квота — раскладка живёт в памяти, драг не роняем.
        }
    }

    function nodes() {
        return world ? Array.from(world.querySelectorAll('.ws-node')) : [];
    }

    // Минимальный размер окна канвы — единый источник истины: CSS-переменные
    // (--ws-node-min-w/--ws-node-min-h), фолбэк 400/300 если их нет.
    // Читаем от конкретного узла: кастомные свойства наследуются, поэтому
    // нода без своего переопределения получает значения :root, а переопределившая
    // (браузер-превью) — свои. Ожидаются px. Number.isFinite, а не «|| фолбэк»:
    // 0 — валидное значение переменной, а не отсутствие (NaN/пусто → фолбэк).
    // Кэш минимумов нод: --ws-node-min-* задаётся классом ноды (дефолт 400×300,
    // браузер-превью 200×140, процесс-нода 220×120) и в рантайме не меняется,
    // а getComputedStyle вынуждает resolve стилей. WeakMap по элементу — запись
    // живёт ровно столько, сколько нода в DOM (ушла нода — запись соберётся).
    const nodeMinSizeCache = new WeakMap();
    function nodeMinSize(node) {
        const el = node || document.documentElement;
        const cached = nodeMinSizeCache.get(el);
        if (cached) return cached;
        const cs = getComputedStyle(el);
        const px = (name, fallback) => {
            const v = parseFloat(cs.getPropertyValue(name));
            return Number.isFinite(v) ? v : fallback;
        };
        const size = { w: px('--ws-node-min-w', 400), h: px('--ws-node-min-h', 300) };
        nodeMinSizeCache.set(el, size);
        return size;
    }

    // .NET кладёт auto-layout в data-auto-x/y; style.left/top может быть
    // переопределён JS — оригиналом считаем именно data-атрибуты.
    function autoPos(node) {
        return {
            x: parseFloat(node.dataset.autoX || 0),
            y: parseFloat(node.dataset.autoY || 0),
        };
    }

    function applySaved() {
        markDustGridDirty();
        nodes().forEach(node => {
            const p = state.saved[node.dataset.agentId];
            if (!p) return;
            if (p.x !== undefined) node.style.left = p.x + 'px';
            if (p.y !== undefined) node.style.top = p.y + 'px';
            // Старые оверрайды меньше минимума подтягиваем до него; минимум —
            // свой у ноды (браузер-превью переопределяет --ws-node-min-*).
            const resizable = !!node.querySelector('.ws-resize');
            const min = resizable ? nodeMinSize(node) : null;
            if (p.w) node.style.width = (resizable ? Math.max(min.w, p.w) : p.w) + 'px';
            if (p.h) node.style.height = (resizable ? Math.max(min.h, p.h) : p.h) + 'px';
        });
    }

    // Стрелка направления иерархии (TEAM_SETUP волна 2): «спускающееся дерево» —
    // маркер на конце ребра родитель→ребёнок (у ребёнка), видно кто кого породил.
    // Определяется один раз в <defs> (drawEdges сохраняет defs при очистке путей).
    function ensureArrowDefs() {
        if (!edgesSvg || edgesSvg.querySelector('defs')) return;
        const NS = 'http://www.w3.org/2000/svg';
        const defs = document.createElementNS(NS, 'defs');
        const marker = document.createElementNS(NS, 'marker');
        marker.setAttribute('id', 'ws-arrow');
        marker.setAttribute('viewBox', '0 0 10 10');
        marker.setAttribute('refX', '9');
        marker.setAttribute('refY', '5');
        marker.setAttribute('markerWidth', '7');
        marker.setAttribute('markerHeight', '7');
        marker.setAttribute('orient', 'auto');
        const tip = document.createElementNS(NS, 'path');
        tip.setAttribute('d', 'M 0 0 L 10 5 L 0 10 z');
        tip.setAttribute('fill', 'var(--accent, #6ea8fe)');
        marker.appendChild(tip);
        defs.appendChild(marker);
        edgesSvg.appendChild(defs);
    }

    // Классы ребра-потока (кто писал в ноду). Свежее (<10 c) зеленеет; пульс +
    // бегущий штрих добавляем только при включённой анимации (animEnabled) —
    // «анимации опциональны». Штрих бежит от источника к цели (направление
    // активности), см. .ws-edge-flowing в app.css.
    function flowEdgeClass(fresh) {
        if (!fresh) return 'ws-edge ws-edge-flow';
        if (!state.animEnabled) return 'ws-edge ws-edge-flow ws-edge-fresh';
        return 'ws-edge ws-edge-flow ws-edge-fresh ws-edge-flowing';
    }

    function drawEdges() {
        if (!edgesSvg) return;
        ensureArrowDefs();
        const style = EDGE_STYLES[state.edgeStyle] || EDGE_STYLES.line;
        // Живое щупальце: пути постоянные, их двигает физика (rAF) — при
        // драге/ресайзе обновляем только якоря, SVG не пересоздаём.
        // prefers-reduced-motion: статичные сужающиеся щупальца.
        if (style.live) {
            // Единый motion-флаг (applyMotionSettings): анимации выключены или
            // reduced-motion — статичные щупальца вместо физики.
            if (container && container.hasAttribute('data-motion-off')) {
                stopSquirm();
                renderStaticSquirm(style);
            } else {
                syncSquirm(style);
            }
            return;
        }
        stopSquirm();
        // Очистка путей с сохранением <defs> (маркер стрелки) — не пересоздаём.
        for (let i = edgesSvg.childNodes.length - 1; i >= 0; i--) {
            const child = edgesSvg.childNodes[i];
            if (child.nodeName !== 'defs') edgesSvg.removeChild(child);
        }
        const byId = {};
        const rects = {};
        nodes().forEach(n => {
            byId[n.dataset.agentId] = n;
            rects[n.dataset.agentId] = rectOf(n);
        });
        const now = Date.now();
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (!parentId || !byId[parentId]) return;
            // Иерархия спавна: якоря — точки на периметрах в направлении
            // друг на друга, при перетаскивании скользят по краю нод без
            // скачков. «Толстые ленивые щупальца», пресет задаёт форму пути.
            // Стрелка (marker-end) — от родителя к ребёнку (TEAM_SETUP).
            const hier = edgeBetween(rects[parentId], rects[n.dataset.agentId]);
            // Залитый пресет: marker-end не ставим (на замкнутом контуре
            // маркер сел бы в основание и смотрел бы назад) — вместо него
            // жало-стрелка на кончике.
            const edgeKey = parentId + ':' + n.dataset.agentId;
            const birthing = state.birthingEdges.has(edgeKey);
            const birthingDelay = birthing ? state.birthingEdges.get(edgeKey) : 0;
            const hierPath = addEdge(style, hier.from, hier.to, null, !style.filled);
            if (style.filled) {
                // Рождение: конус «выдвигается» от родителя (частичная Безье),
                // жало-стрелка появляется на кончике после роста.
                if (birthing) primeFilledGrowth(hierPath, edgeKey, hier.from, hier.to, birthingDelay);
                else addStinger(hier.from, hier.to);
            } else if (birthing) {
                // Рождение (штриховой стиль): ребро «прорастает» от родителя.
                primeEdgeGrowth(hierPath, edgeKey, birthingDelay);
            }
            // Рёбра-потоки (CHAT_STYLE_EDGES волна 4): data-flow-in=
            // "fromId:epochMs,..." — кто писал в эту ноду. Тоже от границы
            // к границе (не из центра в центр — линия не режет ноды).
            // Свежесть считает JS (now - ts): атрибут не протухает между
            // перерисовками .NET.
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId) return;
                if (!byId[fromId]) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                const flow = edgeBetween(rects[fromId], rects[n.dataset.agentId]);
                addEdge(style, flow.from, flow.to, flowEdgeClass(fresh));
            });
        });
    }

    function addEdge(style, from, to, cls, marker) {
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        // Залитые пресеты (tentacle) рисуют иерархию конусом; рёбра-потоки
        // остаются тонкими штрихами (flowPath).
        const pathFn = cls && style.flowPath ? style.flowPath : style.path;
        path.setAttribute('d', pathFn(from, to));
        path.setAttribute('class', cls || style.cls);
        if (marker) path.setAttribute('marker-end', 'url(#ws-arrow)');
        edgesSvg.appendChild(path);
        return path;
    }

    // ── squirm: живое щупальце (физика Верле) ──────────────────────────────
    // Публичное API не меняет: пресет ведёт себя как остальные, только путь
    // живёт в симуляции. Жизненный цикл: syncSquirm (десктоп-дифф рёбер из
    // drawEdges) → ensureSquirmLoop (rAF) → stepSquirm (кадры). Останавливается
    // сам: канвас отсоединён, рёбер не осталось, стиль сменили (stopSquirm).

    // Глобальная опция приложения (Настройки → Анимации): игнорировать
    // системное «уменьшение движения». Тот же localStorage-ключ, что у
    // страницы настроек (UI_PREFS_KEY = UiPrefs.StorageKey). Юзер мог выключить
    // анимации в Windows ради ресурсов (под LLM), но всё равно хотеть тентакли.
    function ignoreReducedMotion() {
        try {
            const p = JSON.parse(localStorage.getItem(UI_PREFS_KEY) || 'null');
            return !!(p && p.IgnoreReducedMotion);
        } catch {
            return false;
        }
    }

    function prefersReducedMotion(override = ignoreReducedMotion()) {
        if (override) return false;
        return !!(window.matchMedia &&
            window.matchMedia('(prefers-reduced-motion: reduce)').matches);
    }

    // CSS тоже уважает prefers-reduced-motion (app.css: .ws-node--moving /
    // .ws-node--spawn). Класс на <html> включает оверрайд там
    // (html:not(.motion-override)) — ставим при init, опция читается
    // из localStorage, навигация на страницу = свежий init.
    //
    // Единый motion-флаг канвы: data-motion-off = «анимации выключены»
    // (ANIM_KEY) ИЛИ системное reduced-motion (без оверрайда). Щупальца
    // (drawEdges) и горошины доски (board.js читает атрибут с канвы) смотрят
    // на него — вместо своего поллинга localStorage/matchMedia. Обновляется
    // setAnimEnabled, сменой reduced-motion и storage-событием (вкладки).
    function applyMotionSettings() {
        const override = ignoreReducedMotion();
        document.documentElement.classList.toggle('motion-override', override);
        if (container) {
            container.toggleAttribute('data-motion-off',
                !state.animEnabled || prefersReducedMotion(override));
        }
    }

    // Дифф: желаемые рёбра (тот же обход, что в статичном drawEdges:
    // иерархия спавна + потоки сообщений) ↔ Map живых цепочек. Новые —
    // создаём, пропавшие — удаляем, у живых обновляем якоря и классы
    // (свежесть потока пересчитывается тем же 3-секундным таймером).
    function syncSquirm(style) {
        // SVG принадлежит squirm-режиму эксклюзивно: убираем «осиротевшие»
        // пути от статичных пресетов (смена стиля line/tentacle/… → squirm —
        // drawEdges для live-стиля не чистит SVG целиком) и от статичного
        // рендера prefers-reduced-motion. Отслеживаем только то, что живёт в
        // state.liveEdges; <defs> (маркер стрелки) не трогаем.
        const owned = new Set();
        state.liveEdges.forEach(sim => {
            owned.add(sim.path);
            if (sim.comet) owned.add(sim.comet);
        });
        for (let i = edgesSvg.childNodes.length - 1; i >= 0; i--) {
            const child = edgesSvg.childNodes[i];
            if (child.nodeName !== 'defs' && !owned.has(child)) {
                edgesSvg.removeChild(child);
            }
        }
        const byId = {};
        const rects = {};
        nodes().forEach(n => {
            byId[n.dataset.agentId] = n;
            rects[n.dataset.agentId] = rectOf(n);
        });
        const now = Date.now();
        const desired = new Map();
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (parentId && byId[parentId]) {
                const e = edgeBetween(rects[parentId], rects[n.dataset.agentId]);
                desired.set('h:' + parentId + '>' + n.dataset.agentId,
                    {
                        cls: style.cls, from: e.from, to: e.to, marker: false,
                        filled: true, parentId, childId: n.dataset.agentId,
                    });
            }
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId || !byId[fromId]) return;
                // Прямая пара «родитель↔ребёнок» уже показана щупальцем (импульс
                // вниз/вверх) — отдельное тонкое ребро было бы дублем.
                if (fromId === parentId) return;
                if (byId[fromId].dataset.parent === n.dataset.agentId) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                const e = edgeBetween(rects[fromId], rects[n.dataset.agentId]);
                desired.set('f:' + fromId + '>' + n.dataset.agentId, {
                    cls: flowEdgeClass(fresh),
                    from: e.from, to: e.to, marker: false, filled: false,
                });
            });
        });
        for (const [key, sim] of state.liveEdges) {
            if (!desired.has(key)) {
                sim.path.remove();
                if (sim.comet) sim.comet.remove();
                state.liveEdges.delete(key);
            }
        }
        for (const [key, d] of desired) {
            let sim = state.liveEdges.get(key);
            if (!sim) {
                sim = makeSquirmEdge(d.cls, d.from, d.to, d.marker, d.filled,
                    d.parentId, d.childId);
                // Рождение: щупальце «выдвигается» из родителя — якорь ребёнка
                // стартует от якоря родителя, физика Верле тянет цепочку за ним
                // (stepSquirm интерполирует bx/by). Цепочку сворачиваем в точку
                // основания, чтобы конус «вылезал», а не появлялся целиком.
                const birthingKey = d.parentId ? d.parentId + ':' + d.childId : null;
                if (birthingKey && state.birthingEdges.has(birthingKey)) {
                    const bd = state.birthingEdges.get(birthingKey);
                    state.birthingEdges.delete(birthingKey);
                    sim.birth = {
                        start: performance.now() + Math.max(0, bd),
                        dur: BIRTH_TENTACLE_MS,
                        fx: d.from.x, fy: d.from.y, tx: d.to.x, ty: d.to.y,
                    };
                    sim.bx = d.from.x;
                    sim.by = d.from.y;
                    for (const p of sim.pts) {
                        p.x = d.from.x; p.y = d.from.y;
                        p.px = d.from.x; p.py = d.from.y;
                    }
                }
                state.liveEdges.set(key, sim);
            } else {
                sim.path.setAttribute('class', d.cls);
                sim.ax = d.from.x;
                sim.ay = d.from.y;
                if (sim.birth) {
                    // Якорь ведёт интерполяция рождения; обновляем лишь цель
                    // (ноду могли сдвинуть во время роста).
                    sim.birth.tx = d.to.x;
                    sim.birth.ty = d.to.y;
                } else {
                    sim.bx = d.to.x;
                    sim.by = d.to.y;
                }
            }
        }
        // Ссылки на элементы нод для updatePulses (вместо скана nodes() каждый кадр).
        // Элементы стабильны: Blazor обновляет data-flow-in на месте (оболочка .ws-node
        // не размонтируется виртуализацией), поэтому ссылки валидны между вызовами
        // syncSquirm. У flow-рёбер (filled=false) нет parentId/childId — updatePulses
        // их и так пропускает.
        state.liveEdges.forEach(sim => {
            sim.parent = sim.parentId ? byId[sim.parentId] : null;
            sim.child = sim.childId ? byId[sim.childId] : null;
        });
        ensureSquirmLoop();
    }

    function makeSquirmEdge(cls, from, to, marker, filled, parentId, childId) {
        const n = SQUIRM.points;
        const dx = to.x - from.x;
        const dy = to.y - from.y;
        const len = Math.hypot(dx, dy) || 1;
        const px = -dy / len; // перпендикуляр — начальный изгиб дуги
        const py = dx / len;
        const pts = [];
        for (let i = 0; i < n; i++) {
            const t = i / (n - 1);
            const bend = Math.sin(t * Math.PI) * Math.min(14, len * 0.08);
            const x = from.x + dx * t + px * bend;
            const y = from.y + dy * t + py * bend;
            pts.push({ x, y, px: x, py: y });
        }
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('class', cls);
        if (marker) path.setAttribute('marker-end', 'url(#ws-arrow)');
        edgesSvg.appendChild(path);
        // Импульс «директор↔подчиненный»: для щупальца — световой комет,
        // бегущий по осевой от основания к кончику (вниз) или обратно (вверх).
        let comet = null;
        if (filled) {
            comet = document.createElementNS('http://www.w3.org/2000/svg', 'path');
            comet.setAttribute('class', 'ws-tentacle-comet');
            comet.style.display = 'none';
            edgesSvg.appendChild(comet);
        }
        const now = Date.now();
        return {
            path,
            comet,
            pts,
            filled: !!filled, // true — щупальце (залитый конус), false — линия потока
            parentId: parentId || null,
            childId: childId || null,
            seenDown: now, // последний обработанный timestamp «вниз» (parent→child)
            seenUp: now,   // …и «вверх» (child→parent)
            pulse: null,   // { dir: +1|-1, start } — бегущий импульс
            energy: 0,     // 0..1 — подхлёст физики на время импульса
            ax: from.x, ay: from.y, // якоря (цели для концов цепочки)
            bx: to.x, by: to.y,
            culled: false, // геометрический каллинг: вне экрана — физику пропускаем (stepSquirm)
            birth: null,   // { start, dur, fx, fy, tx, ty } — выдвигание при рождении
            phase: Math.random() * Math.PI * 2, // у каждого щупальца свой ритм
        };
    }

    function stepSquirm(dt, now) {
        const t = now * 0.001;
        const dt2 = dt * dt;
        // Видимый world-прямоугольник (экран → мир через панораму/зум) — считаем
        // ОДИН раз на кадр для геометрического каллинга всех рёбер.
        const scale = state.scale || 1;
        const cw = container ? container.clientWidth : 0;
        const ch = container ? container.clientHeight : 0;
        const vLeft = -state.ox / scale;
        const vTop = -state.oy / scale;
        const vRight = (cw - state.ox) / scale;
        const vBottom = (ch - state.oy) / scale;
        const margin = SQUIRM_CULL_MARGIN / scale;
        state.liveEdges.forEach(sim => {
            // Геометрический каллинг: пересекает ли ребро экран? Кривая лежит в
            // выпуклой оболочке цепочки точек (Catmull-Rom проходит через точки),
            // поэтому bbox точек + якорей с запасом — ОЦЕНКА СЗАДИ: bbox вне
            // экрана — путь точно вне. Вне экрана — пропускаем физику (путь
            // остаётся как есть; при возврате в кадр Верле дотянет цепочку к
            // якорям). sim.culled читает updatePulses (не рисуем комету за кадром).
            let minX = sim.ax, maxX = sim.ax, minY = sim.ay, maxY = sim.ay;
            if (sim.bx < minX) minX = sim.bx; else if (sim.bx > maxX) maxX = sim.bx;
            if (sim.by < minY) minY = sim.by; else if (sim.by > maxY) maxY = sim.by;
            const pts = sim.pts;
            for (let i = 0; i < pts.length; i++) {
                const p = pts[i];
                if (p.x < minX) minX = p.x; else if (p.x > maxX) maxX = p.x;
                if (p.y < minY) minY = p.y; else if (p.y > maxY) maxY = p.y;
            }
            if (maxX + margin < vLeft || minX - margin > vRight ||
                maxY + margin < vTop || minY - margin > vBottom) {
                sim.culled = true;
                return;
            }
            sim.culled = false;
            // Рождение: якорь ребёнка плавно выдвигается от родителя к цели
            // (ease-out). Концы цепочки прибиты к якорям ниже — щупальце
            // «выползает» из родителя, физика тянет средние звенья за ними.
            if (sim.birth) {
                const p = Math.min(1, Math.max(0, (now - sim.birth.start) / sim.birth.dur));
                if (p >= 1) {
                    sim.bx = sim.birth.tx;
                    sim.by = sim.birth.ty;
                    sim.birth = null;
                } else {
                    const e = 1 - (1 - p) * (1 - p);
                    sim.bx = sim.birth.fx + (sim.birth.tx - sim.birth.fx) * e;
                    sim.by = sim.birth.fy + (sim.birth.ty - sim.birth.fy) * e;
                }
            }
            const n = pts.length;
            const dx = sim.bx - sim.ax;
            const dy = sim.by - sim.ay;
            // sqrt(x²+y²) вместо Math.hypot: hypot страхуется от переполнения
            // (лишние деления/проверки), а здесь заведомо малые пиксельные
            // значения — на горячем пути (на каждый ребро-кадр) это заметно.
            const dist = Math.sqrt(dx * dx + dy * dy) || 1;
            const perpX = -dy / dist; // перпендикуляр «якорь→якорь»
            const perpY = dx / dist;
            const rest = dist * SQUIRM.slack / (n - 1);
            // Концы прибиты к якорям (скользят по периметру нод).
            pts[0].x = sim.ax; pts[0].y = sim.ay;
            pts[n - 1].x = sim.bx; pts[n - 1].y = sim.by;
            // Интегрирование: Верле + гравитация + «пловецкая» волна
            // (две гармоники — движение не механическое).
            for (let i = 1; i < n - 1; i++) {
                const p = pts[i];
                const wave =
                    Math.sin(t * SQUIRM.waveSpeed + sim.phase + i * 0.75) * 0.7 +
                    Math.sin(t * SQUIRM.waveSpeed * 0.53 + sim.phase * 1.7 + i * 0.35) * 0.3;
                const vx = (p.x - p.px) * SQUIRM.damping;
                const vy = (p.y - p.py) * SQUIRM.damping;
                p.px = p.x;
                p.py = p.y;
                // Энергия импульса (директор↔подчиненный) подхлёстывает волну:
                // щупальце «чуёт» в момент передачи, затем затухает.
                const amp = SQUIRM.waveAmp * (1 + (sim.energy || 0) * 1.8);
                p.x += vx + perpX * wave * amp * dt2;
                p.y += vy + (perpY * wave * amp + SQUIRM.gravity) * dt2;
            }
            // Ограничения расстояния: концы неподвижны, средние делят
            // поправку пополам; несколько итераций — цепочка почти не тянется.
            for (let iter = 0; iter < SQUIRM.iterations; iter++) {
                for (let i = 0; i < n - 1; i++) {
                    const p = pts[i];
                    const q = pts[i + 1];
                    let ddx = q.x - p.x;
                    let ddy = q.y - p.y;
                    // sqrt вместо hypot — самая горячая строка физики (итерации
                    // × звенья × рёбра × кадры); см. комментарий выше.
                    const d = Math.sqrt(ddx * ddx + ddy * ddy);
                    if (d === 0) continue;
                    const diff = (d - rest) / d;
                    ddx *= diff;
                    ddy *= diff;
                    if (i === 0) {                 // p прибит
                        q.x -= ddx; q.y -= ddy;
                    } else if (i + 1 === n - 1) {  // q прибит
                        p.x += ddx; p.y += ddy;
                    } else {
                        p.x += ddx * 0.5; p.y += ddy * 0.5;
                        q.x -= ddx * 0.5; q.y -= ddy * 0.5;
                    }
                }
            }
            sim.path.setAttribute('d', sim.filled ? tentacleOutline(pts) : squirmPath(pts));
        });
    }

    // Catmull-Rom → кубические Безье через все точки. move=true — начать с M,
    // false — продолжить C-сегментами от текущей точки (замкнутый контур).
    function catmullRom(pts, move) {
        const n = pts.length;
        let d = move ? 'M ' + round1(pts[0].x) + ' ' + round1(pts[0].y) : '';
        for (let i = 0; i < n - 1; i++) {
            const p0 = pts[i > 0 ? i - 1 : 0];
            const p1 = pts[i];
            const p2 = pts[i + 1];
            const p3 = pts[i + 2 < n ? i + 2 : n - 1];
            d += ' C ' + round1(p1.x + (p2.x - p0.x) / 6) + ' ' +
                 round1(p1.y + (p2.y - p0.y) / 6) + ', ' +
                 round1(p2.x - (p3.x - p1.x) / 6) + ' ' +
                 round1(p2.y - (p3.y - p1.y) / 6) + ', ' +
                 round1(p2.x) + ' ' + round1(p2.y);
        }
        return d;
    }

    // Гладкая осевая линия через все точки (рёбра-потоки: тонкий штрих).
    function squirmPath(pts) {
        return catmullRom(pts, true);
    }

    // Залитое «щупальце»: замкнутый контур вокруг цепочки, ширина сужается
    // от толстого основания (родитель) к тонкому кончику (ребёнок). Именно
    // сужение делает ребро похожим на щупальце, а не на червя равной толщины.
    // Конструкция: нормали к цепочке → левый/правый края → Catmull-Rom по
    // краям + крышки у основания и кончика.
    // base/tip — ширина у основания/кончика: у squirm родные 6/0.5, у
    // статичного пресета тело толще и кончик тупее (иначе на обычном зуме
    // конус читается как волосок, а не как щупальце).
    function tentacleOutline(pts, base = 6, tip = 0.5) {
        const n = pts.length;
        const BASE = base;   // px — ширина у основания
        const TIP = tip;     // px — ширина у кончика
        const left = [];
        const right = [];
        for (let i = 0; i < n; i++) {
            const t = i / (n - 1);
            // (1-t)^0.8: у основания держится толстой, к кончику сужается.
            const w = (TIP + (BASE - TIP) * Math.pow(1 - t, 0.8)) / 2;
            const prev = pts[i > 0 ? i - 1 : 0];
            const next = pts[i < n - 1 ? i + 1 : n - 1];
            let tx = next.x - prev.x;
            let ty = next.y - prev.y;
            const len = Math.hypot(tx, ty) || 1;
            tx /= len; ty /= len;
            const nx = -ty, ny = tx; // нормаль к касательной
            left.push({ x: pts[i].x + nx * w, y: pts[i].y + ny * w });
            right.push({ x: pts[i].x - nx * w, y: pts[i].y - ny * w });
        }
        // Замкнутый контур: левый край основание→кончик, крышка кончика,
        // правый край кончик→основание, замыкание (Z) по основанию.
        let d = catmullRom(left, true);
        d += ' L ' + round1(right[n - 1].x) + ' ' + round1(right[n - 1].y);
        d += catmullRom(right.slice().reverse(), false);
        return d + ' Z';
    }

    // Сэмплинг цепочки щупальца: кубическая Безье (те же управляющие точки,
    // что у tentaclePath) + статичный перпендикулярный изгиб (sin t·π,
    // амплитуда как в makeSquirmEdge). Изгиб не даёт кривой выродиться в
    // палку, когда ноды выстроены в линию, и не требует физики.
    // tMax — семплировать только участок [0, tMax] (рост щупальца при
    // рождении: конус «выдвигается» от основания к ребёнку).
    function sampleTentacle(a, b, tMax = 1) {
        const k = Math.min(130, Math.max(26, Math.hypot(b.x - a.x, b.y - a.y) * 0.42));
        const c1 = { x: a.x + a.dx * k, y: a.y + a.dy * k };
        const c2 = { x: b.x + b.dx * k, y: b.y + b.dy * k };
        const dx = b.x - a.x;
        const dy = b.y - a.y;
        const len = Math.hypot(dx, dy) || 1;
        const px = -dy / len;
        const py = dx / len;
        const bend = Math.min(10, len * 0.06);
        const pts = [];
        const N = 12;
        for (let i = 0; i < N; i++) {
            const t = (i / (N - 1)) * tMax;
            const mt = 1 - t;
            const w = Math.sin(t * Math.PI) * bend;
            pts.push({
                x: mt * mt * mt * a.x + 3 * mt * mt * t * c1.x + 3 * mt * t * t * c2.x + t * t * t * b.x + px * w,
                y: mt * mt * mt * a.y + 3 * mt * mt * t * c1.y + 3 * mt * t * t * c2.y + t * t * t * b.y + py * w,
            });
        }
        return pts;
    }

    // Статичное щупальце (залитый конус): язык формы squirm-а без физики —
    // пресет tentacle и prefers-reduced-motion. Тело толще squirm-овского
    // (11px у основания) и кончик тупой (2.5px): на обычном зуме тонкий конус
    // (6/0.5) читается как кривая линия, а не как щупальце.
    // tMax — частичный конус [0, tMax] (рост щупальца при рождении).
    function staticTentacle(a, b, tMax = 1) {
        return tentacleOutline(sampleTentacle(a, b, tMax), 11, 2.5);
    }

    // «Жвало» — наконечник стрелки на кончике залитого щупальца. SVG-маркер
    // (marker-end) на замкнутом контуре сел бы в его последнюю вершину
    // (основание) и смотрел бы назад, поэтому стрелка — отдельный треугольник
    // по касательной к кончику.
    function addStinger(a, b) {
        const pts = sampleTentacle(a, b);
        const p = pts[pts.length - 1];
        const q = pts[pts.length - 2];
        let dx = p.x - q.x;
        let dy = p.y - q.y;
        const len = Math.hypot(dx, dy) || 1;
        dx /= len;
        dy /= len;
        const size = 9;
        const bx = p.x - dx * size * 0.4;
        const by = p.y - dy * size * 0.4;
        const px = -dy;
        const py = dx;
        const w = size * 0.6;
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('d',
            `M ${round1(p.x + dx * size * 0.6)} ${round1(p.y + dy * size * 0.6)} ` +
            `L ${round1(bx + px * w)} ${round1(by + py * w)} ` +
            `L ${round1(bx - px * w)} ${round1(by - py * w)} Z`);
        path.setAttribute('class', 'ws-edge-stinger');
        edgesSvg.appendChild(path);
    }

    function round1(v) {
        return Math.round(v * 10) / 10;
    }

    // ── Импульсы «директор↔подчиненный» по щупальцам ────────────────────────
    // Когда между родителем и ребёнком появляется новое сообщение (в любую
    // сторону), по щупальцу бежит вспышка: основание→кончик (вниз, делегирование
    // / промпт директору→подчинённому) или кончик→основание (вверх, отчёт).
    // ЦветDirection указывает; физика одновременно «подхлёстывает» щупальце
    // (energy). Оценивается каждый rAF-кадр: data-flow-in обновляет .NET на
    // Hub.Changed, а мы читаем атрибут напрямую — задержка ≈ один кадр.

    function updatePulses() {
        const now = Date.now();
        // Ссылки на ноды проставляет syncSquirm (sim.parent/sim.child) — скан
        // nodes() каждый кадр не нужен. isConnected страхует от удалённых нод
        // (ссылки обновит следующий syncSquirm); нет ссылки (ребро только что
        // создано) — ребро пропускаем.
        state.liveEdges.forEach(sim => {
            if (!sim.filled || !sim.parentId) return;
            const child = sim.child;
            const parent = sim.parent;
            if (!child || !parent || !child.isConnected || !parent.isConnected) return;
            const downTs = latestTsCached(child, sim.parentId);
            const upTs = latestTsCached(parent, sim.childId);
            let newPulse = null;
            if (downTs > sim.seenDown) {
                sim.seenDown = downTs;
                newPulse = { dir: 1, ts: downTs };
            }
            if (upTs > sim.seenUp) {
                sim.seenUp = upTs;
                if (!newPulse || upTs >= newPulse.ts) newPulse = { dir: -1, ts: upTs };
            }
            if (newPulse) {
                sim.pulse = { dir: newPulse.dir, start: now };
                sim.energy = 1;
            }
            if (sim.pulse) {
                const p = (now - sim.pulse.start) / PULSE_DUR_MS;
                if (p >= 1) {
                    sim.pulse = null;
                    sim.energy = 0;
                    if (sim.comet) sim.comet.style.display = 'none';
                } else {
                    sim.energy = 1 - p;
                    if (!sim.culled) renderComet(sim, p); // за экраном комету не рисуем
                }
            }
        });
    }

    // Последний timestamp из «id:ts,id:ts» для конкретного id (0 — нет связи).
    // updatePulses дёргается каждый rAF-кадр, а data-flow-in меняется редко
    // (Blazor перерисовывает ноду на Hub.Changed) — кэшируем разбор по элементу
    // и перепарсиваем лишь при смене атрибута. WeakMap: запись живёт, докда нода.
    const flowInCache = new WeakMap();
    function latestTsCached(node, id) {
        if (!node) return 0;
        const raw = node.dataset.flowIn || '';
        let c = flowInCache.get(node);
        if (!c || c.raw !== raw) {
            const map = new Map();
            if (raw) {
                raw.split(',').forEach(entry => {
                    const parts = entry.split(':');
                    if (!parts[0]) return;
                    const v = Number(parts[1]) || 0;
                    map.set(parts[0], Math.max(map.get(parts[0]) || 0, v));
                });
            }
            c = { raw, map };
            flowInCache.set(node, c);
        }
        return c.map.get(id) || 0;
    }

    // Точка на ломаной при параметре t (0..1) — линейная интерполяция звена.
    function pointAt(pts, t) {
        const n = pts.length;
        const idx = Math.min(1, Math.max(0, t)) * (n - 1);
        const i0 = Math.min(n - 2, Math.floor(idx));
        const f = idx - i0;
        const a = pts[i0];
        const b = pts[i0 + 1];
        return { x: a.x + (b.x - a.x) * f, y: a.y + (b.y - a.y) * f };
    }

    // «Комета» — короткий светлый отрезок осевой щупальца, бегущий от основания
    // к кончику (dir=+1, вниз) или обратно (dir=-1, вверх). Рисуется поверх
    // щупальца, цвет — по направлению.
    function renderComet(sim, p) {
        if (!sim.comet) return;
        const dir = sim.pulse.dir;
        const center = dir > 0 ? p : 1 - p;
        const half = 0.10; // половина длины «кометы» в параметрах осевой
        const t0 = Math.max(0, center - half);
        const t1 = Math.min(1, center + half);
        const steps = 6;
        let d = '';
        for (let i = 0; i <= steps; i++) {
            const pt = pointAt(sim.pts, t0 + (t1 - t0) * (i / steps));
            d += (i === 0 ? 'M ' : ' L ') + round1(pt.x) + ' ' + round1(pt.y);
        }
        sim.comet.setAttribute('d', d);
        const color = dir > 0 ? '#acd4ff' : '#8ff0b4';
        sim.comet.setAttribute('stroke', color);
        sim.comet.style.color = color; // drop-shadow(currentColor) — свечение в цвет
        sim.comet.style.display = '';
    }

    function ensureSquirmLoop() {
        if (state.liveRaf !== null || state.liveEdges.size === 0) return;
        state.liveLast = performance.now();
        state.liveLastDraw = state.liveLast;
        const tick = (now) => {
            state.liveRaf = null;
            // Audit: канвас отсоединён от DOM (уход со страницы) — гасим.
            if (!container || !container.isConnected || state.liveEdges.size === 0) {
                stopSquirm();
                return;
            }
            // Экономный режим: кап ~30 fps. Щупальца качаются медленно — 60
            // кадров неотличимы от 30, а физика Верле + пересборка SVG-пути
            // вдвое дешевле. dt копится по liveLast (обновляется лишь на
            // пропущенных кадрах), поэтому шаг симуляции — в реальном времени.
            if (state.squirmEco &&
                now - state.liveLastDraw < SQUIRM_ECO_MIN_FRAME_MS) {
                state.liveRaf = requestAnimationFrame(tick);
                return;
            }
            state.liveLastDraw = now;
            // Скрытая вкладка: браузер сам ставит rAF на паузу; при возврате
            // now прыгает — dt клампим, физика не взрывается.
            const dt = Math.min(0.033, Math.max(0.001, (now - state.liveLast) / 1000));
            state.liveLast = now;
            updatePulses();
            stepSquirm(dt, now);
            state.liveRaf = requestAnimationFrame(tick);
        };
        state.liveRaf = requestAnimationFrame(tick);
    }

    function stopSquirm() {
        if (state.liveRaf !== null) {
            cancelAnimationFrame(state.liveRaf);
            state.liveRaf = null;
        }
        state.liveEdges.clear();
    }

    // Статичный рендер squirm для prefers-reduced-motion: иерархия — залитые
    // щупальца, потоки — тонкие штриховые осевые. Те же классы, что и в
    // физическом режиме, поэтому CSS не меняется.
    function renderStaticSquirm(style) {
        for (let i = edgesSvg.childNodes.length - 1; i >= 0; i--) {
            const child = edgesSvg.childNodes[i];
            if (child.nodeName !== 'defs') edgesSvg.removeChild(child);
        }
        const byId = {};
        const rects = {};
        nodes().forEach(n => {
            byId[n.dataset.agentId] = n;
            rects[n.dataset.agentId] = rectOf(n);
        });
        const now = Date.now();
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (parentId && byId[parentId]) {
                const e = edgeBetween(rects[parentId], rects[n.dataset.agentId]);
                addEdgePath(style.cls, staticTentacle(e.from, e.to));
            }
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId || !byId[fromId]) return;
                // Прямая пара «родитель↔ребёнок» уже показана щупальцем —
                // отдельное тонкое ребро было бы дублем (как в syncSquirm).
                if (fromId === parentId) return;
                if (byId[fromId].dataset.parent === n.dataset.agentId) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                const e = edgeBetween(rects[fromId], rects[n.dataset.agentId]);
                addEdgePath(flowEdgeClass(fresh), tentaclePath(e.from, e.to));
            });
        });
    }

    function addEdgePath(cls, d) {
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('d', d);
        path.setAttribute('class', cls);
        edgesSvg.appendChild(path);
    }

    // prefers-reduced-motion на ходу (Accessibility): переключили —
    // squirm мгновенно становится статичным щупальцем. Слушаем один раз.
    let motionQueryBound = false;
    function bindReducedMotion() {
        if (motionQueryBound || !window.matchMedia) return;
        motionQueryBound = true;
        const mq = window.matchMedia('(prefers-reduced-motion: reduce)');
        const onChange = () => {
            if (container && container.isConnected) {
                applyMotionSettings();
                drawEdges();
                // Фон-сцена: «уменьшение движения» включили/выключили —
                // статичный кадр ↔ живая анимация (startBgLoop сам решает).
                const bg = BG_STYLES[state.bgStyle];
                if (bg && bg.kind === 'canvas') startBgLoop();
            }
        };
        if (mq.addEventListener) mq.addEventListener('change', onChange);
        else if (mq.addListener) mq.addListener(onChange);
        // Межвкладочная синхронизация: опции анимаций/reduced-motion сменили
        // в другой вкладке (storage срабатывает только в «чужих») — перечитываем
        // и применяем. key===null — storage.clear(), грузим всё.
        window.addEventListener('storage', event => {
            if (event.key !== ANIM_KEY && event.key !== UI_PREFS_KEY && event.key !== null) return;
            loadAnim();
            onChange();
        });
    }

    function pos(node) {
        return {
            x: parseFloat(node.style.left || node.dataset.autoX || 0),
            y: parseFloat(node.style.top || node.dataset.autoY || 0),
        };
    }

    function applyTransform() {
        if (world) {
            world.style.transform =
                `translate(${state.ox}px, ${state.oy}px) scale(${state.scale})`;
        }
        updateBgTransform();
        // Фон-canvas под prefers-reduced-motion: статичный кадр рисуется один
        // раз (без rAF), но панорама/зум двигает мир — перерисовываем кадр,
        // иначе пыль останется приклеена к экрану, пока ноды уезжают (у
        // squirm-рёбер этого нет: они живут внутри .ws-world и едут с ним).
        const bg = BG_STYLES[state.bgStyle];
        if (bg && bg.kind === 'canvas' && prefersReducedMotion()) {
            drawBgFrame(state.bgLastT);
        }
    }

    // ── z-order (E) ─────────────────────────────────────────────────────────
    // Любое взаимодействие с нодой поднимает её наверх: «закопанные» окна
    // не прячутся под соседями. Ноды живут внутри .ws-world (transform —
    // stacking context), так что z-index сравнивается только между ними.

    function raise(node) {
        state.topZ += 1;
        node.style.zIndex = String(state.topZ);
    }

    // ── Умный спавн (A) ─────────────────────────────────────────────────────
    // MutationObserver ловит появление нового .ws-node; для ноды без
    // пользовательского оверрайда ищем ближайшее свободное место (спираль
    // от якоря — нода-родитель, иначе центроид нод, иначе центр вьюпорта),
    // сохраняем его в оверрайды, поднимаем z-index и, если нода вне вьюпорта,
    // плавно панорамируем к ней. Пульс-хайлайт — «вот она, новая».

    function detectSpawns() {
        const current = new Set();
        const seen = nodes();
        seen.forEach(n => current.add(n.dataset.agentId));
        const fresh = [];
        current.forEach(id => {
            if (!state.knownIds.has(id)) fresh.push(id);
        });
        // Смерть: были в knownIds, но исчезли. Надёжнее removedNodes у
        // MutationObserver: даже с @key удалённый DOM-узел не обязательно
        // умершая нода (переупорядочивание/перерисовка), а knownIds — явный
        // снимок состава, не зависит от того, как Blazor диффил дерево.
        const dead = [];
        state.knownIds.forEach(id => {
            if (!current.has(id)) dead.push(id);
        });

        // Снимки живых нод — для «оболочки» при смерти (WORKSPACE_AESTHETICS 2).
        // Копим только при включённых анимациях: выключен — оболочки не
        // рисуются, а снимок стоит reflow + computed style на каждую ноду.
        // Троттлим до ~0.5с: снимок нужен лишь для анимации смерти (редкое
        // событие), а detectSpawns дёргается на каждый MutationObserver
        // (стриминг агента = много раз в секунду) — переснимать всех нод
        // каждый раз дорого. Ноды сами не ползают, так что снимок возрастом
        // до полусекунды для «оболочки» не важен. (0.5с вместо 1с — фикс: 
        // TODO-нода могла закрыться быстрее чем снимок успевал создаться.)
        if (state.animEnabled) {
            const nowMs = performance.now();
            if (nowMs - state.lastSnapshotT >= 500) {
                state.lastSnapshotT = nowMs;
                seen.forEach(n => { state.nodeSnapshots[n.dataset.agentId] = snapshotOf(n); });
            }
        }
        state.knownIds = current;

        // Массовое исчезновение (>8) — тидаун/перерисовка, а не точечные смерти:
        // оболочки не анимируем, только забываем снимки.
        if (dead.length > 0 && dead.length <= 8 && state.animEnabled
            && !prefersReducedMotion()) {
            dead.forEach(id => ghostDeath(id));
        }
        dead.forEach(id => delete state.nodeSnapshots[id]);

        fresh.forEach((id, i) => {
            const node = seen.find(n => n.dataset.agentId === id);
            if (node && !state.saved[id]) placeSpawn(node, i * SPAWN_STAGGER_MS);
        });
    }

    // Спираль Золотого угла от якоря: первое место, не пересекающее ни один
    // чужой прямоугольник (с паддингом). Радиус растёт как √i — спираль
    // покрывает площадь равномерно. Фолбэк — линейный сдвиг вправо.
    function findFreeSpot(cx, cy, w, h, others, pad) {
        const fits = (x, y) => !others.some(r =>
            x - pad < r.x + r.w && x + w + pad > r.x &&
            y - pad < r.y + r.h && y + h + pad > r.y);
        const GOLDEN = Math.PI * (3 - Math.sqrt(5));
        for (let i = 0; i < 900; i++) {
            const radius = i === 0 ? 0 : 26 * Math.sqrt(i);
            const angle = i * GOLDEN;
            const x = cx - w / 2 + Math.cos(angle) * radius;
            const y = cy - h / 2 + Math.sin(angle) * radius;
            if (fits(x, y)) return { x, y };
        }
        for (let i = 1; i <= 40; i++) {
            const x = cx - w / 2 + i * (w + pad * 2);
            if (fits(x, cy - h / 2)) return { x, y: cy - h / 2 };
        }
        return { x: cx - w / 2, y: cy - h / 2 };
    }

    // ── Стили спавна (WORKSPACE_AESTHETICS волна 1) ────────────────────────
    // Куда «хочется» новой ноде. Каждый стиль возвращает желаемый ЦЕНТР
    // {x, y}; placeSpawn прогоняет его через findFreeSpot (страховка от
    // коллизий — «где можно»). Якорь — родитель (семейный якорь): дети
    // раскладываются вокруг него, а не где попало. Братья (сатерсы) нужны,
    // чтобы не ставить ноду поверх уже стоящих детей родителя.

    const GOLDEN_ANGLE = Math.PI * (3 - Math.sqrt(5)); // 137.5° — золотой угол

    // Сатерсы новой ноды: уже стоящие дети того же родителя.
    function siblingNodes(node) {
        const pid = node.dataset.parent;
        if (!pid) return [];
        return nodes().filter(n => n !== node && n.dataset.parent === pid);
    }

    // «Дерево» (строгая эстетика): ребёнок растёт под родителем в свободную
    // колонку справа от уже стоящих братьев; без братьев — прямо под родителем.
    function placeTree(node, ctx) {
        const pr = ctx.parentRect;
        const gap = 60;
        const sibs = ctx.siblings.map(rectOf);
        if (sibs.length === 0) {
            return { x: pr.x + pr.w / 2, y: pr.y + pr.h + gap + ctx.h / 2 };
        }
        const rightmost = Math.max(...sibs.map(r => r.x + r.w));
        return { x: rightmost + gap + ctx.w / 2, y: pr.y + pr.h + gap + ctx.h / 2 };
    }

    // «Колония» (органика): кольцо вокруг родителя со случайным смещением —
    // семья «пузырём», перекрывающихся расталкивает separation.
    function placeColony(node, ctx) {
        const pr = ctx.parentRect;
        const cx = pr.x + pr.w / 2;
        const cy = pr.y + pr.h / 2;
        const angle = Math.random() * Math.PI * 2;
        const dist = Math.max(pr.w, pr.h) / 2 + Math.max(ctx.w, ctx.h) / 2
            + 40 + Math.random() * 80;
        return { x: cx + Math.cos(angle) * dist, y: cy + Math.sin(angle) * dist };
    }

    // «Щупальце» (шогготская эстетика): дети раскрываются веером из нижней
    // точки родителя, как щупальца из тела: первый — вниз, дальше ±35°.
    function placeTentacle(node, ctx) {
        const pr = ctx.parentRect;
        const anchorX = pr.x + pr.w / 2;
        const anchorY = pr.y + pr.h;
        const i = ctx.siblings.length;
        const fanStep = 35 * Math.PI / 180;
        const k = Math.ceil(i / 2);
        const sign = i === 0 ? 0 : (i % 2 === 1 ? 1 : -1);
        const angle = sign * k * fanStep; // от вертикали
        const dist = pr.h / 2 + ctx.h / 2 + 50;
        return {
            x: anchorX + Math.sin(angle) * dist,
            y: anchorY + Math.cos(angle) * dist,
        };
    }

    // «Спираль» (филлотаксис): дети вокруг центра родителя по золотому углу —
    // каждый следующий на √i дальше и на 137.5° дальше. Первый — вниз.
    function placeSpiral(node, ctx) {
        const pr = ctx.parentRect;
        const cx = pr.x + pr.w / 2;
        const cy = pr.y + pr.h / 2;
        const i = ctx.siblings.length;
        const r0 = Math.max(pr.w, pr.h) / 2 + Math.max(ctx.w, ctx.h) / 2 + 40;
        const radius = r0 + 30 * Math.sqrt(i);
        const angle = Math.PI / 2 + i * GOLDEN_ANGLE; // PI/2 — вниз
        return { x: cx + Math.cos(angle) * radius, y: cy + Math.sin(angle) * radius };
    }

    const SPAWN_STYLES = {
        tree: { label: 'Дерево', place: placeTree },
        colony: { label: 'Колония', place: placeColony },
        tentacle: { label: 'Щупальце', place: placeTentacle },
        spiral: { label: 'Спираль', place: placeSpiral },
    };

    // ── Рождение и смерть (WORKSPACE_AESTHETICS волна 2) ────────────────────

    // Снимок живой ноды для «оболочки» при смерти: позиция/размер/имя/цвет
    // рамки/родитель. Читаем rectOf + computed border (accent из ExtraStyle).
    function snapshotOf(n) {
        const r = rectOf(n);
        let accent = '';
        let name = '';
        try {
            accent = getComputedStyle(n).borderTopColor || '';
            const t = n.querySelector('.ws-node-title');
            if (t) name = (t.textContent || '').trim();
        } catch {
            // computed style может бросить на detached-узле — не критично.
        }
        return {
            x: r.x, y: r.y, w: r.w, h: r.h,
            parentId: n.dataset.parent || null,
            accent, name,
        };
    }

    // Точка transform-origin: периметр ноды в направлении цели (в % от размера
    // ноды). Нода «разворачивается»/«сжимается» из точки соединения с родителем.
    function originToward(rect, target) {
        const cx = rect.x + rect.w / 2;
        const cy = rect.y + rect.h / 2;
        const dx = target.x - cx;
        const dy = target.y - cy;
        if (dx === 0 && dy === 0) return '50% 50%';
        const scaleX = dx !== 0 ? (rect.w / 2) / Math.abs(dx) : Infinity;
        const scaleY = dy !== 0 ? (rect.h / 2) / Math.abs(dy) : Infinity;
        const t = Math.min(scaleX, scaleY);
        const px = cx + dx * t;
        const py = cy + dy * t;
        const ox = ((px - rect.x) / rect.w) * 100;
        const oy = ((py - rect.y) / rect.h) * 100;
        return ox.toFixed(1) + '% ' + oy.toFixed(1) + '%';
    }

    // Анимация рождения (раскадровка WORKSPACE_AESTHETICS §4): щупальце
    // выдвигается из родителя (ребро — см. birthingEdges) → на его кончике
    // появляется «зерно» (нода в минимальном размере) → зерно раскрывается в
    // окно. Раскрытие ноды — CSS (.ws-node--birthing / ws-birth: до ~300 мс
    // нода скрыта, затем зерно → scale с overshoot), рост щупальца — JS
    // (drawEdges/syncSquirm). transform-origin — к родителю (окно разворачивается
    // из места соединения). delay — стаггер массового спавна: CSS-переменная
    // --birth-delay (наследуется контентом ws-birth-content) + задержка роста
    // ребра, чтобы фазы «щупальце → зерно → раскрытие» не рассинхронизировались.
    function animateBirth(node, parentEl, delay) {
        if (prefersReducedMotion()) return; // системное «уменьшить движение» — без анимаций
        if (!state.animEnabled) {
            // Новые анимации выключены — старое snappy-поведение: только
            // пульс «вот она, новая» (как было до волны 2), без раскрытия.
            node.classList.add('ws-node--spawn');
            setTimeout(() => node.classList.remove('ws-node--spawn'), 1600);
            return;
        }
        if (parentEl) {
            const nr = rectOf(node);
            const pr = rectOf(parentEl);
            node.style.transformOrigin =
                originToward(nr, { x: pr.x + pr.w / 2, y: pr.y + pr.h / 2 });
        }
        // Стаггер массового спавна: --birth-delay наследуется и контентом
        // (ws-birth-content на детях) — иначе у стаггер-нод контент проявлялся
        // бы раньше раскрытия.
        if (delay > 0) {
            node.style.setProperty('--birth-delay', delay + 'ms');
        }
        node.classList.add('ws-node--birthing');
        // Класс держим дольше пульса-кольца (ws-spawn-pulse 1.6s): снять раньше
        // — значит обрезать пульс на середине.
        const total = 1600 + Math.max(0, delay);
        setTimeout(() => {
            node.classList.remove('ws-node--birthing');
            node.style.removeProperty('--birth-delay');
            node.style.transformOrigin = '';
        }, total + 150);
        // Рост ребра родитель→ребёнок — для всех стилей (штриховые: dashoffset,
        // залитые: частичный конус, squirm: выдвигание якоря). drawEdges /
        // syncSquirm подхватят ключ на ближайшем проходе.
        if (parentEl) {
            state.birthingEdges.set(
                parentEl.dataset.agentId + ':' + node.dataset.agentId,
                Math.max(0, delay || 0));
        }
    }

    // ── Втягивание щупальца при смерти ──────────────────────────────────────
    // Временный SVG-слой поверх .ws-edges (но под нодами): drawEdges чистит
    // только .ws-edges, поэтому временное щупальце переживает перерисовку
    // рёбер сразу после смерти ноды (иначе его стёрло бы тем же кадром).
    let transientSvg = null;
    function ensureTransientLayer() {
        if (transientSvg && transientSvg.isConnected) return transientSvg;
        transientSvg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        transientSvg.setAttribute('class', 'ws-edges-transient');
        const edges = world.querySelector('.ws-edges');
        if (edges && edges.nextSibling) world.insertBefore(transientSvg, edges.nextSibling);
        else world.appendChild(transientSvg);
        return transientSvg;
    }

    // Щупальце, втягивающееся в родителя: кончик едет от места касания
    // (contact) к якорю родителя (anchor) и растворяется. До retractDelay
    // (фаза сжатия окна в зерно) щупальце полное — кончик на месте касания.
    // Форма — как у текущего стиля рёбер (залитый конус / штриховая кривая).
    function animateRetraction(anchor, contact, retractDelay) {
        const svg = ensureTransientLayer();
        const style = EDGE_STYLES[state.edgeStyle] || EDGE_STYLES.line;
        const filled = !!(style.filled || style.live);
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('class', style.cls);
        svg.appendChild(path);
        const total = retractDelay + DEATH_RETRACT_MS;
        const start = performance.now();
        const dirTo = (p1, p2) => {
            const dx = p2.x - p1.x;
            const dy = p2.y - p1.y;
            const l = Math.hypot(dx, dy) || 1;
            return { x: dx / l, y: dy / l };
        };
        const tick = (now) => {
            if (!path.isConnected) return; // слой убрали — не мешаем
            const t = now - start;
            let tipX;
            let tipY;
            let alpha;
            if (t < retractDelay) {
                tipX = contact.x;
                tipY = contact.y;
                alpha = 1;
            } else {
                const p = Math.min(1, (t - retractDelay) / DEATH_RETRACT_MS);
                const e = p * p * (3 - 2 * p); // smoothstep
                tipX = contact.x + (anchor.x - contact.x) * e;
                tipY = contact.y + (anchor.y - contact.y) * e;
                alpha = 1 - 0.9 * p;
            }
            const a = { x: anchor.x, y: anchor.y };
            const b = { x: tipX, y: tipY };
            const d = dirTo(a, b);
            a.dx = d.x; a.dy = d.y;
            b.dx = -d.x; b.dy = -d.y;
            // Форма — как у текущего стиля рёбер: залитые (tentacle/squirm) —
            // конус, штриховые (line/pulse/glow) — их собственный path.
            path.setAttribute('d', filled ? staticTentacle(a, b) : style.path(a, b));
            path.style.opacity = String(alpha);
            if (t < total) requestAnimationFrame(tick);
            else path.remove();
        };
        // Первый кадр рисуем синхронно: реальное ребро убирает drawEdges в этом
        // же rAF-цикле, без мгновенной отрисовки между ними была бы пустая
        // вспышка (щупальца нет ни там, ни там).
        tick(performance.now());
    }

    // «Оболочка» смерти (раскадровка WORKSPACE_AESTHETICS §4, симметрично
    // рождению): окно сжимается в зерно у места касания щупальца → щупальце
    // втягивает зерно обратно в родителя. Две фазы: (1) оболочка сжимается на
    // месте к точке касания (transform-origin — точка периметра, обращённая к
    // родителю); (2) зерно + щупальце втягиваются в родителя (--tx/--ty —
    // вектор «касание → якорь родителя»). Если родителя нет/он мёртв — оболочка
    // сжимается на месте и тает (без щупальца). Не рабочая нода:
    // pointer-events none, в nodes() не попадает (нет класса ws-node).
    function ghostDeath(agentId) {
        if (!world) return;
        const snap = state.nodeSnapshots[agentId];
        if (!snap) return;
        const childRect = { x: snap.x, y: snap.y, w: snap.w, h: snap.h };
        const childCenter = { x: snap.x + snap.w / 2, y: snap.y + snap.h / 2 };
        // Родитель жив, если всё ещё в DOM: к моменту detectSpawns мёртвые ноды
        // уже удалены, а снимки мёртвого родителя ещё не стёрты — идём по DOM.
        const parentSnap = snap.parentId ? state.nodeSnapshots[snap.parentId] : null;
        const parentAlive = !!(snap.parentId &&
            world.querySelector('.ws-node[data-agent-id="' + snap.parentId + '"]'));
        const ghost = document.createElement('div');
        ghost.className = 'ws-ghost';
        ghost.style.left = snap.x + 'px';
        ghost.style.top = snap.y + 'px';
        ghost.style.width = snap.w + 'px';
        ghost.style.height = snap.h + 'px';
        if (snap.accent) ghost.style.borderColor = snap.accent;
        let tx = 0;
        let ty = 0;
        if (parentSnap && parentAlive) {
            const parentCenter = {
                x: parentSnap.x + parentSnap.w / 2,
                y: parentSnap.y + parentSnap.h / 2,
            };
            // Место касания щупальца — точка периметра ребёнка, обращённая к
            // родителю; якорь родителя — его периметр, обращённый к ребёнку.
            const contact = perimeterAnchor(childRect, parentCenter.x, parentCenter.y);
            const parentAnchor = perimeterAnchor(
                { x: parentSnap.x, y: parentSnap.y, w: parentSnap.w, h: parentSnap.h },
                childCenter.x, childCenter.y);
            // Фаза 2: зерно (в точке касания) втягивается к якорю родителя.
            tx = parentAnchor.x - contact.x;
            ty = parentAnchor.y - contact.y;
            ghost.style.transformOrigin = originToward(childRect, parentCenter);
            // Щупальце втягивается в родителя (переживает drawEdges — свой слой).
            animateRetraction(parentAnchor, contact, DEATH_SHRINK_MS);
        } else {
            ghost.style.transformOrigin = '50% 50%';
        }
        ghost.style.setProperty('--tx', tx + 'px');
        ghost.style.setProperty('--ty', ty + 'px');
        const title = document.createElement('div');
        title.className = 'ws-ghost-title';
        title.textContent = snap.name;
        ghost.appendChild(title);
        world.appendChild(ghost);
        // Страховка: если animationend не придёт (скрытая вкладка и т.п.) —
        // удаляем по таймеру (сжатие + втягивание + запас).
        const total = DEATH_SHRINK_MS + DEATH_RETRACT_MS + 250;
        setTimeout(() => { if (ghost.isConnected) ghost.remove(); }, total);
    }

    // Рост ребра при рождении: штрих «прорисовывается» от родителя к ребёнку
    // (stroke-dashoffset L → 0). Вызывается из drawEdges сразу после создания
    // пути, пока ребро ещё не отрисовано полностью (иначе была бы вспышка).
    // delay — стаггер массового спавна (штрих скрыт до начала роста).
    function primeEdgeGrowth(path, edgeKey, delay) {
        let len = 0;
        try { len = path.getTotalLength(); } catch { len = 0; }
        if (!len) { state.birthingEdges.delete(edgeKey); return; }
        // Ключ снимаем СРАЗУ: если drawEdges прогонится ещё раз до конца
        // анимации (цикл separation, драг, 3-секундный таймер), рост не
        // перезапустится с нуля — ребро просто проявится целиком. Иначе
        // запущенный separation «съедал» бы рост на всю свою длину.
        state.birthingEdges.delete(edgeKey);
        path.style.strokeDasharray = String(len);
        path.style.strokeDashoffset = String(len);
        requestAnimationFrame(() => {
            const anim = path.animate(
                [{ strokeDashoffset: String(len) }, { strokeDashoffset: '0' }],
                {
                    duration: BIRTH_TENTACLE_MS,
                    delay: Math.max(0, delay || 0),
                    easing: 'ease-out',
                    fill: 'forwards',
                });
            const done = () => {
                path.style.strokeDasharray = '';
                path.style.strokeDashoffset = '';
            };
            if (anim.finished) anim.finished.then(done, done);
            else anim.onfinish = done;
        });
    }

    // Рост залитого щупальца при рождении: конус «выдвигается» от родителя к
    // ребёнку (частичная Безье t: 0→1, механика staticTentacle/tMax). Жало-
    // стрелка (stinger) добавляется на кончике уже после роста. delay — стаггер
    // массового спавна. Если drawEdges пересоберёт ребро во время роста
    // (3-секундный таймер / драг), путь осиротевает — кадр проверяет
    // isConnected и не мешает (новая копия рисуется целиком, со жвалом).
    function primeFilledGrowth(path, edgeKey, from, to, delay) {
        state.birthingEdges.delete(edgeKey);
        const start = performance.now() + Math.max(0, delay || 0);
        // Сразу сворачиваем конус в точку у основания — иначе addEdge уже
        // отрисовал полный конус и была бы вспышка (всё в одном кадре).
        path.setAttribute('d', staticTentacle(from, to, 0.02));
        const tick = (now) => {
            if (!path.isConnected) return; // осиротел — не мешаем
            const p = Math.min(1, Math.max(0, (now - start) / BIRTH_TENTACLE_MS));
            const e = 1 - (1 - p) * (1 - p); // ease-out
            path.setAttribute('d', staticTentacle(from, to, Math.max(0.02, e)));
            if (p < 1) {
                requestAnimationFrame(tick);
            } else {
                path.setAttribute('d', staticTentacle(from, to));
                if (path.isConnected) addStinger(from, to);
            }
        };
        requestAnimationFrame(tick);
    }

    function placeSpawn(node, delay) {
        const w = node.offsetWidth;
        const h = node.offsetHeight;
        const others = [];
        nodes().forEach(n => {
            if (n !== node) others.push(rectOf(n));
        });

        // Якорь: под родителем; иначе центроид нод; иначе центр вьюпорта.
        let cx;
        let cy;
        const parentId = node.dataset.parent;
        const parentEl = parentId
            ? nodes().find(n => n.dataset.agentId === parentId)
            : null;
        if (parentEl) {
            // Семейный якорь: позицию задаёт выбранный стиль спавна (реестр
            // SPAWN_STYLES); findFreeSpot ниже — страховка от коллизий.
            const style = SPAWN_STYLES[state.spawnStyle] || SPAWN_STYLES.tree;
            const desired = style.place(node, {
                parentRect: rectOf(parentEl),
                siblings: siblingNodes(node),
                w,
                h,
            });
            cx = desired.x;
            cy = desired.y;
        } else if (others.length > 0) {
            let sx = 0;
            let sy = 0;
            others.forEach(r => {
                sx += r.x + r.w / 2;
                sy += r.y + r.h / 2;
            });
            cx = sx / others.length;
            cy = sy / others.length;
        } else {
            const rect = container.getBoundingClientRect();
            cx = (rect.width / 2 - state.ox) / state.scale;
            cy = (rect.height / 2 - state.oy) / state.scale;
        }

        const spot = findFreeSpot(cx, cy, w, h, others, 32);
        node.style.left = spot.x + 'px';
        node.style.top = spot.y + 'px';
        state.saved[node.dataset.agentId] = {
            ...(state.saved[node.dataset.agentId] || {}),
            x: spot.x,
            y: spot.y,
        };
        saveSaved();
        raise(node);
        panIntoView(node);
        animateBirth(node, parentEl, delay || 0);
    }

    // Плавная панорама (easeOutCubic, ~280 мс). Ручной пан отменяет её.
    function animatePan(toX, toY) {
        if (state.panAnim) cancelAnimationFrame(state.panAnim);
        const fromX = state.ox;
        const fromY = state.oy;
        const start = performance.now();
        const tick = (now) => {
            const t = Math.min(1, (now - start) / 280);
            const e = 1 - Math.pow(1 - t, 3);
            state.ox = fromX + (toX - fromX) * e;
            state.oy = fromY + (toY - fromY) * e;
            applyTransform();
            state.panAnim = t < 1 ? requestAnimationFrame(tick) : null;
        };
        state.panAnim = requestAnimationFrame(tick);
    }

    function panIntoView(node) {
        if (!container) return;
        const rect = container.getBoundingClientRect();
        const p = pos(node);
        const sx = p.x * state.scale + state.ox;
        const sy = p.y * state.scale + state.oy;
        const sw = node.offsetWidth * state.scale;
        const sh = node.offsetHeight * state.scale;
        const m = 48;
        let dx = 0;
        let dy = 0;
        if (sx < m) dx = m - sx;
        else if (sx + sw > rect.width - m) dx = rect.width - m - (sx + sw);
        if (sy < m) dy = m - sy;
        else if (sy + sh > rect.height - m) dy = rect.height - m - (sy + sh);
        if (dx !== 0 || dy !== 0) animatePan(state.ox + dx, state.oy + dy);
    }

    // ── Тидай по фактическим размерам (C) ───────────────────────────────────
    // Дерево из data-parent. Высота уровня = max offsetHeight нод уровня +
    // зазор; листья получают слоты по своей ширине; родитель центрируется
    // над детьми и клампится в диапазон поддерева — перекрытия между
    // поддеревьями невозможны by construction. В отличие от .NET-раскладки
    // (фиксированные слоты 460×480), знает реальные размеры: свёрнутые,
    // заресайженные и «Закреплённые файлы» (height: auto).

    function computeTidyPositions() {
        const HGAP = 60;
        const VGAP = 60;
        const ns = nodes();
        const byId = new Map(ns.map(n => [n.dataset.agentId, n]));
        const children = new Map();
        const roots = [];
        ns.forEach(n => {
            const pid = n.dataset.parent;
            if (pid && pid !== n.dataset.agentId && byId.has(pid)) {
                if (!children.has(pid)) children.set(pid, []);
                children.get(pid).push(n);
            } else {
                roots.push(n);
            }
        });

        // Глубина + высота уровня по реальным offsetHeight.
        const depth = new Map();
        const levelH = [];
        const setDepth = (n, d) => {
            depth.set(n, d);
            levelH[d] = Math.max(levelH[d] || 0, n.offsetHeight);
            (children.get(n.dataset.agentId) || []).forEach(k => setDepth(k, d + 1));
        };
        roots.forEach(r => setDepth(r, 0));
        const yOf = [];
        let acc = 0;
        for (let d = 0; d < levelH.length; d++) {
            yOf[d] = acc;
            acc += (levelH[d] || 140) + VGAP;
        }

        // X: place(n, left) возвращает правый край поддерева.
        const posMap = new Map();
        const place = (n, left) => {
            const kids = children.get(n.dataset.agentId) || [];
            const ownW = n.offsetWidth;
            if (kids.length === 0) {
                posMap.set(n, { x: left, w: ownW });
                return left + ownW + HGAP;
            }
            let cur = left;
            kids.forEach(k => { cur = place(k, cur); });
            const kidsEnd = cur - HGAP; // правый край последнего ребёнка
            const c0 = posMap.get(kids[0]);
            const c1 = posMap.get(kids[kids.length - 1]);
            const center = (c0.x + c0.w / 2 + c1.x + c1.w / 2) / 2;
            let x = center - ownW / 2;
            // Родитель не выезжает за левую границу поддерева; если он шире
            // детей — выходит вправо, но возврат это учитывает (сосед не
            // наедет).
            x = Math.max(left, Math.min(x, kidsEnd - ownW));
            posMap.set(n, { x, w: ownW });
            return Math.max(kidsEnd, x + ownW) + HGAP;
        };
        let left = 0;
        roots.forEach(r => { left = place(r, left); });

        const out = new Map();
        posMap.forEach((v, n) => {
            out.set(n.dataset.agentId, { x: v.x, y: yOf[depth.get(n)] });
        });
        return out;
    }

    // Плавный переезд нод в новые позиции (класс .ws-node--moving = CSS
    // transition на left/top). prefers-reduced-motion — мгновенно.
    function moveNodes(positions, onDone) {
        markDustGridDirty();
        const els = new Map(nodes().map(n => [n.dataset.agentId, n]));
        const animate = !prefersReducedMotion();
        if (animate) els.forEach(n => n.classList.add('ws-node--moving'));
        positions.forEach((p, id) => {
            const node = els.get(id);
            if (!node) return;
            node.style.left = p.x + 'px';
            node.style.top = p.y + 'px';
            // Оверрайды мержим: перестройка не стирает размеры пользователя.
            state.saved[id] = { ...(state.saved[id] || {}), x: p.x, y: p.y };
        });
        // Перестройка переехала ноды — панели приоритетов едут с ними.
        syncPrioritiesPanels();
        saveSaved();
        drawEdges();
        if (animate) {
            setTimeout(() => {
                els.forEach(n => n.classList.remove('ws-node--moving'));
                if (onDone) onDone();
            }, 340);
        } else if (onDone) {
            onDone();
        }
    }

    // ── Тост (undo и подсказки) ─────────────────────────────────────────────
    // Живёт внутри .ws-canvas (position: relative), поверх .ws-world —
    // transform канвы создаёт stacking context, z-index нод до тоста не
    // достаёт. Автоскрытие через 8 с.

    let toastEl = null;
    let toastTimer = null;

    function hideToast() {
        if (toastTimer) {
            clearTimeout(toastTimer);
            toastTimer = null;
        }
        if (toastEl) {
            toastEl.remove();
            toastEl = null;
        }
    }

    function showToast(text, actionLabel, action) {
        if (!container) return;
        hideToast();
        toastEl = document.createElement('div');
        toastEl.className = 'ws-toast';
        const span = document.createElement('span');
        span.textContent = text;
        toastEl.appendChild(span);
        if (actionLabel && action) {
            const btn = document.createElement('button');
            btn.className = 'btn btn-xs';
            btn.textContent = actionLabel;
            btn.addEventListener('click', () => {
                hideToast();
                action();
            });
            toastEl.appendChild(btn);
        }
        container.appendChild(toastEl);
        toastTimer = setTimeout(hideToast, 8000);
    }

    // Откат раскладки к снапшоту PREV_KEY (тост «Отменить» после resetLayout
    // и публичный workspace.restoreLayout). Снапшот хранит оверрайды ДО
    // перестройки: ноды из снапшота возвращаются на сохранённые позиции, а
    // ноды вне его (до перестройки стояли в auto-layout, либо заспавнились
    // после) — на позиции auto-layout: откат полный, а не частичный.
    // Пустой снапшот ({}) — оверрайдов до перестройки не было — валидный
    // случай: все ноды уходят в auto-layout. «Нечего откатывать» — только
    // если снапшота нет вовсе (localStorage не сохранил/подменён).
    function restoreLayoutSnapshot() {
        let snap = null;
        try {
            snap = JSON.parse(localStorage.getItem(PREV_KEY) || 'null');
        } catch {
            snap = null;
        }
        if (!snap || typeof snap !== 'object' || Array.isArray(snap)) {
            showToast('Предыдущей раскладки нет — откатывать нечего');
            return;
        }
        state.saved = snap;
        const els = nodes();
        const animate = !prefersReducedMotion();
        if (animate) els.forEach(n => n.classList.add('ws-node--moving'));
        // Ноды вне снапшота — в auto-layout (.NET data-auto-x/y): без этого
        // откат возвращал бы только ноды с оверрайдами, остальные оставались
        // бы в позициях перестройки.
        els.forEach(node => {
            if (snap[node.dataset.agentId]) return;
            const a = autoPos(node);
            node.style.left = a.x + 'px';
            node.style.top = a.y + 'px';
        });
        applySaved();
        saveSaved();
        drawEdges();
        if (animate) {
            setTimeout(() => {
                els.forEach(n => n.classList.remove('ws-node--moving'));
                fitView();
            }, 340);
        } else {
            fitView();
        }
        showToast('Раскладка восстановлена');
    }

    // Вписать все ноды во вьюпорт (публичный workspace.fit; используется и
    // внутри — после тидея/отката, чтобы всё было видно).
    function fitView() {
        const ns = nodes();
        if (ns.length === 0 || !container) return;
        let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
        ns.forEach(n => {
            const p = pos(n);
            minX = Math.min(minX, p.x);
            minY = Math.min(minY, p.y);
            maxX = Math.max(maxX, p.x + n.offsetWidth);
            maxY = Math.max(maxY, p.y + n.offsetHeight);
        });
        const rect = container.getBoundingClientRect();
        const pad = 60;
        const w = maxX - minX + pad * 2;
        const h = maxY - minY + pad * 2;
        const scale = Math.min(1.5, Math.min(rect.width / w, rect.height / h));
        state.scale = Math.max(0.25, scale);
        state.ox = pad - minX * state.scale + (rect.width - w * state.scale) / 2;
        state.oy = pad - minY * state.scale + (rect.height - h * state.scale) / 2;
        applyTransform();
    }

    // Панель «приоритеты» (Workspace.razor): sibling нод в .ws-world,
    // координаты в мировых — панорама/зум её не трогают, а драг ноды и
    // перестройки раскладки меняют left/top ноды, поэтому панель
    // перепривязываем к фактической позиции ноды (offsetLeft/Top).
    // Всегда НАД нодой (transform translateY(-100%) в CSS, top = верха
    // ноды − 8): переворота вниз нет — проверка по мировым координатам
    // давала ложные срабатывания (нода высоко в мире, но низко на экране
    // из-за панорамы), и панель «перескакивала» под ноду.
    function syncPrioritiesPanels() {
        if (!world) return;
        world.querySelectorAll('.ws-priorities-panel').forEach((panel) => {
            const node = world.querySelector('.ws-node[data-agent-id="' + panel.dataset.prioritiesFor + '"]');
            if (!node) return;
            panel.style.left = node.offsetLeft + 'px';
            panel.style.top = (node.offsetTop - 8) + 'px';
        });
    }

    function bind() {
        // Зум колесом к курсору.
        container.addEventListener('wheel', (e) => {
            // Колесо над телом ноды (или над замком скролла на нём) скроллит
            // чат, а не зумит канву. Над панелью «приоритеты» — скроллит её
            // список серверов (ServerPicker), а не зумит канву.
            if (e.target.closest('.ws-node-body, .ws-node-log, .ws-priorities-panel')) return;
            // Зум отменяет авто-пан спавна (animatePan) — анимация не спорит.
            if (state.panAnim) {
                cancelAnimationFrame(state.panAnim);
                state.panAnim = null;
            }
            e.preventDefault();
            const rect = container.getBoundingClientRect();
            const mx = e.clientX - rect.left;
            const my = e.clientY - rect.top;
            const factor = e.deltaY < 0 ? 1.12 : 1 / 1.12;
            const next = Math.min(2.5, Math.max(0.25, state.scale * factor));
            state.ox = mx - (mx - state.ox) * (next / state.scale);
            state.oy = my - (my - state.oy) * (next / state.scale);
            state.scale = next;
            applyTransform();
        }, { passive: false });

        container.addEventListener('pointerdown', (e) => {
            // Панель «приоритеты» живёт вне ноды (sibling в .ws-world, над
            // шапкой), но драг ServerPicker внутри неё нельзя перехватывать:
            // grip — <span>, а не кнопка, и ниже header-драг/панорама с
            // setPointerCapture съели бы жест (нода уезжала бы вместо
            // реордера списка). Отдаём жест полностью Blazor/JS пикера.
            if (e.target.closest('.ws-priorities-panel')) return;

            // z-order (E): любое взаимодействие с нодой (включая кнопки внутри)
            // поднимает её наверх — до раннего выхода ниже.
            const nodeEl = e.target.closest('.ws-node');
            if (nodeEl) raise(nodeEl);

            // Кнопки/ссылки внутри нод (свернуть, полный чат) не трогаем:
            // setPointerCapture + preventDefault выше съедают их клик,
            // и Blazor-обработчик (@onclick) никогда не срабатывает.
            if (e.target.closest('button, a, input, select, textarea')) return;

            // Правый нижний угол ноды — ресайз: тянем ширину/высоту,
            // размеры уезжают в оверрайды вместе с позицией.
            const handle = e.target.closest('.ws-resize');
            if (handle) {
                const node = handle.closest('.ws-node');
                state.resizing = {
                    id: node.dataset.agentId,
                    node,
                    startX: e.clientX,
                    startY: e.clientY,
                    startW: node.offsetWidth,
                    startH: node.offsetHeight,
                    // Минимумы считаем один раз на жест: getComputedStyle на
                    // каждый pointermove — лишний перерасчёт стиля на кадр.
                    min: nodeMinSize(node),
                };
                container.setPointerCapture(e.pointerId);
                e.preventDefault();
                return;
            }

            const header = e.target.closest('.ws-node-header');
            if (header) {
                const node = header.closest('.ws-node');
                const p = pos(node);
                state.dragging = {
                    id: node.dataset.agentId,
                    node,
                    startX: e.clientX,
                    startY: e.clientY,
                    origX: p.x,
                    origY: p.y,
                    moved: false,
                };
                container.setPointerCapture(e.pointerId);
                e.preventDefault();
                return;
            }

            if (!e.target.closest('.ws-node')) {
                // Ручная панорама отменяет авто-пан спавна (animatePan).
                if (state.panAnim) {
                    cancelAnimationFrame(state.panAnim);
                    state.panAnim = null;
                }
                state.panning = {
                    startX: e.clientX,
                    startY: e.clientY,
                    ox: state.ox,
                    oy: state.oy,
                };
                container.setPointerCapture(e.pointerId);
            }
            // Клик по телу ноды отдаём Blazor (кнопки/сворачивание).
        });

        container.addEventListener('pointermove', (e) => {
            if (state.resizing || state.dragging) markDustGridDirty();
            if (state.resizing) {
                const r = state.resizing;
                const w = Math.max(r.min.w, r.startW + (e.clientX - r.startX) / state.scale);
                const h = Math.max(r.min.h, r.startH + (e.clientY - r.startY) / state.scale);
                r.w = w;
                r.h = h;
                r.node.style.width = w + 'px';
                r.node.style.height = h + 'px';
                drawEdges();
                sepEnsure();
            } else if (state.dragging) {
                const dx = (e.clientX - state.dragging.startX) / state.scale;
                const dy = (e.clientY - state.dragging.startY) / state.scale;
                if (Math.abs(dx) > 2 || Math.abs(dy) > 2) state.dragging.moved = true;
                const x = state.dragging.origX + dx;
                const y = state.dragging.origY + dy;
                state.dragging.node.style.left = x + 'px';
                state.dragging.node.style.top = y + 'px';
                // Открытая панель приоритетов едет вместе с нодой.
                if (world.querySelector('.ws-priorities-panel')) syncPrioritiesPanels();
                // Оверрайды мержим: перетаскивание не должно стирать w/h.
                state.saved[state.dragging.id] = {
                    ...(state.saved[state.dragging.id] || {}),
                    x,
                    y,
                };
                drawEdges();
                sepEnsure();
            } else if (state.panning) {
                state.ox = state.panning.ox + (e.clientX - state.panning.startX);
                state.oy = state.panning.oy + (e.clientY - state.panning.startY);
                applyTransform();
            }
        });

        container.addEventListener('pointerup', () => {
            if (state.dragging) syncPrioritiesPanels();
            if (state.dragging && state.dragging.moved) saveSaved();
            if (state.resizing) {
                if (state.resizing.w) {
                    const entry = state.saved[state.resizing.id] || {};
                    state.saved[state.resizing.id] = {
                        ...entry,
                        w: state.resizing.w,
                        h: state.resizing.h,
                    };
                    saveSaved();
                }
                state.resizing = null;
            }
            state.dragging = null;
            state.panning = null;
        });

        // TEAM_SETUP волна 2: drag-and-drop из палитры. dragover с
        // preventDefault делает канву валидной зоной сброса (иначе drop не
        // сработает); сам drop обрабатывает Blazor (@ondrop на .ws-canvas).
        container.addEventListener('dragover', (e) => {
            e.preventDefault();
            if (e.dataTransfer) e.dataTransfer.dropEffect = 'copy';
        });
    }

    // Дебаунс тяжёлой части observer-каскада. drawEdges + sepEnsure читают
    // offsetWidth/offsetHeight всех нод (→ reflow) и перестраивают рёбра; на
    // потоке мутаций (стриминг агента = много Blazor-перерисовок в секунду)
    // прогонять их на каждый MutationObserver — самое дорогое место кадра.
    // applySaved/detectSpawns остаются мгновенными (rAF-коалесценция выше):
    // detectSpawns размечает спавн без задержки (иначе новая нода мелькёт на
    // auto-позиции до размещения), applySaved дешёв после кэша nodeMinSize.
    // Тяжёлый проход коалесцируется в окно HEAVY_PASS_MS.
    const HEAVY_PASS_MS = 80;
    let heavyPassTimer = null;
    // Атрибуция тяжёлого прохода в UI-профайлере (profiler.js): trace-спан даёт
    // имени-«app»-категории (красный на графике) вместо общей «rAF/таймер».
    // profiler.js грузится после workspace.js, но вызов происходит в рантайме
    // (rAF) — window.uiProfiler к тому моменту уже есть; страхуемся на случай,
    // если профайлер не загрузился (тогда просто вызываем fn).
    function traceSpan(name, fn) {
        const p = window.uiProfiler;
        return p && p.trace ? p.trace(name, fn) : fn();
    }
    function scheduleHeavyPass() {
        if (heavyPassTimer !== null) return;
        heavyPassTimer = setTimeout(() => {
            heavyPassTimer = null;
            if (!container || !container.isConnected) return;
            requestAnimationFrame(() => {
                traceSpan('workspace.heavyPass', () => {
                    drawEdges();
                    // Страховка: если после спавна/перерисовки ноды легли внахлёст
                    // (placeSpawn не нашёл свободное место / оверрайды перекрываются),
                    // мягко расталкиваем. На уже разложенной сетке — дешёвый no-op.
                    sepEnsure();
                });
            });
        }, HEAVY_PASS_MS);
    }

    let workspaceObserver = null;

    function observe() {
        // После перерисовки .NET: вернуть оверрайды, разложить свежий спавн
        // (умное место + z-order + панорама) и перерисовать рёбра.
        if (heavyPassTimer !== null) {
            clearTimeout(heavyPassTimer);
            heavyPassTimer = null;
        }
        // Реинит (навигация туда-обратно): старый observer отсоединяем, иначе
        // два наблюдателя на world'ах двух навигаций гоняются за одной канвой.
        if (workspaceObserver) {
            workspaceObserver.disconnect();
            workspaceObserver = null;
        }
        const observedWorld = world;
        workspaceObserver = new MutationObserver(() => {
            // Наблюдаем за world'ом именно этого init: если его сменили
            // (новая навигация), хвост кадра не трогает чужой DOM.
            requestAnimationFrame(() => {
                if (!observedWorld.isConnected) return;
                markDustGridDirty();
                applySaved();
                detectSpawns();
                scheduleHeavyPass();
            });
        });
        workspaceObserver.observe(observedWorld, { childList: true });
    }

    // Состояние замка скролла (🔒/🔓). Тот же ключ localStorage, что у страницы
    // чата агента (AgentChat.razor: shoggoth.chat.lock.<agentId>) — замок общий
    // для ноды канвы и полного чата. Нет записи — закрыт (дефолт); localStorage
    // недоступен — тоже закрыт (дефолт, косметика не ломает залипание).
    function isChatLocked(agentId) {
        if (!agentId) return true;
        try {
            return localStorage.getItem('shoggoth.chat.lock.' + agentId) !== '0';
        } catch {
            return true;
        }
    }

    // ── Фон канвы (BG_STYLES) ───────────────────────────────────────────────
    // Слой фона живёт ПОД .ws-world (вставляется перед ним — позиционированные
    // элементы рисуются в порядке DOM). Два режима отрисовки:
    //   css    — паттерн на самом .ws-canvas (data-ws-bg + --ws-bg-* переменные);
    //   canvas — <canvas> с rAF-сценой (щупальца/пыль), prefers-reduced-motion
    //            даёт статичный кадр (та же семантика, что у squirm-рёбер).
    // Привязка (anchor): 'world' — фон едет с панорамой/зумом графа;
    // 'screen' — фон неподвижен (для css-паттернов переменные не ставятся,
    // для canvas-сцен координаты берутся экранные).

    function loadBg() {
        state.bgStyle = 'dust';
        state.bgAnchor = 'world';
        state.bgDustCount = 150;
        state.bgDustLife = 20;
        state.bgGridMajor = true;
        try {
            const p = JSON.parse(localStorage.getItem(BG_KEY) || 'null');
            if (p && Object.hasOwn(BG_STYLES, p.style)) state.bgStyle = p.style;
            if (p && (p.anchor === 'screen' || p.anchor === 'world')) {
                state.bgAnchor = p.anchor;
            }
            if (p && typeof p.dustCount === 'number' && isFinite(p.dustCount)) {
                state.bgDustCount = clampDustCount(p.dustCount);
            }
            if (p && typeof p.dustLife === 'number' && isFinite(p.dustLife)) {
                state.bgDustLife = clampDustLife(p.dustLife);
            }
            if (p && typeof p.gridMajor === 'boolean') {
                state.bgGridMajor = p.gridMajor;
            }
            // BIOLUMINESCENCE: те же поля с проверкой типа (как выше).
            if (p && typeof p.bio === 'boolean') state.bgBio = p.bio;
            if (p && typeof p.bioHalo === 'boolean') state.bgBioHalo = p.bioHalo;
            if (p && (p.bioColorMode === 'accent' || p.bioColorMode === 'custom')) {
                state.bgBioColorMode = p.bioColorMode;
            }
            if (p && typeof p.bioColor === 'string' &&
                /^#[0-9a-f]{6}$/i.test(p.bioColor)) {
                state.bgBioColor = p.bioColor;
            }
            if (p && typeof p.bubbleGap === 'number' && isFinite(p.bubbleGap)) {
                state.bgBubbleGap = clampBubbleGap(p.bubbleGap);
            }
        } catch {
            // localStorage недоступен — дефолт (пыль бездны, привязана к графу).
        }
        // Пыль живёт в координатах графа — привязка всегда 'world'.
        if (state.bgStyle === 'dust') state.bgAnchor = 'world';
    }

    function clampDustCount(n) {
        return Math.max(5, Math.min(400, Math.round(n)));
    }

    function clampDustLife(sec) {
        return Math.max(3, Math.min(120, Math.round(sec)));
    }

    // BIOLUMINESCENCE: базовая пауза выбросов пузырей, сек. Крайности «разумные»
    // (15–180): ниже — спам, выше — мёртвая зона. Фактическая пауза ещё больше
    // на разброс 5–20 с (см. drawDust), чтобы выбросы не были метрономными.
    function clampBubbleGap(sec) {
        return Math.max(15, Math.min(180, Math.round(sec)));
    }

    function applyBg() {
        if (!container) return;
        container.dataset.wsBg = state.bgStyle;
        container.dataset.wsGridMajor = state.bgGridMajor ? 'on' : 'off';
        const style = BG_STYLES[state.bgStyle] || BG_STYLES.dots;
        if (style.kind === 'canvas') {
            ensureBgCanvas();
            startBgLoop();
        } else {
            stopBgLoop();
            if (state.bgCanvas) {
                state.bgCanvas.remove();
                state.bgCanvas = null;
                state.bgCtx = null;
            }
        }
        updateBgTransform();
    }

    function ensureBgCanvas() {
        if (state.bgCanvas && state.bgCanvas.isConnected) return;
        const c = document.createElement('canvas');
        c.className = 'ws-bg-canvas';
        c.setAttribute('aria-hidden', 'true');
        // До .ws-world: фон рисуется под нодами.
        container.insertBefore(c, world);
        state.bgCanvas = c;
        state.bgCtx = c.getContext('2d');
    }

    function stopBgLoop() {
        if (state.bgRaf) {
            cancelAnimationFrame(state.bgRaf);
            state.bgRaf = null;
        }
    }

    function startBgLoop() {
        stopBgLoop();
        if (!state.bgCanvas) return;
        // prefers-reduced-motion (и опция «игнорировать» выключена): один
        // статичный кадр, без rAF — как у squirm-рёбер.
        if (prefersReducedMotion()) {
            drawBgFrame(0);
            return;
        }
        const step = (ts) => {
            state.bgRaf = requestAnimationFrame(step);
            // Канвас отсоединён (ушли со страницы) — гасим цикл, как edgeTimer.
            if (!container || !container.isConnected ||
                !state.bgCanvas || !state.bgCanvas.isConnected) {
                stopBgLoop();
                return;
            }
            // Кап 30 fps: пыль всплывает медленно, 60 кадров неотличимы от 30 —
            // вдвое дешевле на слабых GPU.
            if (ts - state.bgLastDrawTs < BG_MIN_FRAME_MS) return;
            state.bgLastDrawTs = ts;
            drawBgFrame(ts / 1000);
        };
        state.bgRaf = requestAnimationFrame(step);
    }

    function drawBgFrame(t) {
        const c = state.bgCanvas;
        const ctx = state.bgCtx;
        if (!c || !ctx || !container) return;
        // Backing store под CSS-размер с учётом DPR (с капом bgDpr) — иначе
        // на retina мыло.
        const dpr = bgDpr();
        const cw = c.clientWidth;
        const ch = c.clientHeight;
        if (cw === 0 || ch === 0) return;
        if (c.width !== Math.round(cw * dpr) || c.height !== Math.round(ch * dpr)) {
            c.width = Math.round(cw * dpr);
            c.height = Math.round(ch * dpr);
        }
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        ctx.clearRect(0, 0, cw, ch);
        const style = BG_STYLES[state.bgStyle];
        if (!style || style.kind !== 'canvas') return;
        // Адаптив качества: замеряем время отрисовки (EMA). Медленно —
        // снижаем число частиц (drawDust умножает bgDustCount на bgPerfScale);
        // быстро — плавно возвращаем. Гистерезис (10/3 мс) не даёт колебаться.
        const t0 = performance.now();
        style.draw(ctx, cw, ch, t);
        const work = performance.now() - t0;
        state.bgWorkEMA = state.bgWorkEMA * 0.9 + work * 0.1;
        if (state.bgWorkEMA > 10) {
            state.bgPerfScale = Math.max(0.3, state.bgPerfScale - 0.05);
        } else if (state.bgWorkEMA < 3) {
            state.bgPerfScale = Math.min(1, state.bgPerfScale + 0.01);
        }
    }

    // CSS-паттерны, привязанные к графу: JS гонит панораму/зум в переменные,
    // которые читают правила .ws-canvas[data-ws-bg=…] в app.css. Для 'screen'
    // (или не-css стиля) переменные снимаются — паттерн стоит на месте.
    function updateBgTransform() {
        if (!container) return;
        const style = BG_STYLES[state.bgStyle];
        if (style && style.kind === 'css' && state.bgAnchor === 'world') {
            container.style.setProperty('--ws-bg-ox', state.ox + 'px');
            container.style.setProperty('--ws-bg-oy', state.oy + 'px');
            container.style.setProperty('--ws-bg-size',
                (style.cell * state.scale) + 'px');
        } else {
            container.style.removeProperty('--ws-bg-ox');
            container.style.removeProperty('--ws-bg-oy');
            container.style.removeProperty('--ws-bg-size');
        }
    }

    // Цвета сцены — из CSS-переменных .ws-canvas (темы dark/light различаются
    // в app.css): canvas не знает про тему, но наследует палитру контейнера.
    // Кэш с TTL: getComputedStyle вынуждает resolve стилей, а дёргается каждый
    // кадр; смена темы редка, протухание в 1 с незаметно.
    let bgColorsCache = null; // { t, dust, vignette }
    function bgColors() {
        const now = performance.now();
        if (bgColorsCache && now - bgColorsCache.t < BG_COLORS_TTL_MS) {
            return bgColorsCache;
        }
        const cs = getComputedStyle(container);
        const v = (name, fallback) =>
            (cs.getPropertyValue(name) || '').trim() || fallback;
        bgColorsCache = {
            t: now,
            dust: v('--ws-bg-dust', 'rgba(148, 180, 235, 0.55)'),
            vignette: v('--ws-bg-vignette', 'rgba(0, 0, 0, 0.30)'),
        };
        return bgColorsCache;
    }

    // Разрешение слоя фона: капим DPR — мягкие частицы не требуют retina-
    // резкости, а стоимость заливки растёт как dpr².
    function bgDpr() {
        return Math.min(window.devicePixelRatio || 1, BG_MAX_DPR);
    }

    // Виньетка — в кэше offscreen-канваса: градиент зависит только от размера
    // и цвета, но рисовался каждый кадр (самая дорогая операция кадра).
    // Пересобираем лишь при resize/смене темы (ключ).
    let vignetteCanvas = null;
    let vignetteKey = '';
    function ensureVignette(w, h, dpr, color) {
        const key = w + 'x' + h + '@' + dpr + '|' + color;
        if (vignetteCanvas && vignetteKey === key) return vignetteCanvas;
        const c = vignetteCanvas || document.createElement('canvas');
        c.width = Math.max(1, Math.round(w * dpr));
        c.height = Math.max(1, Math.round(h * dpr));
        const g = c.getContext('2d');
        g.setTransform(dpr, 0, 0, dpr, 0, 0);
        const grad = g.createRadialGradient(
            w / 2, h / 2, Math.min(w, h) * 0.3,
            w / 2, h / 2, Math.max(w, h) * 0.72);
        grad.addColorStop(0, 'rgba(0, 0, 0, 0)');
        grad.addColorStop(1, color);
        g.fillStyle = grad;
        g.fillRect(0, 0, w, h);
        vignetteCanvas = c;
        vignetteKey = key;
        return c;
    }

    // Спрайт частицы: мягкий кружок в цвете пыли, рисуется один раз.
    // drawImage дешевле arc+fill на каждую частицу (нет тесселяции пути),
    // прозрачность — через globalAlpha. Перерисовываем при смене цвета (тема).
    let dustSprite = null;
    let dustSpriteColor = '';
    function ensureDustSprite(color) {
        if (dustSprite && dustSpriteColor === color) return dustSprite;
        const size = 64;
        const c = dustSprite || document.createElement('canvas');
        c.width = size;
        c.height = size;
        const g = c.getContext('2d');
        g.clearRect(0, 0, size, size);
        const grad = g.createRadialGradient(
            size / 2, size / 2, 0, size / 2, size / 2, size / 2);
        // Плотное ядро + мягкий край: визуально — круг с антиалиасингом.
        grad.addColorStop(0, color);
        grad.addColorStop(0.7, color);
        grad.addColorStop(1, fadeToTransparent(color));
        g.fillStyle = grad;
        g.fillRect(0, 0, size, size);
        dustSprite = c;
        dustSpriteColor = color;
        return c;
    }

    // Спрайт для пузырьков: полупрозрачный круг с бликом сверху-слева — 
    // выглядит как настоящий пузырь воздуха, а не просто точка.
    let bubbleSprite = null;
    let bubbleSpriteColor = '';
    function ensureBubbleSprite(color) {
        if (bubbleSprite && bubbleSpriteColor === color) return bubbleSprite;
        const size = 64;
        const c = bubbleSprite || document.createElement('canvas');
        c.width = size;
        c.height = size;
        const g = c.getContext('2d');
        g.clearRect(0, 0, size, size);
        
        // Основной полупрозрачный круг
        const grad = g.createRadialGradient(
            size / 2, size / 2, 0, size / 2, size / 2, size / 2);
        grad.addColorStop(0, fadeToTransparent(color, 0.3));
        grad.addColorStop(0.6, fadeToTransparent(color, 0.15));
        grad.addColorStop(1, fadeToTransparent(color, 0));
        g.fillStyle = grad;
        g.beginPath();
        g.arc(size / 2, size / 2, size / 2 - 2, 0, Math.PI * 2);
        g.fill();
        
        // Блик сверху-слева (имитация отражения света)
        const highlight = g.createRadialGradient(
            size * 0.35, size * 0.35, 0,
            size * 0.35, size * 0.35, size * 0.25);
        highlight.addColorStop(0, 'rgba(255,255,255,0.6)');
        highlight.addColorStop(1, 'rgba(255,255,255,0)');
        g.fillStyle = highlight;
        g.beginPath();
        g.arc(size * 0.35, size * 0.35, size * 0.25, 0, Math.PI * 2);
        g.fill();
        
        bubbleSprite = c;
        bubbleSpriteColor = color;
        return c;
    }

    // rgba(r, g, b, a) / #rgb / #rrggbb → тот же цвет с заданной альфой (по умолчанию 0); 
    // прочее → transparent. Важно: для градиента спрайта нужен именно «свой» цвет с
    // нулевой/заданной альфой, иначе на мягком краю проступит тёмный ореол.
    function fadeToTransparent(color, alpha = 0) {
        const m = /^rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)/.exec(color);
        if (m) return `rgba(${m[1]}, ${m[2]}, ${m[3]}, ${alpha})`;
        const h = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(color);
        if (h) {
            let s = h[1];
            if (s.length === 3) s = s[0] + s[0] + s[1] + s[1] + s[2] + s[2];
            const r = parseInt(s.slice(0, 2), 16);
            const g = parseInt(s.slice(2, 4), 16);
            const b = parseInt(s.slice(4, 6), 16);
            return `rgba(${r}, ${g}, ${b}, ${alpha})`;
        }
        return 'transparent';
    }

    // ── Биолюминесценция (BIOLUMINESCENCE) ─────────────────────────────────
    // Активные ноды (data-state='Running') — источники света: вода вокруг них
    // мягко светится их цветом, пыль и пузырьки, проплывая сквозь свечение,
    // принимают его цвет. Только тёмная тема (в светлой биолюминесценции не
    // видно — фича не рисуется вовсе). Всё опционально (тумблеры в настройках).

    // Тема сейчас светлая? data-theme ставит theme.js на <html>.
    function isLightTheme() {
        try {
            return document.documentElement.getAttribute('data-theme') === 'light';
        } catch { return false; }
    }

    // Разобрать цвет (#rgb/#rrggbb/rgb/rgba) → {r,g,b} или null.
    function colorRGB(color) {
        const m = /^rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)/.exec(color);
        if (m) return { r: +m[1], g: +m[2], b: +m[3] };
        const h = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(color);
        if (h) {
            let s = h[1];
            if (s.length === 3) s = s[0] + s[0] + s[1] + s[1] + s[2] + s[2];
            return {
                r: parseInt(s.slice(0, 2), 16),
                g: parseInt(s.slice(2, 4), 16),
                b: parseInt(s.slice(4, 6), 16),
            };
        }
        return null;
    }

    function rgbaStr(c, a) {
        return 'rgba(' + c.r + ',' + c.g + ',' + c.b + ',' + a + ')';
    }

    // Спрайт мягкого свечения в цвете C (кэш по цвету: акцентов профилей мало).
    // Форма как у пыли (плотное ядро + мягкий край), но рисуется аддитивно.
    const glowSprites = new Map();
    function ensureGlowSprite(color) {
        let c = glowSprites.get(color);
        if (c) return c;
        if (glowSprites.size > 64) glowSprites.clear(); // страховка от разрастания
        const size = 64;
        c = document.createElement('canvas');
        c.width = size;
        c.height = size;
        const g = c.getContext('2d');
        const grad = g.createRadialGradient(
            size / 2, size / 2, 0, size / 2, size / 2, size / 2);
        grad.addColorStop(0, color);
        grad.addColorStop(0.7, color);
        grad.addColorStop(1, fadeToTransparent(color));
        g.fillStyle = grad;
        g.fillRect(0, 0, size, size);
        glowSprites.set(color, c);
        return c;
    }

    // Освещение в мировой точке (wx, wy): самый сильный источник в радиусе.
    // Возвращает {color, i} (i — интенсивность 0..1 с учётом дыхания) или null.
    function bioLightAt(wx, wy) {
        const act = dustGrid.active;
        if (!act.length) return null;
        const custom = state.bgBioColorMode === 'custom';
        let bestI = 0;
        let bestColor = null;
        for (let k = 0; k < act.length; k++) {
            const s = act[k];
            const dx = wx - s.cx;
            const dy = wy - s.cy;
            const d2 = dx * dx + dy * dy;
            if (d2 >= s.r * s.r) continue;
            let i = 1 - Math.sqrt(d2) / s.r;
            i = i * i * s.breath; // мягкий спад + дыхание источника
            if (i > bestI) {
                bestI = i;
                bestColor = custom
                    ? state.bgBioColor
                    : (s.accent || state.bgBioColor);
            }
        }
        if (bestColor === null || bestI <= 0.02) return null;
        return { color: bestColor, i: bestI };
    }

    // Ореол вокруг активных нод (тумблер bgBioHalo): радиальный градиент их
    // цвета, дышит вместе с источником. Рисуется под частицами (канвас уже под
    // .ws-world — ореол светится из-под ноды). Аддитивно — это свет, не тонировка.
    function drawBioHalos(ctx, scale) {
        const act = dustGrid.active;
        if (!act.length) return;
        ctx.save();
        ctx.globalCompositeOperation = 'lighter';
        for (let k = 0; k < act.length; k++) {
            const s = act[k];
            const color = state.bgBioColorMode === 'custom'
                ? state.bgBioColor
                : (s.accent || state.bgBioColor);
            const rgb = colorRGB(color);
            if (!rgb) continue;
            const sx = s.cx * scale + state.ox;
            const sy = s.cy * scale + state.oy;
            const rr = s.r * scale;
            const grad = ctx.createRadialGradient(sx, sy, 0, sx, sy, rr);
            grad.addColorStop(0, rgbaStr(rgb, 0.13 * s.breath));
            grad.addColorStop(1, rgbaStr(rgb, 0));
            ctx.fillStyle = grad;
            ctx.beginPath();
            ctx.arc(sx, sy, rr, 0, Math.PI * 2);
            ctx.fill();
        }
        ctx.restore();
    }

    // ── Пыль бездны (физика) ───────────────────────────────────────────────
    // Частицы медленно всплывают, как пузырьки из бездны, и, наткнувшись на
    // ноду, обтекают её слева/справа (выталкиваются к ближайшему боку и
    // уходят в сторону, продолжая всплывать). Живут в МИРОВЫХ координатах —
    // как и ноды, — поэтому стиль работает только с привязкой 'world' (см.
    // setBg/loadBg). Количество частиц — настройка (bgDustCount).
    function dustSpawn(w, h) {
        // Мировые границы видимой области (экран → мир через панораму/зум).
        const scale = state.scale || 1;
        const left = -state.ox / scale;
        const top = -state.oy / scale;
        const right = (w - state.ox) / scale;
        const bottom = (h - state.oy) / scale;
        return {
            // Частица рождается в случайной точке видимой области и там же
            // растворяется («из фокуса») — без потока «снизу»: глубина
            // читается как взвесь, а не как фонтан.
            x: left + Math.random() * (right - left),
            y: top + Math.random() * (bottom - top),
            drift: (Math.random() - 0.5) * 20,      // px/s — боковой снос
            rise: 4 + Math.random() * 24,           // px/s — скорость всплытия
            r: 1.0 + Math.random() * 2.4,           // радиус (мировые px)
            phase: Math.random() * Math.PI * 2,
            wobbleAmp: 2 + Math.random() * 12,      // px — амплитуда покачивания
            wobbleFreq: 0.3 + Math.random() * 1.0,  // рад/с
            alpha: 0.3 + Math.random() * 0.55,      // базовая прозрачность
            // Время жизни: у каждой частицы своё (вокруг настройки bgDustLife),
            // чтобы не гасли все синхронно. Старение + затухание — в drawDust.
            age: 0,
            maxLife: Math.max(1, state.bgDustLife * (0.6 + Math.random() * 0.8)),
        };
    }

    // ── «Выбросы пузырей» (эстетика погружения в бездну) ─────────────────────
    // Редкие выбросы: раз в ~bubbleGap+разброс секунд (настройка, дефолт 60 с)
    // из-под нижней кромки кадра поднимается небольшой поток пузырьков — «бездна
    // выдыхается». Быстрее пыли (~3×) и с ускорением (настоящие пузырьки разгоня-
    // ются вверх: давление падает — объём растёт). Поток размазан задержками, не
    // выстреливает залпом. Живут отдельно от пыли (state.bgBubbles).
    const BURST_COUNT_MIN = 3;   // пузырей в выбросе (мин)
    const BURST_COUNT_MAX = 7;   // пузырей в выбросе (макс)
    const BURST_SPREAD_MIN = 5;  // мин. разброс паузы (с) — анти-метроном
    const BURST_SPREAD_MAX = 20; // макс. разброс паузы (с)

    function spawnBubbleBurst(w, h) {
        const scale = state.scale || 1;
        const left = -state.ox / scale;
        const right = (w - state.ox) / scale;
        const bottom = (h - state.oy) / scale;
        // Точка выброса: случайная по X, чуть НИЖЕ видимой низины по Y — пузыри
        // входят в кадр снизу («из бездны»), а не появляются внутри кадра.
        const ox = left + Math.random() * (right - left);
        const oy = bottom + 10 + Math.random() * 40;
        const count = BURST_COUNT_MIN
            + Math.floor(Math.random() * (BURST_COUNT_MAX - BURST_COUNT_MIN + 1));
        const bubbles = state.bgBubbles;
        for (let i = 0; i < count; i++) {
            bubbles.push({
                x: ox + (Math.random() - 0.5) * 36,
                y: oy + (Math.random() - 0.5) * 24,
                rise: 45 + Math.random() * 40,       // px/s — быстрее пыли (~3×)
                accel: 20 + Math.random() * 20,      // px/s² — разгон вверх
                drift: (Math.random() - 0.5) * 10,
                // Радиус увеличен (2–6 px вместо 0.8–3): пузырьки должны быть
                // заметны как самостоятельные сущности, а не мелкая крошка.
                r: 2 + Math.random() * 4,
                phase: Math.random() * Math.PI * 2,
                wobbleAmp: 1 + Math.random() * 5,
                wobbleFreq: 0.5 + Math.random() * 1.2,
                alpha: 0.35 + Math.random() * 0.35,  // чуть ярче пыли
                delay: Math.random() * 1.4,          // размазываем поток во времени
                age: 0,
                maxLife: 4 + Math.random() * 4,
            });
        }
    }

    // ── Пространственный грид нод (ускоритель обтекания) ───────────────────
    // Прямоугольники нод раскиданы по равномерной сетке ячеек DUST_CELL:
    // частица проверяет только свою ячейку, а не все ноды (O(1) вместо O(N)
    // на частицу). Ноды раскидываются с запасом DUST_MARGIN (> максимального
    // зазора частицы p.r+2), поэтому частица у границы ячейки всё равно видит
    // соседнюю ноду в своей ячейке — сканировать 3×3 ячеек не нужно.
    //
    // Грид перестраивается редко (раз в 0.2с — см. drawDust): чтение
    // offsetWidth/Height вынуждает синхронный reflow, и на каждый кадр этого
    // делать нельзя. Позиции нод при этом «едут» с задержкой до 0.2с — для
    // косметики обтекания это незаметно.
    const DUST_CELL = 192;
    const DUST_MARGIN = 8;
    // BIOLUMINESCENCE: активные ноды (data-state='Running') — источники света для
    // пыли и пузырьков. Пересобираются вместе с гридом (редко), центр/радиус —
    // в мировых координатах. accent — цвет рамки ноды (для режима 'accent').
    const dustGrid = { rects: [], cells: new Map(), builtT: -1e9, active: [] };
    // Радиус светового поля: половина большей стороны ноды + отступ (мировые px).
    // Больше стороны — чтобы ореол гарантированно выходил за габарит ноды.
    const BIO_MARGIN = 100;
    // Флаг «что-то сдвинулось»: мутации DOM (Blazor-перерисовка, спавн/смерть),
    // драг/ресайз, расталкивание, тидай. Грид перестраивается только по нему —
    // в покое offsetWidth-чтения (reflow) не происходит вовсе.
    let dustGridDirty = true;
    function markDustGridDirty() { dustGridDirty = true; }

    function rebuildDustGrid(t) {
        const nodeList = nodes();
        const rects = [];
        const cells = new Map();
        const active = [];
        for (let i = 0; i < nodeList.length; i++) {
            const el = nodeList[i];
            const r = rectOf(el);
            const idx = rects.length;
            rects.push(r);
            const c0x = Math.floor((r.x - DUST_MARGIN) / DUST_CELL);
            const c0y = Math.floor((r.y - DUST_MARGIN) / DUST_CELL);
            const c1x = Math.floor((r.x + r.w + DUST_MARGIN) / DUST_CELL);
            const c1y = Math.floor((r.y + r.h + DUST_MARGIN) / DUST_CELL);
            for (let cy = c0y; cy <= c1y; cy++) {
                for (let cx = c0x; cx <= c1x; cx++) {
                    const key = cx + ',' + cy;
                    let arr = cells.get(key);
                    if (!arr) { arr = []; cells.set(key, arr); }
                    arr.push(idx);
                }
            }
            // BIOLUMINESCENCE: светящаяся нода = Running. Читаем акцент (цвет
            // рамки) только у активных — getComputedStyle дорогой, а нод в
            // работе единицы. Период/фаза дыхания детерминированы от id, чтобы
            // ореолы не пульсировали синхронно и не «прыгали» при перестройке.
            if (el.dataset.state === 'Running') {
                const id = el.dataset.agentId || String(idx);
                let accent = '';
                try {
                    accent = getComputedStyle(el).borderTopColor || '';
                } catch { /* нет доступа — режим 'custom' всё равно накроет */ }
                active.push({
                    cx: r.x + r.w / 2,
                    cy: r.y + r.h / 2,
                    r: Math.max(r.w, r.h) / 2 + BIO_MARGIN,
                    accent: accent,
                    phase: hashStr(id) % 628 / 100,        // 0..2π
                    period: 4 + (hashStr(id + 'p') % 40) / 10, // 4..8 с
                    breath: 1,
                });
            }
        }
        dustGrid.rects = rects;
        dustGrid.cells = cells;
        dustGrid.active = active;
        dustGrid.builtT = t;
    }

    // Детерминированный хэш строки (fornax-like) — для фазы/периода дыхания
    // ореола: один и тот же id всегда даёт одно и то же число.
    function hashStr(s) {
        let h = 2166136261;
        for (let i = 0; i < s.length; i++) {
            h ^= s.charCodeAt(i);
            h = Math.imul(h, 16777619);
        }
        return h >>> 0;
    }

    function drawDust(ctx, w, h, t) {
        const colors = bgColors();
        // Виньетка: края темнее — «глубина». Кэшируется в offscreen-канвас
        // (ensureVignette): градиент зависит только от размера и цвета, а
        // рисовался каждый кадр — самая дорогая операция кадра.
        ctx.drawImage(ensureVignette(w, h, bgDpr(), colors.vignette), 0, 0, w, h);

        const scale = state.scale || 1;
        const left = -state.ox / scale;
        const top = -state.oy / scale;
        const right = (w - state.ox) / scale;
        const bottom = (h - state.oy) / scale;

        // Популяция: недостающие — дорисовываем «где угодно» по видимой области
        // (иначе канва была бы пустой, пока частицы не всплывут снизу), лишние
        // — отрезаем (слайдер). На медленных машинах bgPerfScale прижимается
        // вниз (замер в drawBgFrame), на быстрых — возвращается к 1.
        const parts = state.bgParticles;
        const need = Math.max(1, Math.round(state.bgDustCount * state.bgPerfScale));
        if (parts.length > need) parts.length = need;
        while (parts.length < need) {
            parts.push(dustSpawn(w, h));
        }

        // Прямоугольники нод — через пространственный грид. Перестраиваем
        // только когда что-то могло сдвинуться (dustGridDirty: мутации DOM,
        // драг, расталкивание), не чаще раза в 0.2с; плюс редкая страховка
        // раз в 1.5с — вдруг что-то пропустили. Чтение offsetWidth вынуждает
        // reflow, поэтому в покое кадры его не делают вовсе.
        if (dustGridDirty && t - dustGrid.builtT > 0.2) {
            rebuildDustGrid(t);
            dustGridDirty = false;
        } else if (t - dustGrid.builtT > 1.5) {
            rebuildDustGrid(t);
            dustGridDirty = false;
        }

        // BIOLUMINESCENCE: дыхание источников + ореолы активных нод. breath
        // пересчитываем раз в кадр (период/фаза — от id ноды, см. rebuildDust-
        // Grid), чтобы ореолы не пульсировали синхронно. Под prefers-reduced-
        // motion t=0 → breath константен (статичный кадр, как вся пыль).
        const bio = state.bgBio && !isLightTheme();
        if (bio) {
            const act = dustGrid.active;
            for (let k = 0; k < act.length; k++) {
                const s = act[k];
                s.breath = 0.6 + 0.4 * Math.sin(t * 2 * Math.PI / s.period + s.phase);
            }
            if (state.bgBioHalo) drawBioHalos(ctx, scale);
        }

        // dt по времени кадра (кадр-независимость). Кламп покрывает и первый
        // кадр (bgLastT=0 → dt большой), и скачок после переключения вкладки/
        // стиля. dt=0 пропускаем намеренно: под prefers-reduced-motion
        // applyTransform перерисовывает тот же кадр (t == bgLastT) при
        // панораме/зуме — частицы должны стоять, а не дрейфовать по 0.016с на
        // каждый кадр панорамы. (Раньше здесь стоял доп. условие
        // «bgLastT > 0 ? … : 0.016», которое в reduced-motion (t всегда 0)
        // давало 0.016 вместо 0 — частицы дрейфовали при панораме.)
        let dt = t - state.bgLastT;
        if (dt < 0 || dt > 0.1) dt = 0.016;
        state.bgLastT = t;

        const sprite = ensureDustSprite(colors.dust);
        for (let i = 0; i < parts.length; i++) {
            const p = parts[i];
            p.age += dt;
            // Респавн в случайной точке, если частица ушла из видимого мира
            // (всплыла сверху / уехала боком / мир панорамировал) ИЛИ истекло
            // время жизни. Рождение «из фокуса», а не снизу — см. dustSpawn.
            if (p.age >= p.maxLife ||
                p.y < top - 40 || p.x < left - 80 || p.x > right + 80) {
                parts[i] = dustSpawn(w, h);
                continue;
            }
            // Кинематика: всплытие + покачивание + боковой снос.
            const wob = Math.sin(t * p.wobbleFreq + p.phase) * p.wobbleAmp;
            p.x += (p.drift + wob * 0.4) * dt;
            p.y -= p.rise * dt;

            // Обтекание нод: проверяем только ячейку грида, в которой сейчас
            // частица (ноды раскиданы с запасом DUST_MARGIN, поэтому одной
            // ячейки хватает — все ноды, достижимые до частицы, лежат в ней).
            // Внутри (с зазором) — выталкиваем к ближайшему боку и задаём снос
            // от неё, чтобы частица огибала, а не липла.
            const cand = dustGrid.cells.get(
                Math.floor(p.x / DUST_CELL) + ',' + Math.floor(p.y / DUST_CELL));
            if (cand) {
                for (let j = 0; j < cand.length; j++) {
                    const r = dustGrid.rects[cand[j]];
                    const ex = p.r + 2;
                    if (p.x > r.x - ex && p.x < r.x + r.w + ex &&
                        p.y > r.y - ex && p.y < r.y + r.h + ex) {
                        const dl = p.x - (r.x - ex);
                        const dr = (r.x + r.w + ex) - p.x;
                        if (dl < dr) {
                            p.x = r.x - ex;
                            p.drift = -(3 + Math.random() * 5);
                        } else {
                            p.x = r.x + r.w + ex;
                            p.drift = 3 + Math.random() * 5;
                        }
                    }
                }
            }

            // Мир → экран.
            const sx = p.x * scale + state.ox;
            const sy = p.y * scale + state.oy;
            if (sx < -10 || sx > w + 10 || sy < -10 || sy > h + 10) continue;
            // Плавное проявление в начале жизни и растворение в конце —
            // частица не возникает/не исчезает рывком.
            const lr = p.age / p.maxLife;
            let fade = 1;
            if (lr < 0.15) fade = lr / 0.15;
            else if (lr > 0.75) fade = (1 - lr) / 0.25;
            ctx.globalAlpha = p.alpha * fade;
            const r = Math.max(0.5, p.r * scale);
            ctx.drawImage(sprite, sx - r, sy - r, r * 2, r * 2);
            // Биолюминесценция: частица в поле активной ноды вспыхивает её
            // цветом (аддитивно — это свет, а не подмена частицы).
            if (bio) {
                const light = bioLightAt(p.x, p.y);
                if (light) {
                    const ga = p.alpha * fade * light.i * 0.9;
                    if (ga > 0.02) {
                        const gs = ensureGlowSprite(light.color);
                        ctx.globalCompositeOperation = 'lighter';
                        ctx.globalAlpha = ga;
                        const gr = r * 2.4;
                        ctx.drawImage(gs, sx - gr, sy - gr, gr * 2, gr * 2);
                        ctx.globalCompositeOperation = 'source-over';
                    }
                }
            }
        }

        // ── Выбросы пузырей ────────────────────────────────────────────────────
        // Редко (пауза = bubbleGap + разброс 5–20 с) из-под нижней кромки
        // поднимается поток пузырьков; существующие всплывают (с ускорением),
        // покачиваются и растворяются. Цвет тот же, что у пыли, движение живее.
        if (state.nextBurstT <= 0) {
            // Первый выброс — через 8–16 с (заметить), дальше — редкие.
            state.nextBurstT = t + 8 + Math.random() * 8;
        }
        if (t >= state.nextBurstT) {
            spawnBubbleBurst(w, h);
            state.nextBurstT = t + state.bgBubbleGap + BURST_SPREAD_MIN
                + Math.random() * (BURST_SPREAD_MAX - BURST_SPREAD_MIN);
        }
        const bubbles = state.bgBubbles;
        // Спрайт пузырьков — один на кадр (кэш по цвету внутри), не на каждый
        // пузырёк: как у пыли (sprite выше).
        const bubbleSprite = ensureBubbleSprite(colors.dust);
        for (let i = bubbles.length - 1; i >= 0; i--) {
            const b = bubbles[i];
            b.age += dt;
            if (b.age < b.delay) continue;           // ещё не «родился»
            const life = b.age - b.delay;
            if (life >= b.maxLife ||
                b.y < top - 40 || b.x < left - 80 || b.x > right + 80) {
                bubbles.splice(i, 1);
                continue;
            }
            const wob = Math.sin(t * b.wobbleFreq + b.phase) * b.wobbleAmp;
            b.x += (b.drift + wob * 0.4) * dt;
            b.rise += b.accel * dt;   // разгон вверх (давление падает — объём растёт)
            b.y -= b.rise * dt;
            const bx = b.x * scale + state.ox;
            const by = b.y * scale + state.oy;
            if (bx < -10 || bx > w + 10 || by < -10 || by > h + 10) continue;
            const blr = life / b.maxLife;
            let bfade = 1;
            if (blr < 0.15) bfade = blr / 0.15;
            else if (blr > 0.75) bfade = (1 - blr) / 0.25;
            ctx.globalAlpha = b.alpha * bfade;
            const br = Math.max(0.5, b.r * scale);
            // Пузырьки рисуются отдельным спрайтом с бликом (не dust).
            ctx.drawImage(bubbleSprite, bx - br, by - br, br * 2, br * 2);
            // Биолюминесценция: пузырёк проплывает сквозь чужой ореол — на
            // секунду вспыхивает его цветом и гаснет (принимает свет).
            if (bio) {
                const light = bioLightAt(b.x, b.y);
                if (light) {
                    const ga = b.alpha * bfade * light.i * 0.9;
                    if (ga > 0.02) {
                        const gs = ensureGlowSprite(light.color);
                        ctx.globalCompositeOperation = 'lighter';
                        ctx.globalAlpha = ga;
                        const gr = br * 2.4;
                        ctx.drawImage(gs, bx - gr, by - gr, gr * 2, gr * 2);
                        ctx.globalCompositeOperation = 'source-over';
                    }
                }
            }
        }

        ctx.globalAlpha = 1;
    }

    // ── Расталкивание перекрывающихся нод (separation) ─────────────────────
    // Если две ноды перекрываются (наехали друг на друга при драге / спавне /
    // перерисовке), они мягко расходятся — чтобы не перекрывать друг друга.
    //
    // Позиционная релаксация (как в движках), БЕЗ скоростей и осцилляций:
    // каждый кадр пара сдвигается на ease-долю вектора разведения (MTV —
    // minimum translation vector по оси минимального проникновения), пока зазор
    // между нодами не станет >= SEP.margin. Сходится за ~10 кадров, дёргается
    // мало. Ноды «кинематичны», пока их тащит пользователь (drag/resize) — их
    // не толкаем, выталкиваем соседа; две свободные делят вытолк пополам.
    //
    // Для поиска пар — наивный O(N²) с ранним отсевом по осям: нод единицы-
    // десятки, грид тут только усложнил бы дедупликацию пар (в отличие от
    // пыли, где частиц сотни и грид оправдан).
    //
    // Жизненный цикл: sepEnsure() запускает rAF-цикл из мест, где может
    // возникнуть overlap (драг/ресайз, MutationObserver спавна/перерисовки).
    // Цикл гаснет сам, когда перекрываний не осталось, и сохраняет оверрайды.
    const SEP = {
        raf: null,
        margin: 10,    // зазор между краями нод после разведения, px
        ease: 0.3,     // доля вектора разведения за кадр (~60fps)
        // Порог «сошлись»: penetration меньше eps считаем разведением. Без
        // него зазор стремится к цели асимптотически (oy → 0, но не касается),
        // и цикл крутился бы до maxFrames, каждый кадр дёргая drawEdges.
        eps: 0.5,
        frames: 0,     // страховка от патологического бесконечного цикла
        maxFrames: 900,
    };

    function isKinematic(id) {
        return (state.dragging && state.dragging.id === id) ||
               (state.resizing && state.resizing.id === id);
    }

    // Сдвиг ноды + обновление оверрайда. В памяти (state.saved) — сразу, чтобы
    // applySaved при следующих перерисовках не вернул ноду обратно; в
    // localStorage — когда цикл погас (sepStep).
    function moveNodeSep(node, dx, dy) {
        markDustGridDirty();
        const p = pos(node);
        const x = p.x + dx;
        const y = p.y + dy;
        node.style.left = x + 'px';
        node.style.top = y + 'px';
        const id = node.dataset.agentId;
        const cur = state.saved[id] || {};
        state.saved[id] = { ...cur, x, y };
    }

    // Запустить цикл разведения, если он не работает. No-op, если расталкивание
    // выключено в настройках, цикл уже идёт, или канвы нет.
    function sepEnsure() {
        if (!state.sepEnabled) return;
        if (SEP.raf || !container || !container.isConnected) return;
        SEP.frames = 0;
        SEP.raf = requestAnimationFrame(sepStep);
    }

    function sepStep() {
        SEP.raf = null;
        const moved = sepTick();
        if (moved && SEP.frames < SEP.maxFrames) {
            SEP.frames++;
            SEP.raf = requestAnimationFrame(sepStep);
        } else if (SEP.frames > 0) {
            // Улеглись (или упёрлись в страховку) — сохраняем раскладку.
            saveSaved();
        }
    }

    // Один кадр разведения. Возвращает true, если были перекрывания (цикл
    // продолжается), false — если все ноды разошлись.
    function sepTick() {
        if (!container || !container.isConnected) return false;
        const nodeList = nodes();
        const n = nodeList.length;
        if (n < 2) return false;
        const rects = new Array(n);
        for (let i = 0; i < n; i++) rects[i] = rectOf(nodeList[i]);

        const ease = prefersReducedMotion() ? 1 : SEP.ease;
        let movedAny = false;
        for (let i = 0; i < n; i++) {
            for (let j = i + 1; j < n; j++) {
                const a = rects[i];
                const b = rects[j];
                const acx = a.x + a.w / 2, acy = a.y + a.h / 2;
                const bcx = b.x + b.w / 2, bcy = b.y + b.h / 2;
                // Penetration по осям (положительный = overlap с зазором margin)
                const ox = (a.w + b.w) / 2 + SEP.margin - Math.abs(acx - bcx);
                const oy = (a.h + b.h) / 2 + SEP.margin - Math.abs(acy - bcy);
                if (ox <= SEP.eps || oy <= SEP.eps) continue; // разошлись

                // MTV: двинуть i от j по оси минимального проникновения.
                let sax = 0, say = 0;
                if (ox < oy) sax = acx < bcx ? -ox : ox;
                else say = acy < bcy ? -oy : oy;

                const idI = nodeList[i].dataset.agentId;
                const idJ = nodeList[j].dataset.agentId;
                const kinI = isKinematic(idI);
                const kinJ = isKinematic(idJ);
                if (kinI && kinJ) continue; // обе под курсором — редкий случай

                // Распределить вытолк: кинематичная нода стоит, свободные
                // делят ease-долю вектора.
                let wi, wj;
                if (kinI) { wi = 0; wj = ease; }
                else if (kinJ) { wi = ease; wj = 0; }
                else { wi = ease / 2; wj = ease / 2; }

                moveNodeSep(nodeList[i], sax * wi, say * wi);
                rects[i].x += sax * wi;
                rects[i].y += say * wi;
                moveNodeSep(nodeList[j], -sax * wj, -say * wj);
                rects[j].x -= sax * wj;
                rects[j].y -= say * wj;
                movedAny = true;
            }
        }
        if (movedAny) drawEdges();
        return movedAny;
    }

    window.workspace = {
        init,
        // Пресет рёбер графа (CHAT_STYLE_EDGES волна 4): смена на ходу,
        // выбор переживает перезагрузку. Неизвестное имя — игнор.
        setEdgeStyle(name) {
            if (!EDGE_STYLES[name]) return;
            state.edgeStyle = name;
            try {
                localStorage.setItem(EDGE_STYLE_KEY, name);
            } catch {
                // localStorage недоступен — косметика не критична.
            }
            drawEdges();
        },
        getEdgeStyle() {
            return state.edgeStyle;
        },
        // Чтение сохранённого стиля прямо из localStorage — для страницы
        // настроек: state.edgeStyle наполняется лишь после workspace.init
        // (на канве), а здесь его ещё не было.
        getEdgeStyleSaved() {
            try {
                return localStorage.getItem(EDGE_STYLE_KEY);
            } catch {
                return null;
            }
        },
        // Стиль спавна нод (WORKSPACE_AESTHETICS волна 1): смена на ходу,
        // выбор переживает перезагрузку. Неизвестное имя — игнор.
        setSpawnStyle(name) {
            if (!Object.hasOwn(SPAWN_STYLES, name)) return;
            state.spawnStyle = name;
            try {
                localStorage.setItem(SPAWN_KEY, name);
            } catch {
                // localStorage недоступен — косметика не критична.
            }
        },
        getSpawnStyle() {
            return state.spawnStyle;
        },
        // Чтение сохранённого стиля прямо из localStorage — для страницы
        // настроек: state.spawnStyle наполняется лишь после workspace.init.
        getSpawnStyleSaved() {
            try {
                return localStorage.getItem(SPAWN_KEY);
            } catch {
                return null;
            }
        },
        // Анимации рождения/смерти нод (WORKSPACE_AESTHETICS волна 2): вкл/
        // выкл. Пишет localStorage; спавн/смерть нод действуют со следующего
        // события (текущие CSS-анимации не прерываем), а рёбра-щупальца
        // перерисовываются сразу (единый motion-флаг data-motion-off).
        setAnimEnabled(enabled) {
            state.animEnabled = !!enabled;
            // Единый motion-флаг: обновить data-motion-off канвы и перерисовать
            // рёбра (squirm: физика ↔ статика) — как при смене reduced-motion.
            // Без канвы (страница настроек) — no-op.
            if (container && container.isConnected) {
                applyMotionSettings();
                drawEdges();
            }
            try {
                localStorage.setItem(ANIM_KEY, state.animEnabled ? '1' : '0');
            } catch {
                // localStorage недоступен — косметика не критична.
            }
        },
        getAnimEnabled() {
            return state.animEnabled;
        },
        getAnimSaved() {
            try {
                return localStorage.getItem(ANIM_KEY);
            } catch {
                return null;
            }
        },
        // Экономный режим щупалец (Настройки → Производительность интерфейса):
        // кап ~30 fps физики squirm. Пишет localStorage; на канве действует со
        // следующего кадра (цикл читает state.squirmEco), без канвы — no-op.
        setSquirmEco(enabled) {
            state.squirmEco = !!enabled;
            try {
                localStorage.setItem(SQUIRM_ECO_KEY, state.squirmEco ? '1' : '0');
            } catch {
                // localStorage недоступен — косметика не критична.
            }
        },
        getSquirmEco() {
            return state.squirmEco;
        },
        // Чтение сохранённого режима прямо из localStorage — для страницы
        // настроек: state.squirmEco наполняется лишь после workspace.init.
        getSquirmEcoSaved() {
            try {
                return localStorage.getItem(SQUIRM_ECO_KEY);
            } catch {
                return null;
            }
        },
        // Фон канвы (Настройки → Пространство → Фон канвы). Принимает patch:
        // {style?, anchor?, dustCount?, gridMajor?} — что передали, то и
        // меняем. Пишет localStorage + применяет на ходу (applyBg — no-op без
        // канвы). Пыль живёт в координатах графа → для неё anchor принудительно
        // 'world' (чекбокс привязки в настройках для неё задизейблен).
        setBg(patch) {
            if (patch && typeof patch === 'object') {
                if (patch.style && Object.hasOwn(BG_STYLES, patch.style)) {
                    state.bgStyle = patch.style;
                }
                if (patch.anchor === 'screen' || patch.anchor === 'world') {
                    state.bgAnchor = patch.anchor;
                }
                if (typeof patch.dustCount === 'number' &&
                    isFinite(patch.dustCount)) {
                    state.bgDustCount = clampDustCount(patch.dustCount);
                }
                if (typeof patch.dustLife === 'number' &&
                    isFinite(patch.dustLife)) {
                    state.bgDustLife = clampDustLife(patch.dustLife);
                }
                if (typeof patch.gridMajor === 'boolean') {
                    state.bgGridMajor = patch.gridMajor;
                }
                // BIOLUMINESCENCE (настройки шлют все поля сразу — мерджим).
                if (typeof patch.bio === 'boolean') state.bgBio = patch.bio;
                if (typeof patch.bioHalo === 'boolean') state.bgBioHalo = patch.bioHalo;
                if (patch.bioColorMode === 'accent' || patch.bioColorMode === 'custom') {
                    state.bgBioColorMode = patch.bioColorMode;
                }
                if (typeof patch.bioColor === 'string' &&
                    /^#[0-9a-f]{6}$/i.test(patch.bioColor)) {
                    state.bgBioColor = patch.bioColor;
                }
                if (typeof patch.bubbleGap === 'number' &&
                    isFinite(patch.bubbleGap)) {
                    state.bgBubbleGap = clampBubbleGap(patch.bubbleGap);
                }
            }
            if (state.bgStyle === 'dust') state.bgAnchor = 'world';
            try {
                localStorage.setItem(BG_KEY, JSON.stringify({
                    style: state.bgStyle,
                    anchor: state.bgAnchor,
                    dustCount: state.bgDustCount,
                    dustLife: state.bgDustLife,
                    gridMajor: state.bgGridMajor,
                    bio: state.bgBio,
                    bioHalo: state.bgBioHalo,
                    bioColorMode: state.bgBioColorMode,
                    bioColor: state.bgBioColor,
                    bubbleGap: state.bgBubbleGap,
                }));
            } catch {
                // localStorage недоступен — косметика не критична.
            }
            applyBg();
        },
        getBg() {
            return {
                style: state.bgStyle,
                anchor: state.bgAnchor,
                dustCount: state.bgDustCount,
                dustLife: state.bgDustLife,
                gridMajor: state.bgGridMajor,
                bio: state.bgBio,
                bioHalo: state.bgBioHalo,
                bioColorMode: state.bgBioColorMode,
                bioColor: state.bgBioColor,
                bubbleGap: state.bgBubbleGap,
            };
        },
        getBgSaved() {
            try {
                return localStorage.getItem(BG_KEY);
            } catch {
                return null;
            }
        },
        // Расталкивание нод (Настройки → Пространство): вкл/выкл. Пишет
        // localStorage; при выключении гасит уже запущенный цикл и сохраняет
        // текущие позиции (ноды уже разведены — не теряем это).
        setNodeSep(enabled) {
            state.sepEnabled = !!enabled;
            try {
                localStorage.setItem(SEP_KEY, state.sepEnabled ? '1' : '0');
            } catch {
                // localStorage недоступен — косметика не критична.
            }
            if (!state.sepEnabled && SEP.raf) {
                cancelAnimationFrame(SEP.raf);
                SEP.raf = null;
                saveSaved();
            }
        },
        getNodeSepSaved() {
            try {
                return localStorage.getItem(SEP_KEY);
            } catch {
                return null;
            }
        },
        // «Навести порядок»: тидай по фактическим размерам нод (computeTidyPositions),
        // плавный переезд, авто-вписка, тост «Отменить» — прошлая раскладка
        // снапшотится в PREV_KEY и не теряется.
        resetLayout() {
            if (!container) return;
            try {
                localStorage.setItem(PREV_KEY, JSON.stringify(state.saved));
            } catch {
                // localStorage недоступен — откат не сохраним, не критично.
            }
            moveNodes(computeTidyPositions(), fitView);
            showToast('Раскладка перестроена по фактическим размерам нод',
                'Отменить', restoreLayoutSnapshot);
        },
        // Откат раскладки к снапшоту (тост «Отменить» после resetLayout).
        restoreLayout() {
            restoreLayoutSnapshot();
        },
        // Залипание скролла нод к концу: force — принудительно (первая
        // отрисовка/отправка), иначе — только если пользователь у конца.
        // Замок (🔒/🔓, ключ shoggoth.chat.lock.<agentId> — общий со страницей
        // чата агента): открыт — ноду на новые сообщения не тянем. force
        // замок игнорирует — та же семантика, что на странице чата: отправка
        // всегда открывает конец чата.
        pinBodies(force) {
            if (!world) return;
            world.querySelectorAll('.ws-node-body').forEach(el => {
                const node = el.closest('.ws-node');
                if (!force && !isChatLocked(node ? node.dataset.agentId : null)) return;
                if (force || el.scrollHeight - el.scrollTop - el.clientHeight < 40) {
                    el.scrollTop = el.scrollHeight;
                }
            });
        },
        fit() {
            fitView();
        },
        // Привязка открытых панелей «приоритеты» к фактическим позициям
        // нод — после рендера Blazor (AutoX/AutoY — только дефолт, JS мог
        // переопределить из сохранённой раскладки).
        syncPrioritiesPanels() {
            syncPrioritiesPanels();
        },
        // TEAM_SETUP волна 2: id ноды под точкой вьюпорта (clientX/clientY)
        // или null. Нужно drop-обработчику, чтобы понять — бросили на ноду
        // (ребёнок) или в пустое место (корень). Учитывает pan/zoom (визуально).
        nodeAtPoint(clientX, clientY) {
            const el = document.elementFromPoint(clientX, clientY);
            const node = el && el.closest ? el.closest('.ws-node') : null;
            return node && node.dataset.agentId ? node.dataset.agentId : null;
        },
    };
})();

// Виртуализация нод канвы (волна C): тело ноды монтируется/размонтируется по
// видимости — на большом канвасе DOM и рендер-стоимость пропорциональны видимым
// нодам, а не всем. Оболочка (.ws-node) остаётся всегда (раскладка + рёбра
// workspace.js), у агента композер и его очередь загрузок живут в AgentBody
// мимо этого флага. Монтируем сразу (при зуме граница пересекает ноду несколько
// раз за жест — выгрузка уже видимого тела откладывается на 400 мс, чтобы быстрый
// пан не дёргал mount/unmount). rootMargin 160 px — запас, чтобы Blazor успел
// прислать тело до появления ноды в окне. Координаты после pan/zoom учитывает
// браузер (transform на .ws-world).
window.observeWorkspaceNode = function (node, owner) {
    if (!node?.isConnected) return { disconnect() {} };
    let timer;
    let visible = false;
    function setVisible(next) {
        if (!node.isConnected || visible === next) return;
        visible = next;
        owner.invokeMethodAsync('SetVisible', next)
            .catch(error => { if (node.isConnected) console.warn(error); });
    }
    const observer = new IntersectionObserver(entries => {
        clearTimeout(timer);
        if (entries.at(-1).isIntersecting) setVisible(true);
        else if (visible) timer = setTimeout(() => setVisible(false), 400);
    }, { root: node.closest('.ws-canvas'), rootMargin: '160px' });
    observer.observe(node);
    return {
        disconnect() {
            clearTimeout(timer);
            observer.disconnect();
        }
    };
};
