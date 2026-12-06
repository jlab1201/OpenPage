// "Validator pdf <file> <expectedPages> [phrases...]": checks a PDF written by OpenPage's direct export with PdfPig
// (Apache-2.0, test-only): it opens, has the expected page count, its text can be extracted and contains every phrase
// (whitespace-insensitive), and its fonts are embedded. Prints a short report; exit 1 on any failure.
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

public static class PdfCheck
{
    public static int Run(string path, int expectedPages, IEnumerable<string> phrases)
    {
        bool ok = true;
        void Check(bool condition, string what)
        {
            Console.WriteLine($"  {(condition ? "PASS" : "FAIL")}  {what}");
            ok &= condition;
        }
        Console.WriteLine($"{Path.GetFileName(path)}:");
        try
        {
            using var doc = PdfDocument.Open(path);
            Check(doc.NumberOfPages == expectedPages, $"{doc.NumberOfPages} pages (expected {expectedPages})");
            var all = new StringBuilder();
            var fonts = new HashSet<string>();
            int letters = 0;
            foreach (var page in doc.GetPages())
            {
                all.Append(page.Text).Append('\n');
                all.Append(string.Join(" ", page.GetWords(NearestNeighbourWordExtractor.Instance).Select(w => w.Text))).Append('\n');
                letters += page.Letters.Count;
                foreach (var l in page.Letters) fonts.Add(l.FontName);
                if (page.Number == 1) Console.WriteLine($"  page 1: {page.Width:F0} x {page.Height:F0} pt, {page.Letters.Count} letters");
                if (Environment.GetEnvironmentVariable("PDFCHECK_DUMP") == "1") Console.WriteLine($"  --- page {page.Number} ---\n{page.Text}");
            }
            static string Norm(string s) => Regex.Replace(s.Replace(' ', ' '), @"\s+", " ").Trim();
            var text = Norm(all.ToString());
            var squeezed = text.Replace(" ", "");
            Check(letters > 0, $"text extracts ({letters} letters)");
            Check(fonts.Count > 0 && fonts.All(f => Regex.IsMatch(f ?? "", @"^[A-Z]{6}\+")), $"fonts embedded as subsets: {string.Join(", ", fonts.OrderBy(f => f))}");
            Check(doc.Information.Title is { Length: > 0 }, $"title \"{doc.Information.Title}\", author \"{doc.Information.Author}\", creator \"{doc.Information.Creator}\"");
            foreach (var phrase in phrases)
            {
                var p = Norm(phrase);
                Check(text.Contains(p, StringComparison.Ordinal) || squeezed.Contains(p.Replace(" ", ""), StringComparison.Ordinal), $"contains \"{phrase}\"");
            }
            if (doc.TryGetBookmarks(out var bookmarks))
                Console.WriteLine($"  bookmarks: {string.Join(" | ", bookmarks.GetNodes().Select(n => new string(' ', n.Level * 2) + n.Title))}");
        }
        catch (Exception ex)
        {
            Check(false, "opens: " + ex.Message);
        }
        return ok ? 0 : 1;
    }
}
