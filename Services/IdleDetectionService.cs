using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.RemoteDesktop;
using Windows.Win32.System.StationsAndDesktops;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace RestoreDesktopIcons.Services;

/// <summary>
/// 系统空闲时间与会话锁屏状态检测服务：
/// 1. 调用 Win32 GetLastInputInfo 实时获取用户键鼠最后一次活动后的空闲毫秒数；
/// 2. 调用 Win32 WTSQuerySessionInformation(WTSSessionInfoEx) 实时核查当前交互会话是否已处于锁屏或断开状态；
/// 3. 未知 SessionFlags 以输入桌面名称兜底；标准锁标志与 Default 桌面冲突时结合当前会话 LogonUI 进程区分，无法确认则保持未知并等待真实解锁事件。
/// </summary>
[SupportedOSPlatform("windows6.0.6000")]
public static class IdleDetectionService
{
    private static readonly uint CurrentProcessSessionId = (uint)Process.GetCurrentProcess().SessionId;

    /// <summary>
    /// 实时查询当前 Windows 交互会话是否已处于锁屏或断开状态：
    /// - true  : 当前会话已锁屏（如程序在锁屏期间启动、Win+L 锁屏或锁屏界面输入密码未完成解锁）或会话已断开；
    /// - false : 当前会话处于活动且已解锁桌面（包含 UAC 弹窗期间，不会误判为锁屏）；
    /// - null  : 系统服务暂未就绪或返回未知标志，调用方应维持事件驱动状态。
    /// </summary>
    public static unsafe bool? TryQueryIsSessionLocked()
    {
        PWSTR ppBuffer = default;
        try
        {
            if (!PInvoke.WTSQuerySessionInformation(
                    HANDLE.Null,
                    CurrentProcessSessionId,
                    WTS_INFO_CLASS.WTSSessionInfoEx,
                    out ppBuffer,
                    out uint bytesReturned) ||
                ppBuffer.Value == null ||
                bytesReturned < 20u)
            {
                return null;
            }

            WTSINFOEXW* info = (WTSINFOEXW*)ppBuffer.Value;
            if (info->Level != 1u)
            {
                return null;
            }

            var level1 = info->Data.WTSInfoExLevel1;
            bool? standardResult = ClassifySessionLockState(level1.SessionState, level1.SessionFlags, null);
            if (standardResult == false || level1.SessionState != WTS_CONNECTSTATE_CLASS.WTSActive)
            {
                return standardResult;
            }

            string? inputDesktopName = TryGetInputDesktopName();
            if (level1.SessionFlags == (int)PInvoke.WTS_SESSIONSTATE_LOCK &&
                string.Equals(inputDesktopName, "Default", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Process process in Process.GetProcessesByName("LogonUI"))
                {
                    using (process)
                    {
                        if (process.SessionId == (int)CurrentProcessSessionId)
                        {
                            return true;
                        }
                    }
                }
            }

            return ClassifySessionLockState(level1.SessionState, level1.SessionFlags, inputDesktopName);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ppBuffer.Value != null)
            {
                PInvoke.WTSFreeMemory(ppBuffer.Value);
            }
        }
    }
    internal static bool? ClassifySessionLockState(
        WTS_CONNECTSTATE_CLASS sessionState,
        int sessionFlags,
        string? inputDesktopName)
    {
        if (sessionState == WTS_CONNECTSTATE_CLASS.WTSDisconnected)
        {
            return true;
        }

        if (sessionState == WTS_CONNECTSTATE_CLASS.WTSActive &&
            sessionFlags == (int)PInvoke.WTS_SESSIONSTATE_UNLOCK)
        {
            return false;
        }

        if (sessionState == WTS_CONNECTSTATE_CLASS.WTSActive &&
            string.Equals(inputDesktopName, "Default", StringComparison.OrdinalIgnoreCase))
        {
            return sessionFlags == (int)PInvoke.WTS_SESSIONSTATE_LOCK ? null : false;
        }

        if (sessionState == WTS_CONNECTSTATE_CLASS.WTSActive &&
            (string.Equals(inputDesktopName, "Winlogon", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(inputDesktopName, "Disconnect", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (sessionFlags == (int)PInvoke.WTS_SESSIONSTATE_LOCK)
        {
            return true;
        }

        return null;
    }

    private static string? TryGetInputDesktopName()
    {
        try
        {
            using var desktop = PInvoke.OpenInputDesktop_SafeHandle(
                (DESKTOP_CONTROL_FLAGS)0,
                false,
                (DESKTOP_ACCESS_FLAGS)0x10000000);
            if (desktop.IsInvalid)
            {
                return null;
            }

            Span<byte> buffer = stackalloc byte[512];
            if (!PInvoke.GetUserObjectInformation(
                    desktop,
                    USER_OBJECT_INFORMATION_INDEX.UOI_NAME,
                    buffer,
                    out _))
            {
                return null;
            }

            var chars = MemoryMarshal.Cast<byte, char>(buffer);
            int length = chars.IndexOf('\0');
            return new string(length >= 0 ? chars[..length] : chars);
        }
        catch
        {
            return null;
        }
    }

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
