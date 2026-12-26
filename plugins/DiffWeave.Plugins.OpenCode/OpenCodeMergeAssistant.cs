using System.Globalization;
using DiffWeave.Extensibility;

namespace DiffWeave.Plugins.OpenCode;

/// <summary>Asks a model for each targeted region, one request per region, and turns the answers into proposals.</summary>
internal sealed class OpenCodeMergeAssistant(ModelProvider provider, ISettingsStore settings, IOpenCodeGateway gateway) : IExternalMergeAssistant, IModelMergeAssistant
{
    private static readonly TimeSpan s_startupAllowance = TimeSpan.FromSeconds(60);

    public string Id => "diffweave.opencode." + provider.Id;

    public string DisplayName => provider.DisplayName;

    public string? Description => provider.Description;

    public MergeAssistantCapabilities Capabilities => MergeAssistantCapabilities.ProposeResolutions
        | MergeAssistantCapabilities.ExplainConflicts | MergeAssistantCapabilities.UsesNetwork;

    public string? Model
    {
        get => settings.Get(provider.ModelSetting, string.Empty) is { Length: > 0 } model ? model : provider.DefaultModel;
        set
        {
            if (string.IsNullOrEmpty(value))
            {
                settings.Remove(provider.ModelSetting);
            }
            else
            {
                settings.Set(provider.ModelSetting, value);
            }
        }
    }

