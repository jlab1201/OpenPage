// Validator for OpenPage test output.
//   Validator <files...>                          validates .docx files against the Office 2019 schema and prints a summary
//                                                 (exit 1 on any schema error)
//   Validator compare <original> <roundtrip>      Phase 2 "don't lose anything on save" check: prints a PASS/FAIL/INFO table
//                                                 (exit 1 on any FAIL)
//   Validator pdf <file> <pages> [phrases...]     Phase 6 PDF export check (PdfPig): page count, extractable text
//                                                 containing every phrase, embedded fonts (exit 1 on any FAIL)
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using W = DocumentFormat.OpenXml.Wordprocessing;

if (args.Length == 3 && args[0] == "compare")
    return RoundTripCompare.Run(args[1], args[2]);
if (args.Length >= 3 && args[0] == "pdf")   // Validator pdf <file> <expectedPages> [phrases...]   (PdfCheck.cs)
    return PdfCheck.Run(args[1], int.Parse(args[2]), args.Skip(3));
if (args.Length >= 3 && args[0] == "pdffill")  // Validator pdffill <file> <hexcolor...>   (PdfShapes.cs: shapes drawn as filled paths)
    return PdfShapes.Run(args[1], args.Skip(2));

var failed = false;
foreach (var path in args)
{
    using var doc = WordprocessingDocument.Open(path, false);
    var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).ToList();
    var body = doc.MainDocumentPart.Document.Body;
    Console.WriteLine($"{Path.GetFileName(path)}: {errors.Count} schema errors | " +
                      $"{body.Elements<W.Paragraph>().Count()} paragraphs, {body.Descendants<W.Table>().Count()} tables, " +
                      $"{body.Descendants<W.Drawing>().Count()} pictures, {body.Descendants<W.Hyperlink>().Count()} links, " +
                      $"{body.Descendants<W.NumberingProperties>().Count()} list items, {body.Descendants<W.SectionProperties>().Count()} sections, " +
                      $"{doc.MainDocumentPart.HeaderParts.Count()} headers, {doc.MainDocumentPart.FooterParts.Count()} footers");
    foreach (var e in errors.Take(15))
        Console.WriteLine($"  - {e.Path?.XPath}: {e.Description}");
    failed |= errors.Count > 0;
}
return failed ? 1 : 0;
