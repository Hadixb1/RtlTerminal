using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
namespace RtlTerminal;

/// <summary>A cell-based terminal surface. Only visible rows are shaped and drawn.</summary>
public sealed class TerminalView : ContentControl
{
    private readonly ScrollViewer _scroll;
    private readonly Surface _surface;
    private TerminalSnapshot? _snapshot;
    private bool _smartRtl;
    private bool _rowRtl;
    private double _cellWidth = 8.5, _lineHeight = 18;
    private (int Row, int Offset)? _anchor, _end;
    private bool _dragging;
    private readonly Dictionary<int, RowLayout> _layouts = [];
    private readonly Dictionary<TerminalColor, Brush> _brushes = [];
    private string _fontKey = string.Empty;
    private readonly Dictionary<(string Text, TerminalStyle Style, bool Link), FormattedText> _glyphCache = [];
    private static readonly Regex Links = new(@"(?i)\b(?:https?://|www\.)[^\s<>{}\[\]""']+", RegexOptions.Compiled);
    public event Action<Uri>? LinkRequested;
    public bool HasSelection => _anchor is not null && _end is not null && _anchor != _end;
    public bool IsSelecting => _dragging;
    public double VerticalOffset => _scroll.VerticalOffset;
    public double ViewportWidth => _scroll.ViewportWidth;
    public double ViewportHeight => _scroll.ViewportHeight;
    public bool IsUpdatingScroll { get; private set; }
    public ((int Row, int Offset)? Anchor, (int Row, int Offset)? End) SelectionState
    {
        get => (_anchor, _end);
        set { (_anchor, _end) = value; _surface.InvalidateVisual(); }
    }

