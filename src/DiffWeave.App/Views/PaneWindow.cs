using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using DiffWeave.App.Controls;
using DiffWeave.App.Documents;
using DiffWeave.App.Services;

namespace DiffWeave.App.Views;

/// <summary>
/// Shows one pane of a document in a window of its own: a read-only preview of an input, or an editor for the merge
/// output. The editor works on the document's live output, so its edits appear in the main window at once, share its
/// undo history and keep the unresolved placeholders in place.
/// </summary>
public sealed class PaneWindow : Window
{
    private readonly DiffDocument _document;
    private readonly PaneModel _model;
    private readonly Func<Task<bool>>? _save;
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };

    /// <summary>Creates the window; <paramref name="save"/> writes the output file and makes the text editable.</summary>
    public PaneWindow(DiffDocument document, PaneModel model, AppSettings settings, Func<Task<bool>>? save = null)
    {
        Embedding.DiffWeaveHost.PrepareWindow(this, settings.Palette);
        _document = document;
        _model = model;
        _save = save;
        Title = $"{(save is null ? "Preview" : "Edit")} {model.Badge}: {model.Title}";
        Width = 900;
        Height = 700;
        MinWidth = 360;
        MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Pane = new EditorPane();
        Pane.OpenButton.IsVisible = Pane.PreviewButton.IsVisible = Pane.EditButton.IsVisible = false;
        DiffDocumentView.ApplySettings(Pane.View, settings);
        Pane.View.Source = model.Source;
        Pane.View.IsReadOnly = save is null;
        Pane.View.GutterLabelColumns = model.GutterLabelColumns;
        if (model.DiffDecorations is not null)
        {
            Pane.View.DecorationSources.Add(model.DiffDecorations);
        }

        Pane.View.DecorationSources.Add(model.PluginDecorations);

        SaveButton = new Button { Content = "Save", Classes = { "accent" }, IsVisible = save is not null };
        AutomationProperties.SetName(SaveButton, "Save merge result");
        SaveButton.Click += async (_, _) => await SaveAsync();
        Button close = new() { Content = "Close" };
        close.Click += (_, _) => Close();
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8, Children = { SaveButton, close } };
        DockPanel.SetDock(buttons, Dock.Right);
        DockPanel bar = new() { Margin = new Thickness(8), Children = { buttons, _status } };
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { bar, Pane } };

        document.MappingChanged += OnDocumentChanged;
        document.StateChanged += OnDocumentChanged;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);
        Opened += (_, _) => Dispatcher.UIThread.Post(() => Pane.View.Focus());
        Refresh();
    }

    /// <summary>The pane showing the text.</summary>
    public EditorPane Pane { get; }

    /// <summary>The save button (hidden in a preview).</summary>
    public Button SaveButton { get; }

    /// <summary>The document shown.</summary>
    public DiffDocument Document => _document;

    /// <summary>The pane model shown.</summary>
    public PaneModel Model => _model;

    /// <summary>Writes the merge result.</summary>
    public async Task SaveAsync()
    {
        if (_save is not null)
        {
            await _save();
            Refresh();
        }
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        // The document outlives this window: do not leave handlers behind.
        _document.MappingChanged -= OnDocumentChanged;
        _document.StateChanged -= OnDocumentChanged;
        Pane.View.Source = null;
        while (Pane.View.DecorationSources.Count > 0)
        {
            Pane.View.DecorationSources.RemoveAt(0);
        }

        base.OnClosed(e);
    }

    private void OnDocumentChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        Pane.View.SetPhantomRows(_model.PhantomRows);
        Pane.SetHeader(_model.Badge, _model.BadgeResourceKey, _model.Title, _model.Path, _model.Info);
        Pane.View.InvalidateVisual();
        _status.Text = _save is null || _document is not MergeDocument m ? "Read-only"
            : $"{(m.IsDirty ? "Not saved" : "Saved")} · {m.UnresolvedCount} unresolved";
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape || (e.Key == Key.W && e.KeyModifiers == KeyModifiers.Control))
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            _ = SaveAsync();
        }
    }
}
