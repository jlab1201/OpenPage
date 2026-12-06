using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenPage.Document;

/// <summary>The Find what text isn't a valid pattern (Word: "...contains a Pattern Match expression which is not valid").</summary>
public sealed class PatternException : Exception
{
    public PatternException(string message) : base(message) { }
}

/*
 * Word's Find syntax → .NET Regex (written from Word's documented behaviour; no Word code).
 *
 * Special characters (both modes; "^" codes):
 *   ^p / ^13 paragraph mark   ^t / ^9 tab   ^l / ^11 manual line break   ^m / ^12 page break   ^^ caret
 *   ^? any character   ^# any digit   ^$ any letter   ^w white space   ^s non-breaking space   ^~ non-breaking hyphen
 *   ^- optional hyphen   ^+ em dash   ^= en dash   ^g picture   ^f footnote mark   ^e endnote mark   ^nnn / ^0nnn character code   ^unnnn Unicode
 * Wildcards ("Use wildcards"; always case-sensitive, like Word):
 *   ?  any one character          *  any string (lazy, within a paragraph)    @  one or more of the previous item
 *   {n} {n,} {n,m}  repeat the previous item ("{n;m}" also accepted)        <  start of word   >  end of word
 *   [abc] [a-z]  one of     [!abc] [!a-z]  none of     ( )  group (\1..\9 in Replace with; also usable in Find)
 *   \x  the character x literally (\( \) \[ \] \{ \} \< \> \? \* \@ \! \\ \^)
 * Replace with: ^& the found text, ^p ^t ^l ^m ^^ ^s ^~ ^- ^nnn, and with wildcards \1..\9 groups.
 */
public static class WordPattern
{
    // The index's control characters (see FindOptions.cs).
    public const char Para = '\r', LineBreak = '\v', PageBreak = '\f', Graphic = '\u0001', FootnoteMark = '\u0002', EndnoteMark = '\u0003';

    private const string WordChar = @"[\p{L}\p{N}_]";
    private const string Space = @"[ \t\u00A0\u2000-\u200B\u3000]";

