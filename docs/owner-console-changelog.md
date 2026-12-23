# Owner console changelog

Append entries in increasing ID order. Each entry starts with a level-two heading
in the form `## <positive integer> - <one-line summary>`. Follow it with one
`Surface fingerprint: sha256:<64 lowercase hex digits>` line and one or more
`- ` navigation lines. Each navigation line names the keys or command for one
added or changed console view, tab, or command.

The fingerprint covers every binding row in registry order, including dialog rows.
The fields are command, usage, key, Ctrl, scope, effect, owner, confirms, noun,
hint label, key help, and command help. After the binding rows, the fingerprint
includes each Settings tab title, help keys, and all tab footer variants in tab
order, then the Decisions, Board, and Activity pane footer variants in that
order. Each of these strings is encoded as a single-field row. The canonical
text joins fields with U+001F and rows with U+001E. Null is U+0000. Booleans use
`True` and `False`, and enum values use their declared names. Text line endings
are normalized to LF.
Literal backslashes and U+0000, U+001E, and U+001F in field values are escaped as
`\\`, `\0`, `\x1e`, and `\x1f`. The digest is SHA-256 over the UTF-8 text.

## 1 - Find Provider connections in Settings.

Surface fingerprint: sha256:a6fb5b7831f11e5c78569860ce0129e2d70635810f7bbc3f8d07044cdf77dafd

- Type `:settings` to open Settings.
- Press Left/Right to switch to Provider connections.
- Type `:news` to read and acknowledge console changes.

## 2 - Open Settings from any pane.

Surface fingerprint: sha256:f04c5c82da23758760fa23b6e8fbcb7504dc7c1b621bf6eea4906fd59d9e797d

- Press `s` in any pane to open Settings, or type `:settings`.
- Press `?` and see the Settings section for all six tabs and their keys.

## 3 - See provider sign-in status and which agent roles use each connection.

Surface fingerprint: sha256:608e69855daebe49a1f879db3b61695c76e05ad8ff6591d3ab2263a4111bf7b8

- Press `s` in any pane or type `:settings`, then use Left/Right to open Provider connections.
- Use Up/Down to select a provider. Press `c` to check its connection or `r` to reload the list.
- When offered, press `s` to sign in or `d` for device-code sign-in. After signing in, press `t` to report your return, or press `x` to stop waiting.

## 4 - Open Provider connections from a fleet hold.

Surface fingerprint: sha256:0dcbeca515d05e7e75367b043dddfcb436467e7e95a803424cc2892b4c3897c7

- Type `:fleet`, then press `s` when a hold offers sign-in to open Provider connections with that provider selected.

## 5 - Select an unused profile in Provider connections.

Surface fingerprint: sha256:e749659d6e887d4a68ea6a30dc2c4d3169e2b7f3d78c561d5eef319a030ff45c

- Press `s` or type `:settings`, then use Left/Right to open Provider connections.
- Use Up/Down to reach **Not in use**. Press Enter to expand it and Up/Down to select a profile. Press Enter on the group or a profile to collapse it.
- Use the keys shown for the selected profile. Press `s` to sign in when offered, `t` to report your return, and `c` to check the connection.

## 6 - ACTIVITY shows outcomes by default.

Surface fingerprint: sha256:cdc93a5ec32348c85fdb474a7c36ba4048b9947785d98eb7fe270cbcfa78561d

- Check the ACTIVITY title to see which view is active. It starts in outcomes.
- Type `:outcomes` to show all events. Type it again to return to outcomes.

## 7 - Open Decisions from the header with d.

Surface fingerprint: sha256:e58cd64447b010983d50a48e9d8ec5fa705d748c2ebb67709f3d0f07a8c307c5

- Press `d` to open Decisions and `Esc` to return to the previous pane.
- The fixed key hints show `d decisions` and Tab switches between BOARD and ACTIVITY.
