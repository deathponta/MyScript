import { expect, test } from 'claude-code/testing'

const BAND = {
  plugin: 'compact-band',
  component: 'AbovePrompt',
  props: {
    hasSurvey: false,
    isCollapsed: false,
    isWorking: false,
    maxRows: 2,
    bodyColumns: 40,
    scroll: { offset: 0, bodyRows: 2 },
    view: {},
  },
} as const

// モデルの window は 100 万、圧縮用の窓は 20 万。percent は後者で割った値だ。
const usage = (percent: number, threshold?: number) => () => ({
  value: {
    startedAt: 0,
    context: {
      window: 1000000,
      tokens: percent * 2000,
      percent: Math.round(percent / 5),
      breakdown: {
        categories: [],
        totalTokens: percent * 2000,
        maxTokens: 200000,
        rawMaxTokens: 200000,
        autocompactSource: 'settings' as const,
        percentage: percent,
        gridRows: [],
        model: 'test',
        memoryFiles: [],
        mcpTools: [],
        agents: [],
        ...(threshold === undefined ? {} : { autoCompactThreshold: threshold }),
        isAutoCompactEnabled: threshold !== undefined,
        apiUsage: null,
      },
    },
    rateLimits: [],
  },
})

const usageUnmeasured = () => () => ({
  value: {
    startedAt: 0,
    context: { window: 200000 },
    rateLimits: [],
  },
})

const LABELS = ['[none]', '実装', 'デバッグ', 'レビュー']

test('the row prints the fill and holds a Compact button', async ($, on) => {
  on('session.usage', usage(62))
  on('command.run', () => ({}))

  for (const surface of ['terminal', 'desktop'] as const) {
    const ui = await $.ui.mount({ ...BAND, surface })

    expect((await ui.find({ type: 'Text', text: /62%/ }))?.text).toBe('62%')
    expect((await ui.find({ key: 'compact' }))?.props['label']).toBe('Compact')

    await ui.unmount()
  }
})

test('a session with no response yet says 計測前, and never 0%', async ($, on) => {
  on('session.usage', usageUnmeasured())
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const texts = await ui.findAll({ type: 'Text' })

  expect(texts.filter(one => /%/.test(one.text ?? '')).map(one => one.text)).toEqual([])
  expect(texts.filter(one => one.text === '計測前').map(one => one.text)).toEqual(['計測前'])
  expect(await ui.find({ key: 'compact' })).toBeDefined()

  await ui.unmount()
})

test('the survey holds the band, and the row yields to it', async ($, on) => {
  on('session.usage', usage(91))

  const ui = await $.ui.mount({
    ...BAND,
    props: { ...BAND.props, hasSurvey: true },
    surface: 'desktop',
  })

  expect(await ui.find({ key: 'compact' })).toBeUndefined()
  await ui.unmount()
})

test('a working turn keeps the Compact button, and holds no wait row', async ($, on) => {
  on('session.usage', usage(74))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({
    ...BAND,
    props: { ...BAND.props, isWorking: true },
    surface: 'desktop',
  })

  expect(await ui.find({ key: 'compact' })).toBeDefined()
  expect((await ui.findAll({ type: 'Box' })).filter(one => one.key === 'wait')).toEqual([])
  expect((await ui.findAll({ type: 'Text' })).filter(one => /終わったら/.test(one.text ?? ''))).toEqual([])

  await ui.unmount()
})

test('the press runs the session compact command', async ($, on) => {
  on('session.usage', usage(88))

  const ran: string[] = []
  on('command.run', (_, e) => {
    ran.push(e.command)
    return {}
  })

  const toasts: string[] = []
  on('ui.toast', (_, e) => {
    toasts.push(e.text)
    return { value: undefined }
  })

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'compact' })
  await ui.unmount()

  expect(ran).toEqual(['compact'])
  expect(toasts).toEqual([])
})

test('a run that refuses toasts its reason', async ($, on) => {
  on('session.usage', usage(88))
  on('command.run', () => {
    throw new Error('no room to compact')
  })

  const toasts: string[] = []
  on('ui.toast', (_, e) => {
    toasts.push(e.text)
    return { value: undefined }
  })

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'compact' })
  await ui.unmount()

  expect(toasts.length).toBe(1)
  expect(toasts[0]?.startsWith('compact が断った:')).toBe(true)
})

