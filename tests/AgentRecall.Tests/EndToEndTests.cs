using System.Text.Json;
using System.Text.Json.Nodes;
using AgentRecall.Cli;
using AgentRecall.Cli.ClaudeCode;
using AgentRecall.Cli.Devcontainer;
using AgentRecall.Core.Abstractions;
using AgentRecall.Core.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentRecall.Tests;

/// <summary>
/// End-to-end tests proving AgentRecall doesn't just store rules but recalls and
/// injects them the way Claude Code would receive them, and that
/// <c>devcontainer init</c> wires the integration safely and idempotently.
///
/// All tests are deterministic and offline: no Claude Code, no NuGet, no network,
/// no real container build. The hook tests drive the actual CLI command path
/// (stdin in, stdout out); the rest exercise services/scaffolders directly.
///
/// The hook cases live in one class so they never run in parallel with each other
/// — they redirect the process-global <see cref="Console.In"/>.
/// </summary>
[Collection("ConsoleStdin")]
public class HookInjectionE2ETests
{
    private static async Task Init(TestDatabase db)
    {
        await using var scope = db.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
    }

    /// <summary>Adds the Moq rule, then promotes it through the lifecycle service.</summary>
    private static async Task SeedAndPromoteMoqRule(TestDatabase db)
    {
        await using var scope = db.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IRecallRuleRepository>();
        var added = await repo.AddAsync(new RecallRule
        {
            Trigger = "writing Moq unit tests",
            RuleText = "Always use It.IsAny<T>() matchers when the argument value is not important.",
            Mistake = "",
            TechnicalContext = "",
            Tags = "moq,tests,testing,matchers",
            Confidence = 0.9,
            Status = RuleStatus.Active,
            ScopeLevel = ScopeLevel.Global,
            ScopeValue = "",
        });

        var lifecycle = scope.ServiceProvider.GetRequiredService<IRuleLifecycleService>();
        var promoted = await lifecycle.PromoteAsync(added.Id);
        Assert.Equal(RuleStatus.Promoted, promoted.Status);
    }

    private static string Payload(string prompt, string cwd) =>
        $$"""{"prompt": {{JsonSerializer.Serialize(prompt)}}, "cwd": {{JsonSerializer.Serialize(cwd)}}}""";

    /// <summary>
    /// Runs the real CLI command <c>hook user-prompt-submit</c> with the payload on stdin,
    /// returning the context Claude Code hands the model (its additionalContext).
    /// </summary>
    private static async Task<string> RunHookCli(TestDatabase db, string payload)
    {
        var output = await RunHookCliRaw(db, payload);
        return output.Length == 0
            ? output
            : JsonNode.Parse(output)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
    }

    /// <summary>Runs <c>hook user-prompt-submit</c>, returning exactly what it prints on stdout.</summary>
    private static async Task<string> RunHookCliRaw(TestDatabase db, string payload)
    {
        var originalIn = Console.In;
        var output = new StringWriter();
        try
        {
            Console.SetIn(new StringReader(payload));
            var code = await CommandRouter.RunAsync(["hook", "user-prompt-submit"], db.Services, output);
            Assert.Equal(0, code); // the hook must never block the prompt
        }
        finally
        {
            Console.SetIn(originalIn);
        }

        return output.ToString();
    }

    /// <summary>
    /// Runs the real CLI command <c>finalize-turn</c> with the payload on stdin, the way the
    /// Stop hook does.
    /// </summary>
    private static async Task<int> RunFinalizeTurnCli(TestDatabase db, string payload, params string[] extraArgs)
    {
        var originalIn = Console.In;
        try
        {
            Console.SetIn(new StringReader(payload));
            return await CommandRouter.RunAsync(["finalize-turn", .. extraArgs], db.Services, new StringWriter());
        }
        finally
        {
            Console.SetIn(originalIn);
        }
    }

