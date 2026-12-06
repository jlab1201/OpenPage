using System.Windows;

namespace OpenPage.Document.PdfEdit;

/*
 * The edits of a PDF opened with "Edit as PDF" (UI thread): the pages' text (filled in as PdfEditSession analyses them),
 * one immutable BlockState per changed or added block (text box, picture or shape), and undo/redo stacks of state changes. Every change bumps the
 * page's version, which the view uses to ask for a new preview render. EditsFor turns a page's states into what
 * PdfEditWriter needs.
 */
public sealed class PdfEditDocument
{
    public const int NewBlockIds = 100_000_000;

    private sealed record Change(int Id, BlockState Before, BlockState After);
    private sealed record EditOp(string Name, List<Change> Changes);

    private readonly Dictionary<int, BlockState> _states = new();
    private readonly Dictionary<int, PdfTextBlock> _blocks = new();
    private readonly Dictionary<int, (BlockState State, BlockLayout Layout)> _layouts = new();
    private readonly Stack<EditOp> _undo = new(), _redo = new();
    private int _nextNewId = NewBlockIds;

    public PdfEditSession Session { get; }
    public PdfPageText[] Text { get; }
    public int[] Versions { get; }
    public int PageCount => Text.Length;

    /// <summary>Blocks of a page changed (its version went up): page, block ids.</summary>
    public event Action<int, IReadOnlyCollection<int>> PageChanged;
    /// <summary>Undo/redo availability or the dirty state may have changed.</summary>
    public event Action StateChanged;

    public PdfEditDocument(PdfEditSession session)
    {
        Session = session;
        Text = new PdfPageText[session.PageCount];
        Versions = new int[session.PageCount];
    }

    public static int FirstIdForPage(int page) => page * 10000 + 1;

    public void SetText(PdfPageText text)
    {
        if (text == null || text.Page < 0 || text.Page >= Text.Length) return;
        Text[text.Page] = text;
        foreach (var b in text.Blocks) _blocks[b.Id] = b;
    }

    public bool HasText(int page) => Text[page] != null;

    public PdfTextBlock Block(int id) => _blocks.TryGetValue(id, out var b) ? b : null;

    public BlockState State(int id) => _states.TryGetValue(id, out var s) ? s : null;

    public int PageOf(int id) => _blocks.TryGetValue(id, out var b) ? b.Page : _states.TryGetValue(id, out var s) ? s.Page : -1;

    public BlockLayout Layout(int id)
    {
        var st = State(id);
        if (_layouts.TryGetValue(id, out var hit) && ReferenceEquals(hit.State, st)) return hit.Layout;
        var layout = PdfBlockLayout.Layout(Block(id), st);
        _layouts[id] = (st, layout);
        return layout;
    }

    /// <summary>The block's text as it is now.</summary>
    public TextContent Content(int id) => State(id)?.Content ?? Block(id)?.Content ?? TextContent.Empty;

    public bool IsDeleted(int id) => State(id)?.Deleted == true;

    public bool IsEditable(int id) => id >= NewBlockIds || Block(id)?.Editable == true;

    /// <summary>Original blocks and new text boxes of a page (deleted ones included).</summary>
    public IEnumerable<int> BlockIds(int page)
    {
        if (Text[page] != null) foreach (var b in Text[page].Blocks) yield return b.Id;
        foreach (var s in _states.Values.Where(s => s.IsNew && s.Page == page).OrderBy(s => s.Id)) yield return s.Id;
    }

    /// <summary>The block's area now (user space), Rect.Empty when deleted.</summary>
    public Rect Bounds(int id) => Layout(id).Bounds;

    public BlockState NewTextBox(int page, double x, double baseline, TextContent content) =>
        new(++_nextNewId, page) { IsNew = true, X = x, Baseline = baseline, Content = content };

    /// <summary>A new picture or shape on a page (apply it to add it).</summary>
    public BlockState NewObject(int page, PdfObject obj) => new(++_nextNewId, page) { IsNew = true, Object = obj };

    /// <summary>The inserted picture or shape of a block id (null for text or when deleted).</summary>
    public PdfObject ObjectOf(int id) => State(id) is { Object: PdfObject o, Deleted: false } ? o : null;

    public bool IsObject(int id) => State(id)?.Object != null;

    /// <summary>A new or changed state for an existing block (or for a new text box).</summary>
    public BlockState Edit(int id) => State(id) ?? new BlockState(id, PageOf(id));

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string UndoName => _undo.Count > 0 ? _undo.Peek().Name : null;