    public TerminalView()
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/RtlTerminal;component/TerminalScrollBar.xaml", UriKind.Relative)
        });
        Focusable = true;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        FocusVisualStyle = null;
        _surface = new Surface(this) { VerticalAlignment = VerticalAlignment.Top };
        _scroll = new ScrollViewer
        {
            Content = _surface,
            // Reserve a stable gutter: history appearing must not resize the PTY.
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Focusable = false
        };
        Content = _scroll;
        _scroll.SetBinding(MarginProperty, new System.Windows.Data.Binding(nameof(Padding)) { Source = this });
        _scroll.ScrollChanged += (_, e) =>
        {
            // Scrolling and history growth do not change existing row geometry.
            if (e.ViewportWidthChange != 0) _layouts.Clear();
            _surface.InvalidateVisual();
        };
        SizeChanged += (_, _) => { _layouts.Clear(); _surface.InvalidateVisual(); };
        _surface.MouseLeftButtonDown += BeginSelection;
        _surface.MouseMove += ExtendSelection;
        _surface.AddHandler(Mouse.MouseMoveEvent, new MouseEventHandler((_, e) =>
        {
            var link = LinkAt(e.GetPosition(_surface));
            _surface.ToolTip = link is null ? null : "Click to open link";
            if (link is null) _surface.ClearValue(CursorProperty);
            else _surface.Cursor = Cursors.Hand;
        }), true);
        _surface.MouseLeave += (_, _) => { _surface.ToolTip = null; _surface.ClearValue(CursorProperty); };
        _surface.MouseLeftButtonUp += (_, e) =>
        {
            if (!_dragging) return;
            _dragging = false;
            _surface.ReleaseMouseCapture();
            if (HasSelection) CopySelection(false);
            e.Handled = true;
        };
    }

    public void Present(TerminalSnapshot snapshot, bool smartRtl, double cellWidth,
        double lineHeight, bool followOutput, bool rowRtl = false)
    {
        IsUpdatingScroll = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle,
            () => IsUpdatingScroll = false);
        var trimmed = _snapshot is null ? 0 : snapshot.ScrollbackStartIndex - _snapshot.ScrollbackStartIndex;
        if (_snapshot?.Modes.AlternateScreen != snapshot.Modes.AlternateScreen)
            ClearSelection();
        else if (trimmed > 0)
        {
            if (_anchor is { } a && _end is { } b && a.Row >= trimmed && b.Row >= trimmed)
            { _anchor = (a.Row - (int)trimmed, a.Offset); _end = (b.Row - (int)trimmed, b.Offset); }
            else ClearSelection();
        }
        var fontKey = $"{FontFamily.Source}|{FontSize}|{FontWeight}|{FontStyle}|{VisualTreeHelper.GetDpi(this).PixelsPerDip}";
        var sameFrame = _snapshot is { } previous && trimmed == 0 &&
            _smartRtl == smartRtl && _rowRtl == rowRtl && _cellWidth == cellWidth &&
            _lineHeight == lineHeight && _fontKey == fontKey && previous.Modes == snapshot.Modes &&
            previous.CursorVisible == snapshot.CursorVisible && previous.CursorRow == snapshot.CursorRow &&
            previous.CursorColumn == snapshot.CursorColumn && previous.Lines.Count == snapshot.Lines.Count &&
            previous.Lines.Zip(snapshot.Lines).All(pair => ReferenceEquals(pair.First, pair.Second) ||
                pair.First.CellLength == pair.Second.CellLength && pair.First.Runs.SequenceEqual(pair.Second.Runs));
        if (trimmed != 0 || _smartRtl != smartRtl || _rowRtl != rowRtl || _cellWidth != cellWidth ||
            _lineHeight != lineHeight || _fontKey != fontKey ||
            _snapshot?.Modes.AlternateScreen != snapshot.Modes.AlternateScreen)
            _layouts.Clear();
        if (_fontKey != fontKey) _glyphCache.Clear();
        _fontKey = fontKey;
        _snapshot = snapshot;
        _smartRtl = smartRtl;
        _rowRtl = rowRtl;
        _cellWidth = cellWidth;
        _lineHeight = lineHeight;
        UpdatePointerCursor();
        _surface.Height = Math.Max(lineHeight, snapshot.Lines.Count * lineHeight);
        if (!sameFrame) _surface.InvalidateVisual();
        if (followOutput) _scroll.ScrollToEnd();
        else if (trimmed > 0) _scroll.ScrollToVerticalOffset(Math.Max(0, VerticalOffset - trimmed * lineHeight));
    }

    public void Clear()
    {
        _snapshot = null;
        _layouts.Clear();
        _surface.Height = _lineHeight;
        ClearSelection();
        UpdatePointerCursor();
        _surface.InvalidateVisual();
    }

    /// <summary>
    /// The I-beam belongs to text selection. As soon as a program asks for mouse
    /// reports it owns the pointer: every click goes to its own widgets, so the
    /// user needs the normal arrow back (conhost and Windows Terminal do the
    /// same). Shift still falls through to local selection.
    /// </summary>
    private void UpdatePointerCursor()
    {
        var tracking = _snapshot?.Modes is { MouseTrackingMode: > 0, SgrMouse: true };
        SetCurrentValue(CursorProperty, tracking ? Cursors.Arrow : Cursors.IBeam);
    }

    public void ScrollToVerticalOffset(double offset) => _scroll.ScrollToVerticalOffset(offset);
    public bool TryGetGridCell(MouseEventArgs e, out int x, out int y) =>
        TryGetGridCell(e.GetPosition(_surface), out x, out y);

    /// <summary>
    /// Maps a point in surface space to the 1-based terminal cell the program
    /// should receive. Kept separate from the mouse-event overload so the
    /// mapping can be checked without a live pointer.
    /// </summary>
    public bool TryGetGridCell(Point point, out int x, out int y)
    {
        var row = (int)Math.Floor(point.Y / _lineHeight);
        x = GetLogicalColumn(row, point.X) + 1;
        y = row - (_snapshot?.ScrollbackCount ?? 0) + 1;
        return point.X >= 0 && point.X < ViewportWidth && point.Y >= VerticalOffset &&
            point.Y < VerticalOffset + ViewportHeight && y > 0;
    }

    /// <summary>
    /// Human readable snapshot of where a mouse event landed. Used by the mouse
    /// diagnostics log so a "the widget ignores my click" report can be checked
    /// against the cell the application actually received.
    /// </summary>
    internal string DescribeCell(MouseEventArgs e)
    {
        var point = e.GetPosition(_surface);
        var row = (int)Math.Floor(point.Y / _lineHeight);
        var physical = (int)Math.Floor(point.X / _cellWidth);
        var logical = GetLogicalColumn(row, point.X);
        var text = _snapshot is not null && row >= 0 && row < _snapshot.Lines.Count
            ? Text(_snapshot.Lines[row])
            : string.Empty;
        var from = Math.Clamp(logical - 8, 0, text.Length);
        var to = Math.Clamp(logical + 9, from, text.Length);
        return $"point=({point.X:0.0},{point.Y:0.0}) row={row} physCol={physical} logCol={logical}" +
            $" cell={_cellWidth:0.00}x{_lineHeight:0.00} viewport={ViewportWidth:0.0}x{ViewportHeight:0.0}" +
            $" offset={VerticalOffset:0.0} scrollback={_snapshot?.ScrollbackCount ?? -1}" +
            $" alt={_snapshot?.Modes.AlternateScreen} cells=\"{text.Substring(from, to - from)}\"";
    }

    private int GetLogicalColumn(int row, double visualX)
    {
        var physicalColumn = (int)Math.Floor(visualX / _cellWidth);
        if (_snapshot is null || row < 0 || row >= _snapshot.Lines.Count ||
            (!_snapshot.Lines[row].ContainsRightToLeft && !_rowRtl))
            return physicalColumn;

        // TUI applications receive logical terminal columns, not the positions
        // after bidi layout. Use the same shaped cells as local selection.
        var layout = Layout(row);
        var hit = layout.Cells.FirstOrDefault(cell => cell.Width > 0 &&
            visualX >= cell.X && visualX < cell.X + cell.Width);
        if (hit is null) return physicalColumn;
        var column = 0;
        foreach (var cell in layout.Cells.OrderBy(cell => cell.Start))
        {
            var columns = (int)Math.Round(cell.GridWidth / _cellWidth);
            if (ReferenceEquals(cell, hit))
            {
                var fraction = (visualX - cell.X) / cell.Width;
                if (cell.Rtl) fraction = 1 - fraction;
                return column + Math.Clamp((int)(fraction * columns), 0, Math.Max(0, columns - 1));
            }
            column += columns;
        }
        return physicalColumn;
    }
    public void ClearSelection() { _anchor = _end = null; _surface.InvalidateVisual(); }
    public void SelectAll()
    {
        if (_snapshot is not { Lines.Count: > 0 } snapshot) return;
        _anchor = (0, 0);
        _end = (snapshot.Lines.Count - 1, Text(snapshot.Lines[^1]).Length);
        _surface.InvalidateVisual();
    }

    public void CopySelection(bool clear = true)
    {
        if (!HasSelection || _snapshot is null) return;
        var text = GetSelectedText();
        if (string.IsNullOrEmpty(text)) return;

        for (var i = 0; i < 3; i++)
        {
            try
            {
                Clipboard.SetDataObject(text, false);
                break;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                System.Threading.Thread.Sleep(5);
            }
        }

        if (clear) ClearSelection();
    }

    public string GetSelectedText()
    {
        if (!HasSelection || _snapshot is null) return string.Empty;
        var (start, end) = SelectionRange();
        var result = new StringBuilder();
        for (var row = start.Row; row <= end.Row && row < _snapshot.Lines.Count; row++)
        {
            var text = Text(_snapshot.Lines[row]);
            var from = row == start.Row ? Math.Clamp(start.Offset, 0, text.Length) : 0;
            var to = row == end.Row ? Math.Clamp(end.Offset, 0, text.Length) : text.Length;
            // Soft-wrapped rows are one logical line: joining them keeps a
            // copied command or URL usable instead of breaking it at the pane
            // width.
            if (row > start.Row && !_snapshot.Lines[row].WrappedFromPrevious) result.AppendLine();
            if (from < to && text.Length > 0)
                result.Append(text[from..to]);
        }
        return result.ToString();
    }

    public ((int Row, int Offset) Start, (int Row, int Offset) End) SelectionRange()
    {
        var a = _anchor!.Value; var b = _end!.Value;
        return a.Row < b.Row || a.Row == b.Row && a.Offset <= b.Offset ? (a, b) : (b, a);
    }

    public int GetLineTextLength(int row)
    {
        if (_snapshot is null || row < 0 || row >= _snapshot.Lines.Count)
            return 0;
        return Text(_snapshot.Lines[row]).Length;
    }

    public int GetLogicalColumnFromOffset(int row, int offset)
    {
        if (_snapshot is null || row < 0 || row >= _snapshot.Lines.Count)
            return offset;

        var text = Text(_snapshot.Lines[row]);
        if (text.Length == 0 || offset <= 0)
            return 0;

        var layout = Layout(row);
        var col = 0;
        foreach (var cell in layout.Cells.OrderBy(c => c.Start))
        {
            if (cell.Start >= offset)
                break;
            var columns = (int)Math.Round(cell.GridWidth / _cellWidth);
            col += Math.Max(1, columns);
        }
        return col;
    }

    public bool IsLinkAt(MouseEventArgs e) => LinkAt(e.GetPosition(_surface)) is not null;

    private Uri? LinkAt(Point point)
    {
        if (_snapshot is null || point.Y < VerticalOffset || point.Y >= VerticalOffset + ViewportHeight ||
            point.X < 0 || point.X >= ViewportWidth) return null;
        var row = (int)(point.Y / _lineHeight);
        if (row < 0 || row >= _snapshot.Lines.Count) return null;
        var layout = Layout(row);
        var cell = layout.Cells.FirstOrDefault(cell => point.X >= cell.X && point.X < cell.X + cell.Width);
        if (cell is null || cell.Style.Hidden) return null;
        foreach (Match match in Links.Matches(layout.Text))
        {
            var address = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')');
            if (cell.Start < match.Index || cell.Start >= match.Index + address.Length) continue;
            if (address.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) address = "https://" + address;
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri)) return uri;
        }
        return null;
    }

    private void BeginSelection(object sender, MouseButtonEventArgs e)
    {
        Focus();
        var hit = Hit(e.GetPosition(_surface));
        if (hit is null) return;
        if (LinkAt(e.GetPosition(_surface)) is { } uri)
        {
            LinkRequested?.Invoke(uri);
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 3 && _snapshot is not null)
        {
            var lineLength = Text(_snapshot.Lines[hit.Value.Row]).Length;
            var promptOffset = GetPromptOffset(hit.Value.Row);
            if (promptOffset > 0 && hit.Value.Offset >= promptOffset)
            {
                _anchor = (hit.Value.Row, promptOffset);
                _end = (hit.Value.Row, lineLength);
            }
            else
            {
                _anchor = (hit.Value.Row, 0);
                _end = (hit.Value.Row, lineLength);
            }
        }
        else if (e.ClickCount == 2 && _snapshot is not null)
        {
            var text = Text(_snapshot.Lines[hit.Value.Row]);
            var offset = Math.Clamp(hit.Value.Offset, 0, text.Length);
            if (text.Length > 0)
            {
                if (offset == text.Length && offset > 0)
                    offset--;

                var isSpace = char.IsWhiteSpace(text[offset]);
                var start = offset;
                var end = offset;

                while (start > 0 && char.IsWhiteSpace(text[start - 1]) == isSpace)
                    start--;
                while (end < text.Length && char.IsWhiteSpace(text[end]) == isSpace)
                    end++;

                _anchor = (hit.Value.Row, start);
                _end = (hit.Value.Row, end);
            }
            else
            {
                _anchor = _end = hit;
            }
        }
        else
        {
            _anchor = _end = hit;
        }

        _dragging = true;
        _surface.CaptureMouse();
        _surface.InvalidateVisual();
        e.Handled = true;
    }

    private int GetPromptOffset(int row)
    {
        if (_snapshot is null || row < 0 || row >= _snapshot.Lines.Count)
            return 0;

        var line = _snapshot.Lines[row];
        var offset = 0;
        var foundPrompt = false;

        foreach (var run in line.Runs)
        {
            var isPromptColor = run.Style.Foreground is { Red: 197, Green: 15, Blue: 31 };
            if (isPromptColor)
            {
                foundPrompt = true;
                offset += run.Text.Length;
            }
            else if (foundPrompt)
            {
                if (run.Text.StartsWith(" "))
                    offset += 1;
                break;
            }
        }

        return foundPrompt ? offset : 0;
    }

    private void ExtendSelection(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(_surface);
        if (point.Y < VerticalOffset) _scroll.ScrollToVerticalOffset(VerticalOffset - _lineHeight);
        if (point.Y > VerticalOffset + _scroll.ViewportHeight) _scroll.ScrollToVerticalOffset(VerticalOffset + _lineHeight);
        _end = Hit(point);
        _surface.InvalidateVisual();
        e.Handled = true;
    }

    private (int Row, int Offset)? Hit(Point point)
    {
        if (_snapshot is not { Lines.Count: > 0 }) return null;

        if (point.Y < 0)
            return (0, 0);

        if (point.Y >= _snapshot.Lines.Count * _lineHeight)
        {
            var lastRow = _snapshot.Lines.Count - 1;
            return (lastRow, Text(_snapshot.Lines[lastRow]).Length);
        }

        var row = Math.Clamp((int)(point.Y / _lineHeight), 0, _snapshot.Lines.Count - 1);
        var line = _snapshot.Lines[row];
        var layout = Layout(row);
        var text = Text(line);

        if (layout.Cells.Count == 0 || text.Length == 0)
            return (row, 0);

        var rightAlign = _rowRtl || SmartRtl.ShouldRightAlign(line, _smartRtl, _snapshot.Modes.AlternateScreen);
        var minX = layout.Cells.Min(c => c.X);
        var maxX = layout.Cells.Max(c => c.X + c.Width);

        if (point.X <= minX)
            return (row, rightAlign ? text.Length : 0);

        if (point.X >= maxX)
            return (row, rightAlign ? 0 : text.Length);

        var hit = layout.Cells.FirstOrDefault(cell => point.X >= cell.X && point.X < cell.X + cell.Width);
        if (hit is not null)
        {
            var after = point.X >= hit.X + hit.Width / 2;
            return (row, (after != hit.Rtl) ? hit.Start + hit.Length : hit.Start);
        }

        var closest = layout.Cells.MinBy(cell => Math.Abs(cell.X + cell.Width / 2 - point.X));
        if (closest is null) return (row, 0);
        var afterClosest = point.X >= closest.X + closest.Width / 2;
        return (row, (afterClosest != closest.Rtl) ? closest.Start + closest.Length : closest.Start);
    }

    private RowLayout Layout(int row)
    {
        var line = _snapshot!.Lines[row];
        // Screen snapshots recreate line objects even when their contents are unchanged.
        if (_layouts.TryGetValue(row, out var cached) &&
            (ReferenceEquals(cached.Source, line) ||
             cached.Source.CellLength == line.CellLength && cached.Source.Runs.SequenceEqual(line.Runs)))
            return cached;
        var text = Text(line);
        var alternateScreen = _snapshot.Modes.AlternateScreen;
        var rightAlign = _rowRtl || SmartRtl.ShouldRightAlign(line, _smartRtl, alternateScreen);
        // Paragraph direction is independent of screen-grid alignment. Shaping
        // Arabic/Persian spans remains active even when Smart RTL is disabled.
        var baseRtl = _rowRtl || (_smartRtl && line.ContainsRightToLeft);
        var cells = new List<DrawCell>();
        var glyphs = new List<DrawGlyph>();
        var elements = new List<(int Start, int Length, int Width)>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            elements.Add((enumerator.ElementIndex, element.Length,
                element.EnumerateRunes().Max(TerminalBuffer.GetCellWidth)));
        }

        if (alternateScreen && baseRtl && !_rowRtl)
            LayoutScreenLine(line, text, elements, cells, glyphs);
        else
            LayoutFlowLine(line, text, elements, baseRtl, rightAlign, cells, glyphs);

        // Logical order keeps selection, hit testing and the cursor walk stable
        // no matter which visual direction produced the cells.
        cells.Sort((left, right) => left.Start.CompareTo(right.Start));

        var result = new RowLayout(line, text, cells, glyphs);
        _layouts[row] = result;
        return result;
    }

    /// <summary>
    /// Full-screen programs own the grid: every cell they draw has to stay where
    /// they put it, borders and padding included. Mirroring the whole row moved
    /// opencode's panel frame to the wrong side and pushed text fragments onto
    /// the edges. Only the text between the frame and the padding is reordered,
    /// so Persian reads right-to-left without disturbing the layout.
    /// </summary>
    private void LayoutScreenLine(
        TerminalLine line,
        string text,
        List<(int Start, int Length, int Width)> elements,
        List<DrawCell> cells,
        List<DrawGlyph> glyphs)
    {
        var cellOffsets = new int[elements.Count];
        for (var index = 1; index < elements.Count; index++)
            cellOffsets[index] = cellOffsets[index - 1] + elements[index - 1].Width;

        var first = -1;
        var last = -1;
        for (var index = 0; index < elements.Count; index++)
        {
            if (IsLayoutDecoration(text, elements[index])) continue;
            if (first < 0) first = index;
            last = index;
        }

        for (var index = 0; index < elements.Count; index++)
        {
            if (index >= first && index <= last) continue;
            var element = elements[index];
            EmitCell(line, text, element, cellOffsets[index] * _cellWidth, cells, glyphs);
        }

        if (first < 0) return;

        var contentStartCell = cellOffsets[first];
        var contentCells = cellOffsets[last] + elements[last].Width - contentStartCell;
        var contentStart = elements[first].Start;
        var contentEnd = elements[last].Start + elements[last].Length;

        foreach (var span in SmartRtl.GetDirectionalSpans(
            text.Substring(contentStart, contentEnd - contentStart), true))
        {
            var start = contentStart + span.Start;
            var end = start + span.Length;
            var startCell = cellOffsets[CellIndexAt(elements, start)];
            var endCell = end >= text.Length
                ? cellOffsets[last] + elements[last].Width
                : cellOffsets[CellIndexAt(elements, end)];
            var spanWidth = (endCell - startCell) * _cellWidth;
            // Mirror inside the text box: an RTL paragraph starts at its right
            // edge, so the first logical span ends up rightmost.
            var mirroredCell = 2 * contentStartCell + contentCells - endCell;
            EmitSpan(line, text,
                elements.Where(item => item.Start >= start && item.Start < end).ToArray(),
                span.IsRightToLeft, mirroredCell * _cellWidth, spanWidth, cells, glyphs);
        }
    }

    /// <summary>Flow layout for normal shell output: spans fill the row in order.</summary>
    private void LayoutFlowLine(
        TerminalLine line,
        string text,
        List<(int Start, int Length, int Width)> elements,
        bool baseRtl,
        bool rightAlign,
        List<DrawCell> cells,
        List<DrawGlyph> glyphs)
    {
        var spans = line.ContainsRightToLeft
            ? SmartRtl.GetDirectionalSpans(text, baseRtl)
            : text.Length == 0 ? [] : new[] { new DirectionalSpan(0, text.Length, false) };
        var totalWidth = elements.Sum(item => item.Width) * _cellWidth;
        var x = rightAlign ? Math.Max(0, _scroll.ViewportWidth - totalWidth) : 0;
        foreach (var span in baseRtl ? spans.Reverse() : spans)
        {
            var members = elements
                .Where(item => item.Start >= span.Start && item.Start < span.Start + span.Length)
                .ToArray();
            var spanWidth = members.Sum(item => item.Width) * _cellWidth;
            EmitSpan(line, text, members, span.IsRightToLeft, x, spanWidth, cells, glyphs);
            x += spanWidth;
        }
    }

    private void EmitSpan(
        TerminalLine line,
        string text,
        (int Start, int Length, int Width)[] members,
        bool rtl,
        double x,
        double spanWidth,
        List<DrawCell> cells,
        List<DrawGlyph> glyphs)
    {
        var advance = 0.0;
        foreach (var member in members)
            EmitCell(line, text, member,
                x + (rtl ? spanWidth - advance - member.Width * _cellWidth : advance),
                rtl, cells, glyphs, ref advance);

        // Keep word separators at terminal-cell width. Shaping an entire padded
        // row scales its spaces along with proportional Arabic fallback glyphs.
        // Words still span ANSI style boundaries, preserving Arabic joining.
        if (!rtl || members.Length == 0) return;
        for (var i = 0; i < members.Length;)
        {
            var start = i++;
            var whitespace = char.IsWhiteSpace(text[members[start].Start]);
            while (i < members.Length && char.IsWhiteSpace(text[members[i].Start]) == whitespace) i++;
            var firstOffset = members[start].Start;
            var endOffset = members[i - 1].Start + members[i - 1].Length;
            var segment = cells.Where(cell => cell.Start >= firstOffset && cell.Start < endOffset).ToArray();
            if (segment.Length == 0) continue;
            glyphs.Add(new DrawGlyph(text.Substring(firstOffset, endOffset - firstOffset),
                segment.Min(cell => cell.X), segment.Sum(cell => cell.Width), true,
                firstOffset, StyleAt(line, firstOffset)));
        }
    }

    private void EmitCell(
        TerminalLine line,
        string text,
        (int Start, int Length, int Width) element,
        double x,
        bool rtl,
        List<DrawCell> cells,
        List<DrawGlyph> glyphs,
        ref double advance)
    {
        var width = element.Width * _cellWidth;
        var style = StyleAt(line, element.Start);
        cells.Add(new DrawCell(element.Start, element.Length, x, width, rtl, style));
        advance += width;
        // Shaped RTL runs are emitted per word below, so a cell must not also
        // draw its own isolated letter.
        if (!rtl && width > 0 && !char.IsWhiteSpace(text[element.Start]))
            glyphs.Add(new DrawGlyph(text.Substring(element.Start, element.Length), x, width, false, element.Start, style));
    }

    private void EmitCell(
        TerminalLine line,
        string text,
        (int Start, int Length, int Width) element,
        double x,
        List<DrawCell> cells,
        List<DrawGlyph> glyphs)
    {
        var advance = 0.0;
        EmitCell(line, text, element, x, false, cells, glyphs, ref advance);
    }

    /// <summary>
    /// Panel frames, block art and padding belong to the program. Reordering
    /// them tears the layout apart, so they keep their original cells.
    /// </summary>
    private static bool IsLayoutDecoration(
        string text,
        (int Start, int Length, int Width) element)
    {
        foreach (var rune in text.AsSpan(element.Start, element.Length).EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            var value = rune.Value;
            return value is >= 0x2500 and <= 0x259f // box drawing, block elements
                or >= 0x2800 and <= 0x28ff;       // braille (progress bars)
        }

        return true;
    }

    private static int CellIndexAt(
        List<(int Start, int Length, int Width)> elements,
        int offset)
    {
        for (var index = elements.Count - 1; index > 0; index--)
            if (elements[index].Start <= offset) return index;
        return 0;
    }

    private static readonly Brush SelectionBrush = CreateFrozenBrush(Color.FromArgb(100, 70, 125, 200));

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static TerminalStyle StyleAt(TerminalLine line, int offset)
    {
        foreach (var run in line.Runs) { if (offset < run.Text.Length) return run.Style; offset -= run.Text.Length; }
        return default;
    }
    private static string Text(TerminalLine line) => string.Concat(line.Runs.Select(run => run.Text));
    private Brush BrushFor(TerminalColor color)
    {
        if (_brushes.TryGetValue(color, out var cached)) return cached;
        if (_brushes.Count >= 1024) _brushes.Clear();
        var brush = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
        brush.Freeze();
        _brushes[color] = brush;
        return brush;
    }
    private static (TerminalColor Foreground, TerminalColor Background) Colors(TerminalStyle style)
    {
        var fg = style.Foreground ?? new TerminalColor(230, 230, 230);
        var bg = style.Background ?? new TerminalColor(12, 12, 12);
        if (style.Inverse) (fg, bg) = (bg, fg);
        if (style.Dim) fg = new((byte)(fg.Red * .55 + bg.Red * .45), (byte)(fg.Green * .55 + bg.Green * .45), (byte)(fg.Blue * .55 + bg.Blue * .45));
        if (style.Hidden) fg = bg;
        return (fg, bg);
    }

    private void Draw(DrawingContext dc)
    {
        if (_snapshot is null) { _surface.RetainRows(0, 0); return; }
        var top = VerticalOffset;
        _surface.SetViewport(new Rect(0, top, Math.Max(0, _scroll.ViewportWidth), Math.Max(0, _scroll.ViewportHeight)), Background);
        dc.PushClip(new RectangleGeometry(new Rect(0, top, Math.Max(0, _scroll.ViewportWidth), Math.Max(0, _scroll.ViewportHeight))));
        var first = Math.Max(0, (int)(top / _lineHeight));
        var last = Math.Min(_snapshot.Lines.Count, (int)Math.Ceiling((top + _scroll.ViewportHeight) / _lineHeight) + 1);
        foreach (var key in _layouts.Keys.Where(key => key < first || key >= last).ToArray()) _layouts.Remove(key);
        _surface.RetainRows(first, last);
        for (var row = first; row < last; row++)
        {
            var layout = Layout(row); var y = row * _lineHeight;
            if (layout.Drawing is null)
            {
                var drawing = new DrawingGroup();
                // Graphics use hard, adjoining cell edges; text keeps its own antialiasing.
                RenderOptions.SetEdgeMode(drawing, EdgeMode.Aliased);
                using (var rowContext = drawing.Open()) DrawRow(rowContext, layout);
                if (drawing.CanFreeze) drawing.Freeze();
                layout.Drawing = drawing;
            }
            _surface.SetRow(row, layout.Drawing, y);
            if (HasSelection)
            {
                var (start, end) = SelectionRange();
                if (row >= start.Row && row <= end.Row)
                {
                    var rowFrom = row == start.Row ? start.Offset : 0;
                    var rowTo = row == end.Row ? end.Offset : int.MaxValue;
                    foreach (var cell in layout.Cells.Where(cell => cell.Start + cell.Length > rowFrom && cell.Start < rowTo))
                        dc.DrawRectangle(SelectionBrush, null, new Rect(cell.X, y, cell.Width, _lineHeight));
                }
            }
            if (_snapshot.CursorVisible && row == _snapshot.CursorRow)
            {
                var column = 0; DrawCell? cursor = null;
                foreach (var cell in layout.Cells.OrderBy(cell => cell.Start))
                { if (_snapshot.CursorColumn >= column && _snapshot.CursorColumn < column + cell.GridWidth / _cellWidth) { cursor = cell; break; } column += (int)Math.Round(cell.GridWidth / _cellWidth); }
                var cursorX = cursor?.X ?? _snapshot.CursorColumn * _cellWidth;
                if (cursor is not null && cursor.Rtl) cursorX = cursor.X + cursor.Width - 2.0;
                var rect = new Rect(cursorX, y, 2.0, _lineHeight);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(90, 230, 230, 230)), new Pen(Brushes.LightGray, 1), rect);
            }
        }
        dc.Pop();
    }
    private void DrawRow(DrawingContext dc, RowLayout layout)
    {
        const double y = 0;
        // Merge adjacent backgrounds: fewer draw calls and no fractional-cell seams.
        var ordered = layout.Cells.OrderBy(cell => cell.X).ToArray();
        for (var index = 0; index < ordered.Length;)
        {
            var cell = ordered[index++];
            var color = Colors(cell.Style).Background;
            var right = cell.X + cell.Width;
            while (index < ordered.Length && Math.Abs(ordered[index].X - right) < .01 &&
                Colors(ordered[index].Style).Background == color)
            {
                right = ordered[index].X + ordered[index].Width;
                index++;
            }
            dc.DrawRectangle(BrushFor(color), null, new Rect(cell.X, y, right - cell.X, _lineHeight));
        }
        var links = Links.Matches(layout.Text);
        foreach (var glyph in layout.Glyphs)
        {
            // Spaces already have their backgrounds painted. Only decorated spaces
            // need a text drawing; TUI panels can contain thousands of plain spaces.
            if (glyph.Text == " " && !glyph.Style.Underline && !glyph.Style.Strikethrough &&
                !links.Cast<Match>().Any(link => glyph.Start >= link.Index && glyph.Start < link.Index + link.Length))
                continue;
            if (DrawBlock(dc, glyph, y) || DrawBox(dc, glyph, y)) continue;
            var formatted = glyph.Formatted;
            var cacheable = !glyph.Rtl && glyph.Text.Length == 1;
            var isLink = links.Cast<Match>().Any(link => glyph.Start >= link.Index && glyph.Start < link.Index + link.Length);
            var glyphKey = (glyph.Text, glyph.Style, isLink);
            if (formatted is null && cacheable) _glyphCache.TryGetValue(glyphKey, out formatted);
            if (formatted is null)
            {
            var hasArabic = glyph.Text.EnumerateRunes().Any(rune => rune.Value is >= 0x0600 and <= 0x06ff);
            var hasLatinQ = glyph.Text.Contains('?');
            if (hasArabic || hasLatinQ)
                InputDebug.Log($"RENDER glyph={InputDebug.CodePoints(glyph.Text)} rtl={glyph.Rtl} font={(hasArabic || hasLatinQ ? "B Nazanin" : "default")}");
            formatted = new FormattedText(glyph.Text, CultureInfo.CurrentCulture,
                glyph.Rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                new Typeface(glyph.Text.EnumerateRunes().Any(rune => rune.Value >= 0x1f000)
                    ? new FontFamily("Segoe UI Emoji")
                    : hasArabic
                        ? new FontFamily("B Nazanin")
                        : hasLatinQ
                            ? new FontFamily("B Nazanin")
                            : FontFamily, glyph.Style.Italic ? FontStyles.Italic : FontStyle,
                    glyph.Style.Bold ? FontWeights.Bold : FontWeight, FontStretch), FontSize,
                BrushFor(Colors(glyph.Style).Foreground), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            for (var index = 0; index < glyph.Text.Length;)
            {
                var style = StyleAt(layout.Source, glyph.Start + index);
                var end = index + 1;
                while (end < glyph.Text.Length && StyleAt(layout.Source, glyph.Start + end) == style) end++;
                formatted.SetForegroundBrush(BrushFor(Colors(style).Foreground), index, end - index);
                formatted.SetFontWeight(style.Bold ? FontWeights.Bold : FontWeight, index, end - index);
                formatted.SetFontStyle(style.Italic ? FontStyles.Italic : FontStyle, index, end - index);
                var decorations = new TextDecorationCollection();
                if (style.Underline) decorations.Add(TextDecorations.Underline[0]);
                if (style.Strikethrough) decorations.Add(TextDecorations.Strikethrough[0]);
                formatted.SetTextDecorations(decorations, index, end - index);
                index = end;
            }
            foreach (Match link in links)
            {
                var start = Math.Max(glyph.Start, link.Index); var end = Math.Min(glyph.Start + glyph.Text.Length, link.Index + link.Length);
                if (end <= start) continue;
                if (glyph.Style.Hidden) continue;
                formatted.SetForegroundBrush(Brushes.CornflowerBlue, start - glyph.Start, end - start);
                formatted.SetTextDecorations(TextDecorations.Underline, start - glyph.Start, end - start);
            }
            glyph.Formatted = formatted;
            if (cacheable)
            {
                if (_glyphCache.Count >= 2048) _glyphCache.Clear();
                _glyphCache[glyphKey] = formatted;
            }
            }
            glyph.Formatted = formatted;
            // Proportional Arabic fallback glyphs (B Nazanin) must not be
            // squeezed into a monospace cell: clipping or scaling them to
            // cell width distorts the shape (the Persian '؟' came out as a
            // triangle). Let them render at natural size.
            var isArabicGlyph = glyph.Text.EnumerateRunes().Any(rune => rune.Value is >= 0x0600 and <= 0x06ff) || glyph.Text.Contains('?');
            // Italic ink can extend past its advance width (notably f and j).
            // Preserve that overhang; the surface still clips to the viewport.
            double overhang;
            if (isArabicGlyph) overhang = FontSize;
            else if (glyph.Style.Italic || FontStyle != FontStyles.Normal) overhang = FontSize / 2;
            else overhang = 0;
            dc.PushClip(new RectangleGeometry(new Rect(glyph.X - overhang, y, glyph.Width + 2 * overhang, _lineHeight)));
            var scale = isArabicGlyph ? 1 : glyph.Rtl && formatted.WidthIncludingTrailingWhitespace > 0 ? glyph.Width / formatted.WidthIncludingTrailingWhitespace : 1;
            var origin = glyph.Rtl ? glyph.X + glyph.Width : glyph.X;
            if (glyph.Rtl && !string.IsNullOrWhiteSpace(glyph.Text))
            {
                // Selection, links and caret use the same shaped glyph positions
                // that DrawText uses, including ligatures and variable-width letters.
                for (var i = 0; i < layout.Cells.Count; i++)
                {
                    var cell = layout.Cells[i];
                    if (cell.Start < glyph.Start || cell.Start >= glyph.Start + glyph.Text.Length) continue;
                    var geometry = formatted.BuildHighlightGeometry(new Point(origin, 0), cell.Start - glyph.Start, cell.Length);
                    if (geometry is null || geometry.Bounds.IsEmpty) continue;
                    var bounds = geometry.Bounds;
                    layout.Cells[i] = cell with { X = origin + (bounds.Left - origin) * scale, Width = bounds.Width * scale };
                }
            }
            dc.PushTransform(new ScaleTransform(scale, 1, origin, y));
            dc.DrawText(formatted, new Point(origin, y + Math.Max(0, (_lineHeight - formatted.Height) / 2)));
            dc.Pop(); dc.Pop();
        }
        foreach (var hidden in layout.Cells.Where(cell => cell.Style.Hidden))
            dc.DrawRectangle(BrushFor(Colors(hidden.Style).Background), null,
                new Rect(hidden.X, y, hidden.Width, _lineHeight));
    }

    private sealed class Surface : FrameworkElement
    {
        private readonly TerminalView _owner;
        private readonly VisualCollection _visuals;
        private readonly DrawingVisual _background = new(), _overlay = new();
        private readonly Dictionary<int, (DrawingVisual Visual, DrawingGroup Drawing, double Y)> _rows = [];
        private Rect _viewport = Rect.Empty;
        private Brush? _backgroundBrush;
        private bool _pending;
        public int RowDrawCount { get; private set; }

        public Surface(TerminalView owner)
        {
            _owner = owner;
            _visuals = new VisualCollection(this) { _background, _overlay };
        }
        protected override int VisualChildrenCount => _visuals.Count;
        protected override Visual GetVisualChild(int index) => _visuals[index];

        // Retain each row independently so a cursor or spinner does not dirty every row.
        public new void InvalidateVisual()
        {
            if (_pending) return;
            _pending = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
            {
                _pending = false;
                using var dc = _overlay.RenderOpen();
                _owner.Draw(dc);
            });
        }
        public void SetViewport(Rect viewport, Brush background)
        {
            if (_viewport == viewport && ReferenceEquals(background, _backgroundBrush)) return;
            _viewport = viewport;
            _backgroundBrush = background;
            Clip = new RectangleGeometry(viewport);
            using var dc = _background.RenderOpen();
            dc.DrawRectangle(background, null, viewport);
        }
        public void RetainRows(int first, int last)
        {
            foreach (var row in _rows.Keys.Where(row => row < first || row >= last).ToArray())
            {
                _visuals.Remove(_rows[row].Visual);
                _rows.Remove(row);
            }
        }
        public void SetRow(int row, DrawingGroup drawing, double y)
        {
            var exists = _rows.TryGetValue(row, out var old);
            var visual = exists ? old.Visual : new DrawingVisual();
            if (!exists) _visuals.Insert(_visuals.Count - 1, visual);
            if (!exists || old.Y != y) visual.Transform = new TranslateTransform(0, y);
            if (!exists || !ReferenceEquals(old.Drawing, drawing))
            {
                using var dc = visual.RenderOpen();
                dc.DrawDrawing(drawing);
                RowDrawCount++;
            }
            _rows[row] = (visual, drawing, y);
        }
    }
    private sealed record DrawCell(int Start, int Length, double X, double Width, bool Rtl, TerminalStyle Style)
    {
        public double GridWidth { get; init; } = Width;
    }
    private sealed record DrawGlyph(string Text, double X, double Width, bool Rtl, int Start, TerminalStyle Style)
    {
        public FormattedText? Formatted { get; set; }
    }
    private sealed record RowLayout(TerminalLine Source, string Text, List<DrawCell> Cells, List<DrawGlyph> Glyphs)
    {
        public DrawingGroup? Drawing { get; set; }
    }

    private bool DrawBlock(DrawingContext dc, DrawGlyph glyph, double y)
    {
        if (glyph.Text.Length != 1 || glyph.Text[0] is < '\u2580' or > '\u259f') return false;
        var code = glyph.Text[0];
        var (foreground, background) = Colors(glyph.Style);
        var brush = BrushFor(foreground);
        void Fill(double left, double top, double width, double height) =>
            dc.DrawRectangle(brush, null, new Rect(glyph.X + left * glyph.Width,
                y + top * _lineHeight, width * glyph.Width, height * _lineHeight));

        if (code == '\u2580') Fill(0, 0, 1, .5);
        else if (code <= '\u2588')
        {
            var height = (code - 0x2580) / 8.0;
            Fill(0, 1 - height, 1, height);
        }
        else if (code <= '\u258f') Fill(0, 0, (0x2590 - code) / 8.0, 1);
        else if (code == '\u2590') Fill(.5, 0, .5, 1);
        else if (code <= '\u2593')
        {
            var amount = (code - 0x2590) / 4.0;
            byte Blend(byte fg, byte bg) => (byte)Math.Round(fg * amount + bg * (1 - amount));
            brush = BrushFor(new TerminalColor(Blend(foreground.Red, background.Red),
                Blend(foreground.Green, background.Green), Blend(foreground.Blue, background.Blue)));
            Fill(0, 0, 1, 1);
        }
        else if (code == '\u2594') Fill(0, 0, 1, .125);
        else if (code == '\u2595') Fill(.875, 0, .125, 1);
        else
        {
            // Quadrants: upper-left, upper-right, lower-left, lower-right.
            var mask = code switch
            {
                '\u2596' => 4, '\u2597' => 8, '\u2598' => 1, '\u2599' => 13,
                '\u259a' => 9, '\u259b' => 7, '\u259c' => 11, '\u259d' => 2,
                '\u259e' => 6, '\u259f' => 14, _ => 0
            };
            for (var quadrant = 0; quadrant < 4; quadrant++)
                if ((mask & (1 << quadrant)) != 0)
                    Fill((quadrant % 2) * .5, (quadrant / 2) * .5, .5, .5);
        }
        return true;
    }

    private bool DrawBox(DrawingContext dc, DrawGlyph glyph, double y)
    {
        // Edges meet at cell boundaries regardless of font metrics or DPI.
        var edges = glyph.Text switch
        {
            "─" or "━" or "═" => 3,
            "│" or "┃" or "║" => 12,
            "┌" or "┏" or "╔" or "╭" => 10,
            "┐" or "┓" or "╗" or "╮" => 9,
            "└" or "┗" or "╚" or "╰" => 6,
            "┘" or "┛" or "╝" or "╯" => 5,
            "├" or "┣" or "╠" => 14,
            "┤" or "┫" or "╣" => 13,
            "┬" or "┳" or "╦" => 11,
            "┴" or "┻" or "╩" => 7,
            "┼" or "╋" or "╬" => 15,
            _ => 0
        };
        if (edges == 0) return false;
        var foreground = BrushFor(Colors(glyph.Style).Foreground);
        var pen = new Pen(foreground, glyph.Text is "━" or "┃" or "┏" or "┓" or "┗" or "┛" or "┣" or "┫" or "┳" or "┻" or "╋" ? 2 : 1);
        var middle = new Point(glyph.X + glyph.Width / 2, y + _lineHeight / 2);
        double[] offsets = "═║╔╗╚╝╠╣╦╩╬".Contains(glyph.Text, StringComparison.Ordinal) ? [-1.5, 1.5] : [0];
        foreach (var offset in offsets)
        {
            if ((edges & 1) != 0) dc.DrawLine(pen, new Point(glyph.X, middle.Y + offset), new Point(middle.X + offset, middle.Y + offset));
            if ((edges & 2) != 0) dc.DrawLine(pen, new Point(middle.X + offset, middle.Y + offset), new Point(glyph.X + glyph.Width, middle.Y + offset));
            if ((edges & 4) != 0) dc.DrawLine(pen, new Point(middle.X + offset, y), new Point(middle.X + offset, middle.Y + offset));
            if ((edges & 8) != 0) dc.DrawLine(pen, new Point(middle.X + offset, middle.Y + offset), new Point(middle.X + offset, y + _lineHeight));
        }
        return true;
    }
}
