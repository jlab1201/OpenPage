using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OpenPage.Document;

/*
 * Embedded UI elements after WPF undo/redo (one mechanism for every editor: body, header/footer, comment, note).
 *
 * WPF's undo keeps deleted content as a TextTreeDeleteContentUndoUnit: TextElements are re-created from their type and
 * LOCAL property values (attached ones included), but the UIElement inside an InlineUIContainer / BlockUIContainer is
 * saved with XamlWriter and reloaded through a restricted XAML reader that refuses application types (and can't
 * serialize ImageData). On undo the container comes back, its Child an empty Grid. Redo works the same way. Without
 * repair, the writer would silently drop opaque content (bookmarks, fields, equations, drawings, tracked moves...) and
 * pictures.
 *
 *  - Every container gets an integer Key (attached property: a local value, so undo/redo restore it) registered with
 *    its current child (the PROTOTYPE). Keys are given when a document is shown (Stamp, before it is attached to an
 *    editor: no undo unit, no TextChanged) and to content an edit adds (Attach: TextChanged scans the added ranges).
 *  - After a change, a container whose child is a placeholder (empty Grid / null), of another type than the prototype,
 *    or a picture that lost its ImageData, gets a fresh copy of the prototype (CloneElement: same type, local values,
 *    OpaqueElement.Xml, the picture's ImageData and size). The repair runs right after the change (Dispatcher, Send
 *    priority: after Undo()/Redo() returns), with undo recording off and without marking the document dirty.
 *  - A valid child replaces the prototype (so a picture resized after loading comes back at its new size).
 *  - Comment markers (CommentOps.AnchorKey) and note references/marks (NoteOps.NoteKey / IsMark) keep their own repair;
 *    their containers are never keyed here, so the three never touch the same container.
 *  - The registry holds the prototypes strongly (deleted content must stay restorable while its undo unit exists); it
 *    is cleared when another document is shown (Clear). Keys are never reused, so a key that survives on a header,
 *    comment or note document is simply registered again when an editor attaches to it.
 *  - Saving: the writer skips a container that is still a placeholder (Trace + SkippedOnSave) instead of writing junk.
 *  - Clipboard, drag and print copies go through the same XamlPackage serialization, which drops these elements too:
 *    see "Clipboard and copies" below (MarkForCopy / BeginPaste / RestoreMarks).
 */
public static class EmbeddedRepair
{
    /// <summary>On an InlineUIContainer / BlockUIContainer: the registry key of its embedded element (0 = none).</summary>
    public static readonly DependencyProperty KeyProperty =
        DependencyProperty.RegisterAttached("EmbeddedKey", typeof(int), typeof(EmbeddedRepair), new PropertyMetadata(0));

    public static int GetKey(DependencyObject o) => (int)o.GetValue(KeyProperty);
    private static void SetKey(DependencyObject o, int value) => o.SetValue(KeyProperty, value);

    private static readonly Dictionary<int, UIElement> Prototypes = new();
    private static int _lastKey;

    /// <summary>Containers the writer met with an unrepaired placeholder child since the last ResetSkipped.</summary>
    public static int SkippedOnSave { get; private set; }

    /// <summary>True while a repair changes a document (editor hooks ignore their own changes).</summary>
    public static bool IsRepairing { get; private set; }

    /// <summary>Forgets every prototype (another document is shown).</summary>
    public static void Clear()
    {
        lock (Prototypes) Prototypes.Clear();
    }

    public static int RegisteredCount
    {
        get { lock (Prototypes) return Prototypes.Count; }
    }

    #region Containers

    public static UIElement ChildOf(TextElement container) => container switch
    {
        InlineUIContainer i => i.Child,
        BlockUIContainer b => b.Child,
        _ => null,
    };

    private static void SetChild(TextElement container, UIElement child)
    {
        if (container is InlineUIContainer i) i.Child = child;
        else if (container is BlockUIContainer b) b.Child = child;
    }

