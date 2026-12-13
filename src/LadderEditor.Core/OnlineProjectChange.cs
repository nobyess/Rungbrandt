using System.Text.Json.Serialization;

namespace LadderEditor.Core;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(OnlineRungChange), "rung")]
[JsonDerivedType(typeof(OnlineTagCreation), "tag")]
public abstract record OnlineProjectChange(Guid BaseRevision, Guid Revision)
{
    public void ApplyTo(LadderProject project)
    {
        if (project.Revision != BaseRevision)
            throw new InvalidDataException("The controller project changed. Start a new online edit from the current program.");
        if (Revision == Guid.Empty || Revision == BaseRevision)
            throw new InvalidDataException("The edit needs a new project revision.");
        Change(project);
        project.Revision = Revision;
    }

    protected abstract void Change(LadderProject project);
}

public sealed record OnlineRungChange(Guid BaseRevision, Guid Revision, Guid RoutineId, Guid RungId, int? Index, Rung? Rung)
    : OnlineProjectChange(BaseRevision, Revision)
{
    protected override void Change(LadderProject project)
    {
        var routine = project.Routines.Find(item => item.Id == RoutineId)
            ?? throw new InvalidDataException("The routine is missing from the loaded program.");
        if (RungId == Guid.Empty || Rung is not null && Rung.Id != RungId)
            throw new InvalidDataException("The edit has an invalid rung ID.");
        var existing = routine.Rungs.FindIndex(item => item.Id == RungId);
        if (Index is int index)
        {
            if (Rung is null || existing >= 0 || index < 0 || index > routine.Rungs.Count)
                throw new InvalidDataException("The rung insertion point is no longer available.");
            routine.Rungs.Insert(index, Rung);
        }
        else if (existing < 0)
            throw new InvalidDataException("The rung is missing from the loaded program.");
        else if (Rung is null)
            routine.Rungs.RemoveAt(existing);
        else
            routine.Rungs[existing] = Rung;
    }
}

public sealed record OnlineTagCreation(Guid BaseRevision, Guid Revision, Guid? RoutineId, Guid TagId, string Name, TypeUse Type)
    : OnlineProjectChange(BaseRevision, Revision)
{
    protected override void Change(LadderProject project)
    {
        if (Type is null || string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException("The tag needs a name and a data type.");
        var tags = RoutineId is not Guid id ? project.GlobalTags :
            project.Routines.Find(item => item.Id == id)?.PrivateTags ??
                throw new InvalidDataException("The private tag routine is missing from the loaded program.");
        tags.Add(new Tag { Id = TagId, Name = Name, Type = Type });
    }
}
