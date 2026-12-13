# DiceyA11y — architecture and pitfalls

Screen reader accessibility mod for **Dicey Dungeons**. Read this before changing
anything; a future session starts with no memory of the one that wrote it.

Every fact below was read from the game binary, the published source extracts, or a
logged live run. Anything not verified is labelled **HYPOTHESIS**.

> **History that matters.** The first version of this mod concluded that the game could
> not be injected and shipped battles only, fed by an hscript mod printing to stdout.
> That conclusion was wrong: it examined the script sandbox and stopped. The game loads a
> native library that can be replaced (§3), which gives full in-process reflection. Do not
> repeat the mistake of treating the sandbox as the boundary.

---

## 1. What this game is

| Question | Answer | How it was established |
|---|---|---|
| Engine | **Haxe + OpenFL/Lime + Starling**, on a fork of **haxegon**. Not Unity. | Package roots in the exe string table. |
| Build | Native **hxcpp 4.0.4**, x64, GUI subsystem | PE header; `c:/coding/haxelib/lib/hxcpp/4,0,4/...` paths in the exe. |
| Native libraries | `lime.ndll` (custom build, SDL ≤ 2.0.8 era; matches no haxelib release) and `steamwrap.ndll`, **loaded dynamically** | Files next to the exe; the exe imports only system DLLs. |
| Mod loader | Polymod, mod API 1.0 (data and hscript only) | `data/MODDING.txt`. |
| Source available? | **Nine files only**: `Rules.hx` and eight `elements/*` classes, published as modder reference. The UI (`states/*`, `displayobjects/*`), `Main`, `Game` and the haxegon fork are **not** published, so the game cannot be forked or rebuilt. | `game_src/src/readme.md`. |
| Keyboard navigation | **None.** Menus, map and combat are mouse or gamepad only. Arrow-key `KeyboardEvent`s dispatched to the stage do nothing. Esc opens options; that is all. | Measured through the bridge. |
| Gamepad navigation | **Complete** (the game shipped on consoles): `ButtonGamepadNavigation`, `GamepadManager`, `ControlMode`. | Live run. |
| Localization | `MyLocale.translate(key)`; `MyLocale.currentlanguage`. Internal names (button labels, enemies, equipment, statuses) are English keys. | Live run. |
| Rendering | Immediate mode, rebuilt every frame into a Starling display list under `Screen.stage`. Canvas is always 3840×2160. | Live run. |

Navigation tier (playbook §1): **tier B** everywhere — the game has its own navigation
system that the keyboard does not drive — except the map, which is effectively tier C
(§6).

---

## 2. Architecture

```
 Dicey Dungeons process                          DiceyA11y.exe (.NET 9, x64)
 ┌───────────────────────────────┐   named pipe  ┌──────────────────────────────────┐
 │ lime.ndll  = our bridge       │◀─────────────▶│ BridgeClient   requests/replies  │
 │   forwards 4445 exports to    │  reflection   │ ScreenMonitor  polls, routes      │
 │   lime_orig.dll (the real one)│  protocol     │ ScreenHandler  generic fallback   │
 │   + reflection server on the  │               │  Dungeon/Combat/LevelUp handlers  │
 │     game's main thread        │               │ BattleNarrator diffs fighters     │
 └───────────────────────────────┘               │ VirtualPad     keys -> gamepad    │
                                                 │ HotkeyHook     low-level keyboard │
                                                 │ ScreenReaderOutput -> prism.dll   │
                                                 └──────────────────────────────────┘
```

