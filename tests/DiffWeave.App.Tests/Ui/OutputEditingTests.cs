using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using DiffWeave.App.Documents;
using DiffWeave.App.Editor;
using DiffWeave.App.Views;
using DiffWeave.Core.Merge;
using DiffWeave.Extensibility;

namespace DiffWeave.App.Tests.Ui;

/// <summary>Toggling choices, origin labels, the preview and edit windows and the resizable assistants panel.</summary>
public class OutputEditingTests
{
    private static async Task<(UiHarness Harness, MergeDocument Doc)> OpenAsync()
    {
        UiHarness h = new();
        (string b, string l, string r) = AssistantsPanelTests.WriteWhitespaceConflict(h.Directory);
        MergeDocument? doc = await h.ViewModel.OpenMergeAsync([b, l, r], null, Path.Combine(h.Directory, "out.txt"));
        h.Window.Pump();
        return (h, doc!);
    }

    private static string[] Labels(MergeDocument doc) => [.. Enumerable.Range(0, doc.OutputSource.LineCount).Select(doc.OutputLineLabel)];

    [AvaloniaTest]
    public async Task Pressing_the_same_choice_again_restores_the_conflict()
    {
        (UiHarness h, MergeDocument doc) = await OpenAsync();
        using UiHarness owned = h;
        doc.GoToNextUnresolvedConflict();
        int region = doc.CurrentRegion;
        DiffDocumentView view = h.ViewModel.SelectedTab!.DiffView!;
        view.OutputPane!.View.Focus();
        foreach ((PhysicalKey key, ResolutionChoice expected) in new[]
        {
            (PhysicalKey.Digit1, ResolutionChoice.Base), (PhysicalKey.Digit1, ResolutionChoice.Unresolved),
            (PhysicalKey.Digit2, ResolutionChoice.Left), (PhysicalKey.Digit3, ResolutionChoice.Right),
            (PhysicalKey.Digit3, ResolutionChoice.Unresolved), (PhysicalKey.Digit1, ResolutionChoice.Base),
        })
        {
            h.Window.KeyPressQwerty(key, RawInputModifiers.Control);
            h.Window.KeyReleaseQwerty(key, RawInputModifiers.Control);
            h.Window.Pump();
            doc.CurrentRegion.Should().Be(region);
            doc.Session.GetResolution(region).Choice.Should().Be(expected);
        }

        h.ViewModel.UndoCommand.Execute(null);
        doc.Session.GetResolution(region).Choice.Should().Be(ResolutionChoice.Unresolved);
    }

    [AvaloniaTest]
    public async Task Output_lines_show_where_they_come_from()
    {
        (UiHarness h, MergeDocument doc) = await OpenAsync();
        using UiHarness owned = h;
        int first = doc.Session.FindNextUnresolvedConflict(-1), second = doc.Session.FindNextUnresolvedConflict(first);
        doc.Session.Resolve(first, ResolutionChoice.LeftThenRight);
        doc.Session.ApplyProposals([new ResolutionProposal(second, ["value = 5"], "why", 1)]);
        Labels(doc).Should().Equal("", "B+C", "B+C", "", "", "ai:m", "");

        doc.OutputSource.Replace(new TextRange(new TextPos(5, 0), new TextPos(5, 0)), "x");
        doc.OutputSource.Replace(new TextRange(new TextPos(4, 0), new TextPos(4, 0)), "x");
        Labels(doc).Should().Equal(["", "B+C", "B+C", "", "m", "m", ""], "a hand edit replaces ai:m, and only edited unchanged lines are labelled");
        doc.Session.Undo();
        doc.Session.Undo();
        Labels(doc)[5].Should().Be("ai:m");

        DecorationSink sink = new();
        doc.OutputPaneModel.DiffDecorations!.GetDecorations(0, 6, sink);
        sink.Labels.Select(l => (l.Line, l.Text)).Should().Equal((1, "B+C"), (2, "B+C"), (5, "ai:m"));
        h.Window.Pump();
        h.Window.SaveScreenshot("output-labels");
    }

