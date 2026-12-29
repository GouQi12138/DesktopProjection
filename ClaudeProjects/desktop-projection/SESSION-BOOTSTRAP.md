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
