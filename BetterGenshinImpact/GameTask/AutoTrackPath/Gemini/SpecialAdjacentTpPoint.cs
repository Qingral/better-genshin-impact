using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

public class SpecialAdjacentTpPoint
{
    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    [JsonPropertyName("zoom")]
    public double? Zoom { get; set; }

    [JsonPropertyName("remark")]
    public string? Remark { get; set; }
}

internal static class SpecialAdjacentTpPointBuiltins
{
    public static readonly IReadOnlyList<SpecialAdjacentTpPoint> List =
    [
        new() { X = -796.32, Y = 1037.22 },
        new() { X = 1184.09, Y = 622.63 },
        new() { X = 3383.84, Y = 2692.99 },
        new() { X = -2469.92, Y = 4300.78 },
        new() { X = 3887.81, Y = 1235.82 },
        new() { X = 2777.39, Y = 1525.53 },
        new() { X = 9605.335, Y = -1852.241 },
        new() { X = 828.93, Y = -582.76 },
        new() { X = 522.56, Y = 528.84 },
        new() { X = 117.9796, Y = 2651.545 },
        new() { X = 131.9534, Y = 2651.928 },
        new() { X = -825.87, Y = 1039.45 },
        new() { X = -4378.864, Y = -2501.427 },
        new() { X = -4404.72, Y = -2485.26 },
        new() { X = 9691.779, Y = -1624.362 },
        new() { X = 9709.071, Y = -1649.9 },
        new() { X = 9724.226, Y = 5445.849 },
        new() { X = 9715.974, Y = 5480.602 },
        new() { X = 9643.603, Y = -1857.9 }
    ];
}

internal static class SpecialAdjacentTpPointDecisions
{
    public static (bool hit, double zoom) IsSpecialAdjacentPoint(
        IReadOnlyList<SpecialAdjacentTpPoint>? list,
        double x,
        double y,
        double tolerance,
        double defaultZoom)
    {
        if (list == null || list.Count == 0)
        {
            return (false, defaultZoom);
        }

        foreach (var item in list)
        {
            if (item == null)
            {
                continue;
            }

            var dx = x - item.X;
            var dy = y - item.Y;
            if (Math.Sqrt(dx * dx + dy * dy) <= tolerance)
            {
                return (true, item.Zoom ?? defaultZoom);
            }
        }

        return (false, defaultZoom);
    }
}
