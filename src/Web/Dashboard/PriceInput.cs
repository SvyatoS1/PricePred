using System.Globalization;

namespace PricePred.Web.Dashboard;

/// <summary>
/// Parses and range-checks a manually typed price for the manager UI (client-side validation). The server repeats the
/// same rules authoritatively (OverrideRecommendationUseCase); this only gives instant, friendly feedback.
/// </summary>
public static class PriceInput
{
    /// <returns>An error message for the user, or null when <paramref name="text"/> is a valid price inside [lower, upper].</returns>
    public static string? Validate(string? text, decimal lower, decimal upper, out decimal price)
    {
        price = 0m;
        if (string.IsNullOrWhiteSpace(text)) return "Enter a price.";

        if (!TryParseNumber(text, out price)) return "The price must be a number, for example 99.90.";

        if (price <= 0m) return "The price must be greater than zero.";
        if (decimal.Round(price, 2) != price) return "Use at most two decimal places.";
        if (price < lower || price > upper)
            return $"Allowed range: {Ui.Price(lower)} to {Ui.Price(upper)}.";
        return null;
    }

    /// <summary>
    /// Reads a number the way people type it: "1234.5", "1,234.50", "1 234.50", or with a decimal comma ("1234,5").
    /// With both a dot and a comma the comma groups thousands; a comma alone is a decimal comma. Spaces are ignored.
    /// </summary>
    public static bool TryParseNumber(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.Trim().Replace(" ", "", StringComparison.Ordinal).Replace("\u00A0", "", StringComparison.Ordinal);
        normalized = normalized.Contains('.') ? normalized.Replace(",", "", StringComparison.Ordinal) : normalized.Replace(',', '.');
        return decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }
}
