using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesktopProjection.Controlled.Checks;

internal sealed class RendererSmoke : ApplicationContext
{
    private readonly Backend _backend;
    private readonly Interaction _interaction;
    private readonly WindowPolicy _windowPolicy;
    private readonly string? _anchorFault;
    private readonly DisplayLayout _layout;
    private readonly IconLayer _iconLayer;
    private readonly System.Windows.Forms.Timer _start = new() { Interval = 1 };
    private readonly string _runDirectory = Path.Combine(AppContext.BaseDirectory, "smoke", Guid.NewGuid().ToString("N"));
    public int ExitCode { get; private set; } = 1;

    public RendererSmoke(Backend backend, Interaction interaction, WindowPolicy windowPolicy, string? anchorFault = null,
        DisplayLayout layout = DisplayLayout.SelectedDisplay, IconLayer iconLayer = IconLayer.AboveIcons)
    {
        _backend = backend;
        _interaction = interaction;
        _windowPolicy = windowPolicy;
        _anchorFault = anchorFault;
        _layout = layout;
        _iconLayer = iconLayer;
        _start.Tick += async (_, _) =>
        {
            _start.Stop();
            await RunAsync();
        };
        _start.Start();
    }

    private async Task RunAsync()
    {
        ProjectionSurface? surface = null;
        ProjectionSession? session = null;
        var browserExited = false;
        string? runtime = null;
        string? failure = null;
        Failure? sessionFailure = null;
        long pauseMilliseconds = -1;
        long? faultStopMilliseconds = null;
        string? orderingFailureCode = null;
        var activations = 0;
        var qualificationTrials = 0;
        var controlSelectionCases = 0;
        var presentationChecks = new List<string>();
        var anchorSnapshots = new List<DesktopOrderSnapshot>();
        long missingNotificationRestoreMilliseconds = -1;
        var desktopSignals = new SimulatedDesktopSignals();
        var parented = _backend == Backend.WorkerWExperimental;
        var initialForeground = NativeMethods.GetForegroundWindow();
        long? parentWindow = null;
        try
        {
            var source = ContentSource.Create(null);
            CheckControlSelections(HostOptions.Parse([]), source);
            controlSelectionCases++;
            CheckPanelReadiness();
            foreach (var backend in Enum.GetValues<Backend>())
            foreach (var interaction in Enum.GetValues<Interaction>())
            foreach (var windowPolicy in Enum.GetValues<WindowPolicy>())
            foreach (var layout in Enum.GetValues<DisplayLayout>())
            {
                CheckControlSelections(HostOptions.Parse(["--backend", backend.ToString(),
                    "--interaction", interaction.ToString(), "--window-policy", windowPolicy.ToString(),
                    "--layout", layout.ToString()]), source);
                controlSelectionCases++;
            }
            CheckControlSelections(HostOptions.Parse(["--backend", "WorkerWExperimental", "--interaction", "Passive", "--icon-layer", "BehindIcons"]), source);
            controlSelectionCases++;
            CheckControlSelections(HostOptions.Parse(["--backend", "WorkerWExperimental", "--interaction", "Focused", "--layout", "SpanDisplays",
                "--icon-layer", "PerDisplay", "--foreground-monitors", "unavailable-display"]), source);
            controlSelectionCases++;
            if (parented)
                Check.True(SessionProbe.Read() is { CanInteract: true, Kind: SessionKind.Local }, "Parented checks require an unlocked Local session.");
            var wallpaper = _iconLayer == IconLayer.BehindIcons ? DesktopWallpaperLayer.Probe() : null;
            wallpaper?.Verify(IntPtr.Zero);
            Directory.CreateDirectory(_runDirectory);
            session = new ProjectionSession(plan =>
            {
                surface = new ProjectionSurface(plan, source, Path.Combine(_runDirectory, "profile"), offscreen: true,
                    desktopSignals: desktopSignals, wallpaper: wallpaper);
                Check.True(!NativeMethods.IsWindowVisible(surface.Handle), "Surface became visible during handle creation");
                Check.Equal(_layout == DisplayLayout.SpanDisplays ? new IntPtr(1) : IntPtr.Zero,
                    NativeMethods.GetPropW(surface.Handle, NativeMethods.NonRudeProperty),
                    "Fullscreen-detection policy before showing");
                return surface;
            });
            DisplayArea[] displays = _layout == DisplayLayout.SpanDisplays
                ? [new("left", true, new(-640, -240, 640, 480), new(-640, -240, 640, 440), 96),
                   new("right", false, new(0, 0, 640, 480), new(0, 0, 640, 440), 144)]
                : [new("test", true, new(0, 0, 1280, 900), new(0, 0, 1280, 900), 96)];
            await session.StartAsync(new(_backend, _interaction, null,
                    _layout == DisplayLayout.SpanDisplays ? null : new(0, 0, 800, 600), true, _windowPolicy, _layout, _iconLayer),
                new(0, SessionKind.Local, true, true), displays, true);
            Check.Equal(ProjectionState.Active, session.Status.State, "Off-screen renderer activation");
            Check.True(surface is not null, "No renderer was created");
            var active = surface!;
            runtime = active.RuntimeVersion;
            Check.Equal(parented ? NativeMethods.GetShellWindow() : IntPtr.Zero,
                NativeMethods.GetParent(active.Handle), "Unexpected surface parent");
            if (parented)
            {
                parentWindow = active.DesktopParentHandle.ToInt64();
                Check.Equal(active.DesktopParentHandle.ToInt64(), session.Status.Presentation!.ParentWindow,
                    "Parent attachment was omitted from native status");
                Check.Equal(initialForeground, NativeMethods.GetForegroundWindow(), "Foreground changed during the parented probe");
            }
            Check.True(NativeMethods.GetForegroundWindow() != active.Handle, "Off-screen surface stole foreground focus");
            Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(active.Bounds)), "Smoke surface overlaps a monitor");
            var styles = NativeMethods.GetWindowLongW(active.Handle, -20);
            Check.True((styles & 8) == 0, "Surface became persistently topmost");
            if (_layout == DisplayLayout.SpanDisplays)
            {
                CheckSpanRegion(active);
                presentationChecks.Add("SpanFullscreenDetectionOptOutBeforeShow");
                var viewport = await active.WebView.ExecuteScriptAsync("[innerWidth * devicePixelRatio, innerHeight * devicePixelRatio]")
                    .WaitAsync(TimeSpan.FromSeconds(5));
                using var size = JsonDocument.Parse(viewport);
                Check.True(Math.Abs(size.RootElement[0].GetDouble() - 1280) <= 2 &&
                    Math.Abs(size.RootElement[1].GetDouble() - 720) <= 2, "The browser does not have one full-span viewport");
                presentationChecks.Add("OneViewportWithNativeGapAndTaskbarExclusion");
            }
            if (_interaction == Interaction.Passive)
            {
                var passiveStyles = NativeMethods.WsExNoActivate | NativeMethods.WsExLayered | NativeMethods.WsExTransparent;
                Check.Equal(passiveStyles, styles & passiveStyles, "Passive window styles");
            }
            if (wallpaper is not null)
            {
                wallpaper.Verify(active.Handle);
                Check.True(!active.Enabled && session.Status.Presentation!.IconWindow == wallpaper.Icons.ToInt64() &&
                    session.Status.Presentation.WallpaperWindow == wallpaper.Wallpaper.ToInt64(), "Background state is not explicit or disabled");
                presentationChecks.Add("DisabledContentBetweenExistingIconsAndWallpaper");
            }

