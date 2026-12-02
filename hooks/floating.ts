// The floating pet: a small app that shows the pet on top of every app, on
// every screen, instead of in the pane. On a Mac it is overlay/DeskPets.swift,
// on Windows overlay/windows/DeskPets.cs.
//
// `/pet float` builds it into ~/.claude/desk-pets/ (once: with Xcode's command
// line tools on a Mac, with the compiler Windows comes with on Windows) and
// opens it. From then on every change of the pet is sent to it:
//
// - Mac: drawn as for the pane (SVG) and sent over a Unix socket only this
//   user can open.
// - Windows: the pet's own pictures, once per pet, then just what it's doing,
//   over 127.0.0.1 with the token the app wrote to overlay.json (only this user
//   can read it); the app draws the pet itself.
//
// Each session sends its own; the app shows the one that changed last.
import type { EngineInterface } from 'claude-code'

/** What the floating pet shows; `svg`, `idleSvg` and `helperSvg` go to the Mac app only. */
export type FloatView = {
  session: string
  seq: number
  name: string
  line: string
  anim: string
  part: number
  pet: string
  helpers: string[]
  svg?: string
  idleSvg?: string
  helperSvg?: string
}

export type Platform = 'mac' | 'windows'

export type Places = {
  platform: Platform
  folder: string
  /** The app: an .app bundle on a Mac, the folder holding DeskPets.exe on Windows. */
  app: string
  /** Mac: the Unix socket. */
  socket: string
  /** Windows: where the app writes its port and token. */
  info: string
  stopped: string
}

export type Reply = { status: number; text: string }

// Building takes about half a minute the first time; opening, a moment.
const BUILD_MS = 300_000
const WAKE_MS = 5_000
const WAKE_STEP_MS = 100
// The old copy gives up its socket this soon after it is told to quit.
const QUIT_MS = 300
const QUIT_FROM_MENU = '1'
const UNREACHABLE: Reply = { status: 0, text: '' }
const CONFLICT = 409
const OK_FROM = 200
const OK_TO = 300

export const isOk = (reply: Reply): boolean => reply.status >= OK_FROM && reply.status < OK_TO

// Windows sets OS for every program; only macOS has this file.
const WINDOWS_OS = 'Windows_NT'
const MAC_ONLY_FILE = '/System/Library/CoreServices/SystemVersion.plist'

async function platformOf($: EngineInterface): Promise<Platform | undefined> {
  if ((await $.env.get('OS')) === WINDOWS_OS) {
    return 'windows'
  }
  const isMac = await $.fs.stat(MAC_ONLY_FILE).then(
    () => true,
    () => false,
  )
  return isMac ? 'mac' : undefined
}

/** Where the floating pet lives on this machine, or why it can't float here. */
export async function placesOf($: EngineInterface): Promise<Places | string> {
  const platform = await platformOf($)
  if (platform === undefined) {
    return 'the floating pet runs on macOS and Windows only'
  }
  const home = platform === 'windows' ? ((await $.env.get('USERPROFILE')) ?? (await $.env.get('HOME'))) : await $.env.get('HOME')
  if (home === undefined) {
    return "there's no home folder to keep it in"
  }
  const folder = `${home}/.claude/desk-pets`
  return {
    platform,
    folder,
    app: platform === 'mac' ? `${folder}/Desk Pets.app` : `${folder}/DeskPets`,
    socket: `${folder}/overlay.sock`,
    info: `${folder}/overlay.json`,
    stopped: `${folder}/stopped`,
  }
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)

// Windows: the port and token the running app wrote, or none while it isn't running.
async function addressOf($: EngineInterface, places: Places): Promise<{ port: number; token: string } | undefined> {
  const written = await $.fs.read(places.info).catch(() => '')
  try {
    const info: unknown = JSON.parse(written)
    return isRecord(info) && typeof info.port === 'number' && typeof info.token === 'string'
      ? { port: info.port, token: info.token }
      : undefined
  } catch {
    return undefined
  }
}

