using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using MGRScreen.Core.Capture;

namespace MGRScreen.App.Views;

public partial class RoomWindow
{
    private CaptureTarget? _target;
    private CaptureMethod _activeMethod;
    private bool _switchingCapture;
    private bool _updatingCaptureControls;
    private (CaptureMethod Method, CaptureMethod Preference)? _rollback;

    private string ActiveMethodName => _activeMethod.ToString().ToUpperInvariant();

    private void OnShareClick(object sender, RoutedEventArgs e)
    {
        MonitorButtons.Children.Clear();
        foreach (var monitor in MonitorEnumerator.GetMonitors())
        {
            var name = monitor.DeviceName.Split('\\').Last();
            var button = new Button
            {
                Content = $"{name} · {monitor.Width}×{monitor.Height}" + (monitor.IsPrimary ? " · Principal" : ""),
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Margin = new Thickness(0, 4, 0, 0),
            };
            button.Click += async (_, _) => await StartCaptureAsync(new CaptureTarget(monitor));
            MonitorButtons.Children.Add(button);
        }
        SourcePopup.IsOpen = true;
    }

    private async void OnPickWindowClick(object sender, RoutedEventArgs e) =>
        await StartCaptureAsync(new CaptureTarget(null));

    private async void OnShareAgainClick(object sender, RoutedEventArgs e) => await ShareAgainAsync();

    private async Task ShareAgainAsync()
    {
        var monitor = MonitorEnumerator.GetMonitors().FirstOrDefault(m =>
            m.DeviceName == _settings.LastExplicitMonitorDeviceName);
        if (monitor is null)
        {
            UpdateShareAgainButton();
            StatusText.Text = "O último monitor não está disponível. Escolha outro monitor.";
            return;
        }
        await StartCaptureAsync(new CaptureTarget(monitor));
    }

    private void UpdateCaptureControls()
    {
        _updatingCaptureControls = true;
        try
        {
            bool picker = _target is { Monitor: null };
            bool gdi = _target != null && _activeMethod == CaptureMethod.Gdi;
            QualityCombo.IsEnabled = !_switchingCapture && !gdi;
            QualityCombo.SelectedIndex = gdi ? 3 : Math.Clamp(_settings.QualityIndex, 0, 3);
            CaptureModeCombo.IsEnabled = !_switchingCapture && !picker;
            CaptureModeCombo.SelectedIndex = (int)(picker ? CaptureMethod.Wgc : _settings.CaptureMethod);
            var preference = _settings.CaptureMethod;
            SourceMethodButton.Content = "Método: " + (preference == CaptureMethod.Automatic
                ? "Automático" : preference.ToString().ToUpperInvariant()) + " · Alterar";
            var status = _target is null ? "" : _switchingCapture
                ? $"Iniciando {ActiveMethodName}… " : $"Em uso: {ActiveMethodName}. ";
            CaptureModeHint.Text = status + (picker
                ? "O seletor do Windows usa WGC. Para trocar, pare e escolha um monitor ou região."
                : gdi || preference == CaptureMethod.Gdi
                    ? "Captura pela CPU em até 720p a 30 fps."
                    : preference == CaptureMethod.Automatic
                        ? "Para monitor ou região, tenta WGC, depois DXGI e por último GDI."
                        : "Método fixo para monitor ou região. Você pode trocar enquanto transmite.");
        }
        finally { _updatingCaptureControls = false; }
    }

