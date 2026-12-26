using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiffWeave.App.Documents;
using DiffWeave.App.Editor;
using DiffWeave.App.Services;
using DiffWeave.Core.Diff;
using DiffWeave.Core.Merge;
using DiffWeave.Core.Plugins;
using DiffWeave.Extensibility;

namespace DiffWeave.App.ViewModels;

/// <summary>A registered merge assistant as listed in the panel.</summary>
public sealed class AssistantItem(IMergeAssistant assistant)
{
    /// <summary>The assistant.</summary>
    public IMergeAssistant Assistant { get; } = assistant;

    /// <summary>Display name.</summary>
    public string Name => Assistant.DisplayName;

    /// <summary>Description.</summary>
    public string Description => Assistant.Description ?? string.Empty;

    /// <summary>Human-readable capabilities.</summary>
    public string CapabilitiesText
    {
        get
        {
            List<string> parts = [];
            MergeAssistantCapabilities c = Assistant.Capabilities;
            if (c.HasFlag(MergeAssistantCapabilities.ProposeResolutions))
            {
                parts.Add("proposes resolutions");
            }

            if (c.HasFlag(MergeAssistantCapabilities.ExplainConflicts))
            {
                parts.Add("explains conflicts");
            }

            if (c.HasFlag(MergeAssistantCapabilities.Deterministic))
            {
                parts.Add("deterministic");
            }

            if (c.HasFlag(MergeAssistantCapabilities.UsesNetwork))
            {
                parts.Add("uses network");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>Review state of a proposal.</summary>
public enum ProposalState
{
    /// <summary>Not decided yet.</summary>
    Pending,

    /// <summary>Applied to the merge.</summary>
    Accepted,

    /// <summary>Dismissed.</summary>
    Rejected,

    /// <summary>Not applicable any more: the region changed after the assistant looked at it.</summary>
    Stale,
}

/// <summary>A proposal shown for review.</summary>
public sealed partial class ProposalItem : ObservableObject
{
    internal ProposalItem(ResolutionProposal proposal, string source, string regionLabel, IReadOnlyList<string> previewLines, IReadOnlyList<HighlightKind> previewKinds, MergeDocument document, RegionResolution baseline)
    {
        Document = document;
        Baseline = baseline;
        Proposal = proposal;
        Source = source;
        RegionLabel = regionLabel;
        PreviewLines = previewLines;
        PreviewKinds = previewKinds;
    }

    /// <summary>The proposal.</summary>
    public ResolutionProposal Proposal { get; }

    /// <summary>The merge the proposal was made for.</summary>
    internal MergeDocument Document { get; }

    /// <summary>The region's resolution when the assistant looked at it.</summary>
    internal RegionResolution Baseline { get; }

    /// <summary>True when the region still has the resolution the proposal was made for.</summary>
    internal bool IsCurrent
    {
        get
        {
            RegionResolution now = Document.Session.GetResolution(Proposal.RegionId);
            return now.Choice == Baseline.Choice && (now.CustomLines ?? []).SequenceEqual(Baseline.CustomLines ?? [], StringComparer.Ordinal);
        }
    }

    /// <summary>Assistant display name.</summary>
    public string Source { get; }

    /// <summary>"Conflict 2 · output line 14".</summary>
    public string RegionLabel { get; }

    /// <summary>Rationale.</summary>
    public string Rationale => Proposal.Rationale;

    /// <summary>Confidence 0..1.</summary>
    public double Confidence => Math.Clamp(Proposal.Confidence, 0, 1);

    /// <summary>Confidence as percent text.</summary>
    public string ConfidenceText => Confidence.ToString("P0", CultureInfo.InvariantCulture);

    /// <summary>Unified preview lines (prefixed "-", "+", " ").</summary>
    public IReadOnlyList<string> PreviewLines { get; }

    /// <summary>Highlight of each preview line.</summary>
    public IReadOnlyList<HighlightKind> PreviewKinds { get; }

    /// <summary>Review state.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending), nameof(StateText))]
    public partial ProposalState State { get; set; }

    /// <summary>True while undecided.</summary>
    public bool IsPending => State == ProposalState.Pending;

    /// <summary>State label.</summary>
    public string StateText => State switch
    {
        ProposalState.Accepted => "Accepted",
        ProposalState.Rejected => "Rejected",
        ProposalState.Stale => "Out of date",
        _ => string.Empty,
    };
}

/// <summary>
/// The Assistants side panel: lists registered <see cref="IMergeAssistant"/>s, runs one for the current conflict
/// (or all unresolved conflicts), and lets the user preview, accept or reject the returned proposals. Accepted
/// proposals are applied through <see cref="Core.Merge.MergeSession.ApplyProposals"/> and are therefore undoable.
/// </summary>
public sealed partial class AssistantsViewModel : ObservableObject
{
    private readonly PluginService _plugins;
    private readonly Func<DiffDocument?> _document;
    private TaskCompletionSource<int>? _offer;
    private int _offerAccepted;
    private readonly HashSet<(string Assistant, string Destination, bool WholeFile, MergeDocument Document)> _consents = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _modelLists = [];
    private CancellationTokenSource? _runCts;
    private bool _updatingModels;

    /// <summary>The documentation pointer shown in the empty state.</summary>
    public const string DocsHint = "docs/extensibility.md";

    /// <summary>Creates the view model.</summary>
    public AssistantsViewModel(PluginService plugins, Func<DiffDocument?> document)
    {
        _plugins = plugins;
        _document = document;
        plugins.Changed += (_, _) => RefreshAssistants();
        RefreshAssistants();
    }

    /// <summary>Raised with status messages.</summary>
    public event EventHandler<string>? Message;

    /// <summary>Asks the user a question (title, message, buttons); returns the button index. Without it nothing is ever sent.</summary>
    public Func<string, string, string[], Task<int>>? Ask { get; set; }

    /// <summary>Optional instruction passed to the assistant.</summary>
    [ObservableProperty]
    public partial string Instruction { get; set; } = string.Empty;

    /// <summary>Registered assistants.</summary>
    public ObservableCollection<AssistantItem> Assistants { get; } = [];

    /// <summary>Proposals of the last run.</summary>
    public ObservableCollection<ProposalItem> Proposals { get; } = [];

    /// <summary>Diagnostics of the last run.</summary>
    public ObservableCollection<string> Diagnostics { get; } = [];

    /// <summary>The selected assistant.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunForCurrentCommand), nameof(RunForAllCommand), nameof(RunForFileCommand))]
    public partial AssistantItem? SelectedAssistant { get; set; }

    /// <summary>Models of the selected assistant; only the current one until <see cref="LoadModelsAsync"/> ran.</summary>
    public ObservableCollection<string> Models { get; } = [];

    /// <summary>The model of the selected assistant.</summary>
    [ObservableProperty]
    public partial string? SelectedModel { get; set; }

    /// <summary>True when the selected assistant has a choice of models.</summary>
    public bool HasModels => SelectedAssistant?.Assistant is IModelMergeAssistant;

    partial void OnSelectedAssistantChanged(AssistantItem? value)
    {
        _updatingModels = true;
        Models.Clear();
        if (value?.Assistant is IModelMergeAssistant m)
        {
            string current = m.Model ?? m.AutomaticModelLabel ?? "(none)";
            Models.Add(current);
            AddModels(m);
            SelectedModel = current;
        }

        _updatingModels = false;
        OnPropertyChanged(nameof(HasModels));
    }

    partial void OnSelectedModelChanged(string? value)
    {
        if (!_updatingModels && value is not null && SelectedAssistant?.Assistant is IModelMergeAssistant m)
        {
            m.Model = value == m.AutomaticModelLabel ? null : value;
        }
    }

    /// <summary>Fetches the model list of the selected assistant (once; a failure is tried again next time).</summary>
    public async Task LoadModelsAsync()
    {
        if (SelectedAssistant?.Assistant is not IModelMergeAssistant m || !_modelLists.TryAdd(m.Id, []))
        {
            return;
        }

        StatusText = "Loading models…";
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(45));
            IReadOnlyList<string> models = await Task.Run(() => m.ListModelsAsync(cts.Token), cts.Token).ConfigureAwait(true);
            _modelLists[m.Id] = models;
            if (ReferenceEquals(SelectedAssistant?.Assistant, m))
            {
                AddModels(m);
            }

            StatusText = $"{models.Count} model(s) available.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StatusText = $"Could not list the models: {ex.Message}";
        }
        finally
        {
            if (_modelLists[m.Id].Count == 0)
            {
                _modelLists.Remove(m.Id);
            }
        }
    }

    private void AddModels(IModelMergeAssistant m)
    {
        // Added next to the current entry, never cleared: the drop-down is open while this runs.
        IEnumerable<string> automatic = m.AutomaticModelLabel is { } label ? [label] : [];
        foreach (string model in automatic.Concat(_modelLists.GetValueOrDefault(m.Id, [])))
        {
            if (!Models.Contains(model))
            {
                Models.Add(model);
            }
        }
    }

    /// <summary>The selected proposal (previewed).</summary>
    [ObservableProperty]
    public partial ProposalItem? SelectedProposal { get; set; }

    /// <summary>True while an assistant runs.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunForCurrentCommand), nameof(RunForAllCommand), nameof(RunForFileCommand), nameof(CancelRunCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>Status line of the panel.</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    /// <summary>True when at least one assistant is registered.</summary>
    public bool HasAssistants => Assistants.Count > 0;

    /// <summary>True when the empty state is shown.</summary>
    public bool ShowEmptyState => Assistants.Count == 0;

    /// <summary>True when proposals exist.</summary>
    public bool HasProposals => Proposals.Count > 0;

    /// <summary>True when a merge is open (assistants only work on merges).</summary>
    public bool IsMergeOpen => _document() is MergeDocument;

    /// <summary>Re-reads the registry.</summary>
    public void RefreshAssistants()
    {
        string? selectedId = SelectedAssistant?.Assistant.Id;
        Assistants.Clear();
        foreach (IMergeAssistant a in _plugins.Manager.MergeAssistants.Assistants)
        {
            Assistants.Add(new AssistantItem(a));
        }

        SelectedAssistant = Assistants.FirstOrDefault(a => a.Assistant.Id == selectedId) ?? Assistants.FirstOrDefault();
        OnPropertyChanged(nameof(HasAssistants));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(IsMergeOpen));
    }

    /// <summary>Notifies that the active document changed.</summary>
    public void OnDocumentChanged()
    {
        _runCts?.Cancel();
        ClearProposals();
        OnPropertyChanged(nameof(IsMergeOpen));
        RunForCurrentCommand.NotifyCanExecuteChanged();
        RunForAllCommand.NotifyCanExecuteChanged();
        RunForFileCommand.NotifyCanExecuteChanged();
    }

    private bool CanRun() => !IsBusy && SelectedAssistant is not null && _document() is MergeDocument;

    /// <summary>Runs the selected assistant for the current conflict.</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    public Task RunForCurrentAsync()
    {
        if (_document() is not MergeDocument doc)
        {
            return Task.CompletedTask;
        }

        int region = doc.CurrentRegion;
        if (region < 0 || !doc.Session.Regions[region].IsChange)
        {
            if (!doc.GoToNextUnresolvedConflict())
            {
                StatusText = "Select a conflict first.";
                return Task.CompletedTask;
            }

            region = doc.CurrentRegion;
        }

        return RunAsync(doc, [region]);
    }

    /// <summary>Runs the selected assistant for all unresolved conflicts.</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    public Task RunForAllAsync() => _document() is MergeDocument doc ? RunAsync(doc, []) : Task.CompletedTask;

    /// <summary>Runs the selected assistant on the merge as a whole: all changes, resolved ones included.</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    public Task RunForFileAsync()
    {
        if (_document() is not MergeDocument doc)
        {
            return Task.CompletedTask;
        }

        int[] changes = [.. doc.Session.Regions.Where(r => r.IsChange).Select(r => r.Index)];
        if (changes.Length == 0)
        {
            StatusText = "The files do not differ.";
            return Task.CompletedTask;
        }

        return RunAsync(doc, changes, true);
    }

    private async Task RunAsync(MergeDocument doc, IReadOnlyList<int> regions, bool wholeFile = false)
    {
        IMergeAssistant assistant = SelectedAssistant!.Assistant;
        string? instruction = string.IsNullOrWhiteSpace(Instruction) ? null : Instruction.Trim();
        if (instruction is null && assistant.Capabilities.HasFlag(MergeAssistantCapabilities.RequiresUserInstruction))
        {
            StatusText = $"{assistant.DisplayName} needs an instruction.";
            return;
        }

        IsBusy = true;
        ClearProposals();
        using CancellationTokenSource cts = new();
        _runCts = cts;
        try
        {
            // Taken before asking for consent: what is described is what is sent.
            MergeAssistantRequest request = new() { Snapshot = doc.CreateSnapshot(), TargetRegionIds = regions, UserInstruction = instruction };
            if (wholeFile)
            {
                request = request with { Options = new Dictionary<string, string> { [MergeAssistantOptions.Scope] = MergeAssistantOptions.WholeFile } };
            }

            RegionResolution[] baseline = [.. Enumerable.Range(0, doc.Session.Regions.Count).Select(doc.Session.GetResolution)];
            if (!await HasConsentAsync(assistant, request, doc).ConfigureAwait(true))
            {
                StatusText = "Not sent.";
                return;
            }

            cts.Token.ThrowIfCancellationRequested();
            StatusText = $"Running {Name(assistant)}…";
            TimeSpan? timeout = (assistant as IExternalMergeAssistant)?.GetTimeout(request);
            MergeAssistantRunResult run = await _plugins.Manager.RunAssistantAsync(assistant, request, timeout, cts.Token).ConfigureAwait(true);
            cts.Token.ThrowIfCancellationRequested();
            ShowResult(doc, run.Result, assistant.DisplayName, baseline);
            StatusText = run.Succeeded
                ? $"{run.Result.Proposals.Count} proposal(s) from {Name(assistant)} in {FormatElapsed(run.Elapsed)}"
                : $"{assistant.DisplayName} failed — see diagnostics";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Describe/GetTimeout are plugin code running outside the guarded runner.
            StatusText = $"{assistant.DisplayName} failed: {ex.Message}";
        }
        finally
        {
            _runCts = null;
            IsBusy = false;
        }
    }

    /// <summary>Stops the running assistant.</summary>
    [RelayCommand(CanExecute = nameof(IsBusy))]
    public void CancelRun() => _runCts?.Cancel();

    private static string Name(IMergeAssistant assistant)
        => assistant is IModelMergeAssistant { Model: { } model } ? $"{assistant.DisplayName}, {model}" : assistant.DisplayName;

    private static string FormatElapsed(TimeSpan t)
        => t.TotalSeconds < 1 ? $"{t.TotalMilliseconds:0} ms" : string.Create(CultureInfo.InvariantCulture, $"{t.TotalSeconds:0.0} s");

    /// <summary>Asks before data leaves the process; remembered for this merge, assistant and destination until the merge is closed.</summary>
    private async Task<bool> HasConsentAsync(IMergeAssistant assistant, MergeAssistantRequest request, MergeDocument doc)
    {
        if (!assistant.Capabilities.HasFlag(MergeAssistantCapabilities.UsesNetwork) && assistant is not IExternalMergeAssistant)
        {
            return true;
        }

        AssistantDisclosure d = (assistant as IExternalMergeAssistant)?.Describe(request)
            ?? new AssistantDisclosure("a service chosen by the plugin", "Possibly the full text and names of all input files and the output.");
        bool wholeFile = request.IsWholeFile();
        if (_consents.Contains((assistant.Id, d.Destination, true, doc)) || (!wholeFile && _consents.Contains((assistant.Id, d.Destination, false, doc))))
        {
            return true;
        }

        if (Ask is null)
        {
            return false;
        }

        string message = $"{assistant.DisplayName} sends text from this merge to:\n{d.Destination}\n\n{d.Data}\n\n"
            + $"Allowing this also covers further requests {(wholeFile ? "about this file" : "about single conflicts")} to the same destination while this merge is open.";
        if (await Ask("Send merge text to an assistant?", message, ["Send", "Cancel"]).ConfigureAwait(true) != 0)
        {
            return false;
        }

        _consents.Add((assistant.Id, d.Destination, wholeFile, doc));
        return true;
    }

    /// <summary>Shows proposals offered by a plugin command; completes with the number accepted once all are decided.</summary>
    public Task<int> OfferAsync(MergeAssistantResult result, string source, CancellationToken cancellationToken)
    {
        if (_document() is not MergeDocument doc)
        {
            return Task.FromResult(0);
        }

        ClearProposals();
        ShowResult(doc, result, source, null);
        if (Proposals.Count == 0)
        {
            return Task.FromResult(0);
        }

        _offer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _offerAccepted = 0;
        cancellationToken.Register(() => _offer?.TrySetCanceled());
        return _offer.Task;
    }

    private void ShowResult(MergeDocument doc, MergeAssistantResult result, string source, RegionResolution[]? baseline)
    {
        Core.Merge.MergeOutput output = doc.OutputSource.Output;
        foreach (ResolutionProposal p in result.Proposals)
        {
            if (p.RegionId < 0 || p.RegionId >= doc.Session.Regions.Count)
            {
                continue;
            }

            LineRange range = output.GetOutputRange(p.RegionId);
            IReadOnlyList<string> current = [.. output.Lines.Skip(range.Start).Take(range.Count)];
            (List<string> lines, List<HighlightKind> kinds) = BuildPreview(current, p.ReplacementLines, doc.Options);
            int conflictNo = doc.Session.Regions.Take(p.RegionId + 1).Count(r => r.IsConflict);
            string label = doc.Session.Regions[p.RegionId].IsConflict
                ? $"Conflict {conflictNo} · output line {range.Start + 1}"
                : $"Region {p.RegionId} · output line {range.Start + 1}";
            Proposals.Add(new ProposalItem(p, source, label, lines, kinds, doc, baseline?[p.RegionId] ?? doc.Session.GetResolution(p.RegionId)));
        }

        foreach (AssistantDiagnostic d in result.Diagnostics)
        {
            Diagnostics.Add($"{d.Severity}: {d.Message}");
        }

        SelectedProposal = Proposals.FirstOrDefault();
        OnPropertyChanged(nameof(HasProposals));
    }

    /// <summary>Builds a unified preview of current region output vs proposal.</summary>
    public static (List<string> Lines, List<HighlightKind> Kinds) BuildPreview(IReadOnlyList<string> current, IReadOnlyList<string> proposed, DiffOptions options)
    {
        List<string> lines = [];
        List<HighlightKind> kinds = [];
        if (current.Count == 0)
        {
            lines.Add("  (unresolved — no output yet)");
            kinds.Add(HighlightKind.Conflict);
            foreach (string l in proposed)
            {
                lines.Add("+ " + l);
                kinds.Add(HighlightKind.Inserted);
            }

            return (lines, kinds);
        }

        DiffResult diff = LineDiffer.Diff(current, proposed, options with { Whitespace = WhitespaceMode.None, IgnoreCase = false });
        int a = 0, b = 0;
        foreach (DiffHunk h in diff.Hunks)
        {
            for (; a < h.StartA; a++, b++)
            {
                lines.Add("  " + current[a]);
                kinds.Add(HighlightKind.None);
            }

            for (int i = 0; i < h.CountA; i++, a++)
            {
                lines.Add("- " + current[a]);
                kinds.Add(HighlightKind.Deleted);
            }

            for (int i = 0; i < h.CountB; i++, b++)
            {
                lines.Add("+ " + proposed[b]);
                kinds.Add(HighlightKind.Inserted);
            }
        }

        for (; a < current.Count; a++)
        {
            lines.Add("  " + current[a]);
            kinds.Add(HighlightKind.None);
        }

        if (diff.Hunks.Count == 0)
        {
            lines.Insert(0, "  (identical to the current output)");
            kinds.Insert(0, HighlightKind.Info);
        }

        return (lines, kinds);
    }

    /// <summary>Accepts a proposal: applies it to the merge (undoable).</summary>
    [RelayCommand]
    public void Accept(ProposalItem? item)
    {
        if (item is null || !item.IsPending || _document() is not MergeDocument doc)
        {
            return;
        }

        if (!ReferenceEquals(doc, item.Document) || !item.IsCurrent)
        {
            item.State = ProposalState.Stale;
            Message?.Invoke(this, $"{item.RegionLabel} changed since the proposal was made; run the assistant again.");
            CompleteOfferIfDone();
            return;
        }

        int applied = doc.Session.ApplyProposals([item.Proposal]);
        item.State = applied > 0 ? ProposalState.Accepted : ProposalState.Rejected;
        if (applied > 0)
        {
            _offerAccepted++;
            doc.SelectRegion(item.Proposal.RegionId);
            Message?.Invoke(this, $"Applied proposal for {item.RegionLabel} (Ctrl+Z to undo).");
        }

        CompleteOfferIfDone();
    }

    /// <summary>Rejects a proposal.</summary>
    [RelayCommand]
    public void Reject(ProposalItem? item)
    {
        if (item is null || !item.IsPending)
        {
            return;
        }

        item.State = ProposalState.Rejected;
        CompleteOfferIfDone();
    }

    /// <summary>Accepts all pending proposals in one undo step.</summary>
    [RelayCommand]
    public void AcceptAll()
    {
        if (_document() is not MergeDocument doc)
        {
            return;
        }

        List<ProposalItem> pending = [.. Proposals.Where(p => p.IsPending)];
        if (pending.Count == 0)
        {
            return;
        }

        List<ProposalItem> usable = [.. pending.Where(p => ReferenceEquals(p.Document, doc) && p.IsCurrent)];
        int applied = usable.Count == 0 ? 0 : doc.Session.ApplyProposals(usable.Select(p => p.Proposal));
        foreach (ProposalItem p in pending)
        {
            p.State = usable.Contains(p) ? ProposalState.Accepted : ProposalState.Stale;
        }

        _offerAccepted += applied;
        int stale = pending.Count - usable.Count;
        Message?.Invoke(this, $"Applied {applied} proposal(s) (Ctrl+Z to undo)." + (stale > 0 ? $" {stale} out of date." : string.Empty));
        CompleteOfferIfDone();
    }

    /// <summary>Removes all proposals.</summary>
    [RelayCommand]
    public void ClearProposals()
    {
        Proposals.Clear();
        Diagnostics.Clear();
        SelectedProposal = null;
        OnPropertyChanged(nameof(HasProposals));
        _offer?.TrySetResult(_offerAccepted);
        _offer = null;
    }

    private void CompleteOfferIfDone()
    {
        if (_offer is not null && Proposals.All(p => !p.IsPending))
        {
            _offer.TrySetResult(_offerAccepted);
            _offer = null;
        }
    }
}
