using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class OperandCrossReferenceView : UserControl, IProjectView
{
    private readonly MainWindow _host;
    private readonly OperandCrossReferencePicker _picker;
    private readonly ComboBox _access = new()
    {
        ItemsSource = new[] { "All references", "Reads", "Writes", "Instances" },
        SelectedIndex = 0, MinWidth = 142
    };
    private readonly ListBox _results = new() { Padding = new Thickness(0) };
    private readonly TextBlock _scope = Ui.Text("");
    private readonly TextBlock _count = Ui.Text("");
    private readonly TextBlock _empty = Ui.Text("");
    private (Guid RoutineId, OperandBinding Binding)? _selection;
    private OperandCrossReference[] _references = [];

    private LadderProject Project => _host.OnlineDraft?.Project ?? _host.Project;

    internal OperandCrossReferenceView(MainWindow host)
    {
        _host = host;
        _picker = new(() => Project, SelectOperand);
        AutomationProperties.SetName(_access, "Reference access");
        AutomationProperties.SetName(_results, "Operand references");
        _results.ItemTemplate = new FuncDataTemplate<OperandCrossReference>((reference, _) =>
            reference is null ? null : ResultRow(reference));
        _results.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Enter || _results.SelectedItem is not OperandCrossReference reference ||
                args.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
            OpenReference(reference);
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        _results.DoubleTapped += (_, args) =>
        {
            if (args.Source is not Visual source ||
                source.FindAncestorOfType<Button>(includeSelf: true) is not null ||
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.Content is not OperandCrossReference reference) return;
            OpenReference(reference);
            args.Handled = true;
        };

        var fields = Ui.Grid("*,Auto");
        fields.ColumnSpacing = 10;
        fields.Margin = new Thickness(12, 10, 12, 0);
        fields.MaxWidth = 420 + fields.ColumnSpacing + _access.MinWidth;
        fields.Place(Ui.Labeled("Operand", _picker), 0);
        fields.Place(Ui.Labeled("Access", _access), 1);

        var summary = Ui.Grid("*,Auto");
        summary.Margin = new Thickness(12, 7);
        summary.ColumnSpacing = 8;
        ShellStyle.Muted(_scope);
        ShellStyle.Muted(_count);
        summary.Place(_scope, 0);
        summary.Place(_count, 1);

        _empty.Margin = new Thickness(12, 10);
        _empty.VerticalAlignment = VerticalAlignment.Top;
        ShellStyle.Muted(_empty);
        var panel = Ui.Grid("*", "Auto,Auto,Auto,*");
        panel.Place(fields, 0);
        panel.Place(summary, 0, 1);
        panel.Place(ShellStyle.TableHeader(Columns(Ui.Text("Routine"), Ui.Text("Rung"), Ui.Text("Instruction"),
            Ui.Text("Operand"), Ui.Text("Access"))), 0, 2);
        panel.Place(_results, 0, 3);
        panel.Place(_empty, 0, 3);
        Content = panel;
        _access.SelectionChanged += (_, _) => UpdateRows();
        Refresh();
    }

    internal void SelectOperand(Guid routineId, OperandBinding binding)
    {
        _selection = (routineId, binding);
        Refresh();
    }

    public void Refresh()
    {
        var project = Project;
        if (_selection is { } selection && project.Routines.Find(routine => routine.Id == selection.RoutineId) is { } routine &&
            TagReferences.TryParseReference(project, routine, TagReferences.Display(project, routine, selection.Binding),
                out var parsed, out var resolved) && parsed is not null && parsed.TagId == selection.Binding.TagId &&
            parsed.Steps.SequenceEqual(selection.Binding.Steps))
        {
            _picker.SetSelection(routine.Id, selection.Binding);
            var scope = parsed.TagId == Catalog.SystemTag.Id ? "System" :
                routine.PrivateTags.Any(tag => tag.Id == parsed.TagId) ? $"Private · {routine.Name}" : "Global";
            _scope.Text = $"{scope} · {Catalog.TypeName(project, resolved.Type)}";
            _references = OperandCrossReferences.Find(project, selection.Binding).ToArray();
        }
        else
        {
            _selection = null;
            _picker.ClearSelection();
            _scope.Text = "";
            _references = [];
        }
        UpdateRows();
    }

    private void UpdateRows()
    {
        var chosenAccess = _access.SelectedIndex switch
        {
            1 => OperandAccess.Read,
            2 => OperandAccess.Write,
            3 => OperandAccess.Instance,
            _ => (OperandAccess?)null
        };
        var visible = chosenAccess is { } access ? _references.Where(reference => reference.Access == access).ToArray() : _references;
        _results.ItemsSource = visible;
        _empty.IsVisible = visible.Length == 0;
        _empty.Text = _selection is null ? "Select an operand to find its references." :
            _references.Length == 0 ? "This operand has no references." : "No references match this filter.";
        _count.Text = _selection is null ? "" : chosenAccess.HasValue
            ? $"{visible.Length} of {_references.Length} references" : ReferenceCounts(_references);
    }

    private static string ReferenceCounts(OperandCrossReference[] references)
    {
        var reads = references.Count(reference => reference.Access == OperandAccess.Read);
        var writes = references.Count(reference => reference.Access == OperandAccess.Write);
        var instances = references.Count(reference => reference.Access == OperandAccess.Instance);
        var text = $"{reads} read{(reads == 1 ? "" : "s")} · {writes} write{(writes == 1 ? "" : "s")}";
        return instances == 0 ? text : $"{text} · {instances} instance{(instances == 1 ? "" : "s")}";
    }

    private Control ResultRow(OperandCrossReference reference)
    {
        var rung = Ui.Button($"{reference.RungNumber:000}", () => OpenReference(reference), reference.Rung.Comment);
        rung.Classes.Add(ShellStyle.InlineActionClass);
        rung.FontFamily = LadderSurface.OperandTypeface.FontFamily;
        AutomationProperties.SetName(rung, $"Go to {reference.Routine.Name} rung {reference.RungNumber:000}, {reference.Instruction.Definition}");
        var instruction = Ui.Text(reference.Instruction.Definition);
        instruction.FontFamily = LadderSurface.OperandTypeface.FontFamily;
        ToolTip.SetTip(instruction, reference.Operand.Name);
        var operand = Ui.Text(TagReferences.Display(Project, reference.Routine, reference.Binding));
        operand.FontFamily = LadderSurface.OperandTypeface.FontFamily;
        if (Project.GlobalTags.Find(tag => tag.Id == reference.Binding.TagId)?.IoScope is { } direction)
            ShellStyle.ColorIoTagName(operand, direction);
        ToolTip.SetTip(operand, reference.IsIndex ? $"Used as an array index in {operand.Text}" : operand.Text);
        var access = Ui.Text(reference.IsIndex ? "Read (index)" : reference.Access.ToString(), reference.Access == OperandAccess.Write);
        if (reference.Match == OperandReferenceMatch.Overlap)
        {
            access.Text += " (possible)";
            ToolTip.SetTip(access, "This reference may overlap the selected operand.");
        }
        return Columns(Ui.Text(reference.Routine.Name), rung, instruction, operand, access);
    }

    private static Grid Columns(params Control[] cells)
    {
        var grid = Ui.Grid("1.15*,0.55*,0.85*,2.6*,1.15*");
        grid.ColumnSpacing = 10;
        for (var i = 0; i < cells.Length; i++) grid.Place(cells[i], i);
        return grid;
    }

    private void OpenReference(OperandCrossReference reference) =>
        _host.ShowLadderLocation(reference.Routine.Id, reference.Rung.Id, reference.Instruction.Id);
}
