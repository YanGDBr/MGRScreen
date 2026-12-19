using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MGRScreen.Core.Audio;
using MGRScreen.Core.Capture;
using MGRScreen.Core.Encoding;
using MGRScreen.Core.Models;
using MGRScreen.Core.Networking;
using NAudio.Wave;

namespace MGRScreen.App.Views;

public partial class RoomWindow : Window
{
    private readonly string _nickname;
    private readonly string _hostAddress;
    private readonly string _roomLabel;
    private readonly RoomServer? _ownedServer;

    private RoomClient _client = new();
    private readonly ScreenCaptureService _capture = new();
    private readonly SystemAudioCapture _audioCapture = new();

    /// <summary>Toca o áudio de todo mundo por uma saída só, com volume por pessoa.</summary>
    private readonly RemoteAudioMixer _audioMixer = new();
    private readonly AppSettings _settings = AppSettings.Current;
    private StreamTile? _volumePopupTile;

    private readonly CameraCaptureService _camera = new();
    private FfmpegEncoder? _cameraEncoder;
    private bool _cameraActive;
    private volatile bool _cameraWaitingForFirstFrame;
    private bool _cameraEncoderFallbackUsed;
    private int _cameraRestartPending;
    private int _cameraWidth;
    private int _cameraHeight;

    /// <summary>O que eu anunciei da câmera, pra reanunciar depois de reconectar.</summary>
    private StreamInfo? _myCameraInfo;

    private CancellationTokenSource? _reconnectCts;
    private bool _reconnecting;
    private bool _shuttingDown;

    /// <summary>Já confirmou a saída pelo botão — não perguntar de novo no Closing.</summary>
    private bool _leaving;

    /// <summary>O que eu anunciei estar transmitindo, pra reanunciar depois de reconectar.</summary>
    private StreamInfo? _myStreamInfo;

    /// <summary>Tamanho original do que estou capturando e formato/tamanho dos frames que vão pro
    /// encoder, pra conseguir reiniciar o encoder na hora.</summary>
    private int _captureWidth;
    private int _captureHeight;
    private int _encodeWidth;
    private int _encodeHeight;
    private FramePixelFormat _encodeFormat;
    private int _screenRestartPending;
    private volatile FfmpegEncoder? _encoder;

    // ConcurrentDictionary e não Dictionary: a thread de rede lê isto a cada chunk recebido
    // enquanto a thread de UI adiciona/remove tiles. Com Dictionary comum essa corrida pode
    // fazer a busca falhar (ou lançar) e o vídeo simplesmente nunca chegar ao decoder.
    private readonly ConcurrentDictionary<int, StreamTile> _tiles = new();
    private const int LocalTileId = -1;        // preview da minha tela
    private const int LocalCameraTileId = -2;  // preview da minha câmera

    /// <summary>
    /// Chave de um tile. Cada pessoa pode ter até dois (tela e câmera), então o tile é
    /// identificado pelo par (participante, tipo) — não só pelo participante, como era quando só
    /// existia a tela. Ids de participante começam em 1, então as chaves remotas são ≥ 2 e nunca
    /// colidem com as locais (negativas).
    /// </summary>
    private static int TileKey(int participantId, StreamKind kind) => (participantId * 2) + (int)kind;

    private readonly string _ffmpegPath = FfmpegLocator.FindFfmpegExecutable();
    private string _bestEncoder = "libx264";
    private bool _encoderFallbackUsed;
    private bool _isSharing;
    private volatile bool _waitingForFirstFrame;
    private int _captureId;
    private long? _waitingSince;
    private long _lastOutputTick;
    private long _sentAtStart;
    private bool _loggedSend;
    private int _blackFrameSeconds;
    private long _lastBlackCheckTick;
    private volatile bool _lastCapturedFrameWasBlack;

    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _lastFramesEncoded;

    private StreamTile? _fullscreenTile;
    private WindowStyle _previousWindowStyle;
    private WindowState _previousWindowState;
    private ResizeMode _previousResizeMode;

    /// <param name="roomLabel">Como chamar esta sala no menu depois ("sala do Gui"). Quando vem
    /// da busca automática é o nickname do anfitrião; quando é IP digitado à mão, o próprio IP.</param>
    public RoomWindow(string nickname, string hostAddress, RoomServer? ownedServer, string? roomLabel = null, string? password = null)
    {
        InitializeComponent();
        InitializeLayout();
        _password = password;

        _nickname = nickname;
        _hostAddress = hostAddress;
        _ownedServer = ownedServer;
        _roomLabel = roomLabel ?? hostAddress;

        // O anfitrião vê o endereço que os amigos precisam usar; quem entrou vê onde se conectou.
        RoomAddressText.Text = ownedServer is not null
            ? LocalNetworks.PreferredInviteAddress().Address
            : hostAddress;

        Loaded += OnLoaded;
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
        SizeChanged += (_, _) => RelayoutTiles();
        Closed += (_, _) => Shutdown();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_leaving)
        {
            return; // saída já confirmada (botão "Sair", item da bandeja)
        }

        switch (AskCloseChoice())
        {
            case CloseChoice.Cancel:
                e.Cancel = true;
                break;

            case CloseChoice.Background:
                e.Cancel = true;
                EnterBackground();
                break;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        SetShareEnabled(false);
        _statsTimer.Tick += OnStatsTick;
        _statsTimer.Start();

        RestorePreferences();
        try
        {
            _audioMixer.Start();
        }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Diagnose($"Saída de áudio indisponível. {ex.Message}");
            ShowToast("Não consegui abrir a saída de som. Você pode entrar e compartilhar sem ouvir a sala.", "");
        }

        // Põe os frames na tela no ritmo do monitor (ver OnCompositionRendering).
        CompositionTarget.Rendering += OnCompositionRendering;

        _capture.GpuConversionUnavailable += reason => Dispatcher.BeginInvoke(() =>
        {
            Diagnose($"Conversão na GPU falhou. {reason}");
            StatusText.Text = "Conversão de vídeo na placa indisponível. Usando o processador.";
        });
        _capture.Failed += reason =>
        {
            var id = Volatile.Read(ref _captureId);
            Dispatcher.BeginInvoke(() =>
            {
                if (id == _captureId) FailSharing($"Erro na captura da tela. {reason}");
            });
        };
        _audioCapture.Notice += message => Dispatcher.BeginInvoke(() => StatusText.Text = message);

        _camera.FrameCaptured += OnCameraFrame;
        _camera.Failed += message => Dispatcher.BeginInvoke(() =>
        {
            StopCamera();
            StatusText.Text = $"A câmera parou: {message}";
        });

        WireClientEvents(_client);

        if (_ownedServer is not null)
        {
            _ownedServer.Log += line => Dispatcher.BeginInvoke(() => StatusText.Text = line);
        }

        StatusText.Text = "Conectando na sala...";
        string? rejection;
        try
        {
            rejection = await ConnectAskingPasswordAsync();
        }
        catch (Exception ex)
        {
            if (_shuttingDown) return;
            Diagnose($"Entrada falhou. {ex.Message}");
            StatusText.Text = $"Não consegui conectar em {_hostAddress}: {ex.Message}";
            return;
        }

        if (_shuttingDown) return;
        if (rejection is not null)
        {
            StatusText.Text = rejection;
            return;
        }

        UpdateParticipantsLabel();
        if (_ownedServer is not null)
        {
            ConnectionInfoText.Text = "Você é o anfitrião · a sala aparece sozinha pra quem estiver nas suas redes";
        }
        else
        {
            ConnectionInfoText.Text = "Conectado na sala.";
        }
        StatusText.Text = "Conectado.";
        InitializeExtras();

        _settings.LastRoomAddress = _hostAddress;
        _settings.LastRoomHost = _ownedServer is not null ? "sua sala" : _roomLabel;
        _settings.Save();