    /// <summary>Builds the regex for a Find (text part only; formatting is checked by DocSearch).</summary>
    public static Regex Build(FindOptions o)
    {
        var body = o.UseWildcards ? TranslateWildcards(o.Text) : TranslatePlain(o.Text, o.IgnorePunctuation, o.IgnoreWhiteSpace);
        if (!o.UseWildcards)
        {
            if (o.WholeWord || o.MatchPrefix) body = $"(?<!{WordChar})" + body;
            if (o.WholeWord || o.MatchSuffix) body += $"(?!{WordChar})";
        }
        var options = RegexOptions.CultureInvariant | RegexOptions.Multiline;
        if (!o.MatchCase && !o.UseWildcards) options |= RegexOptions.IgnoreCase;
        try
        {
            return new Regex(body, options, TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException ex)
        {
            throw new PatternException("The Find What text contains a Pattern Match expression which is not valid. (" + ex.Message + ")");
        }
    }

    #region Plain text with ^ codes

    private static string TranslatePlain(string text, bool ignorePunct, bool ignoreSpace)
    {
        var units = new List<string>();
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '^' && i + 1 < text.Length)
            {
                var (pattern, used) = Caret(text, i, wildcards: false);
                units.Add(pattern);
                i += used - 1;
                continue;
            }
            if (ignoreSpace && char.IsWhiteSpace(c)) continue; // spaces in Find what are ignored too
            if (ignorePunct && char.IsPunctuation(c)) continue;
            units.Add(Regex.Escape(c.ToString()));
        }
        if (units.Count == 0) throw new PatternException("The Find What text has nothing to search for.");
        string gap = ignorePunct && ignoreSpace ? @"[\p{P} \t\u00A0]*" : ignorePunct ? @"\p{P}*" : ignoreSpace ? Space + "*" : null;
        return gap == null ? string.Concat(units) : string.Join(gap, units);
    }

    /// <summary>A "^x" code at <paramref name="i"/>: its pattern and how many characters it used.</summary>
    private static (string Pattern, int Used) Caret(string text, int i, bool wildcards)
    {
        var next = text[i + 1];
        switch (next)
        {
            case 'p': return (Regex.Escape(Para.ToString()), 2);
            case 't': return (@"\t", 2);
            case 'l': return (@"\v", 2);
            case 'm': return (@"\f", 2);
            case '^': return (@"\^", 2);
            case '?':
                if (wildcards) throw new PatternException("^? can't be used with wildcards (use ?).");
                return (@"[^\r\f]", 2);
            case '#': return (@"[0-9]", 2);
            case '$': return (@"\p{L}", 2);
            case 'w': return (Space + "+", 2);
            case 's': return (@"\u00A0", 2);
            case '~': return (@"\u2011", 2);
            case '-': return (@"\u00AD", 2);
            case 'g': return (@"\u0001", 2);
            case '+': return ("\u2014", 2);
            case '=': return ("\u2013", 2);
            case 'f': return (@"\u0002", 2);
            case 'e': return (@"\u0003", 2);
            case '&': throw new PatternException("^& can only be used in the Replace With box.");
            case 'u':
            {
                int j = i + 2;
                while (j < text.Length && char.IsDigit(text[j]) && j - i - 2 < 6) j++;
                if (j == i + 2) break;
                return (Regex.Escape(((char)int.Parse(text[(i + 2)..j], CultureInfo.InvariantCulture)).ToString()), j - i);
            }
        }
        if (char.IsDigit(next))
        {
            int j = i + 1;
            while (j < text.Length && char.IsDigit(text[j]) && j - i - 1 < 5) j++;
            var code = int.Parse(text[(i + 1)..j], CultureInfo.InvariantCulture);
            var ch = code switch { 13 => Para, 11 => LineBreak, 12 => PageBreak, _ => (char)code };
            return (Regex.Escape(ch.ToString()), j - i);
        }
        throw new PatternException($"\"^{next}\" is not a valid special character for the Find What box.");
    }

    #endregion

    #region Wildcards

    private static string TranslateWildcards(string text)
    {
        var sb = new StringBuilder();
        int depth = 0;
        bool canQuantify = false; // there is an item before an @ or {n,m}
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\\':
                    if (i + 1 >= text.Length) throw new PatternException("A \\ at the end of the Find What text has nothing to escape.");
                    var esc = text[++i];
                    if (char.IsDigit(esc) && esc != '0') sb.Append('\\').Append(esc); // back reference to a group
                    else sb.Append(Regex.Escape(esc.ToString()));
                    canQuantify = true;
                    break;
                case '?':
                    sb.Append(@"[^\r]");
                    canQuantify = true;
                    break;
                case '*':
                    sb.Append(@"[^\r]*?");
                    canQuantify = false;
                    break;
                case '@':
                    if (!canQuantify) throw new PatternException("@ must follow a character, [ ] set or ( ) group.");
                    sb.Append('+');
                    canQuantify = false;
                    break;
                case '{':
                {
                    var close = text.IndexOf('}', i);
                    if (close < 0 || !canQuantify) throw new PatternException("{n,m} must follow a character, [ ] set or ( ) group.");
                    var inner = text[(i + 1)..close].Replace(';', ',').Replace(" ", "");
                    if (!Regex.IsMatch(inner, @"^\d+(,\d*)?$")) throw new PatternException($"\"{{{inner}}}\" is not a valid repeat count.");
                    sb.Append('{').Append(inner).Append('}');
                    i = close;
                    canQuantify = false;
                    break;
                }
                case '<':
                    sb.Append($"(?<!{WordChar})(?={WordChar})");
                    canQuantify = false;
                    break;
                case '>':
                    sb.Append($"(?<={WordChar})(?!{WordChar})");
                    canQuantify = false;
                    break;
                case '(':
                    depth++;
                    sb.Append('(');
                    canQuantify = false;
                    break;
                case ')':
                    if (--depth < 0) throw new PatternException("The Find What text has a ) without a matching (.");
                    sb.Append(')');
                    canQuantify = true;
                    break;
                case '[':
                    i = CharacterClass(text, i, sb);
                    canQuantify = true;
                    break;
                case '^':
                    if (i + 1 >= text.Length) { sb.Append(@"\^"); canQuantify = true; break; }
                    var (pattern, used) = Caret(text, i, wildcards: true);
                    sb.Append(pattern);
                    i += used - 1;
                    canQuantify = true;
                    break;
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    canQuantify = true;
                    break;
            }
        }
        if (depth != 0) throw new PatternException("The Find What text has a ( without a matching ).");
        if (sb.Length == 0) throw new PatternException("The Find What text has nothing to search for.");
        return sb.ToString();
    }

    /// <summary>[abc], [a-z], [!abc]: returns the index of the closing bracket.</summary>
    private static int CharacterClass(string text, int start, StringBuilder sb)
    {
        int i = start + 1;
        var cls = new StringBuilder("[");
        if (i < text.Length && text[i] == '!') { cls.Append('^'); i++; }
        bool any = false;
        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (c == ']' && any)
            {
                if (cls[^1] == '^' && cls.Length == 2) throw new PatternException("[!] has nothing to exclude.");
                cls.Append(']');
                sb.Append(cls);
                return i;
            }
            if (c == '\\' && i + 1 < text.Length) c = text[++i];
            else if (c == '-' && any && i + 1 < text.Length && text[i + 1] != ']')
            {
                // A range: Word requires ascending order.
                var from = text[i - 1];
                var to = text[i + 1] == '\\' && i + 2 < text.Length ? text[i + 2] : text[i + 1];
                if (to < from) throw new PatternException($"The range \"{from}-{to}\" is in descending order.");
                cls.Append('-');
                continue;
            }
            if (c is '\\' or ']' or '[' or '^' or '-') cls.Append('\\');
            cls.Append(c switch { '\r' => @"\r", _ => c.ToString() });
            any = true;
        }
        throw new PatternException("The Find What text has a [ without a matching ].");
    }

    #endregion

    #region Replace with

    /// <summary>
    /// The text that replaces <paramref name="match"/> (index characters: '\r' new paragraph, '\v' line break, '\f' page break).
    /// </summary>
    public static string ExpandReplacement(string replace, Match match, bool wildcards)
    {
        if (string.IsNullOrEmpty(replace)) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < replace.Length; i++)
        {
            var c = replace[i];
            if (c == '^' && i + 1 < replace.Length)
            {
                var n = replace[i + 1];
                i++;
                switch (n)
                {
                    case '&': sb.Append(match?.Value ?? ""); continue;
                    case 'p': sb.Append(Para); continue;
                    case 't': sb.Append('\t'); continue;
                    case 'l': sb.Append(LineBreak); continue;
                    case 'm': sb.Append(PageBreak); continue;
                    case 'n': sb.Append(LineBreak); continue; // column break: closest equivalent
                    case '+': sb.Append('\u2014'); continue;
                    case '=': sb.Append('\u2013'); continue;
                    case '^': sb.Append('^'); continue;
                    case 's': sb.Append('\u00A0'); continue;
                    case '~': sb.Append('\u2011'); continue;
                    case '-': sb.Append('\u00AD'); continue;
                    case 'u':
                    {
                        int j = i + 1;
                        while (j < replace.Length && char.IsDigit(replace[j]) && j - i - 1 < 6) j++;
                        if (j > i + 1) { sb.Append((char)int.Parse(replace[(i + 1)..j], CultureInfo.InvariantCulture)); i = j - 1; continue; }
                        break;
                    }
                }
                if (char.IsDigit(n))
                {
                    int j = i;
                    while (j < replace.Length && char.IsDigit(replace[j]) && j - i < 5) j++;
                    var code = int.Parse(replace[i..j], CultureInfo.InvariantCulture);
                    sb.Append(code switch { 13 => Para, 11 => LineBreak, 12 => PageBreak, _ => (char)code });
                    i = j - 1;
                    continue;
                }
                throw new PatternException($"\"^{n}\" is not a valid special character for the Replace With box.");
            }
            if (wildcards && c == '\\' && i + 1 < replace.Length)
            {
                var n = replace[++i];
                if (char.IsDigit(n) && n != '0')
                {
                    var g = match?.Groups[n - '0'];
                    sb.Append(g is { Success: true } ? g.Value : "");
                }
                else sb.Append(n);
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Checks a Replace with text up front (so Replace All fails before changing anything).</summary>
    public static void ValidateReplacement(string replace, bool wildcards) => ExpandReplacement(replace, null, wildcards);

    #endregion
}