            var result = await active.WebView.ExecuteScriptAsync("""
                (() => {
                    document.getElementById("reset").click();
                    document.getElementById("trial-case").value = "click-count";
                    document.getElementById("trial-case").dispatchEvent(new Event("change"));
                    document.getElementById("trial-expected").value = "1000";
                    document.getElementById("trial-context-device").value = "Synthetic";
                    document.getElementById("trial-start").click();
                    for (let i = 0; i < 1000; i++) document.getElementById("click-target").click();
                    const input = document.getElementById("text-input");
                    input.value = "E01_PRIVATE_SENTINEL";
                    input.dispatchEvent(new KeyboardEvent("keydown", { key: "E01_PRIVATE_SENTINEL", bubbles: true }));
                    input.dispatchEvent(new InputEvent("input", { data: "E01_PRIVATE_SENTINEL", bubbles: true }));
                    input.dispatchEvent(new CompositionEvent("compositionupdate", { data: "E01_PRIVATE_SENTINEL", bubbles: true }));
                    document.getElementById("trial-finish").click();
                    document.getElementById("trial-case").value = "ime-commit";
                    document.getElementById("trial-case").dispatchEvent(new Event("change"));
                    document.getElementById("trial-start").click();
                    input.dispatchEvent(new CompositionEvent("compositionstart", { data: "", bubbles: true }));
                    input.value = InputLabQualification.samples.ime;
                    input.dispatchEvent(new CompositionEvent("compositionupdate", { data: input.value, bubbles: true }));
                    input.dispatchEvent(new CompositionEvent("compositionend", { data: input.value, bubbles: true }));
                    document.getElementById("trial-finish").click();
                    document.getElementById("export").click();
                    const serialized = document.getElementById("report").value;
                    const report = JSON.parse(serialized);
                    return {
                        inlineChoices: [...document.querySelectorAll("select")].every(item => item.size > 1 && item.value),
                        activations: report.buttonActivations,
                        history: report.recentEvents.length,
                        redacted: !serialized.includes("E01_PRIVATE_SENTINEL") && !serialized.includes(InputLabQualification.samples.ime),
                        trialComparisons: report.qualification.trials.map(trial => trial.comparison),
                        qualificationStates: report.qualification.trials.map(trial => trial.nativeQualification),
                        syntheticClicks: report.qualification.trials[0]?.eventEvidence.syntheticEvents,
                        imeSampleMatched: report.qualification.trials[1]?.sampleMatches,
                        trialError: document.getElementById("trial-error").textContent
                    };
                })()
                """).WaitAsync(TimeSpan.FromSeconds(10));
            using (var data = JsonDocument.Parse(result))
            {
                activations = data.RootElement.GetProperty("activations").GetInt32();
                Check.True(data.RootElement.GetProperty("inlineChoices").GetBoolean(), "Trial choices must be inline and initialized");
                Check.Equal(1000, activations, "Actual WebView2 DOM action count");
                Check.Equal(200, data.RootElement.GetProperty("history").GetInt32(), "Bounded history");
                Check.True(data.RootElement.GetProperty("redacted").GetBoolean(), "Input text escaped into the report");
                var comparisons = data.RootElement.GetProperty("trialComparisons").EnumerateArray().Select(value => value.GetString()).ToArray();
                qualificationTrials = comparisons.Length;
                Check.True(comparisons.SequenceEqual(["match", "match"]), "Guided trial UI did not complete the count and IME cases");
                Check.Equal(1000, data.RootElement.GetProperty("syntheticClicks").GetInt32(), "Trial lost synthetic provenance");
                Check.True(data.RootElement.GetProperty("imeSampleMatched").GetBoolean(), "IME sample was not compared locally");
                Check.Equal("", data.RootElement.GetProperty("trialError").GetString(), "Trial UI reported an error");
                Check.True(data.RootElement.GetProperty("qualificationStates").EnumerateArray()
                    .All(value => value.GetString() == "pending-separate-manual-review"), "Synthetic trials were promoted to native qualification");
            }
            Check.True(NativeMethods.GetForegroundWindow() != active.Handle, "Scripted trial setup stole foreground focus");
            Check.True(!active.WebView.Settings.AreHostObjectsAllowed && !active.WebView.Settings.IsWebMessageEnabled, "Content bridge is not disabled");
            Check.True(!active.ExternalDropAllowed, "External file drops are enabled");

