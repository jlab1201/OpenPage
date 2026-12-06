// "Validator pdffill <file> <hex colors...>": checks that a PDF written by OpenPage's direct export draws filled vector
// paths in each given color (shapes are exported as vector paths, not pictures). PdfPig (Apache-2.0, test-only).
using UglyToad.PdfPig;

public static class PdfShapes
{
    public static int Run(string path, IEnumerable<string> colors)
    {
        bool ok = true;
        Console.WriteLine($"{Path.GetFileName(path)} (filled paths):");
        try
        {
            using var doc = PdfDocument.Open(path);
            var fills = new List<(int Page, double R, double G, double B)>();
            foreach (var page in doc.GetPages())
                foreach (var p in page.Paths.Where(p => p.IsFilled && p.FillColor != null))
                {
                    try
                    {
                        var (r, g, b) = p.FillColor.ToRGBValues();
                        fills.Add((page.Number, r, g, b));
                    }
                    catch (InvalidOperationException) { } // pattern / shading fills (gradients)
                }
            Console.WriteLine($"  {fills.Count} filled paths");
            foreach (var hex in colors)
            {
                double R = Convert.ToInt32(hex[..2], 16) / 255.0, G = Convert.ToInt32(hex[2..4], 16) / 255.0, B = Convert.ToInt32(hex[4..6], 16) / 255.0;
                var hit = fills.FirstOrDefault(f => Math.Abs(f.R - R) < 0.02 && Math.Abs(f.G - G) < 0.02 && Math.Abs(f.B - B) < 0.02);
                var found = hit != default;
                Console.WriteLine($"  {(found ? "PASS" : "FAIL")}  a path filled with #{hex}{(found ? $" (page {hit.Page})" : "")}");
                ok &= found;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  opens: " + ex.Message);
            ok = false;
        }
        return ok ? 0 : 1;
    }
}
