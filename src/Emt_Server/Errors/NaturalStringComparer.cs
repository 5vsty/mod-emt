using System.Globalization;

namespace FSDEV.MOD.Emt.Emt_Server.Errors;

/// <summary>
/// Compares texts the way the operator page sorts the codes (errorCodeGrid.ts: localeCompare with numeric and base sensitivity): runs of digits compare as numbers
/// ("E2" before "E10"), everything else compares without regard to case or accents. Backend and page have to pick and order the same codes.
/// </summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    private const CompareOptions TEXT_OPTIONS = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public int Compare(string? x, string? y)
    {
        x ??= string.Empty;
        y ??= string.Empty;
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            var xDigit = char.IsAsciiDigit(x[i]);
            var yDigit = char.IsAsciiDigit(y[j]);
            if (xDigit && yDigit)
            {
                var xEnd = i;
                while (xEnd < x.Length && char.IsAsciiDigit(x[xEnd]))
                {
                    xEnd++;
                }

                var yEnd = j;
                while (yEnd < y.Length && char.IsAsciiDigit(y[yEnd]))
                {
                    yEnd++;
                }

                var xNumber = x[i..xEnd].TrimStart('0');
                var yNumber = y[j..yEnd].TrimStart('0');
                var byLength = xNumber.Length.CompareTo(yNumber.Length);
                var byValue = byLength != 0 ? byLength : string.CompareOrdinal(xNumber, yNumber);
                if (byValue != 0)
                {
                    return byValue;
                }

                i = xEnd;
                j = yEnd;
                continue;
            }

            if (xDigit != yDigit)
            {
                // a digit sorts before a letter (as in the ICU collation of the browser)
                return xDigit ? -1 : 1;
            }

            var xTextEnd = i;
            while (xTextEnd < x.Length && !char.IsAsciiDigit(x[xTextEnd]))
            {
                xTextEnd++;
            }

            var yTextEnd = j;
            while (yTextEnd < y.Length && !char.IsAsciiDigit(y[yTextEnd]))
            {
                yTextEnd++;
            }

            var byText = string.Compare(x[i..xTextEnd], y[j..yTextEnd], CultureInfo.InvariantCulture, TEXT_OPTIONS);
            if (byText != 0)
            {
                return byText;
            }

            i = xTextEnd;
            j = yTextEnd;
        }

        var byRest = (x.Length - i).CompareTo(y.Length - j);
        return byRest != 0 ? byRest : string.CompareOrdinal(x, y);
    }
}
