using System.Globalization;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.Dynamics;

/// <summary>
/// Reads the price of every linked product from the ERP and applies the ones that changed there. The ERP being unreachable
/// is not an error for the rest of the system: the products keep their last known good prices, the failure is recorded on
/// the run (shown on the dashboard), and nothing is thrown. A product whose newer local price is still on its way to the
/// ERP is never overwritten.
/// <para>
/// Guardrails run on every price, whatever its origin, so also on prices read from the ERP. A price within the product's
/// rules is applied as the ERP reported it (audit source Dynamics). A price that breaks them is corrected into the allowed
/// interval: the correction is applied here (audit source GuardrailSystem) and queued for delivery back to the ERP, so the
/// shop does not keep selling at a price the rules forbid.
/// </para>
/// </summary>
public sealed class ImportDynamicsPricesUseCase(
    IProductRepository products, IErpClient erp, IDynamicsSyncRunRepository runs, IPriceGuardrailService guardrails,
    IPricePushTrigger pushTrigger, TimeProvider time, ErpSyncOptions options)
{
    internal const int MaxErrorLength = 2000;
    internal const int MaxAdjustmentDetailLength = 2000;
    internal const int AdjustmentExamples = 10;

    public async Task<DynamicsSyncRun> ExecuteAsync(CancellationToken ct = default)
    {
        var run = new DynamicsSyncRun { StartedAt = Now() };
        var linked = await products.GetLinkedProductsAsync(ct);
        run.Requested = linked.Count;

        var byExternalId = linked.ToDictionary(p => p.ExternalId!, StringComparer.Ordinal);
        var batches = linked.Chunk(options.ImportBatchSize).ToList();
        var errors = new List<string>();
        var adjustments = new List<string>();
        int failedBatches = 0, failuresInARow = 0;

        foreach (var batch in batches)
        {
            if (failuresInARow >= options.MaxConsecutiveFailures)
            {
                failedBatches++;   // not attempted: the ERP is evidently down; these products keep their last known prices
                continue;
            }

            IReadOnlyList<ErpPriceDto> prices;
            try
            {
                prices = (await erp.GetActivePricesAsync(batch.Select(p => p.ExternalId!))).ToList();
                failuresInARow = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                failedBatches++;
                failuresInARow++;
                errors.Add(PushPendingPricesUseCase.Describe(ex));
                continue;
            }

            var requested = batch.Select(p => p.ExternalId!).ToHashSet(StringComparer.Ordinal);
            var answered = new HashSet<string>(StringComparer.Ordinal);
            var priced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var price in prices)
            {
                // The ERP may echo ids we did not ask for, or one id twice: only the first answer for a requested id counts.
                if (!requested.Contains(price.ExternalProductId) || !answered.Add(price.ExternalProductId)) continue;
                var product = byExternalId[price.ExternalProductId];
                run.Received++;

                if (price.Price <= 0m) continue;   // no usable price: counted as missing below
                priced.Add(price.ExternalProductId);

                var erpPrice = Math.Round(price.Price, 4, MidpointRounding.AwayFromZero);   // the column's precision
                if (erpPrice == product.CurrentPrice) continue;

                var now = Now();
                GuardrailResult check;
                try
                {
                    check = guardrails.Validate(product, erpPrice, product.CurrentPrice);
                }
                catch (ArgumentException ex)
                {
                    // The product's own rules are unusable (the database constraints should prevent this): leave it alone.
                    run.Skipped++;
                    errors.Add($"{product.ExternalId}: the product's pricing rules are invalid ({ex.Message}); its price was not changed.");
                    continue;
                }
                var change = check.IsAdjusted
                    ? new ExternalPriceChange(product.Id, product.CurrentPrice, check.Price, now, now - options.PushSettleWindow,
                        AuditSource.GuardrailSystem, product.RulesVersion, CorrectionPushExternalId: product.ExternalId)
                    : new ExternalPriceChange(product.Id, product.CurrentPrice, erpPrice, now, now - options.PushSettleWindow,
                        AuditSource.Dynamics, product.RulesVersion);

                if (!await products.TryApplyExternalPriceAsync(change, ct))
                {
                    run.Skipped++;
                    continue;
                }

                if (!check.IsAdjusted)
                {
                    run.Updated++;
                    continue;
                }

                run.Adjusted++;
                if (adjustments.Count < AdjustmentExamples)
                    adjustments.Add(DescribeAdjustment(product.ExternalId!, erpPrice, check.Price, check.Reason));
            }

            run.Missing += batch.Count(p => !priced.Contains(p.ExternalId!));
        }

        // Corrections wait in the outbox like any decided price; ask for them to be sent now rather than at the next minute.
        if (run.Adjusted > 0) pushTrigger.RequestDelivery();

        if (failedBatches > 0)
        {
            // Products of failed batches are neither "missing" nor updated: they simply keep their last known prices.
            errors.Insert(0, $"{failedBatches} of {batches.Count} batches could not be read from the ERP; those products keep their last known prices.");
        }

        run.Succeeded = failedBatches == 0;
        run.Error = errors.Count == 0 ? null : Truncate(string.Join(" | ", errors.Distinct().Take(4)), MaxErrorLength);
        run.AdjustmentDetails = run.Adjusted == 0 ? null : Truncate(DescribeAdjustments(adjustments, run.Adjusted), MaxAdjustmentDetailLength);
        run.FinishedAt = Now();
        await runs.AddAsync(run, ct);
        return run;
    }

    internal static string DescribeAdjustment(string externalId, decimal erpPrice, decimal appliedPrice, string? reason) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{externalId}: ERP {erpPrice:0.00##} -> {appliedPrice:0.00##} ({reason ?? "outside the product's rules"})");

    private static string DescribeAdjustments(List<string> examples, int total) =>
        total > examples.Count ? $"{string.Join("; ", examples)}; and {total - examples.Count} more" : string.Join("; ", examples);

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
