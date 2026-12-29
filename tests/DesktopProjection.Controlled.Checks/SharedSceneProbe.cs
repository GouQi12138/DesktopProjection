using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace DesktopProjection.Controlled.Checks;

internal sealed class SharedSceneProbe : ApplicationContext
{
    private const int Width = 640, Height = 240;
    private readonly System.Windows.Forms.Timer _start = new() { Interval = 1 };
    private readonly string _profile = Path.Combine(AppContext.BaseDirectory, "smoke", Guid.NewGuid().ToString("N"), "profile");
    private readonly bool _masked;
    public int ExitCode { get; private set; } = 1;

    public SharedSceneProbe(bool masked = false)
    {
        _masked = masked;
        _start.Tick += async (_, _) => { _start.Stop(); await RunAsync(); };
        _start.Start();
    }

    private async Task RunAsync()
    {
        var resources = new Stack<IDisposable>();
        var windows = new List<IntPtr>();
        var captures = new List<VisualCapture>();
        var observations = new List<object>();
        var maskCases = new List<object>();
        DispatcherQueueController? queue = null;
        CoreWebView2CompositionController? controller = null;
        Task<CoreWebView2CompositionController>? creation = null;
        uint? browserId = null;
        string? runtime = null;
        Failure? failure = null;
        var phase = "InitializeComposition";
        var browserExited = false;
        try
        {
            Check.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")),
                "Remove diagnostic browser arguments before this probe.");
            Check.True(GraphicsCaptureSession.IsSupported(), "Visual capture is unavailable.");
            queue = CreateQueue();
            var compositor = Own(new Compositor());
            var device = Own(CreateDevice());
            var sourceWindow = Window(Width);
            var source = Own(compositor.CreateContainerVisual());
            source.Size = new(Width, Height);
            Own(CreateTarget(compositor, sourceWindow.Handle)).Root = source;
            var shared = Own(compositor.CreateVisualSurface());
            shared.SourceVisual = source;
            shared.SourceSize = new(Width, Height);
            var leftArea = new Rectangle(0, 0, 280, 220);
            var rightArea = new Rectangle(320, 0, 320, 220);
            ProbeWindow? background = null;
            var swapped = false;

            if (_masked)
            {
                // One input parent retains full-scene coordinates while native masks split presentation.
                background = Window(Width, passive: true);
                var output = Own(compositor.CreateSpriteVisual());
                output.Size = source.Size;
                var brush = Own(compositor.CreateSurfaceBrush(shared));
                brush.Stretch = CompositionStretch.None;
                brush.HorizontalAlignmentRatio = 0;
                brush.VerticalAlignmentRatio = 0;
                output.Brush = brush;
                Own(CreateTarget(compositor, background.Handle)).Root = output;
                sourceWindow.SetMask(leftArea);
                background.SetMask(rightArea);
                captures.Add(new VisualCapture(device, source, Width) { SampleBounds = leftArea });
                captures.Add(new VisualCapture(device, output, Width) { SampleBounds = rightArea });
            }
            else
            {
                for (var index = 0; index < 2; index++)
                {
                    var window = Window(Width / 2);
                    var output = Own(compositor.CreateSpriteVisual());
                    output.Size = new(Width / 2, Height);
                    var brush = Own(compositor.CreateSurfaceBrush(shared));
                    brush.Stretch = CompositionStretch.None;
                    brush.HorizontalAlignmentRatio = 0;
                    brush.VerticalAlignmentRatio = 0;
                    brush.Offset = new(-index * Width / 2, 0);
                    output.Brush = brush;
                    Own(CreateTarget(compositor, window.Handle)).Root = output;
                    captures.Add(new VisualCapture(device, output));
                }
            }

            phase = "NativeVisualControl";
            var control = Own(compositor.CreateSpriteVisual());
            control.Size = source.Size;
            control.Brush = Own(compositor.CreateColorBrush(new Windows.UI.Color { A = 255, R = 255, B = 255 }));
            source.Children.InsertAtTop(control);
            await CheckOutputsAsync(Color.Magenta, Color.Magenta);
            source.Children.Remove(control);

            phase = "InitializeWebView";
            Directory.CreateDirectory(_profile);
            var environment = await CoreWebView2Environment.CreateAsync(null, _profile).WaitAsync(TimeSpan.FromSeconds(20));
            runtime = environment.BrowserVersionString;
            creation = environment.CreateCoreWebView2CompositionControllerAsync(sourceWindow.Handle);
            controller = await creation.WaitAsync(TimeSpan.FromSeconds(20));
            browserId = controller.CoreWebView2.BrowserProcessId;
            controller.ShouldDetectMonitorScaleChanges = false;
            controller.RasterizationScale = 1;
            controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            controller.Bounds = new(0, 0, Width, Height);
            controller.RootVisualTarget = source;
            controller.IsVisible = true;
            var web = controller.CoreWebView2;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            web.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess) loaded.TrySetResult();
                else loaded.TrySetException(new CheckException("The synthetic scene did not navigate successfully."));
            };
            web.NavigateToString("""
                <!doctype html><html><body style="margin:0;overflow:hidden">
                <canvas width="640" height="240"></canvas><script>
                const gl = document.querySelector("canvas").getContext("webgl2", {alpha:false});
                window.paint = phase => {
                    if (!gl) return false;
                    const colors = phase ? [[1,1,1,1],[0,0,0,1]] : [[0,0,0,1],[1,1,1,1]];
                    gl.enable(gl.SCISSOR_TEST);
                    colors.forEach((color, index) => {
                        gl.scissor(index * 320, 0, 320, 240);
                        gl.clearColor(...color); gl.clear(gl.COLOR_BUFFER_BIT);
                    });
                    gl.flush();
                    return true;
                };
                paint(0);
                </script></body></html>
                """);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (_masked)
            {
                Check.Equal("true", await web.ExecuteScriptAsync("window.maskedSceneSentinel = {}; true")
                    .WaitAsync(TimeSpan.FromSeconds(10)), "Scene sentinel initialization");
                foreach (var swap in new[] { false, true, false })
                {
                    swapped = swap;
                    phase = swap ? "RightForegroundMask" : "LeftForegroundMask";
                    var foregroundArea = swap ? rightArea : leftArea;
                    var backgroundArea = swap ? leftArea : rightArea;
                    sourceWindow.SetMask(foregroundArea);
                    background!.SetMask(backgroundArea);
                    captures[0].SampleBounds = foregroundArea;
                    captures[1].SampleBounds = backgroundArea;
                    sourceWindow.CheckMask(foregroundArea);
                    background.CheckMask(backgroundArea);
                    Check.Equal(sourceWindow.Handle, controller.ParentWindow, "The shared scene changed its input parent");
                    Check.Equal(new Rectangle(0, 0, Width, Height), controller.Bounds, "Masking changed the WebView viewport");
                    Check.Equal(new Size(Width, Height), sourceWindow.ClientSize, "Foreground target dimensions");
                    Check.Equal(sourceWindow.ClientSize, background.ClientSize, "The layer targets use different coordinates");
                    Check.Equal(browserId, (uint?)web.BrowserProcessId, "Masking replaced the browser");
                    Check.True(sourceWindow.Enabled && (NativeMethods.GetWindowLongW(sourceWindow.Handle, -16) & 0x08000000) == 0,
                        "The foreground target lost its input permission");
                    Check.True(!background.Enabled, "The background target acquired managed input permission");
                    Check.True((NativeMethods.GetWindowLongW(background.Handle, -16) & 0x08000000) != 0,
                        "The background target lost its native disabled style");
                    var passiveStyles = NativeMethods.WsExLayered | NativeMethods.WsExNoActivate | NativeMethods.WsExTransparent;
                    Check.Equal(passiveStyles, NativeMethods.GetWindowLongW(background.Handle, -20) & passiveStyles,
                        "The background target lost its passive styles");
                    Check.Equal("true", await web.ExecuteScriptAsync("typeof window.maskedSceneSentinel === 'object'")
                        .WaitAsync(TimeSpan.FromSeconds(10)), "Masking lost the retained scene");
                    await PaintAndCheckAsync(0);
                    await PaintAndCheckAsync(1);
                    sourceWindow.CheckMask(foregroundArea);
                    background.CheckMask(backgroundArea);
                    Check.True(!windows.Contains(NativeMethods.GetForegroundWindow()), "A layer target acquired foreground");
                    maskCases.Add(new
                    {
                        phase = swap ? "RightForegroundMask" : "LeftForegroundMask",
                        foreground = new[] { foregroundArea.X, foregroundArea.Y, foregroundArea.Width, foregroundArea.Height },
                        background = new[] { backgroundArea.X, backgroundArea.Y, backgroundArea.Width, backgroundArea.Height },
                        exactNativeMasksMatched = true, backgroundDisabled = true, inputParentUnchanged = true,
                        browserUnchanged = true, sceneRetained = true,
                    });
                }
            }
            else
            {
                await PaintAndCheckAsync(0);
                await PaintAndCheckAsync(1);
            }
            ExitCode = 0;

            async Task PaintAndCheckAsync(int stage)
            {
                var prefix = _masked ? (swapped ? "RightForeground-" : "LeftForeground-") : "";
                phase = prefix + "SourceWebGl" + stage;
                Check.Equal("true", await web.ExecuteScriptAsync($"paint({stage})").WaitAsync(TimeSpan.FromSeconds(10)),
                    "The source WebGL2 context is unavailable");
                // Achromatic frames separate crop correctness from display color management.
                var left = stage == 0 ? Color.Black : Color.White;
                var right = stage == 0 ? Color.White : Color.Black;
                using var readiness = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    using var image = new MemoryStream();
                    await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image).WaitAsync(readiness.Token);
                    image.Position = 0;
                    using var bitmap = new Bitmap(image);
                    Check.Equal(new Size(Width, Height), bitmap.Size, "Source viewport size");
                    var actualLeft = bitmap.GetPixel(Width / 4, Height / 2);
                    var actualRight = bitmap.GetPixel(3 * Width / 4, Height / 2);
                    if (Near(actualLeft, left) && Near(actualRight, right)) break;
                    await Task.Delay(50, readiness.Token);
                }
                observations.Add(new { phase, sourcePreviewMatched = true });
                phase = prefix + "SharedWebGl" + stage;
                await CheckOutputsAsync(swapped ? right : left, swapped ? left : right);
            }
        }
        catch (Exception exception) when (exception is CheckException or COMException or Win32Exception or
            InvalidOperationException or ArgumentException or NotSupportedException or TimeoutException or
            OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            Fail(exception);
        }
        finally
        {
            foreach (var capture in captures) Release(capture);
            if (controller is null && creation is not null)
            {
                try
                {
                    controller = await creation.WaitAsync(TimeSpan.FromSeconds(5));
                    browserId = controller.CoreWebView2.BrowserProcessId;
                }
                catch (Exception exception) when (exception is COMException or InvalidOperationException or TimeoutException)
                {
                    Fail(exception);
                }
            }
            if (controller is not null)
            {
                try { controller.Close(); }
                catch (Exception exception) when (exception is COMException or InvalidOperationException) { Fail(exception); }
            }
            while (resources.TryPop(out var resource)) Release(resource);
            if (queue is not null)
            {
                try { await queue.ShutdownQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception exception) when (exception is COMException or InvalidOperationException or TimeoutException) { Fail(exception); }
            }
            if (browserId is { } id)
            {
                try
                {
                    using var browser = Process.GetProcessById(checked((int)id));
                    await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    browserExited = true;
                }
                catch (ArgumentException) { browserExited = true; }
                catch (TimeoutException exception) { Fail(exception); }
            }
            var windowsDestroyed = windows.All(window => !NativeMethods.IsWindow(window));
            if (!windowsDestroyed || (creation is not null && !browserExited))
                Fail(new CheckException("Probe cleanup is incomplete."));
            var report = new
            {
                schemaVersion = 1, experiment = _masked ? "S02-masked-shared-scene" : "S01-shared-scene",
                recordedAtUtc = DateTimeOffset.UtcNow,
                result = ExitCode == 0 ? "pass" : "fail", phase, failure,
                osVersion = Environment.OSVersion.Version.ToString(), osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(), webViewRuntime = runtime,
                actualSession = SessionProbe.Read(), physicalDisplayCount = Screen.AllScreens.Length,
                controllerCount = controller is null ? 0 : 1, outputCount = captures.Count,
                sourceSize = new[] { Width, Height }, outputSize = new[] { _masked ? Width : Width / 2, Height },
                cropSize = _masked ? null : new[] { Width / 2, Height },
                windowCount = windows.Count, maskCases,
                observations, lastOutputColors = captures.Select(capture => capture.LastColor?.ToArgb()).ToArray(),
                rawPixelsExported = false, nativeInputQualified = false, shellAttachmentTested = false,
                physicalDisplaysExercised = false, earthContentTested = false,
                browserProcessId = browserId, browserExited, windowsDestroyed, profileDirectory = _profile,
            };
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, _masked ? "masked-scene-probe.json" : "shared-scene-probe.json"),
                JsonSerializer.Serialize(report, new JsonSerializerOptions(HostJson.Options) { WriteIndented = true }));
            Console.WriteLine(HostJson.Serialize(report));
            ExitThread();
        }

        T Own<T>(T resource) where T : IDisposable { resources.Push(resource); return resource; }
        ProbeWindow Window(int width, bool passive = false)
        {
            var window = Own(new ProbeWindow(width, Height, passive, _masked));
            Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(window.Bounds)), "Probe overlaps a monitor.");
            windows.Add(window.Handle);
            if (passive && !NativeMethods.SetLayeredWindowAttributes(window.Handle, 0, 255, 2))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Passive opacity initialization failed.");
            window.Show();
            if (passive) window.Enabled = false;
            Check.True(!Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(window.Bounds)), "Shown probe overlaps a monitor.");
            Check.True(NativeMethods.GetForegroundWindow() != window.Handle, "Probe acquired foreground.");
            Check.True((NativeMethods.GetWindowLongW(window.Handle, -20) & 8) == 0, "Probe became globally topmost.");
            if (_masked)
                Check.Equal(IntPtr.Zero, NativeMethods.GetWindow(window.Handle, 4), "Layer target acquired a hidden owner.");
            return window;
        }
        async Task CheckOutputsAsync(Color left, Color right)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var colors = await Task.WhenAll(captures[0].ExpectAsync(left, deadline.Token), captures[1].ExpectAsync(right, deadline.Token));
            if (_masked)
                observations.Add(new { phase, foreground = colors[0].ToArgb(), background = colors[1].ToArgb(), bothVisualSamplesMatched = true });
            else
                observations.Add(new { phase, left = colors[0].ToArgb(), right = colors[1].ToArgb(), bothCropsMatched = true });
        }
        void Fail(Exception exception)
        {
            var current = new Failure("SharedSceneProbeFailed", $"{phase}: {exception.Message}", exception.HResult);
            failure ??= current;
            HostJson.WriteFailure(current);
            ExitCode = 1;
        }
        void Release(IDisposable resource)
        {
            try { resource.Dispose(); }
            catch (Exception exception) when (exception is COMException or InvalidOperationException) { Fail(exception); }
        }
    }

    private static bool Near(Color actual, Color expected) => actual.A == 255 &&
        Math.Abs(actual.R - expected.R) <= 4 && Math.Abs(actual.G - expected.G) <= 4 && Math.Abs(actual.B - expected.B) <= 4;

    internal sealed class VisualCapture : IDisposable
    {
        private readonly object _gate = new();
        private readonly Channel<Direct3D11CaptureFrame> _frames = Channel.CreateBounded<Direct3D11CaptureFrame>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest }, frame => frame.Dispose());
        private readonly Direct3D11CaptureFramePool _pool;
        private readonly GraphicsCaptureSession? _session;
        private readonly Size _size;
        private bool _disposed;
        public Color? LastColor { get; private set; }
        public Rectangle SampleBounds { get; set; }

        public VisualCapture(IDirect3DDevice device, Visual visual, int expectedWidth = Width / 2, int expectedHeight = Height)
        {
            var item = GraphicsCaptureItem.CreateFromVisual(visual);
            _size = new(expectedWidth, expectedHeight);
            Check.Equal(_size, new Size(item.Size.Width, item.Size.Height), "Captured visual dimensions");
            SampleBounds = new(Point.Empty, _size);
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            var started = false;
            try
            {
                _session = _pool.CreateCaptureSession(item);
                _session.IsCursorCaptureEnabled = false;
                _pool.FrameArrived += OnFrame;
                _session.StartCapture();
                started = true;
            }
            finally
            {
                if (!started) Dispose();
            }
        }

        private void OnFrame(Direct3D11CaptureFramePool sender, object args)
        {
            lock (_gate)
            {
                if (_disposed) return;
                var frame = sender.TryGetNextFrame();
                if (frame is not null && !_frames.Writer.TryWrite(frame)) frame.Dispose();
            }
        }

        public async Task<Color> ExpectAsync(Color expected, CancellationToken cancellationToken, IReadOnlyList<Rectangle>? sampleBounds = null)
        {
            var samples = sampleBounds ?? [SampleBounds];
            Check.True(samples.Count > 0 && samples.All(sample => sample.Width > 0 && sample.Height > 0 &&
                new Rectangle(Point.Empty, _size).Contains(sample)),
                "Sample bounds leave the captured visual.");
            while (true)
            {
                using var frame = await _frames.Reader.ReadAsync(cancellationToken);
                using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(cancellationToken);
                Check.True(bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8 &&
                    bitmap.PixelWidth == _size.Width && bitmap.PixelHeight == _size.Height, "Unexpected output pixel format or crop size.");
                var buffer = new Windows.Storage.Streams.Buffer((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4));
                bitmap.CopyToBuffer(buffer);
                var pixels = new byte[buffer.Length];
                using var reader = DataReader.FromBuffer(buffer);
                reader.ReadBytes(pixels);
                var matched = true;
                Color actual = default;
                foreach (var sample in samples)
                {
                    foreach (var fraction in new[] { 1, 2, 3 })
                    {
                        var index = ((sample.Y + sample.Height / 2) * bitmap.PixelWidth + sample.X + fraction * sample.Width / 4) * 4;
                        actual = Color.FromArgb(pixels[index + 3], pixels[index + 2], pixels[index + 1], pixels[index]);
                        LastColor = actual;
                        matched &= Near(actual, expected);
                    }
                }
                if (matched) return actual;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _frames.Writer.TryComplete();
            }
            _pool.FrameArrived -= OnFrame;
            _session?.Dispose();
            _pool.Dispose();
            while (_frames.Reader.TryRead(out var frame)) frame.Dispose();
        }
    }

    private sealed class ProbeWindow : Form
    {
        private readonly bool _passive, _layerTarget;

        public ProbeWindow(int width, int height, bool passive = false, bool layerTarget = false)
        {
            _passive = passive;
            _layerTarget = layerTarget;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = layerTarget;
            Bounds = new(-30000, -30000, width, height);
        }

        public void SetMask(Rectangle bounds)
        {
            var region = NativeMethods.CreateRectRgn(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            Check.True(region != IntPtr.Zero, "Creating the layer mask failed.");
            try
            {
                Check.True(NativeMethods.SetWindowRgn(Handle, region, true) != 0, "Applying the owned layer mask failed.");
                region = IntPtr.Zero;
            }
            finally
            {
                if (region != IntPtr.Zero) Check.True(NativeMethods.DeleteObject(region), "Layer mask cleanup failed.");
            }
        }

        public void CheckMask(Rectangle expected)
        {
            var actualRegion = NativeMethods.CreateRectRgn(0, 0, 0, 0);
            var expectedRegion = NativeMethods.CreateRectRgn(expected.Left, expected.Top, expected.Right, expected.Bottom);
            try
            {
                Check.True(actualRegion != IntPtr.Zero && expectedRegion != IntPtr.Zero, "Creating mask query regions failed.");
                Check.True(GetWindowRgn(Handle, actualRegion) != 0, "The target lost its native mask.");
                Check.True(EqualRgn(actualRegion, expectedRegion), "The native layer mask changed or includes a gap/taskbar.");
            }
            finally
            {
                foreach (var region in new[] { expectedRegion, actualRegion })
                    if (region != IntPtr.Zero) Check.True(NativeMethods.DeleteObject(region), "Mask query cleanup failed.");
            }
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var value = base.CreateParams;
                value.ExStyle |= NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate;
                if (_passive) value.ExStyle |= NativeMethods.WsExLayered | NativeMethods.WsExTransparent;
                if (_layerTarget) value.ExStyle &= ~NativeMethods.WsExAppWindow;
                return value;
            }
        }
    }

    internal static DispatcherQueueController CreateQueue()
    {
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(
            new() { Size = Marshal.SizeOf<QueueOptions>(), ThreadType = 2, ApartmentType = 2 }, out var pointer));
        try { return MarshalInterface<DispatcherQueueController>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    internal static DesktopWindowTarget CreateTarget(Compositor compositor, IntPtr window)
    {
        compositor.As<ICompositorDesktopInterop>().CreateDesktopWindowTarget(window, false, out var pointer);
        try { return MarshalInterface<DesktopWindowTarget>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    internal static IDirect3DDevice CreateDevice()
    {
        IntPtr native = IntPtr.Zero, context = IntPtr.Zero, dxgi = IntPtr.Zero, projected = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out native, out _, out context));
            var iid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(native, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out projected));
            return MarshalInterface<IDirect3DDevice>.FromAbi(projected);
        }
        finally
        {
            foreach (var pointer in new[] { projected, dxgi, context, native })
                if (pointer != IntPtr.Zero) Marshal.Release(pointer);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _start.Dispose();
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueueOptions { public int Size, ThreadType, ApartmentType; }
    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EqualRgn(IntPtr first, IntPtr second);
    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(QueueOptions options, out IntPtr controller);
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags,
        IntPtr levels, uint levelCount, uint sdkVersion, out IntPtr device, out uint featureLevel, out IntPtr context);
    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr device, out IntPtr projected);
    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IntPtr target);
        void EnsureOnThread(uint threadId);
    }
}
