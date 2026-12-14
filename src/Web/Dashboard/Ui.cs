using System.Globalization;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

namespace PricePred.Web.Dashboard;

/// <summary>UI strings and number/date formatting. The UI is English only.</summary>
public static class Ui
{
    /// <summary>English with day-first dates and "." as the decimal point: 1,234.56.</summary>
    public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-GB");

    public static string Price(decimal value) => value.ToString("N2", Culture);

    public static string Percent(decimal fraction) => fraction.ToString("+0.0%;-0.0%;0.0%", Culture);

    public static string Number(double value, int digits = 1) => value.ToString("N" + digits, Culture);

    /// <summary>The managers' time zone. Containers usually run in UTC, so "local time" of the server would be wrong for them.</summary>
    public static readonly TimeZoneInfo DisplayZone = FindDisplayZone();

    /// <summary>"14 Dec 2026 10:30": month as a word, so day and month can never be confused.</summary>
    public static string DateTime(System.DateTime utc)
    {
        var asUtc = System.DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(asUtc, DisplayZone).ToString("d MMM yyyy HH:mm", Culture);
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
        RecommendationStatus.PendingReview => "Awaiting review",
        RecommendationStatus.Confirmed => "Confirmed",
        RecommendationStatus.ManuallyAdjusted => "Manually adjusted",
        RecommendationStatus.SystemAdjusted => "Adjusted by the system",
        RecommendationStatus.Superseded => "Replaced by a newer one",
        _ => status.ToString(),
    };

    public static string Source(AuditSource source) => source switch
    {
        AuditSource.Model => "Model",
        AuditSource.GuardrailSystem => "Guardrails",
        AuditSource.Manager => "Manager",
        AuditSource.Dynamics => "ERP",
        _ => source.ToString(),
    };

    public static string Role(UserRole role) => role switch
    {
        UserRole.Administrator => "Administrator",
        UserRole.PricingManager => "Pricing manager",
        _ => role.ToString(),
    };

    /// <summary>A money value as the rule editor shows it: keeps every stored decimal, so opening and saving never rounds anything.</summary>
    public static string EditableAmount(decimal value) => value.ToString("0.00##", Culture);

    /// <summary>A fraction (0.125) as the percent the rule editor shows (12.5).</summary>
    public static string EditablePercent(decimal fraction) => (fraction * 100m).ToString("0.##", Culture);

    public static string PercentValue(decimal fraction) => $"{EditablePercent(fraction)}%";

    /// <summary>A multiplier as the rule editor shows it: 1.5.</summary>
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

        Amount("Cost", before.Cost, after.Cost);
        Amount("Minimum price", before.MinPrice, after.MinPrice);
        Amount("Maximum price", before.MaxPrice, after.MaxPrice);
        Fraction("Minimum margin", before.MinMarginThreshold, after.MinMarginThreshold);
        Fraction("Maximum price change", before.MaxPriceChangePercent, after.MaxPriceChangePercent);
        if (before.IsActive != after.IsActive) lines.Add(after.IsActive ? "Product activated" : "Product deactivated");
        if (before.IsEmergencyDeficit != after.IsEmergencyDeficit)
            lines.Add(after.IsEmergencyDeficit ? "Emergency shortage mode turned on" : "Emergency shortage mode turned off");
        if (before.EmergencyCeilingMultiplier != after.EmergencyCeilingMultiplier)
            lines.Add($"Ceiling during shortage: × {EditableMultiplier(before.EmergencyCeilingMultiplier)} → × {EditableMultiplier(after.EmergencyCeilingMultiplier)}");
        return lines;
    }

    public static string PushStatus(PricePushStatus status) => status switch
    {
        PricePushStatus.Pending => "Waiting to be sent",
        PricePushStatus.Succeeded => "Delivered",
        PricePushStatus.Failed => "Delivery failed",
        PricePushStatus.Superseded => "Replaced by a newer price",
        _ => status.ToString(),
    };

    /// <summary>Human names for the model's features (see FeatureVector.Names); unknown names are shown as they are.</summary>
    public static string Feature(string name) => name switch
    {
        "price" => "Price",
        "competitor_price" => "Competitor price",
        "seasonality" => "Seasonality",
        "stock_level" => "Stock level",
        "category_encoded" => "Product category",
        "historical_avg_price" => "Average price in previous months",
        "historical_avg_demand" => "Average demand in previous months",
        "demand_lag1" => "Sales last month",
        "demand_lag2" => "Sales two months ago",
        "demand_lag3" => "Sales three months ago",
        "demand_mean6" => "Average sales over six months",
        "months_since_first_sale" => "Months since the first sale",
        "active_share3" => "Sales regularity",
        "demand_last_7_days" => "Sales in the 7 days before the month",
        _ => name,
    };

    public static string BindingMessage(PriceBound bound) => bound switch
    {
        PriceBound.Upper => "The system would choose a higher price, but your price change policy limits it.",
        PriceBound.VolumeCap => "A higher price would bring more profit, but the expected drop in sales would exceed the allowed limit.",
        _ => "The system would choose a lower price, but your price change policy (minimum margin / limits) does not allow it.",
    };

    /// <summary>Short form of <see cref="BindingMessage"/> for table cells.</summary>
    public static string BindingLabel(PriceBound bound) => bound switch
    {
        PriceBound.Upper => "▲ upper limit",
        PriceBound.VolumeCap => "▲ volume limit",
        _ => "▼ lower limit",
    };
}
