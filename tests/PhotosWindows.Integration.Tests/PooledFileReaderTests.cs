using PhotosWindows.Application.Common;

namespace PhotosWindows.Integration.Tests;

public sealed class PooledFileReaderTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"pw-reader-{Guid.NewGuid():N}.bin");

    public void Dispose() => File.Delete(_path);

    /// <summary>It takes the place of a FileStream for a library that jumps around files that may be damaged.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(65_537)]
    [InlineData(300_000)]
    public void Does_the_same_as_a_FileStream(int length)
    {
        var random = new Random(length);
        var content = new byte[length];
        random.NextBytes(content);
        File.WriteAllBytes(_path, content);

        using var expected = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var actual = new PooledFileReader(_path);
        Assert.Equal(expected.Length, actual.Length);
        for (var step = 0; step < 5000; step++)
        {
            switch (random.Next(5))
            {
                case 0:
                    var target = random.Next(length + 100);
                    Assert.Equal(expected.Seek(target, SeekOrigin.Begin), actual.Seek(target, SeekOrigin.Begin));
                    break;
                case 1:
                    var move = random.Next(-2000, 2000);
                    if (expected.Position + move < 0) Assert.Throws<IOException>(() => actual.Seek(move, SeekOrigin.Current));
                    else Assert.Equal(expected.Seek(move, SeekOrigin.Current), actual.Seek(move, SeekOrigin.Current));
                    break;
                case 2:
                    Assert.Equal(expected.ReadByte(), actual.ReadByte());
                    break;
                case 3:
                    var end = -random.Next(length + 1);
                    Assert.Equal(expected.Seek(end, SeekOrigin.End), actual.Seek(end, SeekOrigin.End));
                    break;
                default:
                    var a = new byte[random.Next(20) == 0 ? random.Next(200_000) : random.Next(600)];
                    var b = new byte[a.Length];
                    Assert.Equal(expected.ReadAtLeast(a, a.Length, throwOnEndOfStream: false), actual.ReadAtLeast(b, b.Length, throwOnEndOfStream: false));
                    Assert.True(a.AsSpan().SequenceEqual(b));
                    break;
            }

            Assert.Equal(expected.Position, actual.Position);
        }
    }

    [Fact]
    public void A_closed_one_gives_its_buffer_back_once_and_reads_nothing_more()
    {
        File.WriteAllBytes(_path, new byte[100]);
        var reader = new PooledFileReader(_path);
        Assert.Equal(0, reader.ReadByte());
        reader.Dispose();
        reader.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reader.ReadByte());
        Assert.Throws<ObjectDisposedException>(() => reader.Read(new byte[10], 0, 10));
        File.Delete(_path); // and the file is free
        Assert.False(File.Exists(_path));
    }
}
