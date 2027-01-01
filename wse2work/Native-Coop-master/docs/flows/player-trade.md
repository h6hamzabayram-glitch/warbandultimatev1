# Player <-> player trade (barter on map encounter)

Status: implemented, untested in-game (no compiler available to build/run
this patch in this environment -- Python 2.7 module system, not present
here). Validated by hand: every new identifier cross-checked for spelling,
all edited files pass `ast.parse` (basic Python syntax), and the control
flow was traced line-by-line against the existing NPC-merchant trade path
it reuses. Please smoke-test in-game before relying on it.

## What changed

Previously `script_game_event_party_encounter` (module_scripts.py) treated
every non-center, non-locked, non-quest-escort encounter as hostile,
including a chance encounter with another connected player's party --
friends bumping into each other on the map. There was no trade/gift path
for that case.

Now: if the encountered party belongs to another *active* player
(`party_get_player_id` / `player_is_active`), the encounter never goes to
battle. Both sides are offered a trade instead.

## Flow (current)

1. One player clicks the other's party; both get the native map conversation.
2. "I have something for you" opens the native loot screen with an EMPTY left side.
3. Items dragged to the left are given when the screen closes. Nothing can be
   taken from the partner; no gold moves. The server checks the giver holds the
   item and the receiver has a free slot.

Untested in-game. No two-sided confirm window and no PvP fight option.
