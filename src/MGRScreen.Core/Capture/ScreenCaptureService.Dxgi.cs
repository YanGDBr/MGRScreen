using System.Diagnostics;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ResultCode = Vortice.DXGI.ResultCode;

namespace MGRScreen.Core.Capture;

public sealed partial class ScreenCaptureService
{
    private CancellationTokenSource? _duplication;

    public void StartDesktopDuplication(MonitorInfo monitor)
    {
        var lifetime = new CancellationTokenSource();
        _duplication = lifetime;
        // O trabalhador é dono dos objetos DXGI. Parar a captura não precisa esperar por um
        // driver lento, e uma sessão antiga nunca emite eventos na sessão seguinte.
        _ = Task.Factory.StartNew(() => DuplicateMonitor(monitor, lifetime),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void DuplicateMonitor(MonitorInfo monitor, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        var failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    DuplicateUntilModeChange(monitor, token, ref failures);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not NotSupportedException
                    && !token.IsCancellationRequested && ++failures <= 4)
                {
                    // Alt+Tab, saída de tela cheia ou reset do driver podem invalidar a duplicação.
                    // Refazemos também o dispositivo e as texturas na saída original.
                    if (token.WaitHandle.WaitOne(200 * failures)) break;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (_frameLock)
            {
                if (!token.IsCancellationRequested) Failed?.Invoke(ex.Message);
            }
        }
        finally
        {
            lock (_frameLock)
            {
                if (_duplication == lifetime) _duplication = null;
                lifetime.Dispose();
            }
        }
    }

    private static (ID3D11Device, IDXGIOutputDuplication) OpenOutput(MonitorInfo monitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; ; a++)
        {
            var result = factory.EnumAdapters1(a, out var adapter);
            if (result == ResultCode.NotFound) break;
            result.CheckError();
            using var ownedAdapter = adapter;
            for (uint i = 0; ; i++)
            {
                result = adapter.EnumOutputs(i, out var output);
                if (result == ResultCode.NotFound) break;
                result.CheckError();
                using var ownedOutput = output;
                var desc = output.Description;
                if (!desc.AttachedToDesktop || desc.Monitor != monitor.Handle ||
                    !string.Equals(desc.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Uma textura girada requer outra transformação do recorte. Não expor pixels vizinhos.
                if (desc.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                    throw new NotSupportedException("Monitor girado. Use WGC ou GDI.");

                using var output1 = output.QueryInterface<IDXGIOutput1>();
                var device = Direct3D11Helpers.CreateD3DDevice(adapter);
                try { return (device, output1.DuplicateOutput(device)); }
                catch { device.Dispose(); throw; }
            }
        }
        throw new InvalidOperationException("A saída DXGI do monitor escolhido não está disponível.");
    }

    private void DuplicateUntilModeChange(MonitorInfo monitor, CancellationToken token, ref int failures)
    {
        var (device, duplication) = OpenOutput(monitor);
        using var ownedDevice = device;
        using var ownedDuplication = duplication;
        using var reader = new TextureFrameReader(device);
        var clock = Stopwatch.StartNew();
        double due = 0;
        while (!token.IsCancellationRequested)
        {
            // Espera antes de adquirir. Descartar a última mudança de uma tela parada pode
            // manter uma imagem desatualizada por tempo indeterminado.
            int waitMs = (int)(due - clock.Elapsed.TotalMilliseconds);
            if (waitMs > 0 && token.WaitHandle.WaitOne(waitMs)) return;
            var result = duplication.AcquireNextFrame(80, out _, out var resource);
            if (result == ResultCode.WaitTimeout) continue; // imagem estática
            result.CheckError();
            try
            {
                using var frame = resource;
                if (token.IsCancellationRequested) return;
                using var texture = frame.QueryInterface<ID3D11Texture2D>();
                var desc = texture.Description;
                var interval = 1000d / Math.Max(1, TargetFps);
                var now = clock.Elapsed.TotalMilliseconds;
                due = (now >= due + interval ? now : due) + interval;
                var pixels = reader.Read(texture, (int)desc.Width, (int)desc.Height, CropRegion,
                    MaxOutputHeight, UseCpuConversion, message =>
                    {
                        lock (_frameLock)
                            if (!token.IsCancellationRequested) GpuConversionUnavailable?.Invoke(message);
                    });

                lock (_frameLock)
                {
                    if (token.IsCancellationRequested) return;
                    FrameCaptured?.Invoke(pixels);
                }
                failures = 0;
            }
            finally
            {
                duplication.ReleaseFrame().CheckError();
            }
        }
    }
}
