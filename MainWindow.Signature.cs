using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using OpenPage.Dialogs;
using OpenPage.Document;
using OpenPage.Services;

namespace OpenPage;

/*
 * Insert › Signature (Insert tab and the PDF tab): My Signatures (Dialogs/SignatureDialog.cs) - the signatures drawn
 * before, each saved when it was created (Services/SignatureStore.cs, OpenPage-data\signatures) - or, when there are none
 * yet, the drawing dialog straight away. The chosen signature (a transparent PNG) goes in:
 *  - in the document as a picture In Front of Text (MainWindow.Shapes.cs InsertInFront) 2" wide at the caret, its foot
 *    just below the caret's line, so it can be dragged onto a signature line (move handle, Controls/MoveHandle.cs);
 *  - in Edit as PDF as a picture 2" wide on the current page (PdfEditView.InsertPicture), moved and resized like any.
 */
public partial class MainWindow
{
    private SignatureStore _signatureStore;

    private SignatureStore Signatures => _signatureStore ??= new SignatureStore();

    /// <summary>Signatures go in 2" wide (they keep their proportions).</summary>
    private const double SignatureWidthPx = 192, SignatureWidthPt = 144;

    /// <summary>My Signatures (or the drawing dialog when none is saved yet); null when cancelled.</summary>
    private SavedSignature PickSignature()
    {
        var store = Signatures;
        if (store.List().Count == 0)
        {
            var draw = new SignatureDialog(store) { Owner = this };
            return draw.ShowDialog() == true ? draw.Result : null;
        }
        var picker = new SignaturePickerDialog(store) { Owner = this };
        return picker.ShowDialog() == true ? picker.Result : null;
    }

    private static byte[] ReadSignature(SavedSignature s)
    {
        try { return File.ReadAllBytes(s.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void InsertSignature_Click(object sender, RoutedEventArgs e)
    {
        if (IsEditingHeaderFooter || IsEditingNote || IsEditingShapeText) { Flash("Signatures can be inserted in the main text."); return; }
        if (Editor.IsReadOnly) return;
        if (PickSignature() is not SavedSignature s) return;
        if (ReadSignature(s) is not byte[] png) { Alert("The signature file couldn't be read.", MessageBoxImage.Warning); return; }
        if (InsertSignature(png) != null) Flash("Signature inserted - drag it (or its move handle) onto the signature line");
    }

    /// <summary>Inserts a signature picture In Front of Text at the caret (Editor coordinates). Returns the picture.</summary>
    public Image InsertSignature(byte[] png)
    {
        if (Editor.Document == null || png == null) return null;
        var bmp = DocHelpers.LoadBitmap(png);
        double w = SignatureWidthPx, h = Math.Max(4, w * bmp.Height / Math.Max(1, bmp.Width));
        var caret = Editor.CaretPosition.GetInsertionPosition(LogicalDirection.Forward).GetCharacterRect(LogicalDirection.Forward);
        var at = caret.IsEmpty || double.IsInfinity(caret.Top) ? new Point(_page.Margins.Left, _page.Margins.Top) : new Point(caret.Left, caret.Bottom + 4 - h);
        var img = DocHelpers.CreateImage(png, "image/png", w, h);
        return InsertInFront(img, new Rect(at.X, Math.Max(0, at.Y), w, h));
    }

    private void PdfInsertSignature_Click(object sender, RoutedEventArgs e)
    {
        if (_pdfEdit == null) return;
        if (PickSignature() is not SavedSignature s) return;
        if (ReadSignature(s) is not byte[] png) { Alert("The signature file couldn't be read.", MessageBoxImage.Warning); return; }
        if (PdfView.InsertPicture(png, SignatureWidthPt, "Insert Signature") >= 0) Flash("Signature inserted - drag it (or its move handle) where it goes, then Save");
        PdfView.Focus();
    }
}
