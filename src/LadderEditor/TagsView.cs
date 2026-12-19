using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class TagsView : UserControl, IProjectView, ILiveValuesView
{
    private const int NameGutter = 23;
    private const int NestingIndent = 20;
    private const int ArrayPageSize = 64;

    private sealed class IndentGuides(int depth, bool expanded, bool lastSibling, bool[] ancestorGuides) : TemplatedControl
    {
        static IndentGuides() => AffectsRender<IndentGuides>(ForegroundProperty);

        public override void Render(DrawingContext context)
        {
            if (Foreground is not { } brush) return;
            var pen = new Pen(brush, 1);
            var middle = Bounds.Height / 2;
            for (var level = 0; level < ancestorGuides.Length; level++)
                if (ancestorGuides[level]) DrawGuide(level, 0, Bounds.Height);
            if (depth > 0)
            {
                var level = depth - 1;
                DrawGuide(level, 0, lastSibling ? middle : Bounds.Height);
                var x = GuideX(level);
                context.DrawLine(pen, new Point(x, middle), new Point(x + NestingIndent / 2d, middle));
            }
            if (expanded) DrawGuide(depth, middle, Bounds.Height);

            void DrawGuide(int level, double top, double bottom)
            {
                var x = GuideX(level);
                context.DrawLine(pen, new Point(x, top), new Point(x, bottom));
            }
        }

        private static double GuideX(int level) => level * NestingIndent + NameGutter / 2d;
    }

    private sealed record Row(Tag Tag, string Key, string Label, TypeUse? Type, IReadOnlyList<ReferenceStep> Steps,
        string Description, int Depth, bool Expandable, string? InitialValue, ScalarType? BitStorage = null)
    {
        public ScalarType? Scalar => Type is { IsArray: false } ? Catalog.Scalar(Type.TypeId) : null;
        public OperandBinding Reference => new(Tag.Id, [.. Steps]);

        // Watch the integer once, even when several of its bit rows are in view.
        public OperandBinding? WatchReference => Scalar is null ? null : BitStorage is null ? Reference :
            new(Tag.Id, [.. Steps.SkipLast(1)]);

        public string? FormatLiveValue(string? value)
        {
            if (BitStorage is not { } storage || Steps[^1] is not BitStep bit)
                return FormatTagValue(Scalar, value);
            return value is not null && LiveScalar.TryParse(storage, value, out var word) ? FormatBit(word.Unsigned, bit.Bit) : null;
        }
    }

    private sealed record LiveCell(Row Row, TextBlock Text, LiveReference Reference)
    {
        public string? Value { get; set; }
    }

    private readonly MainWindow _host;
    private readonly Page _page;
    private readonly ListBox _list = new() { Padding = new Thickness(0) };
    private readonly Border _actions;
    private readonly Button _up;
    private readonly Button _down;
    private readonly Border _header = new();
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private bool _refreshing;
    private string? _selected;
    private Dictionary<Row, LiveCell> _liveCells = [];
    private (object? Connection, bool Ready) _liveContext;
    private LiveCell? _editingCell;
    private bool SystemTags => _page.Kind == PageKind.SystemTags;
    private bool Global => _page.Kind == PageKind.GlobalTags;
    private bool LiveMode => _host.IsControllerConnected;
    private bool LiveReady => LiveMode && !_host.Downloading && !_host.NativeMonitorBusy && (SystemTags
        ? _host.Simulation is { Revision: var revision } &&
          (revision != Guid.Empty || _host.Controller?.Identity?.ImageTarget is not null)
        : _host.IsProjectOnline);
    private List<Tag> Tags => Global ? _host.Project.GlobalTags : _host.Project.Routines.Single(r => r.Id == _page.RoutineId).PrivateTags;
    private IEnumerable<Tag> PageTags => SystemTags ? [Catalog.SystemTag] : Tags;
    private Row? SelectedRow => (_list.SelectedItem as ListBoxItem)?.Tag as Row;
    private Tag? EditableTag => SelectedRow is { } row && CanEditTag(row) ? row.Tag : null;

    internal Button? HeaderAction { get; }

    public TagsView(MainWindow host, Page page)
    {
        _host = host;
        _page = page;
        if (SystemTags) _expanded.Add(Catalog.SystemTag.Id.ToString("N"));
        if (!SystemTags)
        {
            HeaderAction = Ui.Button("+ Tag", async () => await AddTagAsync());
            ToolTip.SetShowOnDisabled(HeaderAction, true);
        }
        var edit = Ui.Button("Edit Tag…", async () =>
        {
            if (SelectedRow is { } row && CanEditTag(row)) await EditRowAsync(row);
        });
        ShellStyle.Command(edit, "Edit Tag…", ShellIcon.Edit);
        _up = ShellStyle.IconButton(ShellIcon.MoveUp, "Move Up", () => MoveTag(-1));
        _down = ShellStyle.IconButton(ShellIcon.MoveDown, "Move Down", () => MoveTag(1));
        var delete = ShellStyle.DeleteButton("Delete Tag", "Delete the selected tag", () =>
        {
            if (EditableTag is { } tag) DeleteTag(_host, Tags, tag, () => _selected = null);
        });
        _actions = ShellStyle.EditBar(new WrapPanel
        {
            ItemSpacing = 6, LineSpacing = 5, Children = { edit, Ui.Row(_up, _down) }
        }, delete);
        var panel = Ui.Grid("*", "Auto,*,Auto");
        panel.Place(_header, 0);
        panel.Place(_list, 0, 1);
        panel.Place(_actions, 0, 2);
        Content = panel;
        _list.SelectionChanged += (_, _) =>
        {
            if (_refreshing) return;
            _selected = SelectedRow?.Key;
            UpdateTagActions();
            _host.QueueWatchRefresh();
        };
        _list.AddHandler(KeyDownEvent, async (_, args) =>
        {
            if (args.Key != Key.Enter || SelectedRow is not { } row ||
                (!CanEditTag(row) && !CanEditValue(row))) return;
            args.Handled = true;
            await EditRowAsync(row);
        }, RoutingStrategies.Tunnel);
        _list.AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => _host.QueueWatchRefresh());
        Refresh();
    }

    internal bool ShowReference(OperandBinding binding)
    {
        if (binding.Literal is not null || PageTags.FirstOrDefault(tag => tag.Id == binding.TagId) is not { } tag) return false;

        var key = ExpandReferencePath(tag, binding.Steps);
        _selected = key;
        var existing = _list.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.Tag is Row row && row.Key == key);
        if (existing is not null) _list.SelectedItem = existing;
        else Refresh();

        if (_list.SelectedIndex < 0) return false;
        ScrollToSelection();
        return true;
    }

    private void ScrollToSelection()
    {
        var key = _selected;
        Dispatcher.UIThread.Post(() =>
        {
            if (_selected == key && _list.SelectedIndex >= 0 && _list.IsAttachedToVisualTree())
                _list.ScrollIntoView(_list.SelectedIndex);
        }, DispatcherPriority.Loaded);
    }

    private string ExpandReferencePath(Tag tag, IReadOnlyList<ReferenceStep> steps)
    {
        var key = tag.Id.ToString("N");
        var type = tag.Type;
        foreach (var step in steps)
        {
            switch (step)
            {
                case MemberStep member when !type.IsArray &&
                    Catalog.Structure(_host.Project, type.TypeId)?.Members.Find(item => item.Id == member.MemberId) is { } matched:
                    _expanded.Add(key);
                    key = $"{key}.{matched.Id:N}";
                    type = matched.Type;
                    break;
                case IndexStep { Index: int index, IndexTagId: null } when type.Length is int length && index >= 0 && index < length:
                    _expanded.Add(key);
                    long start = 0, end = length;
                    while (end - start > ArrayPageSize)
                    {
                        var span = ArrayGroupSpan(end - start);
                        var offset = start + (index - start) / span * span;
                        end = Math.Min(end, offset + span);
                        start = offset;
                        key += ArrayRangeLabel(start, end);
                        _expanded.Add(key);
                    }
                    key = $"{key}[{index}]";
                    type = type.Element;
                    break;
                case BitStep bit when !type.IsArray && Catalog.Scalar(type.TypeId) is { } scalar &&
                    Catalog.IsInteger(scalar) && bit.Bit >= 0 && bit.Bit < scalar.Bits:
                    _expanded.Add(key);
                    return $"{key}.{bit.Bit}";
                default:
                    return key;
            }
        }
        return key;
    }

    private static Grid Columns(Control name, Control type, Control? initial, Control? live, Control description)
    {
        var grid = Ui.Grid(initial is not null && live is not null
            ? "2.4*,1.2*,1.35*,1.35*,2.4*" : "2.4*,1.2*,1.35*,2.4*");
        grid.ColumnSpacing = 11;
        grid.Place(name, 0);
        grid.Place(type, 1);
        var index = 2;
        if (initial is not null)
        {
            grid.ColumnDefinitions[index].MinWidth = 76;
            grid.Place(initial, index++);
        }
        if (live is not null)
        {
            grid.ColumnDefinitions[index].MinWidth = 66;
            grid.Place(live, index++);
        }
        grid.Place(description, index);
        return grid;
    }

    private void RefreshHeader()
    {
        var name = Ui.Text("Name");
        name.Margin = new Thickness(NameGutter, 0, 0, 0);
        var initial = SystemTags ? null : Ui.Text("Initial Value");
        if (initial is not null) ToolTip.SetTip(initial, InitialValueHelp);
        var live = SystemTags || LiveMode ? Ui.Text("Live Value") : null;
        if (live is not null) ToolTip.SetTip(live, "Current controller value. Live writes leave the initial value unchanged.");
        _header.Child = ShellStyle.TableHeader(Columns(name, Ui.Text("Type"), initial, live, Ui.Text("Description")));
    }

    public void Refresh()
    {
        _liveContext = (_host.LiveConnection, LiveReady);
        RefreshHeader();
        UpdateAddTag();
        _refreshing = true;
        var scroll = (_list.Scroll as ScrollViewer)?.Offset;
        var rows = new List<Row>();
        // Recompute ownership from the project when the list refreshes. Removing a BTN
        // frees its tag on the next refresh, even while the editor is offline.
        var owned = SystemTags ? null : TagReferences.InstructionOwnedTags(_host.Project);
        // Stable grouping preserves the project's manual order within each namespace.
        var tags = PageTags.OrderBy(tag => tag.IoScope switch { IoDirection.Input => 0, IoDirection.Output => 1, _ => 2 });
        foreach (var tag in tags)
        {
            var key = tag.Id.ToString("N");
            AddValueRows(rows, tag, key, TagReferences.DisplayName(tag), tag.Type, [], tag.Description, 0, tag.Value,
                managed: owned?.Contains(tag.Id) == true);
        }

        var liveCells = new Dictionary<Row, LiveCell>();
        var lastSiblings = FindLastSiblings(rows);
        var ancestorGuides = new List<bool>();
        var items = rows.Select((row, index) =>
        {
            var ancestorCount = Math.Max(0, row.Depth - 1);
            if (ancestorGuides.Count > ancestorCount)
                ancestorGuides.RemoveRange(ancestorCount, ancestorGuides.Count - ancestorCount);
            var expanded = row.Expandable && _expanded.Contains(row.Key);
            var name = Ui.Grid($"{row.Depth * NestingIndent},{NameGutter},*");
            name.ClipToBounds = true;
            if (row.Depth > 0 || expanded)
            {
                var guides = new IndentGuides(row.Depth, expanded, lastSiblings[index], ancestorGuides.ToArray())
                    { IsHitTestVisible = false };
                ShellStyle.ColorTreeGuide(guides);
                Grid.SetColumnSpan(guides, 3);
                name.Place(guides, 0);
            }
            if (row.Depth > 0) ancestorGuides.Add(!lastSiblings[index]);
            if (row.Expandable)
            {
                var toggle = ShellStyle.TreeDisclosure(expanded, () =>
                {
                    if (!_expanded.Add(row.Key)) _expanded.Remove(row.Key);
                    Refresh();
                });
                name.Place(toggle, 1);
            }
            var label = Ui.Text(row.Label, row.Depth == 0);
            if (Global && row.Tag.IoScope is { } direction) ShellStyle.ColorIoTagName(label, direction);
            name.Place(label, 2);
            var type = row.Type is not null ? Catalog.TypeName(_host.Project, row.Type) : "";
            var initial = SystemTags ? null : InitialCell(row);
            var live = SystemTags || LiveMode ? Ui.Text(row.Scalar is null ? "" : "—") : null;
            if (live is not null && LiveReady && row.WatchReference is { } binding && _host.SupportsLiveReference(binding))
            {
                var reference = new LiveReference(_page.RoutineId, binding);
                var current = row.FormatLiveValue(_host.WatchedValue(reference, forDisplay: true));
                live.Text = current ?? "—";
                liveCells.Add(row, new(row, live, reference) { Value = current });
            }
            var item = new ListBoxItem { Content = Columns(name, Ui.Text(type), initial, live, Ui.Text(row.Description)),
                Tag = row, Padding = new Thickness(10, 0), MinHeight = 25, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch };
            if (row.Description.Length > 0) ToolTip.SetTip(item, row.Description);
            if (!SystemTags && row.Type is not null) AttachRowActions(item, row);
            return item;
        }).ToList();
        _liveCells = liveCells;
        _list.ItemsSource = items;
        _list.SelectedItem = items.Find(item => ((Row)item.Tag!).Key == _selected);
        if (scroll is Vector position && _list.Scroll is ScrollViewer viewer) viewer.Offset = position;
        _refreshing = false;
        UpdateTagActions();
        _host.QueueWatchRefresh();
    }

    private static bool[] FindLastSiblings(IReadOnlyList<Row> rows)
    {
        var last = new bool[rows.Count];
        var path = new Stack<int>();
        for (var index = 0; index < rows.Count; index++)
        {
            var levelCount = rows[index].Depth + 1;
            // Each popped row ends its sibling group. At the same depth, a new sibling replaces it.
            while (path.Count > levelCount) last[path.Pop()] = true;
            if (path.Count == levelCount) path.Pop();
            path.Push(index);
        }
        foreach (var index in path) last[index] = true;
        return last;
    }

    private void AttachRowActions(ListBoxItem item, Row row)
    {
        var project = _host.Project;
        var menu = new ContextMenu();
        var actions = new List<MenuItem>();
        if (row.Depth == 0 || row.Scalar is not null)
        {
            item.DoubleTapped += async (_, args) =>
            {
                if (args.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
                args.Handled = true;
                await EditRowAsync(row);
            };
            var edit = new MenuItem { InputGesture = new KeyGesture(Key.Enter) };
            actions.Add(edit);
            var toggle = row.Scalar?.Kind == ValueKind.Boolean ? new MenuItem { Header = "Toggle" } : null;
            if (toggle is not null)
            {
                actions.Add(toggle);
                var connection = _host.LiveConnection;
                toggle.Click += async (_, _) =>
                {
                    menu.Close();
                    if (_list.Items.Contains(item) && ReferenceEquals(project, _host.Project) && connection == _host.LiveConnection)
                        await ToggleBooleanAsync(row);
                };
            }
            menu.Opening += (_, _) =>
            {
                edit.Header = LiveMode ? "Edit Live Value…" : row.Depth == 0 ? "Edit Tag…" : "Edit Initial Value…";
                var canEditValue = CanEditValue(row);
                edit.IsEnabled = CanEditTag(row) || canEditValue;
                if (toggle is not null) toggle.IsEnabled = canEditValue;
            };
            edit.Click += async (_, _) =>
            {
                menu.Close();
                await EditRowAsync(row);
            };
            if (LiveMode && row.InitialValue is not null)
            {
                var connection = _host.LiveConnection;
                var revision = project.Revision;
                var copy = new MenuItem { Header = "Copy Live Value to Initial Value" };
                ToolTip.SetTip(copy, "Update the open project only. Download to change the controller’s startup value.");
                actions.Add(copy);
                menu.Opening += (_, _) => copy.IsEnabled = CanCopyInitialValue(row);
                copy.Click += (_, _) =>
                {
                    menu.Close();
                    if (!_list.Items.Contains(item) || !ReferenceEquals(project, _host.Project) || project.Revision != revision ||
                        connection != _host.LiveConnection || !CanCopyInitialValue(row))
                    {
                        _host.Status("The live value is unavailable. Wait for monitoring to resume.");
                        return;
                    }
                    _host.CopyLiveValueToInitialValue(_page.RoutineId, row.Reference, _liveCells[row].Value!);
                };
            }
        }

        var crossReference = new MenuItem { Header = "Cross Reference" };
        crossReference.Click += (_, _) =>
        {
            menu.Close();
            if (_list.Items.Contains(item) && ReferenceEquals(project, _host.Project))
                _host.OpenOperandCrossReference(ValueRoutine(project).Id, row.Reference);
        };
        menu.ItemsSource = Ui.ContextMenuItems([crossReference], actions);
        item.ContextMenu = menu;
    }

    private bool CanEditTag(Row row) => !SystemTags && row.Depth == 0 && !_host.OnlineEditingLocked;

    private Task EditRowAsync(Row row) =>
        CanEditTag(row) ? EditTagAsync(_host, Tags, row.Tag, () => _selected = null) : EditValueAsync(row);

    public void ShowSimulation()
    {
        if (_editingCell is not null && _liveContext != (_host.LiveConnection, LiveReady))
            _valueDialog?.Close();
        if (_liveContext != (_host.LiveConnection, LiveReady)) Refresh();
        else
        {
            UpdateAddTag();
            UpdateTagActions();
        }
    }

    private void UpdateTagActions()
    {
        if (EditableTag is not { } tag)
        {
            _actions.IsVisible = false;
            return;
        }

        var tags = Tags;
        var index = tags.IndexOf(tag);
        _up.IsEnabled = NeighborIndex(tags, index, -1) >= 0;
        _down.IsEnabled = NeighborIndex(tags, index, 1) >= 0;
        if (!_actions.IsVisible)
        {
            _actions.IsVisible = true;
            ScrollToSelection();
        }
    }

    private static int NeighborIndex(List<Tag> tags, int index, int step)
    {
        if (index < 0) return -1;
        for (var i = index + step; i >= 0 && i < tags.Count; i += step)
            if (tags[i].IoScope == tags[index].IoScope) return i;
        return -1;
    }

    private void MoveTag(int step)
    {
        if (EditableTag is not { } tag) return;
        var tags = Tags;
        var index = tags.IndexOf(tag);
        var other = NeighborIndex(tags, index, step);
        if (other < 0) return;
        _host.Edit(() => (tags[index], tags[other]) = (tags[other], tags[index]),
            $"Moved {TagReferences.DisplayName(tag)} {(step < 0 ? "up" : "down")}");
        ScrollToSelection();
    }

    private void UpdateAddTag()
    {
        if (HeaderAction is not { } addTag) return;
        addTag.IsEnabled = LiveMode ? _host.CanCreateOnlineTag : !_host.OnlineEditingLocked;
        ToolTip.SetTip(addTag, !addTag.IsEnabled && LiveMode
            ? _host.ProgramEditUnavailableMessage("Tag creation is unavailable during the current operation.") : null);
    }

    private IEnumerable<LiveCell> VisibleLiveCells()
    {
        if (!LiveReady) yield break;
        if (_editingCell is { } selected) yield return selected;
        foreach (var row in LiveValueRows.InViewport(_list))
            if (row.Tag is Row tag && _liveCells.TryGetValue(tag, out var cell) && !ReferenceEquals(cell, _editingCell))
                yield return cell;
    }

    public IReadOnlyList<LiveReference> VisibleLiveReferences() => VisibleLiveCells().Select(cell => cell.Reference)
        .Distinct(LiveReferenceComparer.Instance).ToArray();

    public void RefreshLiveValues()
    {
        foreach (var cell in VisibleLiveCells())
        {
            cell.Value = cell.Row.FormatLiveValue(_host.WatchedValue(cell.Reference, forDisplay: true));
            cell.Text.Text = cell.Value ?? "—";
            RefreshValuePreview(cell);
        }
    }

    private static string? FormatTagValue(ScalarType? type, string? value) =>
        type?.Kind == ValueKind.Boolean && bool.TryParse(value, out var bit) ? (bit ? "1" : "0") : value;

    private static string FormatBit(ulong word, int bit) => (word & (1UL << bit)) == 0 ? "0" : "1";

    private void AddValueRows(List<Row> rows, Tag tag, string key, string label, TypeUse type,
        IReadOnlyList<ReferenceStep> steps, string description, int depth, TagValue? savedValue, string? bitPrefix = null,
        bool managed = false)
    {
        var scalar = Catalog.Scalar(type.TypeId);
        var structure = !type.IsArray && scalar is null ? Catalog.Structure(_host.Project, type.TypeId) : null;
        var expandable = type.IsArray || Catalog.IsInteger(scalar) || structure is { Members.Count: > 0 };
        // A null initial value tells InitialCell to show a dash for a scalar. A saved zero
        // or false is still an editable value. This decision leaves the live reading alone.
        // "managed" covers a whole tag (e.g. Advance). For a structure, check the member
        // path so Group.Running and Pumps[0].Command have dashes while Group.Demand can be set.
        var value = type.IsArray || scalar is null || SystemTags || managed || HardwareInput(_host.Project, tag.IoScope) ||
            steps.Any(step => step is MemberStep member &&
                (Sequencer.IsStatusMember(member.MemberId) || LeadLag.IsStatusMember(member.MemberId)))
            ? null : FormatTagValue(scalar, Catalog.ScalarValue(scalar, savedValue));
        rows.Add(new(tag, key, label, type, steps, description, depth, expandable, value));
        if (!expandable || !_expanded.Contains(key)) return;

        if (type.Length is int length)
        {
            AddArrayRows(rows, tag, key, label, type.Element, steps, depth + 1, savedValue, 0, length);
            return;
        }
        if (scalar is not null && Catalog.IsInteger(scalar))
        {
            var word = value is not null && LiveScalar.TryParse(scalar, value, out var parsed) ? parsed.Unsigned : (ulong?)null;
            for (var bit = 0; bit < scalar.Bits; bit++)
                rows.Add(new(tag, $"{key}.{bit}", $"{bitPrefix ?? label}.{bit}", new(Catalog.Bool), [.. steps, new BitStep(bit)],
                    "", depth + 1, false, word is ulong bits ? FormatBit(bits, bit) : null, scalar));
            return;
        }
        foreach (var member in structure!.Members)
        {
            AddValueRows(rows, tag, $"{key}.{member.Id:N}", member.Name, member.Type, [.. steps, new MemberStep(member.Id)],
                member.Description, depth + 1, savedValue?.Members?.GetValueOrDefault(member.Id));
        }
    }

    private void AddArrayRows(List<Row> rows, Tag tag, string key, string arrayName, TypeUse element, IReadOnlyList<ReferenceStep> steps,
        int depth, TagValue? savedValue, long start, long end)
    {
        if (end - start <= ArrayPageSize)
        {
            for (var index = (int)start; index < end; index++)
                AddValueRows(rows, tag, $"{key}[{index}]", $"[{index}]", element, [.. steps, new IndexStep(index)], "",
                    depth, savedValue?.Elements?.GetValueOrDefault(index), $"{arrayName}[{index}]");
            return;
        }
        var span = ArrayGroupSpan(end - start);
        for (var offset = start; offset < end; offset += span)
        {
            var limit = Math.Min(end, offset + span);
            var label = ArrayRangeLabel(offset, limit);
            var group = key + label;
            rows.Add(new(tag, group, label, null, steps, "", depth, true, null));
            if (_expanded.Contains(group)) AddArrayRows(rows, tag, group, arrayName, element, steps, depth + 1, savedValue, offset, limit);
        }
    }

    private static long ArrayGroupSpan(long length) => Math.Max(ArrayPageSize, (length + 31) / 32);

    private static string ArrayRangeLabel(long start, long end) => $"[{start}–{end - 1}]";
}
