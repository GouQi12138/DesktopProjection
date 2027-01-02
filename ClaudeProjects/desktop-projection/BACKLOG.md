# Remaining validation

The following checks need an approved session on the real desktop. Automated
window checks use a stand-in for Explorer and no physical input.

- Minimize/restore the controls and use Win+D twice; the preset, settings and
  action buttons must remain visible after restore.
- The operator reports conflicts when changing Windows taskbar display settings
  during projection. Reproduce with two displays, changing one setting at a time
  (auto-hide or show on all displays). Check both working areas, input ownership,
  the reported stop reason and whether a restart restores the selected layers.
  Keep the user's taskbar settings unchanged during routine checks.
- File Explorer: navigate on one display only, check Backspace, lock/unlock
  and Stop without closing any other Explorer windows.
- Task Manager: after Stop, open it normally. Its window must have the size and
  position that it had before the projection.
- Start and stop each desktop placement, with the button and with the hotkey. Check that
  icons and taskbars stay usable and that nothing remains after **Exit**.
- With the desktop in the foreground, click a text field in the page and type. Each
  character must reach the page exactly once.
- Restart Explorer while a page is attached. The controls must stay open and report
  `SurfaceWindowLost`, the page must not reopen by itself, and **Start** must work again.
- On physical displays, check Win+D, lock and unlock, drag cancellation, IME, and a change
  of resolution or scale in longer sessions. Do not infer remote-session support.
- The controls disappeared twice without a recorded crash; the cause is not known. No exit
  code was recorded, so nothing ties either run to the console problem that is now fixed.
  If it happens again, repeat the run with `-TraceLifetime` and read the last state and
  the exit code.

## Isolated evaluation

Investigate a reported native access violation on repeated early desktop loss.
On the hidden test desktop only, start two interactive folder views, end the
stand-in after 200 ms, wait for `SurfaceWindowLost`, restart the stand-in 200 ms
later and repeat. Check that reopening no longer fails in `BrowseToIDList`.
This is distinct from the operator's earlier control-panel disappearances.
