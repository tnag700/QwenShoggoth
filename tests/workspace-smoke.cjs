// Дымовой прогон канвы /workspace после декомпозиции (WORKSPACE_DECOMPOSE).
// Запуск: dotnet publish src/Shoggoth.Host -c Release -o <dir> &&
//   node tests/workspace-smoke.cjs <dir>/Shoggoth.Host.dll
// CHROME_BIN — chrome-headless-shell.exe (по умолчанию ищется в
// ms-playwright, версия берётся из окружения, не захардкожена).
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const {spawn} = require('node:child_process')

if (!process.argv[2]) {
  console.error('usage: node tests/workspace-smoke.cjs <dir>/Shoggoth.Host.dll')
  process.exit(2)
}

const dll = path.resolve(process.argv[2])
const playwrightDir = path.join(process.env.LOCALAPPDATA ?? '', 'ms-playwright')
const chromePath = process.env.CHROME_BIN ||
  (fs.existsSync(playwrightDir)
    ? fs.readdirSync(playwrightDir)
        .filter(d => d.startsWith('chromium_headless_shell-'))
        .map(d => path.join(playwrightDir, d,
          'chrome-headless-shell-win64', 'chrome-headless-shell.exe'))
        .find(p => fs.existsSync(p))
    : undefined)
assert(fs.existsSync(dll), 'dll not found: ' + dll)
assert(chromePath && fs.existsSync(chromePath), 'chrome-headless-shell not found')

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'qs-workspace-smoke-'))
const dataDir = path.join(root, 'data')
const configDir = path.join(root, 'config')
fs.mkdirSync(dataDir, {recursive: true})
fs.mkdirSync(configDir, {recursive: true})
// В стенде только локальный адрес-заглушка. Разрешаем отправку без ручного выбора.
fs.writeFileSync(path.join(configDir, 'server-preference.json'), JSON.stringify({allowAutoSelection: true}))
// Виджет приоритетов выключен по дефолту — включаем для smoke.
fs.writeFileSync(path.join(configDir, 'toolbar.json'), JSON.stringify({widgets: [
  {surface: 'workspace-node', id: 'priorities', side: 'right', visible: true, order: 1},
]}))

let host = startHost()
function startHost() {
  const child = spawn('dotnet', [dll, '--urls', 'http://127.0.0.1:0',
    '--Shoggoth:RepoRoot', root, '--Shoggoth:DataDirectory', dataDir,
    '--Shoggoth:ConfigDirectory', configDir,
    '--Shoggoth:ServerUrl', 'http://127.0.0.1:1/v1'],
    {cwd: path.dirname(dll), windowsHide: true, env: {...process.env, ASPNETCORE_ENVIRONMENT: 'Production'}})
  child.stdout.on('data', chunk => {
    origin ??= String(chunk).match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1]
  })
  return child
}
const chrome = spawn(chromePath, ['--no-first-run', '--disable-gpu', '--remote-debugging-port=0',
  '--user-data-dir=' + path.join(root, 'profile'), 'about:blank'], {windowsHide: true})

let origin, port, socket, requestId = 0
const waiting = new Map()
const delay = ms => new Promise(resolve => setTimeout(resolve, ms))
chrome.stderr.on('data', chunk => {
  port ??= String(chunk).match(/DevTools listening on ws:\/\/127\.0\.0\.1:(\d+)/)?.[1]
})

async function until(predicate, label) {
  for (let i = 0; i < 150; i++) {
    if (await predicate()) return
    await delay(100)
  }
  throw Error('Timeout waiting for ' + label)
}

function send(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = ++requestId
    waiting.set(id, {resolve, reject})
    socket.send(JSON.stringify({id, method, params}))
  })
}

async function run(expression) {
  const response = await send('Runtime.evaluate', {expression, returnByValue: true})
  if (response.exceptionDetails) throw Error(response.exceptionDetails.exception.description)
  return response.result.value
}

async function api(url, body) {
  const res = await fetch(origin + url, body === undefined ? {} : {
    method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)
  })
  assert(res.ok, url + ' HTTP ' + res.status)
  return res.json()
}

