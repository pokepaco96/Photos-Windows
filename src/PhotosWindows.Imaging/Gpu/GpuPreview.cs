using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;

namespace PhotosWindows.Imaging.Gpu;

/// <summary>
/// Previews of the editor worked out and shown by the graphics card: from moving a control to seeing it takes 9 ms instead of
/// 48 (ADR-0020). Saved and exported photos never come from here: <see cref="ToneProcessor"/> gives the same bytes on every PC.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GpuPreview : IDisposable
{
    private static readonly Lazy<(byte[] Tone, byte[] Sharpen)> Shaders = new(static () =>
    {
        using var stream = typeof(GpuPreview).Assembly.GetManifestResourceStream("PhotosWindows.Gpu.Tone.hlsl")!;
        var source = new StreamReader(stream).ReadToEnd();
        return (Direct3D.Compile(source, "Tone"), Direct3D.Compile(source, "Sharpen"));
    });

    private nint _device, _context, _tone, _sharpen;

    private GpuPreview()
    {
    }

    internal nint Device => _device;

    internal nint Context => _context;

    internal nint ToneShader => _tone;

    internal nint SharpenShader => _sharpen;

    /// <summary>The graphics card works for one picture at a time.</summary>
    internal Lock Gate { get; } = new();

    /// <summary>Null when this PC has no graphics card that can do it. It takes about 80 ms: not on the thread of the page.</summary>
    /// <param name="software">With the processor, as a graphics card would do it: for tests.</param>
    public static GpuPreview? TryCreate(bool software = false)
    {
        var preview = new GpuPreview();
        try
        {
            if (!Direct3D.TryCreateDevice(software, out preview._device, out preview._context)) return null;
            if (!software && !PictureScreen.IsSupported(preview._device))
            {
                preview.Dispose();
                return null;
            }

            preview._tone = Direct3D.CreateShader(preview._device, Shaders.Value.Tone);
            preview._sharpen = Direct3D.CreateShader(preview._device, Shaders.Value.Sharpen);
            if (preview.AgreesWithProcessor()) return preview;
            preview.Dispose();
            return null;
        }
        catch (Exception ex) when (IsGpuError(ex))
        {
            preview.Dispose();
            return null;
        }
    }

    /// <summary>A small picture with every step. A driver that gets the colours wrong is not for editing photos.</summary>
    private bool AgreesWithProcessor()
    {
        const int Size = 64;
        var pixels = new byte[Size * Size * 4];
        for (var i = 0; i < Size * Size; i++) (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = ((byte)(i * 167), (byte)(i >> 4), (byte)(i * 4), 255);
        var recipe = EditRecipe.Identity with
        {
            Exposure = 0.3, Brightness = 0.2, Contrast = 0.2, Highlights = -0.3, Shadows = 0.4, Saturation = 0.2, Vibrance = -0.2, Temperature = 0.3, Tint = -0.2, BlackAndWhite = 0.1, Sharpness = 0.4, Vignette = 0.5,
        };
        using var picture = CreatePicture(Size, Size, onScreen: false);
        picture.Load(new RasterImage(Size, Size, pixels) { IsOpaque = true });
        picture.Draw(recipe);
        var drawn = picture.Read();
        ToneProcessor.Apply(pixels, Size, Size, recipe);
        var wrong = 0;
        for (var i = 0; i < pixels.Length; i++) if (Math.Abs(pixels[i] - drawn[i]) > 1) wrong++;
        return wrong <= pixels.Length / 1000;
    }

    /// <summary>The card was disconnected, its driver was updated, there is no memory left in it, Windows has no Direct3D…</summary>
    public static bool IsGpuError(Exception ex) =>
        ex is COMException or ExternalException or OutOfMemoryException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException or NotImplementedException or ArgumentException;

    /// <summary>Room for pictures of that size, and a way to show them in a panel unless <paramref name="onScreen"/> is false.</summary>
    public GpuPicture CreatePicture(int width, int height, bool onScreen = true) => new(this, width, height, onScreen);

    public void Dispose()
    {
        lock (Gate)
        {
            Direct3D.Release(ref _tone);
            Direct3D.Release(ref _sharpen);
            Direct3D.Release(ref _context);
            Direct3D.Release(ref _device);
        }
    }
}

/// <summary>The photo of the editor in the memory of the graphics card, and its preview.</summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class GpuPicture : IDisposable
{
    private readonly GpuPreview _gpu;
    private nint _numbers, _tables, _tablesView, _photo, _photoView, _toned, _tonedView, _tonedWritable, _result, _resultWritable;
    private PictureScreen? _screen;

    internal GpuPicture(GpuPreview gpu, int width, int height, bool onScreen)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        (_gpu, Width, Height) = (gpu, width, height);
        lock (gpu.Gate)
        {
            ObjectDisposedException.ThrowIf(gpu.Context == 0, gpu);
            try
            {
                var device = gpu.Device;
                _numbers = Direct3D.CreateConstants(device, sizeof(Numbers));
                _tables = Texture(256, 1, Direct3D.FormatFloat4, Direct3D.BindShaderResource);
                _tablesView = Direct3D.CreateReadableView(device, _tables);
                _photo = Texture(width, height, Direct3D.FormatUInt, Direct3D.BindShaderResource);
                _photoView = Direct3D.CreateReadableView(device, _photo);
                _toned = Texture(width, height, Direct3D.FormatUInt, Direct3D.BindShaderResource | Direct3D.BindUnorderedAccess);
                _tonedView = Direct3D.CreateReadableView(device, _toned);
                _tonedWritable = Direct3D.CreateWritableView(device, _toned);
                _result = Texture(width, height, Direct3D.FormatBgraTypeless, Direct3D.BindUnorderedAccess);
                _resultWritable = Direct3D.CreateWritableView(device, _result);
                if (onScreen) _screen = new PictureScreen(device, width, height);
            }
            catch
            {
                Release();
                throw;
            }
        }
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>What a panel of the page needs to show it (ISwapChainPanelNative2.SetSwapChainHandle).</summary>
    public nint ScreenHandle => _screen?.Handle ?? 0;

    /// <summary>The photo turned and cropped but with its own colours. It must be opaque.</summary>
    public void Load(RasterImage photo)
    {
        if ((photo.Width, photo.Height) != (Width, Height)) throw new ArgumentException("The photo has another size.", nameof(photo));
        lock (_gpu.Gate)
        {
            ObjectDisposedException.ThrowIf(_photo == 0 || _gpu.Context == 0, this);
            fixed (byte* pixels = photo.Pixels) Direct3D.Update(_gpu.Context, _photo, pixels, Width * 4);
        }
    }

    /// <summary>Works out the colours of the preview, and shows it when there is a screen.</summary>
    public void Draw(EditRecipe recipe)
    {
        var r = recipe.Normalize();
        var p = new ToneProcessor.ToneParams(r);
        var (centreX, centreY) = ((Width - 1) / 2f, (Height - 1) / 2f);
        var farthest = MathF.Sqrt(centreX * centreX + centreY * centreY);
        var numbers = new Numbers
        {
            Width = (uint)Width, Height = (uint)Height, CentreX = centreX, CentreY = centreY, Farthest = farthest, Vignette = farthest > 0 ? (float)r.Vignette : 0,
            Sharpness = Width >= 3 && Height >= 3 ? (float)r.Sharpness * 0.9f : 0, HasTone = r.HasTone ? 1u : 0,
            Shadows = p.Shadows, Highlights = p.Highlights, Gamma = p.PowerPerPixel ? p.BrightnessGamma : 1, Contrast = p.Contrast,
            Vibrance = p.Vibrance, Saturation = p.Saturation, Grey = p.BlackAndWhite, HasLight = p.Shadows != 0 || p.Highlights != 0 ? 1u : 0,
        };
        var tables = stackalloc float[256 * 4];
        var (red, green, blue) = (ToneProcessor.ChannelTable(p.GainR, in p), ToneProcessor.ChannelTable(p.GainG, in p), ToneProcessor.ChannelTable(p.GainB, in p));
        for (var i = 0; i < 256; i++) (tables[i * 4], tables[i * 4 + 1], tables[i * 4 + 2], tables[i * 4 + 3]) = (red[i], green[i], blue[i], 0);

        lock (_gpu.Gate)
        {
            ObjectDisposedException.ThrowIf(_photo == 0 || _gpu.Context == 0, this);
            var context = _gpu.Context;
            Direct3D.Update(context, _numbers, &numbers, 0);
            Direct3D.Update(context, _tables, tables, 256 * 4 * sizeof(float));
            var sharpen = numbers.Sharpness > 0;
            Direct3D.Run(context, _gpu.ToneShader, _photoView, _tablesView, _numbers, sharpen ? _tonedWritable : _resultWritable, Width, Height);
            if (sharpen) Direct3D.Run(context, _gpu.SharpenShader, _tonedView, _tablesView, _numbers, _resultWritable, Width, Height);
            _screen?.Show(context, _result);
        }
    }

    /// <summary>The pixels of the preview, for tests.</summary>
    public byte[] Read()
    {
        lock (_gpu.Gate)
        {
            ObjectDisposedException.ThrowIf(_photo == 0 || _gpu.Context == 0, this);
            const int Staging = 3;
            const uint CpuRead = 0x20000;
            var readable = Direct3D.CreateTexture(_gpu.Device, new Direct3D.TextureDescription { Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = Direct3D.FormatBgra, SampleCount = 1, Usage = Staging, CpuAccess = CpuRead });
            try
            {
                Direct3D.Copy(_gpu.Context, readable, _result);
                var mapped = Direct3D.Map(_gpu.Context, readable);
                var pixels = new byte[Width * Height * 4];
                for (var y = 0; y < Height; y++) new ReadOnlySpan<byte>(mapped.Data + y * (long)mapped.RowPitch, Width * 4).CopyTo(pixels.AsSpan(y * Width * 4));
                Direct3D.Unmap(_gpu.Context, readable);
                return pixels;
            }
            finally
            {
                Direct3D.Release(ref readable);
            }
        }
    }

    public void Dispose()
    {
        lock (_gpu.Gate) Release();
    }

    private void Release()
    {
        _screen?.Dispose();
        _screen = null;
        Direct3D.Release(ref _resultWritable);
        Direct3D.Release(ref _result);
        Direct3D.Release(ref _tonedWritable);
        Direct3D.Release(ref _tonedView);
        Direct3D.Release(ref _toned);
        Direct3D.Release(ref _photoView);
        Direct3D.Release(ref _photo);
        Direct3D.Release(ref _tablesView);
        Direct3D.Release(ref _tables);
        Direct3D.Release(ref _numbers);
    }

    private nint Texture(int width, int height, int format, uint use) =>
        Direct3D.CreateTexture(_gpu.Device, new Direct3D.TextureDescription { Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = format, SampleCount = 1, BindFlags = use });

    /// <summary>The same places as in Tone.hlsl.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Numbers
    {
        public uint Width, Height;
        public float CentreX, CentreY;
        public float Farthest, Vignette, Sharpness;
        public uint HasTone;
        public float Shadows, Highlights, Gamma, Contrast;
        public float Vibrance, Saturation, Grey;
        public uint HasLight;
    }
}
