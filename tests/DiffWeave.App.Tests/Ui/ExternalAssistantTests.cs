using Avalonia.Headless.NUnit;
using DiffWeave.App.Documents;
using DiffWeave.App.Services;
using DiffWeave.App.ViewModels;
using DiffWeave.Core.Merge;
using DiffWeave.Core.Plugins;
using DiffWeave.Extensibility;

namespace DiffWeave.App.Tests.Ui;

/// <summary>Assistants that send data out: consent, instruction, cancellation and out-of-date proposals.</summary>
public class ExternalAssistantTests
{
    private sealed class FakeExternal : IExternalMergeAssistant, IModelMergeAssistant
    {
        public string? Model { get; set; }

        public string? AutomaticModelLabel => "Automatic";

        public int Listed { get; private set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken)
        {
            Listed++;
            return Task.FromResult<IReadOnlyList<string>>(["m1", "m2"]);
        }

        public string Destination { get; set; } = "model-1";

        public List<MergeAssistantRequest> Requests { get; } = [];

        public TaskCompletionSource? Gate { get; set; }

        public string Id => "test.external";

        public string DisplayName => "External";

        public string? Description => null;

        public MergeAssistantCapabilities Capabilities => MergeAssistantCapabilities.ProposeResolutions | MergeAssistantCapabilities.UsesNetwork;

        public AssistantDisclosure Describe(MergeAssistantRequest request) => new(Destination, "two conflicts");

        public TimeSpan GetTimeout(MergeAssistantRequest request) => TimeSpan.FromSeconds(20);

        public async Task<MergeAssistantResult> RunAsync(MergeAssistantRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Gate is not null)
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }

