using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DocumentFormat.OpenXml.Packaging;
using PdfSharp.Drawing;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Document.OfficeCrypto;
using OpenPage.Document.PdfEdit;
using OpenPage.Services;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace OpenPage;

/*
 * Self-test group "password" (OPENPAGE_SELFTEST_ONLY=password): saving without a password (MainWindow.Password.cs).
 *  - PDF: an encrypted PDF (open password) saved as a copy / in place without the password, with and without edits; a
 *    normal save keeps the password; a permissions-only PDF refuses a wrong owner password and strips with the right one;
 *    PdfEditWriter.RemoveProtection (the Watermark Remover's save);
 *  - .docx: encrypted fixtures are made here with a test-only encryptor that follows the same public specification
 *    ([MS-OFFCRYPTO] Agile with AES-256 / SHA-512 and AES-128 / SHA-1, Standard AES-128) inside a compound file written
 *    by a test-only [MS-CFB] writer (version 3 and 4 sectors, mini stream for the small EncryptionInfo); open with the
 *    password, wrong password asks again, Cancel opens nothing, saving writes a plain .docx;
 *  - editing restrictions (w:documentProtection) are kept on a normal save and removed with "Remove password";
 *  - File › Info shows Remove Password, which opens Save As with "(no password)" and the box ticked.
 */