    /// <summary>Applies new states as one undoable step. False when nothing changed.</summary>
    public bool Apply(string name, params BlockState[] after)
    {
        var changes = new List<Change>();
        foreach (var a in after)
        {
            var normalized = Normalize(a);
            var before = State(a.Id);
            if (Same(before, normalized)) continue;
            changes.Add(new Change(a.Id, before, normalized));
        }
        if (changes.Count == 0) return false;
        _undo.Push(new EditOp(name, changes));
        _redo.Clear();
        Set(changes.Select(c => (c.Id, c.After)));
        return true;
    }

    public void Undo()
    {
        if (_undo.Count == 0) return;
        var op = _undo.Pop();
        _redo.Push(op);
        Set(op.Changes.Select(c => (c.Id, c.Before)).Reverse());
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        var op = _redo.Pop();
        _undo.Push(op);
        Set(op.Changes.Select(c => (c.Id, c.After)));
    }

    /// <summary>Forgets every edit (after Save, the saved file is the new original).</summary>
    public void Reset()
    {
        _states.Clear();
        _layouts.Clear();
        _blocks.Clear();
        _undo.Clear();
        _redo.Clear();
        for (int i = 0; i < Text.Length; i++) { Text[i] = null; Versions[i]++; }
        StateChanged?.Invoke();
    }

    private void Set(IEnumerable<(int Id, BlockState State)> states)
    {
        var pages = new Dictionary<int, List<int>>();
        foreach (var (id, st) in states)
        {
            var page = PageOf(id);
            if (st == null) _states.Remove(id); else _states[id] = st;
            if (page < 0 && st != null) page = st.Page;
            if (page < 0) continue;
            if (!pages.TryGetValue(page, out var ids)) pages[page] = ids = new List<int>();
            ids.Add(id);
        }
        foreach (var (p, ids) in pages)
        {
            Versions[p]++;
            PageChanged?.Invoke(p, ids);
        }
        StateChanged?.Invoke();
    }

    /// <summary>A state equal to "no change" becomes null (original block) so undo back to the start isn't dirty.</summary>
    private BlockState Normalize(BlockState s)
    {
        if (s == null) return null;
        if (s.IsNew) return s;
        var b = Block(s.Id);
        var content = s.Content;
        if (content != null && b != null && content.SameAs(b.Content)) content = null;
        var n = s with { Content = content };
        return !n.Deleted && n.Content == null && n.Dx == 0 && n.Dy == 0 ? null : n;
    }

    private static bool Same(BlockState a, BlockState b)
    {
        if (a == null || b == null) return a == null && b == null;
        return a.Deleted == b.Deleted && a.Dx == b.Dx && a.Dy == b.Dy && a.IsNew == b.IsNew && a.X == b.X && a.Baseline == b.Baseline
               && (a.Content == null ? b.Content == null : a.Content.SameAs(b.Content)) && Equals(a.Object, b.Object);
    }

    /// <summary>Anything to save (an edit that isn't undone; an empty new text box doesn't count).</summary>
    public bool IsDirty => _states.Values.Any(s => !(s.IsNew && (s.Deleted || s.Object == null && (s.Content == null || s.Content.Text.Trim().Length == 0))));

    public IEnumerable<int> EditedPages => _states.Values.Select(s => PageOf(s.Id)).Where(p => p >= 0).Distinct().OrderBy(p => p);

    /// <summary>A page's glyphs to remove, lines to draw and inserted objects (objects = false: without them - the view draws
    /// them itself over the page preview).</summary>
    public PdfPageEdits EditsFor(int page, bool objects = true)
    {
        var e = new PdfPageEdits { Page = page };
        var text = Text[page];
        if (text != null)
        {
            e.GlyphCount = text.GlyphCount;
            foreach (var kv in text.FallbackW0) e.FallbackW0[kv.Key] = kv.Value;
        }
        foreach (var id in BlockIds(page))
        {
            var st = State(id);
            if (st == null) continue;
            if (st.Object != null)
            {
                if (objects && !st.Deleted) e.Objects.Add(st.Dx == 0 && st.Dy == 0 ? st.Object : st.Object with { Rect = Rect.Offset(st.Object.Rect, st.Dx, st.Dy) });
                continue;
            }
            var layout = Layout(id);
            e.Removed.UnionWith(layout.Removed);
            e.Lines.AddRange(layout.Lines);
        }
        return e;
    }

    public List<PdfPageEdits> AllEdits() => EditedPages.Select(p => EditsFor(p)).Where(e => !e.IsEmpty).ToList();
}
