using MGRScreen.Core.Models;
using Vortice.Direct3D11;

namespace MGRScreen.Core.Capture;

/// <summary>Mesma conversão e mesmo recorte para superfícies WGC e DXGI. Uso em uma thread por vez.</summary>
internal sealed class TextureFrameReader(ID3D11Device device) : IDisposable
{
    private readonly ID3D11DeviceContext _d3dContext = device.ImmediateContext;
    private GpuNv12Converter? _converter;
    private bool _gpuConversionFailed;
    private byte[]? _nv12Buffer;
    private ID3D11Texture2D? _stagingTexture;
    private byte[]? _frameBuffer;

    public CapturedFrame Read(ID3D11Texture2D sourceTexture, int width, int height,
        (int X, int Y, int Width, int Height)? cropRegion, int maxHeight, bool cpu, Action<string>? unavailable)
    {
        int cropX = 0, cropY = 0, cropWidth = width, cropHeight = height;
        if (cropRegion is { } crop)
        {
            // Nunca deslocar o recorte pra fora da área escolhida, nem se a resolução mudar.
            if (crop.X < 0 || crop.Y < 0 || crop.Width < 2 || crop.Height < 2 ||
                crop.X > width - crop.Width || crop.Y > height - crop.Height)
                throw new InvalidOperationException("A região saiu da tela. Selecione novamente.");
            (cropX, cropY, cropWidth, cropHeight) = crop;
        }

        if (!cpu && !_gpuConversionFailed)
        {
            var (outWidth, outHeight) = SessionSettings.ScaleToHeight(cropWidth, cropHeight, maxHeight);
            var converted = false;
            try
            {
                var size = FrameLayout.ByteCount(FramePixelFormat.Nv12, outWidth, outHeight);
                if (_nv12Buffer is null || _nv12Buffer.Length != size)
                {
                    _nv12Buffer = new byte[size];
                }

                _converter ??= new GpuNv12Converter(device, _d3dContext);
                _converter.Convert(sourceTexture, cropX, cropY, cropWidth, cropHeight, outWidth, outHeight, _nv12Buffer);
                converted = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _gpuConversionFailed = true;
                _converter?.Dispose();
                _converter = null;
                unavailable?.Invoke(ex.Message);
            }

            if (converted)
            {
                return new CapturedFrame
                {
                    Data = _nv12Buffer!,
                    Width = outWidth,
                    Height = outHeight,
                    Format = FramePixelFormat.Nv12,
                    SourceWidth = cropWidth,
                    SourceHeight = cropHeight,
                };
            }
        }

        width = cropWidth;
        height = cropHeight;
        var staging = _stagingTexture?.Description;
        if (staging is null || staging.Value.Width != width || staging.Value.Height != height)
        {
            var next = CreateStagingTexture(width, height);
            _stagingTexture?.Dispose();
            _stagingTexture = next;
            _frameBuffer = new byte[checked(width * height * 4)];
        }
        var box = new Vortice.Mathematics.Box(cropX, cropY, 0, cropX + width, cropY + height, 1);
        _d3dContext.CopySubresourceRegion(_stagingTexture!, 0, 0, 0, 0, sourceTexture, 0, box);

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

            return new CapturedFrame { Data = data, Width = width, Height = height };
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
        return device.CreateTexture2D(description);
    }


    public void Dispose()
    {
        _converter?.Dispose();
        _stagingTexture?.Dispose();
        _d3dContext.Dispose();
    }
}
