using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage;

/// <summary>
/// Help and release support (Phase 6): the built-in user guide (F1), the crash-test switch, emergency autosave for the
/// crash handler (Services/CrashHandler.cs) and the release self-test steps.
/// The guide's source of truth is docs\UserGuide.md, embedded as "OpenPage.UserGuide.md" and turned into an ordinary
/// document here (headings use the built-in styles, so the Navigation Pane and the table of contents work).
/// </summary>
public partial class MainWindow
{
    public const string UserGuideResource = "OpenPage.UserGuide.md";
    public const string NoticesResource = "OpenPage.THIRD-PARTY-NOTICES.txt";

    /// <summary>Text of an embedded resource, or null when it is missing.</summary>
    public static string ReadResourceText(string name)
    {
        using var s = typeof(MainWindow).Assembly.GetManifestResourceStream(name);
        if (s == null) return null;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>F1: shows the guide here when this window holds an empty, untouched document, else in a new OpenPage window.</summary>
    partial void OpenUserGuideCore()
    {
        if (!_dirty && _path == null && DocHelpers.PlainText(Editor.Document).Trim().Length == 0)
        {
            ShowUserGuide();
            return;
        }
        try
        {
            // A separate process, like recovered documents: each window keeps its own document state.
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--user-guide") { UseShellExecute = false });
            Flash("Opening the user guide in a new window...");
        }
        catch (Exception ex)
        {
            Alert("The user guide couldn't be opened.\n\n" + ex.Message, MessageBoxImage.Warning);
        }
    }

    /// <summary>Replaces this window's document with the user guide, as an untitled document (saving asks for a location).</summary>
    public void ShowUserGuide()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"OpenPage-guide-{Environment.ProcessId}-{Guid.NewGuid():N}.docx");
        try
        {
            // Round trip through .docx so the guide is exactly what opening the shipped .docx gives (styles, lists, tables).
            FileFormats.Save(BuildUserGuide(), new PageSetup(), temp);
            SetDocument(FileFormats.Load(temp), null);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }

