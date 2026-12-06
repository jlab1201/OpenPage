using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage.Controls;

/// <summary>
/// Word's markup area: a column to the right of the pages (same zoom, scrolls with the document) holding one
/// CommentCard per comment thread. MainWindow.Comments.cs gives each card the y of its anchor (pane coordinates);
/// cards are stacked in that order and pushed down so they never overlap. A dashed connector joins the active card to
/// its anchor.
/// </summary>
public sealed class CommentsPane : Canvas
{
    public const double PaneWidth = 300;
    public const double CardLeft = 20;
    public const double CardWidth = 264;
    private const double Gap = 8;

    private readonly Line _connector = new()
    {
        StrokeThickness = 1,
        StrokeDashArray = new DoubleCollection { 3, 2 },
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed,
        SnapsToDevicePixels = true,
    };

    public CommentsPane()
    {
        Width = PaneWidth;
        Background = Brushes.Transparent;
        ClipToBounds = false;
        _connector.SetResourceReference(Shape.StrokeProperty, "AccentBrush"); // runs over the canvas: theme accent
        Children.Add(_connector);
    }

    public IEnumerable<CommentCard> Cards => Children.OfType<CommentCard>();

    /// <summary>Shows exactly these cards (in this order) at their desired tops, pushed down to avoid overlap.</summary>
    public void Arrange(IReadOnlyList<(CommentCard Card, double Top)> items, CommentCard active, double minHeight)
    {
        foreach (var stale in Cards.Where(c => items.All(i => i.Card != c)).ToList()) Children.Remove(stale);
        double bottom = 0, activeAnchor = double.NaN;
        foreach (var (card, top) in items)
        {
            if (card.Parent == null) Children.Add(card);
            card.Width = CardWidth;
            card.Measure(new Size(CardWidth, double.PositiveInfinity));
            var y = Math.Max(Math.Max(0, top), bottom);
            SetLeft(card, CardLeft);
            SetTop(card, y);
            bottom = y + card.DesiredSize.Height + Gap;
            if (card == active) activeAnchor = top;
        }
        Height = Math.Max(minHeight, bottom);
        if (active != null && !double.IsNaN(activeAnchor))
        {
            _connector.X1 = 0;
            _connector.Y1 = Math.Max(0, activeAnchor) + 8;
            _connector.X2 = CardLeft;
            _connector.Y2 = GetTop(active) + 14;
            _connector.Visibility = Visibility.Visible;
        }
        else _connector.Visibility = Visibility.Collapsed;
    }
}

/// <summary>
/// One comment thread in the comments pane: author with a colored initials circle, relative date, the editable
/// comment text (a RichTextBox on CommentInfo.Content), the replies, and Reply / Resolve / … (Delete) buttons.
/// A resolved thread is dimmed and collapsed to its first line. Commands are raised as events for MainWindow.
/// </summary>
public sealed class CommentCard : Border
{
    public CommentInfo Comment { get; }

    /// <summary>Clicked (not in a text box): select the commented range.</summary>
    public event Action<CommentCard> Activated;
    public event Action<CommentCard> ReplyRequested;
    public event Action<CommentCard> ResolveToggled;
    /// <summary>Delete the thread (the card's comment) or one reply.</summary>
    public event Action<CommentCard, CommentInfo> DeleteRequested;
    /// <summary>A comment text box got the keyboard focus (it becomes the ActiveEditor).</summary>
    public event Action<RichTextBox, CommentInfo> EditorFocused;
    /// <summary>A comment's text changed (mark it dirty).</summary>
    public event Action<CommentInfo> ContentChanged;
    /// <summary>A comment text box's selection changed (refresh the Home tab state).</summary>
    public event Action<RichTextBox> EditorSelectionChanged;