/** Sends one message to the floating pet; status 0 when it isn't there to take it. */
export async function tell($: EngineInterface, places: Places, path: string, body?: object): Promise<Reply> {
  const method = path === '/ping' ? 'GET' : 'POST'
  const content = body === undefined ? {} : { body: JSON.stringify(body) }
  const json = { 'content-type': 'application/json' }
  try {
    if (places.platform === 'mac') {
      const sent = await $.http.fetch(`http://desk-pets${path}`, { method, socketPath: places.socket, headers: json, ...content })
      return { status: sent.status, text: sent.text }
    }
    const address = await addressOf($, places)
    if (address === undefined) {
      return UNREACHABLE
    }
    const sent = await $.http.fetch(`http://127.0.0.1:${address.port}${path}`, {
      method,
      headers: { ...json, 'x-desk-pets-token': address.token },
      ...content,
    })
    return { status: sent.status, text: sent.text }
  } catch {
    return UNREACHABLE
  }
}

/**
 * Sends what the pet is doing. The Windows app answers 409 for a pet it
 * hasn't got yet: then the pet's pictures (`upload`) go first.
 */
export async function show($: EngineInterface, places: Places, view: FloatView, upload: () => object): Promise<Reply> {
  const first = await tell($, places, '/state', view)
  if (first.status !== CONFLICT) {
    return first
  }
  const sent = await tell($, places, '/pet', upload())
  return isOk(sent) ? tell($, places, '/state', view) : sent
}

const BUILDS: Record<Platform, (root: string, places: Places) => string[]> = {
  mac: (root, places) => ['/bin/sh', `${root}/overlay/build.sh`, places.app],
  windows: (root, places) => [
    'powershell.exe',
    '-NoProfile',
    '-NonInteractive',
    '-ExecutionPolicy',
    'Bypass',
    '-File',
    `${root}/overlay/windows/build.ps1`,
    '-OutDir',
    places.app,
    '-Start',
  ],
}

/**
 * Builds the floating pet if its source changed, opens it, and waits for it to
 * answer. Resolves to why it couldn't, or undefined once it floats.
 */
export async function startFloating($: EngineInterface, places: Places): Promise<string | undefined> {
  const built = await $.process
    .run(BUILDS[places.platform]($.plugin.root, places), { timeoutMs: BUILD_MS })
    .catch((error: unknown) => ({ exitCode: 1, stdout: '', stderr: error instanceof Error ? error.message : String(error) }))
  if (built.exitCode !== 0) {
    return built.stderr.trim() || `building the floating pet failed (exit ${built.exitCode})`
  }
  // The Windows build script starts the app itself, replacing an older copy.
  if (places.platform === 'mac') {
    const why = await openOnMac($, places, built.stdout.includes('built'))
    if (why !== undefined) {
      return why
    }
  }
  return (await answers($, places, WAKE_MS)) ? undefined : "the floating pet didn't start"
}

async function openOnMac($: EngineInterface, places: Places, isNewBuild: boolean): Promise<string | undefined> {
  // A new build takes the place of the copy that is running.
  if (isNewBuild) {
    await tell($, places, '/quit')
    await $.clock.sleep(QUIT_MS)
  }
  const opened = await $.process.run(['/usr/bin/open', '-g', places.app]).catch(() => ({ exitCode: 1, stderr: '' }))
  return opened.exitCode === 0 ? undefined : opened.stderr.trim() || "couldn't open the floating pet"
}

// Asks until the floating pet answers or `left` milliseconds have passed.
async function answers($: EngineInterface, places: Places, left: number): Promise<boolean> {
  if (isOk(await tell($, places, '/ping'))) {
    return true
  }
  if (left <= 0) {
    return false
  }
  await $.clock.sleep(WAKE_STEP_MS)
  return answers($, places, left - WAKE_STEP_MS)
}

/** Whether the person closed the floating pet from its own menu; reading it clears it. */
export async function takeQuitFromMenu($: EngineInterface, places: Places): Promise<boolean> {
  const marked = await $.fs.read(places.stopped).catch(() => '')
  if (marked.trim() !== QUIT_FROM_MENU) {
    return false
  }
  await $.fs.write(places.stopped, '')
  return true
}