test('a press in a working turn turns the button into a Cued one that does nothing', async ($, on) => {
  on('session.usage', usage(74))
  on('turn.complete', () => ({ text: 'ok' }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))

  const ran: string[] = []
  const ends: (() => void)[] = []
  on('command.run', async (_, e) => {
    ran.push(e.command)
    await new Promise<void>(done => ends.push(done))
    return { text: '' }
  })

  const toasts: string[] = []
  on('ui.toast', (_, e) => {
    toasts.push(e.text)
    return { value: undefined }
  })

  const ui = await $.ui.mount({
    ...BAND,
    props: { ...BAND.props, isWorking: true },
    surface: 'desktop',
  })
  const first = ui.press({ key: 'compact' })
  // 描き直しより速い 2 回目は、待ち印が止める。
  await ui.press({ key: 'compact' })
  await ui.redraw()

  expect(ran).toEqual(['compact'])
  expect(toasts).toEqual(['compact は受付済み。終わるまで押せない'])
  const button = await ui.find({ key: 'compact' })
  expect(button?.type).toBe('Button')
  expect(button?.props['label']).toBe('Cued')
  expect(button?.props['variant']).toBe('secondary')

  await ui.press({ key: 'compact' })
  expect(ran).toEqual(['compact'])
  expect(toasts.length).toBe(1)

  ends.forEach(done => done())
  await first
  await ui.redraw()
  expect((await ui.find({ key: 'compact' }))?.props['label']).toBe('Compact')
  await ui.unmount()
})

test('an idle double press runs once, and the end of the run frees the button', async ($, on) => {
  on('session.usage', usage(74))
  on('turn.complete', () => ({ text: 'ok' }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))

  const ran: string[] = []
  const ends: (() => void)[] = []
  on('command.run', async (_, e) => {
    ran.push(e.command)
    await new Promise<void>(done => ends.push(done))
    return { text: '' }
  })

  const toasts: string[] = []
  on('ui.toast', (_, e) => {
    toasts.push(e.text)
    return { value: undefined }
  })

  const ui = await $.ui.mount({
    ...BAND,
    props: { ...BAND.props, isWorking: false },
    surface: 'desktop',
  })
  const first = ui.press({ key: 'compact' })
  const second = ui.press({ key: 'compact' })
  await second
  expect(ran).toEqual(['compact'])
  expect(toasts.length).toBe(1)
  await ui.redraw()
  expect((await ui.find({ key: 'compact' }))?.props['label']).toBe('Cued')

  ends.forEach(done => done())
  await first
  await ui.redraw()
  expect((await ui.find({ key: 'compact' }))?.props['dimColor']).toBe(false)

  const third = ui.press({ key: 'compact' })
  await ui.redraw()
  ends.forEach(done => done())
  await third
  await ui.unmount()
  expect(ran).toEqual(['compact', 'compact'])
})

test('a wait shows Cued whatever isWorking says', async ($, on) => {
  on('session.usage', usage(74))
  on('command.run', () => ({}))
  on('state.get', { plugin: 'compact-band', key: 'queued' }, () => ({
    value: { value: true, version: 1 },
  }))

  const ui = await $.ui.mount({
    ...BAND,
    props: { ...BAND.props, isWorking: false },
    surface: 'desktop',
  })
  const button = await ui.find({ key: 'compact' })
  await ui.unmount()

  expect(button?.props['label']).toBe('Cued')
  expect(button?.props['dimColor']).toBe(true)
})

test('a finished compaction frees a wait whose press was lost', async ($, on) => {
  const state = new Map<string, boolean>([['queued', true], ['running', false]])
  on('state.get', { plugin: 'compact-band' }, (_, e) => ({
    value: { value: state.get(e.key) ?? '', version: 1 },
  }))
  on('state.set', { plugin: 'compact-band' }, (_, e) => {
    state.set(e.key, e.value as boolean)
    return { value: { isSet: true, version: 2 } }
  })
  on('session.compact', (_, e) => ({ messages: e.messages }))

  await $.session.compact({
    trigger: 'manual',
    messages: [{ role: 'user', text: 'hi', toolUses: [] }],
  })
  expect(state.get('queued')).toBe(false)
})

test('a typed /compact frees the wait when it ends', async ($, on) => {
  const state = new Map<string, boolean>([['queued', true], ['running', false]])
  on('state.get', { plugin: 'compact-band' }, (_, e) => ({
    value: { value: state.get(e.key) ?? '', version: 1 },
  }))
  on('state.set', { plugin: 'compact-band' }, (_, e) => {
    state.set(e.key, e.value as boolean)
    return { value: { isSet: true, version: 2 } }
  })
  on('command.run', () => ({ text: '' }))

  await $.command.run({
    command: 'compact',
    args: '',
    origin: { kind: 'composer' },
    presentation: { isFullscreen: false, columns: 80 },
  })
  expect(state.get('queued')).toBe(false)
})