public partial class MainWindow
{
    partial void SelfTestPassword(Action<string, Func<bool>> step, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var log = new StringBuilder();
        void Log(string s) { log.AppendLine(s); try { File.WriteAllText(F("password.txt"), log.ToString()); } catch (Exception) { } }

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
        static string Norm(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        static bool PigEncrypted(string path)
        {
            try { using var d = UglyToad.PdfPig.PdfDocument.Open(path); return d.IsEncrypted; }
            catch (Exception) { return true; } // needs a password
        }
        static string PigText(string path, string password = null)
        {
            var options = new UglyToad.PdfPig.ParsingOptions();
            if (password != null) options.Password = password;
            using var d = UglyToad.PdfPig.PdfDocument.Open(path, options);
            return Norm(string.Concat(d.GetPages().Select(p => p.Text)));
        }
        string DocText() => DocHelpers.PlainText(Editor.Document);
        bool VisualHasText(DependencyObject root, string text)
        {
            if (root is TextBlock tb && tb.Text == text) return true;
            if (root is ContentControl { Content: string s } && s == text) return true;
            int n = root is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetChildrenCount(root) : 0;
            for (int i = 0; i < n; i++) if (VisualHasText(VisualTreeHelper.GetChild(root, i), text)) return true;
            return false;
        }

        try { PasswordTestFiles.Generate(folder); }
        catch (Exception ex) { step($"password: generate test files - {ex.GetType().Name}: {ex.Message}", () => false); return; }
        step("password: test files generated", () => new[] { "pw_encrypted.pdf", "pw_permissions.pdf", "pw_plain.docx", "pw_restricted.docx" }
            .All(n => File.Exists(F(n)) && new FileInfo(F(n)).Length > 500));

        var previousMode = TestPdfOpenMode;
        TestPdfOpenMode = PdfOpenMode.Edit;

        // ---- PDF with an open password ----
        step("password: encrypted PDF - File › Info shows Remove Password; it opens Save As with \"(no password)\" and the box ticked", () =>
        {
            var work = F("pw_enc_work.pdf");
            File.Copy(F("pw_encrypted.pdf"), work, true);
            TestPdfPassword = PasswordTestFiles.Password;
            OpenFile(work);
            TestPdfPassword = null;
            if (!IsPdfEditMode || !IsPasswordProtected || _pdfEdit.Session.IsPermissionsOnly) return false;
            ShowBackstagePage("Info");
            UpdateLayout();
            var info = BackstagePage == "Info" && VisualHasText(_backstage, "Remove Password") && VisualHasText(_backstage, "Protected with a password");
            StartRemovePassword();
            UpdateLayout();
            var box = _saveAsRemovePassword;
            var name = FindVisual<TextBox>(_backstage, t => System.Windows.Automation.AutomationProperties.GetName(t) == "File name")?.Text;
            var ok = info && BackstagePage == "SaveAs" && box != null && box.IsChecked == true && box.IsEnabled && SaveAsRemovesPassword
                     && name == "pw_enc_work (no password)";
            Log($"info={info} page={BackstagePage} box={box?.IsChecked} name={name}");
            CloseBackstage();
            return ok;
        });
        step("password: encrypted PDF - Save As with \"Remove password\" writes a copy that opens without a password, same text", () =>
        {
            var output = F("pw_enc_nopassword.pdf");
            File.Delete(output);
            var before = PigText(F("pw_enc_work.pdf"), PasswordTestFiles.Password);
            var ok = SaveTo(output, removePassword: true);
            var text = PigText(output);
            Log($"no-password copy: ok={ok} encrypted={PigEncrypted(output)} text={text}");
            return ok && File.Exists(output) && !PigEncrypted(output) && text == before && text.Contains("Secretparagraphtoedit")
                   && PigEncrypted(F("pw_enc_work.pdf")) && IsPasswordProtected; // the open file keeps its password
        });
        step("password: encrypted PDF - a normal Save As keeps the password", () =>
        {
            var output = F("pw_enc_keep.pdf");
            File.Delete(output);
            var ok = SaveTo(output);
            return ok && PigEncrypted(output) && PigText(output, PasswordTestFiles.Password).Contains("Secretparagraphtoedit");
        });
        step("password: encrypted PDF - edit, then save in place without the password (reloads unprotected)", () =>
        {
            if (!AllText()) return false;
            var id = Id(0, "Secret paragraph");
            if (id < 0) return false;
            _pdfEdit.Apply("Typing", _pdfEdit.Edit(id) with { Content = _pdfEdit.Content(id).Replace(0, 6, "Edited") });
            var work = F("pw_enc_work.pdf");
            var ok = SavePdfEdits(work, copy: false, removePassword: true);
            var text = PigText(work);
            Log($"in place: ok={ok} encrypted={PigEncrypted(work)} text={text} warning={LastPdfSaveWarning ?? "none"}");
            bool winOk;
            try { using var w = WinPdfDocument.Load(File.ReadAllBytes(work)); winOk = w.PageCount == 1; } catch (Exception) { winOk = false; }
            var result = ok && !PigEncrypted(work) && text.Contains("Editedparagraph") && !text.Contains("Secretparagraph") && winOk
                         && IsPdfEditMode && _pdfEdit.Session.Password == null && !IsPasswordProtected && !_dirty;
            NewDocument(force: true);
            return result;
        });
        step("password: PdfEditWriter.RemoveProtection (Watermark Remover save) strips the password, keeps the text", () =>
        {
            var bytes = File.ReadAllBytes(F("pw_encrypted.pdf"));
            var plain = PdfEditWriter.RemoveProtection(bytes, PasswordTestFiles.Password, out _);
            var output = F("pw_enc_removeprotection.pdf");
            File.WriteAllBytes(output, plain);
            var unencrypted = File.ReadAllBytes(F("pw_plain_ref.pdf"));
            return !PigEncrypted(output) && PigText(output).Contains("Secretparagraphtoedit")
                   && PdfEditWriter.IsEncrypted(bytes, PasswordTestFiles.Password) && !PdfEditWriter.IsEncrypted(plain, null)
                   && ReferenceEquals(PdfEditWriter.RemoveProtection(unencrypted, null, out _), unencrypted);
        });

        // ---- permissions-only PDF ----
        step("password: permissions-only PDF opens without a prompt and is reported as restricted", () =>
        {
            var work = F("pw_perm_work.pdf");
            File.Copy(F("pw_permissions.pdf"), work, true);
            var prompts = PdfPasswordPrompts;
            OpenFile(work);
            return IsPdfEditMode && PdfPasswordPrompts == prompts && _pdfEdit.Session.IsEncrypted && _pdfEdit.Session.IsPermissionsOnly && IsPasswordProtected
                   && ProtectionDescription().Contains("owner password");
        });
        step("password: permissions-only PDF - a wrong owner password is refused (asked again, Cancel saves nothing)", () =>
        {
            var output = F("pw_perm_nopassword.pdf");
            File.Delete(output);
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue("not-the-owner");
            var prompts = OwnerPasswordPrompts;
            var ok = SaveTo(output, removePassword: true);
            var asked = OwnerPasswordPrompts - prompts;
            Log($"wrong owner: ok={ok} asked={asked} exists={File.Exists(output)}");
            return !ok && asked == 2 && !File.Exists(output) && !PdfEditWriter.VerifyOwnerPassword(File.ReadAllBytes(F("pw_permissions.pdf")), "not-the-owner");
        });
        step("password: permissions-only PDF - the right owner password strips the restrictions", () =>
        {
            var output = F("pw_perm_nopassword.pdf");
            TestOwnerPasswords.Clear();
            TestOwnerPasswords.Enqueue("wrong");
            TestOwnerPasswords.Enqueue(PasswordTestFiles.OwnerPassword);
            var prompts = OwnerPasswordPrompts;
            var ok = SaveTo(output, removePassword: true);
            var asked = OwnerPasswordPrompts - prompts;
            var stillRestricted = PdfEditWriter.IsEncrypted(File.ReadAllBytes(F("pw_perm_work.pdf")), null);
            Log($"right owner: ok={ok} asked={asked} encrypted={PigEncrypted(output)} warning={LastPdfSaveWarning ?? "none"}");
            var result = ok && asked == 2 && File.Exists(output) && !PigEncrypted(output) && !PdfEditWriter.IsEncrypted(File.ReadAllBytes(output), null)
                         && PigText(output).Contains("Restrictedbutreadable") && stillRestricted && LastPdfSaveWarning == null;
            NewDocument(force: true);
            TestOwnerPasswords.Clear();
            return result;
        });
        TestPdfOpenMode = previousMode;

        // ---- encrypted .docx ----
        var plainDocx = File.ReadAllBytes(F("pw_plain.docx"));
        var fixtures = new (string Name, Func<byte[], string, byte[]> Encrypt)[]
        {
            ("agile_aes256_sha512", (p, pw) => PasswordTestFiles.CompoundFile(PasswordTestFiles.EncryptAgile(p, pw, "SHA512", 256), 9)),
            ("agile_aes128_sha1", (p, pw) => PasswordTestFiles.CompoundFile(PasswordTestFiles.EncryptAgile(p, pw, "SHA1", 128), 12)),
            ("standard_aes128", (p, pw) => PasswordTestFiles.CompoundFile(PasswordTestFiles.EncryptStandard(p, pw), 12)),
        };
        foreach (var (name, encrypt) in fixtures)
        {
            var path = F($"pw_{name}.docx");
            step($"password: encrypted .docx ({name}) decrypts to the original package; wrong password is detected", () =>
            {
                File.WriteAllBytes(path, encrypt(plainDocx, PasswordTestFiles.Password));
                var bytes = File.ReadAllBytes(path);
                var cf = new CompoundFile(bytes);
                var same = OoxmlDecryptor.Decrypt(cf, PasswordTestFiles.Password).AsSpan().SequenceEqual(plainDocx);
                bool wrong;
                try { OoxmlDecryptor.Decrypt(cf, "wrong"); wrong = false; } catch (DocumentPasswordException ex) { wrong = ex.WrongPassword; }
                bool missing;
                try { OoxmlDecryptor.Decrypt(cf, null); missing = false; } catch (DocumentPasswordException ex) { missing = !ex.WrongPassword; }
                Log($"{name}: {bytes.Length} bytes, streams {string.Join(",", cf.RootNames)}, same={same} wrong={wrong} missing={missing}");
                return CompoundFile.IsCompoundFile(bytes) && OoxmlDecryptor.IsEncryptedPackage(cf) && same && wrong && missing;
            });
        }
        step("password: encrypted .docx opens with its password; the message bar says saving removes it", () =>
        {
            TestDocumentPasswords.Clear();
            TestDocumentPasswords.Enqueue(PasswordTestFiles.Password);
            var prompts = DocumentPasswordPrompts;
            OpenFile(F("pw_agile_aes256_sha512.docx"));
            return DocumentPasswordPrompts == prompts + 1 && DocText().Contains(PasswordTestFiles.DocxText) && OpenedWithPassword && IsPasswordProtected
                   && InfoBar.Visibility == Visibility.Visible && InfoText.Text.Contains("Saving will remove the password") && !_dirty;
        });
        step("password: encrypted .docx - AutoRecover writes no copy and removes an existing one", () =>
        {
            var ownRecovery = _recovery == null; // test mode has no recovery file of its own
            _recovery ??= new Recovery();
            _recovery.Save(Editor.Document, _page, _path, _sourcePackage, _sections, _review); // a copy that must be dropped
            var existed = _recovery.HasCopy;
            _dirty = true;
            _changedSinceAutosave = true;
            Autosave();
            var none = !_recovery.HasCopy;
            _changedSinceAutosave = true;
            Autosave();
            var stillNone = !_recovery.HasCopy;
            _dirty = false;
            _changedSinceAutosave = false;
            if (ownRecovery) { _recovery.Dispose(); _recovery = null; }
            return existed && none && stillNone;
        });
        step("password: encrypted .docx - File › Info has Remove Password; Save As ticks \"Remove password\" (always on)", () =>
        {
            ShowBackstagePage("Info");
            UpdateLayout();
            var info = VisualHasText(_backstage, "Remove Password");
            ShowBackstagePage("SaveAs");
            UpdateLayout();
            var box = _saveAsRemovePassword;
            var ok = info && box != null && box.IsChecked == true && !box.IsEnabled;
            CloseBackstage();
            return ok;
        });
        step("password: encrypted .docx saved as a plain .docx that opens without a password", () =>
        {
            var output = F("pw_docx_saved.docx");
            File.Delete(output);
            var ok = SaveTo(output);
            var bytes = File.ReadAllBytes(output);
            var back = DocxReader.Load(output, null, out var enc);
            var text = DocHelpers.PlainText(back.Doc);
            return ok && bytes[0] == (byte)'P' && bytes[1] == (byte)'K' && !enc && text.Contains(PasswordTestFiles.DocxText) && !OpenedWithPassword
                   && !IsPasswordProtected && InfoBar.Visibility != Visibility.Visible;
        });
        step("password: encrypted .docx - a wrong password asks again; the right one opens it", () =>
        {
            NewDocument(force: true);
            TestDocumentPasswords.Clear();
            TestDocumentPasswords.Enqueue("not-it");
            TestDocumentPasswords.Enqueue(PasswordTestFiles.Password);
            var prompts = DocumentPasswordPrompts;
            OpenFile(F("pw_agile_aes128_sha1.docx"));
            return DocumentPasswordPrompts == prompts + 2 && DocText().Contains(PasswordTestFiles.DocxText) && OpenedWithPassword;
        });
        step("password: encrypted .docx - Cancel after a wrong password opens nothing", () =>
        {
            NewDocument(force: true);
            TestDocumentPasswords.Clear();
            TestDocumentPasswords.Enqueue("not-it");
            var prompts = DocumentPasswordPrompts;
            OpenFile(F("pw_standard_aes128.docx"));
            return DocumentPasswordPrompts == prompts + 2 && !DocText().Contains(PasswordTestFiles.DocxText) && _path == null && !OpenedWithPassword;
        });
        step("password: Standard-encrypted .docx opens with its password", () =>
        {
            TestDocumentPasswords.Clear();
            TestDocumentPasswords.Enqueue(PasswordTestFiles.Password);
            OpenFile(F("pw_standard_aes128.docx"));
            var ok = DocText().Contains(PasswordTestFiles.DocxText) && OpenedWithPassword && SaveTo(F("pw_standard_saved.docx"));
            return ok && !CompoundFile.IsCompoundFile(File.ReadAllBytes(F("pw_standard_saved.docx")));
        });
        step("password: a damaged encrypted .docx reports an error instead of hanging", () =>
        {
            var bytes = File.ReadAllBytes(F("pw_agile_aes256_sha512.docx"));
            var cut = bytes.AsSpan(0, bytes.Length / 2).ToArray();
            try { OoxmlDecryptor.Decrypt(new CompoundFile(cut), PasswordTestFiles.Password); return false; }
            catch (Exception ex) when (ex is InvalidDataException) { return true; }
        });
        TestDocumentPasswords.Clear();

        // ---- editing restrictions ----
        step("password: editing restrictions are detected, kept on a normal save and removed with \"Remove password\"", () =>
        {
            NewDocument(force: true);
            OpenFile(F("pw_restricted.docx"));
            if (!IsEditRestricted || !IsPasswordProtected || OpenedWithPassword) return false;
            var kept = F("pw_restricted_kept.docx");
            var removed = F("pw_restricted_removed.docx");
            var ok1 = SaveTo(kept);
            var keptHas = DocxProtection.HasRestrictions(File.ReadAllBytes(kept)) && IsEditRestricted;
            var ok2 = SaveTo(removed, removePassword: true);
            var removedHas = DocxProtection.HasRestrictions(File.ReadAllBytes(removed));
            var again = F("pw_restricted_again.docx");
            var ok3 = SaveTo(again); // later saves stay without the restriction
            var againHas = DocxProtection.HasRestrictions(File.ReadAllBytes(again));
            string settings;
            using (var pkg = WordprocessingDocument.Open(removed, false)) settings = pkg.MainDocumentPart.DocumentSettingsPart.Settings.OuterXml;
            Log($"restricted: kept={keptHas} removed={removedHas} again={againHas}");
            return ok1 && ok2 && ok3 && keptHas && !removedHas && !againHas && !IsEditRestricted && !settings.Contains("documentProtection")
                   && !settings.Contains("writeProtection") && DocText().Contains("Restricted document text");
        });
        NewDocument(force: true);
    }

    private static T FindVisual<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        if (root is T t && match(t)) return t;
        int n = root is Visual ? VisualTreeHelper.GetChildrenCount(root) : 0;
        for (int i = 0; i < n; i++)
            if (FindVisual(VisualTreeHelper.GetChild(root, i), match) is T found) return found;
        return null;
    }

