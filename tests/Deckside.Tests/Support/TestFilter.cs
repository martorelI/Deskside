using System.Globalization;
using System.Text;
using Deckside.Core.Directory;

namespace Deckside.Tests.Support;

/// <summary>
/// A small LDAP filter evaluator for the in-memory directory: (a=v), (a=prefix*), (a=*), (&...), (|...), (!...).
/// objectCategory=person matches users (as AD does for user objects that are not computers).
/// </summary>
internal static class TestFilter
{
    public static bool Matches(string filter, DirectoryObject o)
    {
        var pos = 0;
        var result = Parse(filter, ref pos, o);
        return result;
    }

    private static bool Parse(string f, ref int pos, DirectoryObject o)
    {
        Expect(f, ref pos, '(');
        bool result;
        var op = f[pos];
        if (op is '&' or '|')
        {
            pos++;
            var values = new List<bool>();
            while (f[pos] == '(')
            {
                values.Add(Parse(f, ref pos, o));
            }

            result = op == '&' ? values.All(v => v) : values.Any(v => v);
        }
        else if (op == '!')
        {
            pos++;
            result = !Parse(f, ref pos, o);
        }
        else
        {
            var end = f.IndexOf(')', pos);
            var item = f[pos..end];
            pos = end;
            var eq = item.IndexOf('=', StringComparison.Ordinal);
            var attribute = item[..eq];
            var raw = item[(eq + 1)..];
            result = Compare(o, attribute, raw);
        }

        Expect(f, ref pos, ')');
        return result;
    }

    private static bool Compare(DirectoryObject o, string attribute, string raw)
    {
        if (string.Equals(attribute, "objectCategory", StringComparison.OrdinalIgnoreCase) && string.Equals(raw, "person", StringComparison.OrdinalIgnoreCase))
        {
            return o.HasClass("user") && !o.IsComputer;
        }

        var values = string.Equals(attribute, "distinguishedName", StringComparison.OrdinalIgnoreCase) ? [o.Dn] : o.GetAll(attribute);
        if (raw == "*")
        {
            return values.Count > 0;
        }

        if (raw.EndsWith('*') && !raw.EndsWith("\\2a", StringComparison.OrdinalIgnoreCase))
        {
            var prefix = Unescape(raw[..^1]);
            return values.Any(v => v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        var value = Unescape(raw);
        return values.Any(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));
    }

    private static string Unescape(string s)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 2 < s.Length)
            {
                sb.Append((char)int.Parse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                i += 2;
            }
            else
            {
                sb.Append(s[i]);
            }
        }

        return sb.ToString();
    }

    private static void Expect(string f, ref int pos, char c)
    {
        if (pos >= f.Length || f[pos] != c)
        {
            throw new FormatException("Filter: expected '" + c + "' at " + pos.ToString(CultureInfo.InvariantCulture) + " in " + f);
        }

        pos++;
    }
}
