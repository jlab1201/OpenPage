using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage;

/*
 * Proofing (Phase 5, Review › Proofing and Language groups, status bar).
 *  - Spelling & Grammar (F7): the Spelling task pane (Dialogs/SpellingPane.cs) walks WPF's spelling errors and repeated
 *    words ("the the") from the cursor, wrapping once: Ignore Once, Ignore All, Add (to the custom dictionary), Change,
 *    Change All, Delete (repeated word). Changes go through DocSearch.ReplaceRange, so they are tracked when Track
 *    Changes is on. WPF has no grammar checker; only repeated words are flagged besides spelling.
 *  - Custom dictionary: AppData.Folder\custom.dic (one word per line; WPF's .lex format), loaded into every RichTextBox
 *    (body, header/footer, note and comment editors) through a class-level Loaded handler; Add to Dictionary appends
 *    to it and reloads it everywhere. Context menu: Add to Dictionary (next to Ignore All).
 *  - Status bar: proofing icon (book; a cross while spelling errors are found \u2014 click to check), word count (click: Word
 *    Count dialog) and the language at the cursor (click: Language dialog).
 *  - Word Count dialog: pages, words, characters (no spaces / with spaces), paragraphs, lines, with or without text
 *    boxes, footnotes and endnotes; of the selection when there is one. Tracked deletions, field codes, bookmarks and
 *    comment marks are not counted (DocSearch index without deletions).
 *  - Language: marks the selection (or the document) with a language (WPF xml:lang: the speller follows it). It is an
 *    editor setting: the writer does not emit w:lang yet. "Do not check spelling" turns spelling off for the document.
 */
public partial class MainWindow
{
    private SpellingPane _spellingPane;
    private DispatcherTimer _proofingTimer;
    private bool _wordCountIncludesNotes;
    private static readonly HashSet<string> CustomWords = new(StringComparer.OrdinalIgnoreCase);
    private static bool _dictionaryHandlerRegistered;

    // Spelling walk state
    private TextPointer _proofOrigin, _proofPos;
    private bool _proofWrapped;
    private readonly List<TextPointer> _proofIgnored = new();
    private ProofingIssue _proofIssue;

    private sealed class ProofingIssue
    {
        public bool Repeated;
        public TextPointer Start, End;          // the word (second occurrence for a repeated word)
        public TextPointer DeleteStart;         // repeated word: from the end of the first occurrence
        public string Word;
        public SpellingError Error;
        public List<string> Suggestions = new();
    }

