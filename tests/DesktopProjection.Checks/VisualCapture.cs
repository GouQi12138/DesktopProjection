using System.Runtime.InteropServices;
using System.Threading.Channels;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.Composition;
using WinRT;

namespace DesktopProjection.Checks;

// Reads the pixels that a composition visual renders.
internal sealed class VisualCapture : IDisposable
{
    private readonly object _gate = new();
    private readonly Channel<Direct3D11CaptureFrame> _frames = Channel.CreateBounded<Direct3D11CaptureFrame>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest }, frame => frame.Dispose());
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession? _session;
    private readonly Size _size;
    private bool _disposed;

    public VisualCapture(IDirect3DDevice device, Visual visual, Size size)
    {
        var item = GraphicsCaptureItem.CreateFromVisual(visual);
        _size = size;
        Check.Equal(_size, new Size(item.Size.Width, item.Size.Height), "Captured visual dimensions");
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

    // Completes when a frame shows the expected color at three points of every sample area.
    public async Task ExpectAsync(Color expected, IReadOnlyList<Rectangle> samples, CancellationToken cancellationToken)
    {
        Check.True(samples.Count > 0 && samples.All(sample => sample.Width > 0 && sample.Height > 0 &&
            new Rectangle(Point.Empty, _size).Contains(sample)), "Sample bounds leave the captured visual");
        while (true)
        {
            using var frame = await _frames.Reader.ReadAsync(cancellationToken);
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(cancellationToken);
            Check.True(bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8 &&
                bitmap.PixelWidth == _size.Width && bitmap.PixelHeight == _size.Height, "Unexpected output pixel format or size");
            var buffer = new Windows.Storage.Streams.Buffer((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4));
            bitmap.CopyToBuffer(buffer);
            var pixels = new byte[buffer.Length];
            using var reader = DataReader.FromBuffer(buffer);
            reader.ReadBytes(pixels);
            if (samples.All(sample => new[] { 1, 2, 3 }.All(fraction =>
            {
                var index = ((sample.Y + sample.Height / 2) * bitmap.PixelWidth + sample.X + fraction * sample.Width / 4) * 4;
                return pixels[index + 3] == 255 && Math.Abs(pixels[index + 2] - expected.R) <= 4 &&
                    Math.Abs(pixels[index + 1] - expected.G) <= 4 && Math.Abs(pixels[index] - expected.B) <= 4;
            }))) return;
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

    public static IDirect3DDevice CreateDevice()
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

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags,
        IntPtr levels, uint levelCount, uint sdkVersion, out IntPtr device, out uint featureLevel, out IntPtr context);
    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr device, out IntPtr projected);
}
