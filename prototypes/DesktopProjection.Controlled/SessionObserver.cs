using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopProjection.Controlled;

internal static class SessionProbe
{
    public static SessionSnapshot Read()
    {
        using var process = Process.GetCurrentProcess();
        var sessionId = process.SessionId;
        if (!Environment.Is64BitProcess)
            return new(sessionId, SessionKind.Unknown, false, false,
                new("UnsupportedArchitecture", "This controlled prototype supports x64 only."));

        var protocol = Query(16, sizeof(ushort), pointer => Marshal.ReadInt16(pointer));
        if (protocol.Failure is not null)
            return new(sessionId, SessionKind.Unknown, false, false, protocol.Failure);
        var info = Query(25, Marshal.SizeOf<NativeMethods.WtsInfoPrefix>(),
            Marshal.PtrToStructure<NativeMethods.WtsInfoPrefix>);
        if (info.Failure is not null)
            return new(sessionId, SessionKind.Unknown, false, false, info.Failure);
        if (info.Value.Level != 1 || info.Value.SessionId != sessionId ||
            info.Value.SessionFlags is not (0 or 1))
            return new(sessionId, SessionKind.Unknown, false, false,
                new("SessionStateUnknown", "WTS did not provide a recognized state for the current session."));

        var kind = protocol.Value switch { 0 => SessionKind.Local, 2 => SessionKind.Remote, _ => SessionKind.Unknown };
        return new(sessionId, kind, info.Value.ConnectionState == 0, info.Value.SessionFlags == 1);
    }

    private static (T Value, Failure? Failure) Query<T>(int infoClass, int minimumBytes, Func<IntPtr, T> read) where T : struct
    {
        if (!NativeMethods.WTSQuerySessionInformationW(IntPtr.Zero, -1, infoClass, out var buffer, out var bytes))
            return (default, new("SessionQueryFailed", "Unable to query the current Windows session.", Marshal.GetLastWin32Error()));
        try
        {
            if (buffer == IntPtr.Zero || bytes < minimumBytes)
                return (default, new("SessionDataInvalid", "Windows returned incomplete session information."));
            return (read(buffer), null);
        }
        finally
        {
            if (buffer != IntPtr.Zero) NativeMethods.WTSFreeMemory(buffer);
        }
    }
}

internal sealed class SessionObserver : NativeWindow, IDisposable
{
    private const int PauseId = 0x5D01;
    private readonly uint _taskbarCreated;
    private bool _sessionRegistered;
    private bool _hotkeyRegistered;
    private bool _disposed;
    public event Action? PauseRequested;
    public event Action<string>? EnvironmentChanged;
    public Failure? RegistrationFailure { get; private set; }
    public bool Ready => _sessionRegistered && _hotkeyRegistered && !_disposed;
    public string? HotkeyLabel { get; private set; }

    public SessionObserver()
    {
        CreateHandle(new CreateParams
        {
            Caption = "DesktopProjection.Controlled.Observer",
            Style = unchecked((int)0x80000000),
            ExStyle = NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate,
            Parent = IntPtr.Zero,
        });
        _taskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        if (_taskbarCreated == 0)
        {
            RegistrationFailure = new("ShellNotificationUnavailable", "Unable to register the Shell lifecycle message.", Marshal.GetLastWin32Error());
            return;
        }
        _sessionRegistered = NativeMethods.WTSRegisterSessionNotification(Handle, 0);
        if (!_sessionRegistered)
            RegistrationFailure = new("SessionNotificationsUnavailable", "Session notifications could not be registered.", Marshal.GetLastWin32Error());
    }

    public Failure? RegisterPause(Hotkey hotkey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hotkeyRegistered)
        {
            if (!NativeMethods.UnregisterHotKey(Handle, PauseId))
                return new("HotkeyUnregisterFailed", "The old pause hotkey could not be released.", Marshal.GetLastWin32Error());
            _hotkeyRegistered = false;
            HotkeyLabel = null;
        }
        if (!NativeMethods.RegisterHotKey(Handle, PauseId, hotkey.Modifiers, hotkey.Key))
            return new("HotkeyUnavailable", "The pause hotkey is unavailable. Choose another Ctrl+Alt+[Shift+]letter combination.", Marshal.GetLastWin32Error());
        _hotkeyRegistered = true;
        HotkeyLabel = hotkey.Label;
        return RegistrationFailure;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == NativeMethods.WmHotkey && message.WParam.ToInt32() == PauseId && _hotkeyRegistered)
            PauseRequested?.Invoke();
        else if (message.Msg == NativeMethods.WmSessionChange)
            EnvironmentChanged?.Invoke(message.WParam.ToInt64() switch
            {
                7 => "SessionLocked",
                8 => "SessionUnlocked",
                _ => "SessionChanged",
            });
        else if (message.Msg == NativeMethods.WmDisplayChange || message.Msg == NativeMethods.WmSettingChange)
            EnvironmentChanged?.Invoke("DisplayOrSettingsChanged");
        else if (message.Msg == NativeMethods.WmPowerBroadcast &&
            message.WParam.ToInt64() is NativeMethods.PbtApmSuspend or
                NativeMethods.PbtApmResumeAutomatic or NativeMethods.PbtApmResumeSuspend)
        {
            EnvironmentChanged?.Invoke(message.WParam.ToInt64() == NativeMethods.PbtApmSuspend
                ? "SystemSuspending" : "SystemResumed");
            message.Result = new IntPtr(1);
            return;
        }
        else if (_taskbarCreated != 0 && (uint)message.Msg == _taskbarCreated)
            EnvironmentChanged?.Invoke("ShellLifecycleChanged");
        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hotkeyRegistered && !NativeMethods.UnregisterHotKey(Handle, PauseId))
            HostJson.WriteFailure(new("HotkeyCleanupFailed", "Unable to unregister the pause hotkey.", Marshal.GetLastWin32Error()));
        if (_sessionRegistered && !NativeMethods.WTSUnRegisterSessionNotification(Handle))
            HostJson.WriteFailure(new("SessionCleanupFailed", "Unable to unregister session notifications.", Marshal.GetLastWin32Error()));
        _hotkeyRegistered = false;
        _sessionRegistered = false;
        DestroyHandle();
    }
}
