using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class TagsView
{
    private sealed record TagNamespace(string Label, IoDirection? Direction)
    {
        public override string ToString() => Label;
    }

    private static readonly TagNamespace[] Namespaces =
        [new("Internal", null), new("Input", IoDirection.Input), new("Output", IoDirection.Output)];

    private sealed record TagEdit(Tag? Tag, IoBinding? LogicalMapping = null);

    private async Task AddTagAsync()
    {
        var connection = _host.Controller;
        if (connection is null ? _host.OnlineEditingLocked : !_host.CanCreateOnlineTag) return;

        var project = _host.Project;
        var revision = project.Revision;
        var tags = Tags;
        var draft = new Tag
        {
            Name = Ui.UniqueName("Tag", tags.Where(tag => tag.IoScope is null).Select(tag => tag.Name)),
            Type = new(Catalog.Bool)
        };
        var result = await ShowTagDialogAsync(_host, project, tags, draft, creating: true, online: connection is not null);
        if (result?.Tag is not { } tag || !ReferenceEquals(project, _host.Project) || project.Revision != revision ||
            connection != _host.Controller) return;

        if (connection is null)
        {
            _host.Edit(() =>
            {
                tags.Add(tag);
                _selected = tag.Id.ToString("N");
            }, $"Added {TagReferences.DisplayName(tag)}");
            return;
        }

        var previous = _selected;
        _selected = tag.Id.ToString("N");
        if (!await _host.CreateOnlineTagAsync(Global ? null : _page.RoutineId, tag))
        {
            _selected = previous;
            if (Global || _host.Project.Routines.Any(routine => routine.Id == _page.RoutineId)) Refresh();
        }
    }

    internal static async Task EditTagAsync(MainWindow host, List<Tag> tags, Tag tag, Action? onDeleted = null)
    {
        if (host.OnlineEditingLocked || !tags.Contains(tag)) return;
        var project = host.Project;
        var revision = project.Revision;
        var result = await ShowTagDialogAsync(host, project, tags, tag, creating: false, online: false);
        if (result is null || host.OnlineEditingLocked || !ReferenceEquals(project, host.Project) ||
            project.Revision != revision) return;

        if (result.Tag is not { } updated)
        {
            DeleteTag(host, tags, tag, onDeleted);
            return;
        }

        host.Edit(() =>
        {
            tag.Name = updated.Name;
            tag.Description = updated.Description;
            tag.IoScope = updated.IoScope;
            if (tag.Type != updated.Type) tag.Value = new();
            tag.Type = updated.Type;
            if (!tag.Type.IsArray && Catalog.Scalar(tag.Type.TypeId) is not null) tag.Value.Scalar = updated.Value.Scalar;
            project.IoBindings.RemoveAll(binding => binding.GlobalTagId == tag.Id &&
                binding is { Pin: null, Function: { } function } && !IoConfiguration.MatchesTag(function, tag));
            var index = project.IoBindings.FindIndex(binding => binding.GlobalTagId == tag.Id && binding.Function is null);
            if (index >= 0)
            {
                if (result.LogicalMapping is { } logical) project.IoBindings[index] = logical;
                else project.IoBindings.RemoveAt(index);
            }
        }, $"Updated {TagReferences.DisplayName(updated)}");
    }

    private static void DeleteTag(MainWindow host, List<Tag> tags, Tag tag, Action? onDeleted)
    {
        host.Edit(() =>
        {
            tags.Remove(tag);
            host.Project.IoBindings.RemoveAll(binding => binding.GlobalTagId == tag.Id);
            onDeleted?.Invoke();
        }, $"Deleted {TagReferences.DisplayName(tag)}");
    }

    private static Task<TagEdit?> ShowTagDialogAsync(MainWindow host, LadderProject project, List<Tag> tags, Tag tag,
        bool creating, bool online)
    {
        var global = ReferenceEquals(tags, project.GlobalTags);
        var name = Ui.Field(tag.Name);
        var type = new TypePicker(project, tag.Type);
        var value = Ui.Field(FormatTagValue(Catalog.Scalar(tag.Type.TypeId), tag.Value.Scalar) ?? "");
        var description = Ui.Field(tag.Description);
        var tagNamespace = new ComboBox
        {
            ItemsSource = Namespaces,
            SelectedItem = Namespaces.First(item => item.Direction == tag.IoScope),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var mappings = project.IoBindings.Concat(project.BuildTargets.Where(target => target.Id != project.ActiveBuildTargetId)
            .SelectMany(target => target.IoBindings)).Where(binding => binding.GlobalTagId == tag.Id).ToArray();
        var pinned = mappings.Any(binding => binding.Pin.HasValue);
        var logicalMapping = project.IoBindings.Find(binding => binding.GlobalTagId == tag.Id && binding.Function is null);
        tagNamespace.IsEnabled = global && !online && !pinned && !mappings.Any(binding => binding.Function is null);
        type.Types.IsEnabled = !pinned;

        AutomationProperties.SetName(name, "Name");
        AutomationProperties.SetName(tagNamespace, "Namespace");
        AutomationProperties.SetName(type.Types, "Type");
        AutomationProperties.SetName(type.Length, "Array length");
        AutomationProperties.SetName(value, "Initial Value");
        ToolTip.SetTip(value, InitialValueHelp);
        AutomationProperties.SetName(description, "Description");

        var dialog = new Window
        {
            Title = creating ? global ? "New Global Tag" : "New Private Tag" : "Edit Tag",
            Width = 458, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = host.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);

        var nameFields = Ui.Grid(global ? "1.5*,*" : "*");
        nameFields.ColumnSpacing = 8;
        nameFields.Place(Ui.Labeled("Name", name), 0);
        if (global) nameFields.Place(Ui.Labeled("Namespace", tagNamespace), 1);
        var typeFields = Ui.Grid("*,Auto");
        typeFields.ColumnSpacing = 8;
        typeFields.Place(Ui.Labeled("Type", type.Types), 0);
        typeFields.Place(Ui.Labeled("Array length", type.Length), 1);
        var valueField = Ui.Labeled("Initial Value", value);
        var suppliedValue = Ui.Text("");
        ShellStyle.Muted(suppliedValue);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var logicalDirection = new ComboBox { ItemsSource = new[] { "None", "Input", "Output" },
            SelectedIndex = logicalMapping is null ? 0 : (int)logicalMapping.Direction + 1 };
        var channel = Ui.Field(logicalMapping?.Channel ?? "", "Channel");
        var logicalFields = Ui.Grid("Auto,*");
        logicalFields.ColumnSpacing = 8;
        logicalFields.Place(Ui.Labeled("Logical I/O", logicalDirection), 0);
        logicalFields.Place(Ui.Labeled("Channel", channel), 1);
        logicalFields.IsVisible = !online && logicalMapping is not null;

        var save = Ui.Button(creating ? "Create" : "Save", Save);
        save.IsDefault = true;
        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.IsCancel = true;
        var actions = Ui.Row(cancel, save);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var secondary = Ui.Row();
        if (!creating) secondary.Children.Add(ShellStyle.DeleteButton("Delete", $"Delete {TagReferences.DisplayName(tag)}",
            () => dialog.Close(new TagEdit(null))));
        if (!creating && tag.IoScope is not null) secondary.Children.Add(Ui.Button("Build and Connect…", () =>
        {
            dialog.Close();
            if (BuildCenter.ActiveTarget(host.Project) is { Board: not null } target) host.OpenBuildTarget(target.Id);
            else host.OpenPage(new(PageKind.BuildCenter));
        }, "Configure pin assignments in I/O Mapping"));
        var buttons = Ui.Grid("*,Auto");
        buttons.Place(secondary, 0);
        buttons.Place(actions, 1);
        var body = new StackPanel { Spacing = 9, Children = { nameFields, typeFields } };
        if (pinned) body.Children.Add(new TextBlock
        {
            Text = "Unmap this tag from its pins to change its namespace or type.", TextWrapping = TextWrapping.Wrap
        });
        if (!online) body.Children.AddRange([valueField, suppliedValue, Ui.Labeled("Description", description), logicalFields]);
        body.Children.AddRange([error, buttons]);
        dialog.Content = ShellStyle.Section(body, new Thickness(16), new Thickness(0));

        tagNamespace.SelectionChanged += (_, _) => UpdateNamespace();
        type.Types.SelectionChanged += (_, _) => UpdateValue();
        type.Length.TextChanged += (_, _) => UpdateValue();
        foreach (var field in new[] { name, value, channel })
            field.TextChanged += (_, _) => error.IsVisible = false;
        logicalDirection.SelectionChanged += (_, _) =>
        {
            channel.IsEnabled = logicalDirection.SelectedIndex > 0;
            error.IsVisible = false;
        };
        UpdateNamespace();
        dialog.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        return dialog.ShowDialog<TagEdit?>(host);

        IoDirection? SelectedNamespace() => global && !online ? (tagNamespace.SelectedItem as TagNamespace)?.Direction : null;

        void UpdateNamespace()
        {
            var io = SelectedNamespace() is not null;
            type.LimitTypes(io ? id => Catalog.Scalar(id) is not null : null);
            if (io) type.Length.Text = "";
            type.Length.IsEnabled = !io && !pinned;
            UpdateValue();
        }

        void UpdateValue()
        {
            error.IsVisible = false;
            var chosen = type.Read();
            var scalar = chosen is { IsArray: false } ? Catalog.Scalar(chosen.TypeId) : null;
            var hardware = HardwareInput(project, SelectedNamespace());
            // Edit Tag checks one existing BOOL. The tag list checks the same owners
            // in bulk with InstructionOwnedTags. A new tag has no instruction bindings yet.
            var managed = !creating && scalar?.Id == Catalog.Bool && TagReferences.ValueWriteError(project, new(tag.Id, [])) is not null;
            suppliedValue.IsVisible = scalar is not null && (hardware || managed);
            suppliedValue.Text = hardware ? InputValueHelp : ManagedValueHelp;
            valueField.IsVisible = scalar is not null && !suppliedValue.IsVisible;
            if (scalar is not null) value.PlaceholderText = FormatTagValue(scalar, Catalog.ScalarValue(scalar, null));
        }

        void Save()
        {
            var tagName = name.Text?.Trim() ?? "";
            var scope = SelectedNamespace();
            if (!TagReferences.IsTagName(tagName) || tags.Any(other => other.Id != tag.Id && other.IoScope == scope &&
                other.Name.Equals(tagName, StringComparison.OrdinalIgnoreCase)))
            {
                ShowError("Enter a unique tag name in this namespace.");
                return;
            }
            if (type.Read() is not { } chosen || !ProjectRules.CanDeclare(project, chosen))
            {
                ShowError("Choose a type and enter a positive array length or leave it blank.");
                return;
            }
            if (scope is not null && MomentaryButton.OwnsTag(project, tag.Id))
            {
                ShowError("This tag is used by a momentary button. Choose Internal.");
                return;
            }

            var scalar = chosen.IsArray ? null : Catalog.Scalar(chosen.TypeId);
            string? savedValue = null;
            if (!online && scalar is not null && suppliedValue.IsVisible)
                savedValue = chosen == tag.Type ? tag.Value.Scalar : null;
            else if (!online && scalar is not null && !Catalog.TryNormalizeValue(scalar, value.Text?.Trim() ?? "", out savedValue))
            {
                ShowError($"Enter a valid {scalar.Name} value.");
                return;
            }
            IoBinding? logical = null;
            if (logicalMapping is not null && logicalDirection.SelectedIndex > 0)
            {
                if (scalar is null || channel.Text?.Trim() is not { Length: > 0 } channelName)
                {
                    ShowError("Logical I/O needs a scalar tag and a channel name.");
                    return;
                }
                logical = new(tag.Id, (IoDirection)(logicalDirection.SelectedIndex - 1), channelName);
            }
            dialog.Close(new TagEdit(new Tag
            {
                Id = tag.Id, Name = tagName, Type = chosen, IoScope = scope, Description = description.Text?.Trim() ?? "",
                Value = new() { Scalar = savedValue }
            }, logical));
        }

        void ShowError(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }
    }
}
