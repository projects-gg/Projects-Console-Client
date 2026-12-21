# Agent bridge (AFK+)

The agent bridge is an out-of-band channel between this client and the AFK+ host (`afk-host` on the cloud
machine, which relays to `afk-agent`). It reports what a trade needs to see (chat lines with their click
actions, windows and their items, the player inventory) and takes the few window actions a trade needs (a
click, an anvil name, closing a window). It is the third gate of AFK+'s safety model: it only takes
structured window operations, never a text command.

Code: `MinecraftClient/ChatBots/AgentBridge.cs` (events and operations),
`AgentBridgeChannel.cs` (descriptors, framing, queues), `AgentOperation.cs` (operation parsing),
`AgentBridgeItems.cs` (items), `Protocol/Message/ChatClick.cs` (click actions of chat components),
`ConsoleKinds.cs` and `AutoRespond.cs` (version 2's console kinds and strict values).
Tests: `MinecraftClient.Tests/AgentBridgeTests.cs`, `AgentBridgeV2Tests.cs`, `ConsoleKindsTests.cs`,
`AutoRespondVarsTests.cs`. Version 4: `AgentAuto.cs` (its variables, settings and the mining blocks), `AgentAutoHost.cs` (what the
modes need from the client, the item rules), `AgentFishing.cs`, `AgentMining.cs`; tests `AgentAutoTests.cs`. Version 5:
`AgentBridgePacks.cs` (the `pack` events), `AgentBridgeText.cs` (`TitleFonts`); tests `AgentBridgeV5Tests.cs`.

Contract version: **2** (the `v` of `hello`): version 1 as described below, and the additions in
[Version 2](#version-2-client-411). A host that asks for movement (`MCC_AGENT_MOVE=1`) gets **3**: version 2 and
[Version 3](#version-3-client-420-movement). A host that asks for auto-fishing or auto-mining (`MCC_AGENT_FISH=1`,
`MCC_AGENT_MINE=1`) gets **4**: [Version 4](#version-4-client-430-auto-fishing-and-auto-mining), with version 3 when it asked for
movement too. A host that names the `pack` event group (`MCC_AGENT_EVENTS`) gets **5**:
[Version 5](#version-5-client-440-pack-art), with the parts of versions 3 and 4 it asked for (`hello.features`).

## Activation

The bridge runs only when the host names both descriptors in the environment:

| Variable | Value | Meaning |
| --- | --- | --- |
| `MCC_AGENT_FD_OUT` | descriptor number, ≥ 3 (normally `3`) | the client writes events here |
| `MCC_AGENT_FD_IN` | descriptor number, ≥ 3 (normally `4`) | the client reads operations here |

- On Linux these are inherited file descriptors (pipes or sockets). `afk-host` opens them only for an AFK+
  bot; plain AFK bots and the desktop launcher never set the variables, so nothing changes for them.
- On Windows (development only) the numbers are C runtime descriptors passed the way the C runtime, libuv
  and Node.js pass extra stdio entries (`STARTUPINFO.lpReserved2`). Without such a table the number is taken
  as a raw inheritable handle value. `child_process.spawn(exe, args, { stdio: ['pipe', 'pipe', 'pipe',
  'pipe', 'pipe'] })` with `MCC_AGENT_FD_OUT=3`, `MCC_AGENT_FD_IN=4` works on both systems.
- If a descriptor cannot be opened, the client logs one line ("Agent bridge could not start") and goes on
  without the bridge.
- The bot needs `InventoryHandling = true` in the client config for window and inventory events. Without
  it the bridge still reports chat, and says so once: `err {op: "init", reason: "inventory_disabled"}`.
- Chat and commands keep going through stdin, exactly as today. The host builds every command line from the
  profile's templates (`/msg`, `/bal`, `/takas`, ...); the bridge has no way to send text.

## Framing

- One JSON object per line, UTF-8, `\n` terminated, in both directions.
- Events: at most 256 KiB per line. An event that would be larger is replaced by
  `err {op: "emit", reason: "too_large", event}`.
- Operations: at most 4 KiB per line. A longer line is skipped unread and answered with
  `err {op: "?", reason: "too_long"}`. Empty lines are ignored; a trailing `\r` is ignored.
- Every event starts with `e` (name), `seq` and `at`:
  - `seq`: 1, 2, 3, ... per process, never reused, also across reconnects. A new process starts again at 1,
    and the host tells processes apart itself (its own `boot`).
  - `at`: Unix time in milliseconds.
- The client never blocks on the host: events wait in a queue of 4096 lines. When it is full, events are
  dropped. A dropped event still uses its `seq`, so a gap in `seq` means loss, and once the queue drains
  the client sends `err {op: "emit", reason: "overflow", dropped}`. After a loss the host asks for snapshots
  (`snapshot`) before it trusts its view of windows or the inventory.
- Unknown fields must be ignored by both sides. New events may be added in a later version; a host ignores
  event names it does not know.
- If the host closes the event descriptor, the client stops writing events and goes on as a plain bot.

## Events (client → host)

| Event | Fields | When |
| --- | --- | --- |
| `hello` | `v` (contract version), `pid` | once per process, when the channel opens |
| `joined` | `user`, `protocol` (4.3.0: `ip`, `port`) | the bot joined the game (also after every reconnect) |
| `left` | `reason` (`ConnectionLost`, `InGameKick`, `LoginRejected`, `UserLogout`) | the connection ended |
| `chat` | `type`, `text`, `clicks` | every chat, system and action bar line |
| `players` | `list` | the tab list changed (checked once a second, at most 200 names) |
| `win_open` | `id`, `type`, `title`, `size`, `total` | the server opened a window |
| `win_items` | `id`, `ws`, `state`, `items` | the window's full content (first content, a big change, or a snapshot) |
| `win_slot` | `id`, `ws`, `state`, `slot`, `item` | up to 12 changed slots of the open window, one event each |
| `win_close` | `id`, `by` | the window closed |
| `inv` | `held`, `items`, `cursor` | the player inventory changed (at most every 250 ms) or a snapshot |
| `held` | `slot` | the selected hotbar slot changed |
| `pos` | `x`, `y`, `z`, `dim` | moved by a block or more, or changed dimension (checked once a second) |
| `ack` | `id`, `op` | an operation was carried out (sent to the server) |
| `pack` | `op`, `phase`, `id`, `url`, `hash`, `forced` | version 5, only for a host that names `pack`: the server pushed or removed a resource pack ([Version 5](#version-5-client-440-pack-art)) |
| `err` | `id?`, `op`, `reason`, ... | an operation was refused, or something went wrong |

### `chat`

```json
{"e":"chat","seq":41,"at":1792844160123,"type":"system","text":"✉ »» Karsi: selam","clicks":[["suggest_command","/m Karsi "]]}
```

- `type`:
  - `system`: a server message (the system chat packet). Plugins' messages, including the SMP's PMs
    (`pm.sk`) and public chat (the SMP re-sends player chat as system messages), arrive as `system`.
  - `player`: a player's chat line as the game sends it (signed or unsigned player chat, and
    "profileless" chat that carries a chat type and a sender name).
  - `actionbar`: text above the hotbar.
- `text`: what the player sees, without formatting codes. Every line break (`\n`, `\r\n`, `\r`, U+000B,
  U+000C, U+0085, U+2028, U+2029) is replaced by `⏎`, so `text` is always one line and anchored patterns
  (`^…$`) mean what they say. At most 2048 characters.
- `clicks`: the click actions of the line's components, in reading order (sender, then content), each
  `[action, value]`, at most 16, duplicates removed, values cut at 256 characters (line breaks as `⏎`).
  Actions are the game's: `run_command`, `suggest_command`, `open_url`, `copy_to_clipboard`, `change_page`,
  `show_dialog`, `custom`. The value is the command, URL, text or page. A click applies to its component
  and its children; the list does not say which part of the text carries it.
- Hover texts are not reported.
- Lines the console hides by configuration (`ShowSystemMessages`, `ShowXPBarMessages`) are still reported.

What the host can rely on (the SMP's PM rule, AFK+ design §2.11): a player cannot add a click to text
they type there (`pm.sk` escapes tags, public chat is a plain text component), and a player's own chat
can never arrive as type `system` with the PM's `suggest_command` click. The text alone proves nothing.

### Windows

```json
{"e":"win_open","seq":57,"at":1792844170001,"id":3,"type":"generic_9x6","title":"ᴛᴀᴋᴀs - Karsi","size":54,"total":90}
{"e":"win_items","seq":58,"at":1792844170003,"id":3,"ws":57,"state":1,"items":[{"slot":0,"id":"minecraft:black_stained_glass_pane","count":1,"cnames":["minecraft:custom_name"],"components":{},"name":" ","fp":"…"}]}
{"e":"win_slot","seq":61,"at":1792844171200,"id":3,"ws":57,"state":4,"slot":16,"item":{"slot":16,"id":"minecraft:elytra","count":1,"cnames":[],"components":{},"fp":"…"}}
{"e":"win_close","seq":70,"at":1792844180000,"id":3,"by":"server"}
```

- One window at a time, as in the game: the last one the server opened. Operations only act on it.
- `id`: the server's window id. Ids are reused (they cycle 1..100, and start again on every connection).
- `ws`: the `seq` of the `win_open` this content belongs to. It identifies one opening of a window; every
  window operation must carry it (see Operations). A server that changes a window's title re-sends the
  window: a new `win_open` with the same `id` and a new `seq` follows, then its content. TradeSystem does
  this during its countdown (`%tradesystem_countdown_fancy%` in the title).
- `type`: the game's menu name: `generic_9x1` … `generic_9x6`, `generic_3x3`, `crafter_3x3`, `anvil`,
  `beacon`, `blast_furnace`, `brewing_stand`, `crafting`, `enchantment`, `furnace`, `grindstone`, `hopper`,
  `lectern`, `loom`, `merchant`, `shulker_box`, `smithing`, `smoker`, `cartography_table`, `stonecutter`,
  `unknown`.
- `size`: the window's own slots (54 for a 6-row chest, 3 for an anvil). `total`: with the player inventory
  section that follows them (36 slots: 27 main, then 9 hotbar), so slot `size + 27 + n` is hotbar slot `n`.
- `title`: plain text, line breaks as `⏎`, at most 256 characters. Anyone who can name a window can put
  anything here: match layouts, not titles.
- `state`: the server's state id for the window at that moment (informational).
- `items` lists only non-empty slots, sorted. `win_slot` with `item: null` means the slot became empty.
- `by`: `server` (the server closed it), `client` (a `close` operation), `replaced` (another window opened).
  Since client 4.2.6 a respawn or a world change (a proxy's server switch before 1.20.2 is one) closes the open window
  with `by: "server"`, as the game closes it; a join (`joined`) or the connection's end (`left`) ends every window too.
- Content first arrives as `win_items`. Later changes arrive as `win_slot` events, or as one `win_items`
  when more than 12 slots changed at once (a full resync).

### `inv`

```json
{"e":"inv","seq":80,"at":1792844181000,"held":0,"items":[{"slot":36,"id":"minecraft:elytra","count":1,"cnames":[],"components":{},"fp":"…"}],"cursor":null}
```

- Player inventory window slots: 0 crafting result, 1–4 crafting grid, 5–8 armor, 9–35 main, 36–44 hotbar,
  45 off hand.
- `cursor`: the item held on the mouse cursor (after a `pickup` click), or null. The client follows the
  server's word on it (the 1.21.2+ cursor packet and the carried item of a full resync), not only its own
  prediction.
- `held`: the selected hotbar slot, 0–8.

## Items

```json
{"slot":16,"id":"minecraft:elytra","count":1,"name":"Kanat","itemName":"…","lore":["…"],
 "ench":{"minecraft:unbreaking":3},"stored":{"minecraft:sharpness":5},"damage":300,"maxDamage":432,
 "cnames":["minecraft:damage","minecraft:enchantments"],"removed":["minecraft:glider"],
 "components":{"minecraft:custom_data":{…},"minecraft:block_entity_data":{"type":9,"nbt":{…}}},
 "fp":"3f9c…","unparsed":true}
```

| Field | Meaning | Trust |
| --- | --- | --- |
| `id` | registry id of the item type | real data |
| `count` | stack size | real data |
| `ench` | enchantments from the `minecraft:enchantments` component, `{registry id: level}` | real data |
| `stored` | stored enchantments of an enchanted book (`minecraft:stored_enchantments`); never active | real data |
| `damage` | the `minecraft:damage` component (absent: 0) | real data |
| `maxDamage` | only when the stack overrides it (`minecraft:max_damage`); otherwise the item type's default applies, which the host keeps in its catalog (elytra 432, ...) | real data |
| `removed` | default components the stack removes (`!minecraft:glider` makes an elytra that cannot fly) | real data |
| `cnames` | every component the stack carries, in network order | real data |
| `components` | decoded values of `custom_data`, `entity_data`, `block_entity_data` (`type` = registry id + `nbt`), `profile` (`name`), `repair_cost`, `unbreakable`, `container` and `bundle_contents` (`count` and, one level deep, `items`) | real data |
| `name` | custom name (`minecraft:custom_name`), plain text | player-made (anvil) |
| `itemName` | item name override (`minecraft:item_name`) | server or plugin text |
| `lore` | lore lines, plain, at most 32 | anyone's text |
| `fp` | 32 hex digits of SHA-256 over the id, count, every component's network bytes and the removed list | real data |
| `unparsed` | true when something could not be reported faithfully: an unknown item type, an enchantment the client does not know (a server's custom enchantment), NBT cut for size or depth, containers nested more than one level | — |

Rules for the host (AFK+ design §2.4): match the item by `id` and components, never by `name` or `lore`;
refuse `unparsed` items, items with `removed` entries, containers (`*shulker_box`, `bundle`, `chest`) and
components a catalog entry does not allow. `fp` changes whenever anything about the stack changes, so a
check made on one `fp` holds only while the slot keeps it.

NBT is written as plain JSON: compounds as objects (keys sorted), lists and arrays as arrays, numbers as
numbers. A tree larger than 2000 nodes or deeper than 16 is cut (cut parts are `null`) and the item is
`unparsed`. Versions before 1.20.5 have no components: `name`, `lore`, `damage`, `ench`, `stored` come
from the NBT, which is also given as `nbt`.

If the client cannot decode a window's packet at all (a component it does not know), the connection
fails (`left`); no partial window is reported.

## Operations (host → client)

```json
{"op":"click","id":"d17-4","win":3,"ws":57,"slot":3,"button":0,"mode":"pickup"}
{"op":"rename","id":"d17-5","win":4,"ws":63,"text":"37500"}
{"op":"close","id":"d17-9","win":3,"ws":57}
{"op":"hold","id":"d17-10","slot":0}
{"op":"snapshot","id":"d17-11","what":"inv"}
```

| Op | Fields | Does |
| --- | --- | --- |
| `click` | `win`, `ws`, `slot`, `mode`, `button` | a window click: `pickup` (button 0 left, 1 right) or `quick_move` (shift-click; button 0 or 1) |
| `rename` | `win`, `ws`, `text` | types `text` as the anvil's item name (the game's "rename item" packet) |
| `close` | `win`, `ws` | closes the window |
| `hold` | `slot` (0–8) | selects a hotbar slot; answered by `ack` and a `held` event |
| `snapshot` | `what`: `inv` or `win` | re-sends `inv`, or `win_items` of the open window |

- `id` (optional, 1–64 of `A-Z a-z 0-9 _ - . :`) is echoed in the answer. Every operation gets exactly one
  answer: `ack {id, op}` or `err {id, op, reason}`. `ack` means the packet was sent; what the server did
  shows in the window events that follow (a plugin may refuse a click and resync the slot).
- Window operations (`click`, `rename`, `close`) act only on the open window, and only when `win` and `ws`
  are those of its last `win_open`, the operation arrived after that `win_open` was written, and (`click` and
  `rename`) the window's content was already reported. This keeps an operation meant for one window from landing
  in another that reuses its id. `close` does not wait for the content (from 4.1.1): a window the server sent but
  never filled can still be closed.
- `slot`: 0 ≤ slot < `total`. Nothing else: no drops, no clicks outside the window (-999), no number-key
  swaps, no creative actions.
- `rename`: the open window must be an `anvil`; `text` must be 1–12 ASCII digits (a money amount). The anvil
  then shows the named item in slot 2; clicking slot 2 (`pickup`) takes it, which is how TradeSystem reads
  the amount.
- Rate: at most 10 operations per second (a token bucket of 10); more are refused with `rate_limited`.
- Operations are carried out on the game thread, at most 4 per tick (50 ms), in arrival order.
- Operations that arrived before the current session joined the game (a reconnect) are dropped with
  `stale`; operations waiting while the bot is not in game are dropped the same way.

### `err` reasons

| Reason | Meaning |
| --- | --- |
| `bad_request` | not JSON, not an object, a missing or mistyped field, a number out of range, or a window operation without `win`/`ws` |
| `bad_id` | `id` is not 1–64 allowed characters |
| `unknown_op` | an `op` this version does not have |
| `too_long` | the line was longer than 4 KiB |
| `busy` | more than 64 operations waiting |
| `rate_limited` | more than 10 operations in a second |
| `stale` | from before the current session or before the window opened |
| `no_window` | no window is open |
| `wrong_window` | `win`/`ws` are not the open window's |
| `not_ready` | the window's content was not reported yet (`close` does not wait for it) |
| `bad_slot` | slot out of range |
| `bad_mode`, `bad_button` | mode or button not allowed |
| `not_anvil` | `rename` on a window that is not an anvil |
| `bad_text` | `rename` text is not 1–12 digits |
| `send_failed` | the connection could not take the packet |
| `inventory_disabled` (`op: "init"`) | the client runs without inventory handling |
| `overflow`, `too_large` (`op: "emit"`) | events were dropped / one event was too big |

## TradeSystem, step by step

What the trial (23 Oct 2026) saw with TradeSystem 2.6.3 Hotfix-9 on a local Canvas 26.3 server, with a
54-slot layout. Slots of the bot's own view: own money icon 3, partner money icon 5, own status 12, partner
status 14, cancel 22, own trade slots 9, 10, 18, 19, 27–29, 36–39, 45–48, partner trade slots 16, 17, 25, 26,
33–35, 41–44, 50–53; the rest is glass. Clients: 26.3, and 26.1 and 26.2 through ViaBackwards (window, anvil and
amount the same).

Every icon click replaces windows, and ids change: one purchase went trade window 1 → anvil 2 → trade window 3,
and the countdown re-opened window 3 three times. Take `win` and `ws` from the latest `win_open` every time.

Purchase (the bot pays):

1. stdin `/takas <partner>`; the partner accepts; `win_open` (`generic_9x6`, size 54) and `win_items`: `"$: 0"`
   on 3 and 5, `"Durum: Hazır değil"` on 12 and 14.
2. The partner's items arrive as `win_slot` events in partner slots.
3. `click` slot 3 (`pickup`, button 0): `win_close {by: "server"}`, `win_open` (`anvil`, size 3), `win_items`
   (slot 0: a paper named `"0"`).
4. `rename` `"37500"`: `win_slot` 0 and 2, a paper named `"37500"`.
5. `click` slot 2: `win_close {by: "replaced"}`, `win_open` (the trade window, new id), `win_items`; slot 3 now
   reads `"$: 37K"` (see below).
6. Check the partner slots against the deal, then `click` slot 12: slot 12 turns `"Durum: Hazır"`. When the partner
   is ready too (slot 14), the countdown re-opens the window with ` - 3s`, ` - 2s`, ` - 1s` titles (a new `ws`
   each), then `win_close {by: "server"}` and `chat` `"Takas> Takas tamamlandı."`, `"  + 1x Elytra"`,
   `"  - 37K $"`.
7. The proof is the `/bal` difference (in the trial 100,000 → 62,500) and the `inv` difference, not the chat.

- An amount above the balance: after step 5 `chat` `"Takas> Bakiye yetersiz! En fazla 3M $ verebilirsiniz."`
  and the anvil stays open; close it.
- A change of the partner's offer drops the bot's ready (slot 12 back to `"Durum: Hazır değil"`).

Sale (the bot gives items): `click` the item in the inventory section (`pickup`; `inv.cursor` shows it), then
`click` an own trade slot. The partner types its amount in its own anvil; the bot sees it only on slot 5.

### Amounts are shown rounded down

TradeSystem shows amounts from 1,000 in whole thousands and from 1,000,000 in whole millions, rounded down:
999 → `"$: 999"`, 1,600 → `"$: 1K"`, 37,999 → `"$: 37K"`, 1,500,000 → `"$: 1M"`. Its finish report and its own
log use the same form. So:

- the bot's own amount is exact because the bot types it (the host lets only the deal amount through `rename`);
  the icon only confirms the range;
- the partner's amount can be read only to its unit: 7,000 and 7,200 give the same item, name and `fp`. When the
  bot sells, the deal price must be one the icon can prove: below 1,000 any amount, from 1,000 whole thousands, from
  1,000,000 whole millions, and slot 5 must show exactly that number (`"$: 7K"` for 7,000). Rounded down, that
  means the partner pays at least the price. The `/bal` difference after the trade stays the exact proof.

### Completion depends on the server's thread checks

TradeSystem 2.6.3 Hotfix-9 closes both inventories at the end of the countdown from Folia's global region. On
Canvas with `guard-severity: THROW` that throws inside TradeSystem's task: the countdown ends and nothing else
happens, the trade stays open and nothing moves (cancelling still works). With `LOG` the same moment logs
"Cannot close container async" four times and the trade completes. A host treats "countdown over, no finish
line, window still open" as a stuck trade: wait at most a few seconds, cancel, check `/bal` and `inv`.

## Stdout bridge hardening (`@@MCC@@`)

The launcher bridge (`LauncherBridge.cs`, `MCC_LAUNCHER_BRIDGE=1`) prints events on stdout as lines starting
with `@@MCC@@`. Before 4.1.0 a server could forge such a line: a kick message or a window title is logged with
its line breaks, so `afkc-kick\n@@MCC@@{"e":"joined",...}` produced a line that started with the prefix (the
trial shows it on the released 4.0.1 client). Chat lines were already safe (their line breaks became spaces).

From this version:

- **One line per write** when `MCC_LAUNCHER_BRIDGE` is set: every line break inside one console write becomes
  `⏎`, so no server text can start a stdout line of its own. Multi-line console output (help, kick messages
  with several lines) shows on one line. This alone closes the hole for every host.
- **Nonce**: when the host sets `MCC_BRIDGE_NONCE` (16–128 of `A-Z a-z 0-9 _ -`; any other value is ignored),
  every event line is `<nonce>@@MCC@@{json}`. A host that sets a nonce must accept only lines that start with
  `<nonce>@@MCC@@` from a client of this version or newer, and treat everything else as text. Clients before
  this version ignore the variable and print the bare prefix, so a host decides by the client version it runs
  (the AFK client version from the content index), not by the first line it sees.
- The nonce never leaves the host and the client: the client does not print it except as the prefix, and
  never sends it to a server.

## Version 2 (client 4.1.1)

For the cloud features (live inventory, console kinds, reply placeholders). Each part starts only with the variable
`afk-host` sets for it; without them the client behaves as version 1, apart from `hello.v` (2) and `close`, which no
longer waits for the window's content (below).

### Event groups (`MCC_AGENT_EVENTS`)

- Comma-separated groups: `chat` (`chat`), `players` (`players`), `inv` (`inv`), `win` (`win_open`, `win_items`,
  `win_slot`, `win_close`), `held` (`held`), `pos` (`pos`). Only the named groups are written; the others are not
  even turned into JSON and use no `seq`. `hello`, `joined`, `left`, `ack` and `err` are always written.
- Unset: every group, as in version 1. Unknown names count for nothing; set but empty: no group.
- Version 5 adds `pack` (`pack`), written only when named: unset does not include it.
- Without `chat` the client collects no click actions. Without `win` windows are still tracked (player inventory
  operations wait for a window to close), but no window operation can name one.
- `snapshot` of a group that is not written: `err` `masked`.

### Windows for a live view

- `win_open` gains `titleRaw`: the title's text component as the server sent it, on one line. From 1.20.4 it is the
  component's NBT tree written as JSON (compounds as objects with sorted keys, lists as arrays, numbers as numbers, a
  plain string root as a JSON string); before, its JSON text written compactly (text that is not JSON becomes a JSON
  string). Fonts (`font`), colors and every glyph are kept, so a custom menu whose background is drawn with resource
  pack glyphs can be recognised. `title` stays the plain text, cut at 256 characters; it keeps Private Use Area
  characters (U+E000–U+F8FF), with which ItemsAdder draws menu backgrounds, as they are (only formatting codes and
  line breaks change). `titleRaw` is left out when it is larger than 32 KiB or the tree had to be cut.
- With `MCC_AGENT_EVENTS` set (a version 2 host), window content is reported once a tick (50 ms): a burst of slot
  packets becomes one `win_items` or `win_slot` change.
- After the bot's own `click` or `drop` (once acked), the window (`win_slot`) and the player inventory (`inv`) are
  reported when the server's answer had 150 ms to arrive, also when the server sends none: a vanilla server confirms
  a correctly predicted click with silence, and then the client's view is the result. A plugin that refuses a click
  resyncs the slot, and that change follows as usual.
- A `snapshot` answers at once with the client's view, which right after a click is the client's guess; the `win_slot`
  changes that follow are against what the snapshot said (from 4.2.1; before, a snapshot taken between a click and the
  server's answer hid a refused click's resync, and the slot looked empty until the window opened again).
- Without `MCC_AGENT_EVENTS` the timing is version 1's: an event for every packet, nothing after a move the server
  does not answer.
- `close` is accepted before the window's content was reported, for every host. On Canvas (Folia) with
  `guard-severity: THROW`, a menu opened from the wrong region thread (a console command, a global-region task) fails
  after the window was sent: the client gets `win_open` and never `win_items`. A player closes such a window with
  Esc; the bot now can too (the trial of 24 Oct 2026 on a local Canvas 26.3 saw exactly this). Clicks, drops and
  `rename` still wait for the content (`not_ready`).

### The player inventory

- `click` and `drop` with `win: 0, ws: 0` act on the player inventory while no window is open: slots 5–45 (5–8 armor,
  9–35 main, 36–44 hotbar, 45 off hand). Any other slot is `bad_slot`.
- Refused with `wrong_window` while a window is open (its own slots cover the player inventory then: `size + n`),
  `inventory_disabled` without inventory handling, `not_ready` until the session's first `inv` was written, and
  `stale` when the operation arrived before that `inv`.
- `ws: 0` is accepted only with `win: 0` on `click` and `drop`. `rename` and `close` never take `win: 0`: as in
  version 1, they answer `no_window` or `wrong_window`, and their `ws` must be positive.

### `drop`

```json
{"op":"drop","id":"d1","win":0,"ws":0,"slot":12,"stack":false}
```

- A window click in mode 4 (throw): `stack` false or absent throws one item (button 0), true the whole stack
  (button 1), in the open window (its `win` and `ws`, as `click`) or in the player inventory (`win: 0, ws: 0`).
- Never slot −999: nothing is thrown from the cursor. `bad_state` while the cursor holds an item; `empty_slot` when
  the client sees no item in the slot. Within the general rate (10 a second).

### `use`

```json
{"op":"use","id":"u1"}
```

- The use-item packet for the main hand (an item that opens a menu, food, ...). To use another hotbar slot, `hold`
  it first.
- At most one a second (`rate_limited`); `window_open` while a window is open.

### Items

| Field | Meaning | Trust |
| --- | --- | --- |
| `potion` | the potion of `minecraft:potion_contents` as a registry id (`"minecraft:strong_swiftness"`); before 1.20.5 the NBT's `Potion`. A potion number the client does not know makes the item `unparsed` | real data |
| `color` | `minecraft:dyed_color`, else the potion's `custom_color` (before 1.20.5: `display.color`, else `CustomPotionColor`), an RGB integer (0–16777215) | real data |
| `cmd` | custom model data: from 1.21.4 the first of its `floats` floored to an integer (only when finite and within a 32-bit int), 1.20.5–1.21.3 the component's int, before 1.20.5 the NBT's `CustomModelData` | server data (a number, not text) |
| `model` | the `minecraft:item_model` component (1.21.2+), only when the stack's patch carries it | server data (an id, not text) |

`cmd` and `model` are what item art maps a server's custom items by; nested items (`container`, `bundle_contents`)
carry them too.

Text fields and click values that carry ill-formed UTF-16 (a lone surrogate) get U+FFFD in its place.

### Console kinds (`MCC_CONSOLE_KINDS=1`)

Only together with `MCC_LAUNCHER_BRIDGE=1` and a valid `MCC_BRIDGE_NONCE`. Every console write to stdout is then one
event line; the client says where it saw the line and the host decides what kind it is:

```text
<nonce>@@MCC@@{"e":"line","src":"system","text":"✉ »» Kaan_07: selam","guess":"pm","who":"Kaan_07"}
```

| Field | Meaning |
| --- | --- |
| `src` | `system` (a system message), `player` (a player's chat packet), `overlay` (the action bar), `title`, `subtitle`, `client` (the client's own line), `error` (its logger's errors) |
| `text` | as the console would print it: no formatting codes, one line (breaks as `⏎`), at most 8192 UTF-16 code units (a cut text ends with `…`). Chat lines carry the message without the client's signature marks (`▌`) |
| `ct` | `player` only: the chat type's registry id (1.19+, when the server's registry named it), such as `minecraft:msg_command_incoming` |
| `who` | `player`: the sender (its tab list name, else the display name), for `minecraft:msg_command_outgoing` the recipient; `system` with `guess`: the parse's sender |
| `guess` | `system` only: the client's own parse, in its auto-replies' order: `chat` (`IsChatMessage`, with `[ChatFormat]` `Public`), else `pm` (`IsPrivateMessage`, with `Private`) |
| `st`, `ev` | client 4.2.4: the line's looks, clicks and hovers ("Client 4.2.4: console line looks") |

- `ShowSystemMessages` and `ShowXPBarMessages` hide nothing from these events, and titles, which the console never
  printed, are events too. Chat links (`ShowChatLinks`) are `client` lines. stderr and the other bridge events are
  unchanged.
- No server text can make an event: every write is one stdout line and the server never learns the nonce.

Boss bars, from the boss bar packet:

```text
<nonce>@@MCC@@{"e":"boss","op":"add","id":"4f1c7e5a-0d2b-4c39-9a51-8f2b6d0e7c11","text":"Etkinlik","progress":0.25,"color":"yellow"}
```

- `add` (text, progress, color), `update` with what changed (`progress`, `text` or `color`), `remove`. A change of
  the bar's flags is not reported.
- `id` the bar's UUID; `text` plain, at most 256 characters; `progress` 0–1 (four decimals); `color` the game's name
  (`pink`, `blue`, `red`, `green`, `yellow`, `purple`, `white`).

### Strict values (`MCC_MATCH_VARS=strict`)

- A `[Match]` block's `vars=` (`u` and `1`–`9`, comma-separated) names the values its action uses: the sender and
  the pattern's groups. Each must be 1–24 characters, each `_` or a letter or number (general category L or N) of the
  Basic Multilingual Plane that is not a default ignorable code point (the Hangul fillers U+115F, U+1160, U+3164 and
  U+FFA0). A missing value fails too: a group that took no part, `u` on a line without a sender.
- When one fails, the rule does not answer that line and its cooldown does not start; the client writes at most one
  console line a minute per rule (`[AutoRespond] Reply not sent: …`).
- The action's script (`script <file>`) gets exactly the checked values, as `%match_u%`, `%match_1%`, ..., and no
  other variable. (AutoRespond's variables never reached a script started that way before.)
- A `send` line of that script that its values make longer than one chat message (256 characters, or the server's
  limit) is not sent (`[Script] Reply not sent: …`): a value's length never chooses where a long line is split.
- A block whose `vars=` names anything else, or whose pattern has a named group, is not loaded at all (.NET numbers
  named groups after the others; `afk-host` writes them unnamed).
- Without the variable, `vars=` is ignored; blocks without `vars=` run as before.

### New `err` reasons

| Reason | Meaning |
| --- | --- |
| `masked` | `snapshot` of a group the host did not ask for |
| `empty_slot` | `drop` on a slot the client sees empty |
| `bad_state` | `drop` while the cursor holds an item |
| `window_open` | `use` while a window is open |

Release builds are not ReadyToRun yet: that waits for the memory measurement.

## Version 3 (client 4.2.0): movement

For the cloud's movement (projects-studio `services/cloud-afk/README.md`, "Movement"; `services/afk-host/README.md`,
"Movement"): the player walks the account by hand from the site, the launcher or the phone. Everything here starts only
with `MCC_AGENT_MOVE=1`; without it the operations below are `unknown_op` and no event changes, exactly as in version 2.

| Variable | Meaning |
| --- | --- |
| `MCC_AGENT_MOVE` | `1`: `hello.v` is 3, the movement operations are known, and `pos` and `move` are written whatever `MCC_AGENT_EVENTS` names (an unset `MCC_AGENT_EVENTS` keeps version 1's groups and timing, so an AFK+ bot's trade proof is unchanged) |
| `MCC_AGENT_FOLLOW` | the names `approach` and `follow` may name, comma-separated (player names; others are ignored). Empty or unset: none |

The client moves only with terrain and entity handling (`TerrainAndMovements`, `EntityHandling`); without them every
movement operation but `stop` is refused with `movement_disabled`.

### Operations

```json
{"op":"step","id":"m1","dir":"forward","n":1}
{"op":"jump","id":"m2"}
{"op":"sneak","id":"m3","on":true}
{"op":"goto","id":"m4","x":120,"y":64,"z":-40}
{"op":"approach","id":"m5","name":"Kaan_07"}
{"op":"follow","id":"m6","name":"Kaan_07"}
{"op":"stop","id":"m7"}
```

| Op | Fields | Does |
| --- | --- | --- |
| `step` | `dir`, `n` (1–8) | walks `n` blocks in a straight line toward `dir`: `forward`, `back`, `left`, `right` of where the account looks (snapped to a compass direction), or `north`, `south`, `east`, `west`. It climbs a block, steps down, and stops before a wall, a drop of more than 3 blocks or a harmful block. Afterwards the account looks where it looked before its steps, so `forward` keeps its meaning. A step toward the direction it is already stepping extends the walk, to at most 8 blocks ahead of where it stands |
| `jump` | | one jump, when it stands on something |
| `sneak` | `on` | sneaks until `sneak` off: the server sees the sneak key (Player Input from 1.21.6, Player Command before), and the physics move slowly and never off an edge. While it sneaks, nothing else (AntiAFK, a slab overhead) toggles it |
| `goto` | `x`, `y`, `z` (block; `x`, `z` within ±30,000,000, `y` within ±2048) | walks to that block, at most 256 blocks away (from the feet to the block's centre), within 2 minutes |
| `approach` | `name` | walks to 2 blocks from that player and stops, within 2 minutes |
| `follow` | `name` | keeps 2–3 blocks behind that player, at most 30 minutes, while it stays in sight |
| `stop` | | stops steps, a walk or following (sneaking stays) |

- **One activity at a time.** `step`, `goto`, `approach` and `follow` replace what runs (no `move` event in between);
  `jump` and `sneak` go with it. There are no lists of waypoints, no repetition, no patrol.
- **`stop` always works**: it is never `busy` (it gets in while twice the queue waits), never `stale`, never rate
  limited; it stops movement at the next tick, ahead of the operations waiting before it, which it makes `stale`. Before
  joining, or without movement, it is acknowledged and does nothing.
- **The route.** `goto`, `approach` and `follow` search a path through the terrain the server sent (never into a chunk
  it did not send): a weighted A* over block cells with MCC's moves (`Movement.GetAvailableMoves`, no unsafe cells),
  of at most 4,000 cells (1,500 while following), on another thread, cancelled after a second, one at a time. When the
  goal is out of reach of one search (unknown terrain, the limit), the account walks to the cell nearest to it and
  searches again; three searches that bring it no nearer end the walk (`blocked`). Following searches again at most once
  a second, when the player moved more than 2 blocks or the walk ended. A walk that does not move for 2 seconds counts
  as stuck. A step searches along its own line only (128 cells), on the game thread.
- **Names.** `approach` and `follow` take only a name in `MCC_AGENT_FOLLOW` and never the account's own (`not_allowed`),
  and only a player the client tracks within 64 blocks (`not_visible`): the host decides whose name it may pass, the
  client refuses anything else.
- **Rate.** Movement operations other than `stop` take from a bucket of 8 that gets 4 back a second (`rate_limited`),
  besides version 1's 10 a second for every operation.
- `ack` means the activity started; how it goes shows in `move` events.

### Events

With `MCC_AGENT_MOVE=1`, `pos` (still checked once a second) carries `facing` and is written whenever the block the
feet are in, the dimension or `facing` changed (a one-block step may move the feet less than a block); `move` says what
the account does, on every change:

```json
{"e":"pos","seq":90,"at":1792844190000,"x":120.5,"y":64.0,"z":-39.5,"dim":"minecraft:overworld","facing":"north"}
{"e":"move","seq":91,"at":1792844190020,"doing":"goto","id":"m4","to":{"x":120,"y":64,"z":-40},"until":1792844310020,"sneak":false}
{"e":"move","seq":97,"at":1792844199000,"doing":"idle","ended":"arrived","sneak":false}
```

| Field | Meaning |
| --- | --- |
| `pos.facing` | `north`, `south`, `east`, `west`: what `forward` means now (while it takes steps, where it looked before them) |
| `doing` | `idle`, `step`, `goto`, `approach`, `follow`; right after `joined`, `idle`, or `off` when the client runs without terrain or entity handling (not started with them, or the joined version has none) |
| `id` | the operation that started it |
| `to` | `goto`: the target block |
| `name` | `approach`, `follow`: the player |
| `until` | `goto`, `approach`, `follow`: when the client stops it by itself (Unix milliseconds) |
| `ended` | with `idle`: `arrived`, `blocked` (a wall, a drop, stuck, no way further), `no_path` (no way there found), `timeout` (a walk not there in 2 minutes), `limit` (following stopped after 30 minutes), `out_of_sight` (the player left sight), `reset` (the server moved the account: a respawn, another world, a jump of more than 8 blocks in a tick); none after a `stop` |
| `sneak` | it sneaks |

A new session starts idle and not sneaking; a disconnection ends what ran without a `move` event (`left` says it).

### New `err` reasons

| Reason | Meaning |
| --- | --- |
| `movement_disabled` | no terrain or entity handling |
| `not_ready` | the server has not told the client where it stands yet |
| `bad_dir`, `bad_count`, `bad_name` | a `step` direction, a step count outside 1–8, a name that is no player name |
| `blocked` | a `step` with not one block to go |
| `too_far` | a `goto` more than 256 blocks away |
| `not_allowed` | a name not in `MCC_AGENT_FOLLOW`, or the account's own |
| `not_visible` | that player is not in sight (64 blocks) |

## Version 4 (client 4.3.0): auto-fishing and auto-mining

For the cloud's modes (projects-studio `services/cloud-afk/README.md`, "Auto-fishing and auto-mining"; `services/afk-host/README.md`,
same name): a cloud account fishes on its own, or breaks the blocks that appear in front of it (a cobblestone generator), where it
stands and looks. Each mode starts only with its own variable, which only `afk-host` sets, and only together with the bridge's
descriptors: the desktop launcher and the phone never set them, no configuration key or console command turns a mode on, and
without the variables nothing below exists (the operations are `unknown_op`, no event changes, `hello` is as before).

| Variable | Meaning |
| --- | --- |
| `MCC_AGENT_FISH` | `1`: `hello.v` is 4, `fish` and `aim` are known, `fish` and `catch` events are written |
| `MCC_AGENT_MINE` | `1`: `hello.v` is 4, `mine` and `aim` are known, `mine` and `dug` events are written |

`hello` then carries `features`, the parts the host asked for: `["move", "fish", "mine"]` or fewer. Version 4 includes version 3
when `MCC_AGENT_MOVE=1` is set too. The modes' events are written whatever `MCC_AGENT_EVENTS` names.

What a mode needs from the client's configuration: fishing entity handling (the bobber) and inventory handling; mining terrain
handling and inventory handling (`afk-host` starts a fishing client without terrain, a mining client without entities). Without them
a `start` is refused (`entities_disabled`, `terrain_disabled`, `inventory_disabled`). On a server older than 1.9 a `start` is
acknowledged and the mode says `off` with `reason: "version"`.

A mode's client without terrain (`afk-host`'s fishing client) stands as the game's player does from its join on: its moves go as a
standing player's, where the server placed it, on the ground (its position once a second, its look when it changes), and every
teleport is answered with the position and look, as a client with terrain answers it. A client without terrain otherwise sends no
move: an anticheat then flags a mode's looks (Grim BadPacketsE: 20 looks in a row without a position; BadPacketsR, experimental: no
position for 2 seconds), and after a teleport answered without the position (Grim on a server before 26.3 waits for it) the first
position the client sends is a jump from where the anticheat still has it (e2e: Simulation and GroundSpoof when a mode started after
a teleport). A client without a mode's variable sends what it sent before.

### Operations

```json
{"op":"fish","id":"f1","do":"start","rod":{"switch":true,"keep":5},"full":"wait","look":false}
{"op":"mine","id":"m1","do":"start","blocks":["minecraft:cobblestone","minecraft:stone"],"tool":{"switch":true,"keep":5},"full":"keep","idle":{"look":true,"sneak":false,"jump":false,"step":true,"min":60,"max":180}}
{"op":"fish","id":"f2","do":"pause","why":"trade"}
{"op":"mine","id":"m2","do":"resume"}
{"op":"fish","id":"f3","do":"stop"}
{"op":"aim","id":"a1","yaw":-90,"pitch":35}
```

| Op | Fields | Does |
| --- | --- | --- |
| `fish`, `mine` | `do`: `start` | starts the mode where the account stands and looks (the anchor). A `start` while the mode runs only takes the new settings (the anchor stays), which is how the host passes a changed setting |
| | `do`: `stop` | stops it (`off`); a bobber out is reeled in, a dig in progress aborted |
| | `do`: `pause`, `why`: `player` (default) or `trade` | pauses it (`paused`); a player's pause reels a bobber in |
| | `do`: `resume` | ends any pause and anchors the spot again (where it stands and looks now) |
| `aim` | `yaw` (-180 to 180), `pitch` (-90 to 90) | the mode's new look, rounded to a tenth of a degree: the account turns with the next move. Fishing reels in a bobber out and casts again toward it; mining aborts a dig and starts the next at the new look. Only while a mode is not `off` (also while paused), else `mode_off` |

A `start`'s settings, all optional (the cloud's defaults):

| Field | Default | Meaning |
| --- | --- | --- |
| `rod` (fishing), `tool` (mining) | `{"switch": true, "keep": 5}` | `keep` 1-100: the durability left at which a rod or pickaxe is put away. `switch`: take another one from the inventory, the hotbar first |
| `full` | `"wait"` | `wait`: wait (`waiting`, `full`) while the inventory has no room for what comes next; `keep`: go on, what does not fit falls. The cloud's `command` is the host's: it sends the command itself and gives the client `wait` |
| `look` (fishing) | `false` | a small turn of the head and back between casts |
| `blocks` (mining) | all of `fixed.miningBlocks` | 1-33 distinct ids of the cloud's `fixed.miningBlocks` (stone kinds and ores); any other id is `bad_block`. The client keeps its own copy of the list as a second line (a test holds it equal to the contract's) |
| `idle` (mining) | all `false`, `min` 60, `max` 180 | `look`, `sneak`, `jump`, `step` (one block back and return, only over a safe, solid floor; else not done): one of those enabled, at a random time every `min`-`max` seconds (20 ≤ `min` ≤ `max` ≤ 3600), only between blocks |

- **One mode at a time** (one hand, one look): a `start` of one while the other is not `off` is `other_mode`; the running one goes on
  (the machine runs one mode per account anyway; this is the second line).
- **AntiAFK and a mode**: the machine keeps the client's AntiAFK as the account set it (sneak only, its delays). It stays silent only
  while a mode is at work (`on`, or a `no_water` try while waiting): its clock stops. While a mode is paused, waiting or stopped it
  runs as usual, so a server does not kick the account. Before a mode's first action after it was not at work (a start, a resume,
  the end of a wait), a sneak key AntiAFK left down goes up and the action waits three ticks; the anchor's look comes back before
  a cast or a start.
- Every operation gets one `ack` or `err`. They count in version 1's rate (10 a second).
- `pause` and `resume` of a mode that is `off`: `mode_off`. `stop` of a mode that is `off`: `ack`.

### Events

```json
{"e":"fish","seq":120,"at":1792844200000,"state":"on","doing":"wait","rod":{"item":"minecraft:fishing_rod","dur":58,"max":64}}
{"e":"catch","seq":121,"at":1792844213000,"item":"minecraft:cod","n":1,"cat":"fish","ench":false}
{"e":"fish","seq":140,"at":1792844300000,"state":"waiting","reason":"rod_low","rod":{"item":"minecraft:fishing_rod","dur":5,"max":64}}
{"e":"mine","seq":150,"at":1792844400000,"state":"on","tool":{"item":"minecraft:iron_pickaxe","dur":231,"max":250},"target":{"id":"minecraft:cobblestone","x":118,"y":-59,"z":99}}
{"e":"dug","seq":151,"at":1792844400450,"block":"minecraft:cobblestone","n":1}
```

| Event | Fields | When |
| --- | --- | --- |
| `fish` | `state`, `reason`?, `doing`?, `rod` | on every change of the state, its reason, `doing` or the rod in hand; the rod's wear alone at most every 10 seconds |
| `mine` | `state`, `reason`?, `tool`, `target` | the same, with `target` |
| `catch` | `item`, `n`, `cat`, `ench` | each item a reel brought into the inventory (the host aggregates) |
| `dug` | `block`, `n` | each block mining finished breaking (`n` 1) |

- `state`: `off`, `on`, `paused`, `waiting`. `reason`: with `off` only `version` (the machine's own off reasons are its own); with
  `paused` `player`, `trade` (the host's `pause`), `window` (a menu the server opened; it goes on by itself when the menu closes) or
  `moved` (a teleport, a death, a push of more than half a block from the anchor; it needs a `resume`); with `waiting` `full`,
  `no_rod`, `rod_low` (rods only at their keep), `no_water` (fishing) or `no_tool`, `tool_low`, `no_target` (mining). A waiting cause
  goes by itself: room in the inventory, a rod or pickaxe given, a block in sight.
- `doing` (fishing, with `on`): `cast` (the bobber flies), `wait` (it rests in water), `reel` (reeled in, the next cast follows).
- `rod`, `tool`: the item in the main hand when it is a rod or a pickaxe, `{item, dur, max}` (durability left and maximum: the stack's
  `max_damage` or the type's default; an unbreakable one has all of it), else `null`.
- `target` (mining): the block of the list the look hits, `{id, x, y, z}`, or `null`; a generator's refill (a moment of air) does not
  make it `null` (only 2 seconds without one). Only the player's own watchers may see it (the host masks positions).
- `cat`: the game's fishing loot: `fish` (cod, salmon, tropical fish, pufferfish), `treasure` (bow, enchanted book, enchanted rod, name
  tag, nautilus shell, saddle), `junk` (the rest). `ench`: the item carries an enchantment (a book's stored ones count).
- A new session (`joined`) anchors the spot where the account joined; the mode goes on (a `paused` `player`, `trade` or `moved`
  stays paused, `window` ends).

### Fishing

- **Cast and reel**: a use of the main hand's rod (Use Item; before 26.3 followed by the swing the game sends; on 26.3 the server swings
  the arm itself), before the tick's move, at a look the server already has: a look goes in an earlier tick (Grim BadPacketsJ compares
  Use Item's rotation with the last one sent).
- **The bobber** is the fishing bobber whose spawn data names the account. A **bite** is its own "biting" flag (FishingHook's entity data:
  index 8 on 1.16.x, 9 from 1.17 to 26.3, after the entity's own seven or eight entries); before 1.16 the bobber pulled down (a velocity
  of -0.2 or less) or its splash within 1.5 blocks. The reel follows 150-450 ms after the bite (the game leaves 1-2 seconds), the next
  cast 0.6-1.6 seconds after a reel.
- **In water**: with terrain, the block at the bobber is water; without terrain (the cloud's fishing client), the bobber stopped going
  across but the server still moves it (it bobs in water; on the ground it lies still and no move comes).
- **A failed cast**: no bobber within 2 seconds, a bobber at rest out of water or never at rest within 5 seconds, no bite within 60
  seconds. After five in a row the mode waits (`no_water`) and tries one cast every 30 seconds; a bobber at rest in water says `on`
  again. A bobber that caught a mob or an item is reeled in (or, with 5 or less left on the rod, freed by holding another slot a
  moment: such a reel wears a rod by up to 5).
- **Catches**: the first item of the game's fishing loot (fish, treasure or junk) that came into the inventory (main inventory, hotbar,
  off hand) within 4 seconds of a reel: more of it in a slot, or it in a slot that was empty. A reel brings one stack; anything else
  that comes in meanwhile (a server's gift, a pick-up), an item that only moved and a rod that only wore are not catches. A catch
  that does not reach the account (it fell short of a spot away from the water, or the inventory is full with `full: keep`) is not
  counted: the account should stand at the water's edge.
- **The rod**: never one a reel could break: it is used while its durability left is above `keep` and above 2 (a reel from the
  ground wears it by 2, FishingHook.retrieve). With `switch` the best other one (the hotbar first; then Lure and Luck of the Sea,
  then the least worn): a hotbar slot change, or one click with the hotbar's number key over a main inventory slot (window 0, mode 2),
  each some ticks before the next cast and never in a use's tick.
- `look`: before most casts the head turns a little (up to 12° across, 6° up or down) and comes back to the anchor's look, a few ticks
  before the cast.

### Mining

Not the client's AutoDig: the packets are the game's, in its order and timing (what the Projects anticheat, Grim `e42020a`, checks):

- **Target and face**: the first block the look hits within 4.5 blocks from the eyes (1.62, sneaking 1.27), when it is one of the list;
  every block but air and fluids stops the look as a whole one (a torch or a slab in front means no target). The face is the one the
  look enters it by (PositionBreakA).
- **A block**: a start (status 0, the face, the next sequence) and a swing, both before the tick's move (Post); a swing every tick until
  the finish (NoSwingBreak); the finish (status 2) with a swing `n` ticks after the start, where the game finishes `n - 1` ticks after
  it (`n` from the tool, Efficiency, Haste, Mining Fatigue, the block break speed attribute, the water, on the ground; FastBreak's rule
  for a start and its finish); the next start 6-9 ticks after a finish (the game's five ticks of destroy delay, then up to three at
  random; FastBreak's rule between finishes). An instant break is a start alone, with the same delay after it.
- **An abort** (status 1) faces down and carries no sequence (PositionBreakB, BadPacketsH): when the block, the hand or the look changes
  mid-dig; a menu cuts a dig and its abort goes once the menu is closed, as the game sends it.
- **After a finish** the next start waits for the server's word on that block (a generator may refill it at once; at most 10
  seconds): until then the client's view is the block as it was and the anticheat's is air (Grim AirLiquidBreak; the e2e saw a
  server's hiccup at another player's quit delay that word past a second).
- **The pickaxe**: used while its durability left is above `keep` (a block wears it by 1 at most). With `switch`, the fastest for the
  block among the hotbar's, else the main inventory's (the least worn among equals), only between blocks, a few ticks before a start.
- **The look** stays the anchor's from a start to its finish; a look (an `aim`, the idle look) comes back at least three ticks before
  the next start (RotationBreak).
- **Idle actions**, only between blocks: the head turns 5-15° and back; the sneak key goes down for 8-20 ticks; one jump (and then on
  the ground again); a step back with the back key, without turning, then the same keys forward: the same distance back to the anchor
  (only when the block behind is free at the feet and the head over a solid floor that is not magma, a cactus, fire, powder snow or
  scaffolding). Back more than 0.1 blocks off the anchor: `paused`, `moved`.
- **Room**: what the block drops with the tool (the game's loot: stone drops cobblestone, ores their raw ore or gem, with Silk Touch the
  block) must fit a stack with room or an empty slot, unless `full` is `keep`.
- **Nothing of the list in sight** for 10 seconds: `waiting`, `no_target`; the look is checked again every 30 seconds.

### Client changes for every user

- The block action sequence (1.19+: use, place, start and finish a dig) counts as the game's: 1, 2, 3, ... in each world joined or
  respawned into. Before, the first was 0 and an acknowledgement set the count back to the acknowledged number, so the next action
  repeated it (Grim BadPacketsH, experimental). An abort of the client's own dig command carries none.
- A drop of the held item (`DropSelectedItem`) goes at 0, 0, 0, facing down, without a sequence, as the game's (Grim BadPacketsL flagged
  the player's position and a sequence).

### The address it reached (`joined`)

```json
{"e":"joined","seq":2,"at":1792844158000,"user":"AfkBot_1","protocol":777,"ip":"45.94.169.25","port":25565}
```

From 4.3.0 the bridge's `joined` (every host, with or without a mode) carries the address the connection reached, after the
client's own SRV and DNS lookups (and a transfer): `ip`, the peer's IP as text (an IPv4 address mapped into IPv6 written as
IPv4; IPv6 as .NET writes it), and `port`. Both are left out when the client knows none. The launcher bridge's `joined` line gains
`ip` the same way (null when unknown); its `port` stays the port the client connected to. Through a proxy they are the proxy's.
The machine compares them with the address it checked before it started the client and refuses a mode, or halts a blocked server,
when the client's own lookup reached another one (DNS rebinding, a cut SRV answer). Additive: an older host ignores them.

### New `err` reasons

| Reason | Meaning |
| --- | --- |
| `other_mode` | a `start` while the other mode is not `off` |
| `mode_off` | `pause`, `resume` or `aim` while no mode (or that mode) runs |
| `bad_block` | a `blocks` id outside the cloud's list |
| `entities_disabled`, `terrain_disabled` | fishing without entity handling, mining without terrain handling |
| `inventory_disabled` | a mode without inventory handling (already known as `op: "init"`) |

## Version 5 (client 4.4.0): pack art

For the cloud's pack art (the PACK-ART contract, section 2): the cloud's inventory views draw a third-party server's custom menus
and items from that server's own resource packs. The client says which packs the server applies and which fonts a window title is
drawn with; the machine (`afk-host`) downloads and reads the packs itself. The client downloads nothing for this and answers the
server exactly as before (accepted, then loaded; the pack translations stay as configured).

- `pack` is an event group of its own, written only when `MCC_AGENT_EVENTS` names it (`chat,inv,win,pack`). An unset
  `MCC_AGENT_EVENTS` ("every group") does not include it: a pack's address can carry a per-player token.
- A host that names it gets `hello.v` **5** and `hello.features` with `pack` last: `["pack"]`, or with version 3's and 4's parts
  the host asked for, `["move", "fish", "pack"]`. Version 5 includes those parts only as `features` lists them. A host that does not
  name `pack` sees `v` 2, 3 or 4 and `features` as before.
- `titleFonts` on `win_open` is additive and goes to every host that gets window events, whether it names `pack` or not.

### `pack`

```json
{"e":"pack","seq":5,"at":1792844158000,"op":"push","phase":"cfg","id":"6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b","url":"https://cdn.example.net/menus.zip","hash":"0123456789abcdef0123456789abcdef01234567","forced":true}
{"e":"pack","seq":9,"at":1792844161000,"op":"pop","phase":"play","id":"6f1c2b3a-4d5e-4f60-8a9b-0c1d2e3f4a5b"}
{"e":"pack","seq":12,"at":1792844170000,"op":"clear","phase":"play","id":null}
```

| Field | Meaning |
| --- | --- |
| `op` | `push` (the server added a pack), `pop` (it removed one) or `clear` (no pack is left) |
| `phase` | `cfg`: the packet came in the configuration phase (1.20.2+: before the join, or at a proxy's server switch); `play`: in play |
| `id` | the pack's id, a UUID (lower case, with hyphens), from 1.20.3; `null` before 1.20.3 and for `clear` |
| `url` | push only: the pack's address as the server sent it (trimmed as the game trims it), an http or https URL of at most 2048 characters |
| `hash` | push only: the SHA-1 the server announced, 40 lower case hex digits, or `""` when it announced none or something else. Only a hint: the host hashes what it downloads |
| `forced` | push only: the server requires the pack (1.17+; `false` before) |

- A push is written once the client has answered the server, a removal when it arrives. Packs apply in the order of their pushes
  (first applied first, later ones over earlier ones), as in the game.
- From 1.20.3 a server can send several packs: each push is a `push` with its id. Remove Resource Pack with an id is a `pop`;
  without one ("remove all") it is a `clear`.
- Before 1.20.3 a server has one pack and a push replaces it: the client writes `clear`, then `push` with `id` null. 1.20.2 does
  the same in its configuration phase, with `phase` `cfg`.
- Nothing is written where the client reads no pack packet: 1.4.6 to 1.6.4 have none, and 1.7 sends its pack on a plugin channel
  (`MC|RPack`) that the client does not read.
- A push the game would refuse writes nothing: its address is not an http or https URL with a host (`level://`, `ftp://`, ...).
  The game answers it as a failure and keeps its packs; this client still answers it as before. A push whose address is longer than
  2048 characters is not written either; before 1.20.3 its `clear` still is, since the game replaces its one pack with it.
- A push the client does not answer (an address that does not start with `http` and no 40 character hash, a probe some plugins
  send) writes nothing.
- The game drops a server's packs when it leaves the server: the host clears its list on `left`.

### Title fonts (`titleFonts`)

```json
{"e":"win_open","seq":40,"at":1792844170000,"id":3,"type":"generic_9x6","title":"\ue001\ue002Kitler","size":54,"total":90,
 "titleRaw":{"extra":[{"font":"projects:gui","text":"\ue001\ue002"},{"text":"Kitler"}],"text":""},
 "titleFonts":[[2,"projects:gui"],[6,"minecraft:default"]]}
```

- Runs over `title` (the plain title the event already carries: cut at 256 UTF-16 units, Private Use Area glyphs kept), as
  `[[count, "namespace:path"], ...]`, in order, covering the whole title. `count` is a number of Unicode code points, not UTF-16
  units: a surrogate pair (a supplementary Private Use Area glyph, an emoji) is one. Adjacent runs of one font are one.
- A part's font is its own `font`, else its parent's (`extra`, the parts after a list's first one, a translation's arguments),
  else `minecraft:default`. A formatting code in a text keeps the font. A font without a namespace is `minecraft`'s (`gui` is
  `minecraft:gui`).
- Read from the title component as the server sent it: JSON before 1.20.3, NBT from 1.20.3 (what `titleRaw` is written from).
- Present only when some run's font is not `minecraft:default`: absent means all default. Also absent before 1.16 (components
  had no fonts), when the client's walk of the component does not come to exactly `title` (as for item spans, "Client 4.2.3"), and
  when a part that draws text names a font that is not a resource location (the game refuses such a text).

### Client changes for every user

- Bots and scripts get `ChatBot.OnResourcePackPush(id, url, hash, forced, configuration)`, after the client answered a push, and
  `ChatBot.OnResourcePackPop(id, configuration)`, when the server removes one pack (`id`) or all of them (`null`). The answers,
  the pack translations and what the client downloads stay as they were.

## Client 4.2.3: heads and styled text

For the cloud's inventory view (projects-studio `services/cloud-afk/README.md`, "Inventory"): a player head's own skin
and names and lore in the colours the game's tooltip draws them in. Items gain four optional fields; the plain `name`,
`itemName` and `lore` stay exactly as before (trade checks read them), and a host that does not know the fields ignores
them.

```json
{"slot":3,"id":"minecraft:player_head","count":1,"skin":"8a6d…0998",
 "name":"Kılıç","nameStyle":[[5,"6lo"]],
 "lore":["Hasar +12","","Yeşil kalın sade"],"loreStyle":[[[6,"7"],[3,"c"]],null,[[6,"a"],[6,"al"],[4,"o"]]]}
```

| Field | Meaning | Trust |
| --- | --- | --- |
| `skin` | a head's skin: the hash of its texture on Mojang's texture server, from the profile's `textures` property (base64 JSON, `textures.SKIN.url`; before 1.20.5 `SkullOwner.Properties.textures`), only for `http(s)://textures.minecraft.net/texture/` and 16–64 hex digits, lower case. Any other address, a cape only or a value that does not read: none. A profile with only a name or an id (the game would look the skin up) has none | server data (an address, not text) |
| `nameStyle`, `itemNameStyle` | the look of `name` and `itemName` | server or plugin text |
| `loreStyle` | one entry a `lore` line: its look, or `null`. Left out when no line has one | anyone's text |

A look is spans over the plain text: `[[length, code], ...]`, the lengths in UTF-16 code units adding up to the text's
length. A code is a colour, one of `0`–`f` (the game's 16, as its formatting codes) or `#rrggbb`, or none (the field's
own: the rarity colour for names, dark purple for lore), followed by the flags that are on, in the order `k` obfuscated,
`l` bold, `m` strikethrough, `n` underlined, `o` italic. The spans carry no text.

- The client walks the text component itself (ChatParser's `§` string loses an `italic: false` at the root and whether
  a colour came from the component or from a code in its text): `extra` inherits, a list is its first part with the
  others after it, `translate` takes the component's look and its arguments their own over it (since 4.2.4; 4.2.3 gave
  the arguments the translation's look). Codes inside a text
  follow the game: a colour code sets the colour and turns every flag off, a flag code adds its flag, `§r` goes back to
  the text's own look.
- Lore starts italic and a custom name starts italic, as in the game; `itemName` starts with no flags.
- When the walk does not come to exactly the plain text (a line break or a surrogate pair split between two parts,
  nesting deeper than 64, ...), the field has no look. A text cut at 256 characters keeps the spans of what is left. A field whose one span is the field's own look (no colour, no flags) has none
  either; adjacent spans with the same code are one; a look of more than 64 spans is left out.

## Client 4.2.4: console line looks

For the console in the game's colours, with its hovers and clicks (projects-studio `services/cloud-afk/README.md`,
"Console and logs"): a console kinds `line` event gains two optional fields. `text` stays exactly as before and is the
only text a host matches, masks, searches or gives an AI; the fields carry no text of the line, and a host that does not
know them ignores them.

```text
<nonce>@@MCC@@{"e":"line","src":"player","text":"<FrostyOtter88> lobiye geliyorum","who":"FrostyOtter88","st":[[1,""],[13,"b",0],[18,""]],"ev":[{"click":{"a":"suggest_command","v":"/tell FrostyOtter88 "},"hover":{"entity":{"id":"minecraft:player","name":"FrostyOtter88"}}}]}
```

| Field | Meaning | Trust |
| --- | --- | --- |
| `st` | spans over `text`: `[length, code]` or `[length, code, event]`, the lengths in UTF-16 code units adding up to the length of `text`, the code as in 4.2.3 (none: the line's own colour), `event` an index into `ev` | server or player text |
| `ev` | the parts' events, at most 8, each `{"click": {"a", "v"}, "hover": {...}}` with either or both | server or player text |

- Clicks: only `run_command` (its value starts with `/` and has at least 2 code units), `suggest_command`, `open_url`
  and `copy_to_clipboard`, the value 1–256 code units of well-formed text without a character of the rule list (the
  same in the client, the machine, the Worker and the apps): a control character (C0, DEL, C1), U+00AD, U+034F,
  U+061C, U+115F, U+1160, U+180E, U+200B–U+200F, U+2028–U+202E, U+2060–U+2064, U+2066–U+2069, U+3164, U+FEFF,
  U+FFA0 or a tag character (U+E0000–U+E007F). An `open_url` address is `https://` without white space, without user
  info (`@`) before the host, with a port of digits only, and with a host of two or more plain ASCII labels (letters,
  digits and inner hyphens): no Unicode or `xn--` (punycode) label, no IP address (v4, v6 or a number) and no
  `localhost` or `*.localhost`. A longer value is never cut (a cut command would be another command): that click is
  left out, as is every other action (`change_page`, `show_dialog`, `custom`, ...). A part's own click hides its
  parent's, also when it is one of those.
- Hovers, one of:
  - `{"text", "st"?}` (`show_text`): the text walked on its own, its parts' clicks and hovers not followed; line breaks
    as `\n`, at most 8 lines, the characters above left out, at most 256 code units (a cut text ends with `…`), at most
    16 spans without events;
  - `{"item": {...}}` (`show_item`): the item as "Items" writes one, without `slot`, `fp`, `cnames` and `components`
    (but a head's `minecraft:profile` `name`), read from the 1.20.5+ form (`id`, `count`, `components`: custom and item
    name, lore, profile, enchantments, damage, potion) with its looks; the form before (an SNBT `tag`) gives `id` and
    `count` only; at most 2048 bytes (past it the looks go, then lore lines from the end);
  - `{"entity": {"id", "name"?, "st"?}}` (`show_entity`): the type's registry id and the name (at most 64 code units),
    never the UUID.
- The client walks the components the server sent, as the game styles them: `extra` inherits, a list is its first part
  with the others after it, a translation's arguments keep their own looks over the translation's, codes inside a text
  follow the game (a colour code keeps the part's click and hover), and click and hover are inherited each on its own. A
  signed message is put together the way the client puts its text together (`ParseSignedChat`): the chat type's
  decoration with the decoration's style, else the message type's translation. A sender's name the client took from the
  tab list is its text, without events.
- `st` and `ev` are written only when that walk comes to exactly `text` (cut at 8192, the spans of what is left).
  Otherwise the looks come from the client's own formatted text (no `ev`); when that does not come to `text` either, the
  line has neither field. The client's own lines (`client`, `error`), and the titles and action bar of protocols before
  1.17, get their looks from their formatting codes.
- Caps: at most 64 spans (a line with more has neither field); at most 8 distinct events (the parts of any further one
  have no index); `st` and `ev` together at most 4096 bytes of JSON: past it the hovers go first, then the events, then
  the spans. Adjacent spans with the same code and event are one; a line whose one span has no look and no event has no
  `st`.
- Only with the console kinds on: otherwise the client keeps no component of a line.

## Client 4.2.4: dialog cards

For a server's dialog (1.21.6+: notices, confirmations, multi-action lists, server links) drawn as a card in the cloud
console (projects-studio `services/cloud-afk/README.md`, "Dialog cards"). Only with the console kinds on, like the
looks; the `connecting` event then lists `"caps":["dialog"]`, and a host turns the cards on by that, not by the
client's version.

```text
<nonce>@@MCC@@{"e":"dialog","rev":3,"dialog":{"title":"Kurallar","titleSt":[[8,"6l"]],"body":[{"text":"Kuralları oku.","st":[[14,"7"]]}],"inputs":[{"key":"team","kind":"option","label":"Takım","options":[{"id":"red","label":"Kırmızı"},{"id":"blue","label":"Mavi"}],"initial":"red"}],"buttons":[{"i":1,"label":"Katıl","a":"run_command","v":"/team join $(team)"},{"i":2,"label":"Kabul","a":"custom"},{"i":3,"label":"Kapat","a":"close"}],"cancel":true,"play":true,"cols":2}}
<nonce>@@MCC@@{"e":"dialog","rev":3,"clear":true}
<nonce>@@MCC@@{"e":"dialogres","rev":3,"ok":false,"why":"cmd"}
```

- `rev` counts the dialogs of one connection (a nested dialog is the next one); the host keeps no dialog across a
  `connecting`, `joined` or `disconnected`. `clear` also reports a dialog the card cannot show as the game does: the
  console keeps the client's plain lines of it.
- `title` (at most 128 code units), each `body` part's `text` (at most 512, line breaks as `\n`, at most 16 lines;
  at most 8 parts; an item part is its description) and every `label` (at most 64) come without formatting codes and
  without the characters of the rule list ("Client 4.2.4: console line looks"), cut with `…`; `titleSt`, `st` and
  `labelSt` are their looks as spans (at most 16, 64 and 16 of them).
- `inputs`, at most 8, keys `[A-Za-z0-9_]{1,32}` and each once: `text` (`max` 1–256, `multiline`, `initial`), `bool`
  (`initial`; `onTrue` and `onFalse`, what a command template gets), `option` (1–16 `options`, ids 1–64 code units,
  `initial` one of them), `range` (`start`, `end`, `step`, `initial`, finite). `hideLabel` when the game hides the
  label.
- `buttons`, at most 12, `i` the button's number: `run_command` (`v` the template, starting with `/`: the client runs a
  dialog's command with or without one), `open_url`, `suggest_command` and `copy_to_clipboard` (`v` as a console click:
  1–256 code units outside the rule list, never cut; an address as the console's rule wants it), `custom` (a custom
  click: its id and payload stay in the client), `dialog` (opens a nested one), `close`.
- `cancel`: the card may close the dialog (the game lets the player close it, and closing runs no command). `play`:
  false while the client is configuring, when no command runs. `cols` 1–4.
- A dialog with anything else (an unknown action or input, a value outside the rules, more than the caps above) or of
  more than 8192 bytes is reported as `clear`.

The host presses with an internal command on stdin (the host's own line: a player's line never starts with `\`):

```text
\dialog act {"rev":3,"i":1,"inputs":{"team":"blue"},"cmd":"/team join blue"}
\dialog act {"rev":3,"cancel":true}
```

- Only on the dialog of `rev`, and only when the client shows it as a card. The inputs are set first (each checked as
  `\dialog set` checks it, and as a value: at most 256 code units outside the rule list, a line break only in a
  multiline text), then button `i` is pressed: a `run_command` button only in play and only when `cmd` is exactly its
  template filled in from the inputs (what the player confirmed); the client never sends another command.
- The line holds no `%` (the client expands `%name%` in its internal commands): the host writes it inside JSON strings
  as `\u0025`. At most 4096 characters.
- The answer is one `dialogres` event: `ok`, or `why`: `line` (unreadable), `stale` (another dialog, or none), `button`,
  `input`, `cmd`, `phase` (a command while configuring), `cancel` (the card may not close it), `failed`. Nothing is
  printed to the console.

## Client 4.2.5: side events

For a host that keeps the classic console: the looks of console lines and the server's dialogs without console kinds.

- On with `MCC_CONSOLE_SIDE`, a comma-separated list of `looks` and/or `dialogs` (unknown parts ignored), together with
  the launcher bridge and a valid nonce (as console kinds). While `MCC_CONSOLE_KINDS=1` is on, console kinds carry both
  and the side events stay off.
- The console prints exactly what it prints without them: every console line, its order and its bytes stay as they are.
- `looks`: right before a chat line the console prints (the server's chat and system messages, as `Log.Chat` prints
  them), the client writes `<nonce>@@MCC@@{"e":"looks","text":"…","st":[…],"ev":[…]}`: `text` is that line as the host
  reads it (no formatting codes, one line, at most 8192 code units), `st`/`ev` its looks as in "Client 4.2.4: console line
  looks". The client's signature mark (`▌` before a system line, a signed or a modified one, as `[Signature]` sets it) is
  part of the printed line: `text` starts with it and `st` covers it first, one span of its colour (a line without
  looks of its own then has two spans: the mark's, and the rest without a look). It is written only
  when the printed line is exactly `text` (a timestamp or a cut changes it: then the line goes without looks), and never
  for a line the console does not print. A host attaches the looks only to the very next console line, only when that
  line is `text`, and never shows the side line itself.
- `dialogs`: everything in "Client 4.2.4: dialog cards" (the `dialog` events, `caps: ["dialog"]` in `connecting`,
  `\dialog act`, `dialogres`), while the console keeps printing the dialog as text as before.

### Client 4.2.5: dialog card details

The `dialog` object gains optional fields (a host or app that does not know them ignores them):
- Caps: up to 64 buttons and 16 body parts; a longer list is cut (the first ones) and the dialog says `"cut": true`
  instead of being reported closed. Up to 16 inputs (never cut: a dialog with more is still reported closed). At most
  16384 bytes.
- A body part may be an item: `{"text", "st"?, "item": {…}, "noTip"?: true, "noDeco"?: true}`: `item` as the live
  inventory and the hovers write items (`id`, `count`, `name`, `lore`, …), `text` its own description (empty when it
  has none), `noTip` / `noDeco` when the game draws no tooltip / no decorations for it.
- A button may have `"tip"` (its tooltip, `"tipSt"` its looks, at most 256 code units and 8 lines) and `"w"` (its
  width, 1 to 1024; left out at the game's default 150, which the game's packet leaves out too). A button list's
  `cols` is the game's two when the dialog leaves `columns` out (multi_action, dialog_list, server_links); a notice
  has one, a confirmation two.
- A text input with `multiline` may have `"lines"` (its line count, ≤ 64) and `"height"` (≤ 512).
- A range input may have `"fmt"`: its label format in the client's language, with two `%s` (or `%1$s`, `%2$s`), at most
  64 code units, as the game writes "label: value".
- `"after"`: `none` or `wait` when a press does not close the dialog (the game's `after_action`; absent: close).
- `"exit": {"label", "labelSt"?}`: the dialog's own exit button's label, when the card may close it (`cancel` true);
  pressing it is the `cancel` press.

### Client 4.2.5: what the game sends, its waiting screen and its menus

What a press sends is what Minecraft's own client sends for the same press:
- A `run_command` button says `"tpl": true` for a `minecraft:dynamic/run_command`: `v` is its template, filled in as the
  game fills it (`StringTemplate`): each `$(name)` once, left to right, never inside a value; a name without an input
  is filled in with nothing; `$` without `(` is text. A template the game would refuse (no variable, `$(` without `)`,
  a name of other characters than letters, digits and `_`) is never shown. `"tpl": false` (`minecraft:run_command`):
  `v` is sent as it is. A filled-in command starting without `/` gets one. Without `tpl` (client 4.2.4) every command
  is a template filled in as 4.2.4 fills it (each input's `$(key)` replaced in turn, a text's `\` and `"` escaped, a
  number as passed).
- Values in a template: a text escaped as the game's `StringTag.escapeWithoutQuotes` (`"`, `'` and `\` with a
  backslash, `\b \t \n \f \r`, other control characters as `\xHH`); a `bool` its `onTrue` / `onFalse`; an `option` its
  id; a `range` a whole number as an integer, else as Java's `Float.toString` (`2.5`, `1.0E-4`).
- A `range` with a `step` takes only `initial + n × step` inside the range (the game counts its steps from the initial
  value, in floats); without one any value of the range. Its `initial` is the value the game's slider shows before it is
  moved (without a step, the initial value through the slider's own float sums). A press passes a range's value as the
  shortest plain decimal that reads back as the same float (no exponent).
- A text takes no section sign, control character or DEL (a line break only when `multiline`), as the game's field.
- `minecraft:custom` sends its payload as it is; `minecraft:dynamic/custom` its additions with every input's value
  over them (a text as a string, a `bool` as a byte, a `range` as a float).
- After a press the game closes the dialog (`after` absent), keeps it (`none`: the card stays as it is, values too) or
  shows its "waiting for response" screen (`wait`): `{"e":"dialog","rev","wait":true}`, the next revision. The server's
  clear does not end it, a new dialog does; the player leaves it (the game's "Back", enabled after 5 seconds) with
  `\dialog act {"rev","cancel":true}` on its revision, which sends nothing and is answered as a close, then
  `{"e":"dialog","rev","clear":true}`. A button that opens a dialog opens it whatever `after` says.
- A dialog list (`minecraft:dialog_list`) shows one button a dialog (a tag's in the server's order), labelled with the
  dialog's external title (else its title) and as wide as the list's `button_width`; server links one button a link.
  A dialog the client does not know reports the list closed. The game's own dialogs `minecraft:server_links`,
  `minecraft:custom_options` and `minecraft:quick_actions` (sent without data by a server that knows the client has
  them) are the game's.

Menus: what the game's pause screen and its quick actions key open, as the game picks them (the dialog tags
`minecraft:pause_screen_additions` and `minecraft:quick_actions`; one dialog opens itself, more open the game's list of
them; an empty pause tag offers the server links when there are any):

```text
<nonce>@@MCC@@{"e":"menus","pause":{"label":"Kurallar","labelSt":[[8,"6"]]},"quick":{"label":"Quick Actions..."}}
\dialog act {"open":"quick"}
<nonce>@@MCC@@{"e":"dialog","rev":7,"dialog":{…}}
<nonce>@@MCC@@{"e":"menures","menu":"quick","ok":true}
```

- `menus` comes whenever they change (the server's tags or links, the play phase): `pause` and `quick` each when there
  is one the card can show, labelled as the game labels its button (cut like a `label`); none while configuring.
- `\dialog act {"open":"pause"|"quick"}` opens it in play as the game does (a dialog event first), answered by
  `menures`: `ok`, or `why` `menu` (none now) or `line`.

## Client 4.2.6: the game's own screens close a dialog

The game shows one of its own screens in a dialog's place, and the dialog (or its "waiting for response" screen) is
gone: its world loading screen at every respawn and every join, its reconfiguration screen when the server starts a
configuration in play, its connection screen at a transfer or when the connection ends. A proxy's server switch
(Velocity, BungeeCord) is one of these: from 1.20.2 a configuration the proxy starts, then the new server's join; before,
a join and a respawn, or respawns. Client 4.2.6 closes the dialog at each of them as the game does, nothing sent to the
server and nothing printed, and reports the close as before:

```text
<nonce>@@MCC@@{"e":"dialog","rev":3,"clear":true}
<nonce>@@MCC@@{"e":"joined","user":"Kaan_07","host":"play.example","port":25565,"protocol":775}
```

- No new event: a host or an app that knows `clear` needs nothing new. The close comes before the bridge's `joined` or
  `disconnected` of the same moment; at a configuration's start the menus follow (none while configuring).
- A dialog the server shows while configuring stays open until the join right after (the game's world loading screen
  closes it then, as it closes any other).
- Older clients report none of these closes: a host keeps no dialog across `joined` (above), which a proxy's switch from
  1.20.2, and every switch of a server with dialogs (1.21.6+), ends in. Menus are not dialogs: they stay across `joined`,
  as the client reports the new server's right before it.

## Host notes (`afk-host`)

- Give the child exactly two extra descriptors and nothing else: the write end of the event pipe as fd 3 and
  the read end of the operation pipe as fd 4, both without `FD_CLOEXEC` (Rust's `std::process::Command` has no
  option for this: `pre_exec` with `dup2`, or the `command-fds` crate). Close the parent's copies of the child
  ends after spawning, so EOF works both ways.
- Read fd 3 continuously on its own task; the client drops events rather than wait for a slow reader.
- A bot restarted by the host is a new process: `seq` starts again at 1. Keep the host's own `boot` id per spawn
  and drop any state (open window, `ws`, cursor) of the old process.
- Every window operation needs the `win` and `ws` of the window the host checked; take them from the latest
  `win_open`. After `err` `wrong_window` or `stale`, re-read the window (`snapshot` `win`) before trying again.
- The last gate (`agentgate.rs`) decides what may be sent; the bridge repeats the shape checks above as a second
  line, not instead of it.

## Lean mode (client 4.2.2, `MCC_LEAN`)

For many small and mostly idle clients on one machine. `MCC_LEAN=1` turns every part on, a comma separated list
(`palettes,socket`) only the parts it names; unset, nothing changes. No part changes what the client does in game or
shows; each skips work whose result nothing in a cloud profile reads:

| Part | What the client skips |
| --- | --- |
| `palettes` | The block, entity and item palettes of a feature that is off (terrain and movements, entity handling, inventory handling) are built on first use instead of at every connect, and without terrain the client no longer looks for a top slab above its head every 300 ms (with no terrain every block reads as air; the look only built the block palette). A client with the feature on builds its palette at connect, as before |
| `socket` | The packet reader no longer wakes every 10 ms to look for data: it waits on the socket (at most 100 ms, for cancellation) |
| `book` | Advancements, their tab and the recipe book (`Advancements`, `SelectAdvancementTab`, `UnlockRecipes`, `RecipeBookAdd`, `RecipeBookRemove`, the legacy statistics) are neither parsed nor kept: the `/achievement` and `/recipebook` commands and a script's `GetAchievements()` see none |

`MCC_LEAN_TRACE=1` (measurements only, never set by the host) writes one technical stderr line, with the first stack
frames, when a palette left for later is built after all.

Measured (28 Oct 2026, 26.3 on a local Canvas server, Linux container, the cloud profile; afk-host's runtime settings
`MALLOC_ARENA_MAX=2`, `DOTNET_TieredCompilation=0` with the ReadyToRun package): 32.5 MiB of anonymous, shared JIT and
kernel memory per client against 43-44 MiB for 4.2.1 with the earlier settings, linear from 1 to 30 clients; 0.67 % of
a core per idle client against 0.84 %, 60 context switches a second against 140; 0.75 CPU seconds to join against 2.0.

## Compatibility

- Without the two descriptor variables nothing of the agent bridge runs, and the only visible change for other
  users is the stdout hardening above (only with `MCC_LAUNCHER_BRIDGE`). Version 2's console kinds and strict values
  run only with their own variables (`MCC_CONSOLE_KINDS`, `MCC_MATCH_VARS`), version 3's movement only with
  `MCC_AGENT_MOVE=1`, version 4's modes only with `MCC_AGENT_FISH=1` or `MCC_AGENT_MINE=1`.
- Since 4.3.0, for every user: the block action sequence counts as the game's and a drop of the held item goes as the game's
  ("Version 4", "Client changes for every user"). Movement, AntiAFK and plain AFK send what they sent before.
- Since 4.1.2, for every user: from 1.21.6 an entity action goes to the server in that version's form (sneaking is
  the Player Input packet's sneak key, the other Player Command ids moved down by two). Before, AntiAFK's "sneak" sent
  "leave bed" and "start sprinting" to 1.21.6 and later servers.
- Since 4.2.1, for every user: NBT strings (text components from 1.20.3: chat, titles, team prefixes, item names and
  lore; tag names; item NBT before 1.20.5) are read and written as Java's modified UTF-8. Before, every character
  outside the Basic Multilingual Plane (an emoji in a chat prefix) arrived as six U+FFFD, and the client wrote NBT
  strings back as plain UTF-8.
- Since 4.2.2: lean mode, only with `MCC_LEAN` (above). The Linux packages are published ReadyToRun (code compiled
  ahead of time: less to compile at start, and code pages that all clients on a machine share).
- Since 4.2.4: the console line looks (above), only with `MCC_CONSOLE_KINDS`; the item spans of 4.2.3 keep a
  translation's arguments' own looks.
- Since 4.2.4: dialog cards (above), only with `MCC_CONSOLE_KINDS`. For every user: a dialog's command without `/`
  runs as a command (before, the client sent it as chat).
- Since 4.2.6, for every user: a respawn, a join, a configuration the server starts in play, a transfer and the
  connection's end close the open dialog as the game does (before, it stayed open, and `/dialog` could still press it
  on the next server).
- Since 4.2.7, for every user: no play packet goes while the server configures the client (a proxy's server switch
  from 1.20.2, or before the first join): a chat line waits in the client's queue until play, a plugin message goes as
  the configuration's own, any other play packet (AntiAFK's sneak, a bot's action) is not sent then. Before, one sent in
  that moment was read as another packet and the proxy dropped the connection (Velocity: "An internal error occurred in
  your connection").
- Since 4.2.8, for every user: a server teleport is answered as the game answers it, right away and whatever its id
  (anticheats send their setbacks with negative ids: Grim's `random.nextInt() | Integer.MIN_VALUE`): from 1.9 Accept
  Teleportation with the id, then, for a client with terrain and movements, the position and look once with the ground
  flag off (1.8: that move alone; 26.3: the acceptance with the position and look, as before). A relative yaw or pitch
  adds to the player's own look in every version, and the look is rounded as that version's client rounds it. Before, a
  negative id was taken for "no id": nothing was sent, the setback came again every tick and the anticheat kicked the
  player (Grim BadPacketsN with AimDuplicateLook); before 26.3 a relative look also snapped the view to its 0/0.
- Since 4.2.8, with terrain and movements: a move carries the rotation the move was made with, only when it changed
  (a walk's turns toward its waypoints reach the server; a look already sent is not sent again); a look at the place
  the player stands no longer stops its motion; the sneak key any bot pressed crouches the physics; from 1.21.2 the
  movement keys go as Player Input before the move when they change (at most once a tick, with the sneak key), and
  Client Tick End goes after every tick (before, only from 26.3). Before, an anticheat saw a player walk without its
  forward key, sideways to where it looked, at full speed while sneaking, and stop dead at each waypoint.
- Since 4.2.8, with terrain and movements: after a join (a proxy's server switch too) or a respawn the player does not
  move until the server places it and the chunk it stands in is loaded, and a walk does not go on into the new world
  (a movement operation answers `not_ready` until then). Before, after a proxy's switch the physics went on walking
  the last server's ground and sent that position to the new server.
- Since 4.2.9, for every user with inventory handling: while a screen is open (a window the server opened, until it
  or the client closes it; the player's own inventory from a click on it until half a second after the last one, still
  without a close packet) every key is up for the server, as the game releases them when a screen opens: from 1.21.2
  a Player Input with no key down, sneaking (before 1.21.6 its Player Command) and sprinting stop, and a window click
  or close goes only once the server knows (at once, or after the next tick's Player Input). With terrain and
  movements the player stands meanwhile (no walk, no jump, no crouch); AntiAFK's clock stops (no sneak toggle, no
  walk) and the bridge's `step`, `goto`, `approach` and `follow` wait (no stuck count; their time limit runs on); a
  `sneak` operation reaches the server when the screen closes. Then the held keys go down again with the next tick.
  A sneak or sprint Player Command goes only when it changes what the server knows. Before, an account clicked a trade
  window with AntiAFK's sneak key down and Grim MultiActionsC cancelled every click ("sneaking=true", x15 in 33 s).
- Since 4.2.10, for every user with inventory handling: a server's close of the player's own inventory (window 0) only
  closes the screen, as in the game: the player inventory and the cursor stay as they are, and `inv` keeps reporting
  them (the server sends again only the slots its close changes, such as a crafting grid or cursor put back). Paper
  sends such a close whenever a plugin closes the player's inventory with no window open; a window the client still
  lists then closes too, since the server has none open. Before, the close emptied the player inventory until the next
  respawn or window: after a TradeSystem trade an account's `inv` no longer showed the items it kept (3 apples before,
  one sold) and the sale went to staff review. The cursor is the open window's, as in the game from 1.17: when a window
  closes (the server's close, or the client's own) `inv` reports the cursor empty, and the item the server puts back
  shows in its slot. An item the server sets by player inventory index (Set Player Inventory from 1.21.2, window -2
  before: an item put back, a picked block) shows where the game shows it: the hotbar at slots 36-44, the main
  inventory at 9-35, the armor at 5-8 (head to feet), the off hand at 45, and in an open window's player part too.
  Before, the client wrote the index as a slot: an item put back in the hotbar showed in the crafting grid or an armor
  slot (`inv` slots 0-8).
- Since 4.2.11, with terrain and movements: the physics moves as the game's does, so an anticheat that replays the
  move (Grim) predicts the very same one. A move resolves its fall first and then the longer way sideways, so a slow
  step does not fall off an edge a tick early and a walk climbs a half block, a stair or a path edge as the game does;
  the sneak key holds the player back at an edge the way the game tests it, and slows it down a tick after it goes down
  (and up); a walk turns by the game's sine table and the yaw the move sends; and the packets that came in are handled
  before the ticks due. The server's own movement and sneaking speeds count (Swift Sneak, a Speed or Slowness effect;
  26.1 to 26.3, and before 1.20.6), the crouching box is 1.5 high (a player who cannot stand up crouches and walks
  slowly without the sneak key), a diagonal goes as the game's square input from 1.21.5, and sprinting starts and stops
  as the game's does (the server hears of sprinting, not of the key). Before, an account walking into a wall or an
  edge drew clusters of Simulation flags, and a walk could stop at a half block the game climbs. At a proxy's server
  switch the player stands still (movement operations answer `not_ready`) from the moment the server starts
  configuring the client, not only from the join that follows: before, a tick in between sent the last server's
  position to the new one. AntiAFK searches its walk off the client tick: the client no longer stops for up to 2
  seconds while it searches.
- Since 4.4.0: version 5's `pack` events (and `hello.v` 5) only for a host whose `MCC_AGENT_EVENTS` names `pack`; `win_open`
  gains `titleFonts` for every host with window events (additive, ignored by an older host). For every user: bots and scripts get
  `OnResourcePackPush` and `OnResourcePackPop`; the answers to a pack and what the client downloads stay as they were.
- Other changes the bridge needed, active for every user:
  - the client follows the server's cursor item (1.21.2+ cursor packet, carried item of a full resync);
  - an item's removed components are kept (`Item.RemovedComponents`);
  - when a server sent its own enchantment registry, an id it does not name as a vanilla enchantment is
    reported as unknown instead of the vanilla enchantment that has that id by default;
  - bots get every chat line through `ChatBot.OnChatReceived(text, message)`, with `message.isOverlay`,
    `message.isProfileless` and (while the agent bridge runs) `message.clicks`;
  - `McClient.SendRenameItemInWindow(windowId, name)` names the item in a given anvil window.
