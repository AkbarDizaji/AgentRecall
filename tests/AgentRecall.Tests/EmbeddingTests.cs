using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Configuration;
using AgentRecall.Core.Context;
using AgentRecall.Core.Domain;
using AgentRecall.Core.Search;
using AgentRecall.Infrastructure.Embeddings;
using AgentRecall.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace AgentRecall.Tests;

/// <summary>
/// An embedding provider that knows a fixed set of texts, each mapped to a unit vector, so tests
/// can set the similarity between a prompt and a trigger exactly.
/// </summary>
internal sealed class FakeEmbeddingProvider : IEmbeddingProvider
{
    private readonly Dictionary<string, float[]> _vectors;

    public FakeEmbeddingProvider(Dictionary<string, float[]> vectors) => _vectors = vectors;

    public List<string> Embedded { get; } = [];

    public bool IsAvailable => true;

    public int Dimensions => 3;

    public string ModelId => "fake-model";

    public ValueTask<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        Embedded.Add(text);
        return ValueTask.FromResult(_vectors.TryGetValue(text, out var v) ? v : [0f, 0f, 1f]);
    }

    /// <summary>A unit vector whose dot product with [1, 0, 0] is <paramref name="cosine"/>.</summary>
    public static float[] At(double cosine) => [(float)cosine, (float)Math.Sqrt(1 - cosine * cosine), 0f];
}

public class SemanticIndexTests
{
    private static TestDatabase Database(FakeEmbeddingProvider provider) =>
        new(configure: null, configureServices: s => s.AddSingleton<IEmbeddingProvider>(provider));

    private static async Task<RecallRule> Seed(TestDatabase db, string trigger, string ruleText, string tags = "")
    {
        await using var scope = db.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
        return await scope.ServiceProvider.GetRequiredService<IRecallRuleRepository>().AddAsync(new RecallRule
        {
            Trigger = trigger, RuleText = ruleText, Mistake = "", TechnicalContext = "", Tags = tags,
            Confidence = 0.9, Status = RuleStatus.Active, ScopeLevel = ScopeLevel.Global, ScopeValue = "",
        });
    }

    [Fact]
    public async Task Match_GivesCreditBetweenTheFloorAndFullMarks_AndNothingBelowTheFloor()
    {
        var provider = new FakeEmbeddingProvider(new()
        {
            ["query"] = [1f, 0f, 0f],
            ["close"] = FakeEmbeddingProvider.At(0.86),
            ["halfway"] = FakeEmbeddingProvider.At(0.82),
            ["far"] = FakeEmbeddingProvider.At(0.70),
        });
        await using var db = Database(provider);
        var close = await Seed(db, "close", "r1");
        var halfway = await Seed(db, "halfway", "r2");
        var far = await Seed(db, "far", "r3");

        await using var scope = db.CreateScope();
        var matches = await scope.ServiceProvider.GetRequiredService<ISemanticIndex>()
            .MatchAsync("query", [close, halfway, far]);

        Assert.Equal(1.0, matches[close.Id].Credit, 3);
        Assert.Equal(0.5, matches[halfway.Id].Credit, 3);
        Assert.False(matches.ContainsKey(far.Id));
    }

    [Fact]
    public async Task Match_StoresTriggerVectors_AndReembedsOnlyWhenTheTriggerChanges()
    {
        var provider = new FakeEmbeddingProvider(new() { ["query"] = [1f, 0f, 0f] });
        await using var db = Database(provider);
        var rule = await Seed(db, "when editing payments", "Guard refunds.");

        async Task Match(RecallRule r)
        {
            await using var scope = db.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ISemanticIndex>().MatchAsync("query", [r]);
        }

        await Match(rule);
        await Match(rule);
        rule.Trigger = "when issuing refunds";
        await Match(rule);

        Assert.Equal(["when editing payments", "query", "query", "when issuing refunds", "query"], provider.Embedded);
        await using var check = db.CreateScope();
        var stored = await check.ServiceProvider.GetRequiredService<IRuleEmbeddingRepository>().ListForModelAsync("fake-model");
        Assert.Single(stored);
    }

