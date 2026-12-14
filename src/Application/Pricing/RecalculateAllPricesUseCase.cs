using System.Collections.Concurrent;
using System.Diagnostics;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Application.Pricing;

public sealed class RecalculationOptions
{
    /// <summary>Upper bound on concurrent optimizations (CPU-bound, so defaults to the core count).</summary>
    public int MaxDegreeOfParallelism { get; set; } = Environment.ProcessorCount;

    /// <summary>Recommendations persisted per database round-trip.</summary>
    public int BatchSize { get; set; } = 500;
}

public sealed record RecalculationFailure(Guid ProductId, string Error, bool FellBackToLastKnownGood);

public sealed record RecalculationResult(
    int Total, int Generated, int FellBack, int Failed, IReadOnlyList<RecalculationFailure> Failures, TimeSpan Duration)
{
    /// <summary>Nothing could be generated although products exist: almost certainly a systemic fault (e.g. the model).</summary>
    public bool IsTotalFailure => Total > 0 && Generated == 0;
}

/// <summary>
/// Full-catalog recalculation. All I/O happens before (load) and after (save) the parallel section, because
/// DbContext is not thread-safe and the optimization itself is pure CPU work.
/// A product whose optimization throws keeps its last known good recommendation; it never fails the batch.
/// </summary>
public sealed class RecalculateAllPricesUseCase
{
    private readonly IProductRepository _products;
    private readonly IProductSignalsProvider _signals;
    private readonly IPriceRecommendationRepository _recommendations;
    private readonly IRecommendationGenerator _generator;
    private readonly TimeProvider _time;
    private readonly RecalculationOptions _options;

    public RecalculateAllPricesUseCase(
        IProductRepository products, IProductSignalsProvider signals, IPriceRecommendationRepository recommendations,
        IRecommendationGenerator generator, TimeProvider time, RecalculationOptions options)
    {
        _products = products;
        _signals = signals;
        _recommendations = recommendations;
        _generator = generator;
        _time = time;
        _options = options;
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDegreeOfParallelism, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.BatchSize, 1);
    }

    public async Task<RecalculationResult> ExecuteAsync(CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var asOf = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

        var products = await _products.GetActiveProductsAsync(ct);
        if (products.Count == 0) return new RecalculationResult(0, 0, 0, 0, Array.Empty<RecalculationFailure>(), stopwatch.Elapsed);

        var signals = await _signals.GetSignalsAsync(products, asOf, ct);
        var previous = await _recommendations.GetLatestForProductsAsync(products.Select(p => p.Id).ToArray(), ct);

        var generated = new ConcurrentBag<PriceRecommendation>();
        var failures = new ConcurrentBag<RecalculationFailure>();
        var defaults = new ProductSignals(null, StockProxy.Estimate(null)); // no history: the training-time defaults

        Parallel.ForEach(
            products,
            new ParallelOptions { MaxDegreeOfParallelism = _options.MaxDegreeOfParallelism, CancellationToken = ct },
            product =>
            {
                try
                {
                    generated.Add(_generator.Generate(product, signals.GetValueOrDefault(product.Id, defaults), asOf));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add(new RecalculationFailure(product.Id, ex.Message, previous.ContainsKey(product.Id)));
                }
            });

        foreach (var batch in generated.Chunk(_options.BatchSize))
            await _recommendations.SaveRangeAsync(batch, ct);

        var failureList = failures.ToList();
        int fellBack = failureList.Count(f => f.FellBackToLastKnownGood);
        return new RecalculationResult(
            products.Count, generated.Count, fellBack, failureList.Count - fellBack, failureList, stopwatch.Elapsed);
    }
}
