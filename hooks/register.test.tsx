import type { On } from 'claude-code'
import { expect, mock, test } from 'claude-code/testing'
import { DEFAULT_PET } from './pets'

// The plugin's pets folder holds the default pet (a typing ninja here, so the
// tests cover hands and clips); the person's own holds a robot without
// reactions or hands. The images stand in for WebP bytes.
const HOME = '/home/me'
const MY_PETS = `${HOME}/.claude/pets`
const NINJA = `{
  "name": "V2 Ninja", "emoji": "🥷", "hands": [{ "cx": 52, "cy": 131, "rx": 17, "ry": 14 }],
  "lines": ["Frantically working…"], "helper": "Shadow clone", "summon": "Shadow clone jutsu:"
}`
const FOLDERS: Record<string, Record<string, string>> = {
  [DEFAULT_PET]: {
    'pet.json': NINJA,
    'still.webp': 'U1RJTEw=',
    'review@2_0_24_192_208.webp': 'UkVWSUVX',
    'waving.1@2_0_24_192_208.webp': 'V0FWRTE=',
    'waving.2@3_0_24_192_208.webp': 'V0FWRTI=',
  },
  robo: { 'pet.json': JSON.stringify({ name: 'Robo' }), 'still.webp': 'Uk9CTw==' },
}
const entry = (name: string, kind: 'file' | 'dir') => ({ name, kind, size: 0, mtimeMs: 0, isLink: false })

// `files` stands in for other files the plugin reads, by full path.
// `os` is what the OS variable holds: Windows_NT on Windows, nothing elsewhere.
const fakePets = (on: On, files: Map<string, string> = new Map(), os?: string) => {
  on('env.get', (_, e) => ({ value: e.name === 'OS' ? os : HOME }))
  on('fs.list', (_, e) => {
    if (e.path === MY_PETS) {
      return { value: [entry('robo', 'dir')] }
    }
    if (e.path.endsWith('/pets')) {
      return { value: [entry(DEFAULT_PET, 'dir'), entry('.DS_Store', 'file')] }
    }
    const files = FOLDERS[e.path.split('/').pop() ?? ''] ?? {}
    return { value: Object.keys(files).map(name => entry(name, 'file')) }
  })
  on('fs.read', (_, e) => {
    const other = files.get(e.path)
    if (other !== undefined) {
      return { value: other }
    }
    const parts = e.path.split('/')
    const name = parts.pop() ?? ''
    const folder = parts.pop() ?? ''
    const content = FOLDERS[folder]?.[name] ?? ''
    return { value: e.as === 'bytes' ? { base64: content } : content }
  })
}

const PANE_ROWS = 20
const PANE_COLUMNS = 40
const TOOL_MS = 100
const SETTLED_MS = 10_000
const FIRST_PIECE_MS = 200
const SECOND_PIECE_MS = 300
// The two pieces of the ninja's fake wave, by the stand-in bytes in FOLDERS.
const PIECE_IMAGES = [
  { name: 'first', base64: 'V0FWRTE=' },
  { name: 'second', base64: 'V0FWRTI=' },
]
const SURFACES = ['terminal', 'desktop', 'vscode', 'mobile'] as const

const PANE = {
  plugin: 'desk-pets',
  component: 'Pane',
  requestId: 'desk-pet',
  props: {
    title: 'Desk pet',
    isFocused: false,
    bodyColumns: PANE_COLUMNS,
    placement: 'dock',
    scroll: { offset: 0, bodyRows: PANE_ROWS },
    view: {},
  },
} as const

// How /pet is typed at the prompt, with `args` after it.
const typedPet = (args: string) =>
  ({
    command: 'pet',
    args,
    origin: { kind: 'composer' },
    presentation: { isFullscreen: false, columns: PANE_COLUMNS },
  }) as const

const DONE_TURN = { answer: 'ok', durationMs: 1, isAborted: false, turnId: 't1', reason: 'answer' } as const

