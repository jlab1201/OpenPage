using System.Globalization;
using System.Text;

namespace OpenPage.Document.PdfEdit;

/*
 * A PDF content stream tokenizer (ISO 32000-1 7.2 lexical conventions, 7.8.2 content streams) that keeps the byte span of
 * every operator together with its operands, so the editor can replace exactly the text-showing operators it changes and
 * copy every other byte - paths, images, shadings, XObjects, marked content - unchanged (PdfEditWriter.cs). PDFsharp's own
 * content reader re-serializes the whole stream, which this avoids.
 * Operands: double (numbers), ContentString (literal or hex string bytes), ContentName, List<object> (arrays), Dictionary
 * (<< >>, kept as raw text), bool / null as ContentKeyword. Inline images (BI ... ID data EI) become one "BI" operator whose
 * data is skipped. Comments are skipped.
 */
public sealed class ContentOp
{
    public string Op;
    public List<object> Operands = new();
    /// <summary>Byte offset of the first operand (or of the operator when it has none).</summary>
    public int Start;
    /// <summary>Byte offset just after the operator.</summary>
    public int End;

    public double Num(int i) => i < Operands.Count && Operands[i] is double d ? d : 0;
    public override string ToString() => $"{Op} ({Operands.Count}) @{Start}";
}

public sealed record ContentString(byte[] Bytes, bool Hex);
public sealed record ContentName(string Name);
public sealed record ContentKeyword(string Word);
public sealed record ContentDict(string Raw);

