using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using MGRScreen.Core.Capture;
using Screen = System.Windows.Forms.Screen;

namespace MGRScreen.App.Views;

public partial class RoomWindow
{
    private CancellationTokenSource? _compatibilityCapture;
    private readonly object _compatibilityLock = new();

    // Sempre exige uma escolha explícita. Uma falha ao compartilhar uma janela ou região
    // nunca pode transformar aquela escolha em permissão para transmitir o monitor inteiro.
    private void PopulateCompatibilityMonitors()
    {
        CompatibilityMonitors.Children.Clear();
        CompatibilityOptions.Visibility = ShareButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (!ShareButton.IsEnabled) return;

        foreach (var screen in Screen.AllScreens)
        {
            var name = screen.DeviceName.Split('\\').Last();
            var button = new Button
            {
                Content = $"Compartilhar {name} ({screen.Bounds.Width}×{screen.Bounds.Height})",
                ToolTip = screen.Primary ? "Monitor principal inteiro" : "Monitor inteiro",
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Margin = new Thickness(0, 4, 0, 0),
            };
            button.Click += async (_, _) =>
            {
                StreamOptionsPopup.IsOpen = false;
                if (!ShareButton.IsEnabled) return;
                await StartCaptureAsync(() =>
                {
                    _compatibilityCapture = new CancellationTokenSource();
                    QualityCombo.IsEnabled = false;
                    QualityCombo.SelectedIndex = 3;
                    var token = _compatibilityCapture.Token;
                    _ = Task.Run(() => CaptureMonitorAsync(screen, token));
                    return Task.FromResult(true);
                });
            };
            CompatibilityMonitors.Children.Add(button);
        }
    }

    private async Task CaptureMonitorAsync(Screen screen, CancellationToken token)
    {
        try
        {
            var bounds = screen.Bounds;
            var size = bounds.Size;
            var pixels = new byte[checked(size.Width * size.Height * 4)];
            using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
            using var graphics = Graphics.FromImage(bitmap);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / 30));
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!Screen.AllScreens.Any(s => s.DeviceName == screen.DeviceName && s.Bounds == bounds))
                    throw new InvalidOperationException("O monitor mudou. Selecione novamente.");

                graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, size);
                var data = bitmap.LockBits(new Rectangle(System.Drawing.Point.Empty, size),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try
                {
                    if (data.Stride != size.Width * 4)
                        throw new InvalidOperationException("Formato do monitor incompatível.");
                    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }

                lock (_compatibilityLock)
                {
                    if (token.IsCancellationRequested) return;
                    OnLocalFrameCaptured(new CapturedFrame { Width = size.Width, Height = size.Height, Data = pixels });
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested)
                    FailSharing($"Falha na captura em modo compatível. {ex.Message}");
            });
        }
    }
}
