namespace PhotosWindows.Domain;

/// <summary>Moving a corner of the crop rectangle, in fractions of the picture.</summary>
public static class CropGeometry
{
    /// <summary>The least a side can measure.</summary>
    private const double Least = 0.05;

    /// <param name="crop">The rectangle before.</param>
    /// <param name="corner">0 top left, 1 top right, 2 bottom right, 3 bottom left: the one opposite stays where it is.</param>
    /// <param name="dx">How far it moves to the right.</param>
    /// <param name="dy">How far it moves down.</param>
    /// <param name="ratio">
    /// Width divided by height, both as fractions of the picture, when the shape is fixed: the shape of the crop divided by the
    /// shape of the picture. Null to resize freely.
    /// </param>
    public static NormalizedRect MoveCorner(NormalizedRect crop, int corner, double dx, double dy, double? ratio)
    {
        double left = crop.X, top = crop.Y, right = crop.X + crop.Width, bottom = crop.Y + crop.Height;
        var (fromLeft, fromTop) = (corner is 0 or 3, corner is 0 or 1);
        if (fromLeft) left = Math.Clamp(left + dx, 0, Math.Max(0, right - Least));
        else right = Math.Clamp(right + dx, Math.Min(1, left + Least), 1);
        if (ratio is not { } fixedRatio || fixedRatio <= 0)
        {
            if (fromTop) top = Math.Clamp(top + dy, 0, Math.Max(0, bottom - Least));
            else bottom = Math.Clamp(bottom + dy, Math.Min(1, top + Least), 1);
            return new NormalizedRect(left, top, right - left, bottom - top);
        }

        // The width follows the hand and the height follows the width, as far as the edge of the picture allows. The height used
        // to be cut at the edge without narrowing the rectangle: a square crop stopped being square.
        var width = right - left;
        var room = fromTop ? bottom : 1 - top;
        if (width / fixedRatio > room) width = room * fixedRatio;
        var height = width / fixedRatio;
        return new NormalizedRect(fromLeft ? right - width : left, fromTop ? bottom - height : top, width, height);
    }
}
