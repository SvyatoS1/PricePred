// EVIDENCE COPY (2026-11-30) of experiments/onnx_benchmark/Program.cs. Differences are marked "EVIDENCE:" and only ADD output
// (raw per-call latencies, per-repeat throughput times); warm-up, call counts, repeats and timed code are identical.
//
// Section 4 benchmark: ONNX Runtime inference of the production demand model (rf-v4-*) through the production classes.
//
//   input.json  (written by experiments/run_section4_v4_benchmarks.py): the model path and the 1 916 real Olist SKUs, each with
//               its cost, price corridor, category elasticity and the 14-feature base vector of its latest month.
//   output.json the measurements.
//
// Measured, after warming up the JIT and the ONNX session:
//   1. one PredictDemand(float[14]) call: latency distribution on one thread, and throughput with all cores;
//   2. a full catalog recalculation of 1 916 and of 10 000 SKUs (10 000 = the real SKUs cycled, prices scaled by a seeded random
//      factor in [0.9, 1.1]) in two ways:
//        production  PriceOptimizer.OptimizePrice + PriceGuardrailService.Validate, as RecommendationGenerator calls them
//                    (since schema v3 the forest is asked ONCE per SKU, the price comes from the category elasticity);
//        grid        the original algorithm of spec section 6: the forest is asked at every 1.00 step of the feasible corridor;
//      each sequentially and with Parallel.ForEach (MaxDegreeOfParallelism = core count, as RecalculateAllPricesUseCase).
// Database I/O, feature building and SHAP lookup are not included: this isolates inference + optimisation.
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Ml;

// EVIDENCE: optional third argument = directory for raw measurements (the original accepts exactly two arguments).
if (args.Length is not (2 or 3))
{
    Console.Error.WriteLine("usage: OnnxBenchmark <input.json> <output.json> [raw-output-dir]");
    return 2;
}
if (args.Length == 3) { EvidenceRaw.Dir = args[2]; Directory.CreateDirectory(args[2]); }

var input = JsonSerializer.Deserialize<BenchInput>(File.ReadAllText(args[0]))
            ?? throw new InvalidOperationException("empty input");
const int Repeats = 5;
int cores = Environment.ProcessorCount;
var results = new Dictionary<string, object?>();
Log($"model {input.ModelVersion}, {input.Products.Count} SKUs, {cores} logical cores");

using var forecast = new OnnxDemandForecastService(input.ModelPath);
var real = input.Products.Select(p => p.ToCatalogItem()).ToList();
var big = Scale(real, 10_000, seed: 42);

// --- warm-up: JIT (tiered compilation reaches tier 1 after ~30 calls + background), ONNX session allocations
var sw = Stopwatch.StartNew();
for (int i = 0; i < 5_000; i++) forecast.PredictDemand(real[i % real.Count].Features);
ProductionPass(real, forecast, parallel: false);
ProductionPass(real, forecast, parallel: true);
GridPass(real, forecast, parallel: true);
Log($"warm-up {sw.Elapsed.TotalSeconds:F1}s");

// --- 1. single-call latency and throughput
EvidenceRaw.Label = "default_session";   // EVIDENCE: label for raw files
results["latency_default_session"] = Latency(forecast, real, calls: 100_000);
results["throughput_parallel_default_session"] = Throughput(forecast, real, calls: 400_000, cores);
using (var single = new RawOnnxForecast(input.ModelPath, intraOpThreads: 1))
{
    for (int i = 0; i < 5_000; i++) single.PredictDemand(real[i % real.Count].Features);
    EvidenceRaw.Label = "intra_op_1";    // EVIDENCE: label for raw files
    results["latency_intra_op_1"] = Latency(single, real, calls: 100_000);
    results["throughput_parallel_intra_op_1"] = Throughput(single, real, calls: 400_000, cores);
}