    [Fact]
    public async Task Match_IsEmpty_WhenNoModelIsLoaded()
    {
        await using var db = new TestDatabase();
        var rule = await Seed(db, "when editing payments", "Guard refunds.");

        await using var scope = db.CreateScope();
        var index = scope.ServiceProvider.GetRequiredService<ISemanticIndex>();

        Assert.False(index.IsAvailable);
        Assert.Empty(await index.MatchAsync("payments", [rule]));
    }

    [Fact]
    public async Task ContextInjection_InjectsARuleMatchedOnlyByMeaning_ForAPersianPrompt()
    {
        const string prompt = "پول مشتری رو چطوری برگردونم؟";
        var provider = new FakeEmbeddingProvider(new()
        {
            [prompt] = [1f, 0f, 0f],
            ["When working on refunds"] = FakeEmbeddingProvider.At(0.84),
            ["When writing README files"] = FakeEmbeddingProvider.At(0.60),
        });
        await using var db = Database(provider);
        var refunds = await Seed(db, "When working on refunds", "Guard every refund path with an idempotency key.");
        await Seed(db, "When writing README files", "Use plain markdown.");

        await using var scope = db.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IContextInjectionService>()
            .BuildContextAsync(new ContextRequest { Task = prompt });

        var injected = Assert.Single(result.All);
        Assert.Equal(refunds.Id, injected.Rule.Id);
        Assert.Contains(injected.MatchReasons, r => r.StartsWith("close in meaning to the task", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContextInjection_LeavesTheModelUnused_WhenTheCallerTurnsMeaningOff()
    {
        var provider = new FakeEmbeddingProvider(new() { ["When working on refunds"] = [1f, 0f, 0f] });
        await using var db = Database(provider);
        await Seed(db, "When working on refunds", "Guard every refund path with an idempotency key.");

        await using var scope = db.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IContextInjectionService>()
            .BuildContextAsync(new ContextRequest { Task = "When working on refunds", MatchByMeaning = false });

        Assert.Empty(provider.Embedded);
        Assert.NotEmpty(result.All); // still found, by its keywords
    }

    [Fact]
    public void VectorBytes_RoundTripsAVector()
    {
        float[] vector = [0.25f, -1.5f, 3.75e-7f];
        Assert.Equal(vector, VectorBytes.To(VectorBytes.From(vector)));
    }
}

/// <summary>Runs only when a test fixture's model folder is supplied.</summary>
public sealed class ModelFactAttribute : FactAttribute
{
    public const string Variable = "AGENTRECALL_TEST_EMBEDDING_MODEL";

    public ModelFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Set {Variable} to the embedding model folder to run.";
        }
    }
}

public sealed class ModelTheoryAttribute : TheoryAttribute
{
    public ModelTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ModelFactAttribute.Variable)))
        {
            Skip = $"Set {ModelFactAttribute.Variable} to the embedding model folder to run.";
        }
    }
}

/// <summary>
/// Checks the C# tokenizer and model run against the Hugging Face reference: token ids and vector
/// values were produced by the <c>tokenizers</c> library and ONNX Runtime in Python.
/// </summary>
public class OnnxEmbeddingProviderTests
{
    private static string ModelDirectory => Environment.GetEnvironmentVariable(ModelFactAttribute.Variable)!;

    /// <summary>Texts with the token ids and unit vector the Python reference produced.</summary>
    public static TheoryData<int> Reference => new(Enumerable.Range(0, ReferenceCases().Count));

