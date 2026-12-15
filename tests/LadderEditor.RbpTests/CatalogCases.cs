using LadderEditor.Core;
using static LadderEditor.RbpTests.Program;

namespace LadderEditor.RbpTests;

internal static class CatalogCases
{
    public static void Run()
    {
        var project = new LadderProject { Id = new("10111213-1415-1617-1819-1a1b1c1d1e1f") };
        var speed = new TypeMember
        {
            Id = new("66666666-6666-6666-6666-666666666666"), Name = "Speed", Type = new(Catalog.Dint)
        };
        var pump = new DataType { Name = "Pump", Members = [speed] };
        project.CustomTypes.Add(pump);
        var pumps = new Tag
        {
            Id = new("55555555-5555-5555-5555-555555555555"), Name = "Pumps", Type = new(pump.Id, 3)
        };
        pumps.Value.AtPath([new IndexStep(2), new MemberStep(speed.Id)], create: true)!.Scalar = "123";
        var request = new Tag
        {
            Id = new("22222222-2222-2222-2222-222222222222"), Name = "Request", Type = new(Catalog.Bool)
        };
        var output = new Tag { Name = "Motor", IoScope = IoDirection.Output, Type = new(Catalog.Bool) };
        project.GlobalTags.AddRange([
            new Tag { Name = "Speed", IoScope = IoDirection.Input, Type = new(Catalog.Bool) }, output,
            new Tag { Name = "Input", Type = new(pump.Id) }, request, pumps
        ]);
        var rung = new Rung();
        rung.Body.Elements.Add(new Instruction { Definition = "XIC", Operands = { ["Tag"] = new(request.Id, []) } });
        rung.Body.Elements.Add(new Instruction { Definition = "OTE", Operands = { ["Tag"] = new(output.Id, []) } });
        project.Routines.Add(new Routine
        {
            Rungs = [rung], PrivateTags = [new Tag { Name = "Hidden", Type = new(Catalog.Bool) }]
        });

        var runtime = new SimulatorRuntime(project);
        var all = runtime.CreatePublication(_ => true);
        Check(all.Tags.Select(tag => tag.Path).SequenceEqual([
            "Input.Speed", "Output.Motor", "Global.Input.Speed", "Global.Request",
            "Global.Pumps[0].Speed", "Global.Pumps[1].Speed", "Global.Pumps[2].Speed"
        ]), "Publish only global scalar leaves and keep ordinary global names distinct from physical I/O.");
        Check(all.Tags[3].Key == new Guid("f048df54bfe3f8d9381e086954ed5931") &&
            all.Tags[6].Key == new Guid("068a579a1c62c62c68607eb6ac2154f0"), "RBP section 5 key mismatch.");

        var selected = runtime.CreatePublication(path => path is "Global.Pumps[0].Speed" or "Global.Pumps[2].Speed");
        Check(selected.CatalogId != all.CatalogId && selected.Tags is [{ Slot: 0 }, { Slot: 1, Type: 1 }] &&
            selected.Tags[1].Key == all.Tags[6].Key, "Filtering must preserve keys while assigning visible slots.");
        Check(selected.Read([all.Tags[0]], out var rejected) is null && rejected.Length == 0,
            "A slot from another publication must not override the filter.");
        selected.Tags[1].Reference.Binding.Steps.Clear();
        Check(selected.Read(selected.Tags, out var values) is not null && values is [{ Signed: 0 }, { Signed: 123 }],
            "Sparse elements must read their defaults. Mutating a returned binding must not redirect a read.");

        request.Value.Scalar = "true";
        Check(runtime.Download(runtime.Revision, project) is null && !all.IsCurrent &&
            all.Read(all.Tags, out rejected) is null && rejected.Length == 0, "Redownload must retire old readers.");
        var same = runtime.CreatePublication(_ => true);
        Check(same.CatalogId == all.CatalogId, "Changing only values must not alter the directory identity.");
        speed.Name = "Velocity";
        Check(runtime.Download(runtime.Revision, project) is null, "Could not rename a member.");
        var renamed = runtime.CreatePublication(_ => true);
        Check(renamed.CatalogId != same.CatalogId && renamed.Tags[6].Key == same.Tags[6].Key,
            "A member rename must refresh the directory without losing the original binding.");

        string[] wireTypes = ["BOOL", "DINT", "REAL", "SINT", "INT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "LREAL"];
        foreach (var type in Catalog.Scalars)
            project.GlobalTags.Add(new Tag { Name = $"Test_{type.Name}", Type = new(type.Id) });
        Check(runtime.Download(runtime.Revision, project) is null, "Could not download the scalar fixture.");
        var scalars = runtime.CreatePublication(path => path.StartsWith("Global.Test_", StringComparison.Ordinal));
        Check(scalars.Tags.OrderBy(tag => tag.Type).Select(tag => tag.Path)
            .SequenceEqual(wireTypes.Select(name => $"Global.Test_{name}")) &&
            scalars.Tags.Select(tag => tag.Type).Order().SequenceEqual(Enumerable.Range(0, wireTypes.Length)),
            "Published scalar codes must match the RBP table independently of editor type order.");

        pumps.Type = new(pump.Id, int.MaxValue);
        Check(runtime.Download(runtime.Revision, project) is null, "Sparse array fixture failed to download.");
        try { runtime.CreatePublication(_ => true); }
        catch (InvalidDataException error) when (error.Message.Contains("Global.Pumps", StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("An unbounded array expansion must fail without publishing a partial catalog.");
    }
}