    [Fact]
    public async Task CaptureThenInject_NewlyCapturedRuleIsInjectedOnLaterTurn()
    {
        using var repo = new TempRepo();
        await using var db = new TestDatabase();
        await Init(db);

        // 1. A turn ends; the host-supplied judge verdict says this is worth remembering.
        //    This is the "after each answer, what rule would we need?" half of the loop.
        var finalizePayload = new JsonObject
        {
            ["prompt"] = "We got burned mocking DbContext directly in a unit test.",
            ["cwd"] = repo.Path,
            ["source"] = "stop_hook",
            ["judgment"] = new JsonObject
            {
                ["decision"] = "Capture",
                ["memory_type"] = "EngineeringLesson",
                ["confidence"] = 0.9,
                ["capture_reason"] = "ObservedAgentFailure",
                ["normalized_rule"] = new JsonObject
                {
                    ["title"] = "Do not mock DbContext directly",
                    ["condition"] = "when writing unit tests that touch the database",
                    ["action"] = "use a real in-memory SQLite DbContext instead of mocking DbContext directly",
                    ["avoid"] = "mocking DbContext directly",
                    ["because"] = "mocking DbContext directly hides real query bugs",
                    ["scope"] = "project",
                    ["tags"] = new JsonArray { "moq", "tests", "database" },
                },
            },
        };

        var finalizeExitCode = await RunFinalizeTurnCli(db, finalizePayload.ToJsonString());
        Assert.Equal(0, finalizeExitCode);

        // By default every automatic capture is parked pending the user's approval — reply
        // "yes" via the resolve_pending_capture MCP tool before it counts as memory.
        int capturedRuleId;
        await using (var scope = db.CreateScope())
        {
            var rules = await scope.ServiceProvider.GetRequiredService<IRecallRuleRepository>().ListAsync();
            var captured = Assert.Single(rules);
            Assert.Equal(RuleStatus.Pending, captured.Status);
            capturedRuleId = captured.Id;
        }

        await using (var scope = db.CreateScope())
        {
            var approvals = scope.ServiceProvider.GetRequiredService<IPendingCaptureApprovalService>();
            var approved = await approvals.ApproveAsync(capturedRuleId);
            Assert.Equal(RuleStatus.Active, approved.Status);
        }

        // 2. A later turn in the same repository asks about the exact thing the rule covers.
        //    This is the "before each answer, fetch relevant rules into context" half of the loop.
        var output = await RunHookCli(
            db, Payload("Write unit tests for OrderService using Moq that touch the database", repo.Path));

        Assert.Contains("## AgentRecall Technical Context", output);
        Assert.Contains("real in-memory SQLite DbContext instead of mocking DbContext directly", output);
        Assert.Contains("Source: #", output);
    }

    [Fact]
    public async Task Hook_DevelopmentPrompt_InjectsMoqRuleAsClaudeWouldReceiveIt()
    {
        using var repo = new TempRepo();
        await using var db = new TestDatabase();
        await Init(db);
        await SeedAndPromoteMoqRule(db);

        var output = await RunHookCli(
            db, Payload("Write unit tests for OrderService using Moq", repo.Path));

        // The block Claude Code prepends to the model context.
        Assert.Contains("## AgentRecall Technical Context", output);
        Assert.Contains("It.IsAny<T>()", output);

        // The rule surfaces under a strong guidance section. Each rule carries its own
        // emitted when any rule is injected; Must Follow / Preferred Patterns appear
        // when the ranker buckets it there.
        Assert.Contains("Source: #", output);
        Assert.True(
            output.Contains("Must Follow:") || output.Contains("Preferred Patterns:"),
            "Expected the rule under Must Follow or Preferred Patterns.\n" + output);
    }

