using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace PhotosWindows.Imaging.Gpu;

/// <summary>
/// The few calls to Direct3D 11 that the preview needs, straight to Windows: a library for this would be bigger than the
/// feature. Methods are called by their place in the interface, which never changes.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class Direct3D
{
    public const int FormatBgra = 87, FormatBgraTypeless = 90, FormatUInt = 42, FormatFloat4 = 2;
    public const uint BindShaderResource = 0x8, BindUnorderedAccess = 0x80, BindConstantBuffer = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    public struct TextureDescription
    {
        public uint Width, Height, MipLevels, ArraySize;
        public int Format;
        public uint SampleCount, SampleQuality;
        public int Usage;
        public uint BindFlags, CpuAccess, Misc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDescription
    {
        public uint Bytes;
        public int Usage;
        public uint BindFlags, CpuAccess, Misc, Stride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WritableViewDescription
    {
        public int Format, Dimension;
        public uint First, Count, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mapped
    {
        public byte* Data;
        public uint RowPitch, DepthPitch;
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3D11CreateDevice(nint adapter, int driver, nint software, uint flags, nint levels, uint levelCount, uint sdk, nint* device, int* level, nint* context);

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(byte* source, nint length, byte* name, nint defines, nint include, byte* entry, byte* target, uint flags, uint flags2, nint* code, nint* errors);

    /// <summary>The function in that place of a COM object.</summary>
    public static void* Method(nint instance, int place) => (*(void***)instance)[place];

    public static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    public static void Release(ref nint instance)
    {
        if (instance != 0) Marshal.Release(instance);
        instance = 0;
    }

    /// <param name="software">The one of Windows that uses the processor: for tests, the result is the same on every PC.</param>
    /// <returns>False when there is no graphics card that can do this.</returns>
    public static bool TryCreateDevice(bool software, out nint device, out nint context)
    {
        const int Hardware = 1, Warp = 5, FeatureLevel11 = 0xB000;
        const uint BgraSupport = 0x20, OneThreadInDriver = 0x8; // the second is asked for by PictureScreen
        nint d, c;
        int level;
        (device, context) = (0, 0);
        if (D3D11CreateDevice(0, software ? Warp : Hardware, 0, BgraSupport | OneThreadInDriver, 0, 0, 7, &d, &level, &c) < 0) return false;
        (device, context) = (d, c);
        if (level >= FeatureLevel11 && (software || !IsBasicDriver(device))) return true;
        Release(ref context);
        Release(ref device);
        return false;
    }

    /// <summary>Without a graphics card Windows gives its own driver, which uses the processor and is slower than doing it here.</summary>
    private static bool IsBasicDriver(nint device)
    {
        var id = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
        nint adapter = 0;
        Check(Marshal.QueryInterface(device, in id, out var dxgi));
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(dxgi, 7))(dxgi, &adapter)); // GetAdapter
            const int DescriptionBytes = 256 + 4 * 4 + 3 * 8 + 8;
            var description = stackalloc byte[DescriptionBytes];
            Check(((delegate* unmanaged[Stdcall]<nint, byte*, int>)Method(adapter, 8))(adapter, description)); // GetDesc
            var (vendor, card) = (*(uint*)(description + 256), *(uint*)(description + 260));
            return vendor == 0x1414 && card == 0x8C;
        }
        finally
        {
            Release(ref adapter);
            Release(ref dxgi);
        }
    }

    public static nint CreateTexture(nint device, in TextureDescription description)
    {
        nint texture;
        fixed (TextureDescription* d = &description) Check(((delegate* unmanaged[Stdcall]<nint, TextureDescription*, void*, nint*, int>)Method(device, 5))(device, d, null, &texture));
        return texture;
    }

    public static nint CreateConstants(nint device, int bytes)
    {
        nint buffer;
        var description = new BufferDescription { Bytes = (uint)bytes, BindFlags = BindConstantBuffer };
        Check(((delegate* unmanaged[Stdcall]<nint, BufferDescription*, void*, nint*, int>)Method(device, 3))(device, &description, null, &buffer));
        return buffer;
    }

    public static nint CreateReadableView(nint device, nint texture)
    {
        nint view;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)Method(device, 7))(device, texture, null, &view));
        return view;
    }

    /// <summary>To write each pixel as one whole number.</summary>
    public static nint CreateWritableView(nint device, nint texture)
    {
        const int Texture2D = 4;
        nint view;
        var description = new WritableViewDescription { Format = FormatUInt, Dimension = Texture2D };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, WritableViewDescription*, nint*, int>)Method(device, 8))(device, texture, &description, &view));
        return view;
    }

    public static nint CreateShader(nint device, byte[] code)
    {
        nint shader;
        fixed (byte* bytes = code) Check(((delegate* unmanaged[Stdcall]<nint, byte*, nint, nint, nint*, int>)Method(device, 18))(device, bytes, code.Length, 0, &shader)); // CreateComputeShader
        return shader;
    }

    /// <summary>With the compiler that comes with Windows.</summary>
    public static byte[] Compile(string source, string entry)
    {
        const uint Optimized = 1 << 15, SameArithmetic = 1 << 13;
        nint code = 0, errors = 0;
        try
        {
            fixed (byte* text = Encoding.ASCII.GetBytes(source), name = Encoding.ASCII.GetBytes(entry + "\0"), target = "cs_5_0\0"u8)
            {
                var result = D3DCompile(text, Encoding.ASCII.GetByteCount(source), null, 0, 0, name, target, Optimized | SameArithmetic, 0, &code, &errors);
                if (result < 0) throw new ExternalException(errors == 0 ? $"D3DCompile: 0x{result:X8}" : Encoding.ASCII.GetString(BytesOf(errors)), result);
                return BytesOf(code);
            }
        }
        finally
        {
            Release(ref code);
            Release(ref errors);
        }
    }

    private static byte[] BytesOf(nint blob) =>
        new ReadOnlySpan<byte>(((delegate* unmanaged[Stdcall]<nint, void*>)Method(blob, 3))(blob), (int)((delegate* unmanaged[Stdcall]<nint, nint>)Method(blob, 4))(blob)).ToArray();

    public static void Update(nint context, nint resource, void* data, int rowPitch) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void*, void*, uint, uint, void>)Method(context, 48))(context, resource, 0, null, data, (uint)rowPitch, 0); // UpdateSubresource

    public static void Copy(nint context, nint to, nint from) => ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Method(context, 47))(context, to, from); // CopyResource

    /// <summary>Runs a shader over every pixel, eight by eight.</summary>
    public static void Run(nint context, nint shader, nint picture, nint tables, nint numbers, nint result, int width, int height)
    {
        var inputs = stackalloc nint[2] { picture, tables };
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)Method(context, 69))(context, shader, null, 0); // CSSetShader
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(context, 71))(context, 0, 1, &numbers); // CSSetConstantBuffers
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Method(context, 68))(context, 0, 1, &result, null); // CSSetUnorderedAccessViews
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(context, 67))(context, 0, 2, inputs); // CSSetShaderResources
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Method(context, 41))(context, (uint)(width + 7) / 8, (uint)(height + 7) / 8, 1); // Dispatch

        // What one shader wrote is read by the next: it cannot be in both places.
        nint nothing = 0;
        (inputs[0], inputs[1]) = (0, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Method(context, 68))(context, 0, 1, &nothing, null);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(context, 67))(context, 0, 2, inputs);
    }

    public static Mapped Map(nint context, nint texture)
    {
        const int Read = 1;
        Mapped mapped;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int, uint, Mapped*, int>)Method(context, 14))(context, texture, 0, Read, 0, &mapped));
        return mapped;
    }

    public static void Unmap(nint context, nint texture) => ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Method(context, 15))(context, texture, 0);

    /// <summary>Sends to the card what was asked for so far.</summary>
    public static void Flush(nint context) => ((delegate* unmanaged[Stdcall]<nint, void>)Method(context, 111))(context);
}