    private static readonly Brush CardBorder = Frozen(Color.FromRgb(0xD4, 0xD4, 0xD4));
    private static readonly Brush ActiveBorder = Frozen(Color.FromRgb(0x0F, 0x76, 0x6E));
    private static readonly Brush Subtle = Frozen(Color.FromRgb(0x6E, 0x6E, 0x6E));
    private static readonly Brush TextColor = Frozen(Color.FromRgb(0x26, 0x26, 0x26));
    private static readonly Brush Divider = Frozen(Color.FromRgb(0xE6, 0xE6, 0xE6));
    private static readonly Brush ResolvedFill = Frozen(Color.FromRgb(0xF6, 0xF6, 0xF6));

    private static readonly Color[] AuthorColors =
    {
        Color.FromRgb(0x0F, 0x76, 0x6E), Color.FromRgb(0xC2, 0x39, 0x34), Color.FromRgb(0x10, 0x7C, 0x41), Color.FromRgb(0x88, 0x17, 0x98),
        Color.FromRgb(0xCA, 0x50, 0x10), Color.FromRgb(0x00, 0x78, 0x7A), Color.FromRgb(0x8E, 0x56, 0x2E), Color.FromRgb(0x4F, 0x6B, 0xED),
    };

    private readonly StackPanel _root = new();
    private readonly StackPanel _replies = new();
    private readonly RichTextBox _box;
    private readonly TextBlock _summary;
    private readonly TextBlock _date;
    private readonly TextBlock _resolvedTag;
    private readonly StackPanel _footer;
    private readonly Button _resolveButton;
    private readonly Dictionary<CommentInfo, (FrameworkElement View, RichTextBox Box, TextBlock Date)> _replyViews = new();
    private List<CommentInfo> _replyOrder = new();
    private bool _active;
    private bool _releasing; // giving the content documents back is not an edit

