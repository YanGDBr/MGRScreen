using System.Diagnostics;
using MGRScreen.Core.Models;
using Vortice.Direct3D11;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;

namespace MGRScreen.Core.Capture;

/// <summary>
/// Um frame capturado. ATENÇÃO: <see cref="Data"/> é um buffer REUTILIZADO entre frames — só é
/// válido durante a execução do handler do evento. Se precisar guardar os pixels, copie.
/// (Alocar um array novo por frame significaria ~8 MB no Large Object Heap 60x por segundo, o
/// que derrubava o FPS real com coletas de lixo constantes.)
/// </summary>
public readonly struct CapturedFrame
{
    public required byte[] Data { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public FramePixelFormat Format { get; init; }

    /// <summary>Tamanho original do que foi capturado, quando o frame já chega reduzido
    /// (captura de tela em NV12). 0 quando <see cref="Width"/>/<see cref="Height"/> já são o
    /// tamanho original.</summary>
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
}

/// <summary>
/// Captura de tela via Windows.Graphics.Capture (WGC) — a mesma API usada por OBS, Discord e
/// Xbox Game Bar. Fluxo: usuário escolhe monitor/janela no picker nativo do Windows -> criamos
/// um Direct3D11CaptureFramePool "free-threaded" -> a cada frame copiamos a textura da GPU pra
/// uma staging texture e lemos os bytes (BGRA) pra CPU -> evento <see cref="FrameCaptured"/>.
/// </summary>
public sealed class ScreenCaptureService : IDisposable
{
    public event Action<CapturedFrame>? FrameCaptured;

    /// <summary>
    /// Limita quantos frames por segundo são efetivamente copiados da GPU pra CPU. A WGC entrega
    /// frames na taxa do monitor; frames acima desse limite são descartados ANTES da cópia
    /// GPU->CPU (a parte cara), em vez de depois.
    /// </summary>
    private volatile int _targetFps = 60;
    public int TargetFps { get => _targetFps; set => _targetFps = value; }

    /// <summary>
    /// Altura máxima do que é entregue. Telas maiores (1440p, 4K) são reduzidas NA GPU, junto com
    /// a conversão pra NV12, antes de qualquer byte vir pra CPU. Pode mudar durante a captura.
    /// </summary>
    private volatile int _maxOutputHeight = 1080;
    public int MaxOutputHeight { get => _maxOutputHeight; set => _maxOutputHeight = value; }

    /// <summary>
    /// Retângulo (em pixels do que está sendo capturado) a transmitir, ou null pra tudo.
    /// </summary>
    public (int X, int Y, int Width, int Height)? CropRegion
    {
        get => _cropRegion;
        set => _cropRegion = value;
    }

    private volatile Tuple<int, int, int, int>? _cropBox;
    private (int X, int Y, int Width, int Height)? _cropRegion
    {
        get => _cropBox is { } b ? (b.Item1, b.Item2, b.Item3, b.Item4) : null;
        set => _cropBox = value is { } v ? Tuple.Create(v.X, v.Y, v.Width, v.Height) : null;
    }

    /// <summary>Se a conversão na GPU falhar nesta máquina, a captura volta a entregar BGRA no
    /// tamanho original (o caminho antigo) e avisa por aqui o motivo, uma vez.</summary>
    public event Action<string>? GpuConversionUnavailable;
    public event Action<string>? Failed;

    // A captura do Windows continua em D3D11. Em modo CPU, pula os shaders de cor e escala.
    private volatile bool _useCpuConversion;
    public bool UseCpuConversion { get => _useCpuConversion; set => _useCpuConversion = value; }
    private readonly object _frameLock = new();
    private bool _failed;

    private GpuNv12Converter? _converter;
    private bool _gpuConversionFailed;
    private byte[]? _nv12Buffer;

    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _stagingTexture;
    private byte[]? _frameBuffer;
    private int _poolWidth;
    private int _poolHeight;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _nextFrameTicks;
    private int _pacedFps;

    /// <summary>
    /// Abre o picker nativo do Windows para o usuário escolher um monitor/janela e inicia a
    /// captura. <paramref name="ownerHwnd"/> é o HWND da janela do app (necessário para o
    /// picker saber onde exibir a UI de seleção em apps desktop não empacotados).
    /// </summary>
    /// <summary>
    /// Qual monitor foi capturado da última vez (nome de dispositivo do Windows, tipo
    /// "\\.\DISPLAY1"), ou null se foi uma janela / não deu pra identificar. É o que permite
    /// oferecer "compartilhar de novo" sem abrir o seletor.
    /// </summary>
    public string? LastMonitorDeviceName { get; private set; }

    public async Task<bool> StartAsync(IntPtr ownerHwnd)
    {
        var picker = new GraphicsCapturePicker();
        CaptureInterop.InitializeWithWindow(picker, ownerHwnd);

        var item = await picker.PickSingleItemAsync();
        if (item is null)
        {
            return false; // usuário cancelou o picker
        }

        LastMonitorDeviceName = IdentifyMonitor(item);

        await StartForItemAsync(item);
        return true;
    }

    /// <summary>Captura um monitor conhecido direto, sem passar pelo seletor do Windows.</summary>
    public async Task<bool> StartForMonitorAsync(string deviceName)
    {
        var monitor = MonitorEnumerator.GetMonitors().FirstOrDefault(m => m.DeviceName == deviceName);
        if (monitor is null)
        {
            return false; // monitor foi desconectado desde a última vez
        }

        var item = CaptureInterop.CreateItemForMonitor(monitor.Handle);
        LastMonitorDeviceName = deviceName;

        await StartForItemAsync(item);
        return true;
    }

    /// <summary>
    /// Descobre se o que o usuário escolheu no seletor é um monitor, casando o tamanho do alvo
    /// com o dos monitores. Se dois monitores tiverem exatamente a mesma resolução não dá pra
    /// saber qual é, e aí prefiro não lembrar nada a lembrar errado e compartilhar a tela errada
    /// da próxima vez. (O WGC não expõe o HMONITOR do item escolhido.)
    /// </summary>
    private static string? IdentifyMonitor(GraphicsCaptureItem item)
    {
        var matches = MonitorEnumerator.GetMonitors()
            .Where(m => m.Width == item.Size.Width && m.Height == item.Size.Height)
            .ToList();

        return matches.Count == 1 ? matches[0].DeviceName : null;
    }

    private async Task StartForItemAsync(GraphicsCaptureItem item)
    {
        _d3dDevice = Direct3D11Helpers.CreateD3DDevice();
        _d3dContext = _d3dDevice.ImmediateContext;
        var winrtDevice = Direct3D11Helpers.CreateDirect3DDeviceFromD3D11Device(_d3dDevice);

        var size = item.Size;
        _poolWidth = size.Width;
        _poolHeight = size.Height;
        _failed = false;
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            numberOfBuffers: 2,
            size);

        _framePool.FrameArrived += OnFrameArrived;

        _session = _framePool.CreateCaptureSession(item);

        try
        {
            // Com o cursor: quem assiste precisa ver pra onde a pessoa está apontando.
            _session.IsCursorCaptureEnabled = true;
        }
        catch
        {
            // Propriedade só existe a partir de builds mais novas do Windows 10/11.
        }

        // Remove a borda amarela que o Windows desenha em volta do que está sendo capturado.
        // Exige Windows 11 (build 22000+) e uma permissão explícita de "captura sem borda";
        // no Windows 10 as duas chamadas simplesmente falham e a borda continua aparecendo.
        try
        {
            await GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);
            _session.IsBorderRequired = false;
        }
        catch
        {
        }

        _session.StartCapture();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_frameLock)
        {
            if (_failed || sender != _framePool) return;
            try
            {
                ReadFrame(sender);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _failed = true;
                Failed?.Invoke(ex.Message);
            }
        }
    }

    private void ReadFrame(Direct3D11CaptureFramePool sender)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame is null)
        {
            return;
        }

        // Keep the cadence anchored to its deadline, not the last callback. A slightly
        // early callback at 60 Hz must not cause a whole refresh to be skipped.
        var fps = Math.Max(1, TargetFps);
        var interval = (double)Stopwatch.Frequency / fps;
        var now = _clock.ElapsedTicks;
        if (_pacedFps != fps || now >= _nextFrameTicks + interval)
        {
            _pacedFps = fps;
            _nextFrameTicks = now;
        }
        if (now + Math.Min(interval / 4, Stopwatch.Frequency * 0.0015) < _nextFrameTicks)
        {
            return;
        }
        _nextFrameTicks += interval;

        var width = frame.ContentSize.Width;
        var height = frame.ContentSize.Height;
        if (width < 2 || height < 2)
        {
            return;
        }

        // O monitor/janela pode ser redimensionado a qualquer momento — o frame pool precisa
        // ser recriado no novo tamanho, e a staging texture/buffer também.
        if (width != _poolWidth || height != _poolHeight)
        {
            sender.Recreate(
                Direct3D11Helpers.CreateDirect3DDeviceFromD3D11Device(_d3dDevice!),
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                frame.ContentSize);

            _poolWidth = width;
            _poolHeight = height;
            return; // A superfície anterior pode ser menor que o novo conteúdo.
        }

        using var sourceTexture = Direct3D11Helpers.GetTexture2DFromSurface(frame.Surface);

        int cropX = 0, cropY = 0, cropWidth = width, cropHeight = height;
        if (CropRegion is { } crop)
        {
            // Nunca deslocar o recorte pra fora da área escolhida, nem se a resolução mudar.
            if (crop.X < 0 || crop.Y < 0 || crop.Width < 2 || crop.Height < 2 ||
                crop.X > width - crop.Width || crop.Y > height - crop.Height)
                throw new InvalidOperationException("A região saiu da tela. Selecione novamente.");
            (cropX, cropY, cropWidth, cropHeight) = crop;
        }

        if (!UseCpuConversion && !_gpuConversionFailed)
        {
            var (outWidth, outHeight) = SessionSettings.ScaleToHeight(cropWidth, cropHeight, MaxOutputHeight);
            var converted = false;
            try
            {
                var size = FrameLayout.ByteCount(FramePixelFormat.Nv12, outWidth, outHeight);
                if (_nv12Buffer is null || _nv12Buffer.Length != size)
                {
                    _nv12Buffer = new byte[size];
                }

                _converter ??= new GpuNv12Converter(_d3dDevice!, _d3dContext!);
                _converter.Convert(sourceTexture, cropX, cropY, cropWidth, cropHeight, outWidth, outHeight, _nv12Buffer);
                converted = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _gpuConversionFailed = true;
                _converter?.Dispose();
                _converter = null;
                GpuConversionUnavailable?.Invoke(ex.Message);
            }

            if (converted)
            {
                FrameCaptured?.Invoke(new CapturedFrame
                {
                    Data = _nv12Buffer!,
                    Width = outWidth,
                    Height = outHeight,
                    Format = FramePixelFormat.Nv12,
                    SourceWidth = cropWidth,
                    SourceHeight = cropHeight,
                });
                return;
            }
        }

        width = cropWidth;
        height = cropHeight;
        var staging = _stagingTexture?.Description;
        if (staging is null || staging.Value.Width != width || staging.Value.Height != height)
        {
            _stagingTexture?.Dispose();
            _stagingTexture = CreateStagingTexture(width, height);
            _frameBuffer = new byte[checked(width * height * 4)];
        }
        var box = new Vortice.Mathematics.Box(cropX, cropY, 0, cropX + width, cropY + height, 1);
        _d3dContext!.CopySubresourceRegion(_stagingTexture!, 0, 0, 0, 0, sourceTexture, 0, box);

        var mapped = _d3dContext.Map(_stagingTexture!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var data = _frameBuffer!;
            unsafe
            {
                var src = (byte*)mapped.DataPointer;
                fixed (byte* destPtr = data)
                {
                    var rowBytes = width * 4;
                    if (mapped.RowPitch == (uint)rowBytes)
                    {
                        Buffer.MemoryCopy(src, destPtr, data.Length, data.Length);
                    }
                    else
                    {
                        for (var row = 0; row < height; row++)
                        {
                            Buffer.MemoryCopy(src + (row * mapped.RowPitch), destPtr + (row * rowBytes), rowBytes, rowBytes);
                        }
                    }
                }
            }

            FrameCaptured?.Invoke(new CapturedFrame { Data = data, Width = width, Height = height });
        }
        finally
        {
            _d3dContext.Unmap(_stagingTexture!, 0);
        }
    }

    private ID3D11Texture2D CreateStagingTexture(int width, int height)
    {
        var description = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
            SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
        };
        return _d3dDevice!.CreateTexture2D(description);
    }

    public void Stop()
    {
        // Espera a cópia em andamento e impede callbacks atrasados de usar texturas liberadas.
        Direct3D11CaptureFramePool? pool;
        lock (_frameLock)
        {
            pool = _framePool;
            _framePool = null;
        }
        _session?.Dispose();
        _session = null;

        if (pool is not null)
        {
            pool.FrameArrived -= OnFrameArrived;
            pool.Dispose();
        }

        _converter?.Dispose();
        _converter = null;
        _nv12Buffer = null;

        _stagingTexture?.Dispose();
        _stagingTexture = null;
        _frameBuffer = null;
        _pacedFps = 0;

        _d3dContext?.Dispose();
        _d3dContext = null;
        _d3dDevice?.Dispose();
        _d3dDevice = null;
    }

    public void Dispose() => Stop();
}
