using System.Runtime.InteropServices;
using Microsoft.UI.Input;

namespace WinPDF.Helpers;

/// <summary>
/// Tracks live Raw HID pen digitizer switch states (<c>InRange</c>, <c>Tip</c>, <c>Barrel</c>,
/// <c>Invert</c>, <c>Eraser</c>) so mid-hover button presses can be detected immediately even when
/// Windows <c>win32k</c> latches <c>IsInverted</c> until the pen leaves proximity range.
/// </summary>
public sealed class PenRawHidState
{
    /// <summary>Gets a value indicating whether at least one Raw HID pen report has been received.</summary>
    public bool HasReports { get; private set; }

    /// <summary>Gets the <see cref="Environment.TickCount64"/> timestamp of the most recent Raw HID pen report.</summary>
    public long LastReportTick { get; private set; }

    /// <summary>Gets a value indicating whether the pen is currently in digitizer hover/contact range.</summary>
    public bool InRange { get; private set; }

    /// <summary>Gets a value indicating whether the pen tip is physically pressed against the digitizer.</summary>
    public bool TipDown { get; private set; }

    /// <summary>Gets a value indicating whether the side/barrel switch is pressed in Raw HID.</summary>
    public bool BarrelDown { get; private set; }

    /// <summary>Gets a value indicating whether the invert switch is active in Raw HID.</summary>
    public bool InvertDown { get; private set; }

    /// <summary>Gets a value indicating whether the eraser switch is active in Raw HID.</summary>
    public bool EraserDown { get; private set; }

    /// <summary>
    /// Gets a value indicating whether a switch state transition was observed while two consecutive
    /// Raw HID reports remained <c>InRange == true</c>.
    /// </summary>
    public bool ObservedLiveSwitchToggleInRange { get; private set; }

    /// <summary>Gets a value indicating whether any Raw HID eraser-related switch is currently active.</summary>
    public bool IsAnyEraserSwitchDown => BarrelDown || InvertDown || EraserDown;

    /// <summary>
    /// Updates the tracked Raw HID state from a parsed HID digitizer report.
    /// </summary>
    /// <returns><see langword="true"/> if the combined eraser switch state (<see cref="IsAnyEraserSwitchDown"/>) changed.</returns>
    public bool UpdateFromHidUsages(
        bool inRange,
        bool tipDown,
        bool barrelDown,
        bool invertDown,
        bool eraserDown,
        long nowTick)
    {
        bool prevEraser = IsAnyEraserSwitchDown;
        bool wasInRange = HasReports && InRange;
        bool nextEraser = barrelDown || invertDown || eraserDown;

        if (wasInRange && inRange && prevEraser != nextEraser)
        {
            ObservedLiveSwitchToggleInRange = true;
        }

        HasReports = true;
        LastReportTick = nowTick;
        InRange = inRange;
        TipDown = tipDown;
        BarrelDown = barrelDown;
        InvertDown = invertDown;
        EraserDown = eraserDown;

        return prevEraser != nextEraser;
    }

    /// <summary>
    /// Resets the tracked Raw HID state (for example when the window loses focus).
    /// </summary>
    public void Reset()
    {
        HasReports = false;
        LastReportTick = 0;
        InRange = false;
        TipDown = false;
        BarrelDown = false;
        InvertDown = false;
        EraserDown = false;
        ObservedLiveSwitchToggleInRange = false;
    }
}

/// <summary>
/// Resolves whether a stylus <see cref="PointerPoint"/> is currently operating in eraser mode,
/// combining WinUI <see cref="PointerPointProperties"/>, Win32 <c>GetPointerPenInfo</c> flags,
/// and live Raw HID digitizer switch states.
/// </summary>
public static class PenEraserStateResolver
{
    internal const uint PEN_FLAG_BARREL = 0x00000001;
    internal const uint PEN_FLAG_INVERTED = 0x00000002;
    internal const uint PEN_FLAG_ERASER = 0x00000004;
    internal const uint POINTER_FLAG_SECONDBUTTON = 0x00000020;

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public WIN32_POINT ptPixelLocation;
        public WIN32_POINT ptHimetricLocation;
        public WIN32_POINT ptPixelLocationRaw;
        public WIN32_POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerPenInfo(uint pointerId, out POINTER_PEN_INFO penInfo);

    /// <summary>
    /// Shared Raw HID pen state updated by the active window's <c>WM_INPUT</c> hook.
    /// </summary>
    public static PenRawHidState SharedRawHidState { get; } = new();

    /// <summary>
    /// Resolves whether a stylus <see cref="PointerPoint"/> should be treated as an eraser
    /// during both hover and contact.
    /// </summary>
    /// <param name="pt">WinUI pointer point.</param>
    /// <param name="rawHid">Optional Raw HID state tracker (defaults to <see cref="SharedRawHidState"/> when <see langword="null"/>).</param>
    /// <returns><see langword="true"/> if eraser mode is active.</returns>
    public static bool ResolveIsEraser(PointerPoint pt, PenRawHidState? rawHid = null)
    {
        if (pt is null || pt.PointerDeviceType != PointerDeviceType.Pen)
        {
            return false;
        }

        uint win32PenFlags = 0;
        uint win32PointerFlags = 0;
        try
        {
            if (GetPointerPenInfo(pt.PointerId, out POINTER_PEN_INFO penInfo))
            {
                win32PenFlags = penInfo.penFlags;
                win32PointerFlags = penInfo.pointerInfo.pointerFlags;
            }
        }
        catch
        {
        }

        PointerPointProperties props = pt.Properties;
        return ResolveIsEraser(
            props.IsEraser,
            props.IsInverted,
            props.IsBarrelButtonPressed,
            props.IsRightButtonPressed,
            win32PenFlags,
            win32PointerFlags,
            rawHid ?? SharedRawHidState,
            Environment.TickCount64);
    }

    /// <summary>
    /// Pure resolution function combining WinUI pointer properties, Win32 pen flags, and Raw HID switch states.
    /// </summary>
    public static bool ResolveIsEraser(
        bool propIsEraser,
        bool propIsInverted,
        bool propIsBarrelPressed,
        bool propIsRightPressed,
        uint win32PenFlags,
        uint win32PointerFlags,
        PenRawHidState? rawHid,
        long nowTick)
    {
        if (rawHid is { HasReports: true, InRange: true } && (nowTick - rawHid.LastReportTick) <= 150)
        {
            bool hidEraser = rawHid.IsAnyEraserSwitchDown;
            if (rawHid.ObservedLiveSwitchToggleInRange)
            {
                return hidEraser;
            }

            if (hidEraser)
            {
                return true;
            }
        }

        if (propIsEraser || propIsInverted || propIsBarrelPressed || propIsRightPressed)
        {
            return true;
        }

        if ((win32PenFlags & (PEN_FLAG_BARREL | PEN_FLAG_INVERTED | PEN_FLAG_ERASER)) != 0)
        {
            return true;
        }

        if ((win32PointerFlags & POINTER_FLAG_SECONDBUTTON) != 0)
        {
            return true;
        }

        return false;
    }
}
