using System.Text.RegularExpressions;

namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>
/// The workstation code (BR-01): stored trimmed with the casing the user typed, unique per site by <see cref="ToKey"/>
/// (trimmed, upper case, culture invariant).
/// </summary>
public static partial class CodeNormalizer
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    public static string Normalize(string? code) => code?.Trim() ?? string.Empty;

    public static string ToKey(string? code) => Normalize(code).ToUpperInvariant();

    /// <summary>Latin letters without accents, digits, '-' and '_', 1–20 characters, after trimming.</summary>
    public static bool HasValidFormat(string? code) => CodePattern().IsMatch(Normalize(code));
}
