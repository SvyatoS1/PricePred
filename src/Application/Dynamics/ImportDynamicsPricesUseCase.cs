using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Application.Dynamics;

/// <summary>
/// Reads the active prices of every linked product from Dynamics 365 and applies the ones that changed there (each with an
/// audit row, source Dynamics). Dynamics being unreachable is not an error for the rest of the system: the products keep
/// their last known good prices, the failure is recorded on the run (shown on the dashboard), and nothing is thrown.
/// A product whose newer local price is still on its way to Dynamics is never overwritten.
/// </summary>
public sealed class ImportDynamicsPricesUseCase(
    IProductRepository products, IDynamicsClient dynamics, IDynamicsSyncRunRepository runs, TimeProvider time,
    DynamicsSyncOptions options)
{
    internal const int MaxErrorLength = 2000;

    public async Task<DynamicsSyncRun> ExecuteAsync(CancellationToken ct = default)
    {
        var run = new DynamicsSyncRun { StartedAt = Now() };
        var linked = await products.GetLinkedPricesAsync(ct);
        run.Requested = linked.Count;

        var byExternalId = linked.ToDictionary(p => p.ExternalId, StringComparer.Ordinal);
        var batches = linked.Chunk(options.ImportBatchSize).ToList();
        var errors = new List<string>();
        int failedBatches = 0, failuresInARow = 0;

        foreach (var batch in batches)
        {
            if (failuresInARow >= options.MaxConsecutiveFailures)
            {
                failedBatches++;   // not attempted: Dynamics is evidently down; these products keep their last known prices
                continue;
            }

            IReadOnlyList<DynamicsPriceDto> prices;
            try
            {
                prices = (await dynamics.GetActivePricesAsync(batch.Select(p => p.ExternalId))).ToList();
                failuresInARow = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                failedBatches++;
                failuresInARow++;
                errors.Add(PushPendingPricesUseCase.Describe(ex));
                continue;
            }

            var requested = batch.Select(p => p.ExternalId).ToHashSet(StringComparer.Ordinal);
            var answered = new HashSet<string>(StringComparer.Ordinal);
            var priced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var price in prices)
            {
                // Dynamics may echo ids we did not ask for, or one id twice: only the first answer for a requested id counts.
                if (!requested.Contains(price.ExternalProductId) || !answered.Add(price.ExternalProductId)) continue;
                var product = byExternalId[price.ExternalProductId];
                run.Received++;

                if (price.Price <= 0m) continue;   // no usable price: counted as missing below
                priced.Add(price.ExternalProductId);

                var newPrice = Math.Round(price.Price, 4, MidpointRounding.AwayFromZero);   // the column's precision
                if (newPrice == product.CurrentPrice) continue;

                var now = Now();
                var applied = await products.TryApplyExternalPriceAsync(
                    new ExternalPriceChange(product.ProductId, product.CurrentPrice, newPrice, now, now - options.PushSettleWindow), ct);
                if (applied) run.Updated++;
                else run.Skipped++;
            }

            run.Missing += batch.Count(p => !priced.Contains(p.ExternalId));
        }

        if (failedBatches > 0)
        {
            // Products of failed batches are neither "missing" nor updated: they simply keep their last known prices.
            errors.Insert(0, $"{failedBatches} of {batches.Count} batches could not be read from Dynamics 365; those products keep their last known prices.");
        }

        run.Succeeded = failedBatches == 0;
        run.Error = errors.Count == 0 ? null : Truncate(string.Join(" | ", errors.Distinct().Take(4)));
        run.FinishedAt = Now();
        await runs.AddAsync(run, ct);
        return run;
    }

    private static string Truncate(string text) => text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
