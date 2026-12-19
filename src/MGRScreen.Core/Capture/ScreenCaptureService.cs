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
/// Captura WGC para itens do seletor e monitores, ou DXGI para um monitor explícito.
/// </summary>
public sealed partial class ScreenCaptureService : IDisposable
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
    private int _generation;

    private TextureFrameReader? _reader;
    private ID3D11Device? _d3dDevice;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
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
    public async Task<bool> StartAsync(IntPtr ownerHwnd)
    {
        var generation = _generation;
        var picker = new GraphicsCapturePicker();
        CaptureInterop.InitializeWithWindow(picker, ownerHwnd);

        var item = await picker.PickSingleItemAsync();
        if (item is null || generation != _generation)
        {
            return false; // usuário cancelou o picker
        }

        // O seletor não distingue janela de monitor com segurança. Nunca inferir o alvo pelo tamanho.

        await StartForItemAsync(item);
        return true;
    }

    /// <summary>Captura um monitor conhecido direto, sem passar pelo seletor do Windows.</summary>
    public Task StartForMonitorAsync(MonitorInfo monitor) =>
        StartForItemAsync(CaptureInterop.CreateItemForMonitor(monitor.Handle));

    private async Task StartForItemAsync(GraphicsCaptureItem item)
    {
        _d3dDevice = Direct3D11Helpers.CreateD3DDevice();
        _reader = new TextureFrameReader(_d3dDevice);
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

        var session = _session = _framePool.CreateCaptureSession(item);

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
            if (_session == session) session.IsBorderRequired = false;
        }
        catch
        {
        }

        if (_session == session) session.StartCapture();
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

        FrameCaptured?.Invoke(_reader!.Read(sourceTexture, width, height, CropRegion,
            MaxOutputHeight, UseCpuConversion, GpuConversionUnavailable));
    }

    public void Stop()
    {
        _generation++;
        // Espera a cópia em andamento e impede callbacks atrasados de usar texturas liberadas.
        Direct3D11CaptureFramePool? pool;
        lock (_frameLock)
        {
            _duplication?.Cancel();
            _duplication = null;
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

        _reader?.Dispose();
        _reader = null;
        _pacedFps = 0;
        _d3dDevice?.Dispose();
        _d3dDevice = null;
    }

    public void Dispose() => Stop();
}
