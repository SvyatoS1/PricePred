using System.Globalization;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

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
        AuditSource.Dynamics => "Dynamics 365",
        _ => source.ToString(),
    };

    public static string Role(UserRole role) => role switch
    {
        UserRole.Administrator => "Адміністратор",
        UserRole.PricingManager => "Менеджер з ціноутворення",
        _ => role.ToString(),
    };

    /// <summary>A money value as the rule editor shows it: keeps every stored decimal, so opening and saving never rounds anything.</summary>
    public static string EditableAmount(decimal value) => value.ToString("0.00##", Culture);

    /// <summary>A fraction (0.125) as the percent the rule editor shows (12,5).</summary>
    public static string EditablePercent(decimal fraction) => (fraction * 100m).ToString("0.##", Culture);

    public static string PercentValue(decimal fraction) => $"{EditablePercent(fraction)} %";

    /// <summary>A multiplier as the rule editor shows it: 1,5.</summary>
    public static string EditableMultiplier(decimal value) => value.ToString("0.0###", Culture);

    /// <summary>What a change of a product's rules changed, field by field, for the history.</summary>
    public static IReadOnlyList<string> RuleDifferences(ProductRules before, ProductRules after)
    {
        var lines = new List<string>();
        void Amount(string name, decimal old, decimal now)
        {
            if (old != now) lines.Add($"{name}: {EditableAmount(old)} → {EditableAmount(now)}");
        }
        void Fraction(string name, decimal old, decimal now)
        {
            if (old != now) lines.Add($"{name}: {PercentValue(old)} → {PercentValue(now)}");
        }

        Amount("Собівартість", before.Cost, after.Cost);
        Amount("Мінімальна ціна", before.MinPrice, after.MinPrice);
        Amount("Максимальна ціна", before.MaxPrice, after.MaxPrice);
        Fraction("Мінімальна маржа", before.MinMarginThreshold, after.MinMarginThreshold);
        Fraction("Максимальна зміна ціни", before.MaxPriceChangePercent, after.MaxPriceChangePercent);
        if (before.IsActive != after.IsActive) lines.Add(after.IsActive ? "Товар активовано" : "Товар деактивовано");
        if (before.IsEmergencyDeficit != after.IsEmergencyDeficit)
            lines.Add(after.IsEmergencyDeficit ? "Увімкнено режим аварійного дефіциту" : "Режим аварійного дефіциту вимкнено");
        if (before.EmergencyCeilingMultiplier != after.EmergencyCeilingMultiplier)
            lines.Add($"Стеля під час дефіциту: × {EditableMultiplier(before.EmergencyCeilingMultiplier)} → × {EditableMultiplier(after.EmergencyCeilingMultiplier)}");
        return lines;
    }

    public static string PushStatus(PricePushStatus status) => status switch
    {
        PricePushStatus.Pending => "Очікує передачі",
        PricePushStatus.Succeeded => "Передано",
        PricePushStatus.Failed => "Помилка передачі",
        PricePushStatus.Superseded => "Замінено новішою ціною",
        _ => status.ToString(),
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
        "demand_lag1" => "Продажі минулого місяця",
        "demand_lag2" => "Продажі два місяці тому",
        "demand_lag3" => "Продажі три місяці тому",
        "demand_mean6" => "Середні продажі за пів року",
        "months_since_first_sale" => "Місяців від першого продажу",
        "active_share3" => "Регулярність продажів",
        "demand_last_7_days" => "Продажі за 7 днів до початку місяця",
        _ => name,
    };

    public static string BindingMessage(PriceBound bound) => bound switch
    {
        PriceBound.Upper => "Система обрала б вищу ціну, але ваша політика зміни цін обмежує її.",
        PriceBound.VolumeCap => "Вища ціна дала б більший прибуток, але очікуване падіння продажів перевищило б дозволений ліміт.",
        _ => "Система обрала б нижчу ціну, але ваша політика зміни цін (мінімальна маржа / межі) не дозволяє цього.",
    };

    /// <summary>Short form of <see cref="BindingMessage"/> for table cells.</summary>
    public static string BindingLabel(PriceBound bound) => bound switch
    {
        PriceBound.Upper => "▲ верхня межа",
        PriceBound.VolumeCap => "▲ ліміт обсягу",
        _ => "▼ нижня межа",
    };
}
