using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MGRScreen.Core.Capture;

namespace MGRScreen.App.Views;

public partial class RoomWindow
{
    private CancellationTokenSource? _compatibilityCapture;
    private readonly object _compatibilityLock = new();

    private async Task CaptureMonitorAsync(CaptureTarget target, CancellationToken token)
    {
        try
        {
            var monitor = target.Monitor!;
            Rectangle DisplayBounds()
            {
                var info = new MonitorInfoNative { Size = Marshal.SizeOf<MonitorInfoNative>() };
                if (!GetMonitorInfo(monitor.Handle, ref info))
                    throw new InvalidOperationException("O monitor não está disponível.");
                var rect = info.Monitor;
                return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            }

            var display = Rectangle.Empty;
            RegionPickerWindow.RunWithPhysicalCoordinates(() => display = DisplayBounds());
            var bounds = target.Region is { } r
                ? new Rectangle(display.X + r.X, display.Y + r.Y, r.Width, r.Height)
                : display;
            if (!display.Contains(bounds))
                throw new InvalidOperationException("A região saiu dos limites do monitor.");
            var size = bounds.Size;
            var pixels = new byte[checked(size.Width * size.Height * 4)];
            using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
            using var graphics = Graphics.FromImage(bitmap);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / 30));
            while (await timer.WaitForNextTickAsync(token))
            {
                // O recorte do seletor é em pixels físicos, inclusive em monitores com DPI diferente.
                RegionPickerWindow.RunWithPhysicalCoordinates(() =>
                {
                    if (DisplayBounds() != display)
                        throw new InvalidOperationException("O monitor mudou. Selecione novamente.");
                    graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, size);
                });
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
                    _ = RecoverCaptureAsync($"Falha na captura em modo compatível. {ex.Message}");
            });
        }
    }
}
