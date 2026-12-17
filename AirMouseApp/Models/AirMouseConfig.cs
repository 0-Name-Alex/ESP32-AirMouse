using System;
using System.Collections.Generic;

namespace AirMouseApp.Models;

public enum SwitchAction : byte
{
    Disabled      = 0,
    MouseLeft     = 1,
    MouseRight    = 2,
    MouseMiddle   = 3,
    MouseBack     = 4,
    MouseForward  = 5,
    Clutch        = 6,
    DpiCycle      = 7,
    RecenterBias  = 8,
    ScrollUp      = 9,
    ScrollDown    = 10,
    VolUp         = 11,
    VolDown       = 12,
    Mute          = 13,
    PlayPause     = 14,
    NextTrack     = 15,
    PrevTrack     = 16,
    SlideNext     = 17,
    SlidePrev     = 18,
    AltTab        = 19,
    WinD          = 20,
    Copy          = 21,
    Paste         = 22,
    Esc           = 23,
    Space         = 24,
    SetZeroGrip   = 25,
    SleepNow      = 26,
    ToggleMacro   = 27,
    Cut           = 28,
    Undo          = 29,
    Redo          = 30,
    Save          = 31,
    SelectAll     = 32,
    Enter         = 33,
    Backspace     = 34,
    Screenshot    = 35,
    WinTab        = 36,
    ToggleDwell   = 37,
    DoubleClick   = 38
}

[Flags]
public enum ConfigFlags : byte
{
    None            = 0,
    InvertX         = 1 << 0,
    InvertY         = 1 << 1,
    InvertWheel     = 1 << 2,
    Accel           = 1 << 3,
    RollComp        = 1 << 4,
    MacroModeActive = 1 << 5,
    MacroPauseMouse = 1 << 6,
    ClickAssist     = 1 << 7
}

public sealed record ActionOption(SwitchAction Action, string Label);

public sealed class AirMouseConfig
{
    public const byte MagicByte = 0xA5;
    public const byte ProtocolVersion = 2;
    public const int PacketSize = 20;

    public byte SensNormal100 { get; set; } = 45;
    public byte SensFine100 { get; set; } = 20;
    public byte SensFast100 { get; set; } = 75;
    public byte ActiveDpiIdx { get; set; } = 0;
    public byte Deadzone10 { get; set; } = 30;
    public ConfigFlags Flags { get; set; } =
        ConfigFlags.Accel | ConfigFlags.RollComp | ConfigFlags.MacroPauseMouse | ConfigFlags.ClickAssist;

    // [0..5] = B1..B6; [6] = mountTwist15; [7] = sleepMinutes; [8] = dwell100ms
    public byte[] RawSlots { get; set; } =
    [
        (byte)SwitchAction.MouseLeft,
        (byte)SwitchAction.MouseRight,
        (byte)SwitchAction.Clutch,
        (byte)SwitchAction.DpiCycle,
        (byte)SwitchAction.MouseBack,
        (byte)SwitchAction.MouseForward,
        0,  // mountTwist15 (0 deg)
        3,  // sleepMinutes (3 min)
        0   // dwell100ms (0=Off)
    ];

    public byte[] MacroSlots { get; set; } =
    [
        (byte)SwitchAction.Copy,
        (byte)SwitchAction.Paste,
        (byte)SwitchAction.Undo,
        (byte)SwitchAction.Save,
        (byte)SwitchAction.PlayPause,
        (byte)SwitchAction.Screenshot
    ];

    public SwitchAction GetButtonAction(int index) =>
        Enum.IsDefined(typeof(SwitchAction), RawSlots[index])
            ? (SwitchAction)RawSlots[index]
            : SwitchAction.Disabled;

    public void SetButtonAction(int index, SwitchAction act) => RawSlots[index] = (byte)act;

    public SwitchAction GetMacroAction(int index) =>
        Enum.IsDefined(typeof(SwitchAction), MacroSlots[index])
            ? (SwitchAction)MacroSlots[index]
            : SwitchAction.Disabled;

    public void SetMacroAction(int index, SwitchAction act) => MacroSlots[index] = (byte)act;

    public byte MountTwist15
    {
        get => RawSlots[6] > 23 ? (byte)0 : RawSlots[6];
        set => RawSlots[6] = value > 23 ? (byte)0 : value;
    }

    public byte SleepMinutes
    {
        get => RawSlots[7] > 60 ? (byte)3 : RawSlots[7];
        set => RawSlots[7] = value > 60 ? (byte)3 : value;
    }

    public byte Dwell100ms
    {
        get => RawSlots[8] > 30 ? (byte)0 : RawSlots[8];
        set => RawSlots[8] = value > 30 ? (byte)0 : value;
    }

    public byte FwMajor { get; set; } = 2;
    public byte FwMinor { get; set; } = 7;