// --- 2. full catalog recalculation
var catalogs = new List<object>();
foreach (var (label, items) in new[] { ("1916", real), ("10000", big) })
{
    long productionCalls = CountCalls(items, ProductionPass);
    long gridCalls = CountCalls(items, GridPass);
    foreach (var (mode, calls, pass) in new (string, long, Func<List<CatalogItem>, IDemandForecastService, bool, int>)[]
             { ("production", productionCalls, ProductionPass), ("grid", gridCalls, GridPass) })
    {
        foreach (bool parallel in new[] { false, true })
        {
            var seconds = new List<double>();
            for (int r = 0; r < Repeats; r++)
            {
                var t = Stopwatch.StartNew();
                pass(items, forecast, parallel);
                seconds.Add(t.Elapsed.TotalSeconds);
            }
            var row = new
            {
                skus = items.Count, mode, parallel, threads = parallel ? cores : 1, model_calls = calls,
                calls_per_sku = (double)calls / items.Count, repeats = Repeats,
                seconds_mean = seconds.Average(), seconds_std = Std(seconds), seconds_min = seconds.Min(), seconds_all = seconds,
                us_per_call = seconds.Average() * 1e6 / calls, skus_per_second = items.Count / seconds.Average(),
            };
            catalogs.Add(row);
            Log($"catalog {label,5} {mode,-10} {(parallel ? "parallel" : "1 thread"),-8} calls {calls,7}  " +
                $"{row.seconds_mean,8:F3}s +/- {row.seconds_std:F3}  ({row.us_per_call:F1} us/call)");
        }
    }
}
results["catalog"] = catalogs;

results["environment"] = new
{
    model_version = input.ModelVersion,
    model_path = input.ModelPath,
    onnxruntime = OrtEnv.Instance().GetVersionString(),
    onnxruntime_nuget = typeof(InferenceSession).Assembly.GetName().Version?.ToString(),
    framework = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    arch = RuntimeInformation.ProcessArchitecture.ToString(),
    logical_cores = cores,
    server_gc = GCSettings.IsServerGC,
    configuration =
#if DEBUG
        "Debug",
#else
        "Release",
#endif
    session = "production OnnxDemandForecastService: new InferenceSession(path), default SessionOptions (CPU execution provider)",
    feature_count = FeatureVector.Length,
};
File.WriteAllText(args[1], JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
Log($"written {args[1]}");
return 0;

// ------------------------------------------------------------------------------------------------ passes
static int ProductionPass(List<CatalogItem> items, IDemandForecastService forecast, bool parallel)
{
    var optimizer = new PriceOptimizer(PriceOptimizer.DefaultPriceStep, PriceOptimizer.DefaultMaxVolumeLoss);
    var guardrails = new PriceGuardrailService();
    int done = 0;
    void One(CatalogItem item)
    {
        var rec = optimizer.OptimizePrice(item.Product, item.Features, forecast, item.Elasticity);
        guardrails.Validate(item.Product, rec.RecommendedPrice, item.Product.CurrentPrice);
        Interlocked.Increment(ref done);
    }
    Run(items, parallel, One);
    return done;
}

static int GridPass(List<CatalogItem> items, IDemandForecastService forecast, bool parallel)
{
    var guardrails = new PriceGuardrailService();
    int done = 0;
    void One(CatalogItem item)
    {
        var product = item.Product;
        var bounds = PriceGuardrailService.ComputeFeasibleBounds(product, product.CurrentPrice);
        var grid = new SortedSet<decimal> { bounds.Lower, bounds.Upper };
        for (var p = bounds.Lower + PriceOptimizer.DefaultPriceStep; p < bounds.Upper; p += PriceOptimizer.DefaultPriceStep) grid.Add(p);
        if (product.CurrentPrice >= bounds.Lower && product.CurrentPrice <= bounds.Upper) grid.Add(product.CurrentPrice);

        decimal best = bounds.Lower;
        double bestProfit = double.MinValue;
        foreach (var price in grid)
        {
            float demand = forecast.PredictDemand(PriceOptimizer.WithPrice(item.Features, price));
            double profit = (double)(price - product.Cost) * demand;
            if (profit > bestProfit) { bestProfit = profit; best = price; }
        }
        guardrails.Validate(product, best, product.CurrentPrice);
        Interlocked.Increment(ref done);
    }
    Run(items, parallel, One);
    return done;
}

static void Run(List<CatalogItem> items, bool parallel, Action<CatalogItem> one)
{
    if (parallel)
        Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, one);
    else
        foreach (var item in items) one(item);
}

