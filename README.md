# Desk pets

![The six desk pets animating: Clawde waves, V2 Ninja types, the grumpy wizard casts a spell, the rubber duck hops, the ginger cat cheers and the golden pup waves](docs/desk-pets.gif)

An animated pet in a pane beside the Claude Code chat. It works while Claude works, reacts to what's going on, and calls in a helper for every subagent. It comes with six pets, Clawde by default, and you can make your own from any picture.

| Pet | Id | Works by |
| --- | --- | --- |
| 🟧 Clawde (default) | `clawde` | standing and getting stuck in |
| 🥷 V2 Ninja | `v2-ninja` | sitting with his laptop, hands a typing blur |
| 🧙 Grumpy wizard | `grumpy-wizard` | standing and grudgingly casting spells |
| 🦆 Rubber duck | `rubber-duck` | listening while you talk it through, bobbing as it thinks |
| 🐈 Ginger cat | `ginger-cat` | sitting with its laptop, paws on the keys |
| 🐕 Golden pup | `golden-pup` | standing on its hind legs, tail wagging |

On the desktop app, VS Code and mobile the pet is animated. The terminal shows a one-line status instead.

| When | The pet | The line says |
| --- | --- | --- |
| Session starts | waves | Ready when you are |
| Claude is working, editing or running a command | types, or plays its working clip | one of its own lines / Editing register.tsx / Running bun test |
| Claude reads or searches | reads, squinting | Reading README.md |
| A subagent starts | celebrates, and a helper (the pet tinted blue, half size) appears until that subagent finishes | Shadow clone jutsu: <task> |
| A question, a plan, or a permission prompt | waves at you | Has a question for you / Needs your OK |
| A tool fails, or the turn errors | reacts | Bash hit a snag |
| The turn finishes | celebrates | Done! |
| Nothing going on | stands or sits still, breathing | |

## Install

At the prompt of a Claude Code terminal session:

```
/plugin install desk-pets --marketplace V2-VanishsVault/desk-pets
```

Answer `y` to add the marketplace, then pick a scope (user scope puts the pet in every session).

From a shell:

```sh
claude plugin install desk-pets --marketplace V2-VanishsVault/desk-pets
```

Those one-step forms need a recent Claude Code (2.1.275 or later in a session, 2.1.292 or later from a shell). On an older one, `--marketplace` is an unknown option: add the marketplace first, then install from it.

```sh
claude plugin marketplace add V2-VanishsVault/desk-pets
claude plugin install desk-pets@vanish-vault
```

In the Claude desktop app, where `/plugin` doesn't run:

1. Click the gear icon at the bottom left, then **Settings**.
2. Pick **Customize**, then the **Plugins** tab.
3. Click **+ Add** at the top right and choose **Add marketplace**.
4. Enter `V2-VanishsVault/desk-pets` and add it.
5. Find **desk-pets** in Plugins and click its **+** to install it.

[See these steps as a picture.](docs/desk-pets-install.png)

Then type `/pet` to show the pane, and `/pet <id>` (such as `/pet rubber-duck`) to pick a pet. `/pet list` shows them all.

To update to a new release, then restart Claude:

```sh
claude plugin update desk-pets@vanish-vault
```

Or turn on auto-update in `/plugin`, under Marketplaces, `vanish-vault`.

## Commands

- `/pet` shows or hides the pane. Hiding it is remembered across sessions.
- `/pet list` lists the pets, which one is showing, and what each is missing.
- `/pet <id>` switches pets. That choice is remembered too.
- `/pet float` takes the pet out of the pane and floats it on top of every app (macOS and Windows; see below). `/pet float` again puts it back.
- `/desk-pets:create-pet` has Claude make a new pet with you (see below).

## Float it over every app