    public byte[] ToBytes()
    {
        var buf = new byte[PacketSize];
        buf[0] = MagicByte;
        buf[1] = ProtocolVersion;
        buf[2] = Math.Clamp(SensNormal100, (byte)5, (byte)200);
        buf[3] = Math.Clamp(SensFine100, (byte)5, (byte)200);
        buf[4] = Math.Clamp(SensFast100, (byte)5, (byte)200);
        buf[5] = ActiveDpiIdx > 2 ? (byte)0 : ActiveDpiIdx;
        buf[6] = Math.Clamp(Deadzone10, (byte)0, (byte)100);
        buf[7] = (byte)Flags;
        for (int i = 0; i < 9; i++)
        {
            buf[8 + i] = RawSlots[i];
        }
        buf[17] = FwMajor;
        buf[18] = FwMinor;

        byte xor = 0;
        for (int i = 0; i < PacketSize - 1; i++)
        {
            xor ^= buf[i];
        }
        buf[19] = xor;
        return buf;
    }

    public static bool TryParse(byte[] data, out AirMouseConfig config)
    {
        config = new AirMouseConfig();
        if (data.Length != PacketSize) return false;
        if (data[0] != MagicByte || data[1] != ProtocolVersion) return false;

        byte xor = 0;
        for (int i = 0; i < PacketSize - 1; i++)
        {
            xor ^= data[i];
        }
        if (xor != data[19]) return false;

        config.SensNormal100 = data[2];
        config.SensFine100 = data[3];
        config.SensFast100 = data[4];
        config.ActiveDpiIdx = data[5] > 2 ? (byte)0 : data[5];
        config.Deadzone10 = data[6];
        config.Flags = (ConfigFlags)data[7];
        for (int i = 0; i < 9; i++)
        {
            config.RawSlots[i] = data[8 + i];
        }
        config.FwMajor = data[17];
        config.FwMinor = data[18];
        return true;
    }

    public static IReadOnlyList<ActionOption> AllActions { get; } =
    [
        new(SwitchAction.MouseLeft,    "Mouse: Left Click"),
        new(SwitchAction.MouseRight,   "Mouse: Right Click"),
        new(SwitchAction.MouseMiddle,  "Mouse: Middle Click"),
        new(SwitchAction.DoubleClick,  "Mouse: Double-Click (1 Press)"),
        new(SwitchAction.MouseBack,    "Mouse: Back"),
        new(SwitchAction.MouseForward, "Mouse: Forward"),
        new(SwitchAction.ScrollUp,     "Mouse: Scroll Up"),
        new(SwitchAction.ScrollDown,   "Mouse: Scroll Down"),
        new(SwitchAction.Clutch,       "Air Mouse: Clutch (Pause Cursor)"),
        new(SwitchAction.DpiCycle,     "Air Mouse: Cycle DPI Speed"),
        new(SwitchAction.SetZeroGrip,  "Air Mouse: Set Current Grip = Zero"),
        new(SwitchAction.RecenterBias, "Air Mouse: Recenter Gyro Bias"),
        new(SwitchAction.ToggleMacro,  "Mode: Toggle Air Mouse <-> Macro Pad"),
        new(SwitchAction.ToggleDwell,  "Assist: Toggle Dwell Auto-Click"),
        new(SwitchAction.SleepNow,     "Power: Enter Deep Sleep"),
        new(SwitchAction.Copy,         "Macro: Copy (Ctrl + C)"),
        new(SwitchAction.Paste,        "Macro: Paste (Ctrl + V)"),
        new(SwitchAction.Cut,          "Macro: Cut (Ctrl + X)"),
        new(SwitchAction.Undo,         "Macro: Undo (Ctrl + Z)"),
        new(SwitchAction.Redo,         "Macro: Redo (Ctrl + Y)"),
        new(SwitchAction.Save,         "Macro: Save (Ctrl + S)"),
        new(SwitchAction.SelectAll,    "Macro: Select All (Ctrl + A)"),
        new(SwitchAction.Screenshot,   "Macro: Screenshot (Win + Shift + S)"),
        new(SwitchAction.WinTab,       "Macro: Task View (Win + Tab)"),
        new(SwitchAction.AltTab,       "Macro: Switch Window (Alt + Tab)"),
        new(SwitchAction.WinD,         "Macro: Show Desktop (Win + D)"),
        new(SwitchAction.VolUp,        "Media: Volume Up"),
        new(SwitchAction.VolDown,      "Media: Volume Down"),
        new(SwitchAction.Mute,         "Media: Mute"),
        new(SwitchAction.PlayPause,    "Media: Play / Pause"),
        new(SwitchAction.NextTrack,    "Media: Next Track"),
        new(SwitchAction.PrevTrack,    "Media: Previous Track"),
        new(SwitchAction.SlideNext,    "Slides: Next (Right Arrow)"),
        new(SwitchAction.SlidePrev,    "Slides: Previous (Left Arrow)"),
        new(SwitchAction.Enter,        "Key: Enter"),
        new(SwitchAction.Backspace,    "Key: Backspace"),
        new(SwitchAction.Esc,          "Key: Escape"),
        new(SwitchAction.Space,        "Key: Space"),
        new(SwitchAction.Disabled,     "Disabled")
    ];
}