    private static List<ReferenceCase> ReferenceCases() =>
        System.Text.Json.JsonSerializer.Deserialize<List<ReferenceCase>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "embedding-reference.json")),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private sealed record ReferenceCase(string Text, long[] Ids, float[] Vector);

    [ModelTheory]
    [MemberData(nameof(Reference))]
    public void Encode_MatchesTheReferenceTokenizer(int index)
    {
        var reference = ReferenceCases()[index];
        var tokenizer = ByteLevelBpeTokenizer.Load(Path.Combine(ModelDirectory, "tokenizer.json"));

        Assert.Equal(reference.Ids, tokenizer.Encode(reference.Text, 512));
    }

    [ModelTheory]
    [MemberData(nameof(Reference))]
    public async Task Embed_PointsTheSameWayAsTheReferenceVector(int index)
    {
        // The int8 kernels differ a little between ONNX Runtime versions, so the vector is compared
        // by direction rather than value by value.
        var reference = ReferenceCases()[index];
        using var provider = new OnnxEmbeddingProvider(new AgentRecallOptions { EmbeddingModelDirectory = ModelDirectory });
        var vector = await provider.EmbedAsync(reference.Text);

        Assert.Equal(reference.Vector.Length, vector.Length);
        var cosine = vector.Zip(reference.Vector, (a, b) => a * b).Sum();
        Assert.True(cosine > 0.97, $"Cosine with the reference was {cosine:0.000} for '{reference.Text}'.");
    }

    [ModelFact]
    public async Task PersianQuestions_FindTheEnglishRule()
    {
        using var provider = new OnnxEmbeddingProvider(new AgentRecallOptions { EmbeddingModelDirectory = ModelDirectory });
        string[] triggers =
        [
            "When writing unit tests that need mocks",
            "When handling API keys or secrets",
            "When storing booking times",
            "When working on refunds",
            "When answering the user",
        ];
        (string Query, int Expected)[] cases =
        [
            ("برای تست‌ها از چه کتابخونه‌ای برای ماک استفاده کنم؟", 0),
            ("کلید API رو تو کد گذاشتم، اشکال داره؟", 1),
            ("زمان رزرو رو با چه منطقه زمانی ذخیره کنم؟", 2),
            ("پول مشتری رو چطوری برگردونم؟", 3),
        ];

        var vectors = new List<float[]>();
        foreach (var trigger in triggers)
        {
            vectors.Add(await provider.EmbedAsync(trigger));
        }

        foreach (var (query, expected) in cases)
        {
            var q = await provider.EmbedAsync(query);
            var best = vectors.Select((v, i) => (Score: v.Zip(q, (a, b) => a * b).Sum(), i)).MaxBy(x => x.Score).i;
            Assert.True(best == expected, $"'{query}' matched '{triggers[best]}', not '{triggers[expected]}'.");
        }
    }

    [Fact]
    public void Provider_IsUnavailable_WhenTheModelFolderIsMissing()
    {
        using var provider = new OnnxEmbeddingProvider(new AgentRecallOptions { EmbeddingModelDirectory = "/nonexistent/model" });

        Assert.False(provider.IsAvailable);
        Assert.Contains("model.onnx", provider.UnavailableReason, StringComparison.Ordinal);
    }
}

