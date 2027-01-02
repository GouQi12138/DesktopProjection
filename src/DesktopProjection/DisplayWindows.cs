namespace DesktopProjection;

// Native content has one owned window per selected display and a single session lifetime.
internal abstract class DisplayWindows(ProjectionPlan plan) : IProjectionSurface
{
    private readonly List<DesktopWindow> _windows = [];
    public event Action<Failure>? Faulted;
    public event Action<Failure>? ContentNotice;
    public event Action? CloseRequested;
    public event Action<PresentationSnapshot>? PresentationChanged;
    public PresentationSnapshot? Presentation { get; private set; }
    public string? RuntimeVersion => null;

    protected abstract DesktopWindow CreateWindow(ProjectionPlan target);

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        foreach (var display in plan.Displays)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = CreateWindow(new(plan.PlacementFor(display), DisplayLayout.SelectedDisplay, display.Id,
                plan.Coverage(display), [display], Preset: plan.Preset));
            _windows.Add(window);
            window.Faulted += failure => Faulted?.Invoke(failure);
            window.ContentNotice += notice => ContentNotice?.Invoke(notice);
            window.CloseRequested += () => CloseRequested?.Invoke();
            window.PresentationChanged += UpdatePresentation;
            await window.InitializeAsync(cancellationToken);
        }
    }

    private void UpdatePresentation(PresentationSnapshot value)
    {
        if (_windows.Count != plan.Displays.Count || _windows.Any(window => window.Presentation?.State != value.State)) return;
        Presentation = _windows.Select(window => window.Presentation).FirstOrDefault(p => p is { IconWindow: not 0 }) ?? value;
        PresentationChanged?.Invoke(Presentation);
    }

    public void ShowSurface()
    {
        foreach (var window in _windows) window.ShowSurface();
    }

    public void HideSurface()
    {
        foreach (var window in _windows) window.HideSurface();
    }

    public void PauseSurface()
    {
        foreach (var window in _windows) window.PauseSurface();
    }

    public virtual void Dispose()
    {
        foreach (var window in _windows) window.Dispose();
    }
}
