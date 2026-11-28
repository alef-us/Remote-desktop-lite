using System.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace RemoteDesktop.Spike.Capture;

/// <summary>
/// Captures one monitor with Windows Graphics Capture. Frames go to <see cref="Mailbox"/> (latest wins).
/// Frame size changes (resolution/DPI) recreate the frame pool; a closed item (monitor gone) raises <see cref="Faulted"/>.
/// </summary>
public sealed class MonitorCapture : IDisposable
{
    private readonly object _gate = new();
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _staging;
    private SizeInt32 _poolSize;
    private bool _running;
    private long _framesCaptured;

    public FrameMailbox Mailbox { get; } = new();

    public bool IsRunning => _running;

    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);

    public Size LastFrameSize { get; private set; }

    /// <summary>Raised on a worker thread when a new frame is available in <see cref="Mailbox"/>.</summary>
    public event Action? FrameAvailable;

    public event Action<string>? Faulted;

    public static bool IsSupported => GraphicsCaptureSession.IsSupported();

    public void Start(nint monitorHandle)
    {
        lock (_gate)
        {
            if (_running) return;
            if (!IsSupported) throw new NotSupportedException("Windows Graphics Capture is not supported on this system.");

            try
            {
                D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out _device, out _context).CheckError();
                _winrtDevice = GraphicsCaptureInterop.CreateWinRtDevice(_device!);
                _item = GraphicsCaptureInterop.CreateItemForMonitor(monitorHandle);
                _item.Closed += OnItemClosed;

                _poolSize = _item.Size;
                _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
                _pool.FrameArrived += OnFrameArrived;
                _session = _pool.CreateCaptureSession(_item);
                TrySetFlags(_session);
                _running = true;
                _session.StartCapture();
            }
            catch
            {
                StopInternal();
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_gate) StopInternal();
    }

    public void Dispose() => Stop();

    private static void TrySetFlags(GraphicsCaptureSession session)
    {
        try { session.IsCursorCaptureEnabled = true; } catch { }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_gate)
        {
            if (!_running) return;
            StopInternal();
        }
        Faulted?.Invoke("Capture source closed (monitor disconnected or unavailable).");
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        long arrived = Stopwatch.GetTimestamp();
        try
        {
            lock (_gate)
            {
                if (!_running || _pool == null) return;

                using var frame = sender.TryGetNextFrame();
                if (frame == null) return;

                var size = frame.ContentSize;
                if (size.Width != _poolSize.Width || size.Height != _poolSize.Height)
                {
                    // Resolution/DPI changed: the pool must be recreated with the new size.
                    _poolSize = size;
                    _staging?.Dispose();
                    _staging = null;
                    _pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                    return;
                }

                using var texture = GraphicsCaptureInterop.GetTexture(frame.Surface);
                var desc = texture.Description;
                if (_staging == null || _staging.Description.Width != desc.Width || _staging.Description.Height != desc.Height)
                {
                    _staging?.Dispose();
                    _staging = _device!.CreateTexture2D(new Texture2DDescription
                    {
                        Width = desc.Width,
                        Height = desc.Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CPUAccessFlags = CpuAccessFlags.Read,
                        MiscFlags = ResourceOptionFlags.None
                    });
                }

                _context!.CopyResource(_staging, texture);
                var mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                Bitmap bitmap;
                try
                {
                    bitmap = CapturedFrame.CreateBitmap((int)desc.Width, (int)desc.Height, mapped.DataPointer, (int)mapped.RowPitch);
                }
                finally
                {
                    _context.Unmap(_staging, 0);
                }

                LastFrameSize = new Size(bitmap.Width, bitmap.Height);
                Interlocked.Increment(ref _framesCaptured);
                Mailbox.Post(new CapturedFrame(bitmap, frame.SystemRelativeTime, arrived));
            }
            FrameAvailable?.Invoke();
        }
        catch (Exception ex)
        {
            lock (_gate) StopInternal();
            Faulted?.Invoke("Frame processing error: " + ex.Message);
        }
    }

    private void StopInternal()
    {
        _running = false;
        if (_pool != null) _pool.FrameArrived -= OnFrameArrived;
        if (_item != null) _item.Closed -= OnItemClosed;
        _session?.Dispose();
        _pool?.Dispose();
        _staging?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _session = null;
        _pool = null;
        _item = null;
        _staging = null;
        _context = null;
        _device = null;
        _winrtDevice = null;
        Mailbox.Clear();
    }
}
