namespace PricePred.Application.Pricing;

/// <summary>What the .NET side needs to know about the trained model, read from the training pipeline's artifacts.</summary>
public sealed record ModelMetadata(
    string ModelVersion,
    IReadOnlyList<string> FeatureNames,
    IReadOnlyDictionary<int, float> SeasonalityByMonth,
    IReadOnlyDictionary<string, int> CategoryEncoding,
    CategoryElasticities Elasticities)
{
    /// <summary>Fails fast if the model was trained with a different feature layout than this build expects.</summary>
    public void EnsureCompatibleWithFeatureContract()
    {
        if (!FeatureNames.SequenceEqual(FeatureVector.Names))
        {
            throw new InvalidOperationException(
                $"Model feature order [{string.Join(", ", FeatureNames)}] does not match the application's " +
                $"[{string.Join(", ", FeatureVector.Names)}]. Retrain or update FeatureVector.");
        }
    }
}