test('the pet reads while Claude reads, and the line says what', async ($, on) => {
  const clock = mock.clock(on)
  fakePets(on)
  // The tool stands for the engine and takes a moment, so the pane is drawn mid-call.
  on('tool.call', { tool: 'Read' }, async (_, e) => {
    await clock.sleep(TOOL_MS)
    return { result: { file: { filePath: e.file_path } } }
  })

  const call = $.tool.call({ tool: 'Read', file_path: '/repo/hooks/register.tsx' })
  await clock.settle()
  const ui = await $.ui.mount({ ...PANE, surface: 'desktop' })
  const svg = await ui.find({ type: 'Svg' })
  expect(svg?.props.alt).toBe('Reading register.tsx')
  expect(String(svg?.props.source)).toContain('data:image/webp;base64,')
  await ui.unmount()

  await clock.advance(TOOL_MS)
  await call
})

test('a clip in pieces plays each piece for its frames, then the next, round and round', async ($, on) => {
  const clock = mock.clock(on)
  fakePets(on)
  on('tool.call', { tool: 'AskUserQuestion' }, async () => {
    await clock.sleep(SETTLED_MS)
    return { result: {} }
  })
  // At 10 frames a second, piece 1 (2 frames) shows for 200 ms and piece 2 (3 frames) for 300 ms.
  const pieceShown = async () => {
    const ui = await $.ui.mount({ ...PANE, surface: 'desktop' })
    const source = String((await ui.find({ type: 'Svg' }))?.props.source)
    await ui.unmount()
    return PIECE_IMAGES.find(image => source.includes(image.base64))?.name
  }

  const call = $.tool.call({ tool: 'AskUserQuestion', questions: [] })
  await clock.settle()
  expect(await pieceShown()).toBe('first')
  await clock.advance(FIRST_PIECE_MS)
  expect(await pieceShown()).toBe('second')
  await clock.advance(SECOND_PIECE_MS)
  expect(await pieceShown()).toBe('first')

  await clock.advance(SETTLED_MS)
  await call
})

test('a finished turn cheers on every surface, then settles back to idle', async ($, on) => {
  const clock = mock.clock(on)
  fakePets(on)
  on('turn.complete', (_, e) => ({ text: e.answer }))
  await $.turn.complete(DONE_TURN)

  const cheered = await Promise.all(
    SURFACES.map(async surface => {
      const ui = await $.ui.mount({ ...PANE, surface })
      const texts = await ui.findAll({ type: 'Text' })
      await ui.unmount()
      return texts.some(text => text.text.includes('Done!'))
    }),
  )
  expect(cheered).toEqual(SURFACES.map(() => true))

  await clock.advance(SETTLED_MS)
  const ui = await $.ui.mount({ ...PANE, surface: 'desktop' })
  expect((await ui.find({ type: 'Svg' }))?.props.alt).toBe('V2 Ninja')
  await ui.unmount()
})

test("a subagent gets a helper named for the pet, which leaves when its run ends", async ($, on) => {
  mock.clock(on)
  fakePets(on)
  on('agent.spawn', () => ({ model: 'haiku', agentId: 'agent-1' }))
  on('turn.complete', (_, e) => ({ text: e.answer }))

  await $.agent.spawn({
    prompt: 'Check the open PRs',
    description: 'Review open pull requests',
    subagentType: 'general-purpose',
    provider: { plugin: 'engine', tier: 'core' },
    tool_use_id: 'toolu_1',
    parentModel: 'opus',
    background: false,
    fork: false,
  })
  const during = await $.ui.mount({ ...PANE, surface: 'desktop' })
  const drawn = await during.findAll({ type: 'Svg' })
  expect(drawn.map(svg => svg.props.alt)).toEqual(['V2 Ninja', 'Shadow clone: Review open pull requ…'])
  await during.unmount()

  await $.turn.complete({ ...DONE_TURN, agentId: 'agent-1' })
  const after = await $.ui.mount({ ...PANE, surface: 'desktop' })
  expect(await after.findAll({ type: 'Svg' })).toHaveLength(1)
  await after.unmount()
})