test('the review preset sends コーディング規約', async ($, on) => {
  on('session.usage', usage(74))
  const args: string[] = []
  on('command.run', (_, e) => {
    args.push(e.args)
    return { text: '' }
  })

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'preset-review' })
  await ui.press({ key: 'compact' })
  await ui.unmount()
  expect(args[0]?.startsWith('コーディング規約')).toBe(true)
})

test('the end of a turn, main or subagent, does not free a compaction still pending', async ($, on) => {
  on('session.usage', usage(74))
  on('turn.complete', () => ({ text: 'ok' }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))

  const ran: string[] = []
  const ends: (() => void)[] = []
  on('command.run', async (_, e) => {
    ran.push(e.command)
    await new Promise<void>(done => ends.push(done))
    return { text: '' }
  })

  const toasts: string[] = []
  on('ui.toast', (_, e) => {
    toasts.push(e.text)
    return { value: undefined }
  })

  const ui = await $.ui.mount({
    ...BAND,
    props: { ...BAND.props, isWorking: true },
    surface: 'desktop',
  })
  const first = ui.press({ key: 'compact' })
  await ui.redraw()
  await $.turn.complete({ answer: 'ok', durationMs: 12, isAborted: false, turnId: 't1', reason: 'answer' })
  await $.turn.complete({ answer: 'ok', durationMs: 12, isAborted: false, turnId: 't1', reason: 'answer', agentId: 'a1' })
  await $.turn.complete({ answer: 'ok', durationMs: 12, isAborted: true, turnId: 't1', reason: 'aborted', agentId: 'a1' })
  await ui.redraw()
  expect((await ui.find({ key: 'compact' }))?.props['label']).toBe('Cued')
  expect(ran).toEqual(['compact'])
  expect(toasts).toEqual([])

  ends.forEach(done => done())
  await first
  await ui.unmount()
})

test('a stopped main turn frees the wait', async ($, on) => {
  on('turn.complete', () => ({ text: 'ok' }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))
  const state = new Map<string, boolean>([['queued', true], ['running', false]])
  on('state.get', { plugin: 'compact-band' }, (_, e) => ({
    value: { value: state.get(e.key) ?? '', version: 1 },
  }))
  on('state.set', { plugin: 'compact-band' }, (_, e) => {
    state.set(e.key, e.value as boolean)
    return { value: { isSet: true, version: 2 } }
  })

  await $.turn.complete({ answer: 'ok', durationMs: 12, isAborted: true, turnId: 't1', reason: 'aborted' })

  expect(state.get('queued')).toBe(false)
})

test('a new main turn keeps a wait that has not started', async ($, on) => {
  on('turn.complete', () => ({ text: 'ok' }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))
  const state = new Map<string, boolean>([['queued', true], ['running', false]])
  on('state.get', { plugin: 'compact-band' }, (_, e) => ({
    value: { value: state.get(e.key) ?? '', version: 1 },
  }))
  on('state.set', { plugin: 'compact-band' }, (_, e) => {
    state.set(e.key, e.value as boolean)
    return { value: { isSet: true, version: 2 } }
  })

  await $.turn.start({ text: 'next', turnId: 't2' })

  expect(state.get('queued')).toBe(true)
})

test('a new main turn frees a run whose end was lost', async ($, on) => {
  on('turn.complete', () => ({ text: 'ok' }))
  on('turn.start', (_, e) => ({ turnId: e.turnId }))
  const state = new Map<string, boolean>([['queued', true], ['running', true]])
  on('state.get', { plugin: 'compact-band' }, (_, e) => ({
    value: { value: state.get(e.key) ?? '', version: 1 },
  }))
  on('state.set', { plugin: 'compact-band' }, (_, e) => {
    state.set(e.key, e.value as boolean)
    return { value: { isSet: true, version: 2 } }
  })

  await $.turn.start({ text: 'next', turnId: 't2' })

  expect(state.get('queued')).toBe(false)
})

test('a usage read that fails keeps the button, and says 計測前', async ($, on) => {
  on('session.usage', () => {
    throw new Error('boom')
  })

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const button = await ui.find({ key: 'compact' })
  const texts = await ui.findAll({ type: 'Text' })
  await ui.unmount()

  expect(button?.props['label']).toBe('Compact')
  expect(texts.some(one => one.text === '計測前')).toBe(true)
})

