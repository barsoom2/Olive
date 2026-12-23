using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Olive;

public partial class MainWindow : Window
{
    const string FileFilter = "Text files (*.txt)|*.txt|All files (*.*)|*.*";

    public MainWindow()
    {
        InitializeComponent();
        SetUpCommands();
        SetUpTypewriter();
        SetUpBar();
        SetUpSounds();
        Loaded += (_, _) => { Editor.Focus(); CentreOnCaret(); };
    }

    // ---------------------------------------------------------------- Files

    string? _path;               // null = a new file that has no name yet
    TextFile _format = new();
    bool _modified;

    void SetUpCommands()
    {
        void Bind(RoutedUICommand command, Action action, Key key, ModifierKeys modifiers)
        {
            CommandBindings.Add(new CommandBinding(command, (_, _) => action()));
            InputBindings.Add(new KeyBinding(command, key, modifiers));
        }
        Bind(ApplicationCommands.New, NewFile, Key.N, ModifierKeys.Control);
        Bind(ApplicationCommands.Open, OpenWithDialog, Key.O, ModifierKeys.Control);
        Bind(ApplicationCommands.Save, () => Save(), Key.S, ModifierKeys.Control);
        Bind(ApplicationCommands.SaveAs, () => SaveAs(), Key.S, ModifierKeys.Control | ModifierKeys.Shift);
        // Close puts the current file away and leaves a blank page; Exit leaves the program.
        Bind(ApplicationCommands.Close, NewFile, Key.W, ModifierKeys.Control);

        Editor.TextChanged += (_, _) =>
        {
            _modified = _path != null || Editor.Text.Length > 0;
            UpdateTitle();
        };
    }

    void NewFile()
    {
        if (ConfirmDiscard()) SetDocument(null, new TextFile(), "");
    }

    void OpenWithDialog()
    {
        if (!ConfirmDiscard()) return;
        var dialog = new OpenFileDialog { Filter = FileFilter };
        if (dialog.ShowDialog(this) == true) OpenFile(dialog.FileName);
    }