    /// <summary>Test files: PDFs (PDFsharp), .docx packages (Open XML SDK) and their encrypted forms. The encryptor and the
    /// compound file writer are test-only and follow the public [MS-OFFCRYPTO] / [MS-CFB] specifications.</summary>
    private static class PasswordTestFiles
    {
        public const string Password = "openpage";
        public const string OwnerPassword = "owner-openpage";
        public const string DocxText = "Secret docx text for the password test.";

        public static void Generate(string folder)
        {
            Pdf(Path.Combine(folder, "pw_encrypted.pdf"), "Secret paragraph to edit.", Password, OwnerPassword, restrict: false);
            Pdf(Path.Combine(folder, "pw_plain_ref.pdf"), "Secret paragraph to edit.", null, null, restrict: false);
            Pdf(Path.Combine(folder, "pw_permissions.pdf"), "Restricted but readable.", null, OwnerPassword, restrict: true);
            File.WriteAllBytes(Path.Combine(folder, "pw_plain.docx"), Docx(DocxText, restricted: false, paragraphs: 400));
            File.WriteAllBytes(Path.Combine(folder, "pw_restricted.docx"), Docx("Restricted document text", restricted: true, paragraphs: 3));
        }

        internal static void Pdf(string path, string text, string user, string owner, bool restrict)
        {
            var doc = new PdfSharp.Pdf.PdfDocument();
            doc.Info.Title = "OpenPage password test";
            var page = doc.AddPage();
            page.Width = XUnit.FromPoint(612);
            page.Height = XUnit.FromPoint(792);
            using (var g = XGraphics.FromPdfPage(page)) g.DrawString(text, new XFont("Times New Roman", 11), XBrushes.Black, 72, 100);
            if (user != null) doc.SecuritySettings.UserPassword = user;
            if (owner != null) doc.SecuritySettings.OwnerPassword = owner;
            if (restrict)
            {
                doc.SecuritySettings.PermitModifyDocument = false;
                doc.SecuritySettings.PermitPrint = false;
                doc.SecuritySettings.PermitExtractContent = false;
                doc.SecuritySettings.PermitAnnotations = false;
            }
            doc.Save(path);
        }