static long CountCalls(List<CatalogItem> items, Func<List<CatalogItem>, IDemandForecastService, bool, int> pass)
{
    var counter = new CountingForecast();
    pass(items, counter, false);
    return counter.Calls;
}

// ------------------------------------------------------------------------------------------------ micro-benchmarks
static object Latency(IDemandForecastService forecast, List<CatalogItem> items, int calls)
{
    var ticks = new long[calls];
    var total = Stopwatch.StartNew();
    for (int i = 0; i < calls; i++)
    {
        long start = Stopwatch.GetTimestamp();
        forecast.PredictDemand(items[i % items.Count].Features);
        ticks[i] = Stopwatch.GetTimestamp() - start;
    }
    total.Stop();
    if (EvidenceRaw.Dir is { } dir)   // EVIDENCE: raw per-call latencies in call order (written after timing, untimed)
        File.WriteAllLines(Path.Combine(dir, $"onnx_latency_raw_{EvidenceRaw.Label}.csv"),
            new[] { "call_index,latency_us" }.Concat(ticks.Select((t, i) =>
                FormattableString.Invariant($"{i},{t * 1e6 / Stopwatch.Frequency:F3}"))));
    var us = ticks.Select(t => t * 1e6 / Stopwatch.Frequency).OrderBy(x => x).ToArray();
    double Pct(double q) => us[Math.Min(us.Length - 1, (int)Math.Floor(q * us.Length))];
    var row = new
    {
        calls, threads = 1, us_mean = us.Average(), us_std = Std(us), us_median = Pct(0.50), us_p95 = Pct(0.95), us_p99 = Pct(0.99),
        us_min = us[0], calls_per_second = calls / total.Elapsed.TotalSeconds, total_seconds = total.Elapsed.TotalSeconds,
    };
    Log($"latency ({forecast.GetType().Name}): mean {row.us_mean:F1} us, median {row.us_median:F1}, p95 {row.us_p95:F1}, " +
        $"{row.calls_per_second:F0} calls/s");
    return row;
}

static object Throughput(IDemandForecastService forecast, List<CatalogItem> items, int calls, int threads)
{
    var seconds = new List<double>();
    for (int r = 0; r < 3; r++)
    {
        var t = Stopwatch.StartNew();
        Parallel.For(0, calls, new ParallelOptions { MaxDegreeOfParallelism = threads },
            i => forecast.PredictDemand(items[i % items.Count].Features));
        seconds.Add(t.Elapsed.TotalSeconds);
    }
    double mean = seconds.Average();
    var row = new
    {
        calls, threads, repeats = seconds.Count, seconds_mean = mean, seconds_std = Std(seconds),
        calls_per_second = calls / mean, us_per_call_wall = mean * 1e6 / calls,
        seconds_all = seconds,   // EVIDENCE: per-repeat wall times (not stored by the original)
    };
    Log($"throughput ({forecast.GetType().Name}, {threads} threads): {row.calls_per_second:F0} calls/s");
    return row;
}

static double Std(IReadOnlyCollection<double> xs)
{
    if (xs.Count < 2) return 0;
    double m = xs.Average();
    return Math.Sqrt(xs.Sum(x => (x - m) * (x - m)) / (xs.Count - 1));
}

