using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MGRScreen.App.Views;

/// <summary>
/// Percebe quando a captura para de receber imagem por causa de um jogo em tela cheia EXCLUSIVA.
///
/// Nesse modo o jogo desenha direto no monitor, sem passar pelo compositor do Windows, e a API de
/// captura (WGC) simplesmente deixa de entregar frames. Quem assiste vê a última imagem
/// congelada e quem transmite não vê nada de errado. Jogos em DirectX escapam disso porque o
/// Windows os converte em "tela cheia otimizada"; jogos em OpenGL (Stardew Valley, Minecraft
/// Java) não. Não dá pra consertar daqui: o que dá é avisar e dizer o que trocar no jogo.
/// </summary>
public partial class RoomWindow
{
    private long _lastCaptureTick;
    private bool _stallWarningShown;

    /// <summary>Chamado uma vez por segundo enquanto estou compartilhando.</summary>
    private void CheckCaptureStall()
    {
        var silentFor = Environment.TickCount64 - Volatile.Read(ref _lastCaptureTick);

        // Tela parada também não gera frames, e isso é normal. Só vira suspeita quando o silêncio
        // é longo E há um programa de outra pessoa cobrindo o monitor inteiro em primeiro plano.
        if (silentFor < 5000)
        {
            _stallWarningShown = false;
            return;
        }

        if (_stallWarningShown || FullscreenForegroundApp() is not { } app)
        {
            return;
        }

        _stallWarningShown = true;
        var message = $"A captura parou de receber imagem com \"{app}\" em tela cheia. Se a transmissão congelou, "
                    + "troque o modo de janela do jogo para \"janela sem bordas\" (Windowed Borderless): fica igual "
                    + "pra você e volta a aparecer pra quem assiste.";
        StatusText.Text = "⚠ " + message;
        ShowToast(message, "");
        ShowTrayBalloon(message);
    }

    /// <summary>Nome do programa (que não seja este) cuja janela em primeiro plano cobre o
    /// monitor inteiro; null se não houver.</summary>
    private static string? FullscreenForegroundApp()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || !GetWindowRect(window, out var rect))
        {
            return null;
        }

        GetWindowThreadProcessId(window, out var processId);
        if (processId == 0 || processId == Environment.ProcessId)
        {
            return null;
        }

        var info = new MonitorInfoNative { Size = Marshal.SizeOf<MonitorInfoNative>() };
        if (!GetMonitorInfo(MonitorFromWindow(window, 2 /* MONITOR_DEFAULTTONEAREST */), ref info))
        {
            return null;
        }

        var covers = rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top
                     && rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
        if (!covers)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById((int)processId);

            // A área de trabalho e a barra de tarefas também "cobrem o monitor".
            return process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)
                ? null
                : process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null; // o processo fechou entre uma chamada e outra
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoNative
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoNative info);
}