    [Fact]
    public async Task Hook_TellsTheUserHowManyRulesWentIntoContext_OutsideTheModelsContext()
    {
        using var repo = new TempRepo();
        await using var db = new TestDatabase();
        await Init(db);
        await SeedAndPromoteMoqRule(db);

        var output = JsonNode.Parse(await RunHookCliRaw(
            db, Payload("Write unit tests for OrderService using Moq", repo.Path)))!;
        var message = output["systemMessage"]!.GetValue<string>();
        var context = output["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();

        Assert.Equal("UserPromptSubmit", output["hookSpecificOutput"]!["hookEventName"]!.GetValue<string>());
        Assert.Contains("fetched **1 rule** into context", message, StringComparison.Ordinal);
        Assert.DoesNotContain("fetched", context, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hook_CountsTheRulesThisChatHasBeenGiven_AcrossPrompts()
    {
        using var repo = new TempRepo();
        await using var db = new TestDatabase();
        await Init(db);
        await SeedAndPromoteMoqRule(db);

        string Prompt(string text) => new JsonObject
        {
            ["prompt"] = text, ["cwd"] = repo.Path, ["session_id"] = "chat-1",
        }.ToJsonString();

        await RunHookCliRaw(db, Prompt("Write unit tests for OrderService using Moq"));
        var second = JsonNode.Parse(await RunHookCliRaw(db, Prompt("Add Moq unit tests for InvoiceService")))!;

        // The same rule twice is still one rule in this chat.
        Assert.Contains("**1 rule in this chat**", second["systemMessage"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hook_ShowsAChatSummaryBox_EveryFifthPrompt()
    {
        using var repo = new TempRepo();
        await using var db = new TestDatabase();
        await Init(db);
        await SeedAndPromoteMoqRule(db);

        string Prompt(string text) => new JsonObject
        {
            ["prompt"] = text, ["cwd"] = repo.Path, ["session_id"] = "chat-5",
        }.ToJsonString();

        var outputs = new List<string>();
        for (var i = 1; i <= 5; i++)
        {
            outputs.Add(await RunHookCliRaw(db, Prompt($"Write Moq unit tests for Service{i}")));
        }

        Assert.All(outputs.Take(4), o => Assert.DoesNotContain("this chat, ", o, StringComparison.Ordinal));
        var message = JsonNode.Parse(outputs[4])!["systemMessage"]!.GetValue<string>();
        Assert.Contains("AgentRecall · this chat, 5 messages", message, StringComparison.Ordinal);
        Assert.Contains("1 rule injected into context", message, StringComparison.Ordinal);
        Assert.Contains("0 useful · 0 unused · 1 not rated", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hook_ShowsTheChatSummary_EvenWhenThePromptInjectsNothing()
    {
        using var repo = new TempRepo();
        await using var db = new TestDatabase();
        await Init(db);

        string Prompt(string text) => new JsonObject
        {
            ["prompt"] = text, ["cwd"] = repo.Path, ["session_id"] = "chat-empty",
        }.ToJsonString();

        string last = string.Empty;
        for (var i = 1; i <= 5; i++)
        {
            last = await RunHookCliRaw(db, Prompt("What a nice day"));
        }

        var output = JsonNode.Parse(last)!;
        Assert.Null(output["hookSpecificOutput"]);
        Assert.Contains("0 rules injected into context", output["systemMessage"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hook_NonDevelopmentPrompt_OutputsNothing()
    {
        using var repo = new TempRepo();
        await using var db = new TestDatabase();
        await Init(db);
        await SeedAndPromoteMoqRule(db);

        var output = await RunHookCli(db, Payload("Write a poem about cats", repo.Path));

        Assert.Equal(string.Empty, output);
    }
}

/// <summary>
/// E2E coverage for the dev container scaffolder and accepted-PR-comment capture.
/// These don't touch Console, so they may run in parallel with everything else.
/// </summary>
public class DevcontainerAndCaptureE2ETests
{
    private static async Task Init(TestDatabase db)
    {
        await using var scope = db.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
    }

    // ---- 3. devcontainer init idempotency -------------------------------------

    [Fact]
    public void DevcontainerInit_RunTwice_IsIdempotentAndPreservesContent()
    {
        using var repo = new TempRepo();

        const string existingClaudeMd = "# My Project\n\nProject-specific notes that must survive.\n";
        File.WriteAllText(Path.Combine(repo.Path, "CLAUDE.md"), existingClaudeMd);

        DevcontainerScaffolder.Init(repo.Path, createDevcontainer: true);
        DevcontainerScaffolder.Init(repo.Path, createDevcontainer: true);

        var script = Path.Combine(repo.Path, DevcontainerScaffolder.PostCreateRelativePath);
        var settings = Path.Combine(repo.Path, DevcontainerScaffolder.ClaudeSettingsRelativePath);
        var claudeMd = Path.Combine(repo.Path, ClaudeMdGuidance.RelativePath);

        Assert.True(File.Exists(script));
        Assert.True(File.Exists(settings));
        Assert.True(File.Exists(claudeMd));

        // The hook command appears exactly once across the settings file.
        Assert.Equal(1, Occurrences(File.ReadAllText(settings), DevcontainerScaffolder.HookCommand));

        // The guidance block appears exactly once, and prior content is preserved.
        var claudeText = File.ReadAllText(claudeMd);
        Assert.Equal(1, Occurrences(claudeText, ClaudeMdGuidance.Heading));
        Assert.StartsWith(existingClaudeMd, claudeText);
    }

    // ---- 4. existing devcontainer safety --------------------------------------

    [Fact]
    public void DevcontainerInit_WithExistingManifest_DoesNotOverwriteAndReturnsMergeSteps()
    {
        using var repo = new TempRepo();

        var manifestPath = Path.Combine(repo.Path, DevcontainerScaffolder.DevcontainerJsonRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        const string customJsonc = """
        {
          // hand-maintained dev container
          "name": "my-custom-box",
          "image": "ghcr.io/acme/devbox:latest"
        }
        """;
        File.WriteAllText(manifestPath, customJsonc);

        var result = DevcontainerScaffolder.Init(repo.Path);

        // The manifest is untouched, byte for byte.
        Assert.False(result.CreatedDevcontainerJson);
        Assert.Equal(customJsonc, File.ReadAllText(manifestPath));

        // Merge instructions are returned for the user to apply by hand.
        Assert.NotNull(result.ManualSteps);
        Assert.Contains("postCreateCommand", result.ManualSteps);

        // The setup script is still written (it never clobbers an existing manifest).
        Assert.True(File.Exists(Path.Combine(repo.Path, DevcontainerScaffolder.PostCreateRelativePath)));
    }

    // ---- 6. rebuild persistence (script content, no real rebuild) -------------

    [Fact]
    public void PostCreateScript_ContainsTheRebuildSurvivalSteps()
    {
        var script = DevcontainerScaffolder.PostCreateScript;

        Assert.Contains("dotnet tool update --global AgentRecall", script);
        Assert.Contains("\"$AGENTRECALL_BIN\" init", script);
        // Registered by absolute path so the MCP server starts regardless of PATH.
        Assert.Contains("claude mcp add agentrecall \"$AGENTRECALL_BIN\" mcp", script);
        Assert.Contains("\"$AGENTRECALL_BIN\" --version", script);
        Assert.Contains("AgentRecall ready", script);
    }

    // ---- 5. accepted PR comment capture ---------------------------------------

    [Fact]
    public async Task ImportPrComment_Accepted_CreatesActiveRepositoryScopedRuleAndEvent()
    {
        await using var db = new TestDatabase();
        await Init(db);

        await using var scope = db.CreateScope();
        var importer = scope.ServiceProvider.GetRequiredService<IPullRequestImportService>();

        var result = await importer.ImportAsync(
            [new() { Body = "Always forward the custom port in login redirects." }],
            new PullRequestImportOptions
            {
                Accepted = true,
                ScopeLevel = ScopeLevel.Repository,
                ScopeValue = "skedda",
            });

        Assert.Equal(1, result.RulesCreated);

        var rules = await scope.ServiceProvider.GetRequiredService<IRecallRuleRepository>().ListAsync();
        var rule = Assert.Single(rules);
        Assert.Equal(RuleStatus.Active, rule.Status);
        Assert.Equal(ScopeLevel.Repository, rule.ScopeLevel);
        Assert.Equal("skedda", rule.ScopeValue);

        // The capture also records an audit event.
        var events = await scope.ServiceProvider.GetRequiredService<IRecallEventRepository>().ListAsync();
        Assert.NotEmpty(events);
    }

    [Fact]
    public async Task ImportPrComment_NotAccepted_CreatesPendingRule()
    {
        await using var db = new TestDatabase();
        await Init(db);

        await using var scope = db.CreateScope();
        var importer = scope.ServiceProvider.GetRequiredService<IPullRequestImportService>();

        await importer.ImportAsync(
            [new() { Body = "Always forward the custom port in login redirects." }],
            new PullRequestImportOptions { ScopeLevel = ScopeLevel.Repository, ScopeValue = "skedda" });

        var rules = await scope.ServiceProvider.GetRequiredService<IRecallRuleRepository>().ListAsync();
        var rule = Assert.Single(rules);
        Assert.Equal(RuleStatus.Pending, rule.Status);
    }

    private static int Occurrences(string haystack, string needle) =>
        haystack.Split(needle).Length - 1;
}

/// <summary>A throwaway directory with a <c>.git</c> marker, cleaned up on dispose.</summary>
internal sealed class TempRepo : IDisposable
{
    public string Path { get; }

    public TempRepo()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "agentrecall-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(System.IO.Path.Combine(Path, ".git"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }
}
