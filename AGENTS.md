# DesktopProjection working instructions

## Mission and authority

Build toward interactive projection of cooperative application content onto
Windows 11 surfaces, beginning with the desktop. The project is currently in
controlled-prototype iteration and E02 input qualification, not a finished universal host.

Read `ClaudeProjects\desktop-projection\SESSION-BOOTSTRAP.md` first, then the
current `BACKLOG.md` and the root `README.md`. Archived
notes and private assistant memory are historical context, not stronger authority.
`CLAUDE.md` points here so different coding assistants share the same rules.
Use `ClaudeProjects\desktop-projection\DOCS-INDEX.md` for the complete document
inventory. Every new/moved document needs a role and content summary there.

## Workspace boundaries

- `prototypes\DesktopProjection.Controlled` is the only active .NET 10
  experiment. Its input capabilities remain unqualified until the manual gates pass.
- Reusable offline content belongs in `samples`; checks belong in `tests`/`scripts`.
- Research, plans, specs, scratch work, handoff, and experiment evidence stay in
  `ClaudeProjects\desktop-projection`. Do not scatter competing requirements
  or assistant-specific plans across the root.
- The .NET 9 baseline, recovery tool and historical publishes are preserved
  outside the working tree. Do not reuse them as production or automatic rollback.
- Archived instructions use neutral filenames such as `project-instructions.md`,
  never automatically discovered `CLAUDE.md` or `AGENTS.md`.
- Keep SDK and IDE-generated output centralized under ignored `artifacts\build`,
  not project-local `bin`/`obj` directories. Remove only specifically reviewed
  paths; preserve original/historical assets and verify archives before deleting
  loose copies. Never run broad cleanup or disable the IDE to prevent caching.

## Implementation rules

1. Separate target attachment, content rendering, input ownership, session policy,
   display mapping, and diagnostics. No renderer-specific HWND discovery in core.
2. Treat session kind, requested/effective backend, interaction state, and quality
   policy independently. Local vs RDP is not a complete architecture.
3. Prefer native input to an owned/focused HWND. Raw Input observation is not a
   replacement for focus, IME, pointer capture, or exclusive routing.
4. A user action has one semantic owner. Never accept duplicate keystrokes or fix
   them by disabling the desktop's icon list. Keep icons/taskbar usable outside
   an explicitly approved active region.
5. WorkerW/Progman attachment is undocumented and opt-in. Probe, check failures,
   retain rollback state, and invalidate all cached handles on Explorer changes.
6. Use public renderer APIs in the new host, typed interop, explicit coordinate
   spaces, bounded retries, cancellation/generations, and deterministic cleanup.
7. Do not claim support for an untested build/session/device. A normal-window pass
   is not a desktop, RDP, touch, or IME pass.
8. Keep native errors and degraded reasons visible. Do not convert failure into
   silent fallback or use arbitrary timing to hide input-ownership bugs.

## Research and dependency rules

Date findings; distinguish documented contracts, inspected source, observations,
proposals, and unknowns. Verify search summaries against primary sources.
Record upstream commit and license before reuse. Current DeskBox and Lively
revisions are GPL; public visibility is not permission to assume MIT.

Prefer .NET 10 LTS and small native boundaries for new work.
Evaluate WinUI 3 for the control UI, not as a grant to embed inside
system processes. Add packages only for a demonstrated need, pin versions, and
update lockfiles intentionally. Do not introduce preview SDKs, services, native
brokers, or multiple rendering frameworks without a recorded decision.
Do not ship diagnostic WebView2 browser flags as production dependencies. The
full archive audit supplies corrections to the older blanket flag recommendations.

## Safety and diagnostics

Do not patch Windows binaries, inject into Explorer/Task Manager, disable security
controls, change Shell-wide styles/icons, or restart Explorer on the working
desktop as a routine build/test step. Invasive research requires a separate
approved VM-only experiment with rollback and a lawful provenance basis.

Interactive tests require an approved session and independent stop control.
No automatically launched desktop prototype, RDP session, recovery utility, or
downloaded third-party executable. No routine logging/export of keystrokes, IME
text, clipboard data, page content, credentials, or token-bearing URLs.

## Validation and handoff

Run the smallest relevant checks:

```powershell
dotnet restore .\DesktopProjection.sln --locked-mode
dotnet build .\DesktopProjection.sln --no-restore
.\scripts\Test-Workspace.ps1
node --test .\tests\InputLab.Tests.cjs
.\scripts\Test-Controlled.ps1
```

For an organized source-tree handoff, use `Test-Workspace.ps1 -RequireClean`.
It permits only the designated centralized SDK output and rejects stray caches.
Controlled `-RendererSmoke` checks use only off-screen windows and do not register
global hotkeys or inject input. They are not permission to open a visible desktop
surface or claim native/RDP/IME qualification.

For documentation-only work, check local links/structure as applicable; no C#
rebuild is needed. For input/backend work, also execute the specific manual
experiment matrix. Record `pass`, `fail`, `not-run`, or `unsupported` honestly.

At session end, update `SESSION-BOOTSTRAP.md` and `BACKLOG.md` with completed work,
decisions, remaining gates, and reproducible commands. Save durable project facts
there rather than requiring access to one assistant's private memory.
Also update the bootstrap at task start and meaningful intermediate checkpoints
so work can be handed over before completion. Keep the handoff and backlog concise
and current-state based: replace superseded checkpoints instead of appending
per-run history, repeated outcomes or transcripts. Retain only what is needed to
resume safely, including process identity while an experiment is still running.
Keep detailed runs in project evidence and link only what supports the current
decision. Do not create competing session summaries.
Window policy is independent of input:
Ordinary remains default, and opt-in DesktopCompanion observations are not proof
of real global Win+D or local/RDP qualification.
The user's 2026-09-17 direction makes unresolved RDP Win+D residency non-blocking
for current Ordinary/Focused input work. Compare the legacy APIs when useful,
but do not automatically reintroduce its thread-input attachment/activation path.
InputLab trial matches, trusted DOM flags, and operator declarations are evidence
for review, not automatic native-input certification.