test('the pane opens at session start, /pet toggles it, and /pet <id> switches pets', async ($, on) => {
  const clock = mock.clock(on)
  fakePets(on)
  // Stand in for the store and the surface's panes, so the test can read both.
  const stored = new Map<string, unknown>()
  on('store.get', (_, e) => ({ value: stored.get(e.key) }))
  on('store.set', (_, e) => {
    stored.set(e.key, e.value)
    return { value: undefined }
  })
  const open = new Set<string>()
  on('ui.open', (_, e) => {
    open.add(e.id)
    return { value: { isPlaced: true } }
  })
  on('ui.close', (_, e) => {
    open.delete(e.id)
    return { value: undefined }
  })
  on('ui.panes', () => ({
    value: [...open].map(id => ({ id, title: 'Desk pet', isPlaced: true, isShown: true, isFocused: false })),
  }))
  on('command.register', () => ({ value: { command: 'pet' } }))
  on('session.start', (_, e) => ({ cwd: e.cwd }))

  await $.session.start({ cwd: '/', surface: 'desktop', isInteractive: true })
  await clock.settle()
  expect(open.has('desk-pet')).toBe(true)

  const closed = await $.command.run(typedPet(''))
  expect(closed.text).toContain('napping')
  expect(open.has('desk-pet')).toBe(false)
  expect(stored.get('isPaneClosed')).toBe(true)

  const listed = await $.command.run(typedPet('list'))
  expect(listed.text).toContain(`▸ 🥷 ${DEFAULT_PET}: V2 Ninja (built in; no jumping, failed)`)
  expect(listed.text).toContain('  🐾 robo: Robo (yours; no review, waving, jumping, failed; no hands or working clip)')

  const missing = await $.command.run(typedPet('nobody'))
  expect(missing.text).toContain('no pet named "nobody"')

  const switched = await $.command.run(typedPet('robo'))
  expect(switched.text).toContain('Robo is your desk pet now')
  expect(stored.get('pet')).toBe('robo')
  expect(open.has('desk-pet')).toBe(true)
  await clock.settle()
  const ui = await $.ui.mount({ ...PANE, surface: 'desktop' })
  expect((await ui.find({ type: 'Svg' }))?.props.alt).toBe('Robo, reporting for duty')
  await ui.unmount()
})

test('/pet float builds and opens the floating pet and sends it the pet; /pet float again lands it', async ($, on) => {
  const clock = mock.clock(on)
  fakePets(on)
  const stored = new Map<string, unknown>()
  on('store.get', (_, e) => ({ value: stored.get(e.key) }))
  on('store.set', (_, e) => {
    stored.set(e.key, e.value)
    return { value: undefined }
  })
  const open = new Set<string>()
  on('ui.open', (_, e) => {
    open.add(e.id)
    return { value: { isPlaced: true } }
  })
  on('ui.close', (_, e) => {
    open.delete(e.id)
    return { value: undefined }
  })
  on('command.register', () => ({ value: { command: 'pet' } }))
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.id', () => ({ value: 'session-1' }))
  // macOS's own file is there.
  on('fs.stat', () => ({ value: { size: 0, mtimeMs: 0, kind: 'file', isLink: false } as never }))
  // The build says it built, `open` opens, and the floating pet answers.
  const ran: string[][] = []
  on('process.run', (_, e) => {
    ran.push([...e.argv])
    return { value: { exitCode: 0, stdout: e.argv[0] === '/bin/sh' ? 'built\n' : '', stderr: '' } }
  })
  on('ui.toast', () => ({ value: undefined }))
  on('turn.complete', (_, e) => ({ text: e.answer }))
  const sent: { path: string; socket?: string; body?: string }[] = []
  on('http.fetch', (_, e) => {
    sent.push({ path: new URL(e.url).pathname, socket: e.init?.socketPath, body: e.init?.body })
    return { value: { status: 204, ok: true, headers: {}, text: '' } }
  })

  await $.session.start({ cwd: '/', surface: 'desktop', isInteractive: true })
  await clock.settle()
  expect(open.has('desk-pet')).toBe(true)

  const floating = $.command.run(typedPet('float'))
  await clock.advance(SETTLED_MS)
  expect((await floating).text).toContain('V2 Ninja is floating on top of your apps')
  expect(ran.map(argv => argv[0])).toEqual(['/bin/sh', '/usr/bin/open'])
  expect(ran[1]).toEqual(['/usr/bin/open', '-g', `${HOME}/.claude/desk-pets/Desk Pets.app`])
  expect(open.has('desk-pet')).toBe(false)
  expect(stored.get('isFloating')).toBe(true)

  // Every change of mood reaches the floating pet, drawn as for the pane.
  sent.length = 0
  await $.turn.complete(DONE_TURN)
  await clock.settle()
  const state = sent.find(message => message.path === '/state')
  expect(state?.socket).toBe(`${HOME}/.claude/desk-pets/overlay.sock`)
  const view = JSON.parse(state?.body ?? '{}')
  expect(view).toMatchObject({ session: 'session-1', name: 'V2 Ninja', line: 'Done!', helpers: [] })
  expect(view.svg).toContain('<svg')
  expect(view.idleSvg).toContain('<svg')

  const landed = await $.command.run(typedPet('float'))
  expect(landed.text).toContain('back in its pane')
  expect(sent.at(-1)?.path).toBe('/quit')
  expect(open.has('desk-pet')).toBe(true)
  expect(stored.get('isFloating')).toBe(false)
})