![The pet in the desktop app's pane reading a file and calling in a helper for a subagent, then /pet float moves it onto the desktop: it floats over a code editor, follows the pointer to a second display, calls in a kitten helper, and gets dragged to a new spot](docs/desk-pets-float.gif)

On macOS and Windows, `/pet float` moves the pet out of Claude and onto your desktop, on top of every other app, on every Space or virtual desktop, and over full-screen apps. It still does everything the pane does: works while Claude works, reacts, says what's going on in a speech bubble, and calls in a helper for each subagent.

- It sits in the bottom right corner and follows the pointer to whichever screen you're using.
- Drag it anywhere. It remembers its spot on each screen.
- Click it to bring the Claude desktop app to the front.
- Right-click it to turn off following, change its size (small, medium or large), send it back to the corner, or put it back in its pane.
- Clicks anywhere else go straight through to the app underneath.

With several Claude sessions open, the pet shows whichever one did something last. When the last session ends, it rests where it is.

The first `/pet float` builds the floating pet, a small app, and keeps it in `~/.claude/desk-pets/`. It's built again only when the plugin updates its source. The pet keeps floating in new sessions until you turn it off.

| | macOS | Windows 10 and 11 |
| --- | --- | --- |
| Source | [`overlay/DeskPets.swift`](overlay/DeskPets.swift) | [`overlay/windows/DeskPets.cs`](overlay/windows/DeskPets.cs) |
| First build | About half a minute, with Xcode's command line tools. If they're missing, the pet says so; install them with `xcode-select --install`. | A few seconds, with the C# compiler and .NET Framework that come with Windows. Nothing to install. |
| Pictures | Drawn as in the pane. | Drawn by the app from the pet's WebP pictures, which needs Microsoft's Webp Image Extensions. Most Windows installs have it; if one doesn't, the pet says so, and it's free in the Microsoft Store. |
| How the plugin reaches it | A socket in `~/.claude/desk-pets/` that only your account can open. | `127.0.0.1`, with a secret token the app writes to `%USERPROFILE%\.claude\desk-pets\overlay.json`. Web pages can't reach it. |

Nothing goes over the network.

## Make your own pet

Ask Claude to make you a pet, or run `/desk-pets:create-pet`. Claude walks you through it:

1. **A picture:** yours, or one Claude generates from your description. It shows one character, whole body, on a plain white background.
2. **A still:** the character cut out and fitted to the pane.
3. **Clips:** 4-second videos made from the still, for working, reading, waving, celebrating and oops. Claude makes them with the [Higgsfield](https://higgsfield.ai) connector if you have it connected (about 2.4 credits a clip), or you supply clips from any image-to-video tool. Every clip is optional.

Your pets live in `~/.claude/pets/<id>/` and load without a rebuild. A pet there with the same id as a built-in one replaces it.

The image work needs `bun`, `ffmpeg`, ImageMagick 7 and `cwebp`:

```sh
brew install ffmpeg imagemagick webp
```

## Pet folders

```
<id>/
  pet.json        name, emoji, lines, helper, summon, and hands for a typing pet
  still.webp      the still pose, 192 x 208, transparent background
  <clip>.<n>@<frames>_<x>_<y>_<w>_<h>.webp
```

Clips are `working`, `review`, `waving`, `jumping` and `failed`. Each clip plays at 10 frames a second, at full size. It comes in pieces (`.1`, `.2`, …) because one image in the pane is capped at 131,072 characters. The pane plays the pieces in turn. Each piece is its frames side by side, drawn into the box `x, y, w, h` of a 192 x 232 canvas, with the still sitting 24 px from the top to leave headroom for a raised hand.

`scripts/make-pet.ts` makes all of it from a picture and from clips:

```sh
bun scripts/make-pet.ts still <picture> <pet folder>
bun scripts/make-pet.ts clip <pet folder> <clip> <clip.mp4>
```

On macOS the script cuts the pet out with Apple Vision (`scripts/mask.swift`, run with Xcode's `swift`), which leaves out gaps and floor shadows. Elsewhere it keys out the white background. Add `--keep-white` for a pet with white markings inside its outline (Clawde's starburst), so the cleanup of white gaps leaves them alone.

A typing pet lists `hands` in `pet.json`. These are soft ellipses around each hand in still-frame pixels, and the pane taps them in turn while Claude works. A pet without hands plays its `working` clip instead.

## Developing

```sh
claude plugin test .
claude plugin validate .
```

The pets' original videos were made on Higgsfield (Seedance 1.5 Pro, 480p, 1:1, no audio). Each clip uses the pet's `start-end.png` as both its start and end image, so it loops back to the still.

## Developing the floating pet

- macOS: `overlay/build.sh "<somewhere>/Desk Pets.app"` builds the app.
- Windows: `powershell -ExecutionPolicy Bypass -File overlay\windows\build.ps1 -OutDir <somewhere> -Start` builds and starts it.

Both answer `GET /snapshot`, which saves what the window shows as `snapshot.png` in `~/.claude/desk-pets/`, so a test can check the drawing without a screen recording.

`overlay/windows/smoke-test.ps1` builds the Windows app with the Windows PowerShell people have, starts it, and drives it the way the plugin does: the token checks, a pet, moods, helpers, a session ending, and quitting. CI runs it on Windows for every pull request that touches the Windows app (`.github/workflows/windows-overlay.yml`) and keeps what the app drew as the run's `windows-pet` artifact.

## Releasing

Claude Code updates people's copies only when `version` in `.claude-plugin/plugin.json` changes. To release, bump it in the pull request. When that merges, `.github/workflows/release.yml` publishes a GitHub release tagged `v<version>` with a list of the pull requests since the last one. Rewrite those notes on GitHub for the people who use the plugin. A merge that leaves the version alone releases nothing.

## License

MIT. See [LICENSE](LICENSE). The two pets' artwork is covered by the same license.