test('the row offers four preset buttons, [none] picked by default', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const buttons = await ui.findAll({ type: 'Button' })
  const picks = buttons.filter(one => String(one.key).startsWith('preset-'))
  const lit = picks.filter(one => one.props['dimColor'] === false)

  expect(picks.map(one => one.key)).toEqual([
    'preset-none',
    'preset-feature',
    'preset-debug',
    'preset-review',
  ])
  expect(lit.map(one => one.key)).toEqual(['preset-none'])

  await ui.unmount()
})

test('with [none] the run carries no argument', async ($, on) => {
  on('session.usage', usage(55))

  const runs: string[] = []
  on('command.run', (_, e) => {
    runs.push(e.args)
    return {}
  })

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'compact' })
  await ui.unmount()

  expect(runs).toEqual([''])
})

test('a pressed preset becomes the compact argument', async ($, on) => {
  on('session.usage', usage(55))

  const runs: string[] = []
  on('command.run', (_, e) => {
    runs.push(e.args)
    return {}
  })

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'preset-debug' })
  await ui.press({ key: 'compact' })
  await ui.unmount()

  expect(runs).toHaveLength(1)
  expect(runs[0]?.includes('根本原因')).toBe(true)
})

test('the pick stays put over a redraw', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'preset-review' })
  await ui.redraw()

  const picked = await ui.find({ key: 'preset-review' })
  expect(picked?.props['dimColor']).toBe(false)
  expect((await ui.find({ key: 'preset-none' }))?.props['dimColor']).toBe(true)

  await ui.unmount()
})

test('the presets are secondary, and only the chosen one is bright', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const buttons = (await ui.findAll({ type: 'Button' })).filter(one =>
    String(one.key).startsWith('preset-'),
  )
  const bright = buttons.filter(one => one.props['dimColor'] === false)

  expect(buttons.map(one => one.props['variant'])).toEqual([
    'secondary',
    'secondary',
    'secondary',
    'secondary',
  ])
  expect(bright.map(one => one.key)).toEqual(['preset-none'])

  await ui.unmount()
})

test('the press moves the bright label onto the new pick', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'preset-debug' })
  await ui.redraw()

  expect((await ui.find({ key: 'preset-debug' }))?.props['dimColor']).toBe(false)
  expect((await ui.find({ key: 'preset-none' }))?.props['dimColor']).toBe(true)

  await ui.unmount()
})

test('Compact is the only primary, holds no card, and rides the preset row grown', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const primaries = (await ui.findAll({ type: 'Button' })).filter(
    one => one.props['variant'] === 'primary',
  )
  const row = await ui.find({ key: 'controls' })
  const grown = await ui.find({ key: 'grow' })

  expect(primaries.map(one => one.key)).toEqual(['compact'])
  // card が無い = desktop が padding を殖えん。厚みは chip と同じだ。
  expect((await ui.findAll({ type: 'Box' })).filter(one => one.key === 'run')).toEqual([])
  expect(grown?.props['flexGrow']).toBe(1)
  expect(row?.text).toContain('preset')
  expect(row?.text).toContain('Compact')

  await ui.unmount()
})

test('no comment string is ever drawn, and the controls row says only its own parts', async ($, on) => {
  on('session.usage', usage(51))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const texts = await ui.findAll({ type: 'Text' })
  const row = await ui.find({ key: 'controls' })
  await ui.unmount()

  // JSX の child に置いた `//` はコメントちゃう。文字列として描かれる。
  expect(texts.filter(one => (one.text ?? '').includes('//'))).toEqual([])
  // gap は text の aggregate へ入らん。だからこの語句の並びは行の contents そのものだ。
  expect(row?.text).toBe('context51%preset[none]実装デバッグレビューCompact')
})

test('the chosen label wears #c6613f, and the rest wear no color', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const labels = (await ui.findAll({ type: 'Text' })).filter(one =>
    LABELS.includes(one.text ?? ''),
  )

  expect(labels.map(one => one.text)).toEqual(LABELS)
  expect(labels.map(one => one.props['color'])).toEqual(['#c6613f', undefined, undefined, undefined])

  const chips = (await ui.findAll({ type: 'Button' })).filter(one =>
    String(one.key).startsWith('preset-'),
  )
  // chip の text が label そのもの = child に余計な文字列がおらん証拠だ
  expect(chips.map(one => one.text)).toEqual(LABELS)

  await ui.unmount()
})

test('the press moves the #c6613f label onto the new pick', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  await ui.press({ key: 'preset-review' })
  await ui.redraw()

  const painted = (await ui.findAll({ type: 'Text' })).filter(
    one => LABELS.includes(one.text ?? '') && one.props['color'] === '#c6613f',
  )

  expect(painted.map(one => one.text)).toEqual(['レビュー'])
  await ui.unmount()
})

