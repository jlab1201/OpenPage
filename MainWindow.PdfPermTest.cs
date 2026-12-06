using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.Pdf;
using OpenPage.Document.PdfEdit;
using OpenPage.Services;

namespace OpenPage;

/*
 * Self-test group "pdfperm" (OPENPAGE_SELFTEST_ONLY=pdfperm): a PDF's permission flags are never bypassed without the
 * verified owner password (viewing stays allowed).
 *  - Remove Password of a PDF with an open password AND restrictions, opened with the open password only, asks for the owner
 *    password (Cancel writes nothing); PdfEditWriter.BuildDocument / RemoveProtection refuse it too;
 *  - Edit as PDF of a file whose modify permission is denied opens view-only (PdfEditView.EditLocked, message bar action);
 *    the verified owner password unlocks editing, and Save then needs no second prompt;
 *  - Convert (in PDF mode, and File › Open with Convert) and PdfReader.Analyze need the owner password when copying is
 *    denied; Open with Convert falls back to view-only Edit as PDF when it isn't given;
 *  - Print / print preview (CreatePdfEditPaginator) need it when printing is denied;
 *  - the conversion leaves watermarks in a file whose modify permission is denied; "Leave out watermarks" is off by default,
 *    and PdfReader.Analyze (path) / Load / --convert never leave them out;
 *  - Remove Watermark saved without the password asks for the owner password of a restricted PDF opened with its open password;
 *  - copy denied: Copy / Cut in the Edit as PDF text editor are refused (PdfEditView.CopyLocked) until the owner password;
 *  - About shows the acceptable-use note and the policy link.
 * Test PDFs come from PasswordTestFiles (MainWindow.PasswordTest.cs); fixture pdf_user_password_restricted.pdf is the same kind.
 */
public partial class MainWindow
{
    partial void SelfTestPdfPerm(Action<string, Func<bool>> step, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        bool Until(Func<bool> condition, int timeoutMs = 20000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(15) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            return true;
        }
        bool AllText() => _pdfEdit != null && Until(() => Enumerable.Range(0, _pdfEdit.PageCount).All(p => _pdfEdit.HasText(p)));
        int Id(int page, string start) => _pdfEdit?.Text[page]?.Blocks.FirstOrDefault(b => b.Content.Text.StartsWith(start))?.Id ?? -1;
        static string PigText(byte[] bytes, string password)
        {
            var options = new UglyToad.PdfPig.ParsingOptions();
            if (password != null) options.Password = password;
            using var d = UglyToad.PdfPig.PdfDocument.Open(bytes, options);
            return new string(string.Concat(d.GetPages().Select(p => p.Text)).Where(c => !char.IsWhiteSpace(c)).ToArray());
        }
        static string Fixture(string name)
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", name))) return Path.Combine(d.FullName, "tests", "fixtures", name);
            return null;
        }
        const string User = PasswordTestFiles.Password, Owner = PasswordTestFiles.OwnerPassword;
        var restricted = F("perm_user_restricted.pdf"); // open password + print / modify / copy denied
        // opens a copy of a test PDF in Edit as PDF (the open password typed when it asks)
        bool OpenEdit(string source, string work, string password)
        {
            NewDocument(force: true);
            File.Copy(source, work, true);
            TestPdfOpenMode = PdfOpenMode.Edit;
            TestPdfPassword = password;
            TestOwnerPasswords.Clear();
            OpenFile(work);
            TestPdfPassword = null;
            return IsPdfEditMode && AllText();
        }

        var previousMode = TestPdfOpenMode;
        try
        {
            PasswordTestFiles.Generate(folder);
            PasswordTestFiles.Pdf(restricted, "Secret and restricted paragraph.", User, Owner, restrict: true);
        }
        catch (Exception ex) { step($"pdfperm: generate test files - {ex.GetType().Name}: {ex.Message}", () => false); return; }