        Diagnose("Controle e mídia conectados.");
        SetShareEnabled(true);
        _bestEncoder = await FfmpegLocator.DetectBestVideoEncoderAsync(_ffmpegPath);
        if (_shuttingDown) return;
        if (!_isSharing && ShareButton.IsEnabled && !_reconnecting)
            StatusText.Text = $"Conectado. Encoder de vídeo: {(PreferCpu ? "libx264" : _bestEncoder)}.";
        CameraButton.IsEnabled = true;
    }

    /// <summary>Liga os eventos da conexão. Fica separado porque a reconexão cria um cliente
    /// novo do zero e precisa ligar tudo de novo nele.</summary>
    private void WireClientEvents(RoomClient client)
    {
        client.StreamStarted += info => Dispatcher.BeginInvoke(() => OnRemoteStreamStarted(info));
        client.StreamStopped += (id, kind) => Dispatcher.BeginInvoke(() => RemoveTile(TileKey(id, kind)));
        client.ParticipantJoined += p => Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = $"{p.Nickname} entrou na sala.";
            NotifyEvent($"{p.Nickname} entrou na sala.", "");
            UpdateParticipantsLabel();
        });
        client.ParticipantLeft += _ => Dispatcher.BeginInvoke(UpdateParticipantsLabel);
        client.Disconnected += reason => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(client, _client) || _shuttingDown)
                return;
            StatusText.Text = reason;
            StartReconnecting(reason);
        });
        client.ViewerCongested += (nickname, isMe) => Dispatcher.BeginInvoke(() =>
        {
            if (isMe)
            {
                // O aviso mais importante é este: sem ele a pessoa acha que o app trava.
                StatusText.Text = "⚠ A sua conexão não está acompanhando o que estão transmitindo. " +
                                  "A imagem vai congelar de vez em quando — peça pra quem está compartilhando " +
                                  "baixar a qualidade para 720p.";
            }
            else if (_isSharing)
            {
                StatusText.Text = $"⚠ {nickname} não está conseguindo acompanhar a sua transmissão. " +
                                  "A imagem dele vai congelar de vez em quando — considere trocar a qualidade para 720p.";
            }
        });
        client.VideoChunkReceived += OnRemoteVideoChunk;
        WireRoomFeatureEvents(client);
        client.AudioChunkReceived += OnRemoteAudioChunk;
    }

    /// <summary>
    /// Um clique no X derrubava a sua transmissão sem perguntar nada. Agora pergunta.
    /// </summary>
    private bool ConfirmLeavingWhileSharing()
    {
        if (!_isSharing)
        {
            return true;
        }

        var answer = MessageBox.Show(
            "Você está compartilhando a sua tela agora. Sair vai interromper a transmissão pra todo mundo. Sair mesmo assim?",
            "Sair da sala",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        return answer == MessageBoxResult.Yes;
    }

    // ---------------------------------------------------------------- reconexão

    /// <summary>
    /// Cai a internet por 2 segundos e antes disso a sala inteira estava perdida: as telas
    /// congelavam e a única saída era fechar e abrir o app. Agora tenta voltar sozinho.
    /// </summary>
    private void StartReconnecting(string reason)
    {
        if (_reconnecting || _shuttingDown)
        {
            return;
        }

        _reconnecting = true;
        Diagnose(reason);
        _reconnectCts = new CancellationTokenSource();
        _ = ReconnectLoopAsync(reason, _reconnectCts.Token);
    }

    private async Task ReconnectLoopAsync(string reason, CancellationToken token)
    {
        var attempt = 0;

        while (!token.IsCancellationRequested)
        {
            attempt++;
            ReconnectBanner.Visibility = Visibility.Visible;
            ReconnectBannerText.Text = $"{reason} Reconectando... (tentativa {attempt})";

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var client = new RoomClient();
            WireClientEvents(client);

            // As telas antigas são de uma conexão que morreu — os ids de participante mudam a cada
            // conexão, então elas nunca mais receberiam vídeo. O ConnectAsync avisa de novo quem
            // está compartilhando e elas são recriadas.
            ClearRemoteTiles();

            string? rejection;
            try
            {
                rejection = await client.ConnectAsync(
                    _hostAddress, MainWindow.ControlPort, MainWindow.MediaPort, _nickname, _password, token);
            }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidDataException
                or TimeoutException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
            {
                client.Disconnect();
                if (token.IsCancellationRequested) return;
                reason = ex.Message;
                Diagnose($"Reconexão falhou. {reason}");
                continue;
            }

            if (rejection is not null || token.IsCancellationRequested)
            {
                client.Disconnect();
                continue;
            }

            _client.Disconnect();
            _client = client;

            if (_isSharing && _myStreamInfo is not null)
            {
                await _client.AnnounceStreamStartedAsync(_myStreamInfo);
            }

            if (_cameraActive && _myCameraInfo is not null)
            {
                await _client.AnnounceStreamStartedAsync(_myCameraInfo);
            }

            if (client.HasEnded || token.IsCancellationRequested) continue;
            _sentAtStart = 0;
            _loggedSend = false;
            ReconnectBanner.Visibility = Visibility.Collapsed;
            Diagnose("Reconectado.");
            StatusText.Text = "Reconectado.";
            OnRoomFeaturesChanged();
            UpdateParticipantsLabel();
            _reconnecting = false;
            return;
        }
    }

    private void ClearRemoteTiles()
    {
        foreach (var key in _tiles.Keys.Where(key => key >= 0).ToList())
        {
            RemoveTile(key);
        }
    }

    private List<AudioAppInfo> _audioApps = new();

    private void OnAudioModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AudioAppCombo is null)
        {
            return; // ainda carregando o XAML
        }

        var isSingleApp = AudioModeCombo.SelectedIndex == 3;
        AudioAppCombo.Visibility = isSingleApp ? Visibility.Visible : Visibility.Collapsed;

        if (isSingleApp)
        {
            RefreshAudioApps();
        }
    }

    private void RefreshAudioApps()
    {
        var previous = AudioAppCombo.SelectedItem as string;

        _audioApps = AudioDeviceHelper.GetAppsWithAudio().ToList();
        AudioAppCombo.Items.Clear();
        foreach (var app in _audioApps)
        {
            AudioAppCombo.Items.Add(app.Name);
        }

        if (AudioAppCombo.Items.Count == 0)
        {
            StatusText.Text = "Nenhum app com áudio ativo no momento — abra o jogo/vídeo e escolha de novo.";
            return;
        }

        var index = previous is null ? 0 : Math.Max(0, AudioAppCombo.Items.IndexOf(previous));
        AudioAppCombo.SelectedIndex = index;
    }

    private AudioShareMode SelectedAudioMode => AudioModeCombo.SelectedIndex switch
    {
        1 => AudioShareMode.SystemExceptSelf,
        2 => AudioShareMode.SystemExceptDiscord,
        3 => AudioShareMode.SingleApp,
        4 => AudioShareMode.None,
        _ => AudioShareMode.SystemExceptSelfAndDiscord,
    };

    // ---------------------------------------------------------------- compartilhar minha tela

    private static void Diagnose(string message)
    {
        try
        {
            var file = new FileInfo(Path.Combine(Path.GetTempPath(), "mgrscreen_diagnostico.log"));
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\n";
            if (file.Exists && file.Length > 256 * 1024)
                File.WriteAllText(file.FullName, line);
            else
                File.AppendAllText(file.FullName, line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void SetShareEnabled(bool enabled)
    {
        ShareButton.IsEnabled = ShareAgainButton.IsEnabled = ShareRegionButton.IsEnabled = enabled;
    }

    private void FailSharing(string message)
    {
        StopSharing();
        Diagnose(message);
        StatusText.Text = message;
        ShowToast(message, "");
    }

    private async void OnShareClick(object sender, RoutedEventArgs e)
    {
        _capture.CropRegion = null;
        StatusText.Text = "Escolha o monitor/janela na janela do Windows que vai abrir...";
        await StartCaptureAsync(() => _capture.StartAsync(new WindowInteropHelper(this).Handle));
    }

    /// <summary>Compartilha direto o mesmo monitor da última vez, sem abrir o seletor.</summary>
    private async void OnShareAgainClick(object sender, RoutedEventArgs e)
    {
        _capture.CropRegion = null;
        var monitor = _settings.LastMonitorDeviceName;
        StatusText.Text = "Compartilhando o mesmo monitor da última vez...";

        await StartCaptureAsync(() => _capture.StartForMonitorAsync(monitor));
    }

    private async Task<bool> StartCaptureAsync(Func<Task<bool>> start)
    {
        SetShareEnabled(false);
        var id = Interlocked.Increment(ref _captureId);

        try
        {
            _capture.TargetFps = QualityCombo.SelectedIndex is 1 or 2 ? 60 : 30;
            _capture.MaxOutputHeight = SelectedMaxHeight;
            _capture.UseCpuConversion = PreferCpu;
            _capture.FrameCaptured += OnLocalFrameCaptured;
            _waitingForFirstFrame = true;

            var started = await start();
            if (_shuttingDown || id != _captureId)
            {
                if (_shuttingDown) _capture.Stop();
                return false;
            }
            if (!started)
            {
                _capture.FrameCaptured -= OnLocalFrameCaptured;
                _waitingForFirstFrame = false;
                StatusText.Text = "Nenhuma tela selecionada.";
                SetShareEnabled(true);
                UpdateShareAgainButton();
                return false;
            }

            // Só dá pra oferecer "de novo" quando foi um monitor identificável.
            _settings.LastMonitorDeviceName = _compatibilityCapture is null ? _capture.LastMonitorDeviceName ?? "" : "";
            _settings.AudioModeIndex = AudioModeCombo.SelectedIndex;
            _settings.Save();

            if (!_isSharing)
            {
                _waitingSince = Environment.TickCount64;
                StatusText.Text = "Aguardando a primeira imagem do Windows...";
                Diagnose(_compatibilityCapture is null ? $"Captura do Windows iniciada. Conversão na CPU = {PreferCpu}."
                    : "Captura em modo compatível iniciada.");
            }
            return true;
        }
        catch (Exception ex)
        {
            if (!_shuttingDown && id == _captureId)
                FailSharing($"Erro ao iniciar captura. {ex.Message}");
            return false;
        }
    }

    private void OnLocalFrameCaptured(CapturedFrame frame)
    {
        Volatile.Write(ref _lastCaptureTick, Environment.TickCount64);

        // A captura normalmente já entrega NV12 reduzido na GPU; o tamanho original vem à parte.
        var sourceWidth = frame.SourceWidth > 0 ? frame.SourceWidth : frame.Width;
        var sourceHeight = frame.SourceHeight > 0 ? frame.SourceHeight : frame.Height;
        var width = frame.Width;
        var height = frame.Height;
        var format = frame.Format;

        // Logo depois de trocar a qualidade ainda pode chegar um frame convertido no tamanho
        // antigo. Ele não serve pro encoder novo, e não é motivo pra reiniciar de novo.
        if (format == FramePixelFormat.Nv12 &&
            SessionSettings.ScaleToHeight(sourceWidth, sourceHeight, _capture.MaxOutputHeight) != (width, height))
        {
            return;
        }

        if (_waitingForFirstFrame)
        {
            _waitingForFirstFrame = false;
            // O Windows pode não enviar outro quadro até a imagem mudar. A captura reutiliza
            // este buffer, então a primeira imagem precisa sobreviver à troca para a UI.
            var id = Volatile.Read(ref _captureId);
            var first = frame.Data.ToArray();
            Dispatcher.BeginInvoke(() =>
            {
                if (_shuttingDown || id != _captureId) return;
                _waitingSince = null;
                BeginStreaming(width, height, format, sourceWidth, sourceHeight, first);
            });
            return;
        }

        var encoder = _encoder;
        if (encoder is not null)
        {
            // A resolução da tela pode mudar no meio da transmissão — é literalmente o que
            // acontece quando um jogo entra em tela cheia e troca o modo de vídeo. O ffmpeg foi
            // iniciado com `-s LARGURAxALTURA` fixo, então continuar enviando frames de outro
            // tamanho produz um stream desalinhado: quem assiste vê tela preta/lixo, enquanto o
            // preview local de quem compartilha continua perfeito (ele usa o tamanho do frame).
            // A flag evita enfileirar um reinício por frame até o primeiro ser processado.
            if (width != encoder.InputWidth || height != encoder.InputHeight || format != encoder.InputFormat)
            {
                if (Interlocked.Exchange(ref _screenRestartPending, 1) == 0)
                {
                    var first = frame.Data.ToArray();
                    Dispatcher.BeginInvoke(() =>
                    {
                        Interlocked.Exchange(ref _screenRestartPending, 0);
                        if (_encoder == encoder)
                            RestartStreamingForNewSize(width, height, format, sourceWidth, sourceHeight, first);
                    });
                }
                return;
            }

            encoder.SubmitFrame(frame.Data);
        }

        // Uma vez por segundo, checa se a captura está vindo totalmente preta. É o sintoma
        // clássico de jogo em tela cheia EXCLUSIVA: o WGC entrega frames, mas pretos — e aí
        // quem assiste vê tela preta sem nenhuma pista do motivo.
        var now = Environment.TickCount64;
        if (_isSharing && now - _lastBlackCheckTick >= 1000)
        {
            _lastBlackCheckTick = now;
            _lastCapturedFrameWasBlack = IsMostlyBlack(frame.Data, width, height, format);
        }

        if (!_backgroundMode && _tiles.TryGetValue(LocalTileId, out var tile) && tile.Watching)
        {
            PushFrameToTile(tile, frame.Data, width, height, format);
        }
    }

    /// <summary>Amostra ~400 pixels espalhados em vez de varrer o frame inteiro.</summary>
    private static bool IsMostlyBlack(byte[] data, int width, int height, FramePixelFormat format)
    {
        const int samples = 400;

        if (format != FramePixelFormat.Bgra)
        {
            // Só o plano Y (brilho). Preto em faixa limitada é 16; 28 dá a mesma folga do BGRA.
            var luma = width * height;
            var lumaStep = Math.Max(1, luma / samples);
            for (var i = 0; i < luma; i += lumaStep)
            {
                if (data[i] > 28)
                {
                    return false;
                }
            }

            return true;
        }

        var step = Math.Max(4, data.Length / samples / 4 * 4);

        for (var i = 0; i + 2 < data.Length; i += step)
        {
            if (data[i] > 12 || data[i + 1] > 12 || data[i + 2] > 12)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Altura máxima do preset escolhido (UI thread).
    /// 0 = 1080p30 · 1 = 1080p60 · 2 = 720p60 · 3 = 720p30</summary>
    private int SelectedMaxHeight => QualityCombo.SelectedIndex >= 2 ? 720 : 1080;

    /// <param name="width">Tamanho dos frames que a captura entrega ao encoder.</param>
    /// <param name="sourceWidth">Tamanho original da tela/janela capturada.</param>
    private void BeginStreaming(int width, int height, FramePixelFormat format, int sourceWidth, int sourceHeight,
        byte[]? first = null)
    {
        _captureWidth = sourceWidth;
        _captureHeight = sourceHeight;
        _encodeWidth = width;
        _encodeHeight = height;
        _encodeFormat = format;

        var quality = QualityCombo.SelectedIndex;
        var fps = quality is 1 or 2 ? 60 : 30;
        var bitrate = quality switch
        {
            1 => 12_000, // 1080p60
            2 => 6_000,  // 720p60 — metade dos pixels do 1080p, então rende bem com menos banda
            3 => 4_000,  // 720p30
            _ => 8_000,  // 1080p30
        };

        // NV12 já chega no tamanho final (reduzido na GPU). Só o caminho BGRA, usado quando a
        // conversão na GPU não está disponível, ainda deixa a redução pro ffmpeg.
        var (outWidth, outHeight) = format == FramePixelFormat.Bgra
            ? SessionSettings.ScaleToHeight(width, height, SelectedMaxHeight)
            : (width, height);

        var settings = new SessionSettings
        {
            Width = width,
            Height = height,
            InputFormat = format,
            OutputWidth = outWidth,
            OutputHeight = outHeight,
            Fps = fps,
            VideoBitrateKbps = bitrate,
            VideoEncoder = _encoderFallbackUsed || PreferCpu || _compatibilityCapture is not null ? "libx264" : _bestEncoder,
        };

        var encoder = new FfmpegEncoder(settings, _ffmpegPath);
        encoder.FfmpegLogLine += line => Dispatcher.BeginInvoke(() =>
        {
            if (_encoder != encoder) return;
            Diagnose($"FFmpeg {line}");
            StatusText.Text = $"[ffmpeg] {line}";
        });
        encoder.Exited += code => Dispatcher.BeginInvoke(() =>
        {
            if (_encoder == encoder) OnEncoderFailed(encoder, $"encerrou com código {code}");
        });
        try
        {
            encoder.StartToStream();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            encoder.Dispose();
            FailSharing($"Não consegui iniciar o FFmpeg. {ex.Message}");
            return;
        }

        Diagnose($"Entrada {width}x{height} {format}. Iniciando {settings.VideoEncoder}.");
        var hasAudio = _isSharing ? _myStreamInfo?.HasAudio == true : StartAudioCapture();

        _myStreamInfo = new StreamInfo
        {
            Generation = System.Diagnostics.Stopwatch.GetTimestamp(),
            Width = outWidth,
            Height = outHeight,
            Fps = fps,
            HasAudio = hasAudio,
            AudioSampleRate = _audioCapture.SampleRate,
            AudioChannels = _audioCapture.Channels,
        };

        var screenInfo = _myStreamInfo;
        encoder.EncodedChunkReady += (frame, pts) =>
        {
            if (_encoder != encoder) return;
            _client.SendVideoChunk(frame, pts, screenInfo);
            RecordLocalChunk(frame);
        };
        _ = _client.AnnounceStreamStartedAsync(_myStreamInfo);

        _isSharing = true;
        _blackFrameSeconds = 0;
        _lastCapturedFrameWasBlack = false;
        _lastOutputTick = Environment.TickCount64;
        _lastFramesEncoded = 0;
        _sentAtStart = _client.ScreenFramesSent;
        _loggedSend = false;
        ShareButton.Visibility = Visibility.Collapsed;
        ShareAgainButton.Visibility = Visibility.Collapsed;
        StopShareButton.Visibility = Visibility.Visible;
        StopShareButton.IsEnabled = true;

        if (!_tiles.ContainsKey(LocalTileId))
        {
            AddTile(LocalTileId, LocalTileId, StreamKind.Screen, $"{_nickname} (você)", width, height, info: null);
        }

        Diagnose($"Transmissão {outWidth}x{outHeight} {fps} fps, áudio = {hasAudio}.");
        _encoder = encoder;
        if (first is not null)
        {
            encoder.SubmitFrame(first);
            _lastCapturedFrameWasBlack = IsMostlyBlack(first, width, height, format);
            if (!_backgroundMode && _tiles.TryGetValue(LocalTileId, out var tile))
                PushFrameToTile(tile, first, width, height, format);
        }
        UpdateParticipantsLabel();
        StatusText.Text = outWidth == sourceWidth && outHeight == sourceHeight
            ? $"Compartilhando {sourceWidth}x{sourceHeight} a {fps} fps."
            : $"Compartilhando {sourceWidth}x{sourceHeight} reduzido para {outWidth}x{outHeight} a {fps} fps.";
    }

    /// <summary>Reinicia o encoder com o preset escolhido agora, sem parar a captura.</summary>
    private void RestartStreamingWithCurrentQuality()
    {
        if (!_isSharing || _captureWidth == 0)
        {
            return;
        }

        StatusText.Text = "Trocando a qualidade da transmissão...";

        // A captura lê os dois a cada frame, então mudar aqui vale imediatamente.
        _capture.TargetFps = QualityCombo.SelectedIndex is 1 or 2 ? 60 : 30;
        _capture.MaxOutputHeight = SelectedMaxHeight;

        var first = _encoder?.CopyLatestFrame();
        _encoder?.Stop();
        _encoder = null;

        RemoveTile(LocalTileId);

        if (_encodeFormat == FramePixelFormat.Bgra)
        {
            BeginStreaming(_captureWidth, _captureHeight, _encodeFormat, _captureWidth, _captureHeight, first);
        }
        else
        {
            // O tamanho que a captura vai passar a entregar com o novo teto de altura.
            var (width, height) = SessionSettings.ScaleToHeight(_captureWidth, _captureHeight, SelectedMaxHeight);
            BeginStreaming(width, height, _encodeFormat, _captureWidth, _captureHeight,
                width == _encodeWidth && height == _encodeHeight ? first : null);
        }
    }

    private void RestartStreamingForNewSize(int width, int height, FramePixelFormat format, int sourceWidth, int sourceHeight, byte[] first)
    {
        if (!_isSharing)
        {
            return;
        }

        StatusText.Text = $"A resolução mudou para {sourceWidth}x{sourceHeight}, reiniciando a transmissão...";

        _encoder?.Stop();
        _encoder = null;

        RemoveTile(LocalTileId);
        BeginStreaming(width, height, format, sourceWidth, sourceHeight, first);
    }

    private void OnEncoderFailed(FfmpegEncoder encoder, string reason)
    {
        if (!_isSharing || encoder != _encoder)
        {
            return;
        }

        var message = $"O encoder {encoder.VideoEncoder} {reason}.";
        var first = encoder.CopyLatestFrame();
        _encoder = null;
        encoder.Stop(abort: true);
        if (encoder.VideoEncoder != "libx264")
        {
            _encoderFallbackUsed = true;
            Diagnose(message);
            ShowToast($"{message} Tentando pelo processador.", "");
            BeginStreaming(_encodeWidth, _encodeHeight, _encodeFormat, _captureWidth, _captureHeight, first);
            return;
        }

        FailSharing($"{message} Transmissão interrompida. Consulte %TEMP%\\mgrscreen_diagnostico.log.");
    }

    private bool StartAudioCapture()
    {
        var mode = SelectedAudioMode;
        if (mode == AudioShareMode.None)
        {
            return false;
        }

        uint? targetPid = null;
        if (mode == AudioShareMode.SingleApp)
        {
            var index = AudioAppCombo.SelectedIndex;
            if (index < 0 || index >= _audioApps.Count)
            {
                StatusText.Text = "Escolha qual app terá o áudio compartilhado.";
                return false;
            }
            targetPid = _audioApps[index].ProcessId;
        }

        try
        {
            _audioCapture.AudioCaptured += OnLocalAudioCaptured;
            _audioCapture.Start(mode, targetPid);

            AudioModeCombo.IsEnabled = false;
            AudioAppCombo.IsEnabled = false;
            return true;
        }
        catch (Exception ex)
        {
            Diagnose($"Falha ao iniciar áudio. {ex.Message}");
            StatusText.Text = $"Áudio não pôde ser capturado: {ex.Message}";
            return false;
        }
    }

    private readonly object _audioClockLock = new();
    private long _audioClockGeneration;
    private long _nextAudioPts;

    private void OnLocalAudioCaptured(byte[] pcm16)
    {
        var info = _myStreamInfo;
        if (info is not { HasAudio: true } || info.AudioSampleRate <= 0 || info.AudioChannels <= 0)
            return;

        var nowUs = (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
            (1_000_000d / System.Diagnostics.Stopwatch.Frequency));
        var durationUs = pcm16.Length * 1_000_000L / (info.AudioSampleRate * info.AudioChannels * 2);
        lock (_audioClockLock)
        {
            var estimate = Math.Max(0, nowUs - durationUs);
            if (_audioClockGeneration != info.Generation || Math.Abs(_nextAudioPts - estimate) > 100_000)
            {
                _audioClockGeneration = info.Generation;
                _nextAudioPts = estimate;
            }
            _client.SendAudioChunk(pcm16, _nextAudioPts, info);
            _nextAudioPts += durationUs;
        }
    }

    private void OnStopShareClick(object sender, RoutedEventArgs e) => StopSharing();

    private void StopSharing()
    {
        var wasSharing = _isSharing;
        if (wasSharing)
            Diagnose($"Fim da transmissão. Quadros de tela escritos no TCP nesta conexão = {_client.ScreenFramesSent - _sentAtStart}.");
        _isSharing = false;
        _waitingForFirstFrame = false;
        _waitingSince = null;
        _myStreamInfo = null;
        _capture.FrameCaptured -= OnLocalFrameCaptured;
        _capture.Stop();
        if (_compatibilityCapture is not null)
            QualityCombo.SelectedIndex = _settings.QualityIndex;
        lock (_compatibilityLock)
        {
            _compatibilityCapture?.Cancel();
            _compatibilityCapture?.Dispose();
            _compatibilityCapture = null;
        }
        QualityCombo.IsEnabled = true;
        Interlocked.Increment(ref _captureId);

        _audioCapture.AudioCaptured -= OnLocalAudioCaptured;
        _audioCapture.Stop();
        AudioModeCombo.IsEnabled = true;
        AudioAppCombo.IsEnabled = true;

        _encoder?.Stop();
        _encoder = null;

        if (wasSharing)
            _ = _client.AnnounceStreamStoppedAsync();

        RemoveTile(LocalTileId);

        ShareButton.Visibility = Visibility.Visible;
        SetShareEnabled(true);
        StopShareButton.Visibility = Visibility.Collapsed;
        UpdateShareAgainButton();
        UpdateParticipantsLabel();
        ConnectionInfoText.Text = "";
        StatusText.Text = "Você parou de compartilhar.";
    }

    // ---------------------------------------------------------------- minha câmera

    private async void OnCameraClick(object sender, RoutedEventArgs e)
    {
        if (_cameraActive)
        {
            StopCamera();
            StatusText.Text = "Câmera desligada.";
            return;
        }

        CameraButton.IsEnabled = false;
        try
        {
            var cameras = await CameraCaptureService.ListCamerasAsync();

            switch (cameras.Count)
            {
                case 0:
                    StatusText.Text = "Nenhuma câmera encontrada neste computador.";
                    break;
                case 1:
                    await StartCameraAsync(cameras[0]);
                    break;
                default:
                    ShowCameraPicker(cameras);
                    break;
            }
        }
        finally
        {
            CameraButton.IsEnabled = true;
        }
    }

    /// <summary>Lista as câmeras pra escolher, com a última usada no topo.</summary>
    private void ShowCameraPicker(IReadOnlyList<CameraInfo> cameras)
    {
        CameraPickerList.Children.Clear();

        foreach (var camera in cameras.OrderByDescending(c => c.Id == _settings.LastCameraId))
        {
            var button = new Button
            {
                Content = camera.Name,
                Style = (Style)FindResource("SecondaryButtonStyle"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 6),
            };
            button.Click += async (_, _) =>
            {
                CameraPickerPopup.IsOpen = false;
                await StartCameraAsync(camera);
            };
            CameraPickerList.Children.Add(button);
        }

        CameraPickerPopup.IsOpen = true;
    }

    private async Task StartCameraAsync(CameraInfo camera)
    {
        CameraButton.IsEnabled = false;
        StatusText.Text = $"Ligando {camera.Name}...";

        // Marcado ANTES de ligar: o primeiro frame pode chegar antes do StartAsync terminar, e é
        // ele que dispara a criação do encoder.
        _cameraActive = true;
        _cameraWaitingForFirstFrame = true;

        try
        {
            await _camera.StartAsync(camera.Id);

            _settings.LastCameraId = camera.Id;
            _settings.Save();

            CameraButton.Content = "Desligar câmera";
            StatusText.Text = _camera.IsSharedReadOnly
                ? "Câmera ligada. Ela já estava aberta em outro programa (Discord?), então fica na resolução que ele escolheu."
                : "Câmera ligada.";
        }
        catch (UnauthorizedAccessException)
        {
            StopCamera();
            StatusText.Text = "O Windows bloqueou a câmera. Libere em Configurações → Privacidade e segurança → "
                            + "Câmera → \"Permitir que aplicativos da área de trabalho acessem a câmera\".";
        }
        catch (Exception ex)
        {
            StopCamera();
            StatusText.Text = $"Não consegui ligar a câmera: {ex.Message}";
        }
        finally
        {
            CameraButton.IsEnabled = true;
        }
    }

    /// <summary>Frame da câmera (chega numa thread do Windows).</summary>
    private void OnCameraFrame(CapturedFrame frame)
    {
        if (!_cameraActive)
        {
            return;
        }

        if (_cameraWaitingForFirstFrame)
        {
            _cameraWaitingForFirstFrame = false;
            Dispatcher.BeginInvoke(() => BeginCameraStreaming(frame.Width, frame.Height));
        }

        var encoder = _cameraEncoder;
        if (encoder is not null)
        {
            // Resolução mudou (outro app que controla a câmera trocou o formato, por exemplo): o
            // encoder foi aberto com tamanho fixo, então precisa recomeçar. A flag evita enfileirar
            // um reinício por frame até o primeiro ser processado.
            if (frame.Width != encoder.InputWidth || frame.Height != encoder.InputHeight)
            {
                if (Interlocked.Exchange(ref _cameraRestartPending, 1) == 0)
                {
                    Dispatcher.BeginInvoke(() => RestartCameraStreaming(frame.Width, frame.Height));
                }
                return;
            }

            encoder.SubmitFrame(frame.Data);
        }

        if (!_backgroundMode && _tiles.TryGetValue(LocalCameraTileId, out var tile) && tile.Watching)
        {
            PushFrameToTile(tile, frame.Data, frame.Width, frame.Height, frame.Format);
        }
    }

    private void BeginCameraStreaming(int width, int height)
    {
        if (!_cameraActive)
        {
            return; // desligaram antes do primeiro frame ser processado
        }

        // Câmera não precisa da banda da tela: 720p é o teto, 30 fps, e bitrate bem menor — rosto
        // se mexe pouco e o H.264 comprime muito bem. É o que deixa sobrar banda pra tela.
        var (outWidth, outHeight) = SessionSettings.ScaleToHeight(width, height, 720);

        var settings = new SessionSettings
        {
            Width = width,
            Height = height,
            OutputWidth = outWidth,
            OutputHeight = outHeight,
            Fps = 30,
            VideoBitrateKbps = outHeight >= 720 ? 2_000 : 1_200,
            VideoEncoder = _cameraEncoderFallbackUsed || PreferCpu ? "libx264" : _bestEncoder,
        };

        _cameraWidth = width;
        _cameraHeight = height;

        _cameraEncoder = new FfmpegEncoder(settings, _ffmpegPath);
        _cameraEncoder.Exited += code => Dispatcher.BeginInvoke(() => OnCameraEncoderExited(code));
        _cameraEncoder.StartToStream();

        _myCameraInfo = new StreamInfo
        {
            Generation = System.Diagnostics.Stopwatch.GetTimestamp(),
            Kind = StreamKind.Camera,
            Width = outWidth,
            Height = outHeight,
            Fps = 30,
            HasAudio = false,
        };
        var cameraInfo = _myCameraInfo;
        _cameraEncoder.EncodedChunkReady += (frame, pts) => _client.SendVideoChunk(frame, pts, cameraInfo);
        _ = _client.AnnounceStreamStartedAsync(_myCameraInfo);

        if (!_tiles.ContainsKey(LocalCameraTileId))
        {
            AddTile(LocalCameraTileId, LocalCameraTileId, StreamKind.Camera, $"{_nickname} (você)", width, height, info: null);
        }
    }

    private void RestartCameraStreaming(int width, int height)
    {
        Interlocked.Exchange(ref _cameraRestartPending, 0);

        if (!_cameraActive)
        {
            return;
        }

        _cameraEncoder?.Stop();
        _cameraEncoder = null;
        RemoveTile(LocalCameraTileId);
        BeginCameraStreaming(width, height);
    }

    private void OnCameraEncoderExited(int exitCode)
    {
        if (!_cameraActive)
        {
            return;
        }

        // Mesmo raciocínio da tela: o encoder de hardware aparece na lista mas pode falhar de
        // verdade (driver, limite de sessões da placa). Tenta uma vez no processador.
        if (!_cameraEncoderFallbackUsed && _bestEncoder != "libx264")
        {
            _cameraEncoderFallbackUsed = true;
            StatusText.Text = $"O encoder {_bestEncoder} falhou na câmera (código {exitCode}). Tentando com libx264...";
            _cameraEncoder?.Stop();
            _cameraEncoder = null;
            BeginCameraStreaming(_cameraWidth, _cameraHeight);
            return;
        }

        StopCamera();
        StatusText.Text = $"O ffmpeg da câmera encerrou (código {exitCode}). Câmera desligada.";
    }

    private void StopCamera()
    {
        if (!_cameraActive)
        {
            return;
        }

        _cameraActive = false;
        _cameraWaitingForFirstFrame = false;

        _camera.Stop();

        _cameraEncoder?.Stop();
        _cameraEncoder = null;

        if (_myCameraInfo is not null)
        {
            _ = _client.AnnounceStreamStoppedAsync(StreamKind.Camera);
            _myCameraInfo = null;
        }

        RemoveTile(LocalCameraTileId);
        CameraButton.Content = "Ligar câmera";
    }

    // ---------------------------------------------------------------- streams dos outros

    private void OnRemoteStreamStarted(StreamInfo info)
    {
        var key = TileKey(info.ParticipantId, info.Kind);
        RemoveTile(key);

        var tile = AddTile(key, info.ParticipantId, info.Kind, info.Nickname, info.Width, info.Height, info: info);
        StartWatching(tile);
        if (_backgroundMode)
        {
            PauseVideo(tile); // em segundo plano ninguém está olhando: não decodifica
        }

        StatusText.Text = info.Kind == StreamKind.Camera
            ? $"{info.Nickname} ligou a câmera."
            : $"{info.Nickname} começou a compartilhar.";
        NotifyEvent(StatusText.Text, "");
        UpdateParticipantsLabel();
    }

    /// <summary>Cria (ou recria) o decoder e o áudio daquele participante.</summary>
    private void StartWatching(StreamTile tile)
    {
        if (tile.Info is null || tile.Decoder is not null)
        {
            tile.Watching = true;
            tile.UpdateToggleLabel();
            return;
        }

        var info = tile.Info;
        var decoder = new FfmpegDecoder(info.Width, info.Height, _ffmpegPath, useHardwareDecode: !PreferCpu);
        decoder.FrameDecoded += frame =>
        {
            if (ReferenceEquals(tile.Decoder, decoder))
                PushFrameToTile(tile, frame.Data, frame.Width, frame.Height, frame.Format);
        };
        decoder.Start();
        tile.Decoder = decoder;

        if (info.HasAudio && tile.Kind == StreamKind.Screen)
        {
            _audioMixer.AddParticipant(tile.ParticipantId, info.AudioSampleRate, info.AudioChannels);
            _audioMixer.SetVolume(tile.ParticipantId, tile.Volume);
            _audioMixer.SetMuted(tile.ParticipantId, tile.Muted);
        }

        tile.Watching = true;
        tile.Placeholder.Text = "Aguardando vídeo...";
        tile.Placeholder.Visibility = Visibility.Visible;
        tile.UpdateToggleLabel();
    }

    /// <summary>Para de decodificar e de tocar o áudio daquele participante — ele continua
    /// compartilhando normalmente pros outros, só que aqui não gastamos mais CPU com isso.</summary>
    private void StopWatching(StreamTile tile)
    {
        tile.Watching = false;
        tile.StopPlayback();

        // Só o tile da TELA tem áudio. Sem esta checagem, parar de assistir a câmera de alguém
        // tiraria do mixer o som da tela dessa mesma pessoa (o mixer é indexado pelo participante).
        if (tile.Kind == StreamKind.Screen)
        {
            _audioMixer.RemoveParticipant(tile.ParticipantId);
        }
        tile.ClearPicture();
        tile.Placeholder.Text = tile.IsLocal
            ? "Preview desligado (você continua compartilhando)."
            : $"Você parou de assistir {tile.Nickname}.";
        tile.Placeholder.Visibility = Visibility.Visible;
        tile.UpdateToggleLabel();
    }

    private void OnToggleWatchClick(StreamTile tile)
    {
        if (tile.Watching)
        {
            StopWatching(tile);
            StatusText.Text = tile.IsLocal
                ? "Preview local desligado."
                : $"Você parou de assistir {tile.Nickname}.";
        }
        else
        {
            StartWatching(tile);
            StatusText.Text = tile.IsLocal
                ? "Preview local ligado."
                : $"Voltando a assistir {tile.Nickname}...";
        }
    }

    private void OnRemoteVideoChunk(int participantId, StreamKind kind, byte[] chunk)
    {
        if (_tiles.TryGetValue(TileKey(participantId, kind), out var tile))
        {
            Interlocked.Add(ref tile.BytesReceived, chunk.Length);

            tile.Recorder?.Write(chunk);

            var decoder = tile.Decoder;
            if (tile.Watching && decoder is not null)
            {
                decoder.SubmitChunk(chunk);
            }
        }
    }

    private void OnRemoteAudioChunk(int participantId, byte[] pcm16)
    {
        if (_tiles.TryGetValue(TileKey(participantId, StreamKind.Screen), out var tile) && tile.Watching)
        {
            _audioMixer.Push(participantId, pcm16);
        }
    }

    private void OnToggleMuteClick(StreamTile tile)
    {
        tile.Muted = !tile.Muted;
        _audioMixer.SetMuted(tile.ParticipantId, tile.Muted);
        SaveTileAudioPreference(tile);

        tile.UpdateMuteLabel();
        StatusText.Text = tile.Muted
            ? $"Áudio de {tile.Nickname} silenciado (a imagem continua)."
            : $"Áudio de {tile.Nickname} reativado.";
    }

    // ---------------------------------------------------------------- preferências salvas

    /// <summary>Devolve a sala do jeito que a pessoa deixou da última vez.</summary>
    private void RestorePreferences()
    {
        MasterVolumeSlider.Value = Math.Clamp(_settings.MasterVolume, 0, 100);
        _audioMixer.MasterVolume = MasterVolumeSlider.Value / 100.0;

        if (_settings.QualityIndex >= 0 && _settings.QualityIndex < QualityCombo.Items.Count)
        {
            QualityCombo.SelectedIndex = _settings.QualityIndex;
        }

        if (_settings.AudioModeIndex >= 0 && _settings.AudioModeIndex < AudioModeCombo.Items.Count)
        {
            AudioModeCombo.SelectedIndex = _settings.AudioModeIndex;
        }

        QualityCombo.SelectionChanged += (_, _) =>
        {
            if (_compatibilityCapture is not null) return;
            _settings.QualityIndex = QualityCombo.SelectedIndex;
            _settings.Save();

            // Antes, trocar a qualidade no meio da transmissão não fazia nada até parar e começar
            // de novo — e o aviso de congestionamento manda justamente trocar pra 720p. Agora vale
            // na hora (o encoder reinicia, dá um engasgo de ~1 s e volta).
            if (_isSharing)
            {
                RestartStreamingWithCurrentQuality();
            }
        };

        UpdateShareAgainButton();
    }

    /// <summary>
    /// Mostra "Compartilhar de novo" quando dá pra saber exatamente qual monitor foi o último.
    /// Só vale pra monitor: janela não tem identificador estável entre execuções do app, e
    /// compartilhar a janela errada seria pior que abrir o seletor.
    /// </summary>
    private void UpdateShareAgainButton()
    {
        var saved = _settings.LastMonitorDeviceName;

        var stillConnected = !string.IsNullOrEmpty(saved)
                             && MonitorEnumerator.GetMonitors().Any(m => m.DeviceName == saved);

        ShareAgainButton.Visibility = stillConnected && !_isSharing ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- volume

    /// <summary>Abre o controle de volume daquela tela (botão direito em cima dela).</summary>
    private void OpenVolumePopup(StreamTile tile)
    {
        _volumePopupTile = tile;

        VolumePopupTitle.Text = $"Volume de {tile.Nickname}";
        VolumeSlider.Value = tile.Volume * 100;
        VolumeValueText.Text = $"{tile.Volume * 100:0}%";
        VolumePopupMuteButton.Content = tile.Muted ? "Ativar som" : "Silenciar";
        VolumePopup.IsOpen = true;
    }

    private void OnTileVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_volumePopupTile is null || VolumeValueText is null)
        {
            return;
        }

        var tile = _volumePopupTile;
        tile.Volume = e.NewValue / 100.0;
        VolumeValueText.Text = $"{e.NewValue:0}%";

        // Mexer no volume tira do mudo: é o que a pessoa quer dizer ao arrastar pra cima.
        if (tile.Muted && e.NewValue > 0)
        {
            tile.Muted = false;
            tile.UpdateMuteLabel();
            _audioMixer.SetMuted(tile.ParticipantId, false);
            VolumePopupMuteButton.Content = "Silenciar";
        }

        _audioMixer.SetVolume(tile.ParticipantId, tile.Volume);
        SaveTileAudioPreference(tile);
    }

    private void OnVolumePopupMuteClick(object sender, RoutedEventArgs e)
    {
        if (_volumePopupTile is null)
        {
            return;
        }

        OnToggleMuteClick(_volumePopupTile);
        VolumePopupMuteButton.Content = _volumePopupTile.Muted ? "Ativar som" : "Silenciar";
    }

    private void OnMasterVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MasterVolumeText is null)
        {
            return; // ainda carregando o XAML
        }

        MasterVolumeText.Text = $"{e.NewValue:0}%";
        _audioMixer.MasterVolume = e.NewValue / 100.0;

        _settings.MasterVolume = (int)e.NewValue;
        _settings.Save();
    }

    /// <summary>
    /// Guarda volume e mudo pelo NICKNAME, não pelo id do participante: o id muda toda vez que a
    /// pessoa reconecta, então guardar por id perderia a preferência no primeiro reconnect.
    /// </summary>
    private void SaveTileAudioPreference(StreamTile tile)
    {
        if (tile.IsLocal || tile.Kind == StreamKind.Camera)
        {
            return;
        }

        _settings.Volumes[tile.Nickname] = (int)Math.Round(tile.Volume * 100);
        _settings.MutedNicknames.Remove(tile.Nickname);

        if (tile.Muted)
        {
            _settings.MutedNicknames.Add(tile.Nickname);
        }

        _settings.Save();
    }

    private void ApplySavedAudioPreference(StreamTile tile)
    {
        if (tile.IsLocal || tile.Kind == StreamKind.Camera)
        {
            return;
        }

        if (_settings.Volumes.TryGetValue(tile.Nickname, out var saved))
        {
            tile.Volume = Math.Clamp(saved, 0, 200) / 100.0;
        }

        tile.Muted = _settings.MutedNicknames.Contains(tile.Nickname);
        tile.UpdateMuteLabel();
    }

    /// <summary>Lista os participantes com um pontinho verde em quem está compartilhando.</summary>
    private void UpdateParticipantsPanel()
    {
        ParticipantsPanel.Items.Clear();
        _speakingRings.Clear();

        foreach (var participant in _client.Participants)
        {
            var isSharing = _tiles.ContainsKey(TileKey(participant.Id, StreamKind.Screen))
                            || (participant.Id == _client.ParticipantId && _isSharing);
            var isMe = participant.Id == _client.ParticipantId;

            ParticipantsPanel.Items.Add(BuildParticipantChip(participant, isMe, isSharing));
        }
    }

    private void OnLeaveRoomClick(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLeavingWhileSharing())
        {
            return;
        }

        if (_ownedServer is not null && _client.Participants.Count > 1)
        {
            var answer = MessageBox.Show(
                "Você é o anfitrião: se sair, a sala fecha para todo mundo. Sair mesmo assim?",
                "Sair da sala",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
            {
                return;
            }
        }

        _leaving = true; // já confirmei aqui; o Closing não precisa perguntar de novo

        // Abre o menu ANTES de fechar esta janela: se fechasse primeiro, o WPF encerraria o app
        // por não haver mais nenhuma janela aberta.
        new MainWindow().Show();
        Close();
    }

    // ---------------------------------------------------------------- exibição

    /// <summary>Quantos frames um tile guarda esperando a vez de ir pra tela. Passou disso, o mais
    /// antigo é descartado: é a exibição que não está acompanhando.</summary>
    private const int MaxQueuedFrames = 4;

    /// <summary>
    /// Guarda uma cópia do frame na fila do tile (chamado da thread de captura ou do decoder).
    /// Quem põe na tela é <see cref="OnCompositionRendering"/>, no ritmo do monitor.
    ///
    /// Antes cada frame era desenhado assim que chegava e só existia um "pendente": dois frames
    /// que chegassem colados (acontece a toda hora com rede ou CPU oscilando) viravam um só na
    /// tela, e o movimento tremia mesmo com 60 fps chegando.
    /// </summary>
    private static void PushFrameToTile(StreamTile tile, byte[] data, int width, int height, FramePixelFormat format)
    {
        lock (tile.Sync)
        {
            if (!tile.Watching)
            {
                return;
            }

            var frame = tile.Frames.Count >= MaxQueuedFrames
                ? tile.Frames.Dequeue()
                : tile.Pool.Count > 0 ? tile.Pool.Pop() : new TileFrame();

            // O tile só conhece BGRA e YUV planar; o NV12 da captura local é separado em planos
            // aqui (são só os 2 planos de cor, em meia resolução).
            var stored = format == FramePixelFormat.Nv12 ? FramePixelFormat.Yuv420p : format;
            var size = FrameLayout.ByteCount(stored, width, height);
            if (frame.Data.Length != size)
            {
                frame.Data = new byte[size];
            }

            if (format == FramePixelFormat.Nv12)
            {
                var luma = width * height;
                var chroma = FrameLayout.ChromaWidth(width) * FrameLayout.ChromaHeight(height);
                Buffer.BlockCopy(data, 0, frame.Data, 0, luma);

                var interleaved = data.AsSpan(luma, chroma * 2);
                var u = frame.Data.AsSpan(luma, chroma);
                var v = frame.Data.AsSpan(luma + chroma, chroma);
                for (var i = 0; i < chroma; i++)
                {
                    u[i] = interleaved[2 * i];
                    v[i] = interleaved[(2 * i) + 1];
                }
            }
            else
            {
                Buffer.BlockCopy(data, 0, frame.Data, 0, size);
            }

            frame.Width = width;
            frame.Height = height;
            frame.Format = stored;
            tile.Frames.Enqueue(frame);
        }
    }

    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;

    /// <summary>
    /// Chamado pelo WPF uma vez por atualização do monitor. Cada tile mostra no máximo um frame
    /// por chamada, então a exibição fica presa ao vsync em vez de depender de quando o frame
    /// chegou.
    /// </summary>
    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        // O WPF às vezes dispara este evento mais de uma vez pro mesmo frame de tela.
        if (e is RenderingEventArgs rendering)
        {
            if (rendering.RenderingTime == _lastRenderingTime)
            {
                return;
            }

            _lastRenderingTime = rendering.RenderingTime;
        }

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var tile in _tiles.Values)
        {
            PresentDueFrame(tile, now);
        }
    }

    private void PresentDueFrame(StreamTile tile, long now)
    {
        TileFrame frame;

        lock (tile.Sync)
        {
            if (!tile.Watching || tile.Frames.Count == 0)
            {
                tile.BehindSinceTicks = 0;
                return;
            }

            // Espaçamento mínimo de 75% do intervalo do stream: num monitor de 144 Hz mostrando
            // 60 fps, impede que dois frames saiam em atualizações seguidas (7 ms) e o próximo
            // demore 20. Com a fila acumulando, aperta o passo pra alcançar.
            var spacing = tile.FrameSeconds * (tile.Frames.Count >= 3 ? 0.5 : 0.75);
            if (tile.LastPresentTicks != 0 &&
                System.Diagnostics.Stopwatch.GetElapsedTime(tile.LastPresentTicks, now).TotalSeconds < spacing)
            {
                return;
            }

            frame = tile.Frames.Dequeue();

            // Um frame sobrando na fila depois de mostrar outro é folga saudável: é ela que absorve
            // a oscilação de quando o frame chega em relação à atualização do monitor (sem folga,
            // um frame que chega 1 ms depois do vsync vira "repete um, pula outro"). Custa no
            // máximo um frame de atraso. Dois ou mais sobrando por meio segundo seguido já é
            // atraso de verdade, e aí um frame é pulado pra voltar pra perto do ao vivo.
            if (tile.Frames.Count < 2)
            {
                tile.BehindSinceTicks = 0;
            }
            else if (tile.BehindSinceTicks == 0)
            {
                tile.BehindSinceTicks = now;
            }
            else if (System.Diagnostics.Stopwatch.GetElapsedTime(tile.BehindSinceTicks, now).TotalSeconds > 0.5)
            {
                tile.Pool.Push(frame);
                frame = tile.Frames.Dequeue();
                tile.BehindSinceTicks = 0;
            }

            tile.LastPresentTicks = now;
        }

        try
        {
            DrawFrame(tile, frame);
        }
        finally
        {
            lock (tile.Sync)
            {
                tile.Pool.Push(frame);
            }
        }

        if (tile.Placeholder.Visibility == Visibility.Visible)
        {
            tile.Placeholder.Visibility = Visibility.Collapsed;
        }
    }

    private static void DrawFrame(StreamTile tile, TileFrame frame)
    {
        var width = frame.Width;
        var height = frame.Height;
        tile.SetPictureSize(width, height);

        if (frame.Format == FramePixelFormat.Bgra)
        {
            if (tile.Bitmap is null || tile.Bitmap.PixelWidth != width || tile.Bitmap.PixelHeight != height)
            {
                // A captura GDI não preenche o alfa. A imagem da tela é sempre opaca.
                tile.Bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
            }

            if (!ReferenceEquals(tile.Image.Source, tile.Bitmap))
            {
                tile.Image.Effect = null;
                tile.Image.Source = tile.Bitmap;
            }

            tile.Bitmap.WritePixels(new Int32Rect(0, 0, width, height), frame.Data, width * 4, 0);
        }
        else
        {
            var chromaWidth = FrameLayout.ChromaWidth(width);
            var chromaHeight = FrameLayout.ChromaHeight(height);

            if (tile.LumaPlane is null || tile.LumaPlane.PixelWidth != width || tile.LumaPlane.PixelHeight != height)
            {
                tile.LumaPlane = new WriteableBitmap(width, height, 96, 96, PixelFormats.Gray8, null);
                tile.UPlane = new WriteableBitmap(chromaWidth, chromaHeight, 96, 96, PixelFormats.Gray8, null);
                tile.VPlane = new WriteableBitmap(chromaWidth, chromaHeight, 96, 96, PixelFormats.Gray8, null);

                // Sem o shader (não compilou nesta máquina) a imagem aparece em preto e branco:
                // é só o plano Y. Melhor que tela preta.
                tile.YuvEffect = YuvEffect.IsAvailable
                    ? new YuvEffect { U = new ImageBrush(tile.UPlane), V = new ImageBrush(tile.VPlane) }
                    : null;
            }

            if (!ReferenceEquals(tile.Image.Source, tile.LumaPlane))
            {
                tile.Image.Source = tile.LumaPlane;
                tile.Image.Effect = tile.YuvEffect;
            }

            var luma = width * height;
            var chroma = chromaWidth * chromaHeight;
            tile.LumaPlane.WritePixels(new Int32Rect(0, 0, width, height), frame.Data, width, 0);
            tile.UPlane!.WritePixels(new Int32Rect(0, 0, chromaWidth, chromaHeight), frame.Data, chromaWidth, luma);
            tile.VPlane!.WritePixels(new Int32Rect(0, 0, chromaWidth, chromaHeight), frame.Data, chromaWidth, luma + chroma);
        }

        tile.FramesRendered++;
    }

    // ---------------------------------------------------------------- status

    private void OnStatsTick(object? sender, EventArgs e)
    {
        if (_ownedServer is not null)
        {
            // O anfitrião precisa VER isso: a sala inteira sai pela internet dele. É o motivo mais
            // comum de "o dono da sala perde fps" — o upload dele está no limite e ninguém sabe.
            var mbps = _ownedServer.TakeBytesRelayed() * 8 / 1_000_000.0;
            RelayUploadText.Text = mbps < 0.05
                ? ""
                : $"Saída da sala pela sua internet: {mbps:0.0} Mbps";
        }

        foreach (var tile in _tiles.Values)
        {
            var frames = Interlocked.Exchange(ref tile.FramesRendered, 0);
            var bytes = Interlocked.Exchange(ref tile.BytesReceived, 0);

            UpdateTileQuality(tile, frames, bytes);
            UpdateRecordingBadge(tile);

            if (tile.IsLocal)
            {
                tile.FpsText.Text = tile.Watching ? $"{frames} fps (preview)" : "";
                continue;
            }

            // Mostrar os KB/s recebidos separa "não está chegando nada pela rede" de "está
            // chegando mas não decodifica" — sem isso, os dois casos parecem só "tela preta".
            var kbps = bytes / 1024.0;
            tile.FpsText.Text = tile.Watching
                ? $"{frames} fps · {kbps:0} KB/s"
                : "não assistindo";

            if (tile.Watching && frames == 0 && bytes > 0)
            {
                tile.Placeholder.Text = "Recebendo dados, mas não consegui decodificar ainda...";
                tile.Placeholder.Visibility = Visibility.Visible;
            }
            else if (tile.Watching && bytes == 0)
            {
                tile.Placeholder.Text = $"{tile.Nickname} não está enviando vídeo no momento.";
                tile.Placeholder.Visibility = Visibility.Visible;
            }
        }

        if (_waitingSince is { } since && Environment.TickCount64 - since >= 8000)
        {
            FailSharing("A captura não entregou a primeira imagem. Tente o modo compatível nas opções de transmissão.");
        }

        if (_isSharing && _encoder is { } encoder)
        {
            var encoded = encoder.OutputFrames;
            var delta = encoded - _lastFramesEncoded;
            if (delta > 0)
            {
                if (_lastFramesEncoded == 0)
                    Diagnose($"Primeiros quadros H.264 produzidos. Total = {encoded}.");
                _lastOutputTick = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - _lastOutputTick >= 6000)
            {
                if (encoder.FramesSubmitted == 0)
                    FailSharing("A captura parou de entregar imagens. Tente o modo compatível nas opções de transmissão.");
                else
                    OnEncoderFailed(encoder, "ficou 6 segundos sem produzir vídeo");
                return;
            }
            _lastFramesEncoded = encoded;

            if (!_loggedSend && _client.ScreenFramesSent > _sentAtStart)
            {
                Diagnose("Vídeo escrito no canal de mídia TCP.");
                _loggedSend = true;
            }
            ConnectionInfoText.Text = $"Vídeo {delta} fps · {encoder.VideoEncoder}";

            CheckCaptureStall();

            _blackFrameSeconds = _lastCapturedFrameWasBlack ? _blackFrameSeconds + 1 : 0;
            if (_blackFrameSeconds == 3)
            {
                Diagnose("Captura preta por três segundos.");
                StatusText.Text = "⚠ A tela capturada está totalmente preta. Se você está num jogo, "
                                + "troque de \"tela cheia exclusiva\" para \"tela cheia sem bordas\" — "
                                + "o Windows não deixa capturar jogos em tela cheia exclusiva.";
            }
        }

        var peak = _audioCapture.PeakLevel;
        AudioLevelBar.Width = Math.Clamp(peak, 0, 1) * AudioLevelTrack.ActualWidth;
    }

    private void UpdateParticipantsLabel()
    {
        var count = _client.Participants.Count;
        var sharing = _tiles.Values.Count(t => !t.IsLocal && t.Kind == StreamKind.Screen) + (_isSharing ? 1 : 0);

        ParticipantsText.Text = sharing == 0
            ? $"PARTICIPANTES ({count})"
            : $"PARTICIPANTES ({count}) · {sharing} COMPARTILHANDO";

        UpdateParticipantsPanel();
    }

    private void OnCopyRoomInfoClick(object sender, RoutedEventArgs e)
    {
        var invite = "Entre na minha sala do MGRScreen!" + Environment.NewLine
                     + "Abra o app: a sala deve aparecer sozinha na lista. Se não aparecer, "
                     + "use o endereço da rede que você usa pra falar comigo:" + Environment.NewLine;

        if (_ownedServer is not null)
        {
            foreach (var (address, network) in LocalNetworks.AllInviteAddresses())
            {
                invite += $"  {network}: {address}" + Environment.NewLine;
            }
        }
        else
        {
            invite += $"  {_hostAddress}" + Environment.NewLine;
        }

        Clipboard.SetText(invite);
        ShowToast("Convite copiado. Cole pros seus amigos.", "");
    }

    /// <summary>Endereço que os outros usam pra entrar nesta sala.</summary>
    private string InviteAddress => _ownedServer is not null
        ? LocalNetworks.PreferredInviteAddress().Address
        : _hostAddress;

    private void OnCopyInviteLinkClick(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(InviteLink.Create(InviteAddress));
        ShowToast("Link copiado. Quem clicar nele abre o MGRScreen direto nesta sala.", "");
    }

    private void OnStreamOptionsClick(object sender, RoutedEventArgs e)
    {
        PopulateCompatibilityMonitors();
        StreamOptionsPopup.IsOpen = true;
    }


    private void Shutdown()
    {
        _shuttingDown = true;
        _statsTimer.Stop();
        CompositionTarget.Rendering -= OnCompositionRendering;
        StopSharing();

        foreach (var tile in _tiles.Values)
        {
            StopRecording(tile, announce: false);
            ClosePopOut(tile);
            tile.Dispose();
        }
        _tiles.Clear();
        ShutdownExtras();

        StopCamera();
        _camera.Dispose();
        _reconnectCts?.Cancel();
        _client.Disconnect();
        _capture.Dispose();
        _audioCapture.Dispose();
        _audioMixer.Dispose();
        _ownedServer?.Stop();
    }

    /// <summary>Um "quadradinho" da grade: a imagem, o decoder daquele participante e o áudio dele.</summary>
    private sealed partial class StreamTile : IDisposable
    {
        /// <summary>Chave no dicionário de tiles: (participante, tela/câmera). Ver TileKey.</summary>
        public int Key { get; init; }
        public StreamKind Kind { get; init; }

        /// <summary>Id real do participante, ou negativo pros previews locais.</summary>
        public int ParticipantId { get; init; }

        public bool IsLocal => ParticipantId < 0;
        public string Nickname { get; init; } = "";
        public required Border Root { get; init; }
        public required Image Image { get; init; }
        public required TextBlock Placeholder { get; init; }
        public required TextBlock FpsText { get; init; }
        public required Button ToggleButton { get; init; }
        public required Button MuteButton { get; init; }
        public required Button FullscreenButton { get; init; }
        public bool Muted;

        /// <summary>1 = volume original. Vai até 2 (200%).</summary>
        public double Volume = 1.0;

        public StreamInfo? Info { get; init; }

        public FfmpegDecoder? Decoder;

        /// <summary>Frames esperando a vez de ir pra tela, e os buffers livres pra reaproveitar.
        /// Os dois protegidos por <see cref="Sync"/>.</summary>
        public readonly Queue<TileFrame> Frames = new();
        public readonly Stack<TileFrame> Pool = new();

        /// <summary>Intervalo entre frames do stream (1/fps), pra espaçar a exibição.</summary>
        public double FrameSeconds = 1.0 / 60;
        public long LastPresentTicks;
        public long BehindSinceTicks;

        /// <summary>Usado quando o frame chega em BGRA (preview da câmera local).</summary>
        public WriteableBitmap? Bitmap;

        /// <summary>Usados quando o frame chega em YUV: três bitmaps em tons de cinza que o
        /// <see cref="YuvEffect"/> combina em cor na placa de vídeo.</summary>
        public WriteableBitmap? LumaPlane;
        public WriteableBitmap? UPlane;
        public WriteableBitmap? VPlane;
        public YuvEffect? YuvEffect;

        public bool Watching;
        public int Width;
        public int Height;
        public int FramesRendered;
        public long BytesReceived;
        public readonly object Sync = new();

        public void UpdateToggleLabel()
        {
            ToggleButton.Content = Watching ? "" : "";
            ToggleButton.ToolTip = Watching
                ? (IsLocal ? "Ocultar preview" : "Parar de assistir")
                : (IsLocal ? "Mostrar preview" : "Assistir");
        }

        public void UpdateMuteLabel()
        {
            MuteButton.Content = Muted ? "" : "";
            MuteButton.ToolTip = Muted ? "Volume desta tela (está silenciada)" : "Volume desta tela";
        }

        /// <summary>Para o vídeo. O áudio é do mixer, quem tira de lá é a janela.</summary>
        public void StopPlayback()
        {
            var decoder = Decoder;
            Decoder = null;
            if (decoder is not null)
                _ = decoder.StopAsync();
        }

        /// <summary>Joga fora os frames que ainda esperavam a vez de ir pra tela.</summary>
        public void ClearQueuedFrames()
        {
            lock (Sync)
            {
                while (Frames.Count > 0)
                {
                    Pool.Push(Frames.Dequeue());
                }

                LastPresentTicks = 0;
                BehindSinceTicks = 0;
            }
        }

        /// <summary>Solta os bitmaps e os frames guardados (UI thread).</summary>
        public void ClearPicture()
        {
            lock (Sync)
            {
                Frames.Clear();
                Pool.Clear();
                LastPresentTicks = 0;
                BehindSinceTicks = 0;
            }

            Image.Effect = null;
            Image.Source = null;
            Bitmap = null;
            LumaPlane = UPlane = VPlane = null;
            YuvEffect = null;
        }

        public void Dispose() => StopPlayback();
    }

    /// <summary>Um frame guardado na fila de um tile. O array é reaproveitado entre frames.</summary>
    private sealed class TileFrame
    {
        public byte[] Data = [];
        public int Width;
        public int Height;
        public FramePixelFormat Format;
    }
}
