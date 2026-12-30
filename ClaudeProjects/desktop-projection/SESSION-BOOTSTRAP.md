# DesktopProjection handoff

2026-12-29. [Build, launch and validation](../../README.md) cover the only
active host, `prototypes\DesktopProjection.Controlled`, and its checks.
The older .NET 9 host, recovery utility, research, historical traces and
pre-consolidation checks are preserved in the local 2026-12-29 snapshot,
outside the source tree. They are not build dependencies.

Keep one renderer for the shared viewport. Use `WorkerWExperimental` with
`Ordinary` for explicit local desktop attachment, `PerDisplay` for mixed
layers, and the ordinary preview for standalone input checks. Never start
an interactive surface unattended. See [open checks](BACKLOG.md).

The panel checks the policy before enabling Start. Refresh reloads the display
list; Stop releases the page. The offline fixture uses in-page lists.
In a local three-display InputLab test, displays 2 and 3 were interactive and
the page on display 1 stayed behind the icons. After the capture fix the scene stayed
active through drag cancellation and return from the desktop menu. The stop
hotkey released it. File drops onto the projection remain disabled.

On Windows 11 build 26737, all four off-screen anchored restore trials failed
before demotion and all four passed after it, with the topmost guard intact.
The final run passed 65 policy, 22 InputLab and 19 off-screen browser checks.
Run the [checks](../../README.md#check-the-build) from a short path.

The README graphics are plain SVG files in `docs\images`. Do not add screenshots.
