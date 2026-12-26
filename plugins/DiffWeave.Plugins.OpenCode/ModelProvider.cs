namespace DiffWeave.Plugins.OpenCode;

/// <summary>A model provider offered as an assistant.</summary>
/// <param name="Id">Suffix of the assistant id.</param>
/// <param name="ProviderId">The provider id in OpenCode.</param>
/// <param name="DisplayName">Assistant name.</param>
/// <param name="Description">Assistant description.</param>
/// <param name="ModelSetting">Settings key of the model.</param>
/// <param name="DefaultModel">Model used without a setting; null picks the first installed local model.</param>
internal sealed record ModelProvider(string Id, string ProviderId, string DisplayName, string Description, string ModelSetting, string? DefaultModel)
{
    public static ModelProvider Ollama { get; } = new("ollama", "ollama", "Ollama (OpenCode)",
        "Resolves conflicts with a model served by Ollama.", "ollamaModel", null);

    public static ModelProvider Claude { get; } = new("claude", "anthropic", "Claude (OpenCode)",
        "Resolves conflicts with a Claude model, using the Anthropic account connected in OpenCode.", "claudeModel", "claude-sonnet-5-6");

    private const string OllamaCloudProvider = "ollama-cloud";

    /// <summary>The OpenCode providers whose models are offered, with the prefix of their names in the settings.</summary>
    public IReadOnlyList<(string ProviderId, string Prefix)> Sources
        => this == Ollama ? [(ProviderId, string.Empty), (OllamaCloudProvider, OllamaCloudProvider + "/")] : [(ProviderId, string.Empty)];

    /// <summary>
    /// The OpenCode provider and model for a configured model. "ollama-cloud/NAME" selects the Ollama Cloud account
    /// connected in OpenCode instead of the Ollama server.
    /// </summary>
    public (string ProviderId, string? Model) Resolve(string? configured)
        => this == Ollama && configured?.StartsWith(OllamaCloudProvider + "/", StringComparison.Ordinal) == true
            ? (OllamaCloudProvider, configured[(OllamaCloudProvider.Length + 1)..])
            : (ProviderId, configured);

    /// <summary>Ollama lists models that run on its servers next to local ones; their tag ends in "cloud".</summary>
    public static bool IsOllamaCloudModel(string model) => model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase)
        || model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);

    public string DescribeDestination(string? model)
    {
        if (this != Ollama)
        {
            return $"Anthropic, model {model}";
        }

        return model switch
        {
            null => "Ollama, first installed local model (at the address configured in OpenCode, by default this computer)",
            _ when IsOllamaCloudModel(model) || Resolve(model).ProviderId == OllamaCloudProvider => $"Ollama's cloud service, model {model}",
            _ => $"Ollama, model {model} (at the address configured in OpenCode, by default this computer)",
        };
    }
}