    /// <summary>What WPF's undo leaves in a container whose element it couldn't re-create.</summary>
    public static bool IsPlaceholder(UIElement child) => child == null || child.GetType() == typeof(Grid) && ((Grid)child).Children.Count == 0;

    /// <summary>Containers whose repair belongs to CommentOps / NoteOps.</summary>
    private static bool IsForeign(TextElement c, UIElement child) =>
        child is CommentAnchor or NoteReference or NoteMark
        || c.ReadLocalValue(CommentOps.AnchorKeyProperty) is string
        || c is InlineUIContainer && (NoteOps.GetNoteKey(c) != null || NoteOps.GetIsMark(c));

    private static bool IsBroken(UIElement child, UIElement prototype) =>
        IsPlaceholder(child)
        || prototype != null && child.GetType() != prototype.GetType()
        || child is Image { Tag: not ImageData } && prototype is Image { Tag: ImageData };

    /// <summary>Every InlineUIContainer and BlockUIContainer of a document (tables, lists, sections, spans included).</summary>
    public static List<TextElement> Containers(FlowDocument doc)
    {
        var list = new List<TextElement>();
        if (doc == null) return list;
        void Inlines(InlineCollection inlines)
        {
            foreach (var i in inlines)
            {
                if (i is InlineUIContainer c) list.Add(c);
                else if (i is Span s) Inlines(s.Inlines);
                else if (i is AnchoredBlock ab) Blocks(ab.Blocks); // pictures with text wrapping (PictureLayout.cs)
            }
        }
        void Blocks(BlockCollection blocks)
        {
            foreach (var b in blocks)
            {
                switch (b)
                {
                    case Paragraph p: Inlines(p.Inlines); break;
                    case BlockUIContainer bui: list.Add(bui); break;
                    case Section s: Blocks(s.Blocks); break;
                    case List l: foreach (var li in l.ListItems) Blocks(li.Blocks); break;
                    case Table t:
                        foreach (var cell in t.RowGroups.SelectMany(g => g.Rows).SelectMany(r => r.Cells)) Blocks(cell.Blocks);
                        break;
                }
            }
        }
        Blocks(doc.Blocks);
        return list;
    }

    /// <summary>Containers inside the ranges a change added (symbol offsets from the document start).</summary>
    public static List<TextElement> ContainersIn(FlowDocument doc, IEnumerable<TextChange> changes)
    {
        var list = new List<TextElement>();
        if (doc == null) return list;
        foreach (var ch in changes)
        {
            if (ch.AddedLength <= 0) continue;
            var start = doc.ContentStart.GetPositionAtOffset(ch.Offset);
            if (start == null) continue;
            var end = doc.ContentStart.GetPositionAtOffset(ch.Offset + ch.AddedLength) ?? doc.ContentEnd;
            for (var p = start; p != null && p.CompareTo(end) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
            {
                if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart
                    && p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer or BlockUIContainer)
                    list.Add((TextElement)p.GetAdjacentElement(LogicalDirection.Forward));
            }
        }
        return list;
    }

    #endregion

    #region Keys and repair

