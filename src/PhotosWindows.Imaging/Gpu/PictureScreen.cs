using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PhotosWindows.Imaging.Gpu;

/// <summary>
/// Puts pictures of the graphics card on the screen without going through the drawing of the page, with the presentation
/// interface of Windows 11. It is as fast as a DXGI swap chain, but programs that write their figures over games hook onto
/// swap chains, and would write them over the photo.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class PictureScreen : IDisposable
{
    /// <summary>One being seen, one waiting for its turn and one to draw on.</summary>
    private const int Buffers = 3;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);
    private readonly nint[] _textures = new nint[Buffers], _buffers = new nint[Buffers];
    private nint _manager, _surface, _handle;

    public PictureScreen(nint device, int width, int height)
    {
        var factory = CreateFactory(device);
        try
        {
            nint manager, handle, surface;
            Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Direct3D.Method(factory, 5))(factory, &manager)); // CreatePresentationManager
            _manager = manager;
            const uint AllAccess = 3;
            Direct3D.Check(DCompositionCreateSurfaceHandle(AllAccess, 0, &handle));
            _handle = handle;
            Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Direct3D.Method(manager, 4))(manager, handle, &surface)); // CreatePresentationSurface
            _surface = surface;
            const int IgnoreAlpha = 3;
            Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Direct3D.Method(surface, 6))(surface, IgnoreAlpha)); // SetAlphaMode
            var all = stackalloc int[4] { 0, 0, width, height };
            Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Direct3D.Method(surface, 7))(surface, all)); // SetSourceRect: without it nothing is seen
            const uint RenderTarget = 0x20, Shared = 0x2, SharedByHandle = 0x800;
            for (var i = 0; i < Buffers; i++)
            {
                _textures[i] = Direct3D.CreateTexture(device, new Direct3D.TextureDescription
                {
                    Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = Direct3D.FormatBgra, SampleCount = 1,
                    BindFlags = Direct3D.BindShaderResource | RenderTarget, Misc = Shared | SharedByHandle,
                });
                nint buffer;
                Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Direct3D.Method(manager, 3))(manager, _textures[i], &buffer)); // AddBufferFromResource
                _buffers[i] = buffer;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Direct3D.Release(ref factory);
        }
    }

    /// <summary>For the panel of the page.</summary>
    public nint Handle => _handle;

    /// <summary>Windows 10 does not have it.</summary>
    public static bool IsSupported(nint device)
    {
        var factory = CreateFactory(device);
        var supported = ((delegate* unmanaged[Stdcall]<nint, byte>)Direct3D.Method(factory, 3))(factory) != 0; // IsPresentationSupported
        Direct3D.Release(ref factory);
        return supported;
    }

    /// <summary>On screen as soon as possible, in place of any other that is still waiting.</summary>
    public void Show(nint context, nint picture)
    {
        var free = NextFree();
        Direct3D.Copy(context, _textures[free], picture);
        Direct3D.Flush(context);
        Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Direct3D.Method(_surface, 4))(_surface, _buffers[free])); // SetBuffer
        Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, int>)Direct3D.Method(_manager, 9))(_manager)); // Present
    }

    private int NextFree()
    {
        // They are nearly always free: a picture that another one replaces before being seen gives its place back at once.
        var end = Environment.TickCount64 + (long)Patience.TotalMilliseconds;
        do
        {
            for (var i = 0; i < Buffers; i++)
            {
                byte available;
                Direct3D.Check(((delegate* unmanaged[Stdcall]<nint, byte*, int>)Direct3D.Method(_buffers[i], 4))(_buffers[i], &available)); // IsAvailable
                if (available != 0) return i;
            }

            Thread.Sleep(1);
        }
        while (Environment.TickCount64 < end);
        throw new ExternalException("Windows does not give back the pictures already seen.");
    }

    public void Dispose()
    {
        for (var i = 0; i < Buffers; i++)
        {
            Direct3D.Release(ref _buffers[i]);
            Direct3D.Release(ref _textures[i]);
        }

        Direct3D.Release(ref _surface);
        Direct3D.Release(ref _manager);
        if (_handle != 0) CloseHandle(_handle);
        _handle = 0;
    }

    private static nint CreateFactory(nint device)
    {
        var id = new Guid("8fb37b58-1d74-4f64-a49c-1f97a80a2ec0"); // IPresentationFactory
        nint factory;
        Direct3D.Check(CreatePresentationFactory(device, &id, &factory));
        return factory;
    }

    [DllImport("dcomp.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreatePresentationFactory(nint device, Guid* id, nint* factory);

    [DllImport("dcomp.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DCompositionCreateSurfaceHandle(uint access, nint security, nint* handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CloseHandle(nint handle);
}
