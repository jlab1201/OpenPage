using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfSharp.Pdf.IO;
using PdfSharpReader = PdfSharp.Pdf.IO.PdfReader;
using OpenPage.Document.Pdf;

namespace OpenPage.Document.PdfEdit;

/*
 * The background side of "Edit as PDF": one worker thread owns Windows' renderer (WinPdf.cs), PdfPig and a PDFsharp copy
 * of the file (Import mode) and runs jobs by priority (smaller first, then oldest): page renders for the visible pages,
 * text analysis (PdfTextBlocks.cs), page previews with edits (an in-memory one-page PDF from PdfEditWriter.BuildPage,
 * rendered by the same renderer and cached per page version) and building the edited file for Save / print / convert.
 * Render jobs carry a "still wanted" check (run on the worker, so it must only read thread-safe state) so scrolling past
 * pages drops their renders. Results come back on the UI dispatcher.
 */
public sealed class PdfEditSession : IDisposable
{
    public const int PriorityUrgent = 0, PriorityRender = 10, PriorityText = 20, PriorityPrefetch = 30, PriorityBackground = 40;

    private sealed class Job
    {
        public int Priority;
        public long Seq;
        public Action Run;
        public Func<bool> Wanted;
        /// <summary>Called instead of Run when the session stops before the job ran (completes its task as cancelled, so no
        /// caller waits forever: WaitWithFrame, RenderNow).</summary>
        public Action Cancel;
    }

    private readonly object _lock = new();
    private readonly List<Job> _jobs = new();
    private readonly Thread _thread;
    private readonly Dispatcher _ui;
    private long _seq;
    private bool _stopping;

    // worker-owned
    private WinPdfDocument _win;
    private UglyToad.PdfPig.PdfDocument _pig;
    private PdfSharp.Pdf.PdfDocument _import;
    private readonly Dictionary<int, (int Version, WinPdfDocument Doc)> _previews = new();

    public string Path { get; private set; }
    public byte[] Bytes { get; private set; }
    public string Password { get; private set; }
    /// <summary>The file is encrypted: it has an open password (Password), or only a permissions (owner) password.</summary>
    public bool IsEncrypted { get; private set; }
    /// <summary>An encrypted file opened with owner permissions (its password is also the owner password).</summary>
    public bool HasOwnerAccess { get; private set; }
    /// <summary>Encrypted without an open password: only permissions are restricted (removing them needs the owner password).</summary>
    public bool IsPermissionsOnly => IsEncrypted && Password == null && !HasOwnerAccess;
    /// <summary>The file's permission flags (all allowed when it isn't encrypted).</summary>
    public PdfEditWriter.PdfPermissions Permissions { get; private set; } = PdfEditWriter.PdfPermissions.All;
    /// <summary>The owner password typed and verified during this session (GrantOwnerAccess), or null. The file stays opened
    /// with Password; the owner password is passed along where owner rights are needed (save, print, convert).</summary>
    public string OwnerPassword { get; private set; }
    /// <summary>Owner rights: opened with the owner password, or it was verified later (GrantOwnerAccess).</summary>
    public bool HasOwnerRights => HasOwnerAccess || OwnerPassword != null;
    /// <summary>The permission flags allow it, or the owner password is known (DMCA-safe: nothing denied without it).</summary>
    public bool CanModify => !IsEncrypted || HasOwnerRights || Permissions.Modify;
    public bool CanPrint => !IsEncrypted || HasOwnerRights || Permissions.Print;
    public bool CanExtract => !IsEncrypted || HasOwnerRights || Permissions.Extract;

    /// <summary>Checks an owner password on the worker and, when it is the file's owner password, records it (OwnerPassword).
    /// The task's result is false for any other password.</summary>
    public Task<bool> GrantOwnerAccessAsync(string ownerPassword) => Invoke(() =>
    {
        if (string.IsNullOrEmpty(ownerPassword) || !PdfEditWriter.VerifyOwnerPassword(Bytes, ownerPassword)) return false;
        OwnerPassword = ownerPassword;
        return true;
    });
    public int PageCount { get; private set; }
    /// <summary>Displayed page sizes in DIPs (crop box, rotation applied), from Windows' renderer.</summary>
    public Size[] PageSizes { get; private set; } = Array.Empty<Size>();

