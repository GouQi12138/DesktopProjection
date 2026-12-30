# Offline InputLab

Open `index.html` in a normal browser to inspect the fixture without touching the
desktop hierarchy. The guarded prototype launcher uses this same file through a
`file:` URI. No server, package installation, download, host bridge, or external
resource is needed.

The page supplies a countable activation button, pointer-capture area, two-axis
scroll region, keyboard/IME field, focus observations, and a metadata-only report.
It records all observed events rather than hiding suspected duplicates. Counters
cover the entire run; only the latest 200 event records are retained.

## E02A guided trials

Use the controlled host with **Focused + Ordinary** for the input baseline; Win+D
desktop residency is a separate, non-blocking compatibility investigation.
Context selectors are **operator-declared**, not detected or verified by the page.

1. Choose a case and, where applicable, an action count. **Test context** offers
   session, backend, window policy, layout, icon layer, interaction and device.
   Unknowns can stay Unspecified. The lists open inline, including in PerDisplay.
2. Press **Start trial**. This clears the test text and resets the scroll region,
   not completed trial history. Existing held pointers must be released first.
3. Perform the specified actions. Entered text remains only in the local field.
   Confirm manual actions and external-target isolation only if actually observed.
4. Press **Finish trial**, inspect the comparison, then **Create metadata report**.
   Exporting is still a deliberate copy, not an automatic file/network operation.

| Case | Observations compared |
|---|---|
| Button activations | Exactly the configured number of button actions; missing/duplicate actions remain visible |
| A key presses | Unmodified A downs/ups must alternate; overlapping downs, repeats and modifiers are flagged without exporting key values |
| Drag outside pad | Starts, moves, pad exits, release/cancel/capture loss, observed pointer types and outstanding contacts; not proof of cross-monitor routing |
| Wheel directions | Both signs on both axes plus actual scroll-position changes; wheel events alone do not pass the comparison and are not counted as detents |
| IME commit | One or more composition segments and a local match with the fixed displayed CJK sample |
| IME cancel | Exactly one composition ends without commit data and with an empty field; committing then deleting is reported separately |

Quick count trials default to 10 actions. The full-count references are 1,000
activations, 1,000 key sequences, and 50 drag sequences. A short matching diagnostic
does not meet those counts. One IME trial is not the full 30-sequence
commit/cancel/keyboard-navigation matrix.

Outcomes are `match`, `mismatch`, `incomplete`, `interrupted`, or `cancelled`.
Window blur/page hiding interrupts a running trial rather than silently resuming it.
Reset cancels the active trial but retains its record; clearing completed history
is a separate explicit action. The latest 50 trials are retained, with an explicit
discarded-trial count if older records are dropped. The displayed report is a
snapshot; starting a trial, clearing history or resetting clears that snapshot.

The export adds `qualification` alongside the existing recorder/viewport fields.
It includes expected/observed metadata, public sample IDs and match booleans,
browser trust/synthetic counts, declared context and operator declarations.
It does not contain the actual key values, composition strings, or final typed text.
**Every trial retains `nativeQualification = pending-separate-manual-review`.**
Matching counters, trusted DOM events, and checked declarations are evidence for
review, not automatic certification of physical origin, focus, or desktop isolation.

Reports include event type, sequence, elapsed browser time, target ID, available
numeric pointer/wheel metadata, modifier/repeat flags, trust flag, active pointers,
and viewport geometry. They exclude key values/codes, entered/IME text, clipboard,
page URL, and arbitrary event properties. Only deliberate copy from the report
field exports anything; there is no automatic download, storage, or network path.
Use test text anyway: text remains visible in the editable field until reset/close.

Counts prove only what the page received. They do not prove physical click counts,
input-to-photon latency, desktop icon isolation, host focus, remote-device fidelity,
or accessibility of mirrored source content. JS `isTrusted` also does not prove
physical hardware origin.

See the [host guide](../../README.md) for the launcher and automated checks.
