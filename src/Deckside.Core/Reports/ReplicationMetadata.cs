using System.Globalization;
using System.Text.RegularExpressions;

namespace Deckside.Core.Reports;

/// <summary>
/// Reads <c>msDS-ReplAttributeMetaData</c> (one XML fragment per attribute) to know when an attribute last
/// changed. AD keeps no "disabled on" date; the last originating change of <c>userAccountControl</c> is the
/// closest one (it can also move for other flag changes, so it is shown as approximate).
/// </summary>
public static partial class ReplicationMetadata
{
    public const string Attribute = "msDS-ReplAttributeMetaData";

    [GeneratedRegex(@"<pszAttributeName>\s*(?<name>[^<]+?)\s*</pszAttributeName>.*?<ftimeLastOriginatingChange>\s*(?<time>[^<]+?)\s*</ftimeLastOriginatingChange>", RegexOptions.Singleline)]
    private static partial Regex Entry();

    public static DateTimeOffset? LastChange(IEnumerable<string> values, string attributeName)
    {
        foreach (var value in values)
        {
            foreach (Match m in Entry().Matches(value))
            {
                if (string.Equals(m.Groups["name"].Value, attributeName, StringComparison.OrdinalIgnoreCase) &&
                    DateTimeOffset.TryParse(m.Groups["time"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) &&
                    time.Year > 1601)
                {
                    return time;
                }
            }
        }

        return null;
    }
}
