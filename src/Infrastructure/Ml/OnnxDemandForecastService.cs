using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;

namespace PricePred.Infrastructure.Ml;

/// <summary>
/// Random Forest demand inference through ONNX Runtime. The model is exported by ml/training; its input tensor
/// is named "float_input" (skl2onnx default) and its feature order is fixed by <see cref="FeatureVector"/>.
/// <see cref="InferenceSession"/> is thread-safe, so a single instance serves parallel catalog recalculation.
/// </summary>
public sealed class OnnxDemandForecastService : IDemandForecastService, IDisposable
{
    public const string InputName = "float_input";

    private readonly InferenceSession _session;

    public OnnxDemandForecastService(string modelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("ONNX demand model not found. Run ml/training to produce it.", modelPath);

        _session = new InferenceSession(modelPath);
        if (!_session.InputMetadata.ContainsKey(InputName))
        {
            _session.Dispose();
            throw new InvalidOperationException(
                $"Model at '{modelPath}' has no input named '{InputName}'; it was not exported with the expected contract.");
        }
    }

    public float PredictDemand(float[] featureVector)
    {
        ArgumentNullException.ThrowIfNull(featureVector);
        if (featureVector.Length != FeatureVector.Length)
        {
            throw new ArgumentException(
                $"Expected {FeatureVector.Length} features ({string.Join(", ", FeatureVector.Names)}) but got {featureVector.Length}.",
                nameof(featureVector));
        }

        var inputTensor = new DenseTensor<float>(featureVector, new[] { 1, featureVector.Length });
        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(InputName, inputTensor) };
        using var results = _session.Run(inputs);
        return results.First().AsTensor<float>().First();
    }

    public void Dispose() => _session.Dispose();
}