test('a floating pet quit from its own menu goes back to its pane', async ($, on) => {
  const clock = mock.clock(on)
  // The floating pet left a note that it was quit from its menu.
  const stopped = `${HOME}/.claude/desk-pets/stopped`
  const files = new Map([[stopped, '1']])
  fakePets(on, files)
  const stored = new Map<string, unknown>([['isFloating', true]])
  on('store.get', (_, e) => ({ value: stored.get(e.key) }))
  on('store.set', (_, e) => {
    stored.set(e.key, e.value)
    return { value: undefined }
  })
  const open = new Set<string>()
  on('ui.open', (_, e) => {
    open.add(e.id)
    return { value: { isPlaced: true } }
  })
  on('command.register', () => ({ value: { command: 'pet' } }))
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.id', () => ({ value: 'session-1' }))
  // macOS's own file is there.
  on('fs.stat', () => ({ value: { size: 0, mtimeMs: 0, kind: 'file', isLink: false } as never }))
  on('fs.write', (_, e) => {
    files.set(e.path, e.text)
    return { value: undefined }
  })
  on('process.run', () => ({ value: { exitCode: 0, stdout: 'current\n', stderr: '' } }))

  await $.session.start({ cwd: '/', surface: 'desktop', isInteractive: true })
  await clock.settle()
  expect(stored.get('isFloating')).toBe(false)
  expect(open.has('desk-pet')).toBe(true)
  expect(files.get(stopped)).toBe('')
})

