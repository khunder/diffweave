using System.Text.RegularExpressions;
using AwesomeAssertions;
using DiffWeave.Core.Merge;
using DiffWeave.Core.Plugins;
using DiffWeave.Extensibility;
using NUnit.Framework;

namespace DiffWeave.Plugins.OpenCode.Tests;

public class OpenCodeAssistantTests
{
    private static readonly string[] s_base = ["header", "timeout = 10", "middle", "retries = 1", "footer"];
    private static readonly string[] s_left = ["header", "timeout = 20", "middle", "retries = 2", "footer"];
    private static readonly string[] s_right = ["header", "timeout = 10 # seconds", "middle", "retries = 3", "footer"];

    private sealed class FakeOpenCode(Func<string, string, string> answer, params string[] models) : IOpenCodeGateway, IOpenCodeConnection
    {
        public List<string> Prompts { get; } = [];

        public List<string> Models { get; } = [];

        public bool Disposed { get; private set; }

        public Task<IOpenCodeConnection> ConnectAsync(CancellationToken cancellationToken) => Task.FromResult<IOpenCodeConnection>(this);

        public Task<IReadOnlyList<string>> ListModelsAsync(string providerId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(models);

        public Task<string> GenerateAsync(string providerId, string model, string prompt, CancellationToken cancellationToken)
        {
            Prompts.Add(prompt);
            Models.Add(model);
            return Task.FromResult(answer(prompt, Regex.Match(prompt, "<(resolution-[0-9a-f]{8})").Groups[1].Value));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static MergeSession Session()
    {
        MergeSession s = MergeSession.Create(s_base, s_left, s_right);
        s.AutoResolve();
        return s;
    }

    /// <summary>Left renames a function; right adds a call to the old name elsewhere: textually no conflict there.</summary>
    private static MergeSession RenameSession()
    {
        MergeSession s = MergeSession.Create(
            ["def load(path):", "    return open(path).read()", "", "LIMIT = 10", "", "def main():", "    print(load('a'))"],
            ["def read_text(path):", "    return open(path).read()", "", "LIMIT = 20", "", "def main():", "    print(read_text('a'))"],
            ["def load(path):", "    return open(path).read()", "", "LIMIT = 10  # lines", "", "def helper():", "    return load('b')", "", "def main():", "    print(load('a'))"]);
        s.AutoResolve();
        return s;
    }

    private static MergeAssistantRequest Request(MergeSession s, string? instruction = null)
        => new() { Snapshot = s.CreateSnapshot(outputName: @"C:\Users\someone\secret-project\app.ini"), UserInstruction = instruction };

    private static string Answer(string tag, string body, string confidence = "0.9")
        => $"<rationale>Combined.</rationale>\n<confidence>{confidence}</confidence>\n<{tag}>\n{body}\n</{tag}>";

    [Test]
    public async Task Proposes_one_resolution_per_conflict_and_applies_undoably()
    {
        FakeOpenCode fake = new((p, tag) => Answer(tag, p.Contains("retries = 2\n</left>", StringComparison.Ordinal) ? "retries = 3" : "timeout = 20 # seconds"), "m:cloud", "local:9b");
        MergeSession s = Session();
        MergeAssistantResult r = await new OpenCodeMergeAssistant(ModelProvider.Ollama, new JsonSettingsStore(), fake).RunAsync(Request(s, "prefer larger"), default);

        r.Proposals.Should().HaveCount(2);
        fake.Models.Should().AllBe("local:9b", "a cloud model is never picked implicitly");
        fake.Disposed.Should().BeTrue();
        fake.Prompts.Should().AllSatisfy(p => p.Should().Contain("prefer larger").And.Contain("app.ini").And.NotContain("secret-project"));
        s.ApplyProposals(r.Proposals).Should().Be(2);
        s.BuildOutput().Lines.Should().Equal("header", "timeout = 20 # seconds", "middle", "retries = 3", "footer");
        s.Undo();
        s.UnresolvedConflictCount.Should().Be(2);
    }

    [Test]
    public async Task One_bad_answer_does_not_lose_the_others()
    {
        int n = 0;
        FakeOpenCode fake = new((_, tag) => n++ == 0 ? "no idea" : Answer(tag, "retries = 3"), "claude-sonnet-5-6");
        MergeAssistantResult r = await new OpenCodeMergeAssistant(ModelProvider.Claude, new JsonSettingsStore(), fake).RunAsync(Request(Session()), default);
        r.Proposals.Should().ContainSingle();
        r.Diagnostics.Should().Contain(d => d.Severity == MessageSeverity.Warning && d.Message.Contains("expected format", StringComparison.Ordinal));
    }

    [Test]
    public async Task Warns_when_a_neighbouring_line_is_repeated()
    {
        FakeOpenCode fake = new((_, tag) => Answer(tag, "header\ntimeout = 20"), "local");
        MergeAssistantResult r = await new OpenCodeMergeAssistant(ModelProvider.Ollama, new JsonSettingsStore(), fake).RunAsync(Request(Session()), default);
        r.Diagnostics.Should().ContainSingle(d => d.Message.Contains("repeat", StringComparison.Ordinal));
    }

    [Test]
    public async Task Oversized_conflicts_are_not_sent()
    {
        JsonSettingsStore settings = new();
        settings.Set("maxPromptCharacters", 1000);
        FakeOpenCode fake = new((_, tag) => Answer(tag, "x"), "local");
        MergeAssistantResult r = await new OpenCodeMergeAssistant(ModelProvider.Ollama, settings, fake).RunAsync(Request(Session()), default);
        fake.Prompts.Should().BeEmpty();
        r.Diagnostics.Should().Contain(d => d.Message.Contains("too large", StringComparison.Ordinal));
    }

    [Test]
    public async Task Unknown_model_is_reported()
    {
        JsonSettingsStore settings = new();
        settings.Set("claudeModel", "nope");
        FakeOpenCode fake = new((_, _) => string.Empty, "claude-sonnet-5-6");
        Func<Task> run = () => new OpenCodeMergeAssistant(ModelProvider.Claude, settings, fake).RunAsync(Request(Session()), default);
        await run.Should().ThrowAsync<AssistantException>().WithMessage("*nope*claude-sonnet-5-6*");
    }

    [Test]
    public void Disclosure_names_the_real_destination()
    {
        JsonSettingsStore settings = new();
        OpenCodeMergeAssistant ollama = new(ModelProvider.Ollama, settings, new FakeOpenCode((_, _) => string.Empty));
        ollama.Capabilities.Should().HaveFlag(MergeAssistantCapabilities.UsesNetwork);
        ollama.Describe(Request(Session())).Destination.Should().Contain("local model");
        ollama.Describe(Request(Session())).Data.Should().Contain("2 conflicts").And.NotContain("secret-project");
        settings.Set("ollamaModel", "mistral-large-4:cloud");
        ollama.Describe(Request(Session())).Destination.Should().Contain("cloud service");
    }

    [Test]
    public async Task Ollama_cloud_prefix_selects_that_provider_and_is_disclosed()
    {
        JsonSettingsStore settings = new();
        settings.Set("ollamaModel", "ollama-cloud/deepseek");
        FakeOpenCode fake = new((_, tag) => Answer(tag, "x"), "deepseek");
        OpenCodeMergeAssistant a = new(ModelProvider.Ollama, settings, fake);
        a.Describe(Request(Session())).Destination.Should().Contain("cloud service");
        MergeAssistantResult r = await a.RunAsync(Request(Session()), default);
        fake.Models.Should().AllBe("deepseek");
        r.Diagnostics.Should().Contain(d => d.Message == "Model: ollama-cloud/deepseek");
    }

    private static MergeAssistantRequest FileRequest(MergeSession s) => Request(s) with
    {
        TargetRegionIds = [.. s.Regions.Where(r => r.IsChange).Select(r => r.Index)],
        Options = new Dictionary<string, string> { [MergeAssistantOptions.Scope] = MergeAssistantOptions.WholeFile },
    };

    [Test]
    public async Task Whole_file_is_one_request_that_may_also_fix_merged_changes()
    {
        MergeSession s = MergeSession.Create(["def a():", "x", "one", "y", "a()"], ["def b():", "x", "two", "y", "a()"], ["def a():", "x", "three", "y", "a()", "a()"]);
        s.AutoResolve();
        int[] ids = [.. s.Regions.Where(r => r.IsChange).Select(r => r.Index)];
        ids.Should().HaveCount(3);
        FakeOpenCode fake = new((_, tag) => string.Concat(new[] { (ids[0], "def b():"), (ids[1], "two three"), (ids[2], "b()"), (99, "junk") }
            .Select(x => $"<{tag} id=\"{x.Item1}\">\n<rationale>r{x.Item1}</rationale>\n<confidence>0.8</confidence>\n<{tag}-lines>\n{x.Item2}\n</{tag}-lines>\n</{tag}>\n")), "local");
        OpenCodeMergeAssistant a = new(ModelProvider.Ollama, new JsonSettingsStore(), fake);
        a.Describe(FileRequest(s)).Data.Should().Contain("whole merged text").And.Contain("3 changes");
        MergeAssistantResult r = await a.RunAsync(FileRequest(s), default);

        string prompt = fake.Prompts.Should().ContainSingle().Subject;
        prompt.Should().Contain("state=\"conflict\"").And.Contain("state=\"merged\"").And.NotContain("secret-project");
        r.Proposals.Select(p => p.RegionId).Should().Equal([ids[1], ids[2]], "an answer equal to the current text is not a proposal");
        r.Proposals[0].Rationale.Should().Be("r" + ids[1]);
    }

    [Test]
    public async Task Whole_file_reports_conflicts_without_an_answer()
    {
        FakeOpenCode fake = new((_, _) => "sorry", "local");
        MergeAssistantResult r = await new OpenCodeMergeAssistant(ModelProvider.Ollama, new JsonSettingsStore(), fake).RunAsync(FileRequest(Session()), default);
        r.Proposals.Should().BeEmpty();
        r.Diagnostics.Count(d => d.Severity == MessageSeverity.Warning).Should().Be(2);
    }

    [Test]
    public async Task Model_can_be_listed_chosen_and_reset()
    {
        JsonSettingsStore settings = new();
        OpenCodeMergeAssistant a = new(ModelProvider.Ollama, settings, new FakeOpenCode((_, _) => string.Empty, "m1"));
        (await a.ListModelsAsync(default)).Should().Equal("m1", "ollama-cloud/m1");
        a.Model.Should().BeNull();
        a.Model = "ollama-cloud/m1";
        settings.Get("ollamaModel", "").Should().Be("ollama-cloud/m1");
        a.Model = null;
        a.Model.Should().BeNull();
        new OpenCodeMergeAssistant(ModelProvider.Claude, settings, new FakeOpenCode((_, _) => string.Empty)).Model.Should().Be("claude-sonnet-5-6");
    }

    [Test]
    public void Parses_empty_indented_fenced_and_blank_line_answers()
    {
        ConflictPrompt.Parse("<rationale>r</rationale><t>\n</t>", "t", false).Lines.Should().BeEmpty();
        ConflictPrompt.Parse("<rationale>r</rationale><t></t>", "t", false).Lines.Should().BeEmpty();
        ConflictPrompt.Parse("<t>\r\n    a\r\n\r\n</t>", "t", false).Lines.Should().Equal("    a", "");
        ConflictPrompt.Parse("<t>\n```cs\na\n```\n</t>", "t", false).Lines.Should().Equal("a");
        ConflictPrompt.Parse("<t>\n```cs\na\n```\n</t>", "t", true).Lines.Should().HaveCount(3);
        ConflictPrompt.Parse("<rationale>pick one</rationale>", "t", false).Lines.Should().BeNull();
    }

    [Test]
    public void Rejects_conflict_markers_and_truncated_answers()
    {
        ((Action)(() => ConflictPrompt.Parse("<t>\n<<<<<<< a\nx\n>>>>>>> b\n</t>", "t", false))).Should().Throw<AssistantException>();
        ((Action)(() => ConflictPrompt.Parse("<t>\nx", "t", false))).Should().Throw<AssistantException>().WithMessage("*cut off*");
    }

    /// <summary>Real run: set DIFFWEAVE_OPENCODE_TEST_COMMAND to an opencode executable, with Ollama running.</summary>
    [Test]
    [Explicit("Needs OpenCode and a local Ollama model")]
    public async Task Live_ollama()
    {
        JsonSettingsStore settings = new();
        settings.Set("ollamaModel", Environment.GetEnvironmentVariable("DIFFWEAVE_OPENCODE_TEST_MODEL") ?? string.Empty);
        settings.Set("command", Environment.GetEnvironmentVariable("DIFFWEAVE_OPENCODE_TEST_COMMAND") ?? string.Empty);
        OpenCodeMergeAssistant a = new(ModelProvider.Ollama, settings, new OpenCodeGateway(settings));
        MergeAssistantRequest request = Environment.GetEnvironmentVariable("DIFFWEAVE_OPENCODE_TEST_SCOPE") == "file"
            ? FileRequest(RenameSession())
            : Request(Session(), "use the larger retry count");
        TestContext.Out.WriteLine(string.Join(", ", await a.ListModelsAsync(default)));
        MergeAssistantRunResult run = await MergeAssistantRunner.RunAsync(a, request, a.GetTimeout(request));
        TestContext.Out.WriteLine($"{run.Elapsed}");
        foreach (AssistantDiagnostic d in run.Result.Diagnostics)
        {
            TestContext.Out.WriteLine(d);
        }

        foreach (ResolutionProposal p in run.Result.Proposals)
        {
            TestContext.Out.WriteLine($"{p.RegionId} {p.Confidence} {p.Rationale}\n{string.Join("\n", p.ReplacementLines)}");
        }

        run.Succeeded.Should().BeTrue();
        run.Result.Proposals.Should().NotBeEmpty();
    }
}
