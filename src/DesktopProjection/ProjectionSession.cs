namespace DesktopProjection;

internal interface IProjectionSurface : IDisposable
{
    event Action<Failure>? Faulted;
    event Action<Failure>? ContentNotice;
    event Action? CloseRequested;
    event Action<PresentationSnapshot>? PresentationChanged;
    string? RuntimeVersion { get; }
    PresentationSnapshot? Presentation { get; }
    Task InitializeAsync(CancellationToken cancellationToken);
    void ShowSurface();
    void HideSurface();
    void PauseSurface();
}

internal sealed class ProjectionSession : IDisposable
{
    private readonly Func<ProjectionPlan, IProjectionSurface> _createSurface;
    private IProjectionSurface? _surface;
    private CancellationTokenSource? _activation;
    private long _generation;
    private bool _disposed;
    private bool _safetyReady;
    private DisplayArea[] _displays = [];
    private (ProjectionPlan Plan, SessionSnapshot Session)? _lockResume;
    private ProjectionRequest _request = new(Placement.Preview, DisplayLayout.SelectedDisplay, null, null, false);
    private SessionSnapshot _session = new(0, SessionKind.Unknown, false, false);

    public event Action<ProjectionStatus>? Changed;
    public event Action<Failure>? ContentNotice;
    public ProjectionStatus Status { get; private set; }

    public ProjectionSession(Func<ProjectionPlan, IProjectionSurface> createSurface)
    {
        _createSurface = createSurface;
        Status = CreateStatus(ProjectionState.Stopped, "NotStarted");
    }

    public async Task StartAsync(ProjectionRequest request, SessionSnapshot session,
        IReadOnlyList<DisplayArea> displays, bool safetyReady)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var generation = ++_generation;
        ReleaseSurface();
        if (generation != _generation || _disposed) return;
        _request = request;
        _session = session;
        _displays = displays.ToArray();
        _safetyReady = safetyReady;
        Publish(ProjectionState.Probing, "ValidatingRequest");
        if (generation != _generation || _disposed) return;
        var decision = ProjectionPolicy.Evaluate(request, session, displays, safetyReady);
        if (decision.Failure is not null || decision.Plan is null)
        {
            Publish(session.CanInteract ? ProjectionState.Degraded : ProjectionState.Suspended,
                decision.Failure?.Code ?? "PlanUnavailable", decision.Failure);
            return;
        }