    /// <summary>True when Process would change the document (a container to key or to repair).</summary>
    public static bool NeedsChange(IEnumerable<TextElement> containers)
    {
        lock (Prototypes)
        {
            foreach (var c in containers)
            {
                var child = ChildOf(c);
                if (IsForeign(c, child)) continue;
                var key = GetKey(c);
                if (key == 0) { if (!IsPlaceholder(child)) return true; continue; }
                if (Prototypes.TryGetValue(key, out var proto) && IsBroken(child, proto)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Keys new containers, repairs broken ones and refreshes the prototypes of valid ones. Changes the document only
    /// when NeedsChange: call it with undo recording off. Returns the number of containers repaired.
    /// </summary>
    public static int Process(IEnumerable<TextElement> containers)
    {
        int repaired = 0;
        var wasRepairing = IsRepairing;
        IsRepairing = true;
        try
        {
            lock (Prototypes)
            {
                foreach (var c in containers)
                {
                    var child = ChildOf(c);
                    if (IsForeign(c, child)) continue;
                    var key = GetKey(c);
                    if (key == 0)
                    {
                        if (IsPlaceholder(child)) continue; // nothing to remember
                        if (child is Image marked && IsMark(marked))
                        {
                            child = ResolveMark(marked, _pasteRecord) ?? marked;
                            if (child != marked) SetChild(c, child);
                            else ClearMark(marked);
                        }
                        key = Interlocked.Increment(ref _lastKey);
                        SetKey(c, key);
                        Prototypes[key] = child;
                        continue;
                    }
                    Prototypes.TryGetValue(key, out var proto);
                    if (!IsBroken(child, proto))
                    {
                        Prototypes[key] = child; // the live element: later resizes are kept
                        continue;
                    }
                    if (proto == null || CloneElement(proto) is not UIElement copy)
                    {
                        Trace.WriteLine($"EmbeddedRepair: no prototype for key {key}; the element stays a placeholder");
                        continue;
                    }
                    SetChild(c, copy);
                    Prototypes[key] = copy;
                    repaired++;
                }
            }
        }
        finally { IsRepairing = wasRepairing; }
        return repaired;
    }

    /// <summary>Keys every container of a document that is not shown in an editor yet (no undo unit, no TextChanged).</summary>
    public static int Stamp(FlowDocument doc) => doc == null ? 0 : Process(Containers(doc));

    /// <summary>Deep copy of an embedded element: same type, local values, children (OpaqueElement.Xml and ImageData included).</summary>
    public static UIElement CloneElement(UIElement element)
    {
        try
        {
            switch (element)
            {
                case null:
                case CommentAnchor or NoteReference or NoteMark:
                    return null;
                case OpaqueElement oe:
                    var o = new OpaqueElement(oe.Xml, oe.Kind);
                    CopyLocals(oe, o);
                    if (oe.Child != null) o.Child = CloneElement(oe.Child);
                    return o;
                case Image img:
                    return CopyLocals(img, (Image)Activator.CreateInstance(img.GetType())); // pictures and shapes (Shapes/ShapeElement)
                case Panel panel:
                    var p = (Panel)Activator.CreateInstance(panel.GetType());
                    CopyLocals(panel, p);
                    foreach (UIElement child in panel.Children)
                        if (CloneElement(child) is UIElement c) p.Children.Add(c);
                    return p;
                case Decorator d:
                    var nd = (Decorator)Activator.CreateInstance(d.GetType());
                    CopyLocals(d, nd);
                    if (d.Child != null) nd.Child = CloneElement(d.Child);
                    return nd;
                default:
                    return CopyLocals(element, (UIElement)Activator.CreateInstance(element.GetType()));
            }
        }
        catch (Exception ex) when (ex is MissingMethodException or InvalidOperationException or ArgumentException or TargetInvocationException)
        {
            Trace.WriteLine($"EmbeddedRepair: can't copy {element.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static T CopyLocals<T>(DependencyObject from, T to) where T : DependencyObject
    {
        var e = from.GetLocalValueEnumerator();
        while (e.MoveNext())
        {
            var entry = e.Current;
            if (entry.Property.ReadOnly || entry.Value is Visual or Expression) continue; // a visual can't have two parents
            try { to.SetValue(entry.Property, entry.Value); } catch (ArgumentException) { } catch (InvalidOperationException) { }
        }
        return to;
    }

    #endregion

    #region Editors

    private sealed class Hook
    {
        public RichTextBox Box;
        public Action<Action> DisplayOnly;
        public List<TextElement> Pending = new();
        public bool Scheduled;
    }

    private static readonly ConditionalWeakTable<RichTextBox, Hook> Hooks = new();

    /// <summary>Raised after containers were repaired in an editor (the editor, number repaired).</summary>
    public static event Action<RichTextBox, int> Repaired;

    /// <summary>
    /// Keys what edits add to this editor and repairs what undo/redo bring back. displayOnly wraps a document change that
    /// must not count as an edit (default: undo recording off for that document).
    /// </summary>
    /// <param name="copyHandler">False when the editor's own Copying handler calls MarkForCopy (the body editor).</param>
    public static void Attach(RichTextBox box, Action<Action> displayOnly = null, bool copyHandler = true)
    {
        if (box == null || Hooks.TryGetValue(box, out _)) return;
        var hook = new Hook { Box = box, DisplayOnly = displayOnly };
        Hooks.Add(box, hook);
        SafePaste.Attach(box); // rich clipboard content: fonts with a location and unsafe links removed first (SafePaste.cs)
        DataObject.AddPastingHandler(box, (_, e) => BeginPaste(e.DataObject));
        if (copyHandler)
        {
            DataObject.AddCopyingHandler(box, (_, e) =>
            {
                var sel = box.Selection;
                if (!e.DataObject.GetDataPresent(DataFormats.XamlPackage, false) || !HasEmbedded(sel.Start, sel.End)) return;
                using (MarkForCopy(box.Document, sel.Start, sel.End, displayOnly, e.DataObject))
                {
                    var ms = new MemoryStream();
                    new TextRange(sel.Start, sel.End).Save(ms, DataFormats.XamlPackage);
                    ms.Position = 0;
                    e.DataObject.SetData(DataFormats.XamlPackage, ms);
                }
            });
        }
        box.TextChanged += (_, e) =>
        {
            if (IsRepairing || box.Document == null) return;
            var found = ContainersIn(box.Document, e.Changes);
            if (found.Count == 0) return;
            hook.Pending.AddRange(found);
            if (hook.Scheduled) return;
            hook.Scheduled = true;
            box.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => Run(hook)); // after Undo()/Redo() returns
        };
    }

    /// <summary>Applies pending work of an editor now (before saving; tests).</summary>
    public static void Flush(RichTextBox box)
    {
        if (box != null && Hooks.TryGetValue(box, out var hook)) Run(hook);
    }

    private static void Run(Hook hook)
    {
        hook.Scheduled = false;
        var doc = hook.Box.Document;
        var list = hook.Pending.Distinct().Where(c => doc != null && c.ContentStart.IsInSameDocument(doc.ContentStart)).ToList();
        hook.Pending.Clear();
        if (list.Count == 0) { _pasteRecord = null; return; }
        var repaired = Change(doc, list, hook.DisplayOnly);
        _pasteRecord = null; // a paste is processed with the TextChanged it caused
        if (repaired > 0) Repaired?.Invoke(hook.Box, repaired);
    }

    /// <summary>Keys/repairs every container of a document shown in an editor (displayOnly: see Attach). Returns the number repaired.</summary>
    public static int RepairAll(FlowDocument doc, Action<Action> displayOnly = null) => Change(doc, Containers(doc), displayOnly);

    private static int Change(FlowDocument doc, List<TextElement> list, Action<Action> displayOnly)
    {
        if (!NeedsChange(list))
        {
            Process(list); // refreshes prototypes only
            return 0;
        }
        int repaired = 0;
        void Work() => repaired = Process(list);
        if (displayOnly != null) displayOnly(Work);
        else WithoutUndo(doc, Work);
        return repaired;
    }

    /// <summary>Runs a change with the document's undo manager switched off (internal API, as MainWindow.UndoSwitch).</summary>
    public static void WithoutUndo(FlowDocument doc, Action change)
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        object manager = null;
        PropertyInfo enabled = null;
        try
        {
            var container = typeof(FlowDocument).GetProperty("TextContainer", Any)?.GetValue(doc);
            manager = container?.GetType().GetProperty("UndoManager", Any)?.GetValue(container);
            enabled = manager?.GetType().GetProperty("IsEnabled", Any);
            if (enabled?.GetValue(manager) is not true || manager.GetType().GetProperty("OpenedUnit", Any)?.GetValue(manager) != null) enabled = null;
            else enabled.SetValue(manager, false);
        }
        catch (Exception) { enabled = null; }
        try { change(); }
        finally { enabled?.SetValue(manager, true); }
    }

    #endregion

    #region Clipboard and copies

    /*
     * WPF's clipboard/drag/Clone serialization (XamlPackage) writes only Image elements, without Tag: kept Word content
     * vanishes from a cut+paste or a drag-move, and a pasted picture loses its ImageData (original bytes, original run
     * XML). MarkForCopy runs while the XamlPackage of a range is written: every embedded element gets an index in
     * Image.MaxHeight (MarkBase + i, a property the serializer keeps and that changes nothing visible); a picture is
     * marked in place, any other element is swapped (display-only) for a blank placeholder Image (MaxWidth = MarkBase).
     * A copy of each element is kept with the token put on the data object (ClipFormat). Pasting the token back in this
     * process (BeginPaste + Process) replaces each marked image by a copy of its element: pictures, equations and
     * drawings always; bookmarks, field codes and other hidden markers only when their source is gone (cut, drag-move),
     * so copying never duplicates them (they become an empty element, as a plain copy dropped them before). Without the
     * token (another process) placeholders become empty elements and pictures stay plain pictures.
     */

    public const string ClipFormat = "OpenPage.EmbeddedElements";
    private const double MarkBase = 1e7;

    private sealed class CopyItem
    {
        public UIElement Copy;
        public WeakReference<TextElement> Source;
    }

    private sealed class CopyRecord
    {
        public string Token;
        public List<CopyItem> Items = new();
    }

    private static readonly List<CopyRecord> Copies = new(); // recent copies (clipboard, drag, print), newest last
    private const int MaxCopies = 8;
    private static CopyRecord _pasteRecord;

    private static CopyRecord FindCopy(string token)
    {
        if (token == null) return null;
        lock (Copies) return Copies.LastOrDefault(r => r.Token == token);
    }
    private static BitmapSource _blank;

    private static bool IsMark(Image img) => img.MaxHeight >= MarkBase && img.MaxHeight < MarkBase * 2;

    private static void ClearMark(Image img)
    {
        img.ClearValue(FrameworkElement.MaxHeightProperty);
        if (img.MaxWidth == MarkBase) img.ClearValue(FrameworkElement.MaxWidthProperty);
    }

    /// <summary>An element that writes nothing and shows nothing (stands for a marker that must not be duplicated).</summary>
    private static UIElement Empty() => new OpaqueElement("", OpaqueKind.Hidden) { Width = 0, Height = 0, IsHitTestVisible = false };

    /// <summary>Embedded elements (keyed kinds) between two positions, in document order.</summary>
    private static List<TextElement> ContainersBetween(TextPointer start, TextPointer end)
    {
        var list = new List<TextElement>();
        for (var p = start; p != null && p.CompareTo(end) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
            if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart
                && p.GetAdjacentElement(LogicalDirection.Forward) is TextElement el and (InlineUIContainer or BlockUIContainer)
                && !IsForeign(el, ChildOf(el)) && !IsPlaceholder(ChildOf(el)))
                list.Add(el);
        return list;
    }

    public static bool HasEmbedded(TextPointer start, TextPointer end) => ContainersBetween(start, end).Count > 0;

    /// <summary>
    /// Marks the embedded elements of a range while its XamlPackage is written (dispose to undo the marks). data: gets
    /// the token (ClipFormat); null for a copy that RestoreMarks fixes (print). Null when there is nothing to mark.
    /// </summary>
    public static IDisposable MarkForCopy(FlowDocument doc, TextPointer start, TextPointer end, Action<Action> displayOnly, IDataObject data, out string token)
    {
        token = null;
        var containers = ContainersBetween(start, end);
        if (containers.Count == 0) return null;
        var record = new CopyRecord { Token = Guid.NewGuid().ToString("N") };
        var marked = new List<Image>();
        var swapped = new List<(TextElement Container, UIElement Child, int Index)>();
        for (int i = 0; i < containers.Count; i++)
        {
            var c = containers[i];
            var child = ChildOf(c);
            record.Items.Add(new CopyItem { Copy = CloneElement(child), Source = new WeakReference<TextElement>(c) });
            if (child is Image { Source: BitmapSource } img && img.ReadLocalValue(FrameworkElement.MaxHeightProperty) == DependencyProperty.UnsetValue)
            {
                img.MaxHeight = MarkBase + i; // a UIElement property: no undo unit, no TextChanged
                marked.Add(img);
            }
            else swapped.Add((c, child, i));
        }
        _blank ??= Blank();
        void Swap(bool toPlaceholders)
        {
            if (swapped.Count == 0) return;
            void Work()
            {
                foreach (var (c, child, i) in swapped)
                    SetChild(c, toPlaceholders ? new Image { Source = _blank, Width = 0, Height = 0, MaxHeight = MarkBase + i, MaxWidth = MarkBase } : child);
            }
            var was = IsRepairing;
            IsRepairing = true; // not an edit: the hooks ignore it
            try
            {
                if (displayOnly != null) displayOnly(Work);
                else WithoutUndo(doc, Work);
            }
            finally { IsRepairing = was; }
        }
        Swap(true);
        lock (Copies)
        {
            Copies.Add(record);
            if (Copies.Count > MaxCopies) Copies.RemoveAt(0);
        }
        token = record.Token;
        try { data?.SetData(ClipFormat, record.Token); } catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        return new Restore(() =>
        {
            foreach (var img in marked) img.ClearValue(FrameworkElement.MaxHeightProperty);
            Swap(false);
        });
    }

    public static IDisposable MarkForCopy(FlowDocument doc, TextPointer start, TextPointer end, Action<Action> displayOnly, IDataObject data) =>
        MarkForCopy(doc, start, end, displayOnly, data, out _);

    /// <summary>Pasting: remembers whether the data comes from this process's last copy.</summary>
    public static void BeginPaste(IDataObject data)
    {
        string token = null;
        try { if (data?.GetDataPresent(ClipFormat) == true) token = data.GetData(ClipFormat) as string; }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        _pasteRecord = FindCopy(token);
    }

    /// <summary>The element a marked image stands for; null to keep it as a plain picture.</summary>
    private static UIElement ResolveMark(Image img, CopyRecord record, bool all = false)
    {
        var index = (int)Math.Round(img.MaxHeight - MarkBase);
        var placeholder = img.MaxWidth == MarkBase;
        if (record == null || index < 0 || index >= record.Items.Count)
            return placeholder ? Empty() : null;
        var item = record.Items[index];
        var keep = all || item.Copy is Image or OpaqueElement { Kind: OpaqueKind.Equation or OpaqueKind.Drawing }
                   || !item.Source.TryGetTarget(out var source) || DocHelpers.FindAncestor<FlowDocument>(source) == null; // moved
        if (!keep) return placeholder ? Empty() : null;
        return CloneElement(item.Copy) ?? (placeholder ? Empty() : null);
    }

    /// <summary>Puts the elements back into a copy (print/PDF clone) made while MarkForCopy was active.</summary>
    public static void RestoreMarks(FlowDocument copy, string token)
    {
        var record = FindCopy(token);
        foreach (var c in Containers(copy))
        {
            if (ChildOf(c) is not Image img || !IsMark(img)) continue;
            var element = ResolveMark(img, record, all: true);
            if (element != null) SetChild(c, element);
            else ClearMark(img);
        }
    }

    private static BitmapSource Blank()
    {
        var bmp = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[4], 4);
        bmp.Freeze();
        return bmp;
    }

    private sealed class Restore : IDisposable
    {
        private Action _action;
        public Restore(Action action) => _action = action;
        public void Dispose() { _action?.Invoke(); _action = null; }
    }

    #endregion

    #region Saving

    public static void ResetSkipped() => SkippedOnSave = 0;

    /// <summary>The writer met a container whose element was never restored: it is left out of the file.</summary>
    public static void ReportSkipped(TextElement container)
    {
        SkippedOnSave++;
        Trace.WriteLine($"EmbeddedRepair: skipped an unrepaired {container.GetType().Name} (key {GetKey(container)}) while saving");
    }

    #endregion
}