    public void OpenFile(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            var (format, text) = TextFile.Read(path);
            SetDocument(path, format, text);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            ShowError($"Could not open the file.\n\n{ex.Message}");
        }
    }

    public bool Save() => _path == null ? SaveAs() : SaveTo(_path);

    bool SaveAs()
    {
        var dialog = new SaveFileDialog
        {
            Filter = FileFilter,
            DefaultExt = ".txt",
            FileName = _path == null ? "" : Path.GetFileName(_path),
            InitialDirectory = _path == null ? "" : Path.GetDirectoryName(_path)
        };
        return dialog.ShowDialog(this) == true && SaveTo(dialog.FileName);
    }

    public bool SaveTo(string path)
    {
        try
        {
            _format.Write(path, Editor.Text);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            ShowError($"Could not save the file.\n\n{ex.Message}");
            return false;
        }
        _path = path;
        _modified = false;
        UpdateTitle();
        return true;
    }

    /// <summary>Offers to save unsaved work. False means the user backed out.</summary>
    bool ConfirmDiscard()
    {
        if (!_modified) return true;
        var answer = MessageBox.Show(this, $"Save changes to {DisplayName}?", "Olive",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        return answer switch
        {
            MessageBoxResult.Yes => Save(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    void SetDocument(string? path, TextFile format, string text)
    {
        // Turning undo off and on clears history, so Ctrl+Z can't bring back the previous file.
        Editor.IsUndoEnabled = false;
        Editor.Text = text;
        Editor.IsUndoEnabled = true;
        Editor.CaretIndex = 0;
        _path = path;
        _format = format;
        _modified = false;
        UpdateTitle();
        Editor.Focus();
        QueueCentre();
    }

    string DisplayName => _path == null ? "Untitled" : Path.GetFileName(_path);

    void UpdateTitle()
    {
        Caption.Text = (_modified ? "\u2022 " : "") + DisplayName;
        Title = $"{(_modified ? "*" : "")}{DisplayName} - Olive";
    }

    static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException;

    void ShowError(string message) =>
        MessageBox.Show(this, message, "Olive", MessageBoxButton.OK, MessageBoxImage.Error);

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!ConfirmDiscard()) e.Cancel = true;
        base.OnClosing(e);
    }

    // ----------------------------------------------------------- Typewriter
    //
    // _centre is the point of the text (in text coordinates) shown at the writing position:
    // the middle of the page across, its bottom line down. Normally that is the caret. The editor is exactly as tall as the page, so only visible lines
    // are drawn: it scrolls internally as far as it can, and is shifted for the remainder (above
    // the first line and below the last). Horizontally it is just made wide enough and shifted.

    Point _centre;
    double _lineHeight;
    int _anchor;                 // the fixed end of the selection, -1 if unknown
    bool _mouseSelecting;
    bool _centreQueued;
    readonly DispatcherTimer _afterClick = new();

    void SetUpTypewriter()
    {
        Editor.TextChanged += (_, _) => QueueCentre();
        Editor.SelectionChanged += (_, _) =>
        {
            if (Editor.SelectionLength == 0) _anchor = Editor.SelectionStart;
            QueueCentre();
        };
        CommandManager.AddPreviewExecutedHandler(Editor, (_, e) =>
        {
            if (e.Command == ApplicationCommands.SelectAll) _anchor = -1;
        });
        Editor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) =>
        {
            if (!_mouseSelecting && !_afterClick.IsEnabled && !_centreQueued) PlacePage();
        }));
        Page.SizeChanged += (_, _) => PlacePage();

        // The page must hold still under the mouse while selecting, and long enough afterwards
        // for a second click to land on the same word.
        _afterClick.Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime());
        _afterClick.Tick += (_, _) => CentreOnCaret();
        Page.PreviewMouseLeftButtonDown += (_, _) =>
        {
            _afterClick.Stop();
            _mouseSelecting = true;
        };
        Page.PreviewMouseLeftButtonUp += (_, _) =>
        {
            _mouseSelecting = false;
            _centre.Y = Editor.VerticalOffset - Shift.Y + WritingLine;
            _afterClick.Start();
        };
        Page.MouseLeftButtonDown += ClickBesideText;
        Page.PreviewMouseWheel += Wheel;
    }

    /// <summary>How far down the page the middle of the current line sits.</summary>
    double WritingLine => Page.ActualHeight - _lineHeight / 2;

    void QueueCentre()
    {
        if (_mouseSelecting && Mouse.LeftButton == MouseButtonState.Pressed) return;
        _mouseSelecting = false;
        if (_centreQueued) return;
        _centreQueued = true;
        // Normal priority runs before the next frame is drawn, so the caret never visibly moves.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, CentreOnCaret);
    }

    void CentreOnCaret()
    {
        _centreQueued = false;
        _afterClick.Stop();
        double before = Shift.X + Carriage.X;
        Editor.UpdateLayout();
        RingAtMargin();
        int caret = MovingEnd();
        if (caret >= 0)
        {
            Rect r = Editor.GetRectFromCharacterIndex(caret);
            if (!r.IsEmpty)
            {
                _lineHeight = r.Height;
                _centre = new Point(r.X + Editor.HorizontalOffset,
                                    r.Y + r.Height / 2 + Editor.VerticalOffset);
            }
        }
        PlacePage();

        // Typing on during a carriage return finishes it at once.
        Carriage.BeginAnimation(TranslateTransform.XProperty, null);
        if (_returning) ReturnCarriage(before - Shift.X);
        _returning = false;
    }

    /// <summary>The end of the selection that the caret is on, or -1 if there is no telling.</summary>
    int MovingEnd()
    {
        int start = Editor.SelectionStart, end = start + Editor.SelectionLength;
        return _anchor == start ? end : _anchor == end ? start : -1;
    }

    void PlacePage()
    {
        double width = Page.ActualWidth, height = Page.ActualHeight;
        if (width == 0 || height == 0) return;

        Editor.Height = height;
        double needed = _centre.X + width;
        if (double.IsNaN(Editor.Width) || Editor.Width < needed) Editor.Width = needed + 2000;
        Editor.UpdateLayout();

        double top = _centre.Y - WritingLine;
        double scroll = Math.Clamp(top, 0, Math.Max(0, Editor.ExtentHeight - Editor.ViewportHeight));
        Editor.ScrollToHorizontalOffset(0);
        Editor.ScrollToVerticalOffset(scroll);
        Editor.UpdateLayout();

        // Whole device pixels keep the letters sharp.
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Shift.X = Math.Round((width / 2 - _centre.X) * dpi.DpiScaleX) / dpi.DpiScaleX;
        Shift.Y = Math.Round((Editor.VerticalOffset - top) * dpi.DpiScaleY) / dpi.DpiScaleY;

        // The next letter fills the cell to the right of the caret; point at the middle of it.
        double cell = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(Editor.FontFamily, Editor.FontStyle, Editor.FontWeight, Editor.FontStretch),
            Editor.FontSize, Brushes.Black, null, TextFormattingMode.Display, dpi.PixelsPerDip).Width;
        PointerShift.X = width / 2 + cell / 2 - Pointer.Points[1].X;
    }

    /// <summary>Clicks on the blank paper around the text go to the nearest character.</summary>
    void ClickBesideText(object sender, MouseButtonEventArgs e)
    {
        Editor.Focus();
        int index = Editor.GetCharacterIndexFromPoint(e.GetPosition(Editor), true);
        if (index >= 0) Editor.CaretIndex = index;
        e.Handled = true;
    }

    /// <summary>The wheel looks around without moving the caret; typing returns to it.</summary>
    void Wheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (_mouseSelecting) return;
        _afterClick.Stop();
        _centre.Y = Math.Clamp(_centre.Y - e.Delta * 0.6,
            _lineHeight / 2, Math.Max(_lineHeight / 2, Editor.ExtentHeight - _lineHeight / 2));
        PlacePage();
    }

    // --------------------------------------------------------------- Sound

    const int BellColumn = 160;
    readonly TypewriterSounds _sounds = new();
    bool _returning;             // Enter was pressed and the page has not moved yet
    int? _typedFrom;             // where text was inserted since the page last moved

    void SetUpSounds()
    {
        Editor.PreviewKeyDown += (_, e) =>
        {
            if (!Clacks(e.Key, Keyboard.Modifiers)) return;
            if (e.Key == Key.Enter) _returning = true;   // the ratchet replaces the clack
            else _sounds.Play(TypewriterSound.Clack);
        };
        Editor.TextChanged += (_, e) =>
        {
            if (e.UndoAction is UndoAction.Undo or UndoAction.Redo) return;
            foreach (TextChange change in e.Changes)
                if (change.AddedLength > 0) _typedFrom = Math.Min(_typedFrom ?? int.MaxValue, change.Offset);
        };
        Closed += (_, _) => _sounds.Dispose();
    }

    /// <summary>Rings the bell when typing carries the caret across the line limit.</summary>
    void RingAtMargin()
    {
        if (_typedFrom is not { } from) return;
        _typedFrom = null;
        int caret = Editor.CaretIndex;
        int line = Editor.GetLineIndexFromCharacterIndex(caret);
        if (line < 0) return;
        int lineStart = Editor.GetCharacterIndexFromLineIndex(line);
        if (from >= lineStart && from - lineStart < BellColumn && caret - lineStart >= BellColumn)
            _sounds.Play(TypewriterSound.Bell);
    }

    /// <summary>Drags the page back to the right, ratcheting for as long as it moves.</summary>
    void ReturnCarriage(double offset)
    {
        // Longer lines take longer; always a whole number of ratchet teeth.
        double wanted = Math.Clamp(Math.Abs(offset) * 0.45, 96, TypewriterSounds.LongestRatchetMs);
        int ms = (int)(wanted / TypewriterSounds.RatchetToothMs) * TypewriterSounds.RatchetToothMs;
        _sounds.Play(TypewriterSound.Ratchet, ms);
        if (SystemParameters.ClientAreaAnimation && offset != 0)
            Carriage.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(offset, 0, TimeSpan.FromMilliseconds(ms), FillBehavior.Stop));
    }

    /// <summary>Every key clacks except Shift and the like held on their own, and shortcuts.</summary>
    public static bool Clacks(Key key, ModifierKeys modifiers)
    {
        if (key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt
            or Key.RightAlt or Key.LWin or Key.RWin or Key.System) return false;
        // Ctrl and Alt together is AltGr, which types characters on many keyboards.
        bool ctrl = modifiers.HasFlag(ModifierKeys.Control), alt = modifiers.HasFlag(ModifierKeys.Alt);
        return ctrl == alt;
    }

    // ------------------------------------------------- The bar that fades away

    const double RevealWithin = 50, HideBeyond = 70;
    bool _barShown;

    void SetUpBar()
    {
        // The strip doubles as the title bar, where Windows doesn't send ordinary mouse
        // events, so the pointer position is sampled instead.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        timer.Tick += (_, _) => UpdateBar();
        timer.Start();
        Closed += (_, _) => timer.Stop();
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            // A maximized window hangs over the screen edge by the width of its frame.
            Root.Margin = maximized
                ? new Thickness(SystemParameters.WindowResizeBorderThickness.Left + 4)
                : new Thickness(0);
            MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        };
    }

    void UpdateBar()
    {
        if (WindowState == WindowState.Minimized || !GetCursorPos(out var cursor)) return;
        Point p = Root.PointFromScreen(new Point(cursor.X, cursor.Y));
        double limit = _barShown ? HideBeyond : RevealWithin;
        bool near = p.X >= 0 && p.X <= Root.ActualWidth && p.Y >= -8 && p.Y <= limit;
        // Also stay while the menu is in use, including from the keyboard (Alt or F10).
        bool show = near || MainMenu.IsKeyboardFocusWithin
                         || ((MenuItem)MainMenu.Items[0]).IsSubmenuOpen;
        if (show == _barShown) return;

        _barShown = show;
        Bar.IsHitTestVisible = show;
        Bar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 150 : 450)));
    }

    void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void Exit_Click(object sender, RoutedEventArgs e) => Close();

    [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] static extern uint GetDoubleClickTime();
}
