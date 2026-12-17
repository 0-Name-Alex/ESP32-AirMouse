using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using AirMouseApp.Models;
using AirMouseApp.Services;
using Microsoft.Win32;

namespace AirMouseApp;

public partial class MainWindow : Window
{
    private readonly AirMouseBleService _ble = new();
    private readonly ComboBox[] _actionCombos = new ComboBox[6];
    private readonly ComboBox[] _macroCombos = new ComboBox[6];
    private readonly Border[] _mouseRowBorders = new Border[6];
    private readonly Border[] _macroRowBorders = new Border[6];
    private readonly Border[] _mousePressPills = new Border[6];
    private readonly Border[] _macroPressPills = new Border[6];
    private readonly Border[] _liveChips = new Border[6];
    private readonly TextBlock[] _liveChipTexts = new TextBlock[6];
    private CancellationTokenSource? _otaCts;
    private bool _suppressSliderEvents = true;
    private bool _macroModeActive;
    private byte _lastBtnMask = 0xFF;
    private bool _lastModeState;
    private bool _lastDwellState;

    private static readonly Brush IdleRowBg = Freeze(new SolidColorBrush(Color.FromRgb(0x0E, 0x13, 0x1D)));
    private static readonly Brush IdleRowBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0x2A, 0x3A)));
    private static readonly Brush MouseActiveBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x2A, 0x3F)));
    private static readonly Brush MouseActiveBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)));
    private static readonly Brush MacroActiveBg = Freeze(new SolidColorBrush(Color.FromRgb(0x27, 0x18, 0x42)));
    private static readonly Brush MacroActiveBorder = Freeze(new SolidColorBrush(Color.FromRgb(0xC0, 0x84, 0xFC)));
    private static readonly Brush ChipIdleText = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x9A, 0xB5)));
    private static readonly Brush DarkPillText = Freeze(new SolidColorBrush(Color.FromRgb(0x0B, 0x10, 0x1B)));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDarkTitleBar();
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkMode = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int captionColor = 0x00140E0B; // BGR for #0B0E14
            _ = DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int)); // DWMWA_CAPTION_COLOR
            int borderColor = 0x003A2A22; // BGR for #222A3A
            _ = DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(int)); // DWMWA_BORDER_COLOR
            int textColor = 0x00F8EEE8; // BGR for #E8EEF8
            _ = DwmSetWindowAttribute(hwnd, 36, ref textColor, sizeof(int)); // DWMWA_TEXT_COLOR
        }
        catch
        {
            // Ignore on older Windows versions that do not support DWM caption color attributes.
        }
    }

    private sealed record ByteOption(byte Value, string Label);

    private static readonly (string Title, string PinNote)[] InputSlots =
    [
        ("Button 1", "GPIO 13 — Top tactile switch"),
        ("Button 2", "GPIO 19"),
        ("Button 3", "GPIO 27"),
        ("Button 4", "GPIO 25 — Also wakes from Deep Sleep (Hold B3+B4 1.5s to sleep)"),
        ("Button 5", "GPIO 23"),
        ("Button 6", "GPIO 18 — Bottom tactile switch (Hold B5+B6 1s = Macro Mode)")
    ];

    private static readonly IReadOnlyList<ByteOption> SleepOptions =
    [
        new(0,  "Never (Off)"),
        new(1,  "1 minute"),
        new(3,  "3 minutes"),
        new(5,  "5 minutes"),
        new(10, "10 minutes"),
        new(15, "15 minutes"),
        new(30, "30 minutes")
    ];

    private static readonly IReadOnlyList<ByteOption> DwellOptions =
    [
        new(0,  "Off (Manual)"),
        new(6,  "0.6 sec"),
        new(8,  "0.8 sec"),
        new(10, "1.0 sec"),
        new(12, "1.2 sec"),
        new(15, "1.5 sec")
    ];

    private static readonly IReadOnlyList<ByteOption> TwistOptions =
        Enumerable.Range(0, 24).Select(i => new ByteOption((byte)i, $"{i * 15}°")).ToList();

    public MainWindow()
    {
        InitializeComponent();
        BuildButtonMappingRows(MappingsPanel, _actionCombos, _mouseRowBorders, _mousePressPills);
        BuildButtonMappingRows(MacroMappingsPanel, _macroCombos, _macroRowBorders, _macroPressPills);
        BuildLiveButtonStrip();
        MountTwistCombo.ItemsSource = TwistOptions;
        MountTwistCombo.DisplayMemberPath = "Label";
        MountTwistCombo.SelectedValuePath = "Value";

        SleepCombo.ItemsSource = SleepOptions;
        SleepCombo.DisplayMemberPath = "Label";
        SleepCombo.SelectedValuePath = "Value";

        DwellCombo.ItemsSource = DwellOptions;
        DwellCombo.DisplayMemberPath = "Label";
        DwellCombo.SelectedValuePath = "Value";

        ApplyConfigToUi(new AirMouseConfig());
        ApplyMacroSlotsToUi(new AirMouseConfig().MacroSlots);

        string defaultBin = @"D:\Projects\ESP32-AirMouse\build\ESP32_AirMouse.ino.bin";
        if (File.Exists(defaultBin))
        {
            OtaPathBox.Text = defaultBin;
        }

        _ble.ConnectionStatusChanged += connected => Dispatcher.Invoke(() => UpdateConnectionBadge(connected));
        _ble.ConfigNotificationReceived += cfg => Dispatcher.Invoke(() => ApplyConfigToUi(cfg));
        _ble.MacroConfigReceived += (macros, macroMode) => Dispatcher.Invoke(() =>
        {
            ApplyMacroSlotsToUi(macros);
            UpdateModeVisuals(macroMode);
        });
        _ble.CalStatusReceived += code => Dispatcher.Invoke(() =>
        {
            if (code == 1) SetLog("Step 2: Smoothly tilt the mouse nose UP once now (within 3s)...");
            else if (code == 2)
            {
                Mouse3D.ResetYawOffset();
                MountTwistCombo.SelectedValue = (byte)0;
                SetLog("Aligned Forward / Pitch / Roll axes cleanly to your hand and saved to flash!");
            }
            else if (code == 3)
            {
                SetLog("Tilt calibration timed out — click '2. Align Tilt Up' and pitch the nose UP smoothly.");
            }
        });
        _ble.TelemetryReceived += sample => Dispatcher.Invoke(() =>
        {
            Mouse3D.UpdateOrientation(sample.Pitch, sample.Roll, sample.Yaw, sample.ClutchHeld, sample.PhysBtnMask);
            UpdateLiveButtonsAndMode(sample.PhysBtnMask, sample.MacroMode, sample.DwellOn);
        });
        _ble.LogMessage += msg => Dispatcher.Invoke(() => SetLog(msg));

        Loaded += async (_, _) => await ScanDevicesAsync(autoConnectPaired: true);
        Closed += (_, _) =>
        {
            _otaCts?.Cancel();
            _ble.Dispose();
        };
    }

    private void BuildLiveButtonStrip()
    {
        LiveButtonsGrid.Children.Clear();
        for (int i = 0; i < 6; i++)
        {
            var txt = new TextBlock
            {
                Text = $"B{i + 1}",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ChipIdleText,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var chip = new Border
            {
                Background = IdleRowBg,
                BorderBrush = IdleRowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 5, 6, 5),
                Margin = new Thickness(i == 0 ? 0 : 3, 0, i == 5 ? 0 : 3, 0),
                Child = txt
            };
            _liveChips[i] = chip;
            _liveChipTexts[i] = txt;
            LiveButtonsGrid.Children.Add(chip);
        }
    }

    private void BuildButtonMappingRows(StackPanel host, ComboBox[] combos, Border[] borders, Border[] pills)
    {
        host.Children.Clear();
        for (int i = 0; i < InputSlots.Length; i++)
        {
            var rowBorder = new Border
            {
                Background = IdleRowBg,
                BorderBrush = IdleRowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(13, 9, 13, 9),
                Margin = new Thickness(0, 0, 6, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(255) });

            var labelRow = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
            titleLine.Children.Add(new TextBlock
            {
                Text = InputSlots[i].Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13
            });

            var pressPill = new Border
            {
                Background = MouseActiveBorder,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = "PRESSED",
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = DarkPillText
                }
            };
            titleLine.Children.Add(pressPill);
            labelRow.Children.Add(titleLine);

            labelRow.Children.Add(new TextBlock
            {
                Text = InputSlots[i].PinNote,
                FontSize = 11,
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            Grid.SetColumn(labelRow, 0);

            var combo = new ComboBox
            {
                ItemsSource = AirMouseConfig.AllActions,
                DisplayMemberPath = "Label",
                SelectedValuePath = "Action",
                Height = 32,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(combo, 1);

            grid.Children.Add(labelRow);
            grid.Children.Add(combo);
            rowBorder.Child = grid;
            host.Children.Add(rowBorder);
            combos[i] = combo;
            borders[i] = rowBorder;
            pills[i] = pressPill;
        }
    }

    private void UpdateLiveButtonsAndMode(byte btnMask, bool macroMode, bool dwellOn)
    {
        if (dwellOn != _lastDwellState)
        {
            _lastDwellState = dwellOn;
            UpdateDwellButtonVisual(dwellOn);
        }
        if (btnMask == _lastBtnMask && macroMode == _lastModeState) return;
        _lastBtnMask = btnMask;
        _lastModeState = macroMode;

        UpdateModeVisuals(macroMode);

        Brush activeBg = macroMode ? MacroActiveBg : MouseActiveBg;
        Brush activeBorder = macroMode ? MacroActiveBorder : MouseActiveBorder;

        for (int i = 0; i < 6; i++)
        {
            bool pressed = (btnMask & (1 << i)) != 0;

            _liveChips[i].Background = pressed ? activeBorder : IdleRowBg;
            _liveChips[i].BorderBrush = pressed ? activeBorder : IdleRowBorder;
            _liveChipTexts[i].Foreground = pressed ? DarkPillText : ChipIdleText;
            _liveChipTexts[i].Text = pressed ? $"B{i + 1} ON" : $"B{i + 1}";

            _mouseRowBorders[i].Background = pressed ? activeBg : IdleRowBg;
            _mouseRowBorders[i].BorderBrush = pressed ? activeBorder : IdleRowBorder;
            _mousePressPills[i].Background = activeBorder;
            _mousePressPills[i].Visibility = pressed ? Visibility.Visible : Visibility.Collapsed;

            _macroRowBorders[i].Background = pressed ? activeBg : IdleRowBg;
            _macroRowBorders[i].BorderBrush = pressed ? activeBorder : IdleRowBorder;
            _macroPressPills[i].Background = activeBorder;
            _macroPressPills[i].Visibility = pressed ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateModeVisuals(bool macroMode)
    {
        _macroModeActive = macroMode;
        if (macroMode)
        {
            ModeBadge.Background = MacroActiveBg;
            ModeBadge.BorderBrush = MacroActiveBorder;
            ModeBadgeText.Text = "Macro Pad Mode";
            ModeBadgeText.Foreground = MacroActiveBorder;
            ModeSwitchBtn.Content = "Switch to Air Mouse";
        }
        else
        {
            ModeBadge.Background = MouseActiveBg;
            ModeBadge.BorderBrush = MouseActiveBorder;
            ModeBadgeText.Text = "Air Mouse Mode";
            ModeBadgeText.Foreground = MouseActiveBorder;
            ModeSwitchBtn.Content = "Switch to Macro Pad";
        }
    }

    private void UpdateDwellButtonVisual(bool dwellOn)
    {
        _lastDwellState = dwellOn;
        if (dwellOn)
        {
            DwellQuickBtn.Style = (Style)FindResource("PrimaryButton");
            DwellQuickBtn.Content = "Dwell Click: ON";
        }
        else
        {
            DwellQuickBtn.Style = (Style)FindResource("SecondaryButton");
            DwellQuickBtn.Content = "Dwell Click: OFF";
        }
    }

    private void ApplyConfigToUi(AirMouseConfig cfg)
    {
        _suppressSliderEvents = true;
        SensNormalSlider.Value = cfg.SensNormal100;
        SensFineSlider.Value = cfg.SensFine100;
        SensFastSlider.Value = cfg.SensFast100;
        DeadzoneSlider.Value = cfg.Deadzone10;
        ActiveDpiCombo.SelectedIndex = Math.Clamp((int)cfg.ActiveDpiIdx, 0, 2);

        InvertXCheck.IsChecked = cfg.Flags.HasFlag(ConfigFlags.InvertX);
        InvertYCheck.IsChecked = cfg.Flags.HasFlag(ConfigFlags.InvertY);
        InvertWheelCheck.IsChecked = cfg.Flags.HasFlag(ConfigFlags.InvertWheel);
        AccelCheck.IsChecked = cfg.Flags.HasFlag(ConfigFlags.Accel);
        RollCompCheck.IsChecked = cfg.Flags.HasFlag(ConfigFlags.RollComp);
        ClickAssistCheck.IsChecked = cfg.Flags.HasFlag(ConfigFlags.ClickAssist);
        MacroPauseCheck.IsChecked = cfg.Flags.HasFlag(ConfigFlags.MacroPauseMouse);
        UpdateModeVisuals(cfg.Flags.HasFlag(ConfigFlags.MacroModeActive));

        for (int i = 0; i < 6; i++)
        {
            _actionCombos[i].SelectedValue = cfg.GetButtonAction(i);
        }

        MountTwistCombo.SelectedValue = cfg.MountTwist15;
        SleepCombo.SelectedValue = SleepOptions.Any(o => o.Value == cfg.SleepMinutes)
            ? cfg.SleepMinutes
            : (byte)3;
        DwellCombo.SelectedValue = DwellOptions.Any(o => o.Value == cfg.Dwell100ms)
            ? cfg.Dwell100ms
            : (byte)0;
        UpdateDwellButtonVisual(cfg.Dwell100ms > 0);

        FwBadgeText.Text = $"FW v{cfg.FwMajor}.{cfg.FwMinor}";
        _suppressSliderEvents = false;
        UpdateSliderLabels();
    }

    private void ApplyMacroSlotsToUi(byte[] slots)
    {
        for (int i = 0; i < 6 && i < slots.Length; i++)
        {
            var act = Enum.IsDefined(typeof(SwitchAction), slots[i])
                ? (SwitchAction)slots[i]
                : SwitchAction.Disabled;
            _macroCombos[i].SelectedValue = act;
        }
    }

    private byte[] ReadMacroSlotsFromUi()
    {
        var slots = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            slots[i] = _macroCombos[i].SelectedValue is SwitchAction sel ? (byte)sel : (byte)SwitchAction.Disabled;
        }
        return slots;
    }

    private AirMouseConfig ReadConfigFromUi()
    {
        var flags = ConfigFlags.None;
        if (InvertXCheck.IsChecked == true) flags |= ConfigFlags.InvertX;
        if (InvertYCheck.IsChecked == true) flags |= ConfigFlags.InvertY;
        if (InvertWheelCheck.IsChecked == true) flags |= ConfigFlags.InvertWheel;
        if (AccelCheck.IsChecked == true) flags |= ConfigFlags.Accel;
        if (RollCompCheck.IsChecked == true) flags |= ConfigFlags.RollComp;
        if (_macroModeActive) flags |= ConfigFlags.MacroModeActive;
        if (MacroPauseCheck.IsChecked == true) flags |= ConfigFlags.MacroPauseMouse;
        if (ClickAssistCheck.IsChecked == true) flags |= ConfigFlags.ClickAssist;

        var cfg = new AirMouseConfig
        {
            SensNormal100 = (byte)SensNormalSlider.Value,
            SensFine100 = (byte)SensFineSlider.Value,
            SensFast100 = (byte)SensFastSlider.Value,
            ActiveDpiIdx = (byte)Math.Clamp(ActiveDpiCombo.SelectedIndex, 0, 2),
            Deadzone10 = (byte)DeadzoneSlider.Value,
            Flags = flags
        };

        for (int i = 0; i < 6; i++)
        {
            var act = _actionCombos[i].SelectedValue is SwitchAction selected
                ? selected
                : SwitchAction.Disabled;
            cfg.SetButtonAction(i, act);
        }

        cfg.MountTwist15 = MountTwistCombo.SelectedValue is byte tw ? tw : (byte)0;
        cfg.SleepMinutes = SleepCombo.SelectedValue is byte sm ? sm : (byte)3;
        cfg.Dwell100ms = DwellCombo.SelectedValue is byte dw ? dw : (byte)0;
        return cfg;
    }

    private void UpdateSliderLabels()
    {
        if (SensNormalSlider == null || SensFineSlider == null || SensFastSlider == null || DeadzoneSlider == null ||
            SensNormalVal == null || SensFineVal == null || SensFastVal == null || DeadzoneVal == null)
        {
            return;
        }
        SensNormalVal.Text = (SensNormalSlider.Value / 100.0).ToString("0.00");
        SensFineVal.Text = (SensFineSlider.Value / 100.0).ToString("0.00");
        SensFastVal.Text = (SensFastSlider.Value / 100.0).ToString("0.00");
        DeadzoneVal.Text = (DeadzoneSlider.Value / 10.0).ToString("0.0");
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressSliderEvents && IsLoaded) UpdateSliderLabels();
    }

    private void SelectTab(Button activeBtn, ScrollViewer activeView)
    {
        SwitchesView.Visibility = activeView == SwitchesView ? Visibility.Visible : Visibility.Collapsed;
        MacroView.Visibility = activeView == MacroView ? Visibility.Visible : Visibility.Collapsed;
        TuningView.Visibility = activeView == TuningView ? Visibility.Visible : Visibility.Collapsed;

        Button[] tabs = [TabSwitchesBtn, TabMacroBtn, TabTuningBtn];
        foreach (var btn in tabs)
        {
            bool isActive = btn == activeBtn;
            btn.Style = (Style)FindResource(isActive ? "PrimaryButton" : "SecondaryButton");
            if (isActive)
            {
                btn.ClearValue(BackgroundProperty);
                btn.ClearValue(BorderThicknessProperty);
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.BorderThickness = new Thickness(0);
            }
        }
    }

    private void TabSwitchesBtn_Click(object sender, RoutedEventArgs e) => SelectTab(TabSwitchesBtn, SwitchesView);
    private void TabMacroBtn_Click(object sender, RoutedEventArgs e) => SelectTab(TabMacroBtn, MacroView);
    private void TabTuningBtn_Click(object sender, RoutedEventArgs e) => SelectTab(TabTuningBtn, TuningView);

    private async void ModeSwitchBtn_Click(object sender, RoutedEventArgs e)
    {
        bool nextMode = !_macroModeActive;
        bool ok = await _ble.SetModeAsync(nextMode);
        if (ok)
        {
            UpdateModeVisuals(nextMode);
            if (nextMode) SelectTab(TabMacroBtn, MacroView);
            else SelectTab(TabSwitchesBtn, SwitchesView);
            SetLog(nextMode ? "Switched to Macro Pad Mode." : "Switched to Air Mouse Mode.");
        }
        else
        {
            SetLog("Connect Air Mouse first (requires v2.4 firmware).");
        }
    }

    private async Task ScanDevicesAsync(bool autoConnectPaired = false)
    {
        ScanBtn.IsEnabled = false;
        SetLog("Scanning for ESP32 Air Mouse over BLE...");
        try
        {
            var found = await _ble.ScanDevicesAsync(TimeSpan.FromSeconds(3));
            DeviceCombo.ItemsSource = found;
            if (found.Count > 0)
            {
                DeviceCombo.SelectedIndex = 0;
                SetLog($"Found {found.Count} device(s): {found[0].DisplayLabel}");
                if (autoConnectPaired && found[0].IsPaired)
                {
                    await ConnectSelectedAsync(false);
                }
            }
            else
            {
                SetLog("No ESP32 Air Mouse found. Make sure it is awake (press Button 3 if sleeping).");
            }
        }
        catch (Exception ex)
        {
            SetLog($"Scan error: {ex.Message}");
        }
        finally
        {
            ScanBtn.IsEnabled = true;
        }
    }

    private async Task ConnectSelectedAsync(bool forceRepair)
    {
        if (DeviceCombo.SelectedItem is not DiscoveredAirMouse dev)
        {
            SetLog("Select an ESP32 Air Mouse device first (click Scan BLE).");
            return;
        }

        SetBusy(true);
        SetLog(forceRepair ? $"Re-pairing {dev.Name}..." : $"Connecting to {dev.Name}...");
        try
        {
            var (ok, cfg, batt, msg) = await _ble.ConnectAsync(dev.Address, forceRepair);
            SetLog(msg);
            if (ok)
            {
                if (cfg != null) ApplyConfigToUi(cfg);
                BatteryBadgeText.Text = batt.HasValue ? $"Battery {batt.Value}%" : "Battery --";
                UpdateConnectionBadge(_ble.IsConnected);
            }
        }
        catch (Exception ex)
        {
            SetLog($"Connection failed: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void UpdateConnectionBadge(bool connected)
    {
        Mouse3D.SetLiveMode(connected, _ble.HasTelemetryService);
        if (connected)
        {
            StatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x33, 0x24));
            StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x52, 0x38));
            StatusDot.Fill = (Brush)FindResource("SuccessBrush");
            StatusBadgeText.Text = _ble.HasConfigService ? "Connected (Full)" : "Connected (HID Only)";
            StatusBadgeText.Foreground = (Brush)FindResource("SuccessBrush");
            DisconnectBtn.IsEnabled = true;
        }
        else
        {
            StatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x26, 0x21, 0x16));
            StatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x31, 0x1B));
            StatusDot.Fill = (Brush)FindResource("WarnBrush");
            StatusBadgeText.Text = "Disconnected";
            StatusBadgeText.Foreground = (Brush)FindResource("WarnBrush");
            DisconnectBtn.IsEnabled = false;
        }
    }

    private void SetBusy(bool busy)
    {
        ScanBtn.IsEnabled = !busy;
        ConnectBtn.IsEnabled = !busy;
        RepairBtn.IsEnabled = !busy;
        SaveConfigBtn.IsEnabled = !busy;
        FlashOtaBtn.IsEnabled = !busy;
        ZeroGripBtn.IsEnabled = !busy;
        AlignFwdBtn.IsEnabled = !busy;
        DwellQuickBtn.IsEnabled = !busy;
        SleepNowBtn.IsEnabled = !busy;
    }

    private void SetLog(string text) => LogText.Text = text;

    private async void ScanBtn_Click(object sender, RoutedEventArgs e) => await ScanDevicesAsync();
    private async void ConnectBtn_Click(object sender, RoutedEventArgs e) => await ConnectSelectedAsync(false);
    private async void RepairBtn_Click(object sender, RoutedEventArgs e) => await ConnectSelectedAsync(true);

    private void DisconnectBtn_Click(object sender, RoutedEventArgs e)
    {
        _ble.Disconnect();
        SetLog("Disconnected.");
    }

    private async void ZeroGripBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ok = await _ble.CaptureGripZeroAsync();
            if (ok)
            {
                Mouse3D.ResetYawOffset();
            }
            SetLog(ok
                ? "Captured current grip as Zero (0° Pitch/Roll) and saved to NVS!"
                : "Connect Air Mouse first (requires v2.3 firmware).");
        }
        catch (Exception ex)
        {
            SetLog($"Grip-Zero failed: {ex.Message}");
        }
    }

    private async void AlignFwdBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ok = await _ble.AlignForwardAxisAsync();
            if (ok)
            {
                SetLog("Tilt calibration started: smoothly tilt the mouse nose UP once now...");
            }
            else
            {
                SetLog("Connect Air Mouse first (requires v2.6 firmware).");
            }
        }
        catch (Exception ex)
        {
            SetLog($"Axis align failed: {ex.Message}");
        }
    }

    private async void DwellQuickBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool nextOn = !_lastDwellState;
            byte units = nextOn
                ? (DwellCombo.SelectedValue is byte dw && dw > 0 ? dw : (byte)8)
                : (byte)0;
            bool ok = await _ble.ToggleDwellAsync(units);
            if (ok)
            {
                UpdateDwellButtonVisual(nextOn);
                DwellCombo.SelectedValue = units;
                SetLog(nextOn
                    ? $"Dwell Auto-Click ON ({units / 10.0:0.0}s) — point & hold steady to Left-Click."
                    : "Dwell Auto-Click OFF (manual clicks + Click-Guard Backtrack active).");
            }
            else
            {
                SetLog("Connect Air Mouse first (requires v2.7 firmware).");
            }
        }
        catch (Exception ex)
        {
            SetLog($"Dwell toggle failed: {ex.Message}");
        }
    }

    private async void SleepNowBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ok = await _ble.SleepNowAsync();
            SetLog(ok
                ? "Sent Deep Sleep command (press Button 4 / GPIO 25 to wake)."
                : "Connect Air Mouse first (requires v2.3+ firmware).");
        }
        catch (Exception ex)
        {
            SetLog($"Sleep command failed: {ex.Message}");
        }
    }

    private async void SaveConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        var cfg = ReadConfigFromUi();
        SetBusy(true);
        try
        {
            var (ok, msg) = await _ble.SaveConfigAsync(cfg);
            if (ok)
            {
                await _ble.SaveMacroPadAsync(ReadMacroSlotsFromUi());
            }
            SetLog(ok ? "Saved Air Mouse + Macro Pad config to ESP32 NVS." : msg);
        }
        catch (Exception ex)
        {
            SetLog($"Save failed: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ResetDefaultsBtn_Click(object sender, RoutedEventArgs e)
    {
        var def = new AirMouseConfig();
        ApplyConfigToUi(def);
        ApplyMacroSlotsToUi(def.MacroSlots);
        SetLog("Loaded default settings into UI (click Save & Apply to write to ESP32).");
    }

    private void BrowseOtaBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "ESP32 Firmware (*.bin)|*.bin|All files (*.*)|*.*",
            InitialDirectory = Directory.Exists(@"D:\Projects\ESP32-AirMouse\build")
                ? @"D:\Projects\ESP32-AirMouse\build"
                : @"D:\Projects\ESP32-AirMouse"
        };
        if (dlg.ShowDialog() == true)
        {
            OtaPathBox.Text = dlg.FileName;
        }
    }

    private async void FlashOtaBtn_Click(object sender, RoutedEventArgs e)
    {
        string path = OtaPathBox.Text.Trim();
        _otaCts?.Cancel();
        _otaCts = new CancellationTokenSource();

        SetBusy(true);
        OtaProgress.Value = 0;
        try
        {
            var progress = new Progress<(int Pct, string Status)>(p =>
            {
                OtaProgress.Value = p.Pct;
                OtaStatusText.Text = p.Status;
            });

            var (ok, msg) = await _ble.PerformOtaAsync(path, progress, _otaCts.Token);
            OtaStatusText.Text = msg;
            SetLog(msg);
            if (ok)
            {
                await Task.Delay(3500);
                await ScanDevicesAsync(autoConnectPaired: true);
            }
        }
        catch (Exception ex)
        {
            OtaStatusText.Text = $"OTA error: {ex.Message}";
            SetLog(OtaStatusText.Text);
        }
        finally
        {
            SetBusy(false);
        }
    }
}
