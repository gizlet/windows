using System.Globalization;
using Gizlet.Core;
using Gizlet.Core.Input;
using Gizlet.Launcher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// Settings → Controllers: which keys and controller buttons act as each Gizlet control in the apps the profile
/// opens, with a live test of the keyboard, controllers, sticks and triggers. Keys still move the focus unless a
/// binding is being captured or the keyboard test is on; Ctrl shortcuts always work, and Esc ends the keyboard test.
/// </summary>
sealed class ControllersPage : LauncherPage
{
    const double Narrow = 800;
    static readonly HashSet<string> Nothing = new(StringComparer.Ordinal);
    readonly Gamepads gamepads = new();
    readonly HashSet<string> keysHeld = new(StringComparer.Ordinal);
    readonly DispatcherQueueTimer timer;
    readonly KeyEventHandler keyDown;
    readonly KeyEventHandler keyUp;
    readonly StackPanel rows = new() { Spacing = 2 };
    readonly TextBlock devices = Ui.Text("");
    readonly ToggleButton testKeys = new() { Content = S.TestKeyboard };
    readonly TextBlock testKeysHelp = Ui.Secondary(S.TestKeyboardHelp);
    readonly InfoBar status = new() { IsClosable = true, Severity = InfoBarSeverity.Error };
    readonly Button restore;
    readonly List<BindingRow> bindingRows = [];
    readonly StickTest[] sticks;
    readonly TriggerTest[] triggers;
    readonly Grid body = new();
    readonly Border bindings;
    readonly WrapPanel tests = new(20);
    IReadOnlyList<Gamepads.Connected> pads = [];
    (bool Key, int Target)? capture;
    HashSet<string> positionsAtCapture = new(StringComparer.Ordinal);
    bool escapeEndsTest;

