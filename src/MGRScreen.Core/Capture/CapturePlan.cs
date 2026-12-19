using MGRScreen.Core.Models;

namespace MGRScreen.Core.Capture;

public enum CaptureMethod { Automatic, Wgc, Dxgi, Gdi }

/// <summary>Somente uma saída escolhida explicitamente admite trocar a API de captura.
/// O item do seletor do Windows pode ser uma janela do tamanho exato do monitor.</summary>
public sealed record CaptureTarget(MonitorInfo? Monitor, (int X, int Y, int Width, int Height)? Region = null)
{
    public CaptureMethod First(CaptureMethod preference) =>
        Monitor is null || preference == CaptureMethod.Automatic ? CaptureMethod.Wgc : preference;

    public CaptureMethod? Next(CaptureMethod preference, CaptureMethod active) =>
        Monitor is null || preference != CaptureMethod.Automatic ? null : active switch
        {
            CaptureMethod.Wgc => CaptureMethod.Dxgi,
            CaptureMethod.Dxgi => CaptureMethod.Gdi,
            _ => null,
        };
}

/// <summary>Amostra os pixels da captura, antes das repetições de quadro feitas pelo FFmpeg.
/// Observe é chamado pela captura. Check é chamado no relógio da interface.</summary>
public sealed class CaptureHealth
{
    private long _lastSample;
    private uint _signature;
    private long _lastChange;
    private long _blackSince;
    private long _fullscreenSince;
    private int _activityTicks;
    private bool _warned;

    public void Observe(CapturedFrame frame, long now)
    {
        if (_lastSample != 0 && now - _lastSample < 400) return;
        _lastSample = now;
        var data = frame.Data;
        int pixels = frame.Width * frame.Height;
        int step = Math.Max(1, pixels / 1200);
        bool black = true;
        uint signature = 17;
        for (var i = 0; i < pixels; i += step)
        {
            var index = i * 4;
            if (frame.Format == FramePixelFormat.Bgra)
            {
                var rgb = data[index] | (data[index + 1] << 8) | (data[index + 2] << 16);
                if ((rgb & 0xf0f0f0) != 0) black = false;
                signature = unchecked(signature * 31 + (uint)rgb);
            }
            else
            {
                var y = data[i];
                if (y > 28) black = false;
                signature = unchecked(signature * 31 + y);
            }
        }

        if (_lastChange == 0 || signature != _signature)
        {
            _signature = signature;
            Volatile.Write(ref _lastChange, now);
        }
        if (!black) Volatile.Write(ref _blackSince, 0);
        else if (_blackSince == 0) Volatile.Write(ref _blackSince, now);
    }

    public string? Check(long now, bool fullscreen, bool inputChanged)
    {
        var changed = Volatile.Read(ref _lastChange);
        var black = Volatile.Read(ref _blackSince);
        if (!fullscreen)
        {
            _fullscreenSince = 0;
            _activityTicks = 0;
        }
        else
        {
            if (_fullscreenSince == 0) _fullscreenSince = now;
            if (inputChanged) _activityTicks++;
        }

        // Uma janela parada e uma transição escura de jogo são situações normais.
        if (changed == 0 || (now - changed < 1000 && black == 0))
        {
            _warned = false;
            _activityTicks = 0;
            return null;
        }
        if (_warned || !fullscreen || now - _fullscreenSince < 5000 || _activityTicks < 2)
            return null;

        if (black != 0 && now - black >= 5000)
        {
            _warned = true;
            return "A captura permanece preta em tela cheia.";
        }
        if (now - changed >= 7000)
        {
            _warned = true;
            return "A imagem não muda mesmo com atividade em tela cheia.";
        }
        return null;
    }
}
