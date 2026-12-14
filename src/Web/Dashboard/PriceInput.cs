using System.Globalization;

namespace PricePred.Web.Dashboard;

/// <summary>
/// Parses and range-checks a manually typed price for the manager UI (client-side validation). The server repeats the
/// same rules authoritatively (OverrideRecommendationUseCase); this only gives instant, friendly feedback.
/// </summary>
public static class PriceInput
{
    /// <returns>An error message in Ukrainian, or null when <paramref name="text"/> is a valid price inside [lower, upper].</returns>
    public static string? Validate(string? text, decimal lower, decimal upper, out decimal price)
    {
        price = 0m;
        if (string.IsNullOrWhiteSpace(text)) return "Введіть ціну.";

        if (!TryParseNumber(text, out price)) return "Ціна має бути числом, наприклад 99,90.";

        if (price <= 0m) return "Ціна має бути більшою за нуль.";
        if (decimal.Round(price, 2) != price) return "Вкажіть не більше двох знаків після коми.";
        if (price < lower || price > upper)
            return $"Дозволений діапазон: від {Uk.Price(lower)} до {Uk.Price(upper)}.";
        return null;
    }

    /// <summary>Reads a number the way people type it here: comma or dot, spaces as thousands separators.</summary>
    public static bool TryParseNumber(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.Trim().Replace(',', '.').Replace(" ", "", StringComparison.Ordinal).Replace("\u00A0", "", StringComparison.Ordinal);
        return decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }
}