    public string? AutomaticModelLabel => provider.DefaultModel is null ? "Automatic (first local model)" : null;

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken)
    {
        await using IOpenCodeConnection connection = await gateway.ConnectAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string>[] lists = await Task.WhenAll(provider.Sources.Select(async source =>
        {
            IReadOnlyList<string> models = await connection.ListModelsAsync(source.ProviderId, cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<string>)[.. models.Select(m => source.Prefix + m).Order(StringComparer.OrdinalIgnoreCase)];
        })).ConfigureAwait(false);
        return [.. lists.SelectMany(l => l)];
    }

    private int ContextLines => Math.Clamp(settings.Get("contextLines", 30), 0, 500);

    private int MaxPromptCharacters => Math.Max(1000, settings.Get("maxPromptCharacters", 60_000));

    private TimeSpan RequestTimeout => TimeSpan.FromSeconds(Math.Clamp(settings.Get("timeoutSeconds", 180), 5, 3600));

    public AssistantDisclosure Describe(MergeAssistantRequest request)
    {
        int count = Targets(request).Count;
        if (request.IsWholeFile())
        {
            return new AssistantDisclosure(
                provider.DescribeDestination(Model),
                $"Sent now: the whole merged text of {ConflictPrompt.FileName(request.Snapshot)}, the base, left and right text of all {count} changes, the file name, and your instruction.");
        }

        return new AssistantDisclosure(
            provider.DescribeDestination(Model),
            string.Create(CultureInfo.InvariantCulture, $"Sent now: {count} conflict{(count == 1 ? string.Empty : "s")} from {ConflictPrompt.FileName(request.Snapshot)} (base, left and right text), up to {ContextLines} lines of merged text before and after each, the file name, and your instruction."));
    }

    public TimeSpan GetTimeout(MergeAssistantRequest request) => s_startupAllowance + (RequestTimeout * (request.IsWholeFile() ? 2 : Math.Max(1, Targets(request).Count)));

    public async Task<MergeAssistantResult> RunAsync(MergeAssistantRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyList<MergeRegionDescriptor> targets = Targets(request);
        List<ResolutionProposal> proposals = [];
        List<AssistantDiagnostic> diagnostics = [];
        if (targets.Count == 0)
        {
            return new MergeAssistantResult { Diagnostics = [new AssistantDiagnostic(MessageSeverity.Information, "No conflicts to resolve.")] };
        }

        await using IOpenCodeConnection connection = await gateway.ConnectAsync(cancellationToken).ConfigureAwait(false);
        (string providerId, string model) = await SelectModelAsync(connection, cancellationToken).ConfigureAwait(false);
        diagnostics.Add(new AssistantDiagnostic(MessageSeverity.Information, $"Model: {providerId}/{model}"));
        if (request.IsWholeFile())
        {
            await RunFileAsync(connection, providerId, model, request, targets, proposals, diagnostics, cancellationToken).ConfigureAwait(false);
            return new MergeAssistantResult { Proposals = proposals, Diagnostics = diagnostics };
        }

        foreach (MergeRegionDescriptor region in targets)
        {
            string where = Where(region);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                string tag = ConflictPrompt.NewTag();
                string prompt = ConflictPrompt.Build(request.Snapshot, region, request.UserInstruction, ContextLines, tag);
                if (prompt.Length > MaxPromptCharacters)
                {
                    throw new AssistantException($"too large to send ({prompt.Length} characters, limit {MaxPromptCharacters}).");
                }

                string text = await connection.GenerateAsync(providerId, model, prompt, timeout.Token).ConfigureAwait(false);
                AddAnswer(request.Snapshot, region, text, tag, proposals, diagnostics);
            }
            catch (AssistantException ex)
            {
                diagnostics.Add(new AssistantDiagnostic(MessageSeverity.Warning, $"{where}: {ex.Message}", region.Id));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                diagnostics.Add(new AssistantDiagnostic(MessageSeverity.Warning, $"{where}: no answer within {RequestTimeout.TotalSeconds:0} seconds.", region.Id));
            }
        }

        return new MergeAssistantResult { Proposals = proposals, Diagnostics = diagnostics };
    }

    /// <summary>One request for the whole merge, so that the answers fit together.</summary>
    private async Task RunFileAsync(IOpenCodeConnection connection, string providerId, string model, MergeAssistantRequest request,
        IReadOnlyList<MergeRegionDescriptor> targets, List<ResolutionProposal> proposals, List<AssistantDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        MergeSnapshot s = request.Snapshot;
        string tag = ConflictPrompt.NewTag();
        string prompt = ConflictPrompt.BuildFile(s, request.UserInstruction, tag);
        if (prompt.Length > MaxPromptCharacters)
        {
            throw new AssistantException($"The file is too large to send as a whole ({prompt.Length} characters, limit {MaxPromptCharacters}). Run on the unresolved conflicts instead.");
        }

        string text = await connection.GenerateAsync(providerId, model, prompt, cancellationToken).ConfigureAwait(false);
        Dictionary<int, string> blocks = ConflictPrompt.SplitFileAnswer(text, tag);
        foreach (MergeRegionDescriptor region in targets)
        {
            if (!blocks.TryGetValue(region.Id, out string? block))
            {
                if (!region.IsResolved)
                {
                    diagnostics.Add(new AssistantDiagnostic(MessageSeverity.Warning, $"{Where(region)}: the model gave no answer.", region.Id));
                }

                continue;
            }

            try
            {
                AddAnswer(s, region, block, tag + "-lines", proposals, diagnostics);
            }
            catch (AssistantException ex)
            {
                diagnostics.Add(new AssistantDiagnostic(MessageSeverity.Warning, $"{Where(region)}: {ex.Message}", region.Id));
            }
        }
    }

    private static string Where(MergeRegionDescriptor region) => string.Create(CultureInfo.InvariantCulture,
        $"{(region.Kind == MergeRegionKind.Conflict ? "Conflict" : "Change")} at left line {region.Left.Start + 1}");

    private static void AddAnswer(MergeSnapshot s, MergeRegionDescriptor region, string text, string tag, List<ResolutionProposal> proposals, List<AssistantDiagnostic> diagnostics)
    {
        IReadOnlyList<string> left = ConflictPrompt.Slice(s.LeftLines, region.Left.Start, region.Left.Count);
        IReadOnlyList<string> right = ConflictPrompt.Slice(s.RightLines, region.Right.Start, region.Right.Count);
        ConflictAnswer answer = ConflictPrompt.Parse(text, tag, left.Concat(right).Any(l => l.StartsWith("```", StringComparison.Ordinal)));
        if (answer.Lines is null)
        {
            diagnostics.Add(new AssistantDiagnostic(MessageSeverity.Information, $"{Where(region)} needs your decision: {answer.Rationale}", region.Id));
            return;
        }

        if (region.IsResolved && answer.Lines.SequenceEqual(ConflictPrompt.Slice(s.OutputLines, region.Output.Start, region.Output.Count), StringComparer.Ordinal))
        {
            return;
        }

        proposals.Add(new ResolutionProposal(region.Id, answer.Lines, answer.Rationale, answer.Confidence));
        if (RepeatsContext(s, region, answer.Lines, left, right))
        {
            diagnostics.Add(new AssistantDiagnostic(MessageSeverity.Warning, $"{Where(region)}: the proposal seems to repeat a neighbouring line; check for duplicates.", region.Id));
        }
    }

    private static IReadOnlyList<MergeRegionDescriptor> Targets(MergeAssistantRequest request) => request.TargetRegionIds.Count > 0
        ? [.. request.Snapshot.Regions.Where(r => request.TargetRegionIds.Contains(r.Id) && r.Kind != MergeRegionKind.Stable)]
        : [.. request.Snapshot.Regions.Where(r => r.Kind == MergeRegionKind.Conflict && !r.IsResolved)];

    private async Task<(string ProviderId, string Model)> SelectModelAsync(IOpenCodeConnection connection, CancellationToken cancellationToken)
    {
        (string providerId, string? wanted) = provider.Resolve(Model);
        IReadOnlyList<string> models = await connection.ListModelsAsync(providerId, cancellationToken).ConfigureAwait(false);
        if (models.Count == 0)
        {
            throw new AssistantException(provider == ModelProvider.Ollama
                ? providerId != provider.ProviderId ? "Ollama Cloud is not connected in OpenCode. Run \"opencode\" and use /connect." : "OpenCode found no Ollama models. Start Ollama and pull a model."
                : "Claude is not connected in OpenCode. Run \"opencode\" and use /connect.");
        }

        if (wanted is not null)
        {
            return models.Contains(wanted, StringComparer.Ordinal)
                ? (providerId, wanted)
                : throw new AssistantException($"Model \"{wanted}\" is not available. Set \"{provider.ModelSetting}\" to one of: {string.Join(", ", models)}.");
        }

        // The consent text promised a local model.
        string local = models.FirstOrDefault(m => !ModelProvider.IsOllamaCloudModel(m))
            ?? throw new AssistantException($"No local Ollama model is installed. Pull one, or set \"{provider.ModelSetting}\" to use a cloud model.");
        return (providerId, local);
    }

    /// <summary>Models tend to echo the line before or after the conflict, which would duplicate it in the output.</summary>
    private static bool RepeatsContext(MergeSnapshot s, MergeRegionDescriptor region, IReadOnlyList<string> lines, IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (lines.Count == 0)
        {
            return false;
        }

        string? before = region.Output.Start > 0 ? s.OutputLines[region.Output.Start - 1] : null;
        string? after = region.Output.End < s.OutputLines.Count ? s.OutputLines[region.Output.End] : null;
        return Echo(before, lines[0]) || Echo(after, lines[^1]);

        bool Echo(string? context, string line) => context is not null && context.Any(char.IsLetterOrDigit) && line == context
            && !left.Contains(line, StringComparer.Ordinal) && !right.Contains(line, StringComparer.Ordinal);
    }
}
