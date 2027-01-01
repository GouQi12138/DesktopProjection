# Remaining validation

These need an approved session on the real desktop. The window checks use a stand-in for
Explorer and no physical input.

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
