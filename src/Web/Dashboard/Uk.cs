using System.Globalization;
using PricePred.Domain.Enums;

namespace PricePred.Web.Dashboard;

/// <summary>Ukrainian UI strings and number formatting. The UI is Ukrainian only (CLAUDE.md section 14).</summary>
public static class Uk
{
    public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("uk-UA");

    public static string Price(decimal value) => value.ToString("N2", Culture);

    public static string Percent(decimal fraction) => fraction.ToString("+0.0%;-0.0%;0.0%", Culture);

    public static string Number(double value, int digits = 1) => value.ToString("N" + digits, Culture);

    /// <summary>The managers' time zone. Containers usually run in UTC, so "local time" of the server would be wrong for them.</summary>
    public static readonly TimeZoneInfo DisplayZone = FindDisplayZone();

    public static string DateTime(System.DateTime utc)
    {
        var asUtc = System.DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(asUtc, DisplayZone).ToString("dd.MM.yyyy HH:mm", Culture);
    }

    private static TimeZoneInfo FindDisplayZone()
    {
        // IANA id on Linux/macOS (and Windows with ICU), Windows id as a fallback; the server's local zone as a last resort.
        foreach (var id in new[] { "Europe/Kyiv", "Europe/Kiev", "FLE Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Local;
    }

    public static string Status(RecommendationStatus status) => status switch
    {
        RecommendationStatus.PendingReview => "Очікує перегляду",
        RecommendationStatus.Confirmed => "Підтверджено",
        RecommendationStatus.ManuallyAdjusted => "Змінено вручну",
        RecommendationStatus.SystemAdjusted => "Скориговано системою",
        RecommendationStatus.Superseded => "Замінено новою",
        _ => status.ToString(),
    };

    public static string Source(AuditSource source) => source switch
    {
        AuditSource.Model => "Модель",
        AuditSource.GuardrailSystem => "Система обмежень",
        AuditSource.Manager => "Менеджер",
        _ => source.ToString(),
    };

    /// <summary>Human names for the model's features (see FeatureVector.Names); unknown names are shown as they are.</summary>
    public static string Feature(string name) => name switch
    {
        "price" => "Ціна",
        "competitor_price" => "Ціна конкурентів",
        "seasonality" => "Сезонність",
        "stock_level" => "Рівень запасів",
        "category_encoded" => "Категорія товару",
        "historical_avg_price" => "Середня ціна за попередні місяці",
        "historical_avg_demand" => "Середній попит за попередні місяці",
        _ => name,
    };

    public static string BindingMessage(PriceBound bound) => bound == PriceBound.Upper
        ? "Модель обрала б вищу ціну, але ваша політика зміни цін обмежує її."
        : "Модель обрала б нижчу ціну, але ваша політика зміни цін (мінімальна маржа / межі) не дозволяє цього.";
}