    private static readonly Regex RepeatedWord = new(@"(?<![\p{L}\p{N}_'])(\p{L}+)([ \t\u00A0]+)(\1)(?![\p{L}\p{N}_'])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private void InitProofing()
    {
        // SystemIdle: after WPF's own spelling scan (ApplicationIdle, in short slices) is through. Asking for the next error
        // earlier checks all the text it hasn't reached in one go, which froze the window for many seconds.
        _proofingTimer = new DispatcherTimer(DispatcherPriority.SystemIdle) { Interval = TimeSpan.FromMilliseconds(1500) };
        _proofingTimer.Tick += (_, _) => { _proofingTimer.Stop(); UpdateProofingStatus(); };
        LoadCustomDictionary();
        if (!_dictionaryHandlerRegistered)
        {
            // Every RichTextBox (body, header/footer, notes, comments) gets the custom dictionary when it loads.
            EventManager.RegisterClassHandler(typeof(RichTextBox), LoadedEvent, new RoutedEventHandler((s, _) => AttachCustomDictionary((RichTextBox)s)));
            _dictionaryHandlerRegistered = true;
        }
        AttachCustomDictionary(Editor);
        WordStatus.MouseLeftButtonUp += (_, _) => ShowWordCount();
        ProofingStatusButton.Click += (_, _) => ShowSpellingPane();
        LanguageStatusButton.Click += (_, _) => ShowLanguageDialog();
        Editor.SelectionChanged += (_, _) => UpdateLanguageStatus();
        SpellCheckBox.Checked += (_, _) => ScheduleProofingStatus();
        SpellCheckBox.Unchecked += (_, _) => ScheduleProofingStatus();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            // Settings are loaded after the Init* calls (MainWindow.Session.cs).
            if (!string.IsNullOrEmpty(_settings.ProofingLanguage))
                try { Editor.Language = XmlLanguage.GetLanguage(_settings.ProofingLanguage); } catch (ArgumentException) { }
            UpdateLanguageStatus();
        });
    }

    #region Statistics

    /// <summary>Word-style counts of the body (tracked deletions excluded); also refreshes the shared search index.</summary>
    private TextStatistics BodyStatistics()
    {
        if (_searchIndex == null || _searchIndex.Document != Editor.Document) _searchIndex = new DocSearch(Editor.Document, includeDeleted: false);
        return _searchIndex.Statistics();
    }

    /// <summary>After the status bar counts are refreshed (MainWindow.xaml.cs UpdateStats).</summary>
    private void OnStatsUpdated()
    {
        ScheduleProofingStatus();
        if (NavPagesList?.Visibility == Visibility.Visible) RefreshNavPages();
    }

    private static readonly Regex TextBoxRuns = new(@"<w:t(?:\s[^>]*)?>([^<]*)</w:t>|</w:p>", RegexOptions.Compiled);

    /// <summary>Text of the text boxes kept as placeholders (their original XML).</summary>
    private List<string> TextBoxTexts(TextPointer start, TextPointer end)
    {
        var list = new List<string>();
        for (var p = start; p != null && p.CompareTo(end) < 0; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.ElementStart) continue;
            if (p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Child: Document.Shapes.ShapeElement { Shape: { } shape } } && !shape.Text.IsEmpty)
                list.Add(shape.Text.PlainText); // shapes and text boxes (MainWindow.Shapes.cs)
            else if (p.GetAdjacentElement(LogicalDirection.Forward) is BlockUIContainer { Child: Document.Shapes.ShapeElement { Shape: { } wrapped } } && !wrapped.Text.IsEmpty)
                list.Add(wrapped.Text.PlainText); // wrapped shapes sit in a Figure
            else if (p.GetAdjacentElement(LogicalDirection.Forward) is InlineUIContainer { Child: OpaqueElement { Kind: OpaqueKind.Drawing } o } && o.Xml?.Contains("txbxContent") == true)
            {
                var sb = new StringBuilder();
                foreach (Match m in TextBoxRuns.Matches(o.Xml))
                    sb.Append(m.Groups[1].Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value) : "\n");
                list.Add(sb.ToString());
            }
        }
        return list;
    }

    /// <summary>The Word Count dialog's numbers (selection or whole document).</summary>
    public WordCountNumbers CountWords(bool includeNotesAndTextBoxes)
    {
        RepaginateNow(true);
        var search = new DocSearch(Editor.Document, includeDeleted: false);
        var sel = Editor.Selection;
        var whole = sel.IsEmpty;
        int from = whole ? 0 : search.IndexOf(sel.Start), to = whole ? -1 : search.IndexOf(sel.End);
        var st = search.Statistics(from, to);
        if (includeNotesAndTextBoxes)
        {
            var start = whole ? Editor.Document.ContentStart : sel.Start;
            var end = whole ? Editor.Document.ContentEnd : sel.End;
            foreach (var text in TextBoxTexts(start, end)) st.Add(TextStatistics.Of(text));
            foreach (var (r, c) in NoteOps.Scan(Editor.Document))
            {
                if (r.Note?.Content == null) continue;
                if (!whole && (c.ElementStart.CompareTo(sel.Start) < 0 || c.ElementEnd.CompareTo(sel.End) > 0)) continue;
                st.Add(new DocSearch(r.Note.Content, includeDeleted: false).Statistics());
            }
        }
        int pages;
        if (whole) pages = Math.Max(1, _pages.Count);
        else
        {
            int Page(TextPointer p)
            {
                var r = p.GetCharacterRect(LogicalDirection.Forward);
                return r.IsEmpty || _pages.Count == 0 ? 0 : PageIndexAt(r.Top + r.Height / 2);
            }
            pages = Page(sel.End) - Page(sel.Start) + 1;
        }
        return new WordCountNumbers
        {
            Pages = pages, Words = st.Words, Characters = st.Characters, CharactersWithSpaces = st.CharactersWithSpaces,
            Paragraphs = st.Paragraphs, Lines = CountLines(whole ? null : sel.Start, whole ? null : sel.End),
        };
    }

    /// <summary>Lines as laid out on the pages (empty paragraphs count, like Word).</summary>
    private int CountLines(TextPointer start, TextPointer end)
    {
        UpdateLayout();
        var p = (start ?? Editor.Document.ContentStart).GetInsertionPosition(LogicalDirection.Forward);
        if (start != null) p = p.GetLineStartPosition(0)?.GetInsertionPosition(LogicalDirection.Forward) ?? p;
        int lines = 1;
        for (int guard = 0; guard < 1_000_000; guard++)
        {
            var next = p.GetLineStartPosition(1, out var moved);
            if (next == null || moved == 0) break;
            if (end != null && next.CompareTo(end) >= 0) break;
            lines++;
            p = next;
        }
        return lines;
    }

    private void WordCount_Click(object sender, RoutedEventArgs e) => ShowWordCount();

    private void ShowWordCount()
    {
        var dlg = new WordCountDialog(CountWords, _wordCountIncludesNotes, !Editor.Selection.IsEmpty) { Owner = this };
        dlg.ShowDialog();
        _wordCountIncludesNotes = dlg.IncludeNotes;
    }

    #endregion

    #region Status bar proofing indicator and language

    private void ScheduleProofingStatus()
    {
        if (_proofingTimer == null) return;
        _proofingTimer.Stop();
        _proofingTimer.Start();
    }

    private bool HasSpellingErrors()
    {
        if (!Editor.SpellCheck.IsEnabled) return false;
        var p = Editor.Document.ContentStart;
        for (int guard = 0; guard < 10000; guard++)
        {
            var pos = Editor.GetNextSpellingErrorPosition(p, LogicalDirection.Forward);
            if (pos == null) return false;
            var range = Editor.GetSpellingErrorRange(pos);
            if (range == null) return false;
            if (!CustomWords.Contains(range.Text.Trim())) return true;
            p = range.End;
        }
        return false;
    }

    private void UpdateProofingStatus()
    {
        if (ProofingBadge == null) return;
        var spelling = Editor.SpellCheck.IsEnabled;
        var errors = HasSpellingErrors();
        ProofingBadge.Text = !spelling ? "" : errors ? "\uE711" : "\uE73E";
        ProofingStatusButton.ToolTip = !spelling ? "Spelling check is off (View › Spelling check). Click to check the document."
            : errors ? "Proofing errors were found. Click to correct." : "No proofing errors";
    }

    private static string LanguageTag(DependencyObject o) => o switch
    {
        FrameworkContentElement fce => fce.Language?.IetfLanguageTag,
        FrameworkElement fe => fe.Language?.IetfLanguageTag,
        _ => null,
    };

    private static string LanguageName(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return "";
        try { return CultureInfo.GetCultureInfo(tag).EnglishName; }
        catch (CultureNotFoundException) { return tag; }
    }

    private void UpdateLanguageStatus()
    {
        if (LanguageStatus == null || Editor.Document == null) return;
        var tag = LanguageTag(Editor.Selection.Start.Parent) ?? LanguageTag(Editor.Document) ?? "en-US";
        LanguageStatus.Text = LanguageName(tag);
    }

    private static readonly (string Tag, bool Speller)[] ProofingLanguages =
    {
        ("en-US", true), ("en-GB", true), ("en-AU", true), ("en-CA", true), ("en-IN", true), ("en-NZ", true),
        ("fr-FR", true), ("fr-CA", true), ("fr-BE", true), ("fr-CH", true), ("de-DE", true), ("de-AT", true), ("de-CH", true),
        ("es-ES", true), ("es-MX", true), ("es-US", true), ("it-IT", false), ("pt-BR", false), ("pt-PT", false), ("nl-NL", false),
    };

    private void Language_Click(object sender, RoutedEventArgs e) => ShowLanguageDialog();

    private void ShowLanguageDialog()
    {
        var target = ActiveEditor;
        var sel = target.Selection;
        var current = LanguageTag(sel.Start.Parent) ?? LanguageTag(target.Document) ?? "en-US";
        var langs = ProofingLanguages.Select(l => (l.Tag, LanguageName(l.Tag), l.Speller)).OrderBy(l => l.Item2).ToList();
        var dlg = new LanguageDialog(langs, current, !target.SpellCheck.IsEnabled, !sel.IsEmpty) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedLanguage == null) return;
        SetProofingLanguage(target, dlg.SelectedLanguage, dlg.NoProofing);
        if (dlg.SetAsDefault)
        {
            _settings.ProofingLanguage = dlg.SelectedLanguage;
            SaveSettings();
        }
    }

    /// <summary>Marks the selection (or the whole document when nothing is selected) with a language.</summary>
    private void SetProofingLanguage(RichTextBox target, string tag, bool noProofing)
    {
        var lang = XmlLanguage.GetLanguage(tag);
        var sel = target.Selection;
        if (!sel.IsEmpty)
        {
            using (target.DeclareChangeBlock())
                sel.ApplyPropertyValue(FrameworkContentElement.LanguageProperty, lang);
        }
        else target.Document.Language = lang;
        if (target == Editor && SpellCheckBox.IsChecked == noProofing) SpellCheckBox.IsChecked = !noProofing;
        else if (target != Editor) target.SpellCheck.IsEnabled = !noProofing;
        UpdateLanguageStatus();
        ScheduleProofingStatus();
        Flash($"Proofing language: {LanguageName(tag)}");
    }

    #endregion

    #region Custom dictionary

    private static string CustomDictionaryPath => Path.Combine(AppData.Folder, "custom.dic");

    private static void LoadCustomDictionary()
    {
        CustomWords.Clear();
        try
        {
            if (!File.Exists(CustomDictionaryPath)) File.WriteAllText(CustomDictionaryPath, "", new UnicodeEncoding(false, true));
            foreach (var line in File.ReadAllLines(CustomDictionaryPath))
                if (line.Trim().Length > 0 && !line.StartsWith('#')) CustomWords.Add(line.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Uri CustomDictionaryUri => new(CustomDictionaryPath, UriKind.Absolute);

    private static void AttachCustomDictionary(RichTextBox rtb)
    {
        try
        {
            if (!File.Exists(CustomDictionaryPath)) return;
            var list = SpellCheck.GetCustomDictionaries(rtb);
            var uri = CustomDictionaryUri;
            if (!list.Contains(uri)) list.Add(uri);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
    }

    /// <summary>Adds a word to the custom dictionary and reloads it in every editor (spelling re-checks by itself).</summary>
    public void AddToDictionary(string word)
    {
        word = word?.Trim();
        if (string.IsNullOrEmpty(word)) return;
        try
        {
            if (!CustomWords.Contains(word))
            {
                File.AppendAllText(CustomDictionaryPath, word + Environment.NewLine, new UnicodeEncoding(false, true));
                CustomWords.Add(word);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Flash("Couldn't update the custom dictionary: " + ex.Message);
            return;
        }
        foreach (var rtb in new[] { Editor, _hfBox, _noteBox, _commentBox }.Where(r => r != null).Distinct())
        {
            try
            {
                var list = SpellCheck.GetCustomDictionaries(rtb);
                var uri = CustomDictionaryUri;
                list.Remove(uri);
                list.Add(uri);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        }
        ScheduleProofingStatus();
    }

    /// <summary>Right-click menu (MainWindow.Editing.cs): Add to Dictionary under Ignore All.</summary>
    private void AddSpellingMenuItems(ContextMenu menu, SpellingError error)
    {
        var range = Editor.GetSpellingErrorRange(Editor.CaretPosition);
        if (range == null) return;
        var word = range.Text;
        var mi = new MenuItem { Header = "Add to Dictionary" };
        mi.Click += (_, _) => AddToDictionary(word);
        menu.Items.Add(mi);
    }

    #endregion

    #region Spelling pane

    private void Spelling_Click(object sender, RoutedEventArgs e) => ShowSpellingPane();

    /// <summary>F7: opens the Spelling pane at the first issue after the cursor.</summary>
    private void ShowSpellingPane()
    {
        if (IsEditingHeaderFooter) EndHeaderFooterEdit(restoreCaret: false);
        if (!Editor.SpellCheck.IsEnabled) SpellCheckBox.IsChecked = true;
        if (_spellingPane == null)
        {
            _spellingPane = new SpellingPane();
            _spellingPane.IgnoreOnce += () => SpellingAction(i => { _proofIgnored.Add(i.Start.GetPositionAtOffset(0, LogicalDirection.Backward)); _proofPos = i.End; });
            _spellingPane.IgnoreAll += () => SpellingAction(i => { i.Error?.IgnoreAll(); _proofPos = i.End; });
            _spellingPane.AddToDictionary += () => SpellingAction(i => { AddToDictionary(i.Word); _proofPos = i.End; });
            _spellingPane.Change += s => SpellingAction(i => _proofPos = ReplaceTracked(i.Start, i.End, s));
            _spellingPane.ChangeAll += s => SpellingAction(i =>
            {
                var after = i.Start.GetPositionAtOffset(0, LogicalDirection.Backward);
                DocSearch.ReplaceAll(Editor, new FindOptions { Text = i.Word, MatchCase = true, WholeWord = true }, s, null, CurrentReplaceTracking());
                _proofPos = after;
            });
            _spellingPane.DeleteRepeated += () => SpellingAction(i => _proofPos = ReplaceTracked(i.DeleteStart, i.End, ""));
            _spellingPane.CloseRequested += CloseSpellingPane;
        }
        TaskPaneHost.Child = _spellingPane;
        TaskPaneHost.Visibility = Visibility.Visible;
        TaskPaneColumn.Width = new GridLength(_spellingPane.Width + 1);
        _spellingPane.LanguageName = LanguageName(LanguageTag(Editor.Selection.Start.Parent) ?? LanguageTag(Editor.Document) ?? "en-US");
        WaitForSpeller();
        _proofOrigin = Editor.Selection.Start.GetPositionAtOffset(0, LogicalDirection.Backward);
        _proofPos = _proofOrigin;
        _proofWrapped = false;
        _proofIgnored.Clear();
        NextSpellingIssue();
    }

    private void CloseSpellingPane()
    {
        TaskPaneHost.Child = null;
        TaskPaneHost.Visibility = Visibility.Collapsed;
        TaskPaneColumn.Width = new GridLength(0);
        _proofIssue = null;
        Editor.Focus();
        ScheduleProofingStatus();
    }

    /// <summary>Gives WPF's background speller a moment to check the document (it runs at idle priority).</summary>
    private void WaitForSpeller(int maxMs = 400)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        while (sw.ElapsedMilliseconds < maxMs);
    }

    private TextPointer ReplaceTracked(TextPointer start, TextPointer end, string text)
    {
        TextRange done;
        using (Editor.DeclareChangeBlock())
            done = DocSearch.ReplaceRange(start, end, text, null, CurrentReplaceTracking());
        return done?.End ?? start;
    }

    private void SpellingAction(Action<ProofingIssue> action)
    {
        if (_proofIssue == null) return;
        action(_proofIssue);
        Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { })); // let the speller see the change
        NextSpellingIssue();
    }

    /// <summary>The first issue starting at or after <paramref name="from"/> (and before <paramref name="limit"/>).</summary>
    private ProofingIssue FindSpellingIssue(TextPointer from, TextPointer limit)
    {
        ProofingIssue spelling = null;
        var p = from;
        for (int guard = 0; guard < 100000 && p != null; guard++)
        {
            var pos = Editor.GetNextSpellingErrorPosition(p, LogicalDirection.Forward);
            if (pos == null) break;
            var range = Editor.GetSpellingErrorRange(pos);
            if (range == null) break;
            if (range.End.CompareTo(p) <= 0) { p = p.GetNextInsertionPosition(LogicalDirection.Forward); continue; }
            if (limit != null && range.Start.CompareTo(limit) >= 0) break;
            var word = range.Text;
            if (range.Start.CompareTo(from) >= 0 && !CustomWords.Contains(word.Trim()) && !_proofIgnored.Any(x => x.CompareTo(range.Start) == 0))
            {
                var error = Editor.GetSpellingError(pos);
                spelling = new ProofingIssue
                {
                    Start = range.Start, End = range.End, Word = word, Error = error,
                    Suggestions = error?.Suggestions.Take(8).ToList() ?? new List<string>(),
                };
                break;
            }
            p = range.End;
        }

        ProofingIssue repeated = null;
        var search = new DocSearch(Editor.Document, includeDeleted: false);
        var fromIndex = search.IndexOf(from);
        var limitIndex = limit == null ? search.Text.Length : search.IndexOf(limit);
        // Start a little earlier so a repeated pair whose second word is at "from" is found.
        for (var m = RepeatedWord.Match(search.Text, Math.Max(0, fromIndex - 64)); m.Success; m = m.NextMatch())
        {
            var second = m.Groups[3];
            if (second.Index < fromIndex) continue;
            if (second.Index >= limitIndex) break;
            if (!string.Equals(m.Groups[1].Value, second.Value, StringComparison.OrdinalIgnoreCase)) continue;
            var s = search.PointerAt(second.Index, false);
            var e = search.PointerAt(second.Index + second.Length, true);
            if (s == null || e == null || _proofIgnored.Any(x => x.CompareTo(s) == 0)) continue;
            repeated = new ProofingIssue
            {
                Repeated = true, Start = s, End = e, Word = second.Value,
                DeleteStart = search.PointerAt(m.Groups[2].Index, false),
            };
            break;
        }
        if (spelling == null) return repeated;
        if (repeated == null) return spelling;
        return repeated.Start.CompareTo(spelling.Start) < 0 ? repeated : spelling;
    }

    private void NextSpellingIssue()
    {
        var issue = FindSpellingIssue(_proofPos, _proofWrapped ? _proofOrigin : null);
        if (issue == null && !_proofWrapped)
        {
            _proofWrapped = true;
            _proofPos = Editor.Document.ContentStart;
            issue = FindSpellingIssue(_proofPos, _proofOrigin);
        }
        _proofIssue = issue;
        if (issue == null)
        {
            _spellingPane?.Show(null);
            UpdateProofingStatus();
            return;
        }
        Editor.Selection.Select(issue.Start, issue.End);
        ScrollIntoView(issue.Start);
        var search = new DocSearch(Editor.Document, includeDeleted: false);
        var s = search.IndexOf(issue.Start);
        var snippet = search.Snippet(new SearchHit(s, Math.Max(1, search.IndexOf(issue.End) - s), null), 40, 40);
        _spellingPane?.Show(new ProofingIssueView
        {
            RepeatedWord = issue.Repeated, Word = issue.Word, Before = snippet.Before, After = snippet.After, Suggestions = issue.Suggestions,
        });
        _spellingPane?.FocusDefault();
    }

    #endregion

    #region Self-test

    partial void SelfTestProofing(Action<string, Func<bool>> step, string folder)
    {
        void Pump() => Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        void SetText(params string[] paragraphs)
        {
            NewDocument(force: true);
            var doc = Editor.Document;
            doc.Blocks.Clear();
            foreach (var t in paragraphs) doc.Blocks.Add(new Paragraph(new Run(t)));
            Editor.CaretPosition = doc.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Editor.Focus();
            UpdateLayout();
        }
        string Text() => DocHelpers.PlainText(Editor.Document).TrimEnd('\r', '\n');
        DocSearch Index() => new(Editor.Document, includeDeleted: false);
        int Count(FindOptions o) => Index().FindAll(o).Count;
        static bool Same(TextPointer a, TextPointer b) => a.GetInsertionPosition(LogicalDirection.Forward).CompareTo(b.GetInsertionPosition(LogicalDirection.Forward)) == 0;
        void SavePng(FrameworkElement el, string name)
        {
            el.UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(el);
            var bmp = new RenderTargetBitmap(Math.Max(1, (int)(el.ActualWidth * dpi.DpiScaleX)), Math.Max(1, (int)(el.ActualHeight * dpi.DpiScaleY)),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(el);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(Path.Combine(folder, name));
            enc.Save(fs);
        }

        // ---- Find options ----
        SetText("The cat sat. the Cat category. CAT!");
        step("proofing: match case", () => Count(new FindOptions { Text = "cat", MatchCase = true }) == 2 && Count(new FindOptions { Text = "Cat", MatchCase = true }) == 1
                                         && Count(FindOptions.Simple("cat")) == 4);
        step("proofing: whole words only / prefix / suffix", () => Count(new FindOptions { Text = "cat", WholeWord = true }) == 3
                                                                 && Count(new FindOptions { Text = "cat", MatchPrefix = true }) == 4
                                                                 && Count(new FindOptions { Text = "gory", MatchSuffix = true }) == 1
                                                                 && Count(new FindOptions { Text = "ory", MatchPrefix = true }) == 0);
        step("proofing: ignore punctuation / white space", () => Count(new FindOptions { Text = "sat the", IgnorePunctuation = true }) == 1
                                                               && Count(new FindOptions { Text = "catsat", IgnoreWhiteSpace = true }) == 1);

        SetText("int x = 42; integer y = 7; print(int) 2024 loot lot");
        step("proofing: wildcards <(int)>", () => Count(new FindOptions { Text = "<(int)>", UseWildcards = true }) == 2);
        step("proofing: wildcards [0-9]{2}", () => Count(new FindOptions { Text = "[0-9]{2}", UseWildcards = true }) == 3);
        step("proofing: wildcards ? * @ [!] and errors", () =>
        {
            bool Invalid(string t) { try { WordPattern.Build(new FindOptions { Text = t, UseWildcards = true }); return false; } catch (PatternException) { return true; } }
            return Count(new FindOptions { Text = "lo@t", UseWildcards = true }) == 2
                   && Count(new FindOptions { Text = "p*t", UseWildcards = true }) == 1
                   && Count(new FindOptions { Text = "i?t", UseWildcards = true }) == 4
                   && Count(new FindOptions { Text = "<[!ip]?t>", UseWildcards = true }) == 1 // "lot" ("int"/"loot" excluded)
                   && Count(new FindOptions { Text = "INT", UseWildcards = true }) == 0 // wildcards are case-sensitive
                   && Invalid("(abc") && Invalid("[z-a]") && Invalid("@x");
        });
        step("proofing: wildcards \\(...\\) groups + \\1 in Replace", () =>
        {
            var n = DocSearch.ReplaceAll(Editor, new FindOptions { Text = "\\((*)\\)", UseWildcards = true }, "[\\1]", null, null);
            var swap = DocSearch.ReplaceAll(Editor, new FindOptions { Text = "(int) (x)", UseWildcards = true }, "\\2 \\1", null, null);
            return n == 1 && swap == 1 && Text() == "x int = 42; integer y = 7; print[int] 2024 loot lot";
        });

        // ---- Special characters ----
        SetText("A\tB", "Line one", "Line two");
        step("proofing: special ^t and ^p", () => Count(FindOptions.Simple("^t")) == 1 && Count(FindOptions.Simple("one^pLine")) == 1
                                                 && Count(FindOptions.Simple("^p")) == 3 && Count(FindOptions.Simple("Line ^#^#")) == 0
                                                 && Count(FindOptions.Simple("^$^$^$^$ ^$^$^$")) == 2);
        step("proofing: replace ^t and ^p (merge / split paragraphs, ^&)", () =>
        {
            var tabs = DocSearch.ReplaceAll(Editor, FindOptions.Simple("^t"), "-", null, null);
            var merge = DocSearch.ReplaceAll(Editor, FindOptions.Simple("one^pLine"), "one Line", null, null);
            var paras1 = DocHelpers.AllParagraphs(Editor.Document.Blocks).Count();
            var split = DocSearch.ReplaceAll(Editor, FindOptions.Simple("A-B"), "^&^pNew", null, null);
            var paras2 = DocHelpers.AllParagraphs(Editor.Document.Blocks).Count();
            return tabs == 1 && merge == 1 && paras1 == 2 && split == 1 && paras2 == 3 && Text().Replace("\r\n", "|") == "A-B|New|Line one Line two";
        });

        // ---- Formatting ----
        SetText("Some bold text and plain words and bold again.");
        step("proofing: find formatting (bold, with and without text)", () =>
        {
            var idx = Index();
            foreach (var h in idx.FindAll(FindOptions.Simple("bold")).Take(1)) idx.RangeOf(h).ApplyPropertyValue(TextElement.FontWeightProperty, FontWeights.Bold);
            var boldOnly = new FindOptions { Format = new FormatSpec { Bold = true } };
            var hits = Index().FindAll(boldOnly);
            var withText = Count(new FindOptions { Text = "bold", Format = new FormatSpec { Bold = true } });
            var notBold = Count(new FindOptions { Text = "bold", Format = new FormatSpec { Bold = false } });
            return hits.Count == 1 && Index().Text.Substring(hits[0].Index, hits[0].Length) == "bold" && withText == 1 && notBold == 1;
        });
        step("proofing: replace formatting (format only, and text + format)", () =>
        {
            var n = DocSearch.ReplaceAll(Editor, FindOptions.Simple("plain"), "", new FormatSpec { Italic = true }, null);
            var italicIndex = Index();
            var italic = italicIndex.FindAll(new FindOptions { Format = new FormatSpec { Italic = true } });
            var italicText = italic.Count == 1 ? italicIndex.Text.Substring(italic[0].Index, italic[0].Length) : null;
            var m = DocSearch.ReplaceAll(Editor, new FindOptions { Text = "bold", Format = new FormatSpec { Bold = true } }, "strong", new FormatSpec { Highlight = true, HighlightColor = Colors.Yellow }, null);
            var hl = Index().FindAll(new FindOptions { Text = "strong", Format = new FormatSpec { Highlight = true, Bold = true } });
            return n == 1 && italicText == "plain" && Text().Contains("plain words")
                   && m == 1 && hl.Count == 1 && Text() == "Some strong text and plain words and bold again.";
        });
        step("proofing: format spec description", () => new FormatSpec { Bold = true, Italic = false, Highlight = true, StyleName = "Heading 1" }.Describe() == "Font: Bold, Not Italic, Highlight, Style: Heading 1");

        // ---- Replace All: count and one undo step; in selection ----
        SetText("cat one cat two", "cat three", "and cat four");
        step("proofing: replace all count + single undo", () =>
        {
            var before = Text();
            var n = DocSearch.ReplaceAll(Editor, FindOptions.Simple("cat"), "dog", null, null);
            var after = Text();
            Editor.Undo();
            var undone = Text();
            Editor.Redo();
            return n == 4 && !after.Contains("cat") && undone == before && Text() == after;
        });
        step("proofing: replace in selection only", () =>
        {
            var p2 = DocHelpers.AllParagraphs(Editor.Document.Blocks).ElementAt(1);
            Editor.Selection.Select(p2.ContentStart, p2.ContentEnd);
            var n = DocSearch.ReplaceAll(Editor, FindOptions.Simple("dog"), "cow", null, null, Editor.Selection.Start, Editor.Selection.End);
            return n == 1 && Text().Replace("\r\n", "|") == "dog one dog two|cow three|and dog four";
        });
        step("proofing: Find and Replace dialog (More options, Replace, Replace All, wrap)", () =>
        {
            var dlg = new FindReplaceWindow(this) { Owner = this };
            dlg.Show();
            try
            {
                dlg.ShowTab(FindTab.Replace, null);
                dlg.FindText = "dog";
                dlg.ReplaceText = "fox";
                Editor.CaretPosition = Editor.Document.ContentStart;
                var found = dlg.FindNext() && Editor.Selection.Text == "dog";
                var replacedOne = dlg.ReplaceOne() && Text().StartsWith("fox one dog");
                Editor.CaretPosition = Editor.Document.ContentEnd;
                var wrapped = dlg.FindNext() && dlg.StatusText.Contains("continued");
                Editor.CaretPosition = Editor.Document.ContentStart;
                var n = dlg.ReplaceAll();
                var msg = dlg.StatusText;
                dlg.FindText = "zebra";
                var notFound = !dlg.FindNext() && dlg.StatusText.StartsWith(FindReplaceWindow.NotFoundText);
                dlg.SetOption("Wildcards", true);
                dlg.FindText = "(abc";
                var bad = !dlg.FindNext() && dlg.StatusText.Contains("without a matching");
                dlg.SetOption("Wildcards", false);
                return found && replacedOne && wrapped && n == 2 && msg == "Replaced 2 items." && notFound && bad && !Text().Contains("dog");
            }
            finally { dlg.Close(); }
        });

        // ---- Navigation pane search ----
        SetText("The quick brown fox jumps over the lazy dog.", "A second paragraph mentions the fox again.", "No match here.");
        step("proofing: navigation pane results count + snippet + highlights", () =>
        {
            NavPaneCheck.IsChecked = true;
            _settings.Find = new FindSettings();
            NavSearchBox.Text = "fox";
            _navSearchTimer.Stop();
            RunNavSearch();
            var items = (NavResultsList.ItemsSource as System.Collections.IList)?.Cast<NavResult>().ToList();
            var first = items?.FirstOrDefault();
            var ok = items?.Count == 2 && NavResultsText.Text == "2 results" && NavTabResults.IsChecked == true
                     && first.Match == "fox" && first.Before.EndsWith("quick brown ") && first.After.StartsWith(" jumps")
                     && _resultsAdorner?.Count == 2;
            NavStep(1);
            var sel = Editor.Selection.Text == "fox" && NavResultsText.Text == "Result 1 of 2";
            NavStep(1);
            var second = NavResultsText.Text == "Result 2 of 2";
            return ok && sel && second;
        });
        step("proofing: navigation pane screenshot", () =>
        {
            UpdateLayout();
            SavePng(Root, "proofing_navpane.png");
            NavSearchBox.Text = "";
            _navSearchTimer.Stop();
            RunNavSearch();
            NavTabPages.IsChecked = true;
            var pages = NavPagesList.Items.Count >= 1;
            NavTabHeadings.IsChecked = true;
            NavPaneCheck.IsChecked = false;
            return pages && _resultsAdorner.Count == 0;
        });

        // ---- Go To ----
        var tests = Path.GetFullPath(Path.Combine(folder, ".."));
        var notesPath = Path.Combine(tests, "notes.docx");
        if (File.Exists(notesPath))
        {
            step("proofing: go to footnote / page / line", () =>
            {
                SetDocument(FileFormats.Load(notesPath), notesPath);
                RepaginateNow(true);
                var refs = NoteOps.Scan(Editor.Document).Where(r => r.Ref.Note?.Kind == NoteKind.Footnote).ToList();
                var ok1 = GoTo(GoToTarget.Footnote, "2", 0) == null && Same(Editor.CaretPosition, refs[1].Container.ElementEnd);
                var ok2 = GoTo(GoToTarget.Footnote, "", 1) == null && Same(Editor.CaretPosition, refs[2].Container.ElementEnd);
                var ok3 = GoTo(GoToTarget.Footnote, "", -1) == null && Same(Editor.CaretPosition, refs[1].Container.ElementEnd);
                var bad = GoTo(GoToTarget.Footnote, "999", 0)?.Contains("no footnote 999") == true;
                var page = GoTo(GoToTarget.Page, "2", 0) == null && CaretPageIndex() == 1;
                var line = GoTo(GoToTarget.Line, "3", 0) == null;
                var endnote = GoTo(GoToTarget.Endnote, "1", 0) == null;
                NavPaneCheck.IsChecked = true;
                NavTabPages.IsChecked = true;
                UpdateLayout();
                var thumbs = NavPagesList.Items.Count == Math.Max(1, _pages.Count);
                SavePng(NavPane, "proofing_navpages.png");
                NavTabHeadings.IsChecked = true;
                NavPaneCheck.IsChecked = false;
                return ok1 && ok2 && ok3 && bad && page && line && endnote && thumbs;
            });
        }
        var complexPath = Path.Combine(tests, "complex.docx");
        if (File.Exists(complexPath))
        {
            step("proofing: go to bookmark / heading / table", () =>
            {
                SetDocument(FileFormats.Load(complexPath), complexPath);
                var marks = Bookmarks();
                if (marks.Count == 0) return false;
                var ok = GoTo(GoToTarget.Bookmark, marks[0].Name, 0) == null && Same(Editor.CaretPosition, marks[0].Container.ElementEnd);
                var missing = GoTo(GoToTarget.Bookmark, "NoSuchBookmark", 0) != null;
                Editor.CaretPosition = Editor.Document.ContentStart;
                var heading = HeadingParagraphs().Count == 0 || GoTo(GoToTarget.Heading, "", 1) == null;
                var table = AllTables(Editor.Document.Blocks).Any() && GoTo(GoToTarget.Table, "1", 0) == null && Formatting.CurrentCell(Editor) != null;
                return ok && missing && heading && table;
            });
        }

        // ---- Word count ----
        var samplePath = Path.Combine(tests, "sample.docx");
        if (File.Exists(samplePath))
        {
            step("proofing: word count on sample.docx", () =>
            {
                SetDocument(FileFormats.Load(samplePath), samplePath);
                var n = CountWords(false);
                UpdateStats();
                // Counted by hand from tests/make_sample.py: 152 words; 34 non-empty paragraphs (11 table cells, the picture line;
                // list numbers and bullets aren't text). Lines: a table row is one line.
                var dlg = new WordCountDialog(CountWords, false, false);
                var same = dlg.Numbers.Words == n.Words;
                var log = $"pages={n.Pages} words={n.Words} chars={n.Characters} withSpaces={n.CharactersWithSpaces} paragraphs={n.Paragraphs} lines={n.Lines}";
                File.WriteAllText(Path.Combine(folder, "proofing_wordcount.txt"), log);
                return n.Words == 152 && n.Pages == Math.Max(1, _pages.Count) && n.Paragraphs == 34 && n.Characters > 700 && n.CharactersWithSpaces > n.Characters
                       && n.Lines >= 30 && WordStatus.Text == "152 words" && same;
            });
        }
        step("proofing: word count rules (characters, paragraphs, hidden markers)", () =>
        {
            SetText("Hello  world.", "", "E=mc2 is one word");
            var n = CountWords(false);
            // "Hello  world." = 2 words, 11 chars, 13 with spaces; "E=mc2 is one word" = 4 words, 14 chars, 17 with spaces
            return n.Words == 6 && n.Characters == 25 && n.CharactersWithSpaces == 30 && n.Paragraphs == 2;
        });
        step("proofing: tracked deletions excluded from counts and search", () =>
        {
            SetText("Alpha beta gamma");
            var r = Index().RangeOf(Index().FindAll(FindOptions.Simple("beta ")).First());
            using (Editor.DeclareChangeBlock())
                RevisionOps.TrackDelete(r.Start, r.End, "Tester", RevisionStore.KeyOf(new RevisionInfo(RevisionKind.Delete, "Tester", DateTime.Now)));
            UpdateStats();
            var n = CountWords(false);
            return n.Words == 2 && WordStatus.Text == "2 words" && Count(FindOptions.Simple("beta")) == 0 && Count(FindOptions.Simple("Alpha gamma")) == 1
                   && new DocSearch(Editor.Document).FindAll("beta", true).Count == 1; // the legacy index keeps deleted text
        });
        step("proofing: replace while Track Changes is on (tracked, one undo)", () =>
        {
            SetText("Keep the old word here.");
            SetTrackRevisions(true);
            try
            {
                var before = Text();
                var n = DocSearch.ReplaceAll(Editor, FindOptions.Simple("old"), "new", null, CurrentReplaceTracking());
                var spans = RevisionOps.All(Editor.Document);
                var del = spans.FirstOrDefault(s => s.Info.Kind == RevisionKind.Delete);
                var ins = spans.FirstOrDefault(s => s.Info.Kind == RevisionKind.Insert);
                var ok = n == 1 && del?.Text == "old" && ins?.Text == "new" && Count(FindOptions.Simple("the new word")) == 1;
                // Replacing again doesn't touch the deleted text.
                var again = DocSearch.ReplaceAll(Editor, FindOptions.Simple("old"), "x", null, CurrentReplaceTracking());
                Editor.Undo();
                var undone = Text() == before && RevisionOps.All(Editor.Document).Count == 0;
                return ok && again == 0 && undone;
            }
            finally { SetTrackRevisions(false); }
        });

        // ---- Spelling ---- (a new nonsense word each run: Windows may keep registered user dictionaries of killed processes)
        var rnd = new Random();
        var nonsense = "zorbl" + new string(Enumerable.Range(0, 5).Select(_ => (char)('a' + rnd.Next(26))).ToArray());
        step("proofing: spelling walk (Change, Ignore All, Delete repeated, Add to Dictionary)", () =>
        {
            SetText($"Thiss sentense has the the errors {nonsense}. Another sentense.");
            SpellCheckBox.IsChecked = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Editor.GetNextSpellingErrorPosition(Editor.Document.ContentStart, LogicalDirection.Forward) == null && sw.ElapsedMilliseconds < 8000) Pump();
            if (Editor.GetNextSpellingErrorPosition(Editor.Document.ContentStart, LogicalDirection.Forward) == null) return false;
            WaitForSpeller(300);
            UpdateProofingStatus();
            var badge = ProofingBadge.Text == "\uE711";
            Editor.CaretPosition = Editor.Document.ContentStart;
            ShowSpellingPane();
            var steps = new List<string>();
            for (int guard = 0; guard < 10 && _proofIssue != null; guard++)
            {
                var i = _proofIssue;
                steps.Add((i.Repeated ? "R:" : "S:") + i.Word);
                if (i.Repeated && _spellingPane.Caption != "Repeated Word") break;
                if (i.Word == "Thiss")
                {
                    if (!i.Suggestions.Contains("This")) break;
                    _spellingPane.SelectSuggestion("This");
                    _spellingPane.Click("Change");
                }
                else if (i.Word == "sentense") _spellingPane.Click("Ignore All");
                else if (i.Repeated) _spellingPane.Click("Delete");
                else if (i.Word == nonsense)
                {
                    SavePng(Root, "proofing_spelling.png");
                    _spellingPane.Click("Add");
                }
                else _spellingPane.Click("Ignore Once");
            }
            var done = _proofIssue == null;
            var dic = File.ReadAllText(CustomDictionaryPath);
            var inDataFolder = Path.GetDirectoryName(CustomDictionaryPath) == AppData.Folder && AppData.Folder.Contains("OpenPage-test-data");
            CloseSpellingPane();
            File.WriteAllText(Path.Combine(folder, "proofing_spelling.txt"), string.Join(", ", steps));
            return badge && done && string.Join(",", steps) == "S:Thiss,S:sentense,R:the,S:" + nonsense
                   && Text() == $"This sentense has the errors {nonsense}. Another sentense." && dic.Contains(nonsense) && inDataFolder;
        });
        step("proofing: custom dictionary word is no longer an error", () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool Flagged()
            {
                for (var p = Editor.GetNextSpellingErrorPosition(Editor.Document.ContentStart, LogicalDirection.Forward); p != null;
                     p = Editor.GetNextSpellingErrorPosition(Editor.GetSpellingErrorRange(p).End, LogicalDirection.Forward))
                    if (Editor.GetSpellingErrorRange(p).Text == nonsense) return true;
                return false;
            }
            while (Flagged() && sw.ElapsedMilliseconds < 5000) Pump();
            LoadCustomDictionary();
            return !Flagged() && CustomWords.Contains(nonsense);
        });
        step("proofing: context menu has Add to Dictionary", () =>
        {
            SetText("A wrongg word.");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Editor.GetNextSpellingErrorPosition(Editor.Document.ContentStart, LogicalDirection.Forward) == null && sw.ElapsedMilliseconds < 5000) Pump();
            var pos = Editor.GetNextSpellingErrorPosition(Editor.Document.ContentStart, LogicalDirection.Forward);
            if (pos == null) return false;
            Editor.CaretPosition = pos.GetPositionAtOffset(1) ?? pos;
            Editor_ContextMenuOpening(Editor, null);
            return Editor.ContextMenu.Items.OfType<MenuItem>().Any(i => i.Header as string == "Add to Dictionary")
                   && Editor.ContextMenu.Items.OfType<MenuItem>().Any(i => i.Header as string == "Ignore All");
        });
        step("proofing: proofing language", () =>
        {
            SetText("Bonjour le monde.");
            SetProofingLanguage(Editor, "fr-FR", noProofing: false);
            var doc = string.Equals(LanguageTag(Editor.Document), "fr-FR", StringComparison.OrdinalIgnoreCase) && LanguageStatus.Text.StartsWith("French");
            var r = Index().RangeOf(Index().FindAll(FindOptions.Simple("monde")).First());
            Editor.Selection.Select(r.Start, r.End);
            SetProofingLanguage(Editor, "en-GB", noProofing: false);
            var run = string.Equals(LanguageTag(Editor.Selection.Start.Parent), "en-GB", StringComparison.OrdinalIgnoreCase);
            Editor.CaretPosition = Editor.Document.ContentStart;
            SetProofingLanguage(Editor, "en-US", noProofing: false);
            return doc && run && SpellCheckBox.IsChecked == true;
        });

        // ---- Performance on the large document ----
        var largePath = Path.Combine(tests, "large.docx");
        if (File.Exists(largePath))
        {
            step("proofing: search performance on large.docx", () =>
            {
                SetDocument(FileFormats.Load(largePath), largePath);
                RepaginateNow(true);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var index = new DocSearch(Editor.Document, includeDeleted: false);
                var tIndex = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var hits = index.FindAll(FindOptions.Simple("the"));
                var tFind = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var wild = index.FindAll(new FindOptions { Text = "<[a-z]@ing>", UseWildcards = true });
                var tWild = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var ranges = RangesOf(index, hits).Count;
                var tMap = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                NavPaneCheck.IsChecked = true;
                _settings.Find = new FindSettings(); // default options (the dialog test changed them)
                NavSearchBox.Text = "the";
                _navSearchTimer.Stop();
                RunNavSearch();
                UpdateLayout();
                var tNav = sw.Elapsed.TotalMilliseconds;
                var navCount = _navHits.Count;
                NavSearchBox.Text = "";
                _navSearchTimer.Stop();
                RunNavSearch();
                NavPaneCheck.IsChecked = false;
                sw.Restart();
                var stats = new DocSearch(Editor.Document, includeDeleted: false).Statistics();
                var tStats = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                var n = DocSearch.ReplaceAll(Editor, FindOptions.Simple("committee"), "board", null, null);
                var tReplace = sw.Elapsed.TotalMilliseconds;
                Editor.Undo();
                var report = $"large.docx: index {tIndex:F0} ms ({index.Text.Length:N0} chars), find \"the\" {hits.Count:N0} hits {tFind:F0} ms, " +
                             $"wildcard <[a-z]@ing> {wild.Count:N0} hits {tWild:F0} ms, map all hits to positions {tMap:F0} ms, nav pane search \"the\" " +
                             $"{navCount:N0} results {tNav:F0} ms, counts {tStats:F0} ms ({stats.Words:N0} words), replace all {n:N0} {tReplace:F0} ms";
                File.WriteAllText(Path.Combine(folder, "proofing_perf.txt"), report);
                return hits.Count > 1000 && ranges == hits.Count && tIndex + tFind < 3000 && tNav < 4000 && n > 1000 && navCount == hits.Count;
            });
        }
        NewDocument(force: true);
    }

    #endregion
}
