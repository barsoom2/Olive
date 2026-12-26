using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Olive;

public partial class MainWindow : Window
{
    const string OpenFilter = "Markdown and text (*.md;*.markdown;*.txt)|*.md;*.markdown;*.txt|All files (*.*)|*.*";
    const string SaveFilter = "Markdown (*.md)|*.md";

    public MainWindow()
    {
        InitializeComponent();
        SetUpCommands();
        SetUpFormatting();
        SetUpModes();
        SetUpTypewriter();
        SetUpBar();
        SetUpRecent();
        SetUpSnippets();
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
            if (_placing) return;
            _recount = true;
            _modified = _path != null || !PageIsBlank;
            UpdateTitle();
        };
    }

    bool PageIsBlank => Editor.Document.Blocks.FirstBlock == Editor.Document.Blocks.LastBlock
        && new TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd).Text.Trim('\r', '\n') == "";

    void NewFile()
    {
        if (ConfirmDiscard()) SetDocument(null, new TextFile(), "");
    }

    void OpenWithDialog()
    {
        if (!ConfirmDiscard()) return;
        var dialog = new OpenFileDialog { Filter = OpenFilter };
        if (dialog.ShowDialog(this) == true) OpenFile(dialog.FileName);
    }

    public bool OpenFile(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            var (format, text) = TextFile.Read(path);
            SetDocument(path, format, text);
            RecentFiles.Add(path);
            ShowRecent();
            return true;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            ShowError($"Could not open the file.\n\n{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Everything is saved as .md. A file opened under another name is left as it was, and the
    /// first save asks where the Markdown version should go.
    /// </summary>
    public bool Save() => _path != null && IsMarkdown(_path) ? SaveTo(_path) : SaveAs();

    static bool IsMarkdown(string path) =>
        Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase);

    static string AsMarkdown(string path) => IsMarkdown(path) ? path : Path.ChangeExtension(path, ".md");

    bool SaveAs()
    {
        var dialog = new SaveFileDialog
        {
            Filter = SaveFilter,
            DefaultExt = ".md",
            OverwritePrompt = false,   // it would ask about the name as typed, not as saved
            FileName = _path == null ? "" : Path.GetFileNameWithoutExtension(_path) + ".md",
            InitialDirectory = _path == null ? "" : Path.GetDirectoryName(_path)
        };
        dialog.FileOk += (_, e) =>
        {
            string path = AsMarkdown(dialog.FileName);
            if (File.Exists(path) && MessageBox.Show(this,
                    $"{Path.GetFileName(path)} already exists. Replace it?", "Olive",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                e.Cancel = true;   // back to the dialog to choose another name
        };
        return dialog.ShowDialog(this) == true && SaveTo(AsMarkdown(dialog.FileName));
    }

    public bool SaveTo(string path)
    {
        try
        {
            _format.Write(path, Markdown.Save(Editor.Document));
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            ShowError($"Could not save the file.\n\n{ex.Message}");
            return false;
        }
        _sounds.Play(TypewriterSound.Suck);
        _path = path;
        _modified = false;
        UpdateTitle();
        RecentFiles.Add(path);
        ShowRecent();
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
        Editor.BeginChange();
        Markdown.Load(Editor.Document, text);
        Editor.EndChange();
        Editor.IsUndoEnabled = true;
        Editor.CaretPosition = Editor.Document.ContentStart;
        _path = path;
        _format = format;
        _modified = false;
        UpdateTitle();
        Editor.Focus();
        QueueCentre();
        ShowRecent();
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

    // --------------------------------------------------------- Recent files

    const int RecentShown = 4;

    void SetUpRecent()
    {
        Root.SizeChanged += (_, _) => FitSides();
        DpiChanged += (_, _) => FitSides();
        ShowRecent();
    }

    /// <summary>Shows the buttons only when the window is at least 1400 by 900 screen pixels.</summary>
    void FitSides()
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        bool room = Math.Round(Root.ActualWidth * dpi.DpiScaleX) >= 1400
                 && Math.Round(Root.ActualHeight * dpi.DpiScaleY) >= 900;
        Recent.Visibility = SnippetPanel.Visibility = room ? Visibility.Visible : Visibility.Collapsed;
        ShowSnippets();
    }

    /// <summary>Lists the latest files, newest at the top, apart from the one being edited.</summary>
    void ShowRecent()
    {
        Recent.Children.Clear();
        foreach (string file in RecentFiles.Load().Where(f => !RecentFiles.Same(f, _path)).Take(RecentShown))
        {
            Button button = SideButton(Path.GetFileName(file), file);
            if (Recent.Children.Count > 0) button.Margin = new Thickness(0, SideGap, 0, 0);
            button.Click += (_, _) => SwitchTo(file);
            Recent.Children.Add(button);
        }
    }

    /// <summary>A button for either side of the page, with its label cropped to fit.</summary>
    Button SideButton(string label, string tip)
    {
        var button = new Button
        {
            Style = (Style)FindResource("SideButton"),
            Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
            ToolTip = new TextBlock { Text = tip, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 }
        };
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    void SwitchTo(string file)
    {
        // Backing out of naming a new file, or a failed save, leaves everything where it was.
        if (_modified && !Save()) return;
        if (OpenFile(file) || File.Exists(file)) return;
        RecentFiles.Remove(file);
        ShowRecent();
    }

    // ------------------------------------------------------------- Snippets

    const int SnippetsKept = 9;
    const double SideGap = 20, SideHeight = 40;

    // Newest first. Never written to disk, as what people copy can be private.
    readonly List<string> _snippets = [];

    void SetUpSnippets()
    {
        // Raised for both cut and copy, while the text is still selected.
        DataObject.AddCopyingHandler(Editor, (_, e) =>
        {
            string text = Editor.Selection.Text;
            // A selection reaching the end of the document claims a line break that isn't there.
            if (text.EndsWith("\r\n")
                && Editor.Selection.End.GetNextInsertionPosition(LogicalDirection.Forward) == null)
                text = text[..^2];
            if (e.IsDragDrop || string.IsNullOrWhiteSpace(text)) return;
            _snippets.Remove(text);
            _snippets.Insert(0, text);
            if (_snippets.Count > SnippetsKept) _snippets.RemoveAt(SnippetsKept);
            ShowSnippets();
        });
    }

    void ShowSnippets()
    {
        SnippetPanel.Children.Clear();
        // Spaced like the recent files if there is height for nine, otherwise closer together.
        double space = Page.ActualHeight - SnippetPanel.Margin.Top;
        double gap = Math.Clamp((space - SnippetsKept * SideHeight) / (SnippetsKept - 1), 6, SideGap);
        int fit = Math.Max(0, (int)((space + gap) / (SideHeight + gap)));
        foreach (string text in _snippets.Take(fit))
        {
            // One line for the label, however the text is laid out.
            string start = text.TrimStart();
            string label = string.Join(' ', start[..Math.Min(100, start.Length)]
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            Button button = SideButton(label, text.Length > 600 ? text[..600] + "\u2026" : text);
            if (SnippetPanel.Children.Count > 0) button.Margin = new Thickness(0, gap, 0, 0);
            button.Click += (_, _) => PasteSnippet(text);
            SnippetPanel.Children.Add(button);
        }
    }

    /// <summary>Puts a snippet in at the cursor, replacing any selected text as pasting does.</summary>
    void PasteSnippet(string text)
    {
        Editor.Selection.Text = text;
        Editor.CaretPosition = Editor.Selection.End;
        Editor.Focus();
    }

    // ----------------------------------------------------------- Formatting

    // The editor handles Ctrl+B, Ctrl+I and Ctrl+U itself. These are its other formatting
    // commands, which would be lost on saving because Markdown can't hold them.
    static readonly HashSet<ICommand> Unsupported =
    [
        EditingCommands.AlignLeft, EditingCommands.AlignCenter, EditingCommands.AlignRight,
        EditingCommands.AlignJustify, EditingCommands.IncreaseFontSize, EditingCommands.DecreaseFontSize,
        EditingCommands.IncreaseIndentation, EditingCommands.DecreaseIndentation,
        EditingCommands.ToggleBullets, EditingCommands.ToggleNumbering,
        EditingCommands.ToggleSubscript, EditingCommands.ToggleSuperscript
    ];

    void SetUpFormatting()
    {
        CommandManager.AddPreviewExecutedHandler(Editor, (_, e) =>
        {
            if (Unsupported.Contains(e.Command)) e.Handled = true;
            else if (e.Command == EditingCommands.EnterLineBreak)
            {
                // Shift+Enter is an ordinary new line here.
                e.Handled = true;
                EditingCommands.EnterParagraphBreak.Execute(null, Editor);
            }
            else if (e.Command == ApplicationCommands.SelectAll) _holdView = true;
        });
        Editor.PreviewKeyDown += (_, e) =>
        {
            // Tab always types a tab; the editor would sometimes indent the paragraph instead.
            if (e.Key != Key.Tab || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
            e.Handled = true;
            if (Keyboard.Modifiers == ModifierKeys.Shift) return;
            Editor.Selection.Text = "\t";
            Editor.CaretPosition = Editor.Selection.End;
        };
        // Typed text is tagged with the keyboard's language. Where that differs from the page's,
        // the tagging makes the editor forget a Ctrl+B pressed just before, so keep them the same.
        void MatchLanguage()
        {
            _placing = true;
            Editor.Document.Language = XmlLanguage.GetLanguage(
                InputLanguageManager.Current.CurrentInputLanguage.IetfLanguageTag);
            _placing = false;
        }
        void LanguageChanged(object sender, InputLanguageEventArgs e) => MatchLanguage();
        InputLanguageManager.Current.InputLanguageChanged += LanguageChanged;
        Closed += (_, _) => InputLanguageManager.Current.InputLanguageChanged -= LanguageChanged;
        MatchLanguage();

        // Paste words only, not fonts, colours and pictures from elsewhere.
        DataObject.AddPastingHandler(Editor, (_, e) =>
        {
            if (e.SourceDataObject.GetData(DataFormats.UnicodeText, true) is string text)
            {
                e.DataObject = new DataObject(DataFormats.UnicodeText, text);
                e.FormatToApply = DataFormats.UnicodeText;
            }
            else e.CancelCommand();
        });
    }

    // ---------------------------------------------------------------- Modes

    bool _coptic;

    void SetUpModes()
    {
        // The typewriter font has no Coptic, so those letters come from Segoe UI Historic. That
        // has Latin letters too, so it may only follow a typewriter font that is really there.
        bool cascadia = Fonts.SystemFontFamilies.Any(f => f.Source == "Cascadia Mono");
        Editor.FontFamily = Editor.Document.FontFamily = new FontFamily(
            (cascadia ? "Cascadia Mono" : "Consolas") + ", Segoe UI Historic, Segoe UI Symbol, Courier New");

        Editor.PreviewTextInput += (_, e) =>
        {
            if (!_coptic) return;
            string text = Coptic.FromTyped(e.Text);
            if (text == e.Text) return;
            e.Handled = true;
            InsertTyped(text);
        };
        // Not the Preview event: the menu has to see that Alt was used with another key, or
        // letting go of Alt would open it.
        Editor.KeyDown += (_, e) =>
        {
            if (!_coptic || e.Key != Key.System
                || (Keyboard.Modifiers & ~ModifierKeys.Shift) != ModifierKeys.Alt) return;
            bool capital = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ^ Keyboard.IsKeyToggled(Key.CapsLock);
            if (Coptic.FromAlt(e.SystemKey, capital) is not { } text) return;
            e.Handled = true;
            _sounds.Play(TypewriterSound.Clack);
            InsertTyped(text);
        };
    }

    /// <summary>Types text as if it came from the keyboard, so undo and Ctrl+B and so on apply.</summary>
    void InsertTyped(string text) =>
        Editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
            new TextComposition(InputManager.Current, Editor, text))
        {
            RoutedEvent = TextCompositionManager.TextInputEvent
        });

    void Latin_Click(object sender, RoutedEventArgs e) => SetMode(coptic: false);

    void Coptic_Click(object sender, RoutedEventArgs e) => SetMode(coptic: true);

    void SetMode(bool coptic)
    {
        _coptic = coptic;
        LatinItem.IsChecked = !coptic;
        CopticItem.IsChecked = coptic;
    }

    // ----------------------------------------------------------- Typewriter
    //
    // _centre is the point of the text (in text coordinates) shown at the writing position:
    // the middle of the page across, its bottom line down. Normally that is the caret. The editor is exactly as tall as the page, so only visible lines
    // are drawn: it scrolls internally as far as it can, and is shifted for the remainder (above
    // the first line and below the last). Horizontally it holds a whole line and is just shifted.

    Point _centre;
    double _lineHeight;
    double _cell = 12;           // width of one typewriter character
    bool _holdView;              // Select All was used, which should not move the page
    bool _placing;
    bool _mouseSelecting;
    bool _centreQueued;
    readonly DispatcherTimer _afterClick = new();

    void SetUpTypewriter()
    {
        Editor.TextChanged += (_, _) => QueueCentre();
        Editor.SelectionChanged += (_, _) => QueueCentre();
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
        FitFont();
        FitPaper();
        Editor.UpdateLayout();
        bool wrapped = CheckMargin();
        if (!_holdView)
        {
            // The caret is at the moving end of a selection. Where a line wraps, its direction
            // says whether it is at the end of one line or the start of the next.
            TextPointer caret = Editor.CaretPosition;
            Rect r = caret.GetCharacterRect(caret.LogicalDirection);
            if (!r.IsEmpty)
            {
                _lineHeight = r.Height;
                _centre = new Point(r.X + Editor.HorizontalOffset,
                                    r.Y + r.Height / 2 + Editor.VerticalOffset);
            }
        }
        _holdView = false;
        PlacePage();

        // Typing on during a carriage return finishes it at once.
        Carriage.BeginAnimation(TranslateTransform.XProperty, null);
        if (_returning || wrapped) ReturnCarriage(before - Shift.X);
        _returning = false;
    }

    const double FullSize = 20, Point = 96.0 / 72;   // 15 point type, in WPF units
    bool _recount;               // the text has changed since its length was last checked

    /// <summary>Long documents are set smaller: a point past 1500 characters, two past 3000.</summary>
    void FitFont()
    {
        if (!_recount) return;
        _recount = false;
        int length = CountCharacters(upTo: 3001);
        double size = FullSize - (length > 3000 ? 2 : length > 1500 ? 1 : 0) * Point;
        if (Editor.FontSize == size) return;
        _placing = true;
        Editor.FontSize = Editor.Document.FontSize = size;
        _placing = false;
    }

    /// <summary>
    /// Counts letters, spaces and punctuation but not line breaks. It stops once the limit is
    /// reached, so that typing in a very long document stays quick.
    /// </summary>
    int CountCharacters(int upTo)
    {
        int count = 0;
        for (TextPointer? at = Editor.Document.ContentStart; at != null && count < upTo;
             at = at.GetNextContextPosition(LogicalDirection.Forward))
            if (at.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
                count += at.GetTextRunLength(LogicalDirection.Forward);
        return count;
    }

    /// <summary>Sets the width at which lines wrap, to suit the size of the type.</summary>
    void FitPaper()
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        _cell = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(Editor.FontFamily, Editor.FontStyle, Editor.FontWeight, Editor.FontStretch),
            Editor.FontSize, Brushes.Black, null, TextFormattingMode.Display, dpi.PixelsPerDip).Width;

        // The document wraps by itself, between words, at its own width. Half a cell to spare
        // keeps rounding from costing a character. The editor is wider still because spaces
        // typed at the very end of a line run on past the margin.
        // The control insists on a little padding at the sides, whatever the document asks for.
        Thickness padding = Editor.Document.PagePadding;
        double sides = double.IsNaN(padding.Left + padding.Right) ? 0 : padding.Left + padding.Right;
        double paper = (WrapColumn + 0.5) * _cell + sides;
        if (Editor.Document.PageWidth != paper)
        {
            _placing = true;
            Editor.Document.PageWidth = paper;
            Editor.Width = paper + 30 * _cell;
            _placing = false;
        }
    }

    void PlacePage()
    {
        double width = Page.ActualWidth, height = Page.ActualHeight;
        if (width == 0 || height == 0) return;

        Editor.Height = height;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        FitPaper();
        Editor.UpdateLayout();

        double top = _centre.Y - WritingLine;
        double scroll = Math.Clamp(top, 0, Math.Max(0, Editor.ExtentHeight - Editor.ViewportHeight));
        Editor.ScrollToHorizontalOffset(0);
        Editor.ScrollToVerticalOffset(scroll);
        Editor.UpdateLayout();

        // Whole device pixels keep the letters sharp.
        Shift.X = Math.Round((width / 2 - _centre.X) * dpi.DpiScaleX) / dpi.DpiScaleX;
        Shift.Y = Math.Round((Editor.VerticalOffset - top) * dpi.DpiScaleY) / dpi.DpiScaleY;

        // The next letter fills the cell to the right of the caret; point at the middle of it.
        PointerShift.X = width / 2 + _cell / 2 - Pointer.Points[1].X;
    }

    /// <summary>Clicks on the blank paper around the text go to the nearest character.</summary>
    void ClickBesideText(object sender, MouseButtonEventArgs e)
    {
        Editor.Focus();
        if (Editor.GetPositionFromPoint(e.GetPosition(Editor), true) is { } position)
            Editor.CaretPosition = position;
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

    const int BellColumn = 60, WrapColumn = 70;
    readonly TypewriterSounds _sounds = new();
    bool _returning;             // Enter was pressed and the page has not moved yet
    bool _typed;                 // text was changed since the page last moved
    Paragraph? _line;            // where the caret was when the page last moved
    int _lineStart, _column;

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
            if (e.UndoAction is not (UndoAction.Undo or UndoAction.Redo)) _typed = true;
        };
        Closed += (_, _) => _sounds.Dispose();
    }

    /// <summary>
    /// Rings the bell when typing carries the caret past the bell column.
    /// True if typing has just wrapped the caret on to a new line.
    /// </summary>
    bool CheckMargin()
    {
        TextPointer caret = Editor.CaretPosition;
        Paragraph? paragraph = caret.Paragraph;
        int start = 0, column = 0;
        if (paragraph != null)
        {
            // The line as it appears on the page, which may be one of several in the paragraph.
            TextPointer line = caret.GetLineStartPosition(0) ?? paragraph.ContentStart;
            start = new TextRange(paragraph.ContentStart, line).Text.Length;
            // Measured by distance, as Coptic letters are not all one width.
            Rect from = line.GetCharacterRect(LogicalDirection.Forward);
            Rect to = caret.GetCharacterRect(caret.LogicalDirection);
            if (!from.IsEmpty && !to.IsEmpty) column = (int)Math.Round((to.X - from.X) / _cell);
        }
        bool typedHere = _typed && paragraph == _line;
        if (typedHere && start == _lineStart && _column < BellColumn && column >= BellColumn)
            _sounds.Play(TypewriterSound.Bell);
        bool wrapped = typedHere && start > _lineStart;
        (_typed, _line, _lineStart, _column) = (false, paragraph, start, column);
        return wrapped;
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
                         || MainMenu.Items.OfType<MenuItem>().Any(m => m.IsSubmenuOpen);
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