        private static byte[] Docx(string text, bool restricted, int paragraphs)
        {
            using var ms = new MemoryStream();
            using (var pkg = WordprocessingDocument.Create(ms, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
            {
                var main = pkg.AddMainDocumentPart();
                var body = new W.Body(new W.Paragraph(new W.Run(new W.Text(text))));
                var rng = new Random(7);
                for (int i = 0; i < paragraphs; i++)
                {
                    var bytes = new byte[24];
                    rng.NextBytes(bytes);
                    body.Append(new W.Paragraph(new W.Run(new W.Text($"Paragraph {i + 1}: {Convert.ToHexString(bytes)}"))));
                }
                body.Append(new W.SectionProperties(new W.PageSize { Width = 12240, Height = 15840 }));
                main.Document = new W.Document(body);
                var settings = main.AddNewPart<DocumentSettingsPart>();
                settings.Settings = restricted
                    ? new W.Settings(new W.WriteProtection { Recommended = true },
                                     new W.DocumentProtection { Edit = W.DocumentProtectionValues.ReadOnly, Enforcement = true })
                    : new W.Settings();
                settings.Settings.Save();
                main.Document.Save();
            }
            return ms.ToArray();
        }

        #region Test-only encryptor ([MS-OFFCRYPTO])

        /// <summary>Agile encryption: returns the (EncryptionInfo, EncryptedPackage) streams.</summary>
        public static (byte[] Info, byte[] Package) EncryptAgile(byte[] plain, string password, string hash, int keyBits)
        {
            const int spin = 100000;
            int hashSize = OoxmlDecryptor.Hash(hash, Array.Empty<byte>()).Length;
            var keySalt = RandomNumberGenerator.GetBytes(16);
            var pwSalt = RandomNumberGenerator.GetBytes(16);
            var key = RandomNumberGenerator.GetBytes(keyBits / 8);
            var p = new OoxmlDecryptor.KeyParams(16, 16, keyBits, hashSize, "AES", "ChainingModeCBC", hash, pwSalt);
            var keyData = p with { Salt = keySalt };

            // the package: an 8-byte size, then 4096-byte segments, each AES-CBC with IV = H(keySalt + segment index)
            var package = new MemoryStream();
            var size = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(size, (ulong)plain.Length);
            package.Write(size);
            for (uint i = 0; i * 4096L < plain.Length; i++)
            {
                var chunk = Pad(plain.AsSpan((int)(i * 4096), Math.Min(4096, plain.Length - (int)(i * 4096))).ToArray(), 16);
                var iv = OoxmlDecryptor.Fit(OoxmlDecryptor.Hash(hash, OoxmlDecryptor.Concat(keySalt, OoxmlDecryptor.LittleEndian(i))), 16, 0x36);
                package.Write(OoxmlDecryptor.AesCbc(key, iv, chunk, decrypt: false));
            }
            var packageBytes = package.ToArray();

            // password key encryptor
            var pwHash = OoxmlDecryptor.AgilePasswordHash(hash, pwSalt, password, spin);
            var pwIv = OoxmlDecryptor.Fit(pwSalt, 16, 0x36);
            var verifierInput = RandomNumberGenerator.GetBytes(16);
            var encVerifierInput = OoxmlDecryptor.AesCbc(OoxmlDecryptor.AgileKey(p, pwHash, OoxmlDecryptor.BlockVerifierInput), pwIv, verifierInput, false);
            var encVerifierHash = OoxmlDecryptor.AesCbc(OoxmlDecryptor.AgileKey(p, pwHash, OoxmlDecryptor.BlockVerifierHash), pwIv,
                Pad(OoxmlDecryptor.Hash(hash, verifierInput), 16), false);
            var encKey = OoxmlDecryptor.AesCbc(OoxmlDecryptor.AgileKey(p, pwHash, OoxmlDecryptor.BlockKeyValue), pwIv, Pad(key, 16), false);

            // data integrity (HMAC of the EncryptedPackage stream), as the specification describes; the reader doesn't need it
            var hmacKey = RandomNumberGenerator.GetBytes(hashSize);
            byte[] blockHmacKey = { 0x5F, 0xB2, 0xAD, 0x01, 0x0C, 0xB9, 0xE1, 0xF6 }, blockHmacValue = { 0xA0, 0x67, 0x7F, 0x02, 0xB2, 0x2C, 0x84, 0x33 };
            byte[] Iv(byte[] block) => OoxmlDecryptor.Fit(OoxmlDecryptor.Hash(hash, OoxmlDecryptor.Concat(keySalt, block)), 16, 0x36);
            byte[] hmac = hash.ToUpperInvariant() switch
            {
                "SHA1" => HMACSHA1.HashData(hmacKey, packageBytes),
                "SHA256" => HMACSHA256.HashData(hmacKey, packageBytes),
                "SHA384" => HMACSHA384.HashData(hmacKey, packageBytes),
                _ => HMACSHA512.HashData(hmacKey, packageBytes),
            };
            var encHmacKey = OoxmlDecryptor.AesCbc(key, Iv(blockHmacKey), Pad(hmacKey, 16), false);
            var encHmacValue = OoxmlDecryptor.AesCbc(key, Iv(blockHmacValue), Pad(hmac, 16), false);

            string B(byte[] b) => Convert.ToBase64String(b);
            string Attrs(OoxmlDecryptor.KeyParams k) =>
                $"saltSize=\"16\" blockSize=\"16\" keyBits=\"{k.KeyBits}\" hashSize=\"{k.HashSize}\" cipherAlgorithm=\"AES\" cipherChaining=\"ChainingModeCBC\" hashAlgorithm=\"{k.Hash}\" saltValue=\"{B(k.Salt)}\"";
            var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n" +
                      "<encryption xmlns=\"http://schemas.microsoft.com/office/2006/encryption\" xmlns:p=\"http://schemas.microsoft.com/office/2006/keyEncryptor/password\">" +
                      $"<keyData {Attrs(keyData)}/>" +
                      $"<dataIntegrity encryptedHmacKey=\"{B(encHmacKey)}\" encryptedHmacValue=\"{B(encHmacValue)}\"/>" +
                      "<keyEncryptors><keyEncryptor uri=\"http://schemas.microsoft.com/office/2006/keyEncryptor/password\">" +
                      $"<p:encryptedKey spinCount=\"{spin}\" {Attrs(p)} encryptedVerifierHashInput=\"{B(encVerifierInput)}\" " +
                      $"encryptedVerifierHashValue=\"{B(encVerifierHash)}\" encryptedKeyValue=\"{B(encKey)}\"/>" +
                      "</keyEncryptor></keyEncryptors></encryption>";
            var info = new MemoryStream();
            info.Write(new byte[] { 4, 0, 4, 0, 0x40, 0, 0, 0 });
            info.Write(Encoding.UTF8.GetBytes(xml));
            return (info.ToArray(), packageBytes);
        }

        /// <summary>Standard encryption (AES-128, SHA-1, EncryptionInfo version 3.2).</summary>
        public static (byte[] Info, byte[] Package) EncryptStandard(byte[] plain, string password)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var key = OoxmlDecryptor.StandardKey(salt, password, 128);
            var verifier = RandomNumberGenerator.GetBytes(16);
            var encVerifier = OoxmlDecryptor.AesEcb(key, verifier, false);
            var encVerifierHash = OoxmlDecryptor.AesEcb(key, Pad(SHA1.HashData(verifier), 16), false);

            var csp = Encoding.Unicode.GetBytes("OpenPage test provider\0");
            var header = new MemoryStream();
            void U32(MemoryStream m, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); m.Write(b); }
            U32(header, 0x24); // flags: fCryptoAPI | fAES
            U32(header, 0);    // size extra
            U32(header, 0x660E); // AES-128
            U32(header, 0x8004); // SHA-1
            U32(header, 128);
            U32(header, 0x18); // AES provider type
            U32(header, 0);
            U32(header, 0);
            header.Write(csp);
            var info = new MemoryStream();
            info.Write(new byte[] { 3, 0, 2, 0 });
            U32(info, 0x24);
            U32(info, (uint)header.Length);
            info.Write(header.ToArray());
            U32(info, 16);
            info.Write(salt);
            info.Write(encVerifier);
            U32(info, 20);
            info.Write(encVerifierHash);

            var package = new MemoryStream();
            var size = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(size, (ulong)plain.Length);
            package.Write(size);
            package.Write(OoxmlDecryptor.AesEcb(key, Pad(plain, 16), false));
            return (info.ToArray(), package.ToArray());
        }

