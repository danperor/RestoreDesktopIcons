using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 系统空闲时间检测服务：
/// 调用 Win32 GetLastInputInfo 实时获取用户键鼠最后一次活动后的空闲毫秒数。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class IdleDetectionService
{
    /// <summary>
    /// 获取自上次用户键盘或鼠标输入以来经历的空闲时间（毫秒）
    /// </summary>
    public static unsafe uint GetIdleTimeMilliseconds()
    {
        LASTINPUTINFO lii = default;
        lii.cbSize = (uint)sizeof(LASTINPUTINFO);

        if (PInvoke.GetLastInputInfo(ref lii))
        {
            uint currentTick = (uint)Environment.TickCount;
            // 使用模 2^32 无符号溢出算术，免疫 49.7 天 TickCount 翻转；
            // 同时免疫 Windows 多核时钟抖动导致 lii.dwTime 偶发领先 TickCount 数毫秒而下溢为 49.7 天的经典 Win32 坑
            uint elapsedMs = unchecked(currentTick - lii.dwTime);
            return elapsedMs > 0xFFFF0000u ? 0 : elapsedMs;
        }

        return 0;
    }

    /// <summary>
    /// 尝试获取最后一次键盘或鼠标输入事件发生时的系统 Tick 计数（毫秒时间戳，用于毫秒级精准判定是否有新输入发生）
    /// </summary>
    public static unsafe bool TryGetLastInputTick(out uint lastInputTick)
    {
        LASTINPUTINFO lii = default;
        lii.cbSize = (uint)sizeof(LASTINPUTINFO);

        if (PInvoke.GetLastInputInfo(ref lii))
        {
            lastInputTick = lii.dwTime;
            return true;
        }

        lastInputTick = 0;
        return false;
    }

    /// <summary>
    /// 获取最后一次键盘或鼠标输入事件发生时的系统 Tick 计数（若失败则回退返回当前 TickCount）
    /// </summary>
    public static uint GetLastInputTick()
    {
        return TryGetLastInputTick(out uint tick) ? tick : (uint)Environment.TickCount;
    }

    /// <summary>
    /// 获取系统空闲时间（秒）
    /// </summary>
    public static uint GetIdleTimeSeconds()
    {
        return GetIdleTimeMilliseconds() / 1000;
    }
}