    public CommentCard(CommentInfo comment)
    {
        Comment = comment;
        // Comment cards stay paper-like in the dark theme (like the page): the text boxes edit document content, which
        // must keep black text, so the card keeps the light palette (Services/Theme.cs AlwaysLight).
        this.AlwaysLight();
        Background = Brushes.White;
        BorderBrush = CardBorder;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(4);
        Padding = new Thickness(10, 8, 8, 6);
        Cursor = Cursors.Arrow;
        Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = 0.12, Direction = 270 };
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        var (header, date) = Header(comment, 26, true);
        _date = date;
        _resolvedTag = new TextBlock
        {
            Text = "  Resolved",
            FontFamily = new FontFamily("Segoe UI, Segoe MDL2 Assets"),
            FontSize = 11,
            Foreground = Frozen(Color.FromRgb(0x10, 0x7C, 0x41)),
            Margin = new Thickness(36, 2, 0, 0),
        };
        _box = CreateBox(comment);
        _box.Margin = new Thickness(0, 6, 0, 0);
        _summary = new TextBlock
        {
            FontSize = 12,
            Foreground = Subtle,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, 0, 0),
        };

        var reply = LinkButton("", "Reply", "Reply to this comment");
        reply.Click += (_, _) => ReplyRequested?.Invoke(this);
        _resolveButton = LinkButton("", "Resolve", "Mark this thread as resolved");
        _resolveButton.Click += (_, _) => ResolveToggled?.Invoke(this);
        _footer = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-4, 6, 0, 0) };
        _footer.Children.Add(reply);
        _footer.Children.Add(_resolveButton);

        _root.Children.Add(header);
        _root.Children.Add(_resolvedTag);
        _root.Children.Add(_box);
        _root.Children.Add(_summary);
        _root.Children.Add(_replies);
        _root.Children.Add(_footer);
        Child = _root;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindParent<TextBoxBase>(d) != null) return;
            if (e.OriginalSource is DependencyObject b && FindParent<ButtonBase>(b) != null) return;
            Activated?.Invoke(this);
            e.Handled = true;
        };
        UpdateState();
    }

    /// <summary>The text boxes of the thread (comment first, then replies).</summary>
    public IEnumerable<(CommentInfo Comment, RichTextBox Box)> Boxes =>
        new[] { (Comment, _box) }.Concat(_replyOrder.Where(_replyViews.ContainsKey).Select(r => (r, _replyViews[r].Box)));

    public RichTextBox Box => _box;

    public RichTextBox BoxOf(CommentInfo c) => c == Comment ? _box : _replyViews.TryGetValue(c, out var v) ? v.Box : null;

    public bool IsActive => _active;

    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        BorderBrush = active ? ActiveBorder : CardBorder;
        BorderThickness = new Thickness(active ? 1.5 : 1);
        Padding = active ? new Thickness(9.5, 7.5, 7.5, 5.5) : new Thickness(10, 8, 8, 6);
        UpdateState();
    }

    /// <summary>Shows exactly these replies (in order), reusing existing views.</summary>
    public void SetReplies(IReadOnlyList<CommentInfo> replies)
    {
        if (replies.SequenceEqual(_replyOrder)) return;
        foreach (var gone in _replyViews.Keys.Where(k => !replies.Contains(k)).ToList())
        {
            _releasing = true;
            _replyViews[gone].Box.Document = new FlowDocument(); // the content document can belong to one box only
            _releasing = false;
            _replyViews.Remove(gone);
        }
        _replies.Children.Clear();
        foreach (var r in replies)
        {
            if (!_replyViews.TryGetValue(r, out var view))
            {
                var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
                panel.Children.Add(new Border { Height = 1, Background = Divider, Margin = new Thickness(0, 0, 0, 8) });
                var (header, date) = Header(r, 22, false);
                panel.Children.Add(header);
                var box = CreateBox(r);
                box.Margin = new Thickness(0, 4, 0, 0);
                panel.Children.Add(box);
                view = (panel, box, date);
                _replyViews[r] = view;
            }
            _replies.Children.Add(view.View);
        }
        _replyOrder = replies.ToList();
        UpdateState();
    }

    /// <summary>Resolved look, button labels and relative dates.</summary>
    public void UpdateState()
    {
        var done = Comment.Done;
        Background = done ? ResolvedFill : Brushes.White;
        Opacity = done && !_active ? 0.75 : 1;
        _resolvedTag.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
        var collapsed = done && !_active;
        _box.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        _summary.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        _replies.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (collapsed)
        {
            var text = CommentOps.PlainText(Comment.Content).Replace("\r", " ").Replace("\n", " ");
            _summary.Text = _replyOrder.Count > 0 ? $"{text}  ({_replyOrder.Count} {(_replyOrder.Count == 1 ? "reply" : "replies")})" : text;
        }
        ((TextBlock)((StackPanel)_resolveButton.Content).Children[1]).Text = done ? "Reopen" : "Resolve";
        ((TextBlock)((StackPanel)_resolveButton.Content).Children[0]).Text = done ? "" : "";
        _resolveButton.ToolTip = done ? "Reopen this thread" : "Mark this thread as resolved";
        _footer.Children[0].Visibility = done ? Visibility.Collapsed : Visibility.Visible;
        _date.Text = RelativeDate(Comment.Date);
        foreach (var (r, view) in _replyViews) view.Date.Text = RelativeDate(r.Date);
    }

    /// <summary>Gives the content documents back (a FlowDocument belongs to one RichTextBox at a time).</summary>
    public void Release()
    {
        _releasing = true;
        _box.Document = new FlowDocument();
        foreach (var v in _replyViews.Values) v.Box.Document = new FlowDocument();
        _replyViews.Clear();
        _replyOrder.Clear();
    }

    #region Building blocks

    private (FrameworkElement Header, TextBlock Date) Header(CommentInfo c, double size, bool withMenu)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var circle = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(AuthorColor(c.Author)),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = Initials(c),
                Foreground = Brushes.White,
                FontSize = size * 0.42,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            ToolTip = c.Author,
        };
        grid.Children.Add(circle);

        var names = new StackPanel { Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(c.Author) ? "Author" : c.Author,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextColor,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var date = new TextBlock
        {
            FontSize = 11,
            Foreground = Subtle,
            ToolTip = c.Date?.ToString("f", CultureInfo.CurrentCulture),
        };
        names.Children.Add(date);
        Grid.SetColumn(names, 1);
        grid.Children.Add(names);

        var more = new Button
        {
            Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, Foreground = Subtle },
            ToolTip = "More thread actions",
            Width = 24,
            Height = 22,
            VerticalAlignment = VerticalAlignment.Top,
            Focusable = false,
            Style = TryStyle("RibbonSmall"),
        };
        more.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = more, Placement = PlacementMode.Bottom };
            void Add(string header, Action action)
            {
                var item = new MenuItem { Header = header, Padding = new Thickness(4, 4, 4, 4) };
                item.Click += (_, _) => action();
                menu.Items.Add(item);
            }
            if (withMenu)
            {
                Add("Delete thread", () => DeleteRequested?.Invoke(this, Comment));
                Add(Comment.Done ? "Reopen thread" : "Resolve thread", () => ResolveToggled?.Invoke(this));
            }
            else Add("Delete reply", () => DeleteRequested?.Invoke(this, c));
            menu.IsOpen = true;
        };
        Grid.SetColumn(more, 2);
        grid.Children.Add(more);
        return (grid, date);
    }

    private RichTextBox CreateBox(CommentInfo c)
    {
        var doc = c.Content ??= CommentOps.CreateContent();
        EmbeddedRepair.Stamp(doc); // pictures/opaque content survive undo in the comment box (Document/EmbeddedRepair.cs)
        var box = new RichTextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            AcceptsTab = false,
            IsDocumentEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
            Foreground = TextColor,
            MinHeight = 18,
            Document = doc,
        };
        doc.PagePadding = new Thickness(0);
        box.Loaded += (_, _) => doc.PagePadding = new Thickness(0); // the template re-imposes RichTextBox's padding
        TextOptions.SetTextFormattingMode(box, TextFormattingMode.Ideal);
        box.GotKeyboardFocus += (_, _) => EditorFocused?.Invoke(box, c);
        box.TextChanged += (_, _) => { if (!_releasing) ContentChanged?.Invoke(c); };
        EmbeddedRepair.Attach(box);
        box.SelectionChanged += (_, _) => { if (box.IsKeyboardFocusWithin) EditorSelectionChanged?.Invoke(box); };
        return box;
    }

    private static Button LinkButton(string glyph, string text, string tip)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Subtle });
        panel.Children.Add(new TextBlock { Text = text, FontSize = 11.5, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return new Button { Content = panel, ToolTip = tip, Height = 22, Focusable = false, Style = TryStyle("RibbonSmall"), Margin = new Thickness(0, 0, 4, 0), Foreground = TextColor };
    }

    private static Style TryStyle(string key) => Application.Current?.TryFindResource(key) as Style;

    private static string Initials(CommentInfo c)
    {
        if (!string.IsNullOrWhiteSpace(c.Initials)) return c.Initials.Trim().Length > 3 ? c.Initials.Trim()[..3] : c.Initials.Trim();
        var parts = (c.Author ?? "").Split(new[] { ' ', '.', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        return parts.Length == 1 ? parts[0][..1].ToUpperInvariant() : (parts[0][..1] + parts[^1][..1]).ToUpperInvariant();
    }

    public static Color AuthorColor(string author)
    {
        uint h = 2166136261;
        foreach (var ch in author ?? "") h = (h ^ ch) * 16777619;
        return AuthorColors[h % (uint)AuthorColors.Length];
    }

    /// <summary>"Just now", "5 minutes ago", "Yesterday", "3 days ago", or the date (like Word's comment cards).</summary>
    public static string RelativeDate(DateTime? date)
    {
        if (date is not DateTime d) return "";
        var span = DateTime.Now - d;
        if (span.TotalSeconds < 0) return d.ToString("MMMM d, yyyy", CultureInfo.CurrentCulture);
        if (span.TotalMinutes < 1) return "Just now";
        if (span.TotalMinutes < 60) return (int)span.TotalMinutes == 1 ? "A minute ago" : $"{(int)span.TotalMinutes} minutes ago";
        if (span.TotalHours < 24 && d.Date == DateTime.Today) return (int)span.TotalHours == 1 ? "An hour ago" : $"{(int)span.TotalHours} hours ago";
        if (d.Date == DateTime.Today.AddDays(-1)) return "Yesterday";
        if (span.TotalDays < 7) return $"{(int)Math.Ceiling(span.TotalDays)} days ago";
        return d.ToString(d.Year == DateTime.Now.Year ? "MMMM d" : "MMMM d, yyyy", CultureInfo.CurrentCulture);
    }

    private static T FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null && d is not T)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    #endregion
}

/// <summary>
/// Display-only highlight of commented ranges in the body (light), the active comment's range stronger. Drawn over
/// the text like SearchHighlightAdorner: never part of the document, never saved, never in the undo stack.
/// </summary>
public sealed class CommentHighlightAdorner : Adorner
{
    private IReadOnlyList<(TextPointer Start, TextPointer End, bool Active)> _ranges = Array.Empty<(TextPointer, TextPointer, bool)>();
    private static readonly Brush Fill = Frozen(Color.FromArgb(0x40, 0xF5, 0xB0, 0x41));
    private static readonly Brush ActiveFill = Frozen(Color.FromArgb(0x80, 0xF5, 0xB0, 0x41));
    private static readonly Pen ActiveLine = FrozenPen(Color.FromRgb(0xE0, 0x8A, 0x00));

    public CommentHighlightAdorner(UIElement editor) : base(editor) => IsHitTestVisible = false;

    public void SetRanges(IReadOnlyList<(TextPointer Start, TextPointer End, bool Active)> ranges)
    {
        _ranges = ranges ?? Array.Empty<(TextPointer, TextPointer, bool)>();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        foreach (var (start, end, active) in _ranges.OrderBy(r => r.Active))
        {
            var fill = active ? ActiveFill : Fill;
            if (start.CompareTo(end) >= 0)
            {
                // A point comment: a thin bar at the anchor.
                var r = start.GetCharacterRect(LogicalDirection.Forward);
                if (!r.IsEmpty) dc.DrawRectangle(fill, active ? ActiveLine : null, new Rect(r.Left - 1, r.Top, 3, r.Height));
                continue;
            }
            Rect? line = null;
            for (var p = start; p != null && p.CompareTo(end) < 0;)
            {
                var next = p.GetNextInsertionPosition(LogicalDirection.Forward);
                if (next == null || next.CompareTo(end) > 0) next = end;
                var a = p.GetCharacterRect(LogicalDirection.Forward);
                var b = next.GetCharacterRect(LogicalDirection.Backward);
                if (!a.IsEmpty && !b.IsEmpty && Math.Abs(a.Top - b.Top) < Math.Max(2, a.Height))
                {
                    var box = new Rect(new Point(a.Left, a.Top), new Point(Math.Max(a.Left, b.Left), Math.Max(a.Bottom, b.Bottom)));
                    if (line is Rect l && Math.Abs(l.Top - box.Top) < 2) line = Rect.Union(l, box);
                    else
                    {
                        if (line is Rect done) dc.DrawRectangle(fill, null, done);
                        line = box;
                    }
                }
                if (next.CompareTo(p) <= 0) break;
                p = next;
            }
            if (line is Rect last) dc.DrawRectangle(fill, null, last);
        }
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FrozenPen(Color c)
    {
        var p = new Pen(new SolidColorBrush(c), 1);
        p.Freeze();
        return p;
    }
}
