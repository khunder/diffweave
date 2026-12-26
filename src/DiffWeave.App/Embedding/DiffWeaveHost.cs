using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using DiffWeave.App.Cli;
using DiffWeave.App.Services;
using DiffWeave.App.Views;

namespace DiffWeave.App.Embedding;

/// <summary>
/// Entry point for applications that load <c>diffweave.dll</c> as a library and show DiffWeave windows inside their own
/// Avalonia application (same Avalonia version, Fluent theme). The host needs no compile-time reference: the members
/// are meant to be found by reflection.
/// </summary>
public static class DiffWeaveHost
{
    private static readonly Uri s_baseUri = new("avares://diffweave/");
    private static Application? s_resourcesOwner;
    private static ResourceInclude? s_colorBlind;

    /// <summary>The version of the embedding contract; raised on breaking changes of this class.</summary>
    public static int HostApiVersion => 1;

    /// <summary>The DiffWeave version text ("diffweave x.y.z").</summary>
    public static string Version => CommandLineParser.VersionText;

    /// <summary>True when DiffWeave runs inside another Avalonia application.</summary>
    public static bool IsEmbedded => Application.Current is not (null or App);

    /// <summary>
    /// Runs DiffWeave with the arguments of its command line (see <see cref="CommandLineParser.Usage"/>) inside the
    /// current Avalonia application: opens a window, or merges without one for <c>--auto</c> when nothing is left
    /// unresolved. Must be called on the UI thread.
    /// </summary>
    /// <returns>
    /// A task that completes when the window is closed, with the exit code the executable would return
    /// (see <see cref="ExitCodes"/>).
    /// </returns>
    /// <exception cref="ArgumentException">The arguments are not a valid DiffWeave command line.</exception>
    public static Task<int> RunAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        Dispatcher.UIThread.VerifyAccess();
        ParseResult parsed = CommandLineParser.Parse(args);
        if (!parsed.Success)
        {
            throw new ArgumentException(parsed.Error, nameof(args));
        }

        CommandLineOptions options = parsed.Options!;
        if (options.ShowHelp || options.ShowVersion)
        {
            return Task.FromResult(ExitCodes.Success);
        }

        using StringWriter errors = new();
        if (NonInteractive.TryRun(options, errors) is { } code)
        {
            return Task.FromResult(code);
        }

        TaskCompletionSource<int> closed = new();
        MainWindow window = MainWindow.CreateForStartup(options);
        window.Closed += (_, _) => closed.TrySetResult(window.ViewModel.ExitCode);
        window.Show();
        return closed.Task;
    }

    /// <summary>
    /// Gives an embedded window what <c>App.axaml</c> provides in the stand-alone application: the palette (merged into
    /// the host application's resources; every key starts with "DW.") and the styles (added to the window only, so the
    /// host's own windows are not restyled). The theme variant is the host's.
    /// </summary>
    internal static void PrepareWindow(Window window, PaletteMode palette)
    {
        if (Application.Current is not { } app || app is App)
        {
            return;
        }

        if (!ReferenceEquals(s_resourcesOwner, app))
        {
            s_resourcesOwner = app;
            s_colorBlind = null;
            app.Resources.MergedDictionaries.Add(new ResourceInclude(s_baseUri) { Source = new Uri("avares://diffweave/Themes/Palette.Standard.axaml") });
        }

        if (palette == PaletteMode.ColorBlind && s_colorBlind is null)
        {
            s_colorBlind = new ResourceInclude(s_baseUri) { Source = new Uri("avares://diffweave/Themes/Palette.ColorBlind.axaml") };
            app.Resources.MergedDictionaries.Add(s_colorBlind);
        }
        else if (palette != PaletteMode.ColorBlind && s_colorBlind is not null)
        {
            app.Resources.MergedDictionaries.Remove(s_colorBlind);
            s_colorBlind = null;
        }

        if (!window.Styles.OfType<StyleInclude>().Any())
        {
            window.Styles.Add(new StyleInclude(s_baseUri) { Source = new Uri("avares://diffweave/Themes/Styles.axaml") });
        }
    }
}
