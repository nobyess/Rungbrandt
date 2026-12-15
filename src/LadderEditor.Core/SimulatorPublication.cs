using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LadderEditor.Core;

public sealed record PublishedTag(ushort Slot, Guid Key, string Path, int Type, LiveReference Reference)
{
    internal SimulatorRuntime.LiveReader Reader { get; } = new(Reference);

    // OperandBinding.Steps is editable. Never let a caller redirect the cached reader.
    public LiveReference Reference => new(Guid.Empty,
        new(Reader.Reference.Binding.TagId, [.. Reader.Reference.Binding.Steps]));
}

/// <summary>A read-only RBP directory bound to one installed simulator program.</summary>
public sealed class SimulatorPublication
{
    private readonly SimulatorRuntime _runtime;
    private readonly SimulatorProgram? _program;

    internal SimulatorPublication(SimulatorRuntime runtime, SimulatorProgram? program, Func<string, bool> include)
    {
        ArgumentNullException.ThrowIfNull(include);
        _runtime = runtime;
        _program = program;
        if (program is null) return;
        ProjectId = program.Project.Id;
        Tags = RbpDirectory.Build(program.Project, include);
        CatalogId = RbpDirectory.DirectoryId(program.Project.Id, Tags);
    }

    public Guid? ProjectId { get; }
    public Guid? CatalogId { get; }
    public IReadOnlyList<PublishedTag> Tags { get; } = [];
    public bool IsCurrent => _runtime.IsActive(_program);

    public SimulatorSnapshot? Read(IReadOnlyList<PublishedTag> tags, out LiveScalar?[] values)
    {
        var readers = new SimulatorRuntime.LiveReader[tags.Count];
        for (var index = 0; index < readers.Length; index++)
        {
            var tag = tags[index];
            if (tag.Slot >= Tags.Count || !ReferenceEquals(Tags[tag.Slot], tag))
            {
                values = [];
                return null;
            }
            readers[index] = tag.Reader;
        }
        return _runtime.ReadPublished(_program, readers, out values);
    }
}

// One ordering and identity algorithm for the simulator and generated native firmware.
internal static class RbpDirectory
{
    internal static IReadOnlyList<PublishedTag> Build(LadderProject project, Func<string, bool> include)
    {
        var tags = new List<PublishedTag>();
        var keys = new HashSet<Guid>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = new List<ReferenceStep>();
        // Sparse tags can describe billions of elements, even with no stored values.
        var remaining = 262_144;
        foreach (var tag in project.GlobalTags)
            Visit(tag.Id, tag.Type, tag.IoScope is null ? $"Global.{tag.Name}" : TagReferences.DisplayName(tag));
        return tags.AsReadOnly();

        void Visit(Guid root, TypeUse type, string path)
        {
            if (--remaining < 0 || steps.Count > 128 || type.Length > remaining)
                throw new InvalidDataException($"The RBP directory is too large to expand at {path}.");
            if (type.Length is int length)
            {
                var element = type.Element;
                for (var index = 0; index < length; index++)
                {
                    steps.Add(new IndexStep(index));
                    Visit(root, element, $"{path}[{index.ToString(CultureInfo.InvariantCulture)}]");
                    steps.RemoveAt(steps.Count - 1);
                }
            }
            else if (Catalog.Scalar(type.TypeId) is { } scalar)
            {
                if (!include(path)) return;
                if (path.Length > 255)
                    throw new InvalidDataException($"The published path {path} exceeds 255 bytes.");
                if (tags.Count > ushort.MaxValue)
                    throw new InvalidDataException($"Cannot publish {path}. The RBP slot limit is 65536.");
                var key = LeafKey(project.Id, root, steps);
                if (!keys.Add(key) || !paths.Add(path))
                    throw new InvalidDataException($"Duplicate RBP path or key for {path}.");
                tags.Add(new((ushort)tags.Count, key, path, TypeCode(scalar), new(Guid.Empty, new(root, [.. steps]))));
            }
            else if (Catalog.Structure(project, type.TypeId) is { } structure)
            {
                foreach (var member in structure.Members)
                {
                    steps.Add(new MemberStep(member.Id));
                    Visit(root, member.Type, $"{path}.{member.Name}");
                    steps.RemoveAt(steps.Count - 1);
                }
            }
        }
    }

    private static int TypeCode(ScalarType type) => type.Name switch
    {
        "BOOL" => 0, "DINT" => 1, "REAL" => 2, "SINT" => 3, "INT" => 4, "LINT" => 5,
        "USINT" => 6, "UINT" => 7, "UDINT" => 8, "ULINT" => 9, "LREAL" => 10,
        _ => throw new InvalidDataException($"Cannot publish {type.Name} over RBP.")
    };

    private static Guid LeafKey(Guid project, Guid root, List<ReferenceStep> steps)
    {
        Span<byte> input = stackalloc byte[36 + steps.Count * 17];
        "RBP1"u8.CopyTo(input);
        project.TryWriteBytes(input[4..], bigEndian: true, out _);
        root.TryWriteBytes(input[20..], bigEndian: true, out _);
        var offset = 36;
        foreach (var step in steps)
        {
            if (step is MemberStep member)
            {
                input[offset++] = 0;
                member.MemberId.TryWriteBytes(input[offset..], bigEndian: true, out _);
                offset += 16;
            }
            else if (step is IndexStep { Index: int index })
            {
                input[offset++] = 1;
                BinaryPrimitives.WriteInt32BigEndian(input[offset..], index);
                offset += 4;
            }
            else throw new InvalidDataException("Only fixed global leaves can be published.");
        }
        return new Guid(SHA256.HashData(input[..offset]).AsSpan(0, 16), bigEndian: true);
    }

    internal static Guid DirectoryId(Guid project, IReadOnlyList<PublishedTag> tags)
    {
        // Catalog identifiers are opaque. Include every entry in slot order and exclude live values.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("RBP1 catalog"u8);
        hash.AppendData(project.ToByteArray(bigEndian: true));
        Span<byte> entry = stackalloc byte[21 + 255];
        foreach (var tag in tags)
        {
            BinaryPrimitives.WriteUInt16BigEndian(entry, tag.Slot);
            tag.Key.TryWriteBytes(entry[2..], bigEndian: true, out _);
            entry[18] = (byte)tag.Type;
            entry[19] = 1; // read-only
            entry[20] = (byte)tag.Path.Length;
            var length = Encoding.ASCII.GetBytes(tag.Path, entry[21..]);
            hash.AppendData(entry[..(21 + length)]);
        }
        return new Guid(hash.GetHashAndReset().AsSpan(0, 16), bigEndian: true);
    }
}