    private PdfEditSession(Dispatcher ui)
    {
        _ui = ui;
        // a large stack (PdfLimits.StackBytes): PdfPig / PDFsharp recurse over nested objects, and a StackOverflowException
        // in a hostile file would end the process
        _thread = new Thread(Loop, PdfLimits.StackBytes) { IsBackground = true, Name = "OpenPage PDF" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    /// <summary>Opens a PDF on a new worker. The task faults with PdfPasswordException / InvalidDataException.</summary>
    public static Task<PdfEditSession> OpenAsync(string path, byte[] bytes, string password, Dispatcher ui)
    {
        var session = new PdfEditSession(ui) { Path = path, Bytes = bytes, Password = string.IsNullOrEmpty(password) ? null : password };
        var tcs = new TaskCompletionSource<PdfEditSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Post(PriorityUrgent, () =>
        {
            try
            {
                session.LoadDocuments(bytes, session.Password);
                tcs.SetResult(session);
            }
            catch (Exception ex)
            {
                session.Dispose();
                tcs.SetException(ex);
            }
        }, cancel: () => tcs.TrySetCanceled());
        return tcs.Task;
    }

    /// <summary>Loads the file into new renderer / PdfPig / PDFsharp objects and swaps them in only when everything needed
    /// succeeded: on failure (limits, password, unreadable) the session keeps its previous documents and state.</summary>
    private void LoadDocuments(byte[] bytes, string password)
    {
        PdfLimits.Validate(bytes); // file size and decompression bombs: PdfLimitException (an IOException), nothing replaced
        WinPdfDocument win = null;
        UglyToad.PdfPig.PdfDocument pig = null;
        PdfSharp.Pdf.PdfDocument import = null;
        bool encrypted, ownerAccess;
        PdfEditWriter.PdfPermissions permissions;
        Size[] sizes;
        try
        {
            win = WinPdfDocument.LoadForView(bytes, password); // PdfPasswordException / InvalidDataException
            try
            {
                var options = new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
                if (password != null) options.Password = password;
                pig = UglyToad.PdfPig.PdfDocument.Open(bytes, options);
            }
            catch (Exception) { pig = null; } // still viewable; the text isn't editable
            try { import = PdfSharpReader.Open(new MemoryStream(bytes), password, PdfDocumentOpenMode.Import); }
            catch (Exception) { import = null; }
            try
            {
                encrypted = pig?.IsEncrypted ?? PdfEditWriter.IsEncrypted(bytes, password);
                ownerAccess = encrypted && password != null && PdfEditWriter.VerifyOwnerPassword(bytes, password);
            }
            catch (Exception) { encrypted = password != null; ownerAccess = false; }
            // permission flags: denied ones need the owner password (CanModify / CanPrint / CanExtract); unreadable: none allowed
            try
            {
                permissions = !encrypted ? PdfEditWriter.PdfPermissions.All
                    : import != null ? new PdfEditWriter.PdfPermissions(import.SecuritySettings.PermitPrint, import.SecuritySettings.PermitModifyDocument, import.SecuritySettings.PermitExtractContent)
                    : PdfEditWriter.GetPermissions(bytes, password);
            }
            catch (Exception) { permissions = PdfEditWriter.PdfPermissions.None; }
            sizes = new Size[win.PageCount];
            for (int i = 0; i < sizes.Length; i++) sizes[i] = win.PageSize(i);
        }
        catch
        {
            try { win?.Dispose(); } catch (Exception) { }
            try { pig?.Dispose(); } catch (Exception) { }
            throw;
        }
        // success: drop the old documents and previews, then switch
        try
        {
            _win?.Dispose();
            foreach (var p in _previews.Values) p.Doc.Dispose();
            _pig?.Dispose();
        }
        catch (Exception ex) { Services.Log.Warn("PDF session: releasing the previous file: " + ex.Message); }
        _previews.Clear();
        _win = win;
        _pig = pig;
        _import = import;
        Password = password;
        IsEncrypted = encrypted;
        HasOwnerAccess = ownerAccess;
        Permissions = permissions;
        PageCount = sizes.Length;
        PageSizes = sizes;
        Bytes = bytes;
    }

    /// <summary>After Save: the saved file becomes the session's file (text found again, previews dropped);
    /// withoutPassword: it was saved without its password.</summary>
    public Task ReloadAsync(byte[] bytes, string path, bool withoutPassword = false)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(PriorityUrgent, () =>
        {
            try
            {
                LoadDocuments(bytes, withoutPassword ? null : Password); // on failure the previous file stays loaded
                Path = path;
                tcs.SetResult();
            }
            catch (Exception ex) { tcs.SetException(ex); }
        }, cancel: () => tcs.TrySetCanceled());
        return tcs.Task;
    }

    /// <summary>Runs work on the worker; the task completes there (continuations run asynchronously).</summary>
    public Task<T> Invoke<T>(Func<T> work, int priority = PriorityUrgent)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(priority, () =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }, cancel: () => tcs.TrySetCanceled());
        return tcs.Task;
    }

    /// <summary>Renders a page (original when edits is null) and calls back on the UI thread; null bitmap on failure or when no longer wanted.</summary>
    public void RequestRender(int page, int pixelWidth, int pixelHeight, int version, PdfPageEdits edits, Func<bool> wanted, Action<BitmapSource> done,
                              int priority = PriorityRender)
    {
        Post(priority, () =>
        {
            BitmapSource bmp = null;
            bool want;
            try { want = wanted == null || wanted(); } catch (Exception) { want = false; }
            if (want)
                try { bmp = Render(page, pixelWidth, pixelHeight, version, edits); }
            catch (Exception ex) { Services.Log.Warn($"PDF render of page {page + 1} failed: {ex.Message}"); }
            _ui.BeginInvoke(DispatcherPriority.Background, () => done(bmp));
        });
    }

    /// <summary>Synchronous render on the worker (printing); null when the session was closed before it ran.</summary>
    public BitmapSource RenderNow(int page, int pixelWidth, int pixelHeight, int version, PdfPageEdits edits)
    {
        try { return Invoke(() => Render(page, pixelWidth, pixelHeight, version, edits)).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return null; }
    }

    private BitmapSource Render(int page, int pixelWidth, int pixelHeight, int version, PdfPageEdits edits)
    {
        if (_win == null) return null;
        // every caller's request is held to the view's bitmap limits (extreme sizes would allocate gigabytes)
        pixelWidth = Math.Clamp(pixelWidth, 1, OpenPage.Controls.PdfEditView.MaxRenderSide);
        pixelHeight = Math.Clamp(pixelHeight, 1, OpenPage.Controls.PdfEditView.MaxRenderSide);
        if ((long)pixelWidth * pixelHeight > OpenPage.Controls.PdfEditView.MaxRenderPixels)
        {
            var k = Math.Sqrt((double)OpenPage.Controls.PdfEditView.MaxRenderPixels / ((long)pixelWidth * pixelHeight));
            pixelWidth = Math.Max(1, (int)(pixelWidth * k));
            pixelHeight = Math.Max(1, (int)(pixelHeight * k));
        }
        if (edits == null || edits.IsEmpty || version == 0 || _import == null) return _win.Render(page, pixelWidth, pixelHeight);
        if (!_previews.TryGetValue(page, out var preview) || preview.Version != version)
        {
            if (preview.Doc != null) preview.Doc.Dispose();
            var bytes = PdfEditWriter.BuildPage(_import, edits);
            preview = (version, WinPdfDocument.Load(bytes));
            _previews[page] = preview;
        }
        return preview.Doc.Render(0, pixelWidth, pixelHeight);
    }

    /// <summary>Finds the page's text blocks and calls back on the UI thread.</summary>
    public void RequestText(int page, int firstId, Action<PdfPageText> done, int priority = PriorityText)
    {
        Post(priority, () =>
        {
            var text = AnalyzeText(page, firstId);
            _ui.BeginInvoke(DispatcherPriority.Background, () => done(text));
        });
    }

    private PdfPageText AnalyzeText(int page, int firstId)
    {
        try
        {
            if (_pig == null) return new PdfPageText { Page = page, Message = "The text of this PDF can't be read, so it can't be edited." };
            var pigPage = _pig.GetPage(page + 1);
            PageGlyphMap map = null;
            try { if (_import != null) map = PdfTextScanner.Scan(_import.Pages[page]); }
            catch (Exception ex) { map = new PageGlyphMap { Problem = ex.Message }; }
            return PdfTextBlocks.Build(pigPage, map, page, firstId);
        }
        catch (Exception ex)
        {
            Services.Log.Warn($"PDF text of page {page + 1}: {ex.Message}");
            return new PdfPageText { Page = page, Message = "The text of this page couldn't be read, so it can't be edited." };
        }
    }

    /// <summary>The edited document as PDF bytes and a warning (null) about what couldn't be kept.</summary>
    /// <param name="removePassword">Written without encryption or permission restrictions (ownerPassword: the verified owner
    /// password of a permissions-only file).</param>
    public Task<(byte[] Bytes, string Warning)> BuildEditedAsync(IReadOnlyCollection<PdfPageEdits> edits, bool removePassword = false, string ownerPassword = null)
    {
        removePassword &= IsEncrypted;
        if (edits.All(e => e.IsEmpty) && !removePassword) return Task.FromResult<(byte[], string)>((Bytes, null));
        return Invoke(() =>
        {
            var bytes = PdfEditWriter.BuildDocument(Bytes, Password, edits, out var warning, removePassword, ownerPassword);
            return (bytes, warning);
        });
    }

    /// <summary>Checks a permissions-only file's owner password (on the worker).</summary>
    public Task<bool> VerifyOwnerPasswordAsync(string ownerPassword) => Invoke(() => PdfEditWriter.VerifyOwnerPassword(Bytes, ownerPassword));

    private void Post(int priority, Action run, Func<bool> wanted = null, Action cancel = null)
    {
        lock (_lock)
        {
            if (!_stopping)
            {
                _jobs.Add(new Job { Priority = priority, Seq = _seq++, Run = run, Wanted = wanted, Cancel = cancel });
                Monitor.Pulse(_lock);
                return;
            }
        }
        CancelJob(cancel); // closed: the job never runs, its task ends cancelled
    }

    private static void CancelJob(Action cancel)
    {
        try { cancel?.Invoke(); }
        catch (Exception ex) { Services.Log.Warn("PDF worker: cancelling a job: " + ex.Message); }
    }

    /// <summary>The session is closed (Dispose): jobs posted now are cancelled at once.</summary>
    public bool IsClosed { get { lock (_lock) return _stopping; } }

    private void Loop()
    {
        while (true)
        {
            Job job;
            lock (_lock)
            {
                while (_jobs.Count == 0 && !_stopping) Monitor.Wait(_lock);
                if (_stopping) break;
                job = _jobs[0];
                foreach (var j in _jobs)
                    if (j.Priority < job.Priority || j.Priority == job.Priority && j.Seq < job.Seq) job = j;
                _jobs.Remove(job);
            }
            try
            {
                if (job.Wanted != null)
                {
                    bool wanted;
                    try { wanted = job.Wanted(); } catch (Exception) { wanted = false; }
                    if (!wanted) { CancelJob(job.Cancel); continue; }
                }
                job.Run();
            }
            catch (Exception ex) { Services.Log.Warn("PDF worker: " + ex.Message); }
        }
        try
        {
            _win?.Dispose();
            foreach (var p in _previews.Values) p.Doc.Dispose();
            _pig?.Dispose();
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        Job[] pending;
        lock (_lock)
        {
            _stopping = true;
            pending = _jobs.ToArray();
            _jobs.Clear();
            Monitor.Pulse(_lock);
        }
        // every job that won't run completes its task as cancelled (outside the lock: continuations may post again)
        foreach (var job in pending) CancelJob(job.Cancel);
    }
}
