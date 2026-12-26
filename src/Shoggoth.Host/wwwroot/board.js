// KANBAN_VISIBILITY волна 4: «оживление» горошин в аквариуме ноды-доски.
//
// Разделение ответственности:
//   - Blazor (BoardNode.razor) владеет ПОЗИЦИЕЙ горошины: left/top = домашний
//     слот сетки; CSS-переход по left/top = ДРЕЙФ при смене статуса.
//   - этот скрипт добавляет ПЛАВАНИЕ: смещение через transform (независимое
//     свойство — не конфликтует с дрейфом по left/top).
//
// Плавание индивидуальное: фаза/частоты/амплитуда — стабильный хэш от id задачи,
// поэтому у каждого кружка свой ритм и он не «прыгает» при ре-рендере Blazor.
//
// <board-pea-layer> — кастомный элемент с жизненным циклом: rAF-цикл и наблюдатели
// живут, пока доска в DOM (connected/disconnected — в т.ч. при навигации и
// виртуализации ноды за экран). Ссылки на горошины кэшируются (перепрос — только
// при смене состава). IntersectionObserver гасит цикл, когда доска вне экрана, и
// вешает data-still (CSS-пульс Бездны/пузырьки/каустика стоят — композитор не
// тратит кадры на невидимое). Настройки движения читаются с канвы (data-motion-off
// ставит workspace.js applyMotionSettings) — больше никакого поллинга
// localStorage/matchMedia на каждый кадр.
//
// Движение — лиссажу: разные частоты по X и Y дают плавную петлю без повторения.
// Споры — дыхание через scale (transform, дёшево; БЕЗ морфинга border-radius —
// это paint-нагрузка на плотной доске). Пульс Бездны — CSS-keyframes (compositor).
(function () {
    'use strict';

    // FNV-1a — детерминированный хэш (тот же принцип, что StableHash в C#):
    // параметры плавания должны быть стабильны между кадрами и перезагрузками.
    function hash(s) {
        let h = 2166136261;
        for (let i = 0; i < s.length; i++) {
            h ^= s.charCodeAt(i);
            h = Math.imul(h, 16777619);
        }
        return h >>> 0;
    }

    function paramsFor(id) {
        const h = hash(id);
        // Беззнаковые сдвиги (>>>): h — unsigned 32 бит, обычный >> для
        // h >= 2^31 давал отрицательные значения, и % уводил амплитуду ниже
        // 3 px, частоту — ниже заявленной. С >>> все диапазоны держатся.
        return {
            ampX: 3 + (h % 3),                     // 3–5 px
            ampY: 3 + ((h >>> 2) % 3),            // 3–5 px
            freqX: 0.5 + ((h >>> 4) % 6) * 0.1,   // 0.5–1.0 rad/s (период ~6–12 с)
            freqY: 0.6 + ((h >>> 7) % 6) * 0.1,   // 0.6–1.1 rad/s (иначе — лиссажу)
            phaseX: (h % 628) / 100,              // 0–2π
            phaseY: ((h >>> 9) % 628) / 100,      // 0–2π
        };
    }

    // Плавание по стилю. Параметры — из paramsFor (стабильны от id), стиль
    // только перевешивает амплитуды/частоты и форму движения.
    function motionFor(style, p, time) {
        let ox, oy;
        let scale = '';
        switch (style) {
            case 'aquarium':
                // Покачивание на поверхности: мало по X, заметно по Y,
                // медленный второй гармоник — «нырки» под воду.
                ox = p.ampX * 0.6 * Math.sin(time * p.freqX * 0.8 + p.phaseX);
                oy = (p.ampY * 1.3 + 1) * Math.sin(time * p.freqY * 0.7 + p.phaseY)
                    + 1.2 * Math.sin(time * 0.23 + p.phaseX);
                break;
            case 'abyss':
                // Медленный подъём планктона: низкие частоты, дрейф вверх-вниз.
                ox = p.ampX * 0.7 * Math.sin(time * 0.3 + p.phaseX);
                oy = p.ampY * 0.8 * Math.sin(time * 0.4 + p.phaseY)
                    + 2 * Math.sin(time * 0.22 + p.phaseX);
                break;
            default: // classic — исходный лиссажу
                ox = p.ampX * Math.sin(time * p.freqX + p.phaseX);
                oy = p.ampY * Math.sin(time * p.freqY + p.phaseY);
                if (style === 'spores') {
                    // Squash & stretch: масштаб по X и Y в противофазе (эллипс
                    // «дышит»), медленный дрейф. Только transform — дёшево.
                    ox *= 0.8; oy *= 0.8;
                    const s = 0.13 * Math.sin(time * 1.15 + p.phaseY);
                    scale = ' scale(' + (1 + s).toFixed(3) + ',' + (1 - s).toFixed(3) + ')';
                }
                break;
        }
        return 'translate(' + ox.toFixed(2) + 'px,' + oy.toFixed(2) + 'px)' + scale;
    }

    // Интервал обновления горошин: дрейф медленный (лиссажу, период 6–12 с,
    // амплитуда 3–5 px) — между кадрами точка проходит доли пикселя, 64 мс
    // (~15 Гц) достаточно для плавности и вчетверо дешевле каждого rAF-кадра.
    const MIN_FRAME_MS = 64;

    if (!customElements.get('board-pea-layer')) {
        customElements.define('board-pea-layer', class extends HTMLElement {
            connectedCallback() {
                const board = this.closest('.board-aquarium');
                const canvas = this.closest('.ws-canvas');
                if (!board || !canvas) return;
                this.board = board;
                this.canvas = canvas;
                this.visible = false;
                this.peas = [];
                this.lastDraw = 0;
                this.frame = null;

                const tick = (now) => {
                    this.frame = requestAnimationFrame(tick);
                    if (now - this.lastDraw < MIN_FRAME_MS) return;
                    this.lastDraw = now;
                    const style = this.board.dataset.boardStyle || 'classic';
                    const time = now / 1000;
                    for (const pea of this.peas) {
                        pea.el.style.transform = motionFor(style, pea.params, time);
                    }
                };

                const refresh = (changes) => {
                    if (this.frame !== null) {
                        cancelAnimationFrame(this.frame);
                        this.frame = null;
                    }
                    const motionOff = this.canvas.hasAttribute('data-motion-off');
                    // data-still: гасит CSS-анимации (пульс Бездны, пузырьки,
                    // каустика) за экраном и при выключенных движениях.
                    this.board.toggleAttribute('data-still', motionOff || !this.visible);
                    // Состав горошин меняется редко (Blazor-перерисовка ноды) —
                    // перекэшируем ссылки только при childList-мутации.
                    if (!this.peas.length || (changes && changes.some(c => c.type === 'childList'))) {
                        this.peas = Array.from(
                            this.querySelectorAll('.board-pea[data-task-id]'),
                            el => ({ el, params: paramsFor(el.dataset.taskId) }));
                    }
                    // Движения выключены — сбрасываем transform (горошины стоят).
                    if (motionOff) {
                        for (const pea of this.peas) pea.el.style.transform = '';
                    }
                    if (this.visible && !motionOff && this.peas.length) {
                        this.frame = requestAnimationFrame(tick);
                    }
                };

                // style меняется каждый кадр — нас интересуют только состав,
                // пресет и настройки движения.
                this.changes = new MutationObserver(refresh);
                this.changes.observe(this, { childList: true });
                this.changes.observe(this.board, { attributeFilter: ['data-board-style'] });
                this.changes.observe(this.canvas, { attributeFilter: ['data-motion-off'] });
                this.visibility = new IntersectionObserver(entries => {
                    this.visible = entries.at(-1).isIntersecting;
                    refresh();
                });
                this.visibility.observe(this.board);
                refresh();
            }

            disconnectedCallback() {
                if (this.frame) cancelAnimationFrame(this.frame);
                if (this.changes) this.changes.disconnect();
                if (this.visibility) this.visibility.disconnect();
            }
        });
    }
})();
