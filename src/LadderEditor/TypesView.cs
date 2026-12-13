using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class TypesView : UserControl, IProjectView
{
    private readonly MainWindow _host;
    private readonly ListBox _custom = new();
    private readonly ListBox _builtIn = new();
    private readonly ListBox _atomic = new();
    private readonly ListBox _system = new();
    private readonly Expander _customGroup;
    private readonly Border _structureBar = new();
    private readonly Border _memberBar = new();
    private readonly ContentControl _details = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private Guid _selected = Catalog.TimerId;
    private Guid _member;
    private bool _refreshing;

    internal Button HeaderAction { get; }

    public TypesView(MainWindow host)
    {
        _host = host;
        HeaderAction = Ui.Button("+ Structure", AddType);
        _customGroup = Group("User-Defined", _custom);
        var groups = new StackPanel();
        groups.Children.Add(_customGroup);
        groups.Children.Add(Separated(Group("Built-in Structures", _builtIn)));
        groups.Children.Add(Separated(Group("Atomic Types", _atomic)));
        groups.Children.Add(Separated(Group("System Types", _system, expanded: false)));

        foreach (var type in Catalog.BuiltInStructures)
        {
            var declarable = ProjectRules.CanDeclare(host.Project, new(type.Id));
            var list = declarable ? _builtIn : _system;
            list.Items.Add(Item(type.Id, type.Name, declarable ? "Built-in structure" : "Read-only system type"));
        }
        foreach (var type in Catalog.Scalars)
            _atomic.Items.Add(Item(type.Id, type.Name, $"{type.Bits}-bit {Describe(type.Kind)}"));

        var browser = new ScrollViewer
        {
            Content = groups, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var splitter = new GridSplitter
        {
            Width = 5, ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.CurrentAndNext,
            HorizontalAlignment = HorizontalAlignment.Right, Background = Brushes.Transparent
        };
        AutomationProperties.SetName(splitter, "Resize type browser");
        var sidebar = ShellStyle.Sidebar(browser);
        var split = Ui.Grid("204,*", "Auto,*,Auto");
        var column = split.ColumnDefinitions[0];
        column.MinWidth = 180;
        var sides = new Control[] { sidebar, splitter };
        var bars = new[] { _structureBar, _memberBar };
        foreach (var side in sides)
        {
            split.Place(side, 0);
            Grid.SetRowSpan(side, 3);
        }
        split.Place(_structureBar, 1);
        split.Place(ShellStyle.Section(_details, new Thickness(0), new Thickness(0)), 1, 1);
        split.Place(_memberBar, 1, 2);
        split.SizeChanged += (_, args) =>
        {
            column.MaxWidth = Math.Max(column.MinWidth, args.NewSize.Width / 2);
            // Below 250 DIP the detail column cannot fit even two member fields together.
            var narrow = args.NewSize.Width < 500;
            foreach (var side in sides)
            {
                Grid.SetRow(side, narrow ? 1 : 0);
                Grid.SetRowSpan(side, narrow ? 1 : 3);
            }
            foreach (var bar in bars)
            {
                Grid.SetColumn(bar, narrow ? 0 : 1);
                Grid.SetColumnSpan(bar, narrow ? 2 : 1);
            }
        };
        Content = split;
        Refresh();
    }

    private static Border Separated(Expander group)
    {
        var section = ShellStyle.Sidebar(group);
        section.BorderThickness = new Thickness(0, 1, 0, 0);
        return section;
    }

    private IEnumerable<ListBox> Lists => [_custom, _builtIn, _atomic, _system];

    private Expander Group(string title, ListBox list, bool expanded = true)
    {
        list.Background = Brushes.Transparent;
        list.BorderThickness = new Thickness(0);
        list.Padding = new Thickness(0);
        list.Classes.Add(ShellStyle.NavigationClass);
        list.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, title);
        list.SelectionChanged += (_, _) =>
        {
            if (_refreshing || list.SelectedItem is not ListBoxItem { Tag: Guid id }) return;
            foreach (var other in Lists)
                if (other != list) other.SelectedItem = null;
            _selected = id;
            _member = Guid.Empty;
            RenderDetails();
        };
        var group = new Expander
        {
            Header = Ui.Text(title, bold: true), IsExpanded = expanded, Content = list,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 0, 0, 4), Margin = new Thickness(6, 0)
        };
        ShellStyle.Disclosure(group);
        return group;
    }

    public void Refresh()
    {
        RefreshEditingState();
        _refreshing = true;
        var project = _host.Project;
        var customTypes = project.CustomTypes.OrderBy(type => type.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _custom.ItemsSource = customTypes
            .Select(type => Item(type.Id, Catalog.TypeName(project, new(type.Id)), "User-defined structure")).ToList();
        if (customTypes.Count == 0)
        {
            var empty = Ui.Text("No structures");
            empty.Margin = new Thickness(14, 3);
            ShellStyle.Muted(empty);
            _customGroup.Content = empty;
        }
        else _customGroup.Content = _custom;

        if (Catalog.Scalar(_selected) is null && Catalog.Structure(project, _selected) is null)
        {
            _selected = customTypes.FirstOrDefault()?.Id ?? Catalog.TimerId;
            _member = Guid.Empty;
        }
        foreach (var list in Lists)
            list.SelectedItem = list.Items.Cast<ListBoxItem>().FirstOrDefault(item => item.Tag is Guid id && id == _selected);
        _refreshing = false;
        RenderDetails();
    }

    internal void RefreshEditingState() => HeaderAction.IsEnabled = !_host.OnlineEditingLocked;

    private static ListBoxItem Item(Guid id, string name, string description)
    {
        var label = Ui.Text(name);
        label.TextWrapping = TextWrapping.Wrap;
        label.TextTrimming = TextTrimming.None;
        var item = new ListBoxItem
        {
            Content = label, Tag = id, Padding = new Thickness(14, 3, 6, 3),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(item, name);
        ToolTip.SetTip(item, description);
        return item;
    }

    private void AddType()
    {
        var list = _host.Project.CustomTypes;
        var name = Ui.UniqueName("Structure", list.Select(type => type.Name));
        var type = new DataType { Name = name };
        _host.Edit(() =>
        {
            list.Add(type);
            _customGroup.IsExpanded = true;
            _selected = type.Id;
            _member = Guid.Empty;
        }, $"Added {name}");
        if (_selected == type.Id)
            Dispatcher.UIThread.Post(() => (_custom.SelectedItem as ListBoxItem)?.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void RenderDetails()
    {
        var project = _host.Project;
        _structureBar.Child = null;
        _memberBar.Child = null;
        if (Catalog.Scalar(_selected) is { } scalar)
        {
            _details.Content = new StackPanel
            {
                Margin = new Thickness(12), Spacing = 6,
                Children = { Ui.Text(scalar.Name, true), Ui.Text($"Built-in · {scalar.Bits}-bit · {Describe(scalar.Kind)}") }
            };
            return;
        }
        if (Catalog.Structure(project, _selected) is not { } type) return;
        var custom = project.CustomTypes.Contains(type);
        _structureBar.Child = custom ? StructureToolbar(project, type) : ShellStyle.Section(Ui.Text($"{type.Name} · Built-in", true),
            new Thickness(10, 6), new Thickness(0, 0, 0, 1));
        var table = Ui.Grid("*", "Auto,*");
        table.MinWidth = 500;
        table.Place(ShellStyle.TableHeader(Columns("Member", "Type", "Ladder access", "Description")), 0);
        var scroller = new ScrollViewer
        {
            Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        // A horizontal ScrollViewer measures at infinite width. Give every row the same
        // finite width so its star columns cannot grow to fit individual cell text.
        scroller.SizeChanged += (_, args) => table.Width = args.NewSize.Width;

        var list = new ListBox { IsEnabled = type.Members.Count > 0 };
        var items = type.Members.Select(member => new ListBoxItem
        {
            Content = Columns(member.Name, Catalog.TypeName(project, member.Type),
                member.ReadOnly ? "Read-only" : "Read/write", member.Description),
            Tag = member, Padding = new Thickness(10, 2), MinHeight = 25,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center
        }).ToList();
        list.ItemsSource = items;
        list.SelectedItem = items.Find(item => ((TypeMember)item.Tag!).Id == _member);
        table.Place(list, 0, 1);

        void SelectMember()
        {
            var member = (list.SelectedItem as ListBoxItem)?.Tag as TypeMember;
            _member = member?.Id ?? Guid.Empty;
            _memberBar.Child = custom && member is not null ? MemberEditor(type, member) : null;
        }
        list.SelectionChanged += (_, _) => SelectMember();
        SelectMember();
        _details.Content = scroller;
    }

    private static string Describe(ValueKind kind) => kind switch
    {
        ValueKind.SignedInteger => "Signed integer",
        ValueKind.UnsignedInteger => "Unsigned integer",
        _ => kind.ToString()
    };

    private static Grid Columns(params string[] labels)
    {
        var grid = Ui.Grid("1.5*,1.25*,1*,3*");
        grid.ColumnSpacing = 8;
        grid.ColumnDefinitions[0].MinWidth = 110;
        grid.ColumnDefinitions[1].MinWidth = 116;
        grid.ColumnDefinitions[2].MinWidth = 98;
        for (var i = 0; i < labels.Length; i++)
        {
            var field = Ui.Text(labels[i]);
            field.TextWrapping = TextWrapping.Wrap;
            field.VerticalAlignment = VerticalAlignment.Top;
            grid.Place(field, i);
        }
        return grid;
    }

    private Control StructureToolbar(LadderProject project, DataType type)
    {
        var name = Ui.Field(type.Name, "Structure name");
        name.Width = 155;
        AutomationProperties.SetName(name, "Structure name");
        var rename = Ui.Button("Rename", () =>
        {
            var proposedName = name.Text?.Trim() ?? "";
            if (!type.Name.Equals(proposedName, StringComparison.OrdinalIgnoreCase) &&
                Catalog.BuiltInStructures.Any(builtIn => builtIn.Name.Equals(proposedName, StringComparison.OrdinalIgnoreCase)))
            {
                _host.Status($"'{proposedName}' is a built-in type name.");
                return;
            }
            _host.Edit(() => type.Name = proposedName, "Renamed structure");
        });
        ShellStyle.Command(rename, "Rename", ShellIcon.Edit);
        var add = Ui.Button("+ Member", () =>
        {
            var field = new TypeMember { Name = Ui.UniqueName("Member", type.Members.Select(member => member.Name)), Type = new(Catalog.Bool) };
            _host.Edit(() => { type.Members.Add(field); _member = field.Id; }, $"Added {field.Name}");
        });
        var delete = ShellStyle.DeleteButton("Delete type", $"Delete the structure {type.Name}", () =>
        {
            _host.Edit(() => project.CustomTypes.Remove(type), $"Deleted {type.Name}");
        });
        if (FirstTypeUse(project, type.Id) is { } use)
        {
            delete.IsEnabled = false;
            ToolTip.SetTip(delete, $"{use} uses {type.Name}. Remove its reference before deleting this type.");
        }
        var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 5, Children = { name, rename, add } };
        var bar = ShellStyle.EditBar(actions, delete, top: true);
        bar[!IsEnabledProperty] = HeaderAction[!IsEnabledProperty];
        return bar;
    }

    private static string? FirstTypeUse(LadderProject project, Guid typeId)
    {
        foreach (var type in project.CustomTypes)
            if (type.Members.FirstOrDefault(member => member.Type.TypeId == typeId) is { } member)
                return $"{type.Name}.{member.Name}";
        if (project.GlobalTags.FirstOrDefault(tag => tag.Type.TypeId == typeId) is { } global)
            return TagReferences.DisplayName(global);
        foreach (var routine in project.Routines)
            if (routine.PrivateTags.FirstOrDefault(tag => tag.Type.TypeId == typeId) is { } local)
                return $"{routine.Name} · {local.Name}";
        return null;
    }

    private Control MemberEditor(DataType owner, TypeMember member)
    {
        var name = Ui.Field(member.Name);
        var picker = new TypePicker(_host.Project, member.Type);
        var description = Ui.Field(member.Description);
        AutomationProperties.SetName(name, "Member name");
        AutomationProperties.SetName(picker.Types, "Member type");
        AutomationProperties.SetName(picker.Length, "Array length");
        AutomationProperties.SetName(description, "Member description");
        var fields = new UniformGrid
        {
            Columns = 4, ColumnSpacing = 8, RowSpacing = 5,
            Children =
            {
                Ui.Labeled("Name", name), Ui.Labeled("Type", picker.Types),
                Ui.Labeled("Array length", picker.Length), Ui.Labeled("Description", description)
            }
        };
        fields.SizeChanged += (_, args) => fields.Columns = args.NewSize.Width < 500 ? 2 : 4;
        var apply = Ui.Button("Apply", () =>
        {
            if (picker.Read() is not { } type)
            {
                _host.Status("Enter a valid type and a positive array length, or leave length blank.");
                return;
            }
            _host.Edit(() =>
            {
                if (member.Type != type) RemoveMemberValues(member.Id);
                member.Name = name.Text?.Trim() ?? "";
                member.Type = type;
                member.Description = description.Text?.Trim() ?? "";
            }, "Updated structure member");
        });
        ShellStyle.PrimaryAction(apply);
        apply.HorizontalAlignment = HorizontalAlignment.Left;
        var delete = ShellStyle.DeleteButton("Delete member", $"Delete {owner.Name}.{member.Name}", () => _host.Edit(() =>
        {
            owner.Members.Remove(member);
            RemoveMemberValues(member.Id);
        }, $"Deleted {member.Name}"));
        var bar = ShellStyle.EditBar(new StackPanel
        {
            Spacing = 7, Children = { fields, ShellStyle.EditActions(apply, delete) }
        });
        bar[!IsEnabledProperty] = HeaderAction[!IsEnabledProperty];
        return bar;
    }

    private void RemoveMemberValues(Guid memberId)
    {
        foreach (var tag in _host.Project.GlobalTags.Concat(_host.Project.Routines.SelectMany(routine => routine.PrivateTags)))
            Remove(tag.Value);

        void Remove(TagValue value)
        {
            value.Members?.Remove(memberId);
            if (value.Members is { } fields)
                foreach (var child in fields.Values) Remove(child);
            if (value.Elements is { } elements)
                foreach (var child in elements.Values) Remove(child);
        }
    }
}
