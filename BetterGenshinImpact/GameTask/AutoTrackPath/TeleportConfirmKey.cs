using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Model.Area;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoTrackPath;

/// <summary>
/// 「确认传送」这一步的统一入口：按茶包引擎设置决定用 F 键还是鼠标点击「传送」按钮。
/// <para>
/// 传送是两步：先在大地图上点击传送锚点/候选点选中它（始终是鼠标点击，不受本类影响），
/// 弹出「传送」按钮后点它才真正开始传送。本类只改第二步。
/// </para>
/// <para>
/// 各任务此前各自硬写 Click()，导致用户开启「用 F 键确认传送」后仍有部分传送走鼠标。
/// 这里统一收口，新增传送入口一律调用本类，不要再自己写 Click()/KeyPress(VK_F)。
/// </para>
/// </summary>
public static class TeleportConfirmKey
{
    /// <summary>
    /// 是否已开启「用 F 键确认传送」。宿主配置缺失（如单元测试）时按开启处理，与配置默认值一致。
    /// </summary>
    public static bool UseFKey =>
        TaskContext.Instance().Config?.TpTaskFastDragConfig?.UseFKeyForTeleportConfirm ?? true;

    /// <summary>
    /// 确认传送（同步版）：开启 F 键时发送一次 VK_F；关闭时点击给定的「传送」按钮。
    /// </summary>
    /// <param name="confirmButton">识别到的「传送」按钮。</param>
    /// <returns>本次是否真的执行了确认动作（开关关闭且未拿到按钮时返回 false）。</returns>
    public static bool Confirm(Region? confirmButton = null)
    {
        if (!UseFKey)
        {
            // 茶包原版行为：点击「传送」按钮。拿不到按钮就不动作，绝不按开关意愿之外的方式确认。
            if (confirmButton is { } button)
            {
                button.Click();
                return true;
            }

            return false;
        }

        InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_F);
        return true;
    }

    /// <summary>
    /// 确认传送（异步版）：先等待 UI 稳定再确认，避免按钮刚出现就发键被游戏丢掉。
    /// </summary>
    public static async Task<bool> ConfirmAsync(Region? confirmButton = null, int settleDelayMs = 30,
        CancellationToken ct = default)
    {
        if (settleDelayMs > 0)
        {
            await Task.Delay(settleDelayMs, ct);
        }

        return Confirm(confirmButton);
    }
}