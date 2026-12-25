namespace PhotosWindows.Domain.Tests;

public class CropGeometryTests
{
    private static readonly NormalizedRect Start = new(0.3, 0.3, 0.4, 0.4);

    /// <summary>A shape fixed by the user stays the same wherever the corner goes, also past the edges of the picture.</summary>
    [Theory]
    [InlineData(0, -0.9, -0.9)]
    [InlineData(1, 0.9, -0.9)]
    [InlineData(2, 0.9, 0.9)]
    [InlineData(3, -0.9, 0.9)]
    [InlineData(2, -0.9, 0)]
    [InlineData(0, 0.1, 0)]
    public void A_fixed_shape_is_kept_up_to_the_edges(int corner, double dx, double dy)
    {
        foreach (var ratio in new[] { 0.4, 0.75, 1, 4 / 3.0, 2.5 })
        {
            var moved = CropGeometry.MoveCorner(Start, corner, dx, dy, ratio);
            Assert.Equal(ratio, moved.Width / moved.Height, 6);
            Assert.InRange(moved.X, -1e-9, 1);
            Assert.InRange(moved.Y, -1e-9, 1);
            Assert.InRange(moved.X + moved.Width, 0, 1 + 1e-9);
            Assert.InRange(moved.Y + moved.Height, 0, 1 + 1e-9);
            AssertOppositeCornerStays(corner, moved);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Without_a_fixed_shape_each_side_goes_where_it_is_taken(int corner)
    {
        var (right, down) = (corner is 1 or 2, corner is 2 or 3);
        var moved = CropGeometry.MoveCorner(Start, corner, right ? 0.1 : -0.1, down ? 0.2 : -0.2, null);
        Assert.Equal(0.5, moved.Width, 9);
        Assert.Equal(0.6, moved.Height, 9);
        AssertOppositeCornerStays(corner, moved);

        var tiny = CropGeometry.MoveCorner(Start, corner, right ? -1 : 1, down ? -1 : 1, null);
        Assert.Equal((0.05, 0.05), (Math.Round(tiny.Width, 9), Math.Round(tiny.Height, 9)));
        AssertOppositeCornerStays(corner, tiny);
    }

    private static void AssertOppositeCornerStays(int corner, NormalizedRect moved)
    {
        if (corner is 0 or 3) Assert.Equal(Start.X + Start.Width, moved.X + moved.Width, 9);
        else Assert.Equal(Start.X, moved.X, 9);
        if (corner is 0 or 1) Assert.Equal(Start.Y + Start.Height, moved.Y + moved.Height, 9);
        else Assert.Equal(Start.Y, moved.Y, 9);
    }
}
