# Remaining validation

- `DesktopSurfaceCovered` is reproducible during anchored startup with the
  desktop raised. This is distinct from minimize/restore. Recheck a
  `BrowserExitTimeout` after blocked navigation separately.
- On physical mixed displays, check taskbars, Win+D, lock and unlock in longer
  sessions. Off-screen rendering and a short menu/gesture test are separate checks.
- Verify focus, drag cancellation, IME and display/DPI changes on real devices.
  Do not infer remote-session support from a local run.
- Unexpected destruction of the projection window can leave `Active` displayed
  until Explorer sends `TaskbarCreated`. Verify that loss of the actual window
  stops the session without treating normal disposal as a failure.
- Keep native stop controls independent of browser responsiveness. Require
  explicit approval for Explorer attachment and recovery experiments.