test('the band is two rows — the hint over the controls, idle and working alike', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))

  for (const isWorking of [false, true]) {
    const ui = await $.ui.mount({
      ...BAND,
      props: { ...BAND.props, isWorking },
      surface: 'desktop',
    })
    const rows = (await ui.findAll({ type: 'Box' })).filter(one =>
      one.key === 'hint' || one.key === 'controls',
    )

    expect(rows.map(one => one.key)).toEqual(['hint', 'controls'])
    await ui.unmount()
  }
})

test('the hint sits in one row, and it names the chosen preset', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))
  on('state.get', { plugin: 'compact-band', key: 'preset' }, () => ({
    value: { value: 'review', version: 1 },
  }))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const rows = (await ui.findAll({ type: 'Box' })).filter(one =>
    String(one.key).startsWith('hint'),
  )

  expect(rows.map(one => one.key)).toEqual(['hint'])
  expect(rows[0]?.text).toBe('リファクタリング・コードレビュー中: 規約・修正対象・未対応の指摘だけ残す')

  await ui.unmount()
})

test('the hint row follows the ring, and stays one row', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))
  on('state.get', { plugin: 'compact-band', key: 'focused' }, () => ({
    value: { value: 'preset-feature', version: 1 },
  }))
  on('state.get', { plugin: 'compact-band', key: 'preset' }, () => ({
    value: { value: 'debug', version: 1 },
  }))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const rows = (await ui.findAll({ type: 'Box' })).filter(one =>
    String(one.key).startsWith('hint'),
  )

  expect(rows.map(one => one.key)).toEqual(['hint'])
  expect(rows[0]?.text).toBe('実装・機能開発中: 差分・仕様・未完のTODOだけ残す')

  await ui.unmount()
})

test('a ring off the presets hands the hint row back to the pick', async ($, on) => {
  on('session.usage', usage(55))
  on('command.run', () => ({}))
  on('state.get', { plugin: 'compact-band', key: 'focused' }, () => ({
    value: { value: 'compact', version: 1 },
  }))
  on('state.get', { plugin: 'compact-band', key: 'preset' }, () => ({
    value: { value: 'debug', version: 1 },
  }))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })

  expect((await ui.find({ key: 'hint' }))?.text).toBe(
    'デバッグ・エラー調査中: 原因・失敗した試行・次の仮説だけ残す',
  )
  expect((await ui.find({ type: 'Text', text: /原因/ }))?.text).toBe(
    'デバッグ・エラー調査中: 原因・失敗した試行・次の仮説だけ残す',
  )

  await ui.unmount()
})

test('the percent is of the compaction window, not the model window', async ($, on) => {
  on('session.usage', usage(69))
  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const texts = (await ui.findAll({ type: 'Text' })).map(one => one.text)
  await ui.unmount()

  expect(texts.includes('69%')).toBe(true)
  expect(texts.includes('14%')).toBe(false)
})

test('the warning comes before the automatic compaction runs', async ($, on) => {
  let percent = 74
  on('session.usage', () => usage(percent, 167000)())
  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  const color = async () =>
    (await ui.findAll({ type: 'Text' })).find(one => one.text === `${percent}%`)?.props['color']

  expect(await color()).toBe('success')
  percent = 76
  await ui.redraw()
  expect(await color()).toBe('warning')
  await ui.unmount()
})

test('the percent follows each measurement', async ($, on) => {
  let percent = 38
  on('session.usage', () => usage(percent)())
  on('session.measure', (_, e) => ({ changed: e.changed }))

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  expect((await ui.find({ type: 'Text', text: /%/ }))?.text).toBe('38%')

  percent = 48
  await $.session.measure({ context: { window: 1000000 }, rateLimits: [], changed: ['context'] })
  expect((await ui.find({ type: 'Text', text: /%/ }))?.text).toBe('48%')

  await ui.unmount()
})

test('the percent follows each main response inside a turn', async ($, on) => {
  let percent = 38
  on('session.usage', () => usage(percent)())
  on('turn.step', async function* (_, e) {
    percent = 48
    return { turnId: e.turnId, index: e.index, answer: 'ok', toolUses: [], stopReason: 'end_turn', usage: null }
  })

  const ui = await $.ui.mount({ ...BAND, surface: 'desktop' })
  expect((await ui.find({ type: 'Text', text: /%/ }))?.text).toBe('38%')

  const stream = $.turn.step({ turnId: 't1', index: 0, model: 'test', messageCount: 1 })
  for await (const _ of stream) { /* 流し切る */ }
  expect((await ui.find({ type: 'Text', text: /%/ }))?.text).toBe('48%')

  await ui.unmount()
})