        try
        {
            // ---- the writer refuses on its own ----
            step("pdfperm: BuildDocument / RemoveProtection refuse to drop restrictions with only the open password", () =>
            {
                var bytes = File.ReadAllBytes(restricted);
                bool refused1 = false, refused2 = false;
                try { PdfEditWriter.BuildDocument(bytes, User, Array.Empty<PdfPageEdits>(), out _, removePassword: true, ownerPassword: null); }
                catch (InvalidOperationException) { refused1 = true; }
                try { PdfEditWriter.RemoveProtection(bytes, User, out _); }
                catch (InvalidOperationException) { refused2 = true; }
                var plain = PdfEditWriter.BuildDocument(bytes, User, Array.Empty<PdfPageEdits>(), out _, removePassword: true, ownerPassword: Owner);
                return refused1 && refused2 && !PdfEditWriter.IsEncrypted(plain, null) && PigText(plain, null).Contains("Secretandrestricted");
            });

            // ---- Remove Password (the real bug) ----
            step("pdfperm: open password + restrictions - Remove Password asks for the owner password; Cancel writes nothing", () =>
            {
                if (!OpenEdit(restricted, F("perm_rp.pdf"), User)) return false;
                var output = F("perm_rp_out.pdf");
                if (File.Exists(output)) File.Delete(output);
                var prompts = OwnerPasswordPrompts;
                var ok = SavePdfEdits(output, copy: true, removePassword: true);
                return !ok && OwnerPasswordPrompts - prompts == 1 && !File.Exists(output) && _pdfEdit.Session.Password == User;
            });
            step("pdfperm: open password + restrictions - a wrong owner password asks again; the right one removes the protection", () =>
            {
                var output = F("perm_rp_out.pdf");
                TestOwnerPasswords.Enqueue(User); // the open password isn't the owner password
                TestOwnerPasswords.Enqueue(Owner);
                var prompts = OwnerPasswordPrompts;
                var ok = SavePdfEdits(output, copy: true, removePassword: true);
                TestOwnerPasswords.Clear();
                if (!ok || OwnerPasswordPrompts - prompts != 2 || !File.Exists(output)) return false;
                var bytes = File.ReadAllBytes(output);
                return !PdfEditWriter.IsEncrypted(bytes, null) && PigText(bytes, null).Contains("Secretandrestricted");
            });
            step("pdfperm: an open-password PDF without restrictions - Remove Password needs no owner password", () =>
            {
                if (!OpenEdit(F("pw_encrypted.pdf"), F("perm_rp_plain.pdf"), User)) return false;
                var output = F("perm_rp_plain_out.pdf");
                var prompts = OwnerPasswordPrompts;
                var ok = SavePdfEdits(output, copy: true, removePassword: true);
                return ok && OwnerPasswordPrompts == prompts && !PdfEditWriter.IsEncrypted(File.ReadAllBytes(output), null) && _pdfEdit.Session.CanModify;
            });

            // ---- view-only Edit as PDF ----
            step("pdfperm: modify denied - Edit as PDF opens view-only with the message bar action", () =>
            {
                if (!OpenEdit(restricted, F("perm_view.pdf"), User)) return false;
                var s = _pdfEdit.Session;
                var id = Id(0, "Secret");
                if (id < 0) return false;
                PdfView.BeginEdit(id);
                var noEdit = !PdfView.IsEditing;
                PdfView.Select(id);
                var noDelete = !PdfView.DeleteSelected() && !_pdfEdit.IsDeleted(id);
                var noObject = PdfView.InsertObject(0, PdfView.NewShapeStyle, "Shape") < 0;
                return !s.CanModify && !s.CanPrint && !s.CanExtract && PdfView.EditLocked && noEdit && noDelete && noObject
                       && PdfOwnerButtonShown && InfoText.Text.Contains("View only") && !_pdfEdit.IsDirty;
            });
            step("pdfperm: view-only - Cancel keeps it locked; the verified owner password enables editing", () =>
            {
                var prompts = OwnerPasswordPrompts;
                var cancelled = !UnlockPdfEditing() && PdfView.EditLocked && PdfOwnerButtonShown;
                TestOwnerPasswords.Enqueue("not-the-owner");
                TestOwnerPasswords.Enqueue(Owner);
                var ok = UnlockPdfEditing();
                TestOwnerPasswords.Clear();
                var id = Id(0, "Secret");
                PdfView.BeginEdit(id);
                var editing = PdfView.IsEditing;
                PdfView.EndEdit(commit: false);
                return cancelled && ok && OwnerPasswordPrompts - prompts == 3 && !PdfView.EditLocked && !PdfOwnerButtonShown
                       && _pdfEdit.Session.OwnerPassword == Owner && _pdfEdit.Session.CanModify && editing;
            });
            step("pdfperm: after unlocking, Save keeps the open password and the restrictions without asking again", () =>
            {
                var id = Id(0, "Secret");
                if (id < 0) return false;
                _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 6, "Edited") });
                var output = F("perm_view_saved.pdf");
                var prompts = OwnerPasswordPrompts;
                var ok = SavePdfEdits(output, copy: true);
                if (!ok || OwnerPasswordPrompts != prompts) return false;
                var bytes = File.ReadAllBytes(output);
                return PdfEditWriter.IsEncrypted(bytes, User) && PdfEditWriter.HasRestrictions(bytes, User)
                       && PdfEditWriter.VerifyOwnerPassword(bytes, Owner) && !PdfEditWriter.VerifyOwnerPassword(bytes, User)
                       && PigText(bytes, User).Contains("Editedandrestricted");
            });

            // ---- print ----
            step("pdfperm: print denied - print / preview asks for the owner password; Cancel prints nothing", () =>
            {
                if (!OpenEdit(restricted, F("perm_print.pdf"), User)) return false;
                var prompts = OwnerPasswordPrompts;
                bool refused = false;
                try { CreatePdfEditPaginator(); }
                catch (PdfPermissionException) { refused = true; }
                return refused && OwnerPasswordPrompts - prompts == 1 && !_pdfEdit.Session.CanPrint;
            });
            step("pdfperm: print denied - with the owner password the pages are printed (and editing unlocks)", () =>
            {
                TestOwnerPasswords.Enqueue(Owner);
                var prompts = OwnerPasswordPrompts;
                var paginator = CreatePdfEditPaginator();
                TestOwnerPasswords.Clear();
                paginator.ComputePageCount();
                var pages = paginator.PageCount;
                (paginator as IDisposable)?.Dispose();
                // a second print doesn't ask again
                var again = CreatePdfEditPaginator();
                (again as IDisposable)?.Dispose();
                return pages == 1 && OwnerPasswordPrompts - prompts == 1 && _pdfEdit.Session.CanPrint && !PdfView.EditLocked;
            });

            // ---- convert ----
            step("pdfperm: copy denied - Convert in PDF mode asks for the owner password; Cancel doesn't convert", () =>
            {
                if (!OpenEdit(restricted, F("perm_conv.pdf"), User)) return false;
                var prompts = OwnerPasswordPrompts;
                var ok = ConvertPdfModeToWord();
                return !ok && IsPdfEditMode && OwnerPasswordPrompts - prompts == 1;
            });
            step("pdfperm: copy denied - Convert with the owner password converts", () =>
            {
                TestOwnerPasswords.Enqueue(Owner);
                var ok = ConvertPdfModeToWord();
                TestOwnerPasswords.Clear();
                var text = new System.Windows.Documents.TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd).Text;
                var result = ok && !IsPdfEditMode && text.Contains("Secret and restricted");
                NewDocument(force: true);
                return result;
            });
            step("pdfperm: copy denied - Save As .txt from PDF mode without the owner password writes nothing", () =>
            {
                if (!OpenEdit(restricted, F("perm_saveas.pdf"), User)) return false;
                var output = F("perm_saveas.txt");
                if (File.Exists(output)) File.Delete(output);
                var ok = SaveFromPdfMode(output);
                return !ok && !File.Exists(output) && IsPdfEditMode;
            });
            step("pdfperm: File › Open with Convert of a copy-denied PDF, owner password cancelled: opened view-only as PDF instead", () =>
            {
                NewDocument(force: true);
                var work = F("perm_open_conv.pdf");
                File.Copy(F("pw_permissions.pdf"), work, true);
                TestPdfOpenMode = PdfOpenMode.Convert;
                TestOwnerPasswords.Clear();
                var prompts = OwnerPasswordPrompts;
                OpenFile(work);
                return IsPdfEditMode && OwnerPasswordPrompts - prompts == 1 && PdfView.EditLocked && _pdfEdit.Session.IsPermissionsOnly;
            });
            step("pdfperm: File › Open with Convert and the owner password converts (open password asked first)", () =>
            {
                NewDocument(force: true);
                var work = F("perm_open_conv2.pdf");
                File.Copy(restricted, work, true);
                TestPdfOpenMode = PdfOpenMode.Convert;
                TestPdfPassword = User;
                TestOwnerPasswords.Enqueue(Owner);
                OpenFile(work);
                TestPdfPassword = null;
                TestOwnerPasswords.Clear();
                var text = new System.Windows.Documents.TextRange(Editor.Document.ContentStart, Editor.Document.ContentEnd).Text;
                var ok = !IsPdfEditMode && IsFromPdf && text.Contains("Secret and restricted");
                var detail = $"edit={IsPdfEditMode} fromPdf={IsFromPdf} pwPrompts={PdfPasswordPrompts} text={text.Trim()[..Math.Min(60, text.Trim().Length)]} msg={MessageStatus.Text}";
                NewDocument(force: true);
                return ok ? true : throw new Exception(detail);
            });
            step("pdfperm: PdfReader.Analyze refuses a copy-denied PDF without the owner password (also --convert / Load)", () =>
            {
                var bytes = File.ReadAllBytes(restricted);
                bool refused = false, refusedLoad = false;
                try { PdfReader.Analyze(bytes, User, null, removeWatermarks: false); } catch (PdfPermissionException) { refused = true; }
                try { PdfReader.Load(restricted, User); } catch (PdfPermissionException) { refusedLoad = true; }
                var model = PdfReader.Analyze(bytes, User, null, removeWatermarks: false, ownerPassword: Owner);
                var asOwner = PdfReader.Analyze(File.ReadAllBytes(F("pw_permissions.pdf")), Owner, null, removeWatermarks: false); // opened with the owner password
                var plain = PdfReader.Analyze(File.ReadAllBytes(F("pw_encrypted.pdf")), User, null, removeWatermarks: false); // no restrictions
                return refused && refusedLoad && model.Pages == 1 && asOwner.Pages == 1 && plain.Pages == 1;
            });

            // ---- watermarks ----
            step("pdfperm: \"Leave out watermarks\" is off by default", () => !new AppSettings().PdfConvertRemoveWatermarks);
            step("pdfperm: modify denied (copy allowed) - the conversion keeps the watermarks unless the owner password is given", () =>
            {
                string fixture = null;
                for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && fixture == null; d = d.Parent)
                    if (File.Exists(Path.Combine(d.FullName, "tests", "fixtures", "pdf_watermark_diagonal.pdf"))) fixture = Path.Combine(d.FullName, "tests", "fixtures", "pdf_watermark_diagonal.pdf");
                if (fixture == null) return false;
                var work = F("perm_wm.pdf");
                using (var src = PdfSharp.Pdf.IO.PdfReader.Open(fixture, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify))
                {
                    src.SecuritySettings.OwnerPassword = Owner;
                    src.SecuritySettings.PermitModifyDocument = false;
                    src.Save(work);
                }
                var bytes = File.ReadAllBytes(work);
                var kept = PdfReader.Analyze(bytes, null, null, removeWatermarks: true);
                var removed = PdfReader.Analyze(bytes, null, null, removeWatermarks: true, ownerPassword: Owner);
                var plain = PdfReader.Analyze(File.ReadAllBytes(fixture), null, null, removeWatermarks: true);
                return PdfEditWriter.GetPermissions(bytes, null) is { Modify: false, Extract: true }
                       && kept.WatermarksLeftOut.Count == 0 && removed.WatermarksLeftOut.Count > 0 && plain.WatermarksLeftOut.Count > 0;
            });
            step("pdfperm: PdfReader.Analyze (path) / Load / --convert never leave out watermarks by default", () =>
            {
                var fixture = Fixture("pdf_watermark_diagonal.pdf");
                if (fixture == null) return false;
                var model = PdfReader.Analyze(fixture, null);
                var loaded = PdfReader.Load(fixture); // FileFormats.Load / --convert
                var asked = PdfReader.Analyze(fixture, null, null, removeWatermarks: true);
                return model.WatermarksLeftOut.Count == 0 && asked.WatermarksLeftOut.Count > 0 && loaded.Doc != null;
            });
            step("pdfperm: About shows the acceptable-use note and policy link, and a neutral trademark notice", () =>
            {
                ShowBackstagePage("About");
                Until(() => _backstage != null && FindVisuals<System.Windows.Controls.TextBlock>(_backstage).Any(t => t.Text == "Acceptable Use policy"), 3000);
                var texts = FindVisuals<System.Windows.Controls.TextBlock>(_backstage).Select(t => t.Text ?? "").ToList();
                CloseBackstage();
                bool note = texts.Any(t => t.Contains("only on documents you own or have permission to change") && t.Contains("never cracks or bypasses passwords")),
                     link = texts.Any(t => t.Contains("Acceptable Use policy")), neutral = texts.Any(t => t.Contains("not affiliated with")),
                     noMark = !texts.Any(t => t.Contains("Microsoft Word") || t.Contains("Microsoft Office") || t.Contains("Microsoft Corporation")); // (the Windows row shows the OS's own name)
                return note && link && neutral && noMark && SafeLinks.IsAllowed(new Uri(AcceptableUseUrl))
                    ? true : throw new Exception($"note={note} link={link} neutral={neutral} noMark={noMark} texts={texts.Count}");
            });

            // ---- Remove Watermark saved without the password ----
            var wmRestricted = F("perm_wm_user.pdf"); // a watermarked PDF: open password + changes denied (copy allowed)
            byte[] wmBytes = null;
            WatermarkScan wmScan = null;
            step("pdfperm: Remove Watermark without the password, open password + restrictions: asks for the owner password; Cancel removes nothing", () =>
            {
                var fixture = Fixture("pdf_watermark_diagonal.pdf");
                if (fixture == null) return false;
                using (var src = PdfSharp.Pdf.IO.PdfReader.Open(fixture, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify))
                {
                    src.SecuritySettings.UserPassword = User;
                    src.SecuritySettings.OwnerPassword = Owner;
                    src.SecuritySettings.PermitModifyDocument = false;
                    src.Save(wmRestricted);
                }
                if (!OpenEdit(wmRestricted, F("perm_wm_rp.pdf"), User)) return false;
                wmBytes = File.ReadAllBytes(F("perm_wm_rp.pdf"));
                wmScan = PdfWatermarks.Detect(wmBytes, User);
                if (wmScan.Recommended.Count() == 0) return false;
                var output = F("perm_wm_rp_out.pdf");
                if (File.Exists(output)) File.Delete(output);
                var prompts = OwnerPasswordPrompts;
                var ok = RemovePdfWatermarks(wmBytes, wmScan, wmScan.Recommended.ToList(), null, output, removePassword: true);
                return !ok && OwnerPasswordPrompts - prompts == 1 && !File.Exists(output) && IsPdfEditMode && _pdfEdit.Session.Password == User;
            });
            step("pdfperm: Remove Watermark without the password - the owner password removes the watermark and the protection", () =>
            {
                if (wmScan == null) return false;
                var output = F("perm_wm_rp_out.pdf");
                TestOwnerPasswords.Enqueue(Owner);
                var prompts = OwnerPasswordPrompts;
                var ok = RemovePdfWatermarks(wmBytes, wmScan, wmScan.Recommended.ToList(), null, output, removePassword: true);
                TestOwnerPasswords.Clear();
                return ok && OwnerPasswordPrompts - prompts == 1 && File.Exists(output) && !PdfEditWriter.IsEncrypted(File.ReadAllBytes(output), null);
            });

            // ---- copying text out of Edit as PDF ----
            step("pdfperm: copy denied (changes allowed) - the text editor refuses Copy and Cut; the owner password allows them", () =>
            {
                var source = F("perm_nocopy_src.pdf");
                PasswordTestFiles.Pdf(source, "Copy denied paragraph.", null, null, restrict: false);
                var nocopy = F("perm_nocopy.pdf");
                using (var src = PdfSharp.Pdf.IO.PdfReader.Open(source, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify))
                {
                    src.SecuritySettings.OwnerPassword = Owner;
                    src.SecuritySettings.PermitExtractContent = false;
                    src.Save(nocopy);
                }
                if (!OpenEdit(nocopy, F("perm_nocopy_work.pdf"), null)) return false;
                var s = _pdfEdit.Session;
                var id = Id(0, "Copy");
                if (id < 0 || PdfView.EditLocked || !PdfView.CopyLocked || s.CanExtract || !s.CanModify) return false;
                PdfView.BeginEdit(id);
                if (!PdfView.IsEditing) return false;
                var editor = PdfView.Editor;
                editor.SelectAll();
                var refusals = PdfView.CopyRefusals;
                System.Windows.Input.ApplicationCommands.Copy.Execute(null, editor);
                System.Windows.Input.ApplicationCommands.Cut.Execute(null, editor);
                var textAfter = new System.Windows.Documents.TextRange(editor.Document.ContentStart, editor.Document.ContentEnd).Text;
                var blocked = PdfView.CopyRefusals - refusals == 2 && textAfter.Contains("Copy denied");
                PdfView.EndEdit(commit: false);
                var granted = WaitWithFrame(s.GrantOwnerAccessAsync(Owner), "Checking the password...");
                ApplyPdfPermissionLock();
                var unlocked = granted && !PdfView.CopyLocked && s.CanExtract; // (not copied for real: the user's clipboard stays untouched)
                return blocked && unlocked;
            });
        }
        finally
        {
            TestPdfOpenMode = previousMode;
            TestPdfPassword = null;
            TestOwnerPasswords.Clear();
            NewDocument(force: true);
        }
    }
}
