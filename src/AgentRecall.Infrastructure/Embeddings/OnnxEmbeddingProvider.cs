using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Configuration;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AgentRecall.Infrastructure.Embeddings;

/// <summary>
/// Embeds text with a local ONNX sentence-embedding model: the model directory holds
/// <c>model.onnx</c> and its <c>tokenizer.json</c>. Everything runs in-process on the CPU; no
/// network is touched. The model is loaded on first use, and when the directory is missing or the
/// model cannot be loaded, the provider reports itself unavailable and search stays keyword-only.
/// </summary>
public sealed class OnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    /// <summary>Most tokens embedded per text; rule triggers and prompts are far shorter.</summary>
    private const int MaxTokens = 512;

    private readonly Lazy<Loaded?> _loaded;

    public OnnxEmbeddingProvider(AgentRecallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var directory = options.ResolvedEmbeddingModelDirectory;
        ModelId = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        _loaded = new Lazy<Loaded?>(() => options.EmbeddingsEnabled ? TryLoad(directory) : null);
    }

    public bool IsAvailable => _loaded.Value is not null;

    public int Dimensions => _loaded.Value?.Dimensions ?? 0;

    public string ModelId { get; }

    /// <summary>Why the model is unavailable, or null when it loaded.</summary>
    public string? UnavailableReason { get; private set; }

    public ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        var loaded = _loaded.Value
            ?? throw new NotSupportedException(UnavailableReason ?? "The embedding model is not available.");

        var ids = loaded.Tokenizer.Encode(text ?? string.Empty, MaxTokens);
        var shape = new[] { 1, ids.Length };
        var mask = Enumerable.Repeat(1L, ids.Length).ToArray();

        using var results = loaded.Session.Run(
        [
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, shape)),
        ]);

        // CLS pooling: the first token's hidden state, scaled to unit length so a dot product is
        // the cosine similarity.
        var hidden = results[0].AsTensor<float>();
        var vector = new float[loaded.Dimensions];
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = hidden[0, 0, i];
        }

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm > 0)
        {
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] /= norm;
            }
        }

        return ValueTask.FromResult(vector);
    }

    public void Dispose()
    {
        if (_loaded.IsValueCreated)
        {
            _loaded.Value?.Session.Dispose();
        }
    }

    private Loaded? TryLoad(string directory)
    {
        var modelPath = Path.Combine(directory, "model.onnx");
        var tokenizerPath = Path.Combine(directory, "tokenizer.json");
        if (!File.Exists(modelPath) || !File.Exists(tokenizerPath))
        {
            UnavailableReason = $"No embedding model at {directory} (needs model.onnx and tokenizer.json).";
            return null;
        }

        try
        {
            var tokenizer = ByteLevelBpeTokenizer.Load(tokenizerPath);
            using var sessionOptions = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            var session = new InferenceSession(modelPath, sessionOptions);
            var dimensions = session.OutputMetadata.Values.First().Dimensions[^1];
            return new Loaded(session, tokenizer, dimensions);
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or NotSupportedException or IOException
                                       or System.Text.Json.JsonException or KeyNotFoundException
                                       or InvalidOperationException or TypeInitializationException
                                       or DllNotFoundException)
        {
            UnavailableReason = $"The embedding model at {directory} could not be loaded: {ex.Message}";
            return null;
        }
    }

    private sealed record Loaded(InferenceSession Session, ByteLevelBpeTokenizer Tokenizer, int Dimensions);
}