    private async void OnCaptureModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCaptureControls || _switchingCapture || CaptureModeCombo.SelectedIndex < 0) return;
        var previous = _settings.CaptureMethod;
        var preference = (CaptureMethod)CaptureModeCombo.SelectedIndex;
        _settings.CaptureMethod = preference;
        if (_target is { Monitor: not null } target && target.First(preference) != _activeMethod)
        {
            _rollback = (_activeMethod, previous);
            await StartMethodAsync(target.First(preference));
        }
        else
        {
            _settings.Save();
            UpdateCaptureControls();
        }
    }

    private async Task StartCaptureAsync(CaptureTarget target)
    {
        SourcePopup.IsOpen = false;
        if (!ShareButton.IsEnabled || _target is not null || _shuttingDown) return;
        SetShareEnabled(false);
        _target = target;
        await StartMethodAsync(target.First(_settings.CaptureMethod));
    }

    private async Task StartMethodAsync(CaptureMethod method)
    {
        if (_target is not { } target || _shuttingDown) return;
        _switchingCapture = true;
        StopCaptureSource();
        var id = _captureId;
        var oldEncoder = _encoder;
        _encoder = null;
        oldEncoder?.Stop(abort: true);
        if (_isSharing) RemoveTile(LocalTileId);

        _activeMethod = method;
        _health = new CaptureHealth();
        UpdateCaptureControls();
        StatusText.Text = $"Iniciando captura por {ActiveMethodName}…";
        Diagnose(StatusText.Text);
        try
        {
            _capture.CropRegion = target.Region;
            _capture.TargetFps = QualityCombo.SelectedIndex is 1 or 2 ? 60 : 30;
            _capture.MaxOutputHeight = SelectedMaxHeight;
            _capture.UseCpuConversion = PreferCpu;
            _capture.FrameCaptured += OnLocalFrameCaptured;
            _waitingForFirstFrame = true;

            if (target.Monitor is not { } monitor)
            {
                bool selected = await _capture.StartAsync(new WindowInteropHelper(this).Handle);
                if (id != _captureId || _shuttingDown) return;
                if (!selected)
                {
                    StopSharing();
                    StatusText.Text = "Nenhuma tela selecionada.";
                    return;
                }
            }
            else
            {
                if (!MonitorEnumerator.GetMonitors().Any(m =>
                    m.DeviceName == monitor.DeviceName && m.Handle == monitor.Handle))
                    throw new InvalidOperationException("O monitor mudou. Selecione novamente.");

                switch (method)
                {
                    case CaptureMethod.Wgc:
                        await _capture.StartForMonitorAsync(monitor);
                        break;
                    case CaptureMethod.Dxgi:
                        _capture.StartDesktopDuplication(monitor);
                        break;
                    case CaptureMethod.Gdi:
                        _compatibilityCapture = new CancellationTokenSource();
                        var token = _compatibilityCapture.Token;
                        _ = Task.Run(() => CaptureMonitorAsync(target, token));
                        break;
                }
            }
            if (id != _captureId || _shuttingDown || !_switchingCapture) return;
            _waitingSince = Environment.TickCount64;
            ShareButton.Visibility = ShareAgainButton.Visibility = Visibility.Collapsed;
            StopShareButton.Visibility = Visibility.Visible;
            StopShareButton.IsEnabled = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (id == _captureId && !_shuttingDown) await RecoverCaptureAsync(ex.Message);
        }
    }

    private void CaptureStarted()
    {
        _rollback = null;
        _settings.LastExplicitMonitorDeviceName = _target is { Region: null, Monitor: { } monitor }
            ? monitor.DeviceName : "";
        _settings.AudioModeIndex = AudioModeCombo.SelectedIndex;
        _settings.Save();
        UpdateCaptureControls();
        StatusText.Text = $"{ActiveMethodName} · {StatusText.Text}";
    }

    private async Task RecoverCaptureAsync(string reason)
    {
        if (_target is null || _shuttingDown) return;
        Diagnose($"{ActiveMethodName}: {reason}");
        var next = _target.Next(_settings.CaptureMethod, _activeMethod);
        if (_rollback is { } previous && (next is null || next == previous.Method))
        {
            _settings.CaptureMethod = previous.Preference;
            next = previous.Method;
            _rollback = null;
        }
        if (next is null)
        {
            FailSharing($"Falha na captura por {ActiveMethodName}. {reason}");
            return;
        }
        ShowToast($"Falha em {ActiveMethodName}. Tentando {next.Value.ToString().ToUpperInvariant()}.", "");
        await StartMethodAsync(next.Value);
    }

    private void StopCaptureSource()
    {
        _capture.FrameCaptured -= OnLocalFrameCaptured;
        _capture.Stop();
        lock (_compatibilityLock)
        {
            _compatibilityCapture?.Cancel();
            _compatibilityCapture?.Dispose();
            _compatibilityCapture = null;
        }
        Interlocked.Increment(ref _captureId);
        _waitingSince = null;
        _waitingForFirstFrame = false;
    }
}