    public ControllersPage(Services.Launcher launcher) : base(launcher)
    {
        keyDown = OnKeyDown;
        keyUp = OnKeyUp;
        restore = Ui.Button(S.RestoreDefaults, () => Change(mapping => mapping.Reset()), "\uE777");
        var back = Ui.Button(S.Back, () => Window.Navigate("settings"), "\uE72B");
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(Ui.Row(12, back, Ui.Title(S.Controllers)));
        Grid.SetColumn(restore, 1);
        restore.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(restore);

        sticks = [new StickTest(S.LeftStick, value => Change(mapping => mapping.SetDeadzone(0, value))),
                  new StickTest(S.RightStick, value => Change(mapping => mapping.SetDeadzone(1, value)))];
        triggers = [new TriggerTest("L2"), new TriggerTest("R2")];
        foreach (var test in new FrameworkElement[] { sticks[0].View, sticks[1].View, Ui.Stack(20, triggers[0].View, triggers[1].View) })
        {
            test.Width = 280;
            tests.Children.Add(test);
        }
        testKeys.Checked += (_, _) => ShowKeyTest();
        testKeys.Unchecked += (_, _) => ShowKeyTest();
        testKeysHelp.VerticalAlignment = VerticalAlignment.Center;
        var keyTest = new Grid { ColumnSpacing = 12 };
        keyTest.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keyTest.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyTest.Children.Add(testKeys);
        Grid.SetColumn(testKeysHelp, 1);
        keyTest.Children.Add(testKeysHelp);

        var columns = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 0, 8, 6) };
        AddColumns(columns, Ui.Strong(S.Control), Ui.Strong(S.Keyboard), Ui.Strong(S.Controller));
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bindings = Ui.Card(Ui.Stack(0, columns, rows), 8);
        body.Children.Add(bindings);
        body.Children.Add(tests);
        body.SizeChanged += (_, e) => Arrange(e.NewSize.Width < Narrow);
        Arrange(false);

        Content = Ui.Page(Ui.Stack(16, header, Ui.Secondary(S.ControllersHelp, "BodyTextBlockStyle"), devices, keyTest, status, body));
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.Tick += (_, _) => Tick();
        BuildRows();
    }

    public override void Shown()
    {
        Window.Content.AddHandler(PreviewKeyDownEvent, keyDown, true);
        Window.Content.AddHandler(PreviewKeyUpEvent, keyUp, true);
        Window.Activated += OnActivated;
        gamepads.Start();
        timer.Start();
        BuildRows();
    }

    public override void Hidden()
    {
        Window.Content.RemoveHandler(PreviewKeyDownEvent, keyDown);
        Window.Content.RemoveHandler(PreviewKeyUpEvent, keyUp);
        Window.Activated -= OnActivated;
        timer.Stop();
        gamepads.Stop();
        keysHeld.Clear();
        capture = null;
        testKeys.IsChecked = false;
        escapeEndsTest = false;
    }

    /// <summary>Puts the stick and trigger tests beside the bindings, or below them when the page is narrow.</summary>
    void Arrange(bool narrow)
    {
        body.ColumnSpacing = narrow ? 0 : 24;
        body.RowSpacing = narrow ? 24 : 0;
        body.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : GridLength.Auto;
        Grid.SetColumn(tests, narrow ? 0 : 1);
        Grid.SetRow(tests, narrow ? 1 : 0);
        tests.Width = narrow ? double.NaN : 280;
    }

    bool TestingKeys => testKeys.IsChecked == true;

    void ShowKeyTest()
    {
        testKeysHelp.Text = TestingKeys ? S.TestingKeyboard : S.TestKeyboardHelp;
        if (!TestingKeys) escapeEndsTest = false;
    }

    void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated) keysHeld.Clear();
    }

    static bool ControlHeld() =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Control) & global::Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var key = InputMapping.KeyForScanCode(e.KeyStatus.ScanCode, e.KeyStatus.IsExtendedKey);
        if (key is null || (key is not ("ControlLeft" or "ControlRight") && ControlHeld())) return;
        if (TestingKeys || capture is { Key: true }) e.Handled = true;
        if (e.KeyStatus.WasKeyDown) return;
        if (key == "Escape" && TestingKeys && capture is null) escapeEndsTest = true;
        keysHeld.Add(key);
        if (capture is { Key: true } wanted)
        {
            capture = null;
            // A reserved key (Escape, Tab, ...) ends the capture without binding anything.
            if (InputMapping.Reserved.Contains(key)) BuildRows();
            else Change(mapping => mapping.BindKey(key, wanted.Target));
        }
    }

    void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (InputMapping.KeyForScanCode(e.KeyStatus.ScanCode, e.KeyStatus.IsExtendedKey) is not { } key) return;
        keysHeld.Remove(key);
        if (key == "Escape" && escapeEndsTest)
        {
            escapeEndsTest = false;
            testKeys.IsChecked = false;
            e.Handled = true;
            return;
        }
        if ((TestingKeys || capture is { Key: true }) && (key is "ControlLeft" or "ControlRight" || !ControlHeld())) e.Handled = true;
    }

    /// <summary>The positions held on any controller, the triggers past half-way among them.</summary>
    HashSet<string> PositionsHeld()
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connected in pads)
        {
            held.UnionWith(connected.Pad.Buttons);
            if (connected.Pad.Axes[4] >= 0.5) held.Add("left_trigger");
            if (connected.Pad.Axes[5] >= 0.5) held.Add("right_trigger");
        }
        return held;
    }

    void Change(Action<InputMapping> change)
    {
        try
        {
            Launcher.ChangeInput(change);
            status.IsOpen = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or GizletException)
        {
            status.Message = $"{S.ControllersSaveFailed} {S.Error(e)}";
            status.IsOpen = true;
        }
        BuildRows();
    }

    void ToggleCapture(bool key, int target)
    {
        capture = capture == (key, target) ? null : (key, target);
        positionsAtCapture = PositionsHeld();
        foreach (var row in bindingRows) row.ShowCapture(capture);
    }

    void BuildRows()
    {
        var mapping = Launcher.Input;
        rows.Children.Clear();
        bindingRows.Clear();
        for (var target = 0; target < InputMapping.Targets.Count; target++)
        {
            var current = target;
            var row = new BindingRow(current, TargetName(current), mapping, ToggleCapture,
                key => Change(m => m.UnbindKey(key, current)), position => Change(m => m.UnbindPosition(position, current)));
            row.ShowCapture(capture);
            bindingRows.Add(row);
            rows.Children.Add(row.View);
        }
        foreach (var (stick, side) in sticks.Select((stick, side) => (stick, side))) stick.SetDeadzone(mapping.Deadzone(side));
        restore.IsEnabled = !mapping.Equals(InputMapping.Defaults());
    }

    void Tick()
    {
        pads = gamepads.Poll();
        var held = PositionsHeld();
        if (capture is { Key: false } wanted)
        {
            if (InputMapping.Positions.FirstOrDefault(p => held.Contains(p) && !positionsAtCapture.Contains(p)) is { } position)
            {
                capture = null;
                Change(mapping => mapping.BindPosition(position, wanted.Target));
            }
            else
            {
                positionsAtCapture.IntersectWith(held);
            }
        }
        var mapping = Launcher.Input;
        var state = mapping.Resolve(keysHeld, pads.Select(p => p.Pad).ToList());
        foreach (var row in bindingRows)
        {
            var pressed = row.Target < InputMapping.ButtonCount ? state.Buttons[row.Target] : mapping.KeysFor(row.Target).Any(keysHeld.Contains);
            row.Show(pressed, keysHeld, held);
        }
        for (var side = 0; side < 2; side++) sticks[side].Show(state.Raw[side], state.Sticks[side]);
        for (var trigger = 0; trigger < 2; trigger++) triggers[trigger].Show(state.Triggers[trigger]);
        devices.Text = !Gamepads.Available ? S.ControllersUnavailable
            : pads.Count == 0 ? S.NoController
            : S.ConnectedControllers(string.Join(", ", pads.Select(p => p.Name)));
    }

    static void AddColumns(Grid grid, UIElement control, UIElement keyboard, UIElement controller)
    {
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(control);
        Grid.SetColumn((FrameworkElement)keyboard, 1);
        grid.Children.Add(keyboard);
        Grid.SetColumn((FrameworkElement)controller, 2);
        grid.Children.Add(controller);
    }

    static string TargetName(int target) => InputMapping.Targets[target] switch
    {
        "up" => $"{S.DPad} ↑",
        "down" => $"{S.DPad} ↓",
        "left" => $"{S.DPad} ←",
        "right" => $"{S.DPad} →",
        "select" => "Select",
        "start" => "Start",
        "left_stick_up" => $"{S.LeftStick} ↑",
        "left_stick_down" => $"{S.LeftStick} ↓",
        "left_stick_left" => $"{S.LeftStick} ←",
        "left_stick_right" => $"{S.LeftStick} →",
        "right_stick_up" => $"{S.RightStick} ↑",
        "right_stick_down" => $"{S.RightStick} ↓",
        "right_stick_left" => $"{S.RightStick} ←",
        "right_stick_right" => $"{S.RightStick} →",
        var name => name.ToUpperInvariant(),
    };

    static string KeyName(string key)
    {
        if (key.StartsWith("Key", StringComparison.Ordinal) || key.StartsWith("Digit", StringComparison.Ordinal)) return key[^1..];
        return key switch
        {
            "ArrowUp" => "↑",
            "ArrowDown" => "↓",
            "ArrowLeft" => "←",
            "ArrowRight" => "→",
            "Enter" => "Enter",
            "Space" => S.SpaceKey,
            "Escape" => "Esc",
            "Backspace" => "Backspace",
            "Tab" => "Tab",
            "Minus" => "-",
            "Equal" => "=",
            "BracketLeft" => "[",
            "BracketRight" => "]",
            "Backslash" => "\\",
            "Semicolon" => ";",
            "Quote" => "'",
            "Backquote" => "`",
            "Comma" => ",",
            "Period" => ".",
            "Slash" => "/",
            "ShiftLeft" => S.LeftKey("Shift"),
            "ShiftRight" => S.RightKey("Shift"),
            "ControlLeft" => S.LeftKey("Ctrl"),
            "ControlRight" => S.RightKey("Ctrl"),
            "AltLeft" => S.LeftKey("Alt"),
            "AltRight" => S.RightKey("Alt"),
            _ => key,
        };
    }

    static string PositionName(string position) => position switch
    {
        "south" => S.FaceBottom,
        "east" => S.FaceRight,
        "west" => S.FaceLeft,
        "north" => S.FaceTop,
        "back" => S.BackButton,
        "guide" => S.HomeButton,
        "start" => S.StartButton,
        "left_stick" => S.LeftStickPress,
        "right_stick" => S.RightStickPress,
        "left_shoulder" => "LB",
        "right_shoulder" => "RB",
        "left_trigger" => "LT",
        "right_trigger" => "RT",
        "dpad_up" => $"{S.DPad} ↑",
        "dpad_down" => $"{S.DPad} ↓",
        "dpad_left" => $"{S.DPad} ←",
        "dpad_right" => $"{S.DPad} →",
        _ => position,
    };

    /// <summary>One control's row: its name, then its keys and controller buttons, each removable, and an add button for each.</summary>
    sealed class BindingRow
    {
        readonly Border highlight = Ui.Themed<Border>("Border", "Background=\"{ThemeResource AccentFillColorDefaultBrush}\"");
        readonly Ellipse dot = Ui.Themed<Ellipse>("Ellipse", "Fill=\"{ThemeResource AccentFillColorDefaultBrush}\"");
        readonly Dictionary<string, Border> keyLights = new(StringComparer.Ordinal);
        readonly Dictionary<string, Border> positionLights = new(StringComparer.Ordinal);
        readonly Button addKey;
        readonly Button? addPosition;

        public BindingRow(int target, string label, InputMapping mapping, Action<bool, int> toggleCapture, Action<string> unbindKey, Action<string> unbindPosition)
        {
            Target = target;
            dot.Width = dot.Height = 8;
            var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 4, 8, 4) };
            var keys = new WrapPanel(4);
            foreach (var key in mapping.KeysFor(target)) keys.Children.Add(Chip(KeyName(key), () => unbindKey(key), keyLights, key));
            addKey = AddButton(() => toggleCapture(true, target));
            keys.Children.Add(addKey);
            UIElement controller;
            if (target < InputMapping.ButtonCount)
            {
                var positions = new WrapPanel(4);
                foreach (var position in mapping.PositionsFor(target)) positions.Children.Add(Chip(PositionName(position), () => unbindPosition(position), positionLights, position));
                addPosition = AddButton(() => toggleCapture(false, target));
                positions.Children.Add(addPosition);
                controller = positions;
            }
            else
            {
                controller = Ui.Secondary(S.Stick, "BodyTextBlockStyle");
            }
            var name = Ui.Row(8, dot, Ui.Text(label));
            name.VerticalAlignment = VerticalAlignment.Center;
            AddColumns(grid, name, keys, controller);
            highlight.CornerRadius = new CornerRadius(6);
            View = new Grid();
            View.Children.Add(highlight);
            View.Children.Add(grid);
            Show(false, Nothing, Nothing);
        }

        public int Target { get; }

        public Grid View { get; }

        static Grid Chip(string label, Action remove, Dictionary<string, Border> lights, string name)
        {
            var button = new Button
            {
                Content = Ui.Row(6, new TextBlock { Text = label }, Ui.Glyph("\uE711", 10)),
                Padding = new Thickness(8, 2, 8, 2),
            };
            Ui.AutomationName(button, S.RemoveBinding(label));
            button.Click += (_, _) => remove();
            var light = Ui.Themed<Border>("Border", "Background=\"{ThemeResource AccentFillColorDefaultBrush}\"");
            light.CornerRadius = new CornerRadius(4);
            light.IsHitTestVisible = false;
            lights[name] = light;
            var chip = new Grid { VerticalAlignment = VerticalAlignment.Center };
            chip.Children.Add(button);
            chip.Children.Add(light);
            return chip;
        }

        static Button AddButton(Action click)
        {
            var button = new Button { Content = Ui.Glyph("\uE710", 12), Padding = new Thickness(8, 4, 8, 4) };
            Ui.AutomationName(button, S.AddBinding);
            button.Click += (_, _) => click();
            return button;
        }

        public void ShowCapture((bool Key, int Target)? capture)
        {
            addKey.Content = capture == (true, Target) ? new TextBlock { Text = S.PressAKey } : Ui.Glyph("\uE710", 12);
            if (addPosition is not null) addPosition.Content = capture == (false, Target) ? new TextBlock { Text = S.PressAButton } : Ui.Glyph("\uE710", 12);
        }

        public void Show(bool pressed, HashSet<string> keys, HashSet<string> positions)
        {
            highlight.Opacity = pressed ? 0.15 : 0;
            dot.Opacity = pressed ? 1 : 0.2;
            foreach (var (key, light) in keyLights) light.Opacity = keys.Contains(key) ? 0.35 : 0;
            foreach (var (position, light) in positionLights) light.Opacity = positions.Contains(position) ? 0.35 : 0;
        }
    }

    /// <summary>A stick's position as reported and past its dead zone, with the dead zone's slider.</summary>
    sealed class StickTest
    {
        const double Size = 96;
        const double Dot = 10;
        readonly Ellipse deadzone = Ui.Themed<Ellipse>("Ellipse", "Fill=\"{ThemeResource ControlStrongFillColorDisabledBrush}\"");
        readonly Ellipse raw = Ui.Themed<Ellipse>("Ellipse", "Fill=\"{ThemeResource TextFillColorSecondaryBrush}\"");
        readonly Ellipse after = Ui.Themed<Ellipse>("Ellipse", "Fill=\"{ThemeResource AccentFillColorDefaultBrush}\"");
        readonly TextBlock rawText = Ui.Text("");
        readonly TextBlock afterText = Ui.Text("");
        readonly Slider slider = new() { Minimum = 0, Maximum = InputMapping.MaximumDeadzone, StepFrequency = 0.01, Header = S.DeadZone };
        bool setting;

        public StickTest(string title, Action<double> setDeadzone)
        {
            var outer = Ui.Themed<Ellipse>("Ellipse", "Fill=\"{ThemeResource ControlFillColorSecondaryBrush}\" Stroke=\"{ThemeResource ControlStrokeColorDefaultBrush}\"");
            outer.Width = outer.Height = Size;
            raw.Width = raw.Height = after.Width = after.Height = Dot;
            var canvas = new Canvas { Width = Size, Height = Size };
            canvas.Children.Add(outer);
            canvas.Children.Add(deadzone);
            canvas.Children.Add(raw);
            canvas.Children.Add(after);
            slider.ValueChanged += (_, e) =>
            {
                if (!setting) setDeadzone(Math.Round(e.NewValue, 2));
            };
            var numbers = Ui.Stack(2, Ui.Secondary(S.Reported), rawText, Ui.Secondary(S.PastDeadZone), afterText);
            numbers.VerticalAlignment = VerticalAlignment.Center;
            View = Ui.Stack(8, Ui.Strong(title), Ui.Row(16, canvas, numbers), slider);
            Show(default, default);
        }

        public StackPanel View { get; }

        public void SetDeadzone(double value)
        {
            setting = true;
            slider.Value = value;
            setting = false;
            deadzone.Width = deadzone.Height = Size * value;
            Canvas.SetLeft(deadzone, (Size - Size * value) / 2);
            Canvas.SetTop(deadzone, (Size - Size * value) / 2);
        }

        public void Show(StickValue reported, StickValue past)
        {
            Place(raw, reported);
            Place(after, past);
            rawText.Text = Format(reported);
            afterText.Text = Format(past);
        }

        static void Place(Ellipse dot, StickValue stick)
        {
            Canvas.SetLeft(dot, (Size - Dot) / 2 + Math.Clamp(stick.X, -1, 1) * (Size - Dot) / 2);
            Canvas.SetTop(dot, (Size - Dot) / 2 + Math.Clamp(stick.Y, -1, 1) * (Size - Dot) / 2);
        }

        static string Format(StickValue stick) =>
            string.Create(CultureInfo.InvariantCulture, $"x {stick.X:+0.00;-0.00;+0.00}   y {stick.Y:+0.00;-0.00;+0.00}");
    }

    /// <summary>How far a trigger is pulled.</summary>
    sealed class TriggerTest
    {
        readonly ProgressBar bar = new() { Minimum = 0, Maximum = 1, Width = 180 };
        readonly TextBlock value = Ui.Text("");

        public TriggerTest(string name)
        {
            var label = Ui.Strong(name);
            label.Width = 28;
            bar.VerticalAlignment = VerticalAlignment.Center;
            View = Ui.Row(12, label, bar, value);
            Show(0);
        }

        public StackPanel View { get; }

        public void Show(double pulled)
        {
            bar.Value = Math.Clamp(pulled, 0, 1);
            value.Text = pulled.ToString("0.00", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Lays its children out left to right, starting a new line when the next one does not fit. Each child gets
    /// its line's height, so children of different heights line up by their own vertical alignment.
    /// </summary>
    sealed class WrapPanel(double spacing) : Panel
    {
        protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size available)
        {
            double x = 0, y = 0, line = 0, width = 0;
            foreach (var child in Children)
            {
                child.Measure(new global::Windows.Foundation.Size(available.Width, double.PositiveInfinity));
                var size = child.DesiredSize;
                if (x > 0 && x + size.Width > available.Width)
                {
                    y += line + spacing;
                    x = line = 0;
                }
                width = Math.Max(width, x + size.Width);
                x += size.Width + spacing;
                line = Math.Max(line, size.Height);
            }
            return new global::Windows.Foundation.Size(width, y + line);
        }

        protected override global::Windows.Foundation.Size ArrangeOverride(global::Windows.Foundation.Size final)
        {
            var y = 0.0;
            var start = 0;
            while (start < Children.Count)
            {
                double width = 0, line = 0;
                var end = start;
                while (end < Children.Count)
                {
                    var size = Children[end].DesiredSize;
                    if (end > start && width + size.Width > final.Width) break;
                    width += size.Width + spacing;
                    line = Math.Max(line, size.Height);
                    end++;
                }
                var x = 0.0;
                for (var i = start; i < end; i++)
                {
                    var child = Children[i];
                    child.Arrange(new global::Windows.Foundation.Rect(x, y, child.DesiredSize.Width, line));
                    x += child.DesiredSize.Width + spacing;
                }
                y += line + spacing;
                start = end;
            }
            return final;
        }
    }
}