test('on Windows the pet floats through the Windows app, which gets the pet\'s pictures once', async ($, on) => {
  const clock = mock.clock(on)
  const files = new Map([[`${HOME}/.claude/desk-pets/overlay.json`, '{"port":51234,"token":"secret"}']])
  fakePets(on, files, 'Windows_NT')
  const stored = new Map<string, unknown>()
  on('store.get', (_, e) => ({ value: stored.get(e.key) }))
  on('store.set', (_, e) => {
    stored.set(e.key, e.value)
    return { value: undefined }
  })
  on('ui.open', () => ({ value: { isPlaced: true } }))
  on('ui.close', () => ({ value: undefined }))
  on('ui.toast', () => ({ value: undefined }))
  on('turn.complete', (_, e) => ({ text: e.answer }))
  on('session.id', () => ({ value: 'session-1' }))
  const ran: string[][] = []
  on('process.run', (_, e) => {
    ran.push([...e.argv])
    return { value: { exitCode: 0, stdout: 'built\r\n', stderr: '' } }
  })
  // The app has no pets until one is sent.
  const pets = new Set<string>()
  const sent: { url: string; token?: string; body: Record<string, unknown> }[] = []
  on('http.fetch', (_, e) => {
    const body = JSON.parse(e.init?.body ?? '{}')
    sent.push({ url: e.url, token: e.init?.headers?.['x-desk-pets-token'], body })
    const path = new URL(e.url).pathname
    if (path === '/pet') {
      pets.add(body.key)
    }
    const status = path === '/state' && !pets.has(body.pet) ? 409 : 204
    return { value: { status, ok: status < 300, headers: {}, text: '' } }
  })

  const floating = $.command.run(typedPet('float'))
  await clock.advance(SETTLED_MS)
  expect((await floating).text).toContain('is floating on top of your apps')
  expect(ran).toHaveLength(1)
  expect(ran[0]?.[0]).toBe('powershell.exe')
  expect(ran[0]).toContain('-Start')
  expect(ran[0]).toContain(`${HOME}/.claude/desk-pets/DeskPets`)

  // The first state is refused, the pet's pictures go over, and the state again.
  const paths = sent.map(message => new URL(message.url).pathname)
  expect(paths.slice(paths.indexOf('/state'))).toEqual(['/state', '/pet', '/state'])
  expect(sent.every(message => message.url.startsWith('http://127.0.0.1:51234/'))).toBe(true)
  expect(sent.every(message => message.token === 'secret')).toBe(true)
  const pet = sent.find(message => message.url.endsWith('/pet'))?.body
  expect(pet).toMatchObject({ name: 'V2 Ninja', still: 'U1RJTEw=' })

  // Later changes send only what the pet is doing, no pictures.
  sent.length = 0
  await $.turn.complete(DONE_TURN)
  await clock.settle()
  expect(sent.map(message => new URL(message.url).pathname)).toEqual(['/state'])
  expect(sent[0]?.body).toMatchObject({ anim: 'jumping', line: 'Done!', part: 0 })
  expect(sent[0]?.body.svg).toBeUndefined()
})

test("a pet that can't float stays in its pane, even after the next prompt", async ($, on) => {
  const clock = mock.clock(on)
  fakePets(on)
  const stored = new Map<string, unknown>([['isFloating', true]])
  on('store.get', (_, e) => ({ value: stored.get(e.key) }))
  on('store.set', (_, e) => {
    stored.set(e.key, e.value)
    return { value: undefined }
  })
  const open = new Set<string>()
  on('ui.open', (_, e) => {
    open.add(e.id)
    return { value: { isPlaced: true } }
  })
  on('ui.close', (_, e) => {
    open.delete(e.id)
    return { value: undefined }
  })
  const toasts: string[] = []
  on('ui.toast', (_, e) => {
    toasts.push(e.text)
    return { value: undefined }
  })
  on('command.register', () => ({ value: { command: 'pet' } }))
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.id', () => ({ value: 'session-1' }))
  on('fs.stat', () => ({ value: { size: 0, mtimeMs: 0, kind: 'file', isLink: false } as never }))
  // Floating is on, but the floating pet can't be built here, so nothing answers.
  on('process.run', () => ({ value: { exitCode: 3, stdout: '', stderr: "Building the floating pet needs Xcode's command line tools." } }))
  on('http.fetch', () => {
    throw new Error('no floating pet')
  })
  on('prompt.submit', (_, e) => ({ text: e.text }) as never)

  await $.session.start({ cwd: '/', surface: 'desktop', isInteractive: true })
  await clock.advance(SETTLED_MS)
  expect(toasts.some(text => text.includes("Your pet can't float"))).toBe(true)
  expect(open.has('desk-pet')).toBe(true)

  await $.prompt.submit({ text: 'hi' } as never)
  await clock.settle()
  expect(open.has('desk-pet')).toBe(true)
})
