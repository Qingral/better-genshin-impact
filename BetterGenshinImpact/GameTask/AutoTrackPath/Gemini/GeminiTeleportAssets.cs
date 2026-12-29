using System.Collections.Generic;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.QuickTeleport.Assets;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

/// <summary>
/// 基米传送资产封装：直接复用旧版 TpTaskFastDragAssets（5 张按钮图）与 QuickTeleportAssets（多选列表图标），
/// 零重复加载、100% 兼容旧版外部 QuickTeleport\Assets\1920x1080 资产目录。
/// </summary>
internal sealed class GeminiTeleportAssets
{
    private readonly TpTaskFastDragAssets _fastDragAssets;
    private readonly QuickTeleportAssets _publicAssets;

    private GeminiTeleportAssets(int captureWidth, int captureHeight)
    {
        _fastDragAssets = TpTaskFastDragAssets.Get(captureWidth, captureHeight);
        _publicAssets = QuickTeleportAssets.Get(captureWidth, captureHeight);
    }

    public RecognitionObject TeleportButtonRo => _fastDragAssets.TeleportButtonRo;
    public RecognitionObject MapScaleButtonRo => _fastDragAssets.MapScaleButtonRo;
    public RecognitionObject MapCloseButtonWhiteRo => _fastDragAssets.MapCloseButtonWhiteRo;
    public RecognitionObject MapUndergroundToGroundButtonRo => _fastDragAssets.MapUndergroundToGroundButtonRo;
    public RecognitionObject MapUndergroundSwitchButtonRo => _fastDragAssets.MapUndergroundSwitchButtonRo;

    // 点选前已存在的详情面板也有传送按钮，不能将它当作本次点击产生的结果。
    internal bool HasOpenPanel(ImageRegion frame)
    {
        using var close = frame.Find(MapCloseButtonWhiteRo);
        if (close.IsExist())
        {
            return true;
        }

        using var teleport = frame.Find(TeleportButtonRo);
        return teleport.IsExist();
    }

    public Rect MapChooseIconRoi => _publicAssets.MapChooseIconRoi;
    public IReadOnlyList<RecognitionObject> MapChooseIconRoList => _publicAssets.MapChooseIconRoList;
    public IReadOnlyList<Mat> MapChooseIconGreyMatList => _publicAssets.MapChooseIconGreyMatList;

    public static GeminiTeleportAssets Get(Region region) => new(region.Width, region.Height);
    public static GeminiTeleportAssets Get(int captureWidth, int captureHeight) => new(captureWidth, captureHeight);
}