static List<CatalogItem> Scale(List<CatalogItem> source, int count, int seed)
{
    var rng = new Random(seed);
    var list = new List<CatalogItem>(count);
    for (int i = 0; i < count; i++)
    {
        var s = source[i % source.Count];
        if (i < source.Count) { list.Add(s); continue; }
        decimal f = (decimal)(0.9 + 0.2 * rng.NextDouble());
        var p = s.Product;
        var product = new Product
        {
            Id = Guid.NewGuid(), Category = p.Category, Cost = Math.Round(p.Cost * f, 2), CurrentPrice = Math.Round(p.CurrentPrice * f, 2),
            MinPrice = Math.Round(p.MinPrice * f, 2), MaxPrice = Math.Round(p.MaxPrice * f, 2),
            MinMarginThreshold = p.MinMarginThreshold, MaxPriceChangePercent = p.MaxPriceChangePercent,
        };
        var features = (float[])s.Features.Clone();
        features[FeatureVector.PriceIndex] *= (float)f;
        features[FeatureVector.CompetitorPriceIndex] *= (float)f;
        features[FeatureVector.HistoricalAvgPriceIndex] *= (float)f;
        list.Add(new CatalogItem(product, features, s.Elasticity));
    }
    return list;
}

static void Log(string message) => Console.WriteLine($"[onnx-bench] {message}");

// ------------------------------------------------------------------------------------------------ types
/// <summary>EVIDENCE: where raw measurements go (null = not written, i.e. the original behaviour).</summary>
internal static class EvidenceRaw
{
    public static string? Dir;
    public static string Label = "default_session";
}

internal sealed record CatalogItem(Product Product, float[] Features, double Elasticity);

internal sealed record BenchInput(
    [property: JsonPropertyName("model_path")] string ModelPath,
    [property: JsonPropertyName("model_version")] string ModelVersion,
    [property: JsonPropertyName("products")] List<BenchProduct> Products);

internal sealed record BenchProduct(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("cost")] decimal Cost,
    [property: JsonPropertyName("min_price")] decimal MinPrice,
    [property: JsonPropertyName("max_price")] decimal MaxPrice,
    [property: JsonPropertyName("current_price")] decimal CurrentPrice,
    [property: JsonPropertyName("min_margin")] decimal MinMargin,
    [property: JsonPropertyName("max_change")] decimal MaxChange,
    [property: JsonPropertyName("elasticity")] double Elasticity,
    [property: JsonPropertyName("features")] float[] Features)
{
    public CatalogItem ToCatalogItem() => new(new Product
    {
        Id = Guid.NewGuid(), ExternalId = Id, Category = Category, Cost = Cost, MinPrice = MinPrice, MaxPrice = MaxPrice,
        CurrentPrice = CurrentPrice, MinMarginThreshold = MinMargin, MaxPriceChangePercent = MaxChange,
    }, Features, Elasticity);
}

/// <summary>Counts model calls; used in a separate, untimed pass so the timed passes carry no counting overhead.</summary>
internal sealed class CountingForecast : IDemandForecastService
{
    private long _calls;
    public long Calls => Interlocked.Read(ref _calls);
    public float PredictDemand(float[] featureVector) { Interlocked.Increment(ref _calls); return 1f; }
}

/// <summary>Same inference as OnnxDemandForecastService, but with intra-op threads fixed (an alternative session setting).</summary>
internal sealed class RawOnnxForecast : IDemandForecastService, IDisposable
{
    private readonly InferenceSession _session;
    private readonly SessionOptions _options;

    public RawOnnxForecast(string modelPath, int intraOpThreads)
    {
        _options = new SessionOptions { IntraOpNumThreads = intraOpThreads };
        _session = new InferenceSession(modelPath, _options);
    }

    public float PredictDemand(float[] featureVector)
    {
        var tensor = new DenseTensor<float>(featureVector, new[] { 1, featureVector.Length });
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(OnnxDemandForecastService.InputName, tensor) });
        return results.First().AsTensor<float>().First();
    }

    public void Dispose()
    {
        _session.Dispose();
        _options.Dispose();
    }
}
