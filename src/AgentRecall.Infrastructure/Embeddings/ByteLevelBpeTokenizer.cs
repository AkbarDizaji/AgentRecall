using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentRecall.Infrastructure.Embeddings;

/// <summary>
/// The byte-level BPE tokenizer of the bundled embedding model, read from its Hugging Face
/// <c>tokenizer.json</c>. It does exactly what that file describes and nothing more: split on the
/// model's pre-tokenizer pattern, map each piece's UTF-8 bytes to the GPT-2 byte alphabet, take a
/// piece whole when the vocabulary has it (<c>ignore_merges</c>), otherwise merge by rank, and wrap
/// the ids in the model's start and end tokens.
/// </summary>
internal sealed partial class ByteLevelBpeTokenizer
{
    private static readonly string[] ByteToChar = BuildByteAlphabet();

    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<(string, string), int> _mergeRanks;
    private readonly bool _ignoreMerges;
    private readonly int _startId;
    private readonly int _endId;

    private ByteLevelBpeTokenizer(
        Dictionary<string, int> vocab,
        Dictionary<(string, string), int> mergeRanks,
        bool ignoreMerges,
        int startId,
        int endId)
    {
        _vocab = vocab;
        _mergeRanks = mergeRanks;
        _ignoreMerges = ignoreMerges;
        _startId = startId;
        _endId = endId;
    }

    /// <summary>
    /// Reads <paramref name="path"/>. Throws <see cref="NotSupportedException"/> when the file
    /// describes a tokenizer this class does not implement, so a different model is refused rather
    /// than tokenized wrongly.
    /// </summary>
    public static ByteLevelBpeTokenizer Load(string path)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        var model = root.GetProperty("model");
        if (model.GetProperty("type").GetString() != "BPE")
        {
            throw new NotSupportedException("Only a BPE tokenizer is supported.");
        }

        var pattern = root.GetProperty("pre_tokenizer").GetProperty("pretokenizers")[0]
            .GetProperty("pattern").GetProperty("Regex").GetString();
        if (pattern != PreTokenizerPattern)
        {
            throw new NotSupportedException("The tokenizer's pre-tokenizer pattern is not the one this build implements.");
        }

        var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in model.GetProperty("vocab").EnumerateObject())
        {
            vocab[entry.Name] = entry.Value.GetInt32();
        }

        var ranks = new Dictionary<(string, string), int>();
        var rank = 0;
        foreach (var merge in model.GetProperty("merges").EnumerateArray())
        {
            var pair = merge.ValueKind == JsonValueKind.Array
                ? (merge[0].GetString()!, merge[1].GetString()!)
                : SplitMerge(merge.GetString()!);
            ranks.TryAdd(pair, rank++);
        }

        var ignoreMerges = model.TryGetProperty("ignore_merges", out var ignore) && ignore.ValueKind == JsonValueKind.True;

        // The start and end tokens are the ones the post-processor wraps a single sequence in.
        var special = root.GetProperty("post_processor").GetProperty("special_tokens");
        var single = root.GetProperty("post_processor").GetProperty("single");
        var start = single[0].GetProperty("SpecialToken").GetProperty("id").GetString()!;
        var end = single[single.GetArrayLength() - 1].GetProperty("SpecialToken").GetProperty("id").GetString()!;

        return new ByteLevelBpeTokenizer(
            vocab,
            ranks,
            ignoreMerges,
            special.GetProperty(start).GetProperty("ids")[0].GetInt32(),
            special.GetProperty(end).GetProperty("ids")[0].GetInt32());
    }

    /// <summary>The ids for <paramref name="text"/>, wrapped in the start and end tokens and cut to <paramref name="maxTokens"/>.</summary>
    public long[] Encode(string text, int maxTokens)
    {
        var ids = new List<long>(64) { _startId };

        // One slot is kept for the end token.
        foreach (var id in PreTokenizer().Matches(text).SelectMany(m => EncodePiece(m.Value)))
        {
            if (ids.Count >= maxTokens - 1)
            {
                break;
            }

            ids.Add(id);
        }

        ids.Add(_endId);
        return [.. ids];
    }

    private IEnumerable<int> EncodePiece(string piece)
    {
        var mapped = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(piece))
        {
            mapped.Append(ByteToChar[b]);
        }

        var word = mapped.ToString();
        if (_ignoreMerges && _vocab.TryGetValue(word, out var whole))
        {
            return [whole];
        }

        var parts = word.EnumerateRunes().Select(r => r.ToString()).ToList();
        while (parts.Count > 1)
        {
            var best = -1;
            var bestRank = int.MaxValue;
            for (var i = 0; i < parts.Count - 1; i++)
            {
                if (_mergeRanks.TryGetValue((parts[i], parts[i + 1]), out var r) && r < bestRank)
                {
                    bestRank = r;
                    best = i;
                }
            }

            if (best < 0)
            {
                break;
            }

            parts[best] += parts[best + 1];
            parts.RemoveAt(best + 1);
        }

        // Every byte has a token in a byte-level vocabulary, so a part is only missing from a
        // malformed file; it is skipped rather than guessed.
        return parts.Where(_vocab.ContainsKey).Select(p => _vocab[p]);
    }

    private static (string, string) SplitMerge(string merge)
    {
        var space = merge.IndexOf(' ');
        return (merge[..space], merge[(space + 1)..]);
    }

    /// <summary>GPT-2's reversible map from bytes to printable characters.</summary>
    private static string[] BuildByteAlphabet()
    {
        var printable = Enumerable.Range('!', '~' - '!' + 1)
            .Concat(Enumerable.Range('¡', '¬' - '¡' + 1))
            .Concat(Enumerable.Range('®', 'ÿ' - '®' + 1))
            .ToHashSet();

        var map = new string[256];
        var next = 256;
        for (var b = 0; b < 256; b++)
        {
            map[b] = printable.Contains(b) ? ((char)b).ToString() : ((char)next++).ToString();
        }

        return map;
    }

    private const string PreTokenizerPattern =
        @"[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]*[\p{Ll}\p{Lm}\p{Lo}\p{M}]+(?i:'s|'t|'re|'ve|'m|'ll|'d)?|[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]+[\p{Ll}\p{Lm}\p{Lo}\p{M}]*(?i:'s|'t|'re|'ve|'m|'ll|'d)?|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n/]*|\s*[\r\n]+|\s+(?!\S)|\s+";

    [GeneratedRegex(PreTokenizerPattern)]
    private static partial Regex PreTokenizer();
}