public static class PdfContentLexer
{
    private static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;
    private static bool IsDelim(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    /// <summary>All operators of a content stream in order.</summary>
    public static List<ContentOp> Parse(byte[] data)
    {
        var ops = new List<ContentOp>();
        var operands = new List<object>();
        var stack = new Stack<List<object>>(); // open arrays
        int opStart = -1;
        int i = 0, n = data.Length;
        while (i < n)
        {
            byte c = data[i];
            if (IsWhite(c)) { i++; continue; }
            if (c == '%') { while (i < n && data[i] != 10 && data[i] != 13) i++; continue; }
            int tokenStart = i;
            object value;
            if (c == '(') value = ReadLiteral(data, ref i);
            else if (c == '<' && i + 1 < n && data[i + 1] == '<') value = ReadDict(data, ref i);
            else if (c == '<') value = ReadHex(data, ref i);
            else if (c == '/') value = new ContentName(ReadName(data, ref i));
            else if (c == '[') { i++; if (opStart < 0 && stack.Count == 0) opStart = tokenStart; stack.Push(new List<object>()); continue; }
            else if (c == ']')
            {
                i++;
                if (stack.Count == 0) continue; // stray
                var arr = stack.Pop();
                if (stack.Count > 0) stack.Peek().Add(arr); else operands.Add(arr);
                continue;
            }
            else if (c is (byte)'>' or (byte)')' or (byte)'{' or (byte)'}') { i++; continue; } // stray delimiters
            else
            {
                int s = i;
                while (i < n && !IsWhite(data[i]) && !IsDelim(data[i])) i++;
                if (i == s) { i++; continue; }
                var word = Encoding.Latin1.GetString(data, s, i - s);
                if (TryNumber(word, out var number)) value = number;
                else if (word is "true" or "false" or "null") value = new ContentKeyword(word);
                else
                {
                    // an operator (inside an array it can only be junk: keep it as a keyword)
                    if (stack.Count > 0) { stack.Peek().Add(new ContentKeyword(word)); continue; }
                    var op = new ContentOp { Op = word, Operands = operands, Start = opStart >= 0 ? opStart : s, End = i };
                    if (word == "BI") SkipInlineImage(data, ref i, op);
                    ops.Add(op);
                    operands = new List<object>();
                    opStart = -1;
                    continue;
                }
            }
            if (stack.Count > 0) stack.Peek().Add(value);
            else
            {
                if (opStart < 0) opStart = tokenStart;
                operands.Add(value);
            }
        }
        return ops;
    }

    private static bool TryNumber(string word, out double value)
    {
        value = 0;
        if (word.Length == 0) return false;
        char f = word[0];
        if (!(f is >= '0' and <= '9' or '+' or '-' or '.')) return false;
        // PDF numbers: no exponent; some writers emit "--5" or "5-" (lenient readers accept them)
        var w = word.Replace("--", "-");
        if (w.Length > 1 && w.EndsWith('-')) w = w[..^1];
        return double.TryParse(w, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    private static ContentString ReadLiteral(byte[] d, ref int i)
    {
        var bytes = new List<byte>();
        int depth = 0;
        i++; // (
        while (i < d.Length)
        {
            byte c = d[i++];
            if (c == '\\')
            {
                if (i >= d.Length) break;
                byte e = d[i++];
                switch (e)
                {
                    case (byte)'n': bytes.Add(10); break;
                    case (byte)'r': bytes.Add(13); break;
                    case (byte)'t': bytes.Add(9); break;
                    case (byte)'b': bytes.Add(8); break;
                    case (byte)'f': bytes.Add(12); break;
                    case 13: if (i < d.Length && d[i] == 10) i++; break; // line continuation
                    case 10: break;
                    default:
                        if (e is >= (byte)'0' and <= (byte)'7')
                        {
                            int v = e - '0';
                            for (int k = 0; k < 2 && i < d.Length && d[i] is >= (byte)'0' and <= (byte)'7'; k++) v = v * 8 + (d[i++] - '0');
                            bytes.Add((byte)v);
                        }
                        else bytes.Add(e); // \( \) \\ and unknown escapes
                        break;
                }
                continue;
            }
            if (c == '(') depth++;
            else if (c == ')')
            {
                if (depth == 0) break;
                depth--;
            }
            bytes.Add(c);
        }
        return new ContentString(bytes.ToArray(), false);
    }

    private static ContentString ReadHex(byte[] d, ref int i)
    {
        var bytes = new List<byte>();
        i++; // <
        int hi = -1;
        while (i < d.Length && d[i] != '>')
        {
            int v = Hex(d[i++]);
            if (v < 0) continue;
            if (hi < 0) hi = v;
            else { bytes.Add((byte)(hi * 16 + v)); hi = -1; }
        }
        if (hi >= 0) bytes.Add((byte)(hi * 16));
        i++; // >
        return new ContentString(bytes.ToArray(), true);
    }

    private static int Hex(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        _ => -1,
    };

    private static string ReadName(byte[] d, ref int i)
    {
        i++; // /
        var sb = new StringBuilder();
        while (i < d.Length && !IsWhite(d[i]) && !IsDelim(d[i]))
        {
            if (d[i] == '#' && i + 2 < d.Length && Hex(d[i + 1]) >= 0 && Hex(d[i + 2]) >= 0)
            {
                sb.Append((char)(Hex(d[i + 1]) * 16 + Hex(d[i + 2])));
                i += 3;
            }
            else sb.Append((char)d[i++]);
        }
        return sb.ToString();
    }

    private static ContentDict ReadDict(byte[] d, ref int i)
    {
        int s = i, depth = 0;
        while (i < d.Length)
        {
            if (d[i] == '<' && i + 1 < d.Length && d[i + 1] == '<') { depth++; i += 2; continue; }
            if (d[i] == '>' && i + 1 < d.Length && d[i + 1] == '>') { depth--; i += 2; if (depth == 0) break; continue; }
            if (d[i] == '(') { ReadLiteral(d, ref i); continue; }
            i++;
        }
        return new ContentDict(Encoding.Latin1.GetString(d, s, i - s));
    }

    /// <summary>BI key value ... ID &lt;data&gt; EI: moves past EI (the end of a whitespace-delimited "EI" after the data).</summary>
    private static void SkipInlineImage(byte[] d, ref int i, ContentOp op)
    {
        // find " ID" followed by a single white-space byte
        int n = d.Length;
        while (i + 2 < n && !(IsWhite(d[i]) && d[i + 1] == 'I' && d[i + 2] == 'D' && (i + 3 >= n || IsWhite(d[i + 3])))) i++;
        i += 4;
        while (i + 2 < n)
        {
            if (IsWhite(d[i]) && d[i + 1] == 'E' && d[i + 2] == 'I' && (i + 3 >= n || IsWhite(d[i + 3]) || IsDelim(d[i + 3])))
            {
                i += 3;
                op.End = i;
                return;
            }
            i++;
        }
        i = n;
        op.End = n;
    }

    /// <summary>A number as a content stream token (no exponent, up to 4 decimals).</summary>
    public static string Num(double v)
    {
        if (Math.Abs(v) < 0.00005) return "0";
        var s = Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture);
        return s == "-0" ? "0" : s;
    }

    /// <summary>A string operand written as a hex string.</summary>
    public static string HexString(byte[] bytes, int offset, int count)
    {
        var sb = new StringBuilder(count * 2 + 2).Append('<');
        for (int k = 0; k < count; k++) sb.Append(bytes[offset + k].ToString("X2", CultureInfo.InvariantCulture));
        return sb.Append('>').ToString();
    }
}