- **bridge/** (C++, MSVC) knows nothing about Dicey Dungeons. It evaluates expressions
  against live Haxe objects and returns values. All game knowledge is in the companion,
  so wording and screen logic change without touching native code or restarting the game.
- **companion/** owns the keyboard, decides what to say, and speaks through Prism (Windows) or AVSpeech (macOS, §9).
- **mod/** (Polymod hscript) is the *old* battle-only path. It is now a fallback used only
  when the bridge is not installed; with the bridge present its output is ignored.

---

## 3. The bridge (how code gets into a native game)

`lime.ndll` is loaded by hxcpp's CFFI loader (`src/hx/Lib.cpp`), which calls the library's
exported `hx_set_loader(resolver)` and thereby hands it **the entire CFFI API**:
`val_field`, `val_call*`, `val_iter_fields`, `alloc_*`, GC roots. That is reflection over
every Haxe object in the process, given to us by the game.

The bridge replaces `lime.ndll`, keeps the original as `lime_orig.dll`, forwards every
export to it, and intercepts three:

| Export | Why |
|---|---|
| `hx_set_loader` | Receives the CFFI API. Called once per library *name*, so guard against double init. |
| `lime_application_event_manager_register__prime` | Its callback argument is a bound method of Lime's `NativeApplication`: a live Haxe object to start from. |
| `lime_window_context_flip__prime` | Called by Haxe once per frame on the main thread: our tick. Haxe values are only ever touched here. |

`__prime` getters return an abstract of kind `0x102` wrapping the raw function pointer;
the hook reads it with `val_data` and returns its own abstract around the hook function.
If the signature string is not the expected one (`oov`, `ov`) it passes the original
through untouched.

**Getting from one object to any class.** The closure's receiver sits at `+8` (hxcpp
objects are 4-aligned, not 8 — they follow a 4-byte GC header). From it:
`parent.window.stage.__children[0].__loaderInfo.applicationDomain.getDefinition(name)`
is OpenFL's wrapper over `Type.resolveClass`. Static fields are then plain `val_field`
reads on the Class object.

**The bridge starts the companion (Windows).** Steam's Play button without launch options
starts the game alone: nothing spoke, and a player pressed Tab on the first-run language
chooser, which crashes the game (§5). So 3 s after `hx_set_loader`, if no pipe client has
connected and no `DiceyA11y.exe` process exists, the bridge starts
`<game>\DiceyA11y\DiceyA11y.exe --started-by-game` minimized and without activation
(`SW_SHOWMINNOACTIVE`, new console), and it attaches to the running game. Started through
the launcher or Steam's launch options the companion already exists and nothing happens.
`--started-by-game` keeps an error from waiting on Enter in a console nobody sees.
`DICEYA11Y_NO_AUTOSTART=1` turns it off for development. Verified 2026-10-09 through Steam:
the game kept focus throughout, and Tab on the chooser was swallowed. It cannot help after a
game update: Steam's own `lime.ndll` is back then, and only the launcher started first
repairs it, so the launch options stay recommended.

### Facts about this hxcpp build that cost time

- `val_type` reports **8 for an instance of a class**, and `4` for both anonymous objects
  *and Class objects*. hxcpp's header calls 8 "valtClass", which is misleading.
- A dynamic field read does **not** run property getters. The bridge falls back to
  `get_<name>()` when a field reads null (needed for `Game.player`, `Game.monster`).
- `Type.getClassFields` is stripped from this build, so **statics cannot be listed**.
  They are found by trying names: `tools/bridge.py probe "{Class}" words.txt`, with a word
  list cut from the exe's string table. `Type.getInstanceFields`, `createInstance` and
  `getClassName` are present.
- The exe embeds a `pkg.Class.method` string for every function (stack frames): a
  complete class and method inventory, though not field names.
- Scene classes (`states.*`) keep **all state in statics**; the scene instances in
  `haxegon.Scene.scenelist` have no fields.
- MSVC accepts export forwarders only as `#pragma comment(linker, "/export:a=b.a")`. The
  same forwarders in a `.def`, a response file or on the command line fail as unresolved
  externals. `build.ps1` therefore generates `forwards.h`.
- Build with `/EHa`: Haxe exceptions are C++ exceptions and a bad pointer is an SEH fault;
  `catch (...)` must stop both or a bad request takes the game down.

### Protocol

One request per line, `id TAB command TAB argument [TAB extra]`; reply `id TAB result`,
where a result starting with `!` is an error. Up to four clients at once (the companion
plus developer tools). Commands: `eval`, `batch` (same frame), `dump`, `pluck` (paths
over every element of an array, one request), `stagetext`, `iter`, `set`, `seti`,
`members`, `probe`, `peek`/`adopt` (raw layout work), `ping`.

Expressions: `{pkg.Class}` class, `#12` handle (`#0` = Lime application), `.field`,
`[index]` or `["key"]`, `(args)` call, literals, `[a, b]` array literal.
Values: `n`, `i:`, `f:`, `b:`, `s:`, `o:#h:Class`, `c:#h:Class`, `a:#h:len`, `fn:#h:n`,
`e:#h:Name`. Handles live in a 16384-slot ring and expire; never keep one across polls.

---

## 4. Input: the virtual gamepad

`GamepadManager.gamepads` holds a `GamepadState` per connected pad and the game folds
them into `GamepadManager.global` every frame (writing to `global` directly is
overwritten — measured). The companion pushes a `GamepadState` created with
`Type.createInstance(GamepadState, [])` (no Lime gamepad behind it, `gamepad == null`,
which is also how it finds its own slot again) and calls `onButtonDown(n)` /
`onButtonUp(n)` / `onAxisMove(axis, value)` on it — exactly what Lime's events do.

Button numbers are Lime's `GamepadButton`: A0 B1 X2 Y3 Back4 Start6 LB9 RB10 Up11 Down12
Left13 Right14. Axes: 0/1 left stick, 2/3 right stick.

Keys are held and released on the pad as pressed, so the game's own hold-to-repeat
applies. The keyboard hook swallows them, so nothing acts twice. Default map: arrows =
d-pad, Enter/Space = A, Escape = B, E = X, R = Y, Q/W = shoulders, F11 = Start,
Backspace = Back. Space is A everywhere but
the map (there it recentres the map cursor); comma, period and P exist only for the map and
never reach the pad. Tab / Shift+Tab are the mod's own (`NavKey.GroupNext/GroupPrevious`): in
battle they move between the board's rows and wrap (§6). Every battle item fills the item review
list with its details plus keyword lines (`StatusKeywords`: the status effects behind the icons
in the card's raw text, from `data/text/statuseffects.csv`, translated by the game). In battle
the tooltips are no longer put on the item list: the limit break's tooltip read as if it
belonged to whatever card was focused.
Left Control stops speech through `HotkeyHook.BindObserved`: the hook runs the action and
passes the key on, so it is still the Control of Ctrl+D and Alt+Tab.
**What the hook swallows.** It is a low-level (system-wide) hook because the game is a native
SDL window the companion cannot reach into, but it only acts while the game window is in front
(`ScopeHotkeysToGame`). Even there, a key held with Alt, the Windows key, or the screen
reader's key (Insert or Caps Lock) is never taken: those count as Alt in the chord, which
nothing binds (as Command does on the Mac). Players reported the mod "took the whole keyboard":
Win+Tab, Win+arrows and NVDA+Up/Tab/F12 died in the game, and Win+E ended the turn. Insert and
Caps Lock are tracked by the hook itself, because the screen reader swallows them in its own
hook (after ours: the most recently installed low-level hook runs first), so Windows never
records them as held and `GetAsyncKeyState` says up. Not tested with a real key press: the dev
pipe bypasses the hook. A capture inside the game (the bridge subclassing the SDL window) would
remove the system-wide hook altogether, but it means native code and protocol changes, and
the Mac would still need its event tap. It was judged not worth the risk (2026-10-06).
Ctrl+D / Ctrl+H / Ctrl+E read dice, health and enemy health. The title's own
"(Esc) Options" hint is therefore wrong under the mod; `StageCleaner` rewrites it to F11.

**The player's own controller (`Input/ControllerInput.cs`, 2026-10-15).** Left with the game, a
real pad drove the game's navigation directly: none of the mod's helpers (card list, map cursor,
Tab groups, review keys) existed on it, and speech never interrupted, because `NoteInput` only
ran for keys (a player reported a long queue when moving fast). The mod now takes the pad: the
real `GamepadState` (the one whose `gamepad` is not null) is parked in the virtual pad's
`rumble.inputgamepad` (a typed `GamepadState` slot nothing else writes; handles cannot outlive a
request) and spliced out of `GamepadManager.gamepads`. Lime's listeners still write into it,
the game no longer folds it, and its `internal_justpressed` is no longer cleared at the end of
the frame, so it latches until the mod clears it (`seti`): a tap shorter than a read is kept.
A reader thread reads it every frame (one batch: pressed, justpressed, six axes,
`gamepad.connected`) and turns it into `PadControl` downs and ups, which `Program.OnController`
runs on the key action queue through `NavDown`/`NavUp`, so every press interrupts as a key does.
Back is a shift key: tapped alone it is Back, held it turns the other buttons into the reading
keys (layout in `Program.BindController` and the README). `Strings.PadMode` (on with any
controller press, off with any key the hook takes) makes `Strings.T` prefer the `.pad` twin of a
line (`Strings.Pad.cs`, `"<key>.pad"` in `Locale/*.json`), so prompts say "press A". On a clean
exit the pad is pushed back into the game's list. All of this was verified with a pad faked
through Lime itself: `tools/fakepad.py connect` (`Gamepad.__connect(99)`, the game's
`onGamepadConnect` adds its state) and `press A Down RT` (`onButtonDown.dispatch(n)`,
`onAxisMove.dispatch(axis, v)`), which is the path SDL's events take. **Not yet tried with a
physical controller**, nor through Steam Input.

**Both stick axes must be set in the same frame** (one `batch`). With x set a frame
before y the game reads a horizontal push and walks to the wrong map node (seen).

---

## 5. Reading the screen

- **Focus**: `ButtonGamepadNavigation.activebutton` (`label`, `x`, `y`) and
  `buttonrecords`. Labels are internal keys → `MyLocale.translate`. Each button appears
  twice (this frame and last), a few pixels apart while it slides in.
- **Text**: every visible `starling.text.TextField` under `Screen.stage` (`_text`, `__x`,
  `__y`, `_textBounds`). `stagetext` walks it natively. Text revealed gradually reports
  empty bounds. Off-canvas text is mid-animation and is ignored.
- `StageWatcher` builds paragraphs (stacked lines sharing a left edge or a centre, never
  merging a control's label) and reports what is new once the stage has been still for
  ~320 ms. "New" is by content, not position. A paragraph that grew a line yields only
  the new line.
- `StageCleaner` handles the game's markup: layout/colour/size tags dropped, `[x_button]`
  glyphs become the bound key, `[gold]12` becomes "12 gold", `[comma]`, language-name
  images, and stick wording rewritten to arrow keys per language. Whatever depends on the
  game's own words is a per-language table, `StageCleaner.Wording.cs`, read from each
  `data/text/locale/<code>/*.csv`: the words that already name a unit after `[heart]5` /
  `[gold]5` (so no "2 points de vie PV"), unit abbreviations said in full ("PV", "PS", "PZ",
  "PO"; none for ja/ko, which say HP), the damage word after an element icon, and the HUD's
  "TURN". "Deal [fire]5 damage" is the only place the element is stated, so `damage.<element>`
  is said in place of the game's damage word, which it gets as `{0}` ("{0} огнём": "5 урона
  огнём", the game's case kept). Polish puts the word first ("obrażenia [fire]5"). Some
  translations drop the damage word ("Fa [fire]6[;]" in Catalan): those lose the element.
  `DiceyA11y.exe --textaudit "<game>" [--examples N] [--show <regex>]` cleans every cell of
  every language and counts leftover markup, units said twice, abbreviations, lost
  elements and English from the mod (2026-12-13: 0 everywhere but the dropped damage words
  and the raw names of unknown placeholders such as `<slotdoubles>`).

### The cost of reading, and the frame cache

A request is answered on the game's next frame, so **sequential requests cost a frame
each** (measured: 30 evals one after another 461 ms, the same 30 sent together 19 ms; the
bridge serves up to 64 per tick). A battle poll makes ~27 requests, which used to mean a
poll of 450 ms and over a second from an arrow key to speech. `BridgeClient.OpenScope`
fixes that without touching the handlers: inside a scope every pure read is remembered,
and the poll's scope first sends, all at once, the reads the previous poll made. Rules
that follow from it:

- A read is only replayed if it is pure: no `(` except the whitelisted getters in
  `BridgeClient.PureCalls`, no handles except `#0`. Add a getter there before using it in
  a poll. Any other request empties the cache (something is about to change).
- A read that must be instant when the player presses a key has to be made on *every*
  poll, not only when the cursor moves, or it will not be in the prefetch. That is why
  `CombatHandler.OnPoll` describes the selected card each time and throws it away.
- Learned lists are kept **per key** (`poll:<scene>`, `key:<scene>`): a key press has a
  learning scope of its own, so the handler's reads (card list, floor) cost one frame. With
  one shared list the two scopes wiped each other and every poll after an arrow key cost
  600 ms (measured 2026-09-22, then fixed: 3-20 ms after the first key on a screen).
- The poll loop waits on `_wake` (20 ms) and a key press sets it, so what the key changed is
  read on the very next frame instead of after the pause.
- `tools/latency.py Right Left ...` measures key-to-speech; `tools/bridgeperf.py` the raw
  round trip; the log says `Slow poll` with the reads that were not sent ahead. Set
  `DICEY_LOG` to the installed copy's log when testing that one.

### Review lists (`BufferManager`)

The first list, *item*, follows focus: `ctx.FocusItem(lines)` fills it and makes it the
current list (silently), with the screen's tooltips on top. Then events, player (health,
gold, level, statuses), your cards, enemy cards, dice (only dice still free: not assigned,
not `consumed`), status effects. Help is hidden except between F1 and moving off it.

### Generic fallback (`ScreenHandler`)

Every scene without a dedicated handler gets: its name, its text, the focused control;
on focus change the label (plus same-row text and role for sliders, state for known
checkboxes); any text that newly appears. This is what reads the title, options,
credits, cutscenes, item pickup, character select, episode select and the end-of-run
screen today. Rules learned from the second play-test:

- **Speech order.** Focus echoes go through the priority queue and jump ahead of events.
  A focus echo made in the same poll as newly read text goes through `SayAfterEvents`
  (events queue, not recorded) so "You get an extra dice" is heard before "Take".
- **The same caption at another place** is only news once it rests and its old place is
  empty (`SameButtonMoving`, `ButtonAt`): a popup sliding away with its OK still focused was
  heard as "Ok, 1 of 2. Ok, 1 of 2. Ok" (FocusKey carries the position while twins exist).
- **A lone button is what Enter does**: `PressEnterTo` says "Press Enter to take" / "Pulsa
  Intro para coger"; short labels stay "Ok, press Enter".
- Tutorial lines that point at the screen get the key appended (`TutorialHints`: R for the
  inventory, Tab for the enemy's moves), matched on the cleaned text (spaces ignored) in all
  21 languages, the lines copied from each `cutscenes.csv`.
- **The mod's own words** follow `MyLocale.currentlanguage`: English and Spanish in
  `Core/Strings.cs`, the controller twins in `Strings.Pad.cs`, every other language in
  `companion/Locale/<code>.json` (embedded; machine translated 2026-10-15, keys = the English
  keys plus `<key>.pad`). Players heard English mixed into their language before. A missing line
  falls back to English; `--selftest` checks every table's placeholders against English.
- **"N of M" is reading order** (`ScreenMonitor.ReadingOrder`): rows top to bottom, a row
  spanning 150 px (staggered buttons under cards), but a button stacked in its own column
  closer than that only shares a row with buttons level with it. The language chooser (two
  columns, rows 120 apart) was numbered 2, 4, 7, 9, 8, 12... by the old pairwise sort (fixed
  2026-10-09). There the game's Down from the left column goes to Play; Start Windowed /
  Fullscreen are reached from the right column only (the game's navigation, not the mod's).
  A first-run report of "a bug right after picking English" did not reproduce (fresh save,
  installed v1.2.1, through the intro cutscene); `diceylanguage.json` in the save folder
  holds the choice, delete it to get the chooser back (or set `languageselected` to
  `"false"`). **Tab on that first-run chooser crashes the unmodded game** (verified
  2026-10-09 with the original Lime and no mods folder): `Screen.startupdate` takes Tab as
  a language change, `Title.reloadassets` asks `ProgressTracking.isunlocked`, and the save
  is not loaded yet, so it hits a null reference. The companion's hook swallows Tab, so this
  only bites when the companion is not running, which is why the bridge now starts it (§3).
- The map's node prompts ("MEJORAR", "ABRIR", "A LUCHAR") are drawn text, not nav buttons:
  `activebutton` is null there, and they are read as paragraphs.

---

## 6. Screens with their own handler

**Map (`DungeonHandler`)** — `states.Dungeon.playerposition` and
`floor[Game.currentfloor].nodes` are `elements.GraphNode`s: `x`, `y`, `type`
(`elements.DungeonBlockType`), `enemytemplate.name`, `visited`, `connections`.
Arriving on a node does nothing; A acts on it. **The d-pad cannot reach every neighbour**:
neighbours are diagonal, "up" ties between up-left and up-right, and on a tie the game
does not move. A 100 ms stick push at the exact angle moves one step to exactly that
node. So the mod owns movement here, through a cursor of its own that never moves the
player. Paths run in exactly six directions ((+-480, +-240) and (0, +-480); counted with
`tools/mapoffsets.py`), so a node has at most one neighbour in each, and the arrows follow
paths only: Up/Down take the straight path if there is one, otherwise any arrow takes the
single path on its side, and with two paths on that side both are named and the other pair
of arrows picks (`_fork`). Direction words go by the signs of the offset, not its angle, so
"up right" is always Up and Right in either order. (A first version searched a cone for
the nearest node; an exit spoken as "up right" lies 27 degrees above the horizontal and did
not answer to Up, which the player rightly called unreliable.) Comma/period cycle the points
of interest (non-empty spaces: the player's own space first when something is on it - left out,
a player who reached the exit and looked around had to walk away to find it again - then exits, then the rest with Dijkstra routes that avoid
fights; empty neighbours were once in the cycle and sounded like "empty spaces marked as
POIs"), Space snaps the cursor back and says the player's exits (players got lost and asked for
"what is around me"), M marks the space under the cursor and G jumps the cursor to the mark
(`_mark` = "floor|node", so another floor ignores it; named only in the cursor's own
description, not in every step of a walk), P walks to the cursor one stick push per landed step
(any key, a menu or a blocking enemy ends it), Enter walks when the cursor is one step away
and is the game's A on the player's own node. An enemy blocks onward movement until fought;
a step that goes nowhere is announced, and when the block is an enemy the cursor snaps to
the player's space (`_blockedOn`) so Enter is the fight, not "that is 3 steps away". (This replaced a Left/Right-destination, Up-to-step scheme
after the first blind play-test.) Chest contents (`GraphNode.item`) are deliberately never spoken:
they are not shown on screen. A used stop changes type: an opened chest and a beaten enemy
become EMPTY (seen 2026-10-16), so the comma/period cycle is what is left on the floor. The
first map of a session says once that comma/period, Space and F1 exist (`map.hint`): a
play-test showed players walking whole floors by the arrows alone, not knowing them.

**Battle (`CombatHandler` + `BattleNarrator`; one class in five files, listed at the top of
`CombatHandler.cs`)** — `states.Combat` statics: `gamepad_selectedequipment` (cursor on a card),
`gamepad_dicemode`, `gamepad_hoverdice`, `state` (`playerturn:allocatedice`, `monsterturn:...`),
`turn` (`player` / `monster`), `previewingequipment`. The game's own flow: d-pad between cards → A
→ choose dice → A plays it; B backs out; X ends the turn; right stick up (held) shows the enemy's
cards.

**The board (`CombatBoard.cs`, 2026-12-13).** A play-tester asked for the freedom a sighted player
has: dice and cards in view at once, and a move started from either side ("my dice change every
turn, so I start from them"). The battle is six rows: the enemy (name, health, dice, its innate
abilities from `elements.Innate.description(key)` translated by the game, then its statuses), the
enemy's cards (from the card objects), your cards, your dice, you, and your actions (limit break =
RB, a Reunion skill panel = Y, the Jester's discard = Y, the Witch's throw = Y, end turn = X, flee
= Back: Enter taps the button). Up / Down change row without wrapping (an edge says the row
again), Tab / Shift+Tab wrap; Left / Right move along a row; every item says "n of m"; Ctrl+Up has
the details (a dice lists the cards it fits and does not fit). Enter on a card or a dice holds it
and goes to the other row, starting on the first item that fits; Enter there plays the pair;
Escape puts it back. Off the player's turn the rows are only read (your cards then come from the
narrator's last reading). What the board does to the game, all verified live:
- **The card cursor is written**, `gamepad_selectedequipment = Game.player.equipment[i]`, with the
  game's own click (`{audio.AudioControl}.play("gamepad_equipment_move")`), in one frame
  (`BridgeClient.RequestAll`). This replaced the old card list, which pressed the game's d-pad and
  waited: stacked cards needing `gamepad_preferredrow`, retries, presses landing late, and the
  "Right clicked twice and skipped the Shovel" report of 2026-10-22 all went with it. The Jester's
  hand keeps a cursor of its own, `gamepad_deckcolumn` (her place in the hand, left to right), and
  puts `gamepad_selectedequipment` back to it every frame: both are written. A card the game still
  refuses puts the cursor back where it was; the next poll notices (`_expect`) and leaves the card
  out for the turn. A cursor the game moved itself (a new turn) is not a refusal. In mouse control
  mode `ControlMode.notifyGamepadInput()` goes first.
- **A dice is played with the mouse's drop.** The dice is carried over the card (`x` / `y` so that
  its centre is inside the card, `Dice.istargetting`: the first open `slotpositions` entry plus
  `Game.dicexoffset` / `diceyoffset`, else the card's middle) and `Combat.dropdiceonequipment(dice,
  card)` plays it with every rule a drop has. It does nothing unless the dice is over the card,
  and nothing for a dice the card refuses (the dice then stays where it was put, so the mod takes
  it home: `LowerDie`). While the dice is over the card the card's panel draws the game's own
  preview (`equipmentpanel.description[k].textfield._text`, "Do 6 damage", localized, every
  modifier in), which is what a held pair says. The Thief's stolen-card panel and the Reunion
  Thief's and Witch's panels are dropped on `Fighter.stolencard`.
- **Whether a dice fits** is `Combat.dicematchesslot(value, slot)` on each open slot (the game's
  rule: no to 1 on EVEN, no to 4 on MAX3). `isdicevalidonequipment` is not that test: it said yes to
  a 1 on an even-only card and no to every dice on the Witch's book. Once one dice is on a DOUBLES
  card, only the same number fits. A COMBINATION slot answers for itself:
  `elements.Combination.acceptsdicevalue(value, card)` is the place the value would fill, -1 for
  none (its string, `Combination.getstring(card)`, marks filled places "_"; the dice placed are kept
  there, not in `assigneddice`, whose one entry stays null, so "needs 1 more" counts the "_").
  Countdowns take any dice; a shocked card takes what `CardText.ShockAccepts` says; the Witch's
  book only the numbers of its written, available pages.
- **A burning dice** costs its health when picked up (`Dice.applyburntoowner()`, which the game
  calls on a grab): the mod calls it right before the drop. The drop alone put the fire out for
  free (seen 2026-12-13).
- **After a drop**: a countdown card says what is left; a two-slot card with one dice says "needs 1
  more" (card first, the card stays held); a shocked card freed by one dice (`shockedsetting` 1
  before the drop; the game clears it a few frames later) says so; a card the game wants fired
  with a second A (Reunion Warrior, `Combat.canmanualfire(card)`) says "loaded, Enter plays it" and
  the card row becomes current. A used card slides away over its neighbours, so the poll waits
  450 ms for the stage before naming where the game put the cursor.
- **Never write `gamepad_hoverdice` or `gamepad_selecteddice`.** They revert, and writing
  `gamepad_selecteddice` made the game copy one dice's face onto another (a 6 became a second 5).
- **Speed.** The poll reads the whole board (`ReadBoard`: cards, dice, what fits where) and the
  other rows on every pass; the reads go out together (§5), so a key speaks from a snapshot at most
  400 ms old unless the board itself changed (`_boardGeneration`), then sends its writes in one
  frame. Measured 2026-12-13: 2-75 ms per key on every row, from 250-390 ms when each key read and
  wrote one request at a time.
- **The game keeps the keys** in its own dice mode, in `gamepad_buttonmode`, under the prompts and
  the pause menu, during the Witch's slot choice, and when several buttons are up (jackpot prizes,
  the six request dice). Under a tutorial or speech box Enter and Escape are the game's (the
  tutorial waits for its own steps: A on the Sword, A on a dice); the arrows still browse. The
  tutorial's first fight was played through on a fresh save this way (2026-12-13).
- **The Witch** throws a dice with Y (`Game.throwdice`; a strip of its own under the book, "THROW
  DICE (Y): Do 1 damage", while `SpellbookPublic.canthrowdice`). Her book never takes the number of
  an empty page ("Dice doesn't fit!"), and a dice dropped over the strip did nothing. Y threw the
  lowest dice both times it was tried: **HYPOTHESIS** that it always does.
- **The Reunion Robot plays with coins** (`Rules.reunioncoinmode`, `Screens/Coins.cs`): a coin is
  a dice, tails odd and heads even, silver 1-2 and gold 5-6 (Equipment.hx's coin-mode messages).
  Only the player's dice are coins (the enemy rolled 5, 4, 6, 4) and only cards named "...@coin"
  have coin slots ("NEEDS MATCH" is COMBINATION "77": any coin, then the rest must match it).
  Its panel (skillcard `robot_flip`, `RobotFlipPanel`) flips a coin into a heads or a tails row
  (`Fighter.coins_heads` / `coins_tails` against `Reunion.getheadstarget(fighter)` /
  `gettailstarget(fighter)`, 2 each); one too many is an error and the other cards leave for the
  turn; both full is a jackpot (`roll_jackpot > 0`) and the panel becomes the Jackpot card,
  `Fighter.stolencard` ("Jackpot@coin": a silver coin, 1 damage, the coin turns gold, reusable).
  `dropdiceonequipment` on the panel's own equipment did nothing; on `stolencard` it plays. The
  card is made a few frames after `roll_jackpot` is set: read at once, its text was empty, so the
  narrator waits for it (`AnnounceJackpot`, at most 1.5 s). The turn starts with no coins at all.
- **The finale (Backstage, `Rules.monstermode`)**: quickstart `character=Backstage enemy=Frog`
  starts one without unlocking it. The party is `elements.Monstermode.cardlist`; the switch card
  (skillcard `switchfighter`, once per turn: `switchesthisturn` / `maxswitches`) is passed by the
  game's cursor while the party has one fighter ("LAST FIGHTER") or the switch is spent, so the
  board leaves it out then and the You row says it. Enter on it opens a chooser
  (`Monstermode.mode` "selection", else "monster"): the cards become one per fighter
  (`equipment[i].monstercard`: name, hp, maxhp). Its cursor scrolls and puts back a written one
  within a second, so the game keeps the keys there and the mod reads the fighter from state
  (`AnnounceChooser`); B does nothing (no way back once open). Choosing swaps health and cards:
  the narrator says nothing until the name changes ("You now fight as Frog"); "You take 12 damage"
  was heard before that. The finale's fights open with speech boxes (Enter goes on); the cards
  row read during them comes from the narrator and leaves the switch card out the same way.
- **An empty row** says a line of its own ("No dice left", "No coins left", "No cards left", "The
  enemy has no cards."): a shared "{0}: none" could not agree with the row's noun ("Vos pièces :
  aucun").
- **The Jester's discard** is offered only while the game has the button: `DeckPublic.snapbutton`,
  not `DeckPublic.deckbuilderstyle` (the Reunion Jester has no discard), and
  `elements.Deck.matchingcards()` (callable).
- Tested per character with `tools/boardtest.sh` (rows, both orders, Escape, a drop): Warrior,
  Thief, Robot (Calculate, jackpot, countdown), Inventor (gadget, Spanner), Witch (book, slots,
  throw), Jester (hand, discard); all six Reunion contestants (Warrior loaded card and skill, Thief
  loaned card and steal, Witch panel, Jester deckbuilder hand and Draw 3, Robot coins, flips,
  error, jackpot and "needs match", Inventor rust and gadget); the Halloween Warrior, Inventor and
  Witch; the finale's chooser both ways; in French, German, Japanese and Russian (the finale and
  the Reunion Robot's coins also in French).
Card name and
text are read off the stage from inside the card's rectangle (localized, live values);
dice slots are pictures and come from `Equipment.slots` (`elements.DiceSlotType`).
Narration diffs `Game.player` / `Game.monster` each poll. A blind dice is never read out.
Also narrated: what the enemy rolled (`monsterturn:*`, once its pool settles), the dice
each of its cards was played with, and each dice it puts on a countdown card ("puts 3 on
Spiky Potion, 3 left" / ": ready"; the number left is `remainingcountdown - reducecountdownby`,
because the card ticks down one step every 0.12 s after the dice is spent); a status moving from the fighter onto cards as one event
per card ("Sword shocked", "Sword weakened": cards are matched by name without the "-"
modifier, so no lost/gained pair); a dice that fits no open slot of the chosen card is
"not available for <card>" (`Fits`, the game's `Combat.dicematchesslot`). After E the
state stays `playerturn:allocatedice` for ~2 s while cards slide away: the cursor is kept
quiet for that time. A textbox is open when `Tutorial.textboxes[*].actualtextbox.dismissed` is
false or `Art.textboxmap` has keys (seen open for the tutorial and Madison's speech, 2026-12-13). The pause menu over a battle silences the
card cursor entirely (`_paused`); its buttons stay registered for a moment after Continue, so
`AnnounceChoices` ignores labels seen while paused and the 1.5 s after it closes (it once said
"Choose a prize: Continue, Options, Back to title"). A status that appears on a fighter is
explained once per battle with its own rules text (`StatusInfo.Description`, from
`status[i].description`): "You frozen" alone told the player nothing.

**After a battle (`LevelUpHandler`)** — the base poll is skipped for 0.6-1.5 s when a choice
state begins (its heading slides in after its buttons register: "Take" was heard before
"Choose a reward!"), from the Inventor's A on a gadget until the state moves on (the chosen
buttons stay focused while sliding away and were re-read as "1 of 6"; then "X destroyed. Your
new gadget is Y" is said), and in `finished`. The drawn "LEVEL UP" is muted after the mod's own
"Level up!". Rewards are drawn as star and coin pictures, so
`LevelUpScreen.lastbattleexpreward`, `lastbattlegoldreward`, `nextlevelexp` are read (once
`giveexp` is 0, or the "to next level" figure is stale). `state` walks `gainxp` →
`chooserequiredrewards` → `chooseoptionalrewards` → (`inventorgadgets`) → `finished`. What
is on offer is `leveluprewards` filtered to `Game.player.level`.

**Cards anywhere (`CardText`, `CardScreenHandler`)** — a card is described from the
`elements.Equipment` object: name + `namemodifier`, rules text, `slots`. Rules text comes
from `equipmentpanel.description[i].textfield._text` (what the card's panel last drew:
the only place an upgrade's "+ 1" exists) and falls back to
`MyLocale.translatearray(card.fulldescription)`; by name alone,
`Gamedata.getequipmenttemplate(name).fulldescription`. `CardScreenHandler` mutes card
faces on the stage, reads cards whole, and ties the focused button to the card whose
x-span contains it (the game's own rule in `Equipment.showgamepadhighlight`). Built on it:
`PickupHandler`, `ShopHandler` (prices exist only as drawn text under each card; wares that
are not cards, an apple or an upgrade coupon, have no `equipment`: their caption is the ware's
`textfield[0].textfield._text`, centred at `textfield[0]._x` over its Buy button),
`LevelUpHandler`, `BarterHandler`.

**Grids without buttons** — `BackpackHandler` (`states.Backpack.gamepad_column/row/
inbackpack`, `Inventory.backpack` / `Inventory.equipmentslots`, `getitem(c,r).equipment`,
held card `Game.active_collectible`; equipped is 3x2, the backpack 4x5; a large card,
`Equipment.size` 2, is stored in `contents[c][top]` only while `getitem(c, top+1)` returns it
too, and the game's cursor reaches its lower half by Up's wrap, so both halves are "column 1,
rows 1 and 2" and moving between them says "Still Sword": a player heard one Sword as two
slots), `BlacksmithHandler` (same cursor, `upgradefrom`,
`upgradedversion`, result popup = `numbought > 0`), `SpellbookHandler`
(`ViewSpellbook.selectedspellindex`, `selectedequipment`, `precastequipment`,
`elements.Spellbook.spells`), `DeckHandler` (`ViewDeck.targetscrollposition`; the card is
read off the middle column of the stage), `ChallengeHandler` (`currentmonsterindex`; the enemy and "n of 53" are said from state as
the index changes, the drawn task once the stage is still: waiting for the stage first cost
530 ms an arrow and players called the menu sluggish; now ~70 ms, the task ~450 ms).
**The Witch's spell pickup** (`PickupHandler`, `PickupEquipment.witchmode`): the book is drawn
on the right and Up/Down move `ViewSpellbook.selectedspellindex` over its six pages; no nav
button exists (A Learn spell, B Ignore it, LB the upgraded preview, told apart only by the "+"
on the drawn title since `witchupgradeditem` sits where the found card is). Pages are spoken
"Page 5 of 6, empty. Enter writes Nudge here"; the page text on the stage is muted. Read as
loose text before, empty pages were silent and a player could not put a spell on page 5.

**Screens the mod had to extend** — `ModsHandler` adds a virtual list because the game's
mod lists are mouse-only (it edits `Modmode.modlist` / `loadlist`, which the screen
redraws from). `ProgressEditorHandler` names the dice toggles whose label is only
`diceradio<x>_<y>`.

**Characters in battle** (all in `CombatHandler` / `BattleNarrator`):

| Character | What the game does | Where it lives |
|---|---|---|
| Thief | third card is a placeholder (`skillcard == "stolencard"`); the real card is `Game.player.stolencard` | `DescribeCard`, narrator "You stole X" |
| Robot | panel card `robot_calculate`: A on it sets `gamepad_buttonmode` and focuses its buttons; `Fighter.roll_total / roll_target / roll_error` | narrator CPU lines, `ButtonDetail` reads a button's effect from under it |
| Inventor | panel card `inventor`, a button named after the gadget; after each fight LevelUpScreen state `inventorgadgets` (`Equipment.gadget`) | `LevelUpHandler` |
| Witch | panel card `witch` takes any dice: page n of `elements.Spellbook.spells` is summoned, else 1 damage; then `Combat.selectspellslotmode` + `gamepad_selectedslot` over `Spellbook.equipmentslots` | `DescribeSpellbook`, `AnnounceSpellSlot` |
| Jester | `Fighter.layout == DECK`; `Fighter.equipment` also holds played cards parked off screen (`ty`), the hand is what is ready and on screen; next up = end of `elements.Deck.drawpile`; Y discards matching cards | narrator "You draw", `DescribeDeck` |

Other battle facts found later: the finale's switch-fighter card (`skillcard ==
"switchfighter"`) opens a chooser whose "Choose" caption is registered as a button only for
the focused fighter; a change of `Game.player.name` mid-battle (finale switch, Bear Potion)
is announced as "You now fight as X". Reunion: skill panels (`*reunion` skillcards) are fired
with Y, and **the cursor does land on them** (an earlier note here said never): the Thief's shows
`Fighter.stolencard`, an enemy card played like his own (`ShowsStolenCard`); the Witch's takes
a dice ("requires 5"); the Warrior's refuses the cursor while he has a card to play and gets
it from the game once he has none; the Warrior's cards need a second A to fire once loaded (manual fire); workout cards
use slot type COMBINATION, whose dice come from `elements.Combination.getstring(card)`.
Names tagged by level packs ("Bump@reunionspacemarine") are translated by the part before @.

What is drawn and now read (audit of the published source, 2026-09-29, each verified live):
- **Covered cards** (`CardText.ShockText`): `shockedsetting`, `shockedtype`, `shocked_needstotal`,
  `shocked_remainingcountdown`, `shocked_assigneddice`. NORMAL/EVEN/ODD/REQUIREn = shock (the type
  follows `Rules.shocktype`), setting 2 = Silence (two dice), SKILL = "Shocked?" (the game registers
  an "Unshock, lose 3 hp" button; the mod prefixes the card's name), COUNTDOWN = "Poison?",
  MUSTEQUAL = two dice to a total. The board's `Fits` follows the shock slot. A covered card is read as
  name + requirement only: the caption and the rust counter are not drawn over the panel.
- **Rust** (`totalusesremaining`, `Rules.inventor_equipmentrust`): uses left, > 12 drawn blank;
  1 -> -1 is "X rusted away".
- **Robot locks** (`locked`, `unlocked` = `Fighter.roll_totaldice`, `unlockedthisturn`): dice rolled
  this turn, not the CPU total. The HUD hides the dice count when `usecpuinsteadofdice`.
- **Dice**: `alternateburn` ("Burn?"), `priority` ("Locked?", must be used first),
  `Rules.burningdicecost` (the "Cost 2" under a burning dice).
- **Statuses** are read by `_displayvalue` (what the icon shows): spent statuses keep showing 1 until
  cleanup, "Locked?" keeps counting priority dice at value 0.
- **HUD**: `hassuper` ("Super Frog"), `dice` + `extradice` + `bonusdice` ("x2 (+1)"), and a covered
  health bar (statuses `alternate_blind`, `cannotseeenemyhealth`: "Blind", "???") is never spoken.
- **Witch**: `Spell.requirements` (two entries = double spell), `requirementsmatched[0]` (not
  counted when `requirementsmatched_usedblinddice`), `Spellbook.spells_availablethisturn`
  ("Unavailable", dice refused), `Spellbook.upgradedslots`.

Other screens added late: `RemixHandler` (in challenge mode, the Halloween Special's fixed rules,
`state` is `challenge_N` and there is nothing to choose: read as an ordinary screen;
`Remixstate.remixoptions`, `highlightedremix`,
`previewmode` when opened from the map with X), `FinaleSelectHandler` (`charlist`,
`characterselection`), `InventoryFullHandler`, and a generic rule in `ScreenHandler`:
several buttons with the same caption in a row each read the text in their column first.
`EpisodeSelectHandler` (`Episodestate.selecteddoor`, `episodespage`/`totalpages`, `episodeavailable[level-1]`, `getepisodebehinddoor(i)` = episode of level page*6+i+1, `character.name`): locked doors are skipped by the game's cursor, so the entry names them with what opens them. From `ProgressTracking.isunlocked` in the exe: episodes 2-3 need `episodes` (five contestants played), episodes 4/5/6 need `<char>_ateliminationround`/`_atparalleluniverse`/`_atremix` = `numepisodeswon(char) >= 2/3/4` (per contestant). The "Extra Episodes" page exists only when a mod gives a contestant more than six; RB/LB (W/Q) turn it. `DeckHandler` also serves `ViewParty` and `ViewTraining`; `BlacksmithHandler` also serves
`states.Copyshop`.

Test shortcuts that froze the game (never the mod): quickstart `enemy=Jester` (native
"Cannot find fighter template" box; enemy names are template names such as Frog, Slime), `createladyluck()` in a normal episode,
fleeing from a fight reached by teleport, calling `changescene()` or `Modmode.popupOkay`
by hand, quickstart `character=Bear`. Any node type can be made with
`floor[k].updatenodedata(node, {elements.GraphNodeData}.createcopyshop())` and friends; a
full inventory with `states.PickupEquipment.spaceinequipment/spaceinbackpack = false`; late
episodes by editing a *test* save so every `episode_*_win` is 1.
**Crashes caused by tests, not the mod:** writing `burn = true` on a dice (its burn text graphic
is null, Dice.hx 539) or `shockedsetting` on a card (EquipmentPanel.drawshock). Go through the game:
`{Game}.player.addstatus("fire", 1)` during the *enemy's* turn (statuses added on your own turn
are removed at its end), `equipment[i].animate("silence" | "shock" | "alternate_shock")`, and
`equipment[i].create("Ruby Weapon")` to turn a card into another. A crash leaves a "Dicey
Dungeons crashed :(" box and a report in `<game>\log\errors`.

Input facts found last: in **mouse control mode** (at launch, after any mouse movement)
the first press of Start is swallowed, so `ScreenMonitor.WakeGamepadMode` calls
`ControlMode.notifyGamepadInput()` before a key is delivered. A **synthetic mouse click**
works through OpenFL's stage: `#0.parent.window.stage.__onMouse("mouseMove"|"mouseDown"|
"mouseUp", x, y, 0)` in window pixels (canvas 3840x2160 scaled to fit and centred); the
screen cursor (Ctrl+PageDown/PageUp, Ctrl+Enter) is built on it. Tooltips live in
`displayobjects.TooltipManager.tooltips` (StringMap of Tooltip, `translatedtext` lines).
Reunion Thief steal = Y, recorded in `Reunion.thiefcard_selected`. The Robot's request panel
registers six buttons all labelled `dicebutton` (1 2 / 3 4 / 5 6).

Limit break: RB opens `displayobjects.LimitBreakPrompt.showing`, A activates, B cancels.
Flee: Back opens `Combat.flee_showprompt`. The pause overlay is
`states.Settings.screens.length > 0`.

Static *functions* of some classes (`elements.Spellbook`, some of `elements.Deck`) are not
callable through reflection ("not a function") although their static *variables* are
(`elements.Deck.matchingcards()` is callable: seen 2026-12-13);
`states.Settings.isopen()`, `MyLocale.translate*`, `Gamedata.getequipmenttemplate`,
`ProgressTracking.numepisodeswon` are callable.

---

## 7. Pitfalls found the hard way

- **The installer once destroyed the backup of the real `lime.ndll`.** Its "is this the
  bridge?" test searched for a string that was not in the binary, so it took the bridge
  for the original and overwrote `lime_orig.dll`. Recovery needed Steam's verify. The
  bridge now exports `diceya11y_bridge_marker`, the installer tests for that, refuses to
  save anything under 3 MB as "the original", and was tested against a copy of the game
  folder. Test installer changes on a copy, never on the game.
- Internal names are English whatever the language: compare on those, speak the
  translation.
- Cards, dice and buttons glide into place, so identity must not include a position
  that is still changing (speak once the same key is seen twice / the stage is settled).
- The enemy's cards slide in *over* the player's in the preview: text inside an enemy
  card's rectangle still belongs to the player's card until the enemy card's own name is
  found there.
- In this environment Bash heredocs sometimes halve backslashes. Write files that contain
  backslashes with the editor, not a heredoc.
- The old-path pitfalls (hscript has no try/catch, `|` is a line break in card text,
  `self`/`target` swap per turn) still apply to `mod/` and are documented in `HOOKS.md`.

---

## 8. Testing without being able to see or hear it

- `tools/dev_bridge.ps1` — stop game, rebuild bridge, install, relaunch.
- `tools/deploy_companion.ps1` — publish the companion into the installed copy the player
  starts (`<game>\DiceyA11y`); `-Bridge` also refreshes its `bridge\lime.ndll`, `-Run` starts
  it. A fix built only in `companion\bin` does not reach the player: run this and check there.
- `tools/bridge.py` — REPL-style client: `eval`, `dump`, `probe`, `tree`.
- `tools/pad.py` — press virtual buttons, print scene / focus / buttons / stage text.
- `DiceyA11y.exe --dev` + `tools/dev.py` — drives the companion's **real key path**
  (Windows drops synthetic keystrokes to an unfocused window, so a dev pipe feeds the
  same handlers) and prints what was spoken. `diceya11y.log` has every `Spoke:` line.
  `key X` calls the handlers directly; `press Right 40` goes through `HotkeyHook.OnKey` and its
  ordered queue, holding the key that long, as a real keyboard does (`tools/rapidkeys.py`).
- `tools/autoplay.py` — walks and fights far enough to reach later screens.
- Faster: `tools/setf.py "{Game}.monster" hp 1 "{Game}.monster" level 9` wins the fight on
  the next hit and forces a level-up (XP reward = enemy level); `"{Game}.player" gold 60`;
  teleport with `setf.py "{states.Dungeon}" playerposition "{states.Dungeon}.floor[N].nodes[i]"`
  (`tools/mapdump.py N` lists nodes; wait ~6 s for the node's prompt before Enter).
- `tools/relaunch.sh "character=Witch"` restarts game and companion (game started on its
  own so restarting the companion never kills it); `tools/recompanion.sh` rebuilds and
  restarts only the companion, which re-attaches. `tools/dev.py buffer your_cards` reads a
  review list. Screen-specific probes: `backpack.py`, `smith.py`, `spellbook.py`,
  `editor.py`, `axis.py`.
- To *see* a screen: `python tools/gameshot.py out.png` has the game save its own frame
  (`Window.readPixels().encode()` through the bridge). Screen capture does not work: the
  OpenGL surface comes out plain white in PrintWindow and in the user's screenshot tool, and
  `tools/shot.ps1` (CopyFromScreen) needs the window uncovered and catches whatever covers it.
- What the map looks like (seen 2026-09-21): spaces are flat oval pads joined by thin straight
  lines on a cave floor; no grid, no tiles. Not squares, hexes or diamonds.
- Quickstart args (from the exe): `character=<Name> enemy=<Name> episode=<n> modcheats`.
  `enemy=` starts a battle two seconds after launch.
- Save data lives in `%APPDATA%\Terry Cavanagh Games\diceydungeons`. Back it up before
  driving the game; options changed during a test must be put back.

`SCREENS.md` is the inventory and says what has and has not been verified.

---

## 9. macOS

Established 2026-09-22 on the **GOG Mac build 1.12.0** (`/Applications/Dicey Dungeons`),
Apple silicon. Everything above about the game (classes, statics, hxcpp 4.0.4, the three
Lime exports, the resolver path, closure receiver at +8) held unchanged: the companion's
game logic runs as is.

| Fact | Consequence |
|---|---|
| `diceydungeons` and `lime.ndll` are **x86_64 Mach-O, unsigned** (runs under Rosetta; `Entitlements.plist` asks for the sandbox but, unsigned, is never applied) | The bridge is built x86_64 and loads with no signing or library-validation problem. The companion is native arm64; they only share a socket. |
| The executable and `lime.ndll` live in `diceydungeons.app/Contents/MacOS`; `mods/` is beside the `.app` | `GameDirectory` = the folder holding the `.app`; `Launcher/GamePaths.cs` maps it to the swap folder. The backup keeps the name `lime_orig.dll` on both platforms. |
| Mach-O can re-export a whole library | `bridge/build_mac.sh` links with `-reexport_library` against a **stub** `lime_orig.dll` generated from `bridge/lime_exports_mac.txt` (install name `@loader_path/lime_orig.dll`); dyld finds our three exports first and everything else in the real Lime. The build never reads the game. |
| No `/EHa` | `bridge.cpp` installs a SIGSEGV/SIGBUS handler; a fault on the main thread inside `Guard` is `siglongjmp`ed into a `!memory fault` reply, every other fault is chained to the previous handler. Re-installed before each batch in case the game installs its own. **Not yet exercised by a real fault.** |
| Transport | Unix socket `/tmp/diceya11y-bridge-<uid>.sock` (`SO_NOSIGPIPE`, or a vanishing client would kill the game). .NET's `NamedPipeClientStream` treats a rooted name as a socket path, so `BridgeClient` only changes the name. The dev pipe is .NET's own (`$TMPDIR/CoreFxPipe_DiceyA11yDev`). |
| Speech | `Speech/ISpeechEngine`: `PrismEngine` (Windows) / `AvSpeechEngine` (macOS). AVSpeech rate is the mod's (`SpeechRate` 0-100, Ctrl+Plus/Minus, saved); `MacVoice` optional. |
| **AVSpeech needs the main run loop** | Measured: with the main thread blocked, the first utterance plays and every later one is silently dropped (the log still says `Spoke:`). On macOS `Program` waits for the game in `MacNative.WaitOnMainLoop` (runs `CFRunLoopRunInMode` on the main thread) instead of `done.Wait()`. `DICEYA11Y_SPEECH_TRACE=1` prints `AVSpeech started:` per utterance really started. |
| Keyboard | `companion/Mac/Native/DiceyMac.swift` (libDiceyMac.dylib: speech, CGEventTap, frontmost pid). `MacKeyTap` maps Mac keycodes to the Windows VK codes, so **all bindings are shared**; Command counts as Alt (never matches, always reaches the system). The tap needs the **Accessibility** permission; until granted the mod says so every 30 s and starts the tap by itself once it is on. A **modifier on its own is a `flagsChanged` event**, not a keyDown, so the tap masks that type too or Left Control (stop speech) never arrives; it carries no direction, so "down" is read from whether the modifier's own flag is now set, and a modifier is never swallowed. |
| Focus scoping | `CGWindowListCopyWindowInfo`, first layer-0 window's owner. `NSWorkspace.frontmostApplication` never updates in a process without an app run loop. |
| Launching | `open -a diceydungeons.app` (LaunchServices), then attach by process name: a child of a background app can open behind other windows. Game stdout is therefore not read on the Mac (only the old script-mod fallback used it). Attaching to a non-child process still gets `Exited`: measured, the companion quits with the game. |
| Packaging | `companion/Mac/package_mac.sh [--arch x64] [--install]`: self-contained publish inside `Dicey Dungeons Accessibility.app`, `LSUIElement` (no Dock icon, no window, no Terminal), bridge payload in `Contents/MacOS/bridge/`, ad-hoc signed. The Accessibility grant is tied to the signature, so each rebuild must be allowed again. Config and logs: `~/Library/Application Support/DiceyA11y` (`Config.DataDirectory`). |

Not verified on the Mac yet: real key presses through the tap (the dev pipe was used, including the `flagsChanged` path for Control),
the screen cursor's synthetic mouse (`__onMouse` takes window pixels; Retina points vs
pixels untested), the Steam Mac build's folder layout (`GamePaths.MacCandidates` guesses),
Intel Macs.

---

## 10. Releases and the installer

**Distribution: GitHub releases again since v1.6.0 (2026-10-22, repo made public), plus
offline installers on Patreon.** From v1.5.0 (2026-10-16) the repo was private and the online
installer's release check got a 404 and offered only Uninstall. Offline installer: build
the zip locally (`tools/package_release.ps1 -GameDir <game> -PrismDir <prism folder>`), then
`build_offline_dicey.bat <zip> v<version>` in the shared installer folder: the zip is built into
`DiceyDungeonsAccessibilityInstaller-v<version>-offline.exe`, which installs or updates to
exactly that version. The README (shipped as readme.html) names both installers.

**Mirror: `ogomez92/blindey_dungeons`** (public again since 2026-10-22). The mod's first home;
installers built before 2026-09-29 fetch releases from it, so every release is cut there too.
Its root is this folder, its history continues the old one (the commits since were replayed onto
it, no force push), and it has its own `.gitignore` and a copy of the release workflow without
the `DiceyA11y/` prefixes. To sync, from the repo root: `git fetch blindey`,
`git subtree split --prefix=DiceyA11y -b blindey-sync` (deterministic: the same commits get the
same ids), then on a worktree of `blindey/main` cherry-pick `<last synced split commit>..blindey-sync`
(the commit messages match those in `gomods1/dicey`), push to `main`, and push the same `vX.Y.Z`
tag there. The installer conflicts on replay (both sides add it): take the incoming version.

Repository: `gomods1/dicey` (public since 2026-10-22). Its root is the folder *above* this one: it holds
`DiceyA11y/` and the ignored `game_src/`; `.gitignore` sits there too, and its rules are
written `DiceyA11y/...`. (Until 2026-09-29 this folder was its own repo,
`ogomez92/blindey_dungeons`, and then a submodule; installers built before 2026-09-29 still
fetch from there.) The installer and the README fetch releases from `gomods1/dicey` through
the unauthenticated GitHub API, which only answers for a public repo. A `v*.*.*` tag matching `<Version>` in
`companion/DiceyA11y.csproj` runs `.github/workflows/release.yml` at the repo root, which
works inside `DiceyA11y/`, calls `tools/package_release.ps1` on a Windows runner and
attaches the zip plus `installer/DiceyDungeonsAccessibilityInstaller.exe`. "Run workflow" by
hand builds the zip as an artifact without releasing.

- **The runner has no game.** `bridge/build.ps1` then builds from the committed
  `bridge/lime_exports.txt` (export names only); with the game present it regenerates that
  file, so commit it when it changes. The bridge holds none of Lime's code: it forwards every
  export to the player's own `lime_orig.dll`, so the names are all it needs. A runner-built
  bridge was first run in the real game on 2026-10-22 (v1.6.1, swapped in by the launcher):
  it connected, created the virtual pad and read the title. Prism comes from the `ethindp/prism` release pinned
  (version + SHA-256) at the top of the workflow.
- **Zip layout**: everything under `DiceyA11y/`, extracted into the game folder. The bridge
  travels as `DiceyA11y/bridge/lime.ndll`; it is never extracted over the game's file.
- **The launcher is self-contained and single-file** (since v1.2.4): `DiceyA11y.exe`
  (~70 MB, zip ~33 MB) carries the .NET runtime. Up to v1.2.3 it was framework-dependent,
  and a player without the .NET 9 runtime got a silent game; the only hint was a sentence
  in the installer's final message box. The installer deletes the `DiceyA11y.dll`,
  `.deps.json` and `.runtimeconfig.json` older releases left, and the workflow fails a zip
  that has a runtimeconfig. `AppContext.BaseDirectory` is the exe's folder in single-file
  too; never use `Assembly.Location` (empty there). The Mac app stays a plain self-contained
  publish (`PublishSingleFile` off), as `package_mac.sh` expects.
- **Three things can do the lime.ndll swap, with the same rules** (marker export, never
  save a bridge or anything under 3 MB as the original): `tools/install_bridge.ps1`, the
  installer (`mods\installer\src\core\proxy.rs`, refuses *before* extracting), and the
  launcher itself (`Launcher/BridgeInstaller.cs`, at every start when a `bridge\` folder
  sits next to the exe and the game is not running — this is what repairs a Steam update,
  and it also refreshes an older bridge). A developer build has no `bridge\` next to it,
  so the launcher leaves dev installs to `dev_bridge.ps1`.
- The launcher finds the game by itself (`Config.DetectGameDirectory`: parent folder, then
  Steam libraries), and ignores a `GameDirectory` that no longer holds the game.
- The installer exe is committed (its source is the shared `mods\installer` codebase, not
  in this repo). Rebuild there with `build_installer.bat` and copy it into `installer/`.
- Test any change to the swap on a fake game folder (a copy of the real `lime.ndll` plus a
  dummy `diceydungeons.exe`); the installer's `--cli` takes a typed path and a local zip.
