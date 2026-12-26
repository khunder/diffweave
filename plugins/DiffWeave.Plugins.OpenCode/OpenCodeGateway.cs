using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DiffWeave.Extensibility;
using OpenCode.Sdk;
using OpenCode.Sdk.Models;

namespace DiffWeave.Plugins.OpenCode;

/// <summary>Opens connections to OpenCode (replaceable in tests).</summary>
internal interface IOpenCodeGateway
{
    Task<IOpenCodeConnection> ConnectAsync(CancellationToken cancellationToken);
}

/// <summary>A connection to OpenCode.</summary>
internal interface IOpenCodeConnection : IAsyncDisposable
{
    /// <summary>The model ids of a provider.</summary>
    Task<IReadOnlyList<string>> ListModelsAsync(string providerId, CancellationToken cancellationToken);

    /// <summary>One stateless generation: no session, agent or tools.</summary>
    Task<string> GenerateAsync(string providerId, string model, string prompt, CancellationToken cancellationToken);
}

/// <summary>A failure with a message meant for the user.</summary>
internal sealed class AssistantException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Runs a private <c>opencode serve</c> for the lifetime of a connection. It works in an empty folder, so neither the
/// repository's files nor its OpenCode configuration are visible to it.
/// </summary>
internal sealed class OpenCodeGateway(ISettingsStore settings) : IOpenCodeGateway
{
    public async Task<IOpenCodeConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("diffweave-opencode-");
        try
        {
            OpenCodeServerOptions options = new() { WorkingDirectory = folder.FullName, ReadinessTimeout = TimeSpan.FromSeconds(30) };
            string command = settings.Get("command", string.Empty);
            if (command.Length > 0)
            {
                options.Command = [command, "serve"];
            }

            OpenCodeServer server = await OpenCodeServer.StartAsync(options, cancellationToken).ConfigureAwait(false);
            return new Connection(server, folder);
        }
        catch (Exception ex)
        {
            Delete(folder);
            if (ex is OpenCodeServerException)
            {
                throw new AssistantException($"Could not start OpenCode. Install it with \"npm install -g @opencode/cli\". ({ex.Message})", ex);
            }

            throw;
        }
    }

    private static void Delete(DirectoryInfo folder)
    {
        try
        {
            folder.Delete(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty temporary folder left behind is harmless.
        }
    }

    private sealed class Connection(OpenCodeServer server, DirectoryInfo folder) : IOpenCodeConnection
    {
        private readonly OpenCodeClient _client = server.CreateClient();
        private bool _olderRoute;

        public async Task<IReadOnlyList<string>> ListModelsAsync(string providerId, CancellationToken cancellationToken)
        {
            // Providers are discovered while the server is already answering: retry for a few seconds.
            for (int attempt = 0; ; attempt++)
            {
                var catalog = await _client.LanguageModels.ListModelsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                string[] ids = [.. catalog.Models.Where(m => m.ProviderId == providerId).Select(m => m.Id)];
                if (ids.Length > 0 || attempt == 20)
                {
                    return ids;
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task<string> GenerateAsync(string providerId, string model, string prompt, CancellationToken cancellationToken)
        {
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (_olderRoute)
                        {
                            return await GenerateOlderAsync(providerId, model, prompt, cancellationToken).ConfigureAwait(false);
                        }

                        var response = await _client.Experimental.GenerateTextAsync(
                            new ExperimentalGenerateTextRequest { Prompt = prompt, Model = new ModelRef { ProviderId = providerId, Id = model } },
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        return response.GenerateText.Text;
                    }
                    catch (OpenCodeApiException ex) when (!_olderRoute && (int)ex.Status == 404 && string.IsNullOrEmpty(ex.RawBody))
                    {
                        _olderRoute = true;
                    }
                    catch (OpenCodeApiException ex) when (attempt < 20 && IsStarting((int)ex.Status, ex.RawBody))
                    {
                        // Just after startup a model can already be listed while generation does not know it yet.
                        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OpenCodeApiException ex)
            {
                throw new AssistantException($"{providerId}/{model}: {ErrorMessage(ex.RawBody) ?? ex.Message}", ex);
            }
        }

        /// <summary>OpenCode 2.0 serves the same operation under another path, which the SDK does not know.</summary>
        private async Task<string> GenerateOlderAsync(string providerId, string model, string prompt, CancellationToken cancellationToken)
        {
            using HttpClient http = new() { BaseAddress = server.Endpoint, Timeout = Timeout.InfiniteTimeSpan };
            string credentials = $"{server.Username ?? "opencode"}:{server.Password}";
            http.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
            for (int attempt = 0; ; attempt++)
            {
                using HttpResponseMessage response = await http.PostAsJsonAsync("/api/experimental/generate",
                    new { prompt, model = new { providerID = providerId, id = model } }, cancellationToken).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    using JsonDocument json = JsonDocument.Parse(body);
                    return json.RootElement.GetProperty("data").GetProperty("text").GetString() ?? string.Empty;
                }

                if (response.StatusCode == HttpStatusCode.NotFound && body.Length == 0)
                {
                    throw new AssistantException("This OpenCode version is not supported. Update it with \"npm install -g @opencode/cli@latest\".");
                }

                if (!IsStarting((int)response.StatusCode, body) || attempt == 20)
                {
                    throw new AssistantException($"{providerId}/{model}: {ErrorMessage(body) ?? $"OpenCode returned status {(int)response.StatusCode}."}");
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
            Delete(folder);
        }

        /// <summary>Whether a failure can be the server still loading its providers (2.0 answers 400 "Model unavailable").</summary>
        private static bool IsStarting(int status, string? body) => status is 404 or 503
            || (status == 400 && ErrorMessage(body)?.StartsWith("Model unavailable", StringComparison.Ordinal) == true);

        private static string? ErrorMessage(string? body)
        {
            try
            {
                using var json = JsonDocument.Parse(body ?? string.Empty);
                if (json.RootElement.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text)
                {
                    return text;
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // Not a JSON object: fall back to the status.
            }

            return null;
        }
    }
}