public class SharedEmbeddingModelTests
{
    // A short, not-yet-created folder, so the socket lands inside it as it does for a real data
    // directory — the case where a missing folder once kept the server from ever binding.
    private static AgentRecallOptions Options() => new()
    {
        DataDirectory = Path.Combine(OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp", "ar-" + Guid.NewGuid().ToString("N")[..8]),
    };

    private static async Task WaitUntilServingAsync(SharedEmbeddingServer server)
    {
        for (var i = 0; i < 100 && !server.IsServing; i++)
        {
            await Task.Delay(50);
        }

        Assert.True(server.IsServing);
    }

    /// <summary>A fake model whose ModelId matches the local one the client compares it with.</summary>
    private static FakeEmbeddingProvider Model(string text, float[] vector) => new(new() { [text] = vector });

    [Fact]
    public async Task Provider_BorrowsTheVectorFromARunningServer_WithoutTouchingItsOwnModel()
    {
        var options = Options();
        var served = Model("hello", [0.6f, 0.8f, 0f]);
        var local = Model("hello", [1f, 0f, 0f]);
        using var stop = new CancellationTokenSource();
        var server = new SharedEmbeddingServer(served, options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var running = server.RunAsync(stop.Token);
        await WaitUntilServingAsync(server);

        using var provider = new SharedEmbeddingProvider(local, options);
        var vector = await provider.EmbedAsync("hello");

        Assert.True(provider.ReachedServer);
        Assert.Equal([0.6f, 0.8f, 0f], vector);
        Assert.Empty(local.Embedded);

        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task Provider_FallsBackToItsOwnModel_WhenNoServerAnswers()
    {
        var local = Model("hello", [1f, 0f, 0f]);
        using var provider = new SharedEmbeddingProvider(local, Options());

        Assert.False(provider.ReachedServer);
        var vector = await provider.EmbedAsync("hello");
        Assert.Equal([1f, 0f, 0f], vector);
    }

    [Fact]
    public async Task Provider_FinishesOnItsOwnModel_WhenTheServerDiesMidRun()
    {
        var options = Options();
        using var stop = new CancellationTokenSource();
        var server = new SharedEmbeddingServer(Model("a", [0f, 1f, 0f]), options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var running = server.RunAsync(stop.Token);
        await WaitUntilServingAsync(server);

        var local = Model("b", [1f, 0f, 0f]);
        using var provider = new SharedEmbeddingProvider(local, options);
        Assert.True(provider.ReachedServer);

        await stop.CancelAsync();
        await running;

        var vector = await provider.EmbedAsync("b");
        Assert.Equal([1f, 0f, 0f], vector);
        Assert.False(provider.ReachedServer);
    }

    [Fact]
    public async Task Server_TakesOver_WhenTheOneServingStops()
    {
        var options = Options();
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        using var stopFirst = new CancellationTokenSource();
        using var stopSecond = new CancellationTokenSource();
        var first = new SharedEmbeddingServer(Model("x", [1f, 0f, 0f]), options, log);
        var second = new SharedEmbeddingServer(Model("x", [1f, 0f, 0f]), options, log);
        var firstRun = first.RunAsync(stopFirst.Token);
        await WaitUntilServingAsync(first);
        var secondRun = second.RunAsync(stopSecond.Token);
        await Task.Delay(300);
        Assert.False(second.IsServing);

        await stopFirst.CancelAsync();
        await firstRun;
        for (var i = 0; i < 160 && !second.IsServing; i++)
        {
            await Task.Delay(50);
        }

        Assert.True(second.IsServing);
        await stopSecond.CancelAsync();
        await secondRun;
    }

    [Fact]
    public void SocketPath_StaysShortEnoughForEveryOs_EvenForADeepDataDirectory()
    {
        var deep = new AgentRecallOptions { DataDirectory = "/" + string.Join('/', Enumerable.Repeat("very-long-folder-name", 8)) };
        var shallow = new AgentRecallOptions { DataDirectory = "/home/me/.agentrecall" };

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(SharedEmbeddingSocket.PathFor(deep)) < 100);
        Assert.Equal("/home/me/.agentrecall/embedding.sock", SharedEmbeddingSocket.PathFor(shallow));
    }

    [Fact]
    public async Task ChatSessions_ReportALostServerOnce_AndOnlyAfterItServedTheChat()
    {
        await using var db = new TestDatabase();
        await using var scope = db.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
        var chats = scope.ServiceProvider.GetRequiredService<IChatSessionRepository>();
        await chats.CountPromptAsync("chat");

        Assert.False(await chats.RecordSharedModelAsync("chat", reached: false)); // never had one
        Assert.False(await chats.RecordSharedModelAsync("chat", reached: true));
        Assert.True(await chats.RecordSharedModelAsync("chat", reached: false));  // it went away
        Assert.False(await chats.RecordSharedModelAsync("chat", reached: false)); // already told
        Assert.False(await chats.RecordSharedModelAsync("chat", reached: true));  // back again
        Assert.True(await chats.RecordSharedModelAsync("chat", reached: false));  // a new outage
    }
}
