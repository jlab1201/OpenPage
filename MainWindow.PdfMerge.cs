using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OpenPage.Dialogs;
using OpenPage.Document.Pdf;
using OpenPage.Document.PdfEdit;

namespace OpenPage;

/*
 * Merge PDFs. Entry points: PDF tab › Merge › Merge PDFs (while a PDF is open for editing) and File › Export › Merge PDFs
 * (always). The open PDF, when there is one, is the first file of the list (with its unsaved edits, if it has any).
 * Flow: Dialogs/PdfMergeDialog.cs (files, order, page ranges, passwords) -> Save As ("Merged.pdf" in the first file's
 * folder; an input file is never overwritten) -> the merge runs on a worker thread (Document/PdfEdit/PdfMerger.cs) while
 * the window shows the busy cursor and "Merging... page x of y" -> offer to open the result.
 * Self-test: MainWindow.PdfMergeTest.cs (group pdfedit).
 */
public partial class MainWindow
{
    /// <summary>The last message shown by a merge (success or the error), for the self-test.</summary>
    public string LastMergeMessage { get; private set; }

    private void PdfMerge_Click(object sender, RoutedEventArgs e) => MergePdfsInteractive();

    private void MergePdfsInteractive()
    {
        var initial = new List<PdfMergeEntry>();
        if (_pdfEdit != null && !string.IsNullOrEmpty(_path) && IsPdf(_path))
        {
            byte[] bytes = null;
            var note = "The open PDF";
            if (_dirty)
            {
                try { bytes = BuildEditedPdf().Bytes; note = "The open PDF, with your unsaved edits"; }
                catch (Exception) { note = "The open PDF as last saved (unsaved edits not included)"; }
            }
            initial.Add(new PdfMergeEntry { Path = _path, Bytes = bytes, Password = _pdfEdit.Session.Password, PageCount = _pdfEdit.PageCount, Note = note });
        }
        var dlg = new PdfMergeDialog(initial) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var inputs = dlg.Inputs;

        string target;
        while (true)
        {
            var save = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save the merged PDF",
                Filter = "PDF (*.pdf)|*.pdf",
                DefaultExt = ".pdf",
                FileName = "Merged.pdf",
                OverwritePrompt = true,
                AddExtension = true,
            };
            var first = inputs.FirstOrDefault(i => !string.IsNullOrEmpty(i.Path))?.Path;
            if (first != null && Directory.Exists(Path.GetDirectoryName(first))) save.InitialDirectory = Path.GetDirectoryName(first);
            if (save.ShowDialog(this) != true) return;
            if (MergeOverwritesInput(inputs, save.FileName))
            {
                MessageBox.Show(this, "That would replace one of the files being merged. Choose another name for the merged PDF.", "Merge PDFs", MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }
            target = save.FileName;
            break;
        }
        if (!MergePdfsTo(inputs, target)) return;

        if (MessageBox.Show(this, LastMergeMessage + "\n\nOpen the merged PDF now?", "Merge PDFs", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes)
            OpenMergedPdf(target);
    }

    private void OpenMergedPdf(string path)
    {
        if (ConfirmDiscard()) OpenFile(path);
    }

    private static bool MergeOverwritesInput(IReadOnlyList<PdfMergeInput> inputs, string target)
    {
        var full = Path.GetFullPath(target);
        return inputs.Any(i => !string.IsNullOrEmpty(i.Path) && string.Equals(Path.GetFullPath(i.Path), full, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Merges the inputs into the PDF at path on a worker thread (busy cursor and progress meanwhile). The sources are
    /// never changed and path may not be one of them. False when it failed (LastMergeMessage says why; a message box shows
    /// it unless in test mode); true after saving (LastMergeMessage = "Merged N pages from M files into name.pdf.").</summary>
    public bool MergePdfsTo(IReadOnlyList<PdfMergeInput> inputs, string path)
    {
        if (MergeOverwritesInput(inputs, path))
        {
            ShowMergeMessage("The merged PDF can't replace one of the files being merged. Choose another name.", MessageBoxImage.Warning);
            return false;
        }
        var name = Path.GetFileName(path);
        // Like Save and Remove Watermark: the merged file is unencrypted, so a restricted input's permissions would be dropped.
        // Each such file needs its verified owner password, else nothing is merged (PdfMerger.Merge refuses it as well).
        var restricted = new List<string>();
        var checkedInputs = new List<PdfMergeInput>();
        foreach (var input in inputs)
        {
            var copy = new PdfMergeInput { Path = input.Path, Bytes = input.Bytes, Password = input.Password, OwnerPassword = input.OwnerPassword, Pages = input.Pages };
            checkedInputs.Add(copy);
            bool needs;
            try { needs = WaitWithFrame(Task.Run(() => PdfMerger.NeedsOwnerPassword(copy) && !PdfMerger.VerifyOwnerPassword(copy, copy.OwnerPassword)), "Checking the PDFs' permissions..."); }
            catch (Exception) { needs = false; } // unreadable / needs its open password: the merge below reports it
            if (!needs) continue;
            var file = copy.Path != null ? Path.GetFileName(copy.Path) : "PDF";
            if (!AskVerifiedOwnerPassword(file,
                    $"\"{file}\" has a permissions password that restricts printing, copying or changes. The merged PDF can't keep " +
                    "these restrictions, so merging it needs its owner password (Cancel doesn't merge):",
                    "Merge", typed => Task.Run(() => PdfMerger.VerifyOwnerPassword(copy, typed)), out var owner))
            {
                ShowMergeMessage($"The PDFs weren't merged: \"{file}\" has permission restrictions, and merging it needs its owner password.", MessageBoxImage.Information);
                return false;
            }
            copy.OwnerPassword = owner;
            restricted.Add(file);
        }
        inputs = checkedInputs;
        int pagesWritten = 0;
        try
        {
            // inputs are checked against the PDF limits (PdfMerger.Open); copying their pages recurses over nested objects, so the
            // whole merge runs on a large-stack thread (PdfLimits.RunWithLargeStack)
            WaitWithFrame(Task.Run(() => PdfLimits.RunWithLargeStack(() =>
            {
                var bytes = PdfMerger.Merge(inputs, (done, total) =>
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (_pdfBusy) MessageStatus.Text = $"Merging {name}: page {done} of {total}..."; }));
                PdfEditWriter.SaveAtomically(bytes, path);
                using var check = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(bytes), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
                pagesWritten = check.PageCount;
                return true;
            })), "Merging PDFs...");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(path) && new FileInfo(path).Length == 0) File.Delete(path); } catch (Exception) { }
            var detail = ex is InvalidDataException or IOException or UnauthorizedAccessException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
            ShowMergeMessage("The PDFs couldn't be merged.\n\n" + detail, MessageBoxImage.Warning);
            return false;
        }
        LastMergeMessage = $"Merged {pagesWritten} page{(pagesWritten == 1 ? "" : "s")} from {inputs.Count} file{(inputs.Count == 1 ? "" : "s")} into {name}.";
        // only reached with the owner password of every restricted file: say that the result is unrestricted
        if (restricted.Count > 0)
            LastMergeMessage += $" The merged PDF doesn't carry the permission restrictions of {string.Join(", ", restricted.Select(r => $"\"{r}\""))}.";
        Flash(LastMergeMessage);
        return true;
    }

    private void ShowMergeMessage(string message, MessageBoxImage icon)
    {
        LastMergeMessage = message;
        if (!App.TestMode) MessageBox.Show(this, message, "Merge PDFs", MessageBoxButton.OK, icon);
    }
}