            if (_windowPolicy == WindowPolicy.DesktopAnchoredExperimental)
            {
                await CheckResidencyAsync(active, desktopSignals, presentationChecks, anchorSnapshots);
            }
            else if (_windowPolicy == WindowPolicy.DesktopCompanion)
            {
                using (var nativeSignals = new NativeDesktopSignals())
                {
                    nativeSignals.Start();
                    Check.True(nativeSignals.IsWatching && nativeSignals.Read().ShellAvailable, "Native desktop observation is unavailable");
                    nativeSignals.Dispose();
                    Check.True(nativeSignals.ReleaseSucceeded && !nativeSignals.IsWatching, "Native desktop observation was not released");
                }
                presentationChecks.Add("NativeForegroundRegistrationAndCleanup");
                Check.True(desktopSignals.Started, "Companion did not start its signal source");
                Check.True(active.IsStateWatchdogRunning, "Companion has no independent state watchdog");
                Check.Equal(IntPtr.Zero, active.DesktopAnchorHandle, "Companion created a resident reference");
                desktopSignals.Change(new(ForegroundKind.OtherApplication, true));
                await UntilAsync(() => !NativeMethods.IsWindowVisible(active.Handle), "Other-app policy hide");
                Check.Equal(IntPtr.Zero, active.DesktopAnchorHandle, "Other-app transition created a resident reference");
                Check.Equal(ProjectionState.Active, session.Status.State, "Policy hide disposed the renderer");
                presentationChecks.Add("OtherApplicationHidesWithoutDisposal");
                await Task.Delay(200);
                var recovery = Stopwatch.StartNew();
                desktopSignals.Change(new(ForegroundKind.Desktop, true, "WorkerW"), notify: false);
                await UntilAsync(() => NativeMethods.IsWindowVisible(active.Handle) && !NativeMethods.IsIconic(active.Handle), "Desktop restore without a foreground notification");
                recovery.Stop();
                missingNotificationRestoreMilliseconds = recovery.ElapsedMilliseconds;
                Check.True(missingNotificationRestoreMilliseconds < 1000, "Missing-notification recovery exceeded the off-screen one-second budget");
                Check.True(NativeMethods.GetForegroundWindow() != active.Handle, "Policy restore stole focus");
                Check.Equal(PresentationTrigger.StateWatchdog, active.Presentation!.Trigger, "Silent restore trigger");
                Check.Equal("WorkerW", active.Presentation.ForegroundWindowClass, "Native class diagnostic");
                presentationChecks.Add("DesktopRestoresWithoutForegroundNotification");
                var notificationCount = 0;
                active.PresentationChanged += _ => notificationCount++;
                var readCount = desktopSignals.ReadCount;
                await Task.Delay(600);
                Check.True(desktopSignals.ReadCount > readCount, "The watchdog did not continue without events");
                Check.Equal(0, notificationCount, "Stable watchdog checks flooded presentation notifications");
                Check.Equal(IntPtr.Zero, active.DesktopAnchorHandle, "Stable companion created a resident reference");
                presentationChecks.Add("StableWatchdogReadsWithoutLogFlood");
                desktopSignals.Change(new(ForegroundKind.OtherApplication, true), notify: false);
                await UntilAsync(() => !NativeMethods.IsWindowVisible(active.Handle), "Silent other-app transition");
                Check.Equal(PresentationTrigger.StateWatchdog, active.Presentation!.Trigger, "Silent hide trigger");
                presentationChecks.Add("OtherApplicationHidesWithoutForegroundNotification");
                desktopSignals.Change(new(ForegroundKind.Unknown, true));
                await UntilAsync(() => active.Presentation?.Foreground == ForegroundKind.Unknown, "Transient unknown foreground");
                await Task.Delay(200);
                desktopSignals.Change(new(ForegroundKind.Desktop, true, "Progman"), notify: false);
                await UntilAsync(() => NativeMethods.IsWindowVisible(active.Handle), "Transient foreground settles without a second event");
                presentationChecks.Add("TransientUnknownRecoversWithoutSecondNotification");
                NativeMethods.ShowWindow(active.Handle, 7);
                Check.True(NativeMethods.IsIconic(active.Handle), "Owned minimize did not take effect");
                await UntilAsync(() => !NativeMethods.IsIconic(active.Handle), "Companion minimized-window restore");
                Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(active.Bounds)), "Restored smoke window overlaps a monitor");
                Check.True(NativeMethods.GetForegroundWindow() != active.Handle, "Minimize recovery stole focus");
                presentationChecks.Add("OwnedMinimizeRestoresOffscreenWithoutActivation");
                desktopSignals.Change(new(ForegroundKind.Host, true));
                await UntilAsync(() => active.Presentation?.Foreground == ForegroundKind.Host, "Host foreground before Z-order check");
                Check.Equal(IntPtr.Zero, active.DesktopAnchorHandle, "Host foreground retained desktop-only ordering");
                using (var occluder = new NonactivatingWindow
                {
                    AutoScaleMode = AutoScaleMode.None,
                    StartPosition = FormStartPosition.Manual,
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    Bounds = active.Bounds,
                })
                {
                    occluder.Show();
                    Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(occluder.Bounds)), "Z-order probe overlaps a monitor");
                    Check.True(NativeMethods.SetWindowPos(active.Handle, occluder.Handle, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010),
                        "Could not place the visible surface behind the owned probe");
                    Check.True(NativeMethods.IsWindowVisible(active.Handle) && IsAboveInZOrder(occluder.Handle, active.Handle),
                        "Z-order regression requires a visible surface below the owned probe");
                    desktopSignals.Change(new(ForegroundKind.Desktop, true, "Progman"));
                    await UntilAsync(() => IsAboveInZOrder(active.Handle, occluder.Handle), "Visible desktop-entry Z-order restore");
                    Check.True((NativeMethods.GetWindowLongW(active.Handle, -20) & 8) == 0, "Z-order restore made the surface topmost");
                    var foreground = NativeMethods.GetForegroundWindow();
                    Check.True(foreground != active.Handle && foreground != occluder.Handle, "Z-order regression stole foreground focus");
                }
                presentationChecks.Add("VisibleDesktopEntryRaisesAboveOwnedWindow");
                var retained = await active.WebView.ExecuteScriptAsync("JSON.parse(document.getElementById('report').value).buttonActivations")
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Check.Equal("1000", retained, "Presentation changes lost page state");
                presentationChecks.Add("PageStateRetained");
            }
            else if (parented)
            {
                Check.True(desktopSignals.Started == (_iconLayer == IconLayer.BehindIcons) && !active.IsStateWatchdogRunning,
                    "Unexpected parented observation or top-level order correction");
                Check.Equal(initialForeground, NativeMethods.GetForegroundWindow(), "Foreground changed during the parented renderer probe");
                presentationChecks.Add("ExistingProgmanParentWithoutOrderCorrectionOrInputForwarding");
            }
            else
            {
                Check.True(!desktopSignals.Started, "Ordinary mode registered desktop observation");
                Check.True(!active.IsStateWatchdogRunning, "Ordinary mode started a watchdog");
                NativeMethods.ShowWindow(active.Handle, 7);
                await Task.Delay(600);
                Check.True(NativeMethods.IsIconic(active.Handle), "Ordinary window unexpectedly auto-restored");
                NativeMethods.ShowWindow(active.Handle, 4);
                Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(active.Bounds)), "Ordinary restore overlaps a monitor");
                presentationChecks.Add("OrdinaryMinimizeNotAutoRestored");
            }

            using var faultDesktop = _anchorFault == "shell-change" ? new NonactivatingWindow
            {
                AutoScaleMode = AutoScaleMode.None,
                StartPosition = FormStartPosition.Manual,
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                Bounds = active.Bounds,
            } : null;
            if (_layout == DisplayLayout.SpanDisplays)
            {
                if (!parented)
                {
                    NativeMethods.ShowWindow(active.Handle, 7);
                    await UntilAsync(() => session.Status.Failure is { } failure
                        ? throw new SurfaceException(failure) : !NativeMethods.IsIconic(active.Handle), "Span minimized-window restore");
                    Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(active.Bounds)), "Restored span overlaps a monitor");
                    presentationChecks.Add("SpanMaskSurvivesNativeMinimizeRestore");
                }
                CheckSpanRegion(active);
            }
            var activeHandle = active.Handle;
            var pauseAnchor = active.DesktopAnchorHandle;
            var busy = active.WebView.ExecuteScriptAsync("const until = performance.now() + 2000; while (performance.now() < until) {}");
            await Task.Delay(100);
            var watch = Stopwatch.StartNew();
            if (_anchorFault is not null)
            {
                if (_anchorFault == "anchor-loss")
                    Check.True(DestroyWindow(pauseAnchor), "Could not remove the owned desktop reference");
                else
                    desktopSignals.Change(new(ForegroundKind.Desktop, true, "simulated-replacement", faultDesktop!.Handle.ToInt64()));
                await UntilAsync(() => session.Status.State == ProjectionState.Degraded, "Ordering fault did not fail closed");
                faultStopMilliseconds = watch.ElapsedMilliseconds;
                orderingFailureCode = session.Status.Failure?.Code;
                Check.Equal(_anchorFault == "anchor-loss" ? "DesktopAnchorChanged" : "DesktopShellChanged",
                    orderingFailureCode, "Ordering fault reason");
                Check.True(!NativeMethods.IsWindow(activeHandle) && !NativeMethods.IsWindow(pauseAnchor),
                    "Ordering failure left the surface or anchor alive");
                Check.True(faultStopMilliseconds < 1500, "Ordering failure waited for the busy page");
                presentationChecks.Add(_anchorFault == "anchor-loss" ? "MissingReferenceFailsClosed" : "ChangedDesktopFailsClosed");
                watch.Restart();
            }
            session.Suspend("NativePauseSmoke");
            watch.Stop();
            pauseMilliseconds = watch.ElapsedMilliseconds;
            Check.Equal(ProjectionState.Suspended, session.Status.State, "Native pause state");
            Check.True(active.IsDisposed, "Paused surface was not disposed");
            Check.True(active.DesktopParentHandle == IntPtr.Zero, "Pause retained an attachment target");
            Check.True(!NativeMethods.IsWindow(pauseAnchor) && active.DesktopAnchorHandle == IntPtr.Zero,
                "Pause retained a desktop anchor");
            Check.True(pauseMilliseconds < 1500, "Native pause waited for the busy page");
            var readsAfterPause = desktopSignals.ReadCount;
            desktopSignals.Change(new(ForegroundKind.Desktop, true));
            await Task.Delay(600);
            Check.True(active.IsDisposed && session.Status.State == ProjectionState.Suspended, "Desktop signal resurrected a paused window");
            Check.True(!active.IsStateWatchdogRunning, "Paused watchdog is still running");
            Check.Equal(readsAfterPause, desktopSignals.ReadCount, "A paused or disposed surface continued polling");
            if (DesktopPresentationPolicy.IsCompanion(_windowPolicy) || _iconLayer == IconLayer.BehindIcons)
                Check.True(desktopSignals.Disposed, "Desktop signal source was not released");
            presentationChecks.Add("PauseDisarmsAndPreventsResurrection");
            try { await busy.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (COMException) { }
            catch (InvalidOperationException) { }
            catch (OperationCanceledException) { }
            ExitCode = 0;
        }
        catch (Exception exception) when (exception is CheckException or SurfaceException or TimeoutException or
            COMException or InvalidOperationException or IOException or UnauthorizedAccessException or
            ConfigurationException or ArgumentException or NullReferenceException)
        {
            failure = exception is SurfaceException rendererFailure ? rendererFailure.Failure.Code : exception.GetType().Name;
            // Keep the session's own reason; disposal below would otherwise replace it with HostClosed.
            sessionFailure = session?.Status.Failure;
            Console.Error.WriteLine(exception);
            ExitCode = 1;
        }
        finally
        {
            session?.Dispose();
            surface?.Dispose();
            if (surface?.BrowserProcessId is { } browserId)
            {
                try
                {
                    using var browser = Process.GetProcessById(checked((int)browserId));
                    await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    browserExited = true;
                }
                catch (ArgumentException) { browserExited = true; }
                catch (TimeoutException)
                {
                    failure = "BrowserExitTimeout";
                    ExitCode = 1;
                }
            }
            var report = new
            {
                schemaVersion = 1,
                experiment = parented ? "E05-parented-renderer" : _layout == DisplayLayout.SpanDisplays ? "E04-shared-span" :
                    _windowPolicy == WindowPolicy.Ordinary ? "E01" :
                    _windowPolicy == WindowPolicy.DesktopAnchoredExperimental ? "W05" : "W02",
                recordedAtUtc = DateTimeOffset.UtcNow,
                osVersion = Environment.OSVersion.Version.ToString(),
                osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                hostRuntime = RuntimeInformation.FrameworkDescription,
                actualSession = SessionProbe.Read(),
                requestedBackend = _backend,
                requestedInteraction = _interaction,
                windowPolicy = _windowPolicy,
                layout = _layout,
                iconLayer = _iconLayer,
                result = ExitCode == 0 ? "pass" : "fail",
                failure,
                sessionFailure,
                scope = parented
                    ? "Approved off-screen WebView2 under existing Progman, synthetic DOM events, native pause and detach; no physical input qualification"
                    : _anchorFault is null
                    ? "Off-screen real WebView2, synthetic DOM events, native host pause during a bounded busy page"
                    : "Off-screen real WebView2, ordering fault during a bounded busy page, fail-closed disposal followed by suspended-state checks",
                policyEnvironmentSimulated = true,
                nativeInputAndImeQualified = false,
                rdpQualified = false,
                realGlobalWinDTested = false,
                desktopSignalsSimulated = !parented || _iconLayer == IconLayer.BehindIcons,
                wallpaperPreparationSent = false,
                foreignParentTested = parented,
                parentWindow,
                anchorFault = _anchorFault,
                orderingFailureCode,
                faultStopMilliseconds,
                anchorSnapshots,
                presentationChecks,
                missingNotificationRestoreMilliseconds,
                webViewRuntime = runtime,
                activations,
                qualificationTrials,
                controlSelectionCases,
                inputQualification = "synthetic-trial-observations-only",
                pauseMilliseconds,
                browserProcessId = surface?.BrowserProcessId,
                browserExited,
                profileDirectory = Path.Combine(_runDirectory, "profile"),
            };
            var suffix = (_windowPolicy == WindowPolicy.Ordinary ? "" : "-" + _windowPolicy) +
                (_anchorFault is null ? "" : "-" + _anchorFault) +
                (_layout == DisplayLayout.SelectedDisplay ? "" : "-" + _layout) +
                (_iconLayer == IconLayer.AboveIcons ? "" : "-" + _iconLayer);
            var reportPath = Path.Combine(AppContext.BaseDirectory, $"renderer-smoke-{_backend}-{_interaction}{suffix}.json");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true }));
            Console.WriteLine(HostJson.Serialize(report));
            ExitThread();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _start.Dispose();
        base.Dispose(disposing);
    }

    private static async Task CheckResidencyAsync(ProjectionSurface surface, SimulatedDesktopSignals signals,
        List<string> checks, List<DesktopOrderSnapshot> snapshots)
    {
        using (var nativeSignals = new NativeDesktopSignals(observeOrder: true))
        {
            nativeSignals.Start();
            Check.True(nativeSignals.IsWatching && nativeSignals.IsOrderWatching, "Resident order observation is unavailable");
            nativeSignals.Dispose();
            Check.True(nativeSignals.ReleaseSucceeded && !nativeSignals.IsWatching && !nativeSignals.IsOrderWatching,
                "Resident desktop observers were not released");
        }
        checks.Add("NativeForegroundAndDesktopOrderObservationCleanup");
        var handle = surface.Handle;
        var reference = surface.DesktopAnchorHandle;
        Check.True(NativeMethods.GetWindow(handle, 4) == IntPtr.Zero, "Resident content acquired a hidden owner");
        var style = NativeMethods.GetWindowLongW(handle, -20);
        Check.True((style & NativeMethods.WsExToolWindow) != 0 && (style & NativeMethods.WsExAppWindow) == 0,
            "Resident content has an unwanted taskbar style");
        Check.True(surface.Presentation?.Order is { DesktopRaised: false, AboveShell: true, SurfaceTopmost: false },
            "Resident content did not start at the normal desktop boundary");
        snapshots.Add(surface.Presentation!.Order!);
        using var application = new NonactivatingWindow
        {
            AutoScaleMode = AutoScaleMode.None,
            StartPosition = FormStartPosition.Manual,
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            Bounds = surface.Bounds,
        };
        Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(application.Bounds)), "Application fixture overlaps a monitor");
        application.Show();
        foreach (var foreground in new[] { ForegroundKind.OtherApplication, ForegroundKind.Desktop, ForegroundKind.Host, ForegroundKind.Unknown })
        {
            signals.Change(new(foreground, true));
            await UntilAsync(() => surface.Presentation?.Foreground == foreground, "Resident foreground observation");
            Check.True(NativeMethods.IsWindowVisible(handle) && IsAboveInZOrder(application.Handle, handle),
                "Foreground change hid content or raised it over the application");
        }
        foreach (var insertion in new[] { IntPtr.Zero, new IntPtr(-1) })
        {
            Check.True(NativeMethods.SetWindowPos(handle, insertion, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010),
                "Could not issue an external raise request");
            Check.True(IsAboveInZOrder(application.Handle, handle) &&
                (NativeMethods.GetWindowLongW(handle, -20) & 8) == 0,
                "Resident window accepted an unsolicited raise");
        }
        var notifications = 0;
        surface.PresentationChanged += _ => notifications++;
        await Task.Delay(600);
        Check.Equal(reference, surface.DesktopAnchorHandle, "Stable desktop reference was replaced");
        Check.Equal(0, notifications, "Stable residency flooded diagnostics");
        Check.True(NativeMethods.GetForegroundWindow() != handle, "Residency stole focus");
        snapshots.Add(surface.Presentation!.Order!);
        checks.Add("OwnerlessToolWindowWithoutAppWindowStyle");
        checks.Add("PersistentBelowApplicationAcrossForegroundChanges");
        checks.Add("SynchronousZOrderRaiseRejection");
        checks.Add("StableDesktopReferenceWithoutRepositionLoop");
        CheckDesktopLayerTransitions(checks, snapshots);
        var retained = await surface.WebView.ExecuteScriptAsync("JSON.parse(document.getElementById('report').value).buttonActivations")
            .WaitAsync(TimeSpan.FromSeconds(5));
        Check.Equal("1000", retained, "Residency lost renderer state");
        checks.Add("PageStateRetained");
    }

    private static void CheckDesktopLayerTransitions(List<string> checks, List<DesktopOrderSnapshot> snapshots)
    {
        using var surface = new OrderingWindow("content");
        using var desktop = new OrderingWindow("desktop");
        using var application = new OrderingWindow("application");
        var anchor = new DesktopOrderAnchor(surface.Handle);
        try
        {
            _ = anchor.Place(desktop.Handle);
            Move(desktop.Handle, anchor.Handle);
            var resting = anchor.Verify(desktop.Handle);
            Check.True(!resting.DesktopRaised && IsAboveInZOrder(application.Handle, surface.Handle),
                "Normal desktop placement did not stay below the application");
            snapshots.Add(resting);
            Move(surface.Handle, IntPtr.Zero);
            Move(application.Handle, IntPtr.Zero);
            Move(desktop.Handle, surface.Handle);
            var positionsBeforeAlignedTransition = surface.PositionChanges;
            var alreadyAligned = anchor.Verify(desktop.Handle);
            Check.True(alreadyAligned.DesktopRaised && IsAboveInZOrder(application.Handle, surface.Handle),
                "An already aligned raised desktop lost its application ordering");
            Check.Equal(positionsBeforeAlignedTransition, surface.PositionChanges,
                "An already aligned band transition repositioned content");
            snapshots.Add(alreadyAligned);
            checks.Add("AlignedBandTransitionDoesNotRepositionContent");
            Move(desktop.Handle, IntPtr.Zero);
            var raised = anchor.Verify(desktop.Handle);
            Check.True(raised.DesktopRaised && IsAboveInZOrder(surface.Handle, desktop.Handle) && !raised.SurfaceTopmost,
                "Raised desktop did not restore non-topmost content");
            snapshots.Add(raised);
            Move(application.Handle, IntPtr.Zero);
            var belowApplication = anchor.Verify(desktop.Handle);
            Check.True(IsAboveInZOrder(application.Handle, surface.Handle) && IsAboveInZOrder(surface.Handle, desktop.Handle) &&
                !belowApplication.SurfaceTopmost, "Raised placement did not preserve an application above content");
            snapshots.Add(belowApplication);
            checks.Add("RaisedDesktopPlacementPreservesNormalApplication");
            var stablePositions = surface.PositionChanges;
            _ = anchor.Verify(desktop.Handle);
            Check.Equal(stablePositions, surface.PositionChanges, "Stable raised placement moved content");
            Move(surface.Handle, desktop.Handle);
            Check.True(IsAboveInZOrder(desktop.Handle, surface.Handle), "Same-band coverage fixture did not cover content");
            var repaired = anchor.Verify(desktop.Handle);
            Check.True(repaired.DesktopRaised && !repaired.SurfaceTopmost &&
                IsAboveInZOrder(surface.Handle, desktop.Handle), "Same-band Shell reorder was not reconciled");
            snapshots.Add(repaired);
            checks.Add("SameBandDesktopReorderRepositionsContent");
            Move(desktop.Handle, anchor.Handle);
            var returned = anchor.Verify(desktop.Handle);
            Check.True(!returned.DesktopRaised &&
                IsAboveInZOrder(application.Handle, surface.Handle), "Desktop return retained the raised band");
            snapshots.Add(returned);
            Move(desktop.Handle, new IntPtr(-1));
            try
            {
                anchor.Verify(desktop.Handle);
                throw new CheckException("A topmost desktop was silently accepted");
            }
            catch (SurfaceException exception)
            {
                Check.Equal("DesktopShellTopmostUnsupported", exception.Failure.Code, "Topmost desktop refusal");
                Check.True((NativeMethods.GetWindowLongW(surface.Handle, -20) & 8) == 0,
                    "Topmost desktop refusal promoted content");
            }
            Move(desktop.Handle, new IntPtr(-2));
            checks.Add("TopmostDesktopRefusedWithoutPromotingContent");
            Check.True(DestroyWindow(anchor.Handle), "Could not remove the owned test reference");
            Check.True(NativeMethods.SetWindowPos(surface.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200),
                "Could not simulate a surviving topmost surface");
            Check.True(anchor.Release() is null, "Release after anchor destruction failed");
            Check.True((NativeMethods.GetWindowLongW(surface.Handle, -20) & 8) == 0, "A destroyed reference prevented surface demotion");
            checks.Add("OwnedDesktopNormalRaisedAndReturnOrdering");
            checks.Add("DestroyedReferenceStillDemotesSurvivingSurface");
        }
        finally
        {
            if (anchor.Release() is { } failure) throw new SurfaceException(failure);
        }

        static void Move(IntPtr hwnd, IntPtr after) =>
            Check.True(NativeMethods.SetWindowPos(hwnd, after, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200),
                "Owned desktop fixture placement failed");
    }

    private sealed class OrderingWindow : NativeWindow, IDisposable
    {
        public int PositionChanges { get; private set; }

        public OrderingWindow(string role) => CreateHandle(new CreateParams
        {
            Caption = "DesktopProjection.Ordering." + role, Style = unchecked((int)0x88000000),
            ExStyle = NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate,
            X = -30000, Y = -30000, Width = 64, Height = 64,
        });

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0046) PositionChanges++;
            base.WndProc(ref message);
        }

        public void Dispose()
        {
            var hwnd = Handle;
            DestroyHandle();
            Check.True(!NativeMethods.IsWindow(hwnd), "Owned ordering fixture survived disposal");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    private static void CheckPanelReadiness()
    {
        var options = HostOptions.Parse(["--source", "https://example.invalid/PRIVATE_PATH?token=PRIVATE_VALUE"]);
        using var panel = new ControlPanel(options, ContentSource.Create(options.Source));
        _ = panel.Handle;
        var children = Descendants(panel).ToArray();
        foreach (var control in children) _ = control.Handle;
        panel.Size = panel.MinimumSize;
        panel.PerformLayout();
        Check.True(children.OfType<Label>().Any(label => label.Text.Contains("https://example.invalid")) &&
            children.All(control => !control.Text.Contains("PRIVATE_")), "Control panel did not redact the source URL");
        var start = children.OfType<Button>().Single(button => button.Text == "Start surface");
        var consent = children.OfType<CheckBox>().Single();
        foreach (var action in start.Parent!.Controls.Cast<Control>().Append(consent))
        {
            var bounds = panel.RectangleToClient(action.RectangleToScreen(action.ClientRectangle));
            Check.True(!bounds.IsEmpty && panel.ClientRectangle.Contains(bounds), "An action is clipped at minimum size");
        }
        Check.True(!start.Enabled && !consent.Checked, "Unconfirmed controls allowed Start");
        consent.Checked = true;
        Check.True(!start.Enabled, "Consent bypassed the unregistered emergency control");
        children.OfType<TextBox>().Single(control => control.Text == "auto").Text = "0,0,100,100";
        Check.True(!consent.Checked && !start.Enabled && children.OfType<Label>().Any(label => label.Text.Contains("320 by 240")),
            "Invalid placement retained consent or failed to explain the refusal");
    }

    private static void CheckControlSelections(HostOptions options, ContentSource source)
    {
        using var panel = new ControlPanel(options, source);
        var children = Descendants(panel).ToArray();
        var selectors = children.OfType<ComboBox>().ToArray();
        var backend = selectors.Single(control => control.Items.OfType<Backend>().Any());
        var interaction = selectors.Single(control => control.Items.OfType<Interaction>().Any());
        var windowPolicy = selectors.Single(control => control.Items.OfType<WindowPolicy>().Any());
        var layout = selectors.Single(control => control.Items.OfType<DisplayLayout>().Any());
        var iconLayer = selectors.Single(control => control.Items.OfType<IconLayer>().Any());
        var status = children.OfType<TextBox>().Single(control => control.Multiline && control.ReadOnly);
        var consent = children.OfType<CheckBox>().Single();
        var foreground = children.OfType<CheckedListBox>().Single();

        Verify(options.Backend, options.Interaction, options.WindowPolicy, options.Layout, options.IconLayer);
        _ = panel.Handle;
        foreach (var selector in selectors) _ = selector.Handle;
        panel.BindingContext = new BindingContext();
        Verify(options.Backend, options.Interaction, options.WindowPolicy, options.Layout, options.IconLayer);

        backend.SelectedItem = Backend.DesktopOverlay;
        interaction.SelectedItem = Interaction.Focused;
        windowPolicy.SelectedItem = WindowPolicy.DesktopCompanion;
        layout.SelectedItem = DisplayLayout.SpanDisplays;
        iconLayer.SelectedItem = IconLayer.AboveIcons;
        Verify(Backend.DesktopOverlay, Interaction.Focused, WindowPolicy.DesktopCompanion, DisplayLayout.SpanDisplays, IconLayer.AboveIcons);
        consent.Checked = true;
        layout.SelectedItem = DisplayLayout.SelectedDisplay;
        Verify(Backend.DesktopOverlay, Interaction.Focused, WindowPolicy.DesktopCompanion, DisplayLayout.SelectedDisplay, IconLayer.AboveIcons);
        consent.Checked = true;
        backend.SelectedItem = Backend.WorkerWExperimental;
        Check.True(!consent.Checked && consent.Text.Contains("Explorer", StringComparison.Ordinal),
            "Switching to Shell attachment reused unrelated consent");
        consent.Checked = true;
        iconLayer.SelectedItem = IconLayer.BehindIcons;
        Check.True(!consent.Checked && consent.Text.Contains("preparation", StringComparison.Ordinal),
            "Wallpaper preparation reused foreground consent");
        consent.Checked = true;
        iconLayer.SelectedItem = IconLayer.PerDisplay;
        Check.True(!consent.Checked && consent.Text.Contains("foreground and background", StringComparison.Ordinal) && foreground.Enabled,
            "Per-display attachment reused background consent or hid its display selection");
        Check.True(foreground.CheckedItems.Count == 0, "An unavailable display was preselected");

        void Verify(Backend expectedBackend, Interaction expectedInteraction, WindowPolicy expectedPolicy, DisplayLayout expectedLayout,
            IconLayer expectedIconLayer)
        {
            Check.Equal<object?>(expectedBackend, backend.SelectedItem, "Control backend selection");
            Check.Equal<object?>(expectedInteraction, interaction.SelectedItem, "Control interaction selection");
            Check.Equal<object?>(expectedPolicy, windowPolicy.SelectedItem, "Control window-policy selection");
            Check.Equal<object?>(expectedLayout, layout.SelectedItem, "Control layout selection");
            Check.Equal<object?>(expectedIconLayer, iconLayer.SelectedItem, "Control layer selection");
            using var json = JsonDocument.Parse(status.Text);
            Check.Equal(expectedBackend.ToString(), json.RootElement.GetProperty("requestedBackend").GetString(), "Control backend status");
            Check.Equal(expectedInteraction.ToString(), json.RootElement.GetProperty("interaction").GetString(), "Control interaction status");
            Check.Equal(expectedPolicy.ToString(), json.RootElement.GetProperty("windowPolicy").GetString(), "Control window-policy status");
            Check.Equal(expectedLayout.ToString(), json.RootElement.GetProperty("layout").GetString(), "Control layout status");
            Check.Equal(expectedIconLayer.ToString(), json.RootElement.GetProperty("iconLayer").GetString(), "Control layer status");
            Check.Equal(expectedLayout == DisplayLayout.SelectedDisplay,
                selectors.Single(control => control.DataSource is not null).Enabled,
                "Single-display selection availability");
            Check.Equal(expectedIconLayer == IconLayer.PerDisplay, foreground.Enabled, "Per-display selection availability");
            Check.Equal(Screen.AllScreens.Length, foreground.Items.Count, "Per-display selection lists current displays");
            Check.True(!panel.Visible && !consent.Checked, "Control selection displayed a window or granted consent");
            Check.True(json.RootElement.GetProperty("effectiveBackend").ValueKind == JsonValueKind.Null, "Control selection activated a backend");
            Check.Equal("Unsupported", json.RootElement.GetProperty("capabilities").GetProperty("emergencyControl")
                .GetProperty("state").GetString(), "Unshown controls registered the pause hotkey");
        }
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void CheckSpanRegion(ProjectionSurface surface)
    {
        Check.Equal(new IntPtr(1), NativeMethods.GetPropW(surface.Handle, NativeMethods.NonRudeProperty),
            "The span lost its fullscreen-detection opt-out");
        Check.Equal(new Size(1280, 720), surface.ClientSize, "Physical span client size");
        var region = NativeMethods.CreateRectRgn(0, 0, 0, 0);
        Check.True(region != IntPtr.Zero, "Could not create an owned region query");
        try
        {
            Check.Equal(3, GetWindowRgn(surface.Handle, region), "The native span region is not a compound working-area mask");
            foreach (var point in new[] { new Point(10, 10), new Point(630, 430), new Point(650, 250), new Point(1270, 670) })
                Check.True(PtInRegion(region, point.X, point.Y), "A display working area was clipped out");
            foreach (var point in new[] { new Point(650, 10), new Point(10, 450), new Point(650, 690), new Point(10, 700) })
                Check.True(!PtInRegion(region, point.X, point.Y), "A taskbar strip or display gap remains in the native region");
        }
        finally { Check.True(NativeMethods.DeleteObject(region), "The owned region query leaked"); }
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PtInRegion(IntPtr region, int x, int y);

    private static async Task UntilAsync(Func<bool> condition, string label)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(3)) throw new CheckException(label + " timed out.");
            await Task.Delay(20);
        }
    }

    private static bool IsAboveInZOrder(IntPtr window, IntPtr other)
    {
        for (var count = 0; count < 4096; count++)
        {
            window = NativeMethods.GetWindow(window, 2);
            if (window == IntPtr.Zero) return false;
            if (window == other) return true;
        }
        throw new CheckException("Z-order traversal exceeded the bounded window count.");
    }

    private sealed class NonactivatingWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    internal sealed class SimulatedDesktopSignals : IDesktopSignals
    {
        public event Action? Changed;
        private DesktopSnapshot _snapshot = new(ForegroundKind.Desktop, true, ShellWindow: NativeMethods.GetShellWindow().ToInt64());
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public int ReadCount { get; private set; }
        public void Start() { Started = true; Disposed = false; }
        public DesktopSnapshot Read()
        {
            if (Disposed) throw new CheckException("Disposed desktop signal source was read.");
            ReadCount++;
            return _snapshot;
        }
        public void Change(DesktopSnapshot value, bool notify = true)
        {
            _snapshot = value.ShellWindow == 0 ? value with { ShellWindow = NativeMethods.GetShellWindow().ToInt64() } : value;
            if (notify) Changed?.Invoke();
        }
        public void Dispose() => Disposed = true;
    }
}
