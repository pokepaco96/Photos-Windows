using System.Runtime.InteropServices;
using PhotosWindows.Application.Common;
using PhotosWindows.Domain;

namespace PhotosWindows.Platform.Windows.Tests;

/// <summary>.NET makes a different exception of each error of Windows. All of them are one photo that cannot be opened, each with its reason.</summary>
public sealed class DecoderFailureTests
{
    private static Exception Of(int result) => Marshal.GetExceptionForHR(result, new IntPtr(-1))!;

    [Theory]
    [InlineData(0x80004001, FormatFamily.Heif, UserError.PictureNoDecoder)] // E_NOTIMPL: NotImplementedException
    [InlineData(0x88982F50, FormatFamily.Heif, UserError.PictureNoDecoder)] // WINCODEC_ERR_COMPONENTNOTFOUND
    [InlineData(0x88982F50, FormatFamily.Jpeg, UserError.PictureDamaged)]
    [InlineData(0xC00D5212, FormatFamily.Heif, UserError.PictureNoHevcDecoder)] // MF_E_TOPO_CODEC_NOT_FOUND
    [InlineData(0x8007000E, FormatFamily.Heif, UserError.PictureNoMemory)]
    [InlineData(0x80070020, FormatFamily.Heif, UserError.InUse)]
    [InlineData(0x80070005, FormatFamily.Raw, UserError.AccessDenied)]
    [InlineData(0x80070002, FormatFamily.Heif, UserError.NotFound)]
    [InlineData(0x8007048F, FormatFamily.Heif, UserError.Disconnected)]
    public void Each_error_of_windows_gives_its_reason(uint result, FormatFamily family, UserError expected) =>
        Assert.Equal(expected, UserErrors.Of(WicRasterDecoder.Failure(Of(unchecked((int)result)), family)));
}