        var cancellation = new CancellationTokenSource();
        _activation = cancellation;
        IProjectionSurface? surface = null;
        try
        {
            surface = _createSurface(decision.Plan);
            if (generation != _generation || _disposed) return;
            _surface = surface;
            surface.Faulted += failure =>
            {
                if (ReferenceEquals(_surface, surface) && !_disposed)
                    Fail(failure);
            };
            surface.ContentNotice += notice =>
            {
                if (ReferenceEquals(_surface, surface) && !_disposed)
                    ContentNotice?.Invoke(notice);
            };
            surface.CloseRequested += () =>
            {
                if (ReferenceEquals(_surface, surface) && !_disposed)
                    Suspend("SurfaceClosed");
            };
            surface.PresentationChanged += presentation =>
            {
                if (!_disposed && ReferenceEquals(_surface, surface) &&
                    Status.State == ProjectionState.Active)
                {
                    Status = Status with { Presentation = presentation };
                    Changed?.Invoke(Status);
                }
            };
            Publish(ProjectionState.Attaching, "InitializingRenderer", plan: decision.Plan);
            if (generation != _generation || _disposed) return;
            await surface.InitializeAsync(cancellation.Token);
            if (generation != _generation || cancellation.IsCancellationRequested || _disposed)
                return;
            surface.ShowSurface();
            if (generation != _generation || _disposed) return;
            Publish(ProjectionState.Active, "UserStartedSurface", plan: decision.Plan, runtime: surface.RuntimeVersion);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Suspend/replacement already published the current generation's outcome.
        }
        catch (SurfaceException exception)
        {
            if (generation == _generation && !_disposed)
                Fail(exception.Failure);
        }
        finally
        {
            if (!ReferenceEquals(_surface, surface))
                surface?.Dispose();
            if (ReferenceEquals(_activation, cancellation))
                _activation = null;
            cancellation.Dispose();
        }
    }

    public void Suspend(string reason, SessionSnapshot? environment = null)
    {
        if (_disposed) return;
        ++_generation;
        ReleaseSurface();
        if (environment is not null) _session = environment;
        Publish(ProjectionState.Suspended, reason);
    }

    public void ChangeEnvironment(string reason, SessionSnapshot environment,
        IReadOnlyList<DisplayArea> displays, bool safetyReady)
    {
        if (_disposed) return;
        // Windows also broadcasts unrelated preferences such as keyboard and theme changes.
        if (reason == "DisplayOrSettingsChanged" && _session == environment && _safetyReady == safetyReady &&
            _displays.Length == displays.Count && _displays.All(displays.Contains)) return;
        if (reason == "SessionLocked")
            PauseForLock(environment, safetyReady);
        else if (reason == "SessionUnlocked")
            ResumeAfterUnlock(environment, displays, safetyReady);
        else
        {
            Suspend(reason, environment);
            UpdateEnvironment(environment, safetyReady);
        }
    }

    private void PauseForLock(SessionSnapshot environment, bool safetyReady)
    {
        var retained = _lockResume;
        if (retained is null && Status.State == ProjectionState.Active && Status.Plan is { } plan)
            retained = (plan, _session);
        _session = environment with { Unlocked = false };
        _safetyReady = safetyReady;
        if (retained is not { } saved || _surface is not { } surface || !safetyReady ||
            !environment.Connected || environment.Failure is not null ||
            environment.SessionId != saved.Session.SessionId || environment.Kind != saved.Session.Kind)
        {
            Suspend("SessionLocked", _session);
            return;
        }

        var generation = ++_generation;
        _lockResume = saved;
        try
        {
            surface.PauseSurface();
            if (generation == _generation && !_disposed && ReferenceEquals(_surface, surface))
                Publish(ProjectionState.Suspended, "SessionLocked", plan: saved.Plan, runtime: surface.RuntimeVersion);
        }
        catch (SurfaceException exception)
        {
            if (generation == _generation && !_disposed) Fail(exception.Failure);
        }
    }

    private void ResumeAfterUnlock(SessionSnapshot environment, IReadOnlyList<DisplayArea> displays, bool safetyReady)
    {
        if (_lockResume is not { } saved || _surface is not { } surface)
        {
            UpdateEnvironment(environment, safetyReady);
            return;
        }
        _session = environment;
        _safetyReady = safetyReady;
        if (environment.SessionId != saved.Session.SessionId || environment.Kind != saved.Session.Kind)
        {
            Fail(new("ResumeSessionChanged", "The retained page belongs to a different session; start explicitly."));
            return;
        }
        var decision = ProjectionPolicy.Evaluate(_request, environment, displays, safetyReady);
        if (decision.Failure is not null || decision.Plan is null)
        {
            Fail(decision.Failure ?? new("PlanUnavailable", "The retained page could not be validated."));
            return;
        }
        var plan = decision.Plan;
        if (plan.Placement != saved.Plan.Placement || plan.Bounds != saved.Plan.Bounds || plan.DisplayId != saved.Plan.DisplayId ||
            !(plan.ForegroundDisplays ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(saved.Plan.ForegroundDisplays ?? []) ||
            !plan.Displays.OrderBy(display => display.Id, StringComparer.Ordinal)
                .SequenceEqual(saved.Plan.Displays.OrderBy(display => display.Id, StringComparer.Ordinal)))
        {
            Fail(new("ResumeDisplayChanged", "The display layout changed while locked; select a current region and start explicitly."));
            return;
        }
        var generation = ++_generation;
        try
        {
            surface.ShowSurface();
            if (generation != _generation || _disposed || !ReferenceEquals(_surface, surface)) return;
            _lockResume = null;
            Publish(ProjectionState.Active, "SessionUnlocked", plan: plan, runtime: surface.RuntimeVersion);
        }
        catch (SurfaceException exception)
        {
            if (generation == _generation && !_disposed) Fail(exception.Failure);
        }
    }

    public void UpdateEnvironment(SessionSnapshot environment, bool safetyReady)
    {
        if (_disposed) return;
        _session = environment;
        _safetyReady = safetyReady;
        if (_lockResume is { } saved && (!safetyReady || !environment.Connected || environment.Failure is not null ||
            environment.SessionId != saved.Session.SessionId || environment.Kind != saved.Session.Kind))
            Suspend("EnvironmentUnavailable", environment);
        else if ((!environment.CanInteract || !safetyReady) && Status.State is ProjectionState.Active or ProjectionState.Attaching)
            Suspend("EnvironmentUnavailable", environment);
        else
            Publish(Status.State, Status.Reason, Status.Failure, Status.Plan, Status.WebViewRuntime);
    }

    public void Select(Placement placement, DisplayLayout layout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lockResume is not null || Status.State is ProjectionState.Active or ProjectionState.Attaching)
            throw new InvalidOperationException("Stop the projection before changing its placement.");
        _request = _request with { Placement = placement, Layout = layout,
            ForegroundDisplays = placement == Placement.Mixed ? _request.ForegroundDisplays : null };
        Publish(Status.State, "PlacementSelected", Status.Failure);
    }

    public void Fail(Failure failure)
    {
        if (_disposed) return;
        ++_generation;
        ReleaseSurface();
        Publish(ProjectionState.Degraded, failure.Code, failure);
    }

    private void ReleaseSurface()
    {
        _lockResume = null;
        var cancellation = _activation;
        _activation = null;
        var surface = _surface;
        _surface = null;
        cancellation?.Cancel();
        if (surface is null) return;
        try { surface.HideSurface(); }
        finally { surface.Dispose(); }
    }

    private void Publish(ProjectionState state, string reason, Failure? failure = null,
        ProjectionPlan? plan = null, string? runtime = null)
    {
        Status = CreateStatus(state, reason, failure, plan, runtime);
        Changed?.Invoke(Status);
    }

    private ProjectionStatus CreateStatus(ProjectionState state, string reason, Failure? failure = null,
        ProjectionPlan? plan = null, string? runtime = null) =>
        new(2, _request.Placement, _request.Layout, state, reason, failure, _session, _generation, plan, runtime,
            state is ProjectionState.Active or ProjectionState.Attaching || _lockResume is not null ? _surface?.Presentation : null,
            _lockResume is not null);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ++_generation;
        ReleaseSurface();
        Publish(ProjectionState.Stopped, "HostClosed");
    }
}
