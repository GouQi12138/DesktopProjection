using System.Runtime.InteropServices;

namespace DesktopProjection;

// A Shell folder view owns native child windows. Give each display its own view rather
// than stretching one file list across gaps or forwarding input between browsers.
internal sealed class ExplorerSurface(ProjectionPlan plan, string folder) : DisplayWindows(plan)
{
    protected override ExplorerWindow CreateWindow(ProjectionPlan target) => new(target, folder);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class ExplorerWindow(ProjectionPlan plan, string folder) : DesktopWindow(plan), IExplorerBrowserEvents
{
    private bool _initialized;
    private uint? _subscription;
    private IExplorerBrowser? _browser;
    internal IShellView? View { get; private set; }

    protected override Task LoadViewAsync(CancellationToken cancellationToken)
    {
        const uint showFrames = 0x2, noBorder = 0x40, noPersistViewState = 0x80;
        var bounds = new NativeMethods.NativeRect { Right = ClientSize.Width, Bottom = ClientSize.Height };
        _browser = (IExplorerBrowser)new ShellExplorerBrowser();
        Check(_browser.Initialize(Handle, in bounds, IntPtr.Zero), "initialize the folder view");
        _initialized = true;
        Check(_browser.SetOptions(showFrames | noBorder | noPersistViewState), "configure the folder view");
        Check(_browser.Advise(this, out var cookie), "observe folder navigation");
        _subscription = cookie;
        Navigate(folder);
        return Navigation.Task.WaitAsync(cancellationToken);
    }

    internal void Navigate(string path)
    {
        var browser = _browser ?? throw new InvalidOperationException("The folder view is not initialized.");
        Check(SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _), "resolve the selected folder");
        try { Check(browser.BrowseToIDList(item, 0), "open the selected folder"); }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    private static void Check(int result, string action)
    {
        if (result < 0) throw new SurfaceException(new("ExplorerViewFailed", $"Windows could not {action}.", result));
    }

    int IExplorerBrowserEvents.OnNavigationPending(IntPtr folderId) => 0;
    int IExplorerBrowserEvents.OnViewCreated(IShellView view)
    {
        View = view;
        return 0;
    }
    int IExplorerBrowserEvents.OnNavigationComplete(IntPtr folderId)
    {
        if (View is null || View.GetWindow(out var window) < 0 || !NativeMethods.IsWindow(window))
            ReportFailure(new("FolderViewUnavailable", "File Explorer did not create a folder view."));
        else Navigation.TrySetResult();
        return 0;
    }
    int IExplorerBrowserEvents.OnNavigationFailed(IntPtr folderId)
    {
        if (!Navigation.Task.IsCompletedSuccessfully)
            ReportFailure(new("FolderNavigationFailed", "File Explorer could not open the folder."));
        return 0;
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (Enabled && Visible && _browser is IInputObject input)
        {
            var key = new KeyMessage { Window = message.HWnd, Id = (uint)message.Msg, WParam = message.WParam, LParam = message.LParam };
            if (input.TranslateAcceleratorIO(in key) == 0) return true;
        }
        return base.ProcessCmdKey(ref message, keyData);
    }

    protected override void WndProc(ref Message message)
    {
        const int wmAppCommand = 0x0319, browserBack = 1, browserForward = 2;
        if (message.Msg == wmAppCommand && Enabled && Visible && _browser is { } browser)
        {
            var command = (message.LParam.ToInt64() >> 16) & 0xFFF;
            if (command is browserBack or browserForward)
            {
                const uint navigateBack = 0x4000, navigateForward = 0x8000;
                _ = browser.BrowseToIDList(IntPtr.Zero, command == browserBack ? navigateBack : navigateForward);
                message.Result = new IntPtr(1);
                return;
            }
        }
        // WM_DESTROY precedes child destruction. If the desktop itself exited we
        // only get WM_NCDESTROY, and calling Destroy on the lost view can crash.
        if (message.Msg == NativeMethods.WmDestroy) ReleaseView();
        if (message.Msg == NativeMethods.WmNcDestroy) _initialized = false;
        base.WndProc(ref message);
    }

    protected override void ReleaseView()
    {
        if (_browser is not { } browser) return;
        _browser = null;
        View = null;
        try
        {
            if (_subscription is { } cookie && browser.Unadvise(cookie) is < 0 and var stopError)
                HostJson.WriteFailure(new("ExplorerUnadviseFailed", "Could not stop observing folder navigation.", stopError));
            if (_initialized && browser.Destroy() is < 0 and var destroyError)
                HostJson.WriteFailure(new("ExplorerDestroyFailed", "Could not release the folder view.", destroyError));
        }
        finally { Marshal.ReleaseComObject(browser); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr item, uint requested, out uint attributes);

    [ComImport, Guid("71F96385-DDD6-48D3-A0C1-AE06E8B055FB")]
    private class ShellExplorerBrowser { }
}

[ComVisible(true), Guid("361BBDC7-E6EE-4E13-BE58-58E2240C810F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IExplorerBrowserEvents
{
    [PreserveSig] int OnNavigationPending(IntPtr folderId);
    [PreserveSig] int OnViewCreated(IShellView view);
    [PreserveSig] int OnNavigationComplete(IntPtr folderId);
    [PreserveSig] int OnNavigationFailed(IntPtr folderId);
}

[ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellView
{
    [PreserveSig] int GetWindow(out IntPtr window);
}

[StructLayout(LayoutKind.Sequential)]
internal struct KeyMessage
{
    public IntPtr Window;
    public uint Id;
    public IntPtr WParam, LParam;
    public uint Time;
    public Point Position;
}

[ComImport, Guid("68284FAA-6A48-11D0-8C78-00C04FD918B4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInputObject
{
    [PreserveSig] int UIActivateIO(bool activate, IntPtr message);
    [PreserveSig] int HasFocusIO();
    [PreserveSig] int TranslateAcceleratorIO(in KeyMessage message);
}

// Method order follows ShObjIdl_core.h, including the slots preceding BrowseToIDList.
[ComImport, Guid("DFD3B6B5-C10C-4BE9-85F6-A66969F402F6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IExplorerBrowser
{
    [PreserveSig] int Initialize(IntPtr parent, in NativeMethods.NativeRect bounds, IntPtr settings);
    [PreserveSig] int Destroy();
    [PreserveSig] int SetRect(IntPtr deferredPosition, NativeMethods.NativeRect bounds);
    [PreserveSig] int SetPropertyBag([MarshalAs(UnmanagedType.LPWStr)] string propertyBag);
    [PreserveSig] int SetEmptyText([MarshalAs(UnmanagedType.LPWStr)] string text);
    [PreserveSig] int SetFolderSettings(IntPtr settings);
    [PreserveSig] int Advise(IExplorerBrowserEvents events, out uint cookie);
    [PreserveSig] int Unadvise(uint cookie);
    [PreserveSig] int SetOptions(uint options);
    [PreserveSig] int GetOptions(out uint options);
    [PreserveSig] int BrowseToIDList(IntPtr item, uint flags);
}
