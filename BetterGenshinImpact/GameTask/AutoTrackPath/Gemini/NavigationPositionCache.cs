using System;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.Helpers.Extensions;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal static class NavigationPositionCache
{
    private static readonly object NavLock = new();
    private static readonly object LandingLock = new();
    private static readonly object MessengerRecipient = new();

    private static Point2f _navImagePos;
    private static string? _navMapName;
    private static DateTime _navTimestampUtc = DateTime.MinValue;
    private static nint _lastGameHandle;

    private static Point2f? _lastLandingGenshin;
    private static string? _lastLandingMapName;
    private static DateTime _lastLandingTimestampUtc = DateTime.MinValue;
    private static string? _lastSuccessfulTeleportMapName;

    public static string? LastSuccessfulTeleportMapName
    {
        get
        {
            lock (LandingLock)
            {
                return _lastSuccessfulTeleportMapName;
            }
        }
    }

    static NavigationPositionCache()
    {
        WeakReferenceMessenger.Default.Register<PropertyChangedMessage<object>>(
            MessengerRecipient,
            static (_, msg) =>
            {
                if (msg is NavigationPositionMessage { NewValue: Point2f pos } position
                    && !string.IsNullOrWhiteSpace(position.MapName)
                    && !pos.IsEmpty()
                    && float.IsFinite(pos.X)
                    && float.IsFinite(pos.Y)
                    && pos.X > 0f
                    && pos.Y > 0f)
                {
                    lock (NavLock)
                    {
                        // 定位可能并发完成，迟到的旧帧不能覆盖新地图的先验。
                        if (position.CapturedAt < _navTimestampUtc)
                        {
                            return;
                        }

                        _navImagePos = pos;
                        _navMapName = position.MapName;
                        _navTimestampUtc = position.CapturedAt;
                    }
                }
            });
    }

    public static void Invalidate()
    {
        lock (NavLock)
        {
            _navImagePos = default;
            _navMapName = null;
            _navTimestampUtc = DateTime.MinValue;
        }
    }

    public static bool InvalidateIfRuntimeChanged(nint gameHandle)
    {
        if (gameHandle == IntPtr.Zero)
        {
            return false;
        }

        lock (NavLock)
        {
            if (_lastGameHandle == IntPtr.Zero)
            {
                _lastGameHandle = gameHandle;
                return false;
            }

            if (_lastGameHandle == gameHandle)
            {
                return false;
            }

            _navImagePos = default;
            _navMapName = null;
            _navTimestampUtc = DateTime.MinValue;
            _lastGameHandle = gameHandle;
            return true;
        }
    }

    public static bool TryGetNavImagePrior(string mapName, double maxAgeMs, out Point2f imagePos, out double ageMs)
    {
        lock (NavLock)
        {
            if (string.Equals(mapName, _navMapName, StringComparison.Ordinal)
                && _navTimestampUtc != DateTime.MinValue && _navImagePos.X > 0f && _navImagePos.Y > 0f)
            {
                ageMs = (DateTime.UtcNow - _navTimestampUtc).TotalMilliseconds;
                if (ageMs >= 0.0 && ageMs <= maxAgeMs)
                {
                    imagePos = _navImagePos;
                    return true;
                }
            }
        }

        imagePos = default;
        ageMs = double.PositiveInfinity;
        return false;
    }

    public static void RecordTeleportSuccess(string mapName, Point2f landedGenshin)
    {
        lock (LandingLock)
        {
            _lastSuccessfulTeleportMapName = mapName;
            _lastLandingMapName = mapName;
            _lastLandingGenshin = landedGenshin;
            _lastLandingTimestampUtc = DateTime.UtcNow;
        }
    }

    public static bool TryGetLastLandingGenshinPrior(string mapName, out Point2f genshinPos)
    {
        lock (LandingLock)
        {
            if (_lastLandingGenshin is { } landed
                && string.Equals(_lastLandingMapName, mapName, StringComparison.Ordinal)
                && float.IsFinite(landed.X)
                && float.IsFinite(landed.Y))
            {
                genshinPos = landed;
                return true;
            }
        }

        genshinPos = default;
        return false;
    }

    public static void ResetLastSuccessfulTeleportMap()
    {
        lock (LandingLock)
        {
            _lastSuccessfulTeleportMapName = null;
        }
    }
}