    [AvaloniaTest]
    public async Task Edit_window_changes_the_live_output_and_saves()
    {
        (UiHarness h, MergeDocument doc) = await OpenAsync();
        using UiHarness owned = h;
        DiffDocumentView view = h.ViewModel.SelectedTab!.DiffView!;
        view.OutputPane!.EditButton.IsVisible.Should().BeTrue();
        view.OutputPane.PreviewButton.IsVisible.Should().BeFalse();
        view.OutputPane.EditButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PaneWindow w = h.Window.PaneWindows.Should().ContainSingle().Subject;
        view.OutputPane.EditButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        h.Window.PaneWindows.Should().ContainSingle("the open window is reused");
        w.Pump();
        w.Pane.View.CanEdit.Should().BeTrue();
        w.Pane.View.PhantomRowCount.Should().Be(2);

        w.Pane.View.Focus();
        w.Pane.View.SetCaret(new TextPos(0, 0));
        w.KeyTextInput("my ");
        doc.OutputSource.GetLine(0).Should().Be("my header");
        Labels(doc)[0].Should().Be("m");
        doc.UnresolvedCount.Should().Be(2, "editing elsewhere does not resolve conflicts");
        w.SaveScreenshot("output-edit-window");

        doc.ResolveAll(ResolutionChoice.Left);
        w.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
        w.Pump();
        File.ReadAllText(doc.OutputPath!).Should().StartWith("my header\n");
        doc.IsDirty.Should().BeFalse();

        await h.ViewModel.CloseTabAsync(null);
        h.Window.PaneWindows.Should().BeEmpty("the window closes with its tab");
    }

    [AvaloniaTest]
    public async Task Input_panes_open_a_read_only_preview()
    {
        (UiHarness h, MergeDocument doc) = await OpenAsync();
        using UiHarness owned = h;
        DiffDocumentView view = h.ViewModel.SelectedTab!.DiffView!;
        for (int i = 0; i < 3; i++)
        {
            view.GetPane(i)!.PreviewButton.IsVisible.Should().BeTrue();
            view.GetPane(i)!.PreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        h.Window.PaneWindows.Should().HaveCount(3);
        PaneWindow w = h.Window.PaneWindows[2];
        w.Pane.View.CanEdit.Should().BeFalse();
        w.SaveButton.IsVisible.Should().BeFalse();
        w.Pane.View.LineCount.Should().Be(doc.Inputs[2].Lines.Count);
        w.Close();
        h.Window.PaneWindows.Should().HaveCount(2);
    }

    [AvaloniaTest]
    public async Task Assistants_panel_follows_the_splitter_and_remembers_its_width()
    {
        (UiHarness h, _) = await OpenAsync();
        using UiHarness owned = h;
        h.ViewModel.IsAssistantsPanelVisible = true;
        h.Window.Pump();
        AssistantsPanel panel = h.Window.FindControl<AssistantsPanel>("AssistantsPanelView")!;
        GridSplitter splitter = h.Window.FindControl<GridSplitter>("AssistantsSplitter")!;
        panel.Bounds.Width.Should().BeApproximately(340, 1);
        Point p = splitter.TranslatePoint(new Point(3, 200), h.Window)!.Value;
        h.Window.MouseDown(p, MouseButton.Left);
        h.Window.MouseMove(p - new Point(160, 0));
        h.Window.MouseUp(p - new Point(160, 0), MouseButton.Left);
        h.Window.Pump();
        panel.Bounds.Width.Should().BeApproximately(500, 2);

        h.ViewModel.IsAssistantsPanelVisible = false;
        h.Window.Pump();
        h.Window.FindControl<TabControl>("Tabs")!.Bounds.Width.Should().BeGreaterThan(1200);
        h.ViewModel.IsAssistantsPanelVisible = true;
        h.Window.Pump();
        panel.Bounds.Width.Should().BeApproximately(500, 2);
    }
}