        // Contents (level 1 headings) above the first heading.
        UpdateLayout();
        var first = DocHelpers.AllParagraphs(Editor.Document.Blocks).FirstOrDefault(p => p.Tag as string == "Heading1");
        if (first != null)
        {
            Editor.CaretPosition = first.ContentStart;
            try { InsertToc(new TocOptions { MaxLevel = 1 }, "Contents"); }
            catch (Exception ex) { Log.Warn("User guide: table of contents failed: " + ex.Message); }
        }
        Editor.CaretPosition = Editor.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        Editor.IsUndoEnabled = false; // building the guide isn't something to undo
        Editor.IsUndoEnabled = true;
        _dirty = false;
        _changedSinceAutosave = false;
        UpdateTitle();
        Title = "OpenPage User Guide - OpenPage";
        DocScroller.ScrollToTop();
    }

    /// <summary>--export-guide: writes the guide (with its table of contents) as a .docx for the release zip.</summary>
    public void ExportUserGuide(string path)
    {
        ShowUserGuide();
        if (!SaveTo(path)) throw new IOException("Saving the user guide failed: " + path);
    }

    #region Markdown to FlowDocument

    // Supports what docs\UserGuide.md uses: # title, ## / ### / #### headings, paragraphs, "> " tips, "- " and "1. " lists,
    // pipe tables, **bold**, *italic*, `code` and [links](https://...).
    private static readonly Regex InlineToken = new(@"\*\*(.+?)\*\*|\*(.+?)\*|`(.+?)`|\[(.+?)\]\((.+?)\)", RegexOptions.Compiled);
    private static readonly Regex NumberedItem = new(@"^\d+\.\s+", RegexOptions.Compiled);

    public static FlowDocument BuildUserGuide(string markdown = null)
    {
        markdown ??= ReadResourceText(UserGuideResource) ?? "# OpenPage User Guide\n\nThe user guide is missing from this build.";
        var doc = DocHelpers.CreateDocument();
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var para = new List<string>();
        List list = null;
        var page = new PageSetup();

        void FlushParagraph()
        {
            if (para.Count == 0) return;
            var text = string.Join(" ", para).Trim();
            para.Clear();
            var p = new Paragraph();
            if (text.StartsWith("> "))
            {
                text = text[2..];
                p.Margin = new Thickness(Units.PtToPx(18), 0, 0, Units.PtToPx(8));
                p.FontStyle = FontStyles.Italic;
                p.Foreground = new SolidColorBrush(Color.FromRgb(0x2F, 0x54, 0x96));
            }
            AddInlines(p.Inlines, text);
            doc.Blocks.Add(p);
        }

        void EndList() => list = null;

        for (int i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = raw.Trim();
            if (line.Length == 0)
            {
                FlushParagraph();
                EndList();
                continue;
            }
            var heading = line.StartsWith("#### ") ? "Heading3" : line.StartsWith("### ") ? "Heading2" : line.StartsWith("## ") ? "Heading1" : line.StartsWith("# ") ? "Title" : null;
            if (heading != null)
            {
                FlushParagraph();
                EndList();
                var p = new Paragraph();
                AddInlines(p.Inlines, line[(line.IndexOf(' ') + 1)..].Trim());
                DocStyles.Apply(p, DocStyles.Find(heading));
                doc.Blocks.Add(p);
                if (heading == "Title")
                {
                    var sub = new Paragraph(new Run($"Version {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}"));
                    DocStyles.Apply(sub, DocStyles.Find("Subtitle"));
                    doc.Blocks.Add(sub);
                }
                continue;
            }
            if (line.StartsWith('|'))
            {
                FlushParagraph();
                EndList();
                var rows = new List<string[]>();
                for (; i < lines.Length && lines[i].Trim().StartsWith('|'); i++)
                {
                    var cells = lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                    if (cells.All(c => Regex.IsMatch(c, @"^:?-{2,}:?$"))) continue; // |---|---|
                    rows.Add(cells);
                }
                i--;
                if (rows.Count > 0) doc.Blocks.Add(BuildTable(rows, page.ContentWidth));
                continue;
            }
            bool bullet = line.StartsWith("- ") || line.StartsWith("* ");
            bool numbered = NumberedItem.IsMatch(line);
            if (bullet || numbered)
            {
                FlushParagraph();
                var marker = numbered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc;
                if (list == null || list.MarkerStyle != marker)
                {
                    list = new List { MarkerStyle = marker, Margin = new Thickness(0, 0, 0, Units.PtToPx(8)) };
                    // an explicit Word list definition (the writer's fallback for plain lists has an empty bullet character)
                    ListOps.SetDefinition(list, numbered ? ListOps.NumberLetterRoman() : ListOps.Bullets());
                    doc.Blocks.Add(list);
                }
                var text = numbered ? NumberedItem.Replace(line, "") : line[2..];
                // continuation lines (indented, not a new item)
                while (i + 1 < lines.Length && lines[i + 1].StartsWith("  ") && lines[i + 1].Trim().Length > 0
                       && !lines[i + 1].Trim().StartsWith("- ") && !NumberedItem.IsMatch(lines[i + 1].Trim()))
                    text += " " + lines[++i].Trim();
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, Units.PtToPx(3)) };
                AddInlines(p.Inlines, text.Trim());
                list.ListItems.Add(new ListItem(p));
                continue;
            }
            EndList();
            para.Add(line);
        }
        FlushParagraph();
        if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph());
        return doc;
    }

    private static Table BuildTable(List<string[]> rows, double width)
    {
        var cols = rows.Max(r => r.Length);
        var table = TableOps.CreateTable(rows.Count, cols, width);
        var all = table.RowGroups[0].Rows;
        for (int r = 0; r < rows.Count; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                var p = (Paragraph)all[r].Cells[c].Blocks.FirstBlock;
                AddInlines(p.Inlines, c < rows[r].Length ? rows[r][c] : "");
                if (r == 0)
                {
                    p.FontWeight = FontWeights.Bold;
                    all[r].Cells[c].Background = new SolidColorBrush(Color.FromRgb(0xDE, 0xEA, 0xF6));
                }
            }
        }
        return table;
    }

    private static void AddInlines(InlineCollection inlines, string text)
    {
        int pos = 0;
        foreach (Match m in InlineToken.Matches(text))
        {
            if (m.Index > pos) inlines.Add(new Run(text[pos..m.Index]));
            if (m.Groups[1].Success) inlines.Add(new Run(m.Groups[1].Value) { FontWeight = FontWeights.Bold });
            else if (m.Groups[2].Success) inlines.Add(new Run(m.Groups[2].Value) { FontStyle = FontStyles.Italic });
            else if (m.Groups[3].Success) inlines.Add(new Run(m.Groups[3].Value) { FontFamily = new FontFamily("Consolas") });
            else if (Uri.TryCreate(m.Groups[5].Value, UriKind.Absolute, out var uri))
                inlines.Add(new Hyperlink(new Run(m.Groups[4].Value)) { NavigateUri = uri });
            else inlines.Add(new Run(m.Groups[4].Value));
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) inlines.Add(new Run(text[pos..]));
    }

    #endregion

    #region Crash handling support

    /// <summary>Called by the crash handler on the UI thread: saves unsaved work to the recovery folder. True if a copy was written.</summary>
    public bool EmergencyAutosave()
    {
        if (_recovery == null || !_dirty || NoRecoveryCopy) return false; // Edit as PDF: nothing to autosave as .docx; a document opened with its password (or converted from an encrypted PDF) is never copied unencrypted
        try
        {
            if (IsEditingHeaderFooter) EndHeaderFooterEdit(restoreCaret: false); // commit the header/footer being edited
        }
        catch
        {
            // the document may be in a bad state; save what there is
        }
        var ok = _recovery.Save(Editor.Document, _page, _path, _sourcePackage, _sections, _review);
        if (ok) _changedSinceAutosave = false;
        return ok;
    }

    /// <summary>--crash-test[=ui|thread|task]: types a line (so there is unsaved work), then fails on purpose.</summary>
    public void RunCrashTest(string kind)
    {
        Editor.Focus();
        Editor.CaretPosition.InsertTextInRun("Crash test: this unsaved text should be offered for recovery on the next start.");
        _dirty = true;
        _changedSinceAutosave = true;
        UpdateTitle();
        switch (kind)
        {
            case "thread":
                new Thread(() => throw new InvalidOperationException("Crash test (--crash-test=thread): a simulated fatal error on a background thread.")) { IsBackground = true }.Start();
                break;
            case "task":
                _ = Task.Run(() => throw new InvalidOperationException("Crash test (--crash-test=task): a simulated unobserved task error."));
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () =>
                {
                    await Task.Delay(500);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Flash("Crash test: the task error was logged to Logs\\openpage.log (no dialog for task errors).");
                });
                break;
            default:
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(
                    () => throw new InvalidOperationException("Crash test (--crash-test): a simulated error on the UI thread.")));
                break;
        }
    }

    #endregion

    #region Self-test

    partial void SelfTestRelease(Action<string, Func<bool>> step, string folder)
    {
        step("release: user guide resource present", () =>
        {
            var md = ReadResourceText(UserGuideResource);
            return md != null && md.StartsWith("# OpenPage User Guide") && md.Contains("## Keyboard shortcuts");
        });
        step("release: user guide opens with expected headings", () =>
        {
            NewDocument(force: true);
            ShowUserGuide();
            var paras = DocHelpers.AllParagraphs(Editor.Document.Blocks).ToList();
            string Text(Paragraph p) => new TextRange(p.ContentStart, p.ContentEnd).Text.Trim();
            var h1 = paras.Where(p => p.Tag as string == "Heading1").Select(Text).ToList();
            var expected = new[] { "Getting started", "Opening, saving and compatibility", "Formatting text", "Styles", "Lists", "Tables",
                                   "Pictures", "Pages, sections, headers and footers", "References", "Review", "Find and replace",
                                   "Printing and PDF", "Keyboard shortcuts", "Portable use and the data folder", "Troubleshooting and limitations" };
            var tables = Editor.Document.Blocks.OfType<Table>().Count();
            var toc = Editor.Document.Blocks.OfType<Section>().FirstOrDefault(s => FieldOps.TocAt(s.ContentStart) != null);
            return paras.Any(p => p.Tag as string == "Title" && Text(p) == "OpenPage User Guide")
                   && expected.All(h1.Contains) && tables >= 2 && toc != null && !_dirty && _path == null
                   && Title.StartsWith("OpenPage User Guide");
        });
        step("release: user guide saves as valid .docx (userguide.docx)", () =>
        {
            var path = Path.Combine(folder, "userguide.docx");
            FileFormats.Save(Editor.Document, _page, path, _sourcePackage, _sections, _review);
            var back = FileFormats.Load(path);
            return DocHelpers.AllParagraphs(back.Doc.Blocks).Count(p => p.Tag as string == "Heading1") >= 15
                   && DocHelpers.PlainText(back.Doc).Contains("Ctrl+Alt+Shift+S");
        });
        NewDocument(force: true);

        step("release: crash logger writes a log", () =>
        {
            Log.Action("self-test action");
            var path = CrashHandler.WriteCrashLog(new InvalidOperationException("Self-test exception"), "self-test", 1);
            var ok = path != null && File.Exists(path) && Path.GetDirectoryName(path) == Log.Folder;
            var text = ok ? File.ReadAllText(path) : "";
            try { if (ok) File.Delete(path); } catch { }
            return ok && text.Contains("Self-test exception") && text.Contains("Version:     1.") && text.Contains("self-test action")
                   && text.Contains("1 unsaved document(s) saved");
        });
        step("release: crash dialog renders (crash_dialog.png)", () =>
        {
            var dlg = CrashHandler.CreateDialog(new InvalidOperationException("Self-test exception"), Path.Combine(Log.Folder, "crash-test.txt"), 1, true);
            dlg.ShowActivated = false;
            dlg.WindowStartupLocation = WindowStartupLocation.Manual;
            dlg.Left = -4000;
            dlg.Show();
            try
            {
                var root = (FrameworkElement)dlg.Content;
                root.UpdateLayout();
                double w = root.ActualWidth + root.Margin.Left + root.Margin.Right, h = root.ActualHeight + root.Margin.Top + root.Margin.Bottom;
                var bmp = new RenderTargetBitmap((int)Math.Ceiling(w), (int)Math.Ceiling(h), 96, 96, PixelFormats.Pbgra32);
                var bg = new DrawingVisual();
                using (var dc = bg.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
                bmp.Render(bg);
                bmp.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(Path.Combine(folder, "crash_dialog.png"))) enc.Save(fs);
                return root.ActualHeight > 100;
            }
            finally
            {
                dlg.Close();
            }
        });
        step("release: warning log written", () =>
        {
            Log.Warn("Self-test warning " + Environment.ProcessId);
            return File.Exists(Log.FilePath) && File.ReadAllText(Log.FilePath).Contains("Self-test warning " + Environment.ProcessId);
        });
        step("release: recovery save reports success", () =>
        {
            using var r = new Recovery();
            return r.Save(Editor.Document, _page, null);
        });
        step("release: version info", () =>
        {
            var asm = typeof(MainWindow).Assembly;
            return Log.Version.StartsWith("1.") && Log.Version.Contains("built")
                   && asm.GetCustomAttribute<AssemblyProductAttribute>()?.Product == "OpenPage"
                   && asm.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company == "OpenPage"
                   && asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright?.Contains("OpenPage contributors") == true
                   && asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version == asm.GetName().Version?.ToString();
        });
        step("release: notices resource present", () =>
        {
            var text = ReadResourceText(NoticesResource);
            return text != null && text.Contains("DocumentFormat.OpenXml") && text.Contains("System.Drawing.Common")
                   && text.Contains("Permission is hereby granted") && ReadResourceText("OpenPage.LICENSE.txt")?.Contains("MIT License") == true;
        });
        step("release: settings and custom dictionary migrate once from the old data folder (old folder untouched)", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"openpage-migrate-{Environment.ProcessId}");
            try
            {
                var oldDir = Path.Combine(root, "old-data");
                var newDir = Path.Combine(root, "new-data");
                Directory.CreateDirectory(oldDir);
                Directory.CreateDirectory(newDir);
                File.WriteAllText(Path.Combine(oldDir, "settings.json"), "{\"UserName\":\"Migrated\"}");
                File.WriteAllText(Path.Combine(oldDir, "custom.dic"), "openpageword\r\n");
                File.WriteAllText(Path.Combine(oldDir, "other.txt"), "x");
                AppData.MigrateFrom(oldDir, newDir);
                var copied = File.ReadAllText(Path.Combine(newDir, "settings.json")).Contains("Migrated")
                             && File.ReadAllText(Path.Combine(newDir, "custom.dic")).Contains("openpageword")
                             && !File.Exists(Path.Combine(newDir, "other.txt"));
                // an existing file in the new folder is never overwritten; the old folder keeps everything
                File.WriteAllText(Path.Combine(newDir, "settings.json"), "{}");
                AppData.MigrateFrom(oldDir, newDir);
                AppData.MigrateFrom(Path.Combine(root, "missing"), newDir); // no old folder: nothing happens
                return copied && File.ReadAllText(Path.Combine(newDir, "settings.json")) == "{}"
                       && Directory.GetFiles(oldDir).Length == 3;
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        });
    }

    #endregion
}
