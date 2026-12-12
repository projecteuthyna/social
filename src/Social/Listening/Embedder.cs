using System.Numerics.Tensors;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Social.Listening;

/// <summary>
/// Turns a piece of text into a list of numbers, so that texts about the same
/// thing come out close together. Every vector has length one, so how alike two
/// texts are is the dot product of their vectors.
/// </summary>
public interface IEmbedder
{
    /// <summary>False when the model isn't there to load: nothing is scored then.</summary>
    bool Ready { get; }

    /// <summary>The model's name, kept beside what it produced.</summary>
    string Model { get; }

    float[] Embed(string text);
}

/// <summary>
/// all-MiniLM-L6-v2, a small sentence-embedding model, run in the process with
/// ONNX Runtime: no call leaves the service. The model's two files are put in
/// the image when it is built (scripts/fetch-model.sh); where they are missing,
/// as on a laptop or in most tests, the embedder is not ready and nothing is scored.
/// </summary>
public sealed class OnnxEmbedder : IEmbedder, IDisposable
{
    public const string ModelFile = "model_quint8_avx2.onnx";
    public const string VocabularyFile = "vocab.txt";

    // The model was trained on texts of up to 256 tokens, and reads no further.
    private const int MaxTokens = 256;

    private readonly InferenceSession? session;
    private readonly BertTokenizer? tokenizer;
    private readonly Lock gate = new();

    public OnnxEmbedder(IOptions<ListeningOptions> options, ILogger<OnnxEmbedder> log)
    {
        var folder = Path.IsPathRooted(options.Value.ModelFolder)
            ? options.Value.ModelFolder
            : Path.Combine(AppContext.BaseDirectory, options.Value.ModelFolder);
        var model = Path.Combine(folder, ModelFile);
        var vocabulary = Path.Combine(folder, VocabularyFile);
        if (!File.Exists(model) || !File.Exists(vocabulary))
        {
            log.LogInformation("The embedding model isn't in {Folder}, so posts are not scored.", folder);
            return;
        }
        try
        {
            // One thread: the service has a quarter of a core, and a post is short.
            using var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            var loaded = new InferenceSession(model, sessionOptions);
            tokenizer = BertTokenizer.Create(vocabulary, new BertOptions { LowerCaseBeforeTokenization = true });
            session = loaded;
            log.LogInformation("The embedding model is loaded, so posts are scored.");
        }
        catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or TypeInitializationException or IOException or BadImageFormatException)
        {
            // A model that won't load costs the scores, not the service.
            log.LogError("The embedding model didn't load, so posts are not scored: {Fault}", e.GetType().Name);
        }
    }

    public bool Ready => session is not null;

    public string Model => "all-MiniLM-L6-v2";

    public float[] Embed(string text)
    {
        if (session is null || tokenizer is null)
        {
            throw new InvalidOperationException("The embedding model isn't loaded.");
        }
        var ids = tokenizer.EncodeToIds(text, MaxTokens, addSpecialTokens: true, out _, out _);
        var count = ids.Count;
        var input = new DenseTensor<long>([1, count]);
        var mask = new DenseTensor<long>([1, count]);
        var types = new DenseTensor<long>([1, count]);
        for (var i = 0; i < count; i++)
        {
            input[0, i] = ids[i];
            mask[0, i] = 1;
        }
        float[] vector;
        lock (gate)
        {
            using var results = session.Run(
            [
                NamedOnnxValue.CreateFromTensor("input_ids", input),
                NamedOnnxValue.CreateFromTensor("attention_mask", mask),
                NamedOnnxValue.CreateFromTensor("token_type_ids", types),
            ]);
            // One vector for each token; the text's vector is their average.
            var tokens = results[0].AsTensor<float>();
            var width = tokens.Dimensions[2];
            vector = new float[width];
            for (var i = 0; i < count; i++)
            {
                for (var j = 0; j < width; j++)
                {
                    vector[j] += tokens[0, i, j];
                }
            }
        }
        var length = TensorPrimitives.Norm(vector);
        if (length > 0)
        {
            TensorPrimitives.Divide(vector, length, vector);
        }
        return vector;
    }

    public void Dispose() => session?.Dispose();
}