        private static byte[] Pad(byte[] data, int block)
        {
            if (data.Length % block == 0) return data;
            var r = new byte[(data.Length / block + 1) * block];
            data.CopyTo(r, 0);
            return r;
        }

        #endregion

        #region Test-only compound file writer ([MS-CFB])

        /// <summary>A compound file with the two streams at the root. shift 9: version 3 (512-byte sectors), 12: version 4.
        /// Streams under 4096 bytes go to the mini stream, as the specification requires.</summary>
        public static byte[] CompoundFile((byte[] Info, byte[] Package) streams, int shift)
        {
            const uint End = 0xFFFFFFFE, Free = 0xFFFFFFFF, FatSect = 0xFFFFFFFD, NoStream = 0xFFFFFFFF;
            int sector = 1 << shift, perFat = sector / 4;
            var named = new[] { ("EncryptionInfo", streams.Info), ("EncryptedPackage", streams.Package) };

            // mini stream: small streams in 64-byte mini sectors
            var mini = new MemoryStream();
            var miniFat = new List<uint>();
            var starts = new uint[named.Length];
            for (int i = 0; i < named.Length; i++)
            {
                var data = named[i].Item2;
                if (data.Length >= 4096) continue;
                starts[i] = (uint)miniFat.Count;
                int count = (data.Length + 63) / 64;
                for (int k = 0; k < count; k++) miniFat.Add(k == count - 1 ? End : (uint)(miniFat.Count + 1));
                mini.Write(data);
                mini.Write(new byte[count * 64 - data.Length]);
            }
            int Sectors(long bytes) => (int)((bytes + sector - 1) / sector);
            int dirSectors = Sectors((named.Length + 1) * 128L);
            int miniFatSectors = Sectors(miniFat.Count * 4L);
            int miniSectors = Sectors(mini.Length);
            var bigSectors = named.Select(n => n.Item2.Length >= 4096 ? Sectors(n.Item2.Length) : 0).ToArray();
            int dataSectors = dirSectors + miniFatSectors + miniSectors + bigSectors.Sum();
            int fatSectors = 1;
            while (fatSectors * perFat < dataSectors + fatSectors) fatSectors++;
            if (fatSectors > 109) throw new InvalidOperationException("Test file too large for the header DIFAT.");

            var fat = Enumerable.Repeat(Free, fatSectors * perFat).ToArray();
            int next = 0;
            uint Chain(int count)
            {
                if (count == 0) return End;
                var first = (uint)next;
                for (int k = 0; k < count; k++, next++) fat[next] = k == count - 1 ? End : (uint)(next + 1);
                return first;
            }
            for (int k = 0; k < fatSectors; k++) fat[next++] = FatSect;
            uint dirStart = Chain(dirSectors), miniFatStart = Chain(miniFatSectors), miniStart = Chain(miniSectors);
            var bigStarts = bigSectors.Select(Chain).ToArray();

            var file = new MemoryStream();
            var header = new byte[sector];
            new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x18), 0x3E);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1A), (ushort)(shift == 9 ? 3 : 4));
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1C), 0xFFFE);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1E), (ushort)shift);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x20), 6);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x28), shift == 9 ? 0 : (uint)dirSectors);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x2C), (uint)fatSectors);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x30), dirStart);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x38), 4096);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x3C), miniFatSectors == 0 ? End : miniFatStart);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x40), (uint)miniFatSectors);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x44), End);
            for (int k = 0; k < 109; k++) BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x4C + k * 4), k < fatSectors ? (uint)k : Free);
            file.Write(header);
            var fatBytes = new byte[fat.Length * 4];
            for (int k = 0; k < fat.Length; k++) BinaryPrimitives.WriteUInt32LittleEndian(fatBytes.AsSpan(k * 4), fat[k]);
            file.Write(fatBytes);

            // directory: root, then the streams as a chain of right siblings
            var dir = new byte[dirSectors * sector];
            void Entry(int index, string name, byte type, uint right, uint child, uint start, long size)
            {
                var e = dir.AsSpan(index * 128, 128);
                var n = Encoding.Unicode.GetBytes(name + "\0");
                n.CopyTo(e);
                BinaryPrimitives.WriteUInt16LittleEndian(e[0x40..], (ushort)n.Length);
                e[0x42] = type;
                e[0x43] = 1; // black
                BinaryPrimitives.WriteUInt32LittleEndian(e[0x44..], NoStream);
                BinaryPrimitives.WriteUInt32LittleEndian(e[0x48..], right);
                BinaryPrimitives.WriteUInt32LittleEndian(e[0x4C..], child);
                BinaryPrimitives.WriteUInt32LittleEndian(e[0x74..], start);
                BinaryPrimitives.WriteUInt64LittleEndian(e[0x78..], (ulong)size);
            }
            for (int k = named.Length + 1; k < dir.Length / 128; k++)
            {
                var e = dir.AsSpan(k * 128, 128);
                BinaryPrimitives.WriteUInt32LittleEndian(e[0x44..], NoStream);
                BinaryPrimitives.WriteUInt32LittleEndian(e[0x48..], NoStream);
                BinaryPrimitives.WriteUInt32LittleEndian(e[0x4C..], NoStream);
            }
            Entry(0, "Root Entry", 5, NoStream, 1, mini.Length == 0 ? End : miniStart, mini.Length);
            for (int i = 0; i < named.Length; i++)
            {
                var data = named[i].Item2;
                Entry(i + 1, named[i].Item1, 2, i + 1 < named.Length ? (uint)(i + 2) : NoStream, NoStream,
                      data.Length >= 4096 ? bigStarts[i] : starts[i], data.Length);
            }
            file.Write(dir);
            var mf = new byte[miniFatSectors * sector];
            for (int k = 0; k < mf.Length / 4; k++) BinaryPrimitives.WriteUInt32LittleEndian(mf.AsSpan(k * 4), k < miniFat.Count ? miniFat[k] : Free);
            file.Write(mf);
            var ministream = new byte[miniSectors * sector];
            mini.ToArray().CopyTo(ministream, 0);
            file.Write(ministream);
            for (int i = 0; i < named.Length; i++)
            {
                if (bigSectors[i] == 0) continue;
                var block = new byte[bigSectors[i] * sector];
                named[i].Item2.CopyTo(block, 0);
                file.Write(block);
            }
            return file.ToArray();
        }

        #endregion
    }
}