            return new MergeAssistantResult
            {
                Proposals = [.. request.Snapshot.Regions.Where(r => r.Kind == MergeRegionKind.Conflict).Select(r => new ResolutionProposal(r.Id, ["merged"], "why", 0.5))],
            };
        }
    }

    private static async Task<(UiHarness Harness, FakeExternal Assistant, MergeDocument Doc)> OpenAsync()
    {
        UiHarness h = new();
        FakeExternal fake = new();
        h.Plugins.Manager.MergeAssistants.Register(fake);
        (string b, string l, string r) = AssistantsPanelTests.WriteWhitespaceConflict(h.Directory);
        MergeDocument? doc = await h.ViewModel.OpenMergeAsync([b, l, r], null, null);
        return (h, fake, doc!);
    }

    [AvaloniaTest]
    public async Task Nothing_is_sent_without_consent_and_consent_is_per_destination()
    {
        (UiHarness h, FakeExternal fake, MergeDocument _) = await OpenAsync();
        using UiHarness owned = h;
        AssistantsViewModel a = h.ViewModel.Assistants;
        await a.RunForAllCommand.ExecuteAsync(null);
        fake.Requests.Should().BeEmpty("the question was dismissed");
        h.Dialogs.Questions.Should().ContainSingle(q => q.Contains("model-1", StringComparison.Ordinal) && q.Contains("two conflicts", StringComparison.Ordinal));

        h.Dialogs.Answers.Enqueue(0);
        a.Instruction = "  keep both ";
        await a.RunForAllCommand.ExecuteAsync(null);
        await a.RunForAllCommand.ExecuteAsync(null);
        fake.Requests.Should().HaveCount(2);
        fake.Requests[0].UserInstruction.Should().Be("keep both");
        h.Dialogs.Questions.Should().HaveCount(2, "consent is remembered");

        fake.Destination = "model-2";
        await a.RunForAllCommand.ExecuteAsync(null);
        h.Dialogs.Questions.Should().HaveCount(3);
        fake.Requests.Should().HaveCount(2);
    }

    [AvaloniaTest]
    public async Task Whole_file_covers_all_changes_and_needs_its_own_consent()
    {
        (UiHarness h, FakeExternal fake, MergeDocument doc) = await OpenAsync();
        using UiHarness owned = h;
        AssistantsViewModel a = h.ViewModel.Assistants;
        h.Dialogs.Answers.Enqueue(0);
        await a.RunForAllCommand.ExecuteAsync(null);
        await a.RunForFileCommand.ExecuteAsync(null);
        fake.Requests.Should().ContainSingle("agreeing to send conflicts is not agreeing to send the file");
        h.Dialogs.Answers.Enqueue(0);
        await a.RunForFileCommand.ExecuteAsync(null);
        fake.Requests[1].IsWholeFile().Should().BeTrue();
        fake.Requests[1].TargetRegionIds.Should().HaveCount(doc.Session.Regions.Count(r => r.IsChange));
        fake.Requests[0].IsWholeFile().Should().BeFalse();
        await a.RunForAllCommand.ExecuteAsync(null);
        h.Dialogs.Questions.Should().HaveCount(3, "the file includes its conflicts");
    }

    [AvaloniaTest]
    public async Task Model_is_shown_and_can_be_changed_and_the_preview_fills_the_panel()
    {
        (UiHarness h, FakeExternal fake, MergeDocument _) = await OpenAsync();
        using UiHarness owned = h;
        AssistantsViewModel a = h.ViewModel.Assistants;
        h.ViewModel.IsAssistantsPanelVisible = true;
        h.Window.Pump();
        a.HasModels.Should().BeTrue();
        a.SelectedModel.Should().Be("Automatic");
        await a.LoadModelsAsync();
        await a.LoadModelsAsync();
        fake.Listed.Should().Be(1);
        a.Models.Should().Equal("Automatic", "m1", "m2");
        a.SelectedModel = "m2";
        fake.Model.Should().Be("m2");

        h.Dialogs.Answers.Enqueue(0);
        await a.RunForAllCommand.ExecuteAsync(null);
        a.StatusText.Should().Contain("m2");
        h.Window.Pump();
        h.Window.Pump();
        DiffWeave.App.Views.AssistantsPanel panel = Avalonia.Controls.ControlExtensions.FindControl<DiffWeave.App.Views.AssistantsPanel>(h.Window, "AssistantsPanelView")!;
        h.Window.SaveScreenshot("assistants-model-preview");
        double height = panel.Preview.Bounds.Height;
        h.Window.Height += 300;
        h.Window.Pump();
        h.Window.Pump();
        panel.Preview.Bounds.Height.Should().BeGreaterThan(height + 140, "the preview takes the free space");
        a.SelectedModel = "Automatic";
        fake.Model.Should().BeNull();
    }

    [AvaloniaTest]
    public async Task Regions_edited_while_the_assistant_ran_are_not_overwritten()
    {
        (UiHarness h, FakeExternal fake, MergeDocument doc) = await OpenAsync();
        using UiHarness owned = h;
        AssistantsViewModel a = h.ViewModel.Assistants;
        fake.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Dialogs.Answers.Enqueue(0);
        Task run = a.RunForAllCommand.ExecuteAsync(null);
        int edited = doc.Session.FindNextUnresolvedConflict(-1);
        doc.Session.Resolve(edited, ResolutionChoice.Right);
        fake.Gate.SetResult();
        await run;

        a.AcceptAllCommand.Execute(null);
        a.Proposals.Single(p => p.Proposal.RegionId == edited).State.Should().Be(ProposalState.Stale);
        a.Proposals.Count(p => p.State == ProposalState.Accepted).Should().Be(1);
        doc.Session.GetResolution(edited).Choice.Should().Be(ResolutionChoice.Right);
    }

    [AvaloniaTest]
    public async Task Cancel_and_switching_tabs_stop_the_run()
    {
        (UiHarness h, FakeExternal fake, MergeDocument _) = await OpenAsync();
        using UiHarness owned = h;
        AssistantsViewModel a = h.ViewModel.Assistants;
        fake.Gate = new TaskCompletionSource();
        h.Dialogs.Answers.Enqueue(0);
        Task run = a.RunForAllCommand.ExecuteAsync(null);
        a.CancelRunCommand.CanExecute(null).Should().BeTrue();
        a.CancelRunCommand.Execute(null);
        await run;
        a.StatusText.Should().Be("Cancelled.");
        a.IsBusy.Should().BeFalse();

        run = a.RunForAllCommand.ExecuteAsync(null);
        string x = Path.Combine(h.Directory, "x.txt");
        File.WriteAllText(x, "x\n");
        await h.ViewModel.OpenFilesAsync([x, x]);
        await run;
        a.Proposals.Should().BeEmpty();
    }

    [AvaloniaTest]
    public void OpenCode_plugin_loads_from_its_build_folder()
    {
        string config = Path.GetFileName(TestContext.CurrentContext.TestDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string built = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "DiffWeave.Plugins.OpenCode", config));
        string plugins = Path.Combine(TestUtil.CreateTempDirectory(), "plugins");
        string target = Path.Combine(plugins, "opencode");
        Directory.CreateDirectory(target);
        foreach (string f in Directory.GetFiles(built))
        {
            File.Copy(f, Path.Combine(target, Path.GetFileName(f)));
        }

        using UiHarness h = new(new PluginService([plugins]));
        IReadOnlyList<PluginInfo> loaded = h.Plugins.LoadAll();
        loaded.Should().ContainSingle(p => p.State == PluginState.Loaded, string.Join("; ", loaded.Select(p => p.Error)));
        h.ViewModel.Assistants.Assistants.Select(x => x.Name).Should().BeEquivalentTo("Ollama (OpenCode)", "Claude (OpenCode)");
        File.Exists(Path.Combine(target, "OpenCode.Sdk.dll")).Should().BeTrue();
        File.Exists(Path.Combine(target, "DiffWeave.Extensibility.dll")).Should().BeFalse();
    }
}
