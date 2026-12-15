using Avalonia.Controls;
using Avalonia.Layout;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class TypePicker
{
    private sealed record Choice(Guid Id, string Name)
    {
        public override string ToString() => Name;
    }

    public ComboBox Types { get; }
    public TextBox Length { get; }
    private readonly Choice[] _choices;

    public TypePicker(LadderProject project, TypeUse current)
    {
        _choices = Catalog.Scalars.Select(type => new Choice(type.Id, type.Name))
            .Concat(Catalog.BuiltInStructures.Where(type => ProjectRules.CanDeclare(project, new(type.Id)))
                .Select(type => new Choice(type.Id, type.Name)))
            .Concat(project.CustomTypes.Select(type => new Choice(type.Id, Catalog.TypeName(project, new(type.Id))))).ToArray();
        Types = new ComboBox { ItemsSource = _choices, SelectedItem = _choices.FirstOrDefault(choice => choice.Id == current.TypeId),
            HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 108 };
        Length = Ui.Field(current.Length?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", "Scalar");
        Length.MinWidth = 78;
    }

    public void LimitTypes(Func<Guid, bool>? include)
    {
        var current = Types.SelectedItem as Choice;
        var choices = include is null ? _choices : _choices.Where(choice => include(choice.Id)).ToArray();
        Types.ItemsSource = choices;
        Types.SelectedItem = choices.Contains(current) ? current : choices.FirstOrDefault();
    }

    public TypeUse? Read()
    {
        if (Types.SelectedItem is not Choice choice) return null;
        var text = Length.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return new(choice.Id);
        return int.TryParse(text, out var length) && length > 0 ? new(choice.Id, length) : null;
    }
}