async function check() {
  await until(() => origin && port, 'host and browser')
  assert.equal((await api('/health')).dataDirectory, dataDir)
  const [page] = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json()
  socket = new WebSocket(page.webSocketDebuggerUrl)
  socket.onmessage = ({data}) => {
    const msg = JSON.parse(data)
    if (!waiting.has(msg.id)) return
    const {resolve, reject} = waiting.get(msg.id)
    waiting.delete(msg.id)
    if (msg.error) reject(Error(msg.error.message))
    else resolve(msg.result)
  }
  await new Promise(resolve => { socket.onopen = resolve })

  await send('Page.navigate', {url: origin + '/workspace'})
  await until(() => run(`!!window.workspace && document.querySelector('.ws-world')?.style.transform
    && document.querySelector('.ws-node[data-agent-id]')`), 'interactive workspace')
  // Каждая нода — ровно один элемент: специальные ноды (__files/__board/
  // todo-*/browser-*) не должны падать в AgentNode-ветку (регрессия else).
  const ids = await run(`[...document.querySelectorAll('.ws-node[data-agent-id]')].map(n => n.dataset.agentId)`)
  assert.deepEqual(ids, [...new Set(ids)], 'duplicate .ws-node elements: ' + JSON.stringify(ids))

  // Пресеты канвы: window.workspace API + localStorage.
  await run(`window.workspace.setEdgeStyle('squirm')`)
  assert.equal(await run('window.workspace.getEdgeStyle()'), 'squirm')
  assert.equal(await run("localStorage.getItem('shoggoth.workspace-edge-style-v1')"), 'squirm')
  await run(`window.workspace.setSpawnStyle('spiral')`)
  assert.equal(await run('window.workspace.getSpawnStyle()'), 'spiral')
  await run('window.workspace.setAnimEnabled(false)')
  assert.equal(await run('window.workspace.getAnimEnabled()'), false)
  await run('window.workspace.setSquirmEco(true)')
  assert.equal(await run('window.workspace.getSquirmEco()'), true)
  await run('window.workspace.setBg({dustCount: 42})')
  assert.equal(await run('window.workspace.getBg().dustCount'), 42)
  await run('window.workspace.setNodeSep(false)')
  assert.equal(await run("window.workspace.getNodeSepSaved()"), '0')

  // Композер ноды: атрибуты контракта scroll.js (pasteAgent). Драфт персистит
  // C#-сторона (AgentDraftStore) — его выживание после F5 проверяет ниже, в
  // цикле маршрутов; здесь достаточно контракта атрибутов и ввода для аплоада.
  const nodeId = await run("document.querySelector('.ws-node[data-agent-id]:not(.ws-node-files)').dataset.agentId")
  const composer = `document.querySelector('.ws-node[data-agent-id="${nodeId}"] textarea[data-autogrow]')`
  await until(() => run(`!!${composer}`), 'node composer')
  assert.equal(await run(`${composer}.dataset.pasteAgent`), nodeId)
  await run(`${composer}.focus()`)
  await send('Input.insertText', {text: 'привет'})

  // Пока HTTP-ответ задержан, Enter не должен отправить текст отдельно.
  // После сворачивания и раскрытия ноды файл остаётся у того же агента.
  const node = `document.querySelector('.ws-node[data-agent-id="${nodeId}"]')`
  const sendButton = `${node}.querySelector('.ws-node-footer .btn-primary')`
  const chip = `${node}.querySelector('.attach-chip')`
  const collapse = `${node}.querySelector('[title="свернуть/развернуть"]')`
  await run(`{
    const original = window.fetch
    window.fetch = async (...args) => {
      const response = await original(...args)
      if (!response.url.endsWith('/attachments')) return response
      window.fetch = original
      return new Promise(resolve => window.finishUpload = () => resolve(response))
    }
    const clipboardData = new DataTransfer()
    clipboardData.items.add(new File(['test'], 'sample.txt', {type:'text/plain'}))
    ${composer}.dispatchEvent(new ClipboardEvent('paste', {clipboardData, bubbles:true}))
  }`)
  await until(() => run(`!!window.finishUpload && ${sendButton}.disabled`), 'upload started')
  await run(`${composer}.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}))`)
  await run(`${collapse}.click()`)
  await until(() => run(`${node}.classList.contains('collapsed')`), 'collapse during upload')
  await run('window.finishUpload()')
  await until(() => run(`${chip}?.textContent.includes('sample.txt') && !${sendButton}.disabled`), 'paste completed')
  assert.equal(await run(`${chip}.getClientRects().length`), 0)
  await run(`${collapse}.click()`)
  await until(() => run(`${chip}?.getClientRects().length > 0`), 'attached file after expand')
  assert.equal(await run(`${composer}.value`), 'привет')

  // Панель приоритетов: кнопка в шапке ноды → панель с data-priorities-for.
  await run(`document.querySelector('.ws-node[data-agent-id="${nodeId}"] [aria-label="Приоритеты агента"]').click()`)
  await until(() => run(`!!document.querySelector('.ws-priorities-panel')`), 'priorities panel')
  assert.equal(await run("document.querySelector('.ws-priorities-panel').dataset.prioritiesFor"), nodeId)

  // fit/resetLayout вызываются без исключений.
  await run('window.workspace.fit()')
  await run('window.workspace.resetLayout()')
  await delay(300)

  // Спавн через API → нода появляется на канве.
  const worker = await api('/api/agents', {name: 'Smoke worker', profileId: 'worker', persistent: true})
  await until(() => run(`!!document.querySelector('.ws-node[data-agent-id="${worker.id}"]')`), 'spawned node')

  // Серия input до первого ответа Blazor не должна сдвигать курсор (#102);
  // затем F5 — черновик должен выжить целиком (#129: дебаунс сохраняет
  // ПОСЛЕДНЕЕ значение, а не первое в окне, и единственных писателем стал C#).
  for (const route of ['/agents', '/agents/' + worker.id + '/chat', '/workspace']) {
    await send('Page.navigate', {url: origin + route})
    const fullChat = route.endsWith('/chat')
    const field = `document.querySelector('textarea[data-paste-agent="${worker.id}"]')`
    await until(() => run(`!!${field}`), 'composer ' + route)
    // После загрузки страницы композер перерисовывается пару раз (подгрузка
    // пинов / hub-события) и textarea ЗАМЕНЯЕТСЯ новым элементом. Ждём, пока
    // элемент перестанет заменяться — иначе ввод уйдёт в старый элемент и
    // потеряется, и курсор-проверка (#102) упадёт не по своей причине.
    // Элемент может и вовсе исчезнуть на перерисовке — ?. и guard, чтобы
    // ждать, а не падать с «Cannot read properties of null».
    await run(`{ const el = ${field}; if (el) el.dataset.stable = '1'; }`)
    for (let stable = 0, i = 0; i < 40 && stable < 2; i++) {
      await delay(200)
      if (await run(`${field}?.dataset.stable === '1'`)) stable++
      else { stable = 0; await run(`{ const el = ${field}; if (el) el.dataset.stable = '1'; }`) }
    }
    await run(`{
      const el = ${field}
      el.focus()
      for (el.value of ['dt', 'drt', 'drat', 'draft']) el.dispatchEvent(new Event('input', {bubbles:true}))
      el.setSelectionRange(4, 4)
    }`)
    // Circuit может быть не готов к первому клику (клик теряется — Blazor Server
    // ещё не принял обработчики). Кликаем и ждём меню; не открылось — кликаем
    // снова. Пауза внутри попытки больше round-trip, поэтому не схемим двойной toggle.
    let menuOpen = false
    for (let i = 0; i < 10 && !menuOpen; i++) {
      await run("document.querySelector('.project-switcher > button').click()")
      for (let j = 0; j < 10 && !menuOpen; j++) {
        await delay(120)
        menuOpen = await run("!!document.querySelector('.project-menu')")
      }
    }
    assert.ok(menuOpen, 'project menu ' + route)
    assert.equal(await run(`${field}.selectionStart`), 4, 'Caret moved ' + route)
    await run("document.querySelector('.project-switcher > button').click()")
    await until(() => run("!document.querySelector('.project-menu')"), 'menu closed ' + route)
    // Полный чат: только курсор (там leading-edge троттл и сервер-драфт, F5 вне
    // рамок #129). Карточки — проверка выживания драфта после перезагрузки.
    if (fullChat) continue
    await delay(3000) // дебаунс 2 с + запас на circuit
    await send('Page.navigate', {url: origin + route})
    await until(() => run(`${field}?.value === 'draft'`), 'draft after F5 ' + route)
    if (route === '/workspace') {
      // Отправленный черновик остаётся пустым: отправка → очистка → F5 → пусто.
      await run(`${field}.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}))`)
      await until(() => run(`${field}.value === ''`), 'sent draft')
      await delay(3000)
      await send('Page.navigate', {url: origin + route})
      await until(() => run(`!!${field}`), 'composer after send F5')
      assert.equal(await run(`${field}.value`), '', 'Sent draft restored ' + route)
    }
  }

  // Длинная история и одна карточка: окно истории (оба направления, якорь) и
  // нода-доска (data-still, стили, тумблер анимаций). Хост перезапускается с
  // записанными history.jsonl и карточкой — тесту нужны длинный разговор и
  // доска, а через API быстро 60 сообщений неwrite.
  await send('Page.navigate', {url: 'about:blank'})
  const stopped = new Promise(resolve => host.once('exit', resolve))
  host.kill()
  await stopped
  const lines = Array.from({length: 60}, (_, i) => JSON.stringify({
    Id: i + 1, Role: i % 2 ? 'assistant' : 'user',
    Content: 'Строка ' + i + ('\n\nЕщё абзац.').repeat(i % 5),
    Timestamp: new Date().toISOString(), ToolCalls: []
  }))
  const file = path.join(dataDir, 'projects', 'default', 'agents', worker.id, 'history.jsonl')
  fs.writeFileSync(file, lines.join('\n') + '\n')
  const card = path.join(dataDir, 'projects', 'default', 'board-v2', 'cards', '1')
  fs.mkdirSync(path.join(card, 'versions'), {recursive: true})
  const created = new Date().toISOString()
  fs.writeFileSync(path.join(card, 'card.json'), JSON.stringify({
    Id: 1, Title: 'Smoke', CreatedAt: created, CreatedBy: 'human', Revision: 1,
    ActiveDescription: 'v1.json', Status: 'review'
  }))
  fs.writeFileSync(path.join(card, 'versions', 'v1.json'), JSON.stringify({
    Content: 'Smoke', CreatedAt: created, Source: 'original', Author: 'human'
  }))
  origin = null
  host = startHost()
  await until(() => origin, 'restart with history')
  // После перезапуска порт другой — задаём настройки на новом origin до загрузки.
  await send('Page.enable')
  await send('Page.addScriptToEvaluateOnNewDocument', {source:
    `localStorage.setItem('shoggoth.ui-prefs-v1', JSON.stringify({BoardStyle: 'abyss', IgnoreReducedMotion: true}))`})
  for (const route of ['/workspace', '/agents/' + worker.id + '/chat']) {
    await send('Page.navigate', {url: origin + route})
    const canvas = route === '/workspace'
    const node = `document.querySelector('.ws-node[data-agent-id="${worker.id}"]')`
    if (canvas) {
      await until(() => run("!!document.querySelector('.ws-world')?.style.transform"), 'canvas')
      await run('workspace.fit()')
    }
    const log = canvas ? node + ".querySelector('.ws-node-body')" : "document.querySelector('.chat-log')"
    await until(() => run(`${log}?.querySelectorAll('.chat-message').length === 20`), '20 messages ' + route)
    // При подключении circuit Blazor заменяет элементы пререндера.
    await until(() => run(`chatPin._states.get(${log}?.id)?.el === ${log} && ${log}.scrollTop > 0`), 'interactive log ' + route)
    await delay(250) // Первая прокрутка до конца проходит в несколько rAF.
    await run(`window.logEl = ${log}; window.historyEl = logEl.querySelector('.chat-history')`)
    assert.equal(await run('historyEl.firstElementChild.dataset.message'), '41')
    await run(`{
      window.anchor = historyEl.children[1]
      logEl.scrollTop = historyEl.firstElementChild.offsetTop + 40
      window.offset = anchor.offsetTop - logEl.scrollTop
    }`)
    await until(() => run('Number(historyEl.dataset.start) < 40'), 'prepend ' + route)
    assert.ok(await run('anchor.isConnected && Math.abs(anchor.offsetTop - logEl.scrollTop - offset) <= 1'), 'anchor ' + route)
    await run('logEl.scrollTop = 0')
    await until(() => run('historyEl.firstElementChild.dataset.message === "1"'), 'first message')
    assert.equal(await run('historyEl.children.length'), 20)
    assert.equal(await run("!!logEl.parentElement.querySelector('.chat-pin-pill')"), false)
    await run('logEl.scrollTop = logEl.scrollHeight')
    await until(() => run('historyEl.lastElementChild.dataset.message === "60"'), 'back to tail')
    if (canvas) {
      // Краткий уход за экран останавливает движение, но сохраняет DOM.
      // Пульс Бездны — CSS-keyframes (compositor), а не инлайн-opacity.
      await until(() => run("getComputedStyle(document.querySelector('.style-abyss .board-pea')).animationName.includes('board-abyss-pulse')"), 'abyss pulse')
      await run(`window.pea = document.querySelector('.board-pea')
        window.board = pea.closest('.ws-node-board')
        window.boardLeft = board.style.left
        board.style.left = '50000px'`)
      await until(() => run("!!pea.closest('[data-still]')"), 'pause outside canvas')
      await run('board.style.left = boardLeft')
      await delay(550)
      assert.ok(await run("pea.isConnected && !pea.closest('[data-still]')"), 'same card after short pan')
      await run('workspace.setAnimEnabled(false)')
      await until(() => run(`!pea.style.transform &&
        getComputedStyle(pea, '::after').animationName === 'none'`), 'still board')
      await run('workspace.setAnimEnabled(true)')
      await until(() => run('!!pea.style.transform'), 'resume board')
      // Меняем пресет на той же ссылке. Интервал записей в DOM — по часам кадра.
      for (const style of ['spores', 'classic', 'aquarium']) {
        await run(`{
          const tank = pea.closest('.board-aquarium')
          tank.classList.replace('style-' + tank.dataset.boardStyle, 'style-${style}')
          tank.dataset.boardStyle = '${style}'
          window.draws = []
          let previous = pea.style.transform
          window.watchPea = new MutationObserver(() => {
            if (previous === pea.style.transform) return
            previous = pea.style.transform
            draws.push(document.timeline.currentTime)
          })
          watchPea.observe(pea, {attributeFilter: ['style']})
        }`)
        await until(() => run('draws.length >= 4'), style + ' movement')
        await run('watchPea.disconnect()')
        assert.ok(await run('draws.every((t, i) => !i || t - draws[i - 1] >= 63)'), style + ' draw interval')
        assert.equal(await run('pea.style.opacity'), '')
        if (style === 'spores') {
          // Дыхание — transform scale. Морфинга border-radius НЕТ (paint-
          // нагрузка на плотной доске) — радиус постоянен, инлайн не ставится.
          assert.ok(await run("pea.style.transform.includes('scale(')"), 'spore breathing')
          assert.equal(await run('pea.style.borderRadius'), '')
          await run('workspace.setAnimEnabled(false)')
          await until(() => run('!pea.style.transform'), 'still spores')
          await run('workspace.setAnimEnabled(true)')
          await until(() => run('!!pea.style.transform'), 'resume spores')
        } else {
          assert.equal(await run('pea.style.borderRadius'), '')
          assert.ok(await run("!pea.style.transform.includes('scale(')"), style + ' without spore breathing')
        }
      }
      assert.equal(await run('pea.pathname'), '/tasks/1')
      await run('logEl.scrollTop = 0')
      await until(() => run('historyEl.dataset.start === "0"'), 'first page before pan')
      await run(`window.composer = ${node}.querySelector('textarea'); ${node}.style.left = '50000px'`)
      await until(() => run('!historyEl.isConnected'), 'offscreen history released')
      assert.ok(await run('composer.isConnected'), 'composer kept')
      await run(`${node}.style.left = '0px'`)
      await until(() => run("logEl.querySelector('.chat-history')?.dataset.start === '0'"), 'first page after pan')
    }
  }
}

check().catch(error => {
  console.error(error)
  process.exitCode = 1
}).finally(() => {
  socket?.close()
  chrome.kill()
  host.kill()
})
