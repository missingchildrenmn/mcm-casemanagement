namespace Mcm.CaseManager.Dal;

/// <summary>
/// Standing relationships between people (PER-7). A relationship is client data about both people:
/// it is shown and changed only when the user may see the client data of both
/// (<c>mcm.can_see_client_data</c>), checked in SQL.
/// </summary>
public interface IRelationshipDal
{
    /// <summary>
    /// The person's relationships the user may see; null when the user can't see the person's client
    /// data. Whoever sees the list may change it (<c>mcm.can_edit_person</c> is the same check).
    /// </summary>
    Task<PersonRelationshipsData?> ListAsync(Guid personId, CancellationToken ct = default);

    /// <summary>
    /// Records that <paramref name="personId"/> is <paramref name="relation"/> (one of
    /// <see cref="Relations"/>) <paramref name="otherPersonId"/>.
    /// </summary>
    Task<Guid> AddAsync(Guid personId, Guid otherPersonId, string relation, string? notes, CancellationToken ct = default);

    Task DeleteAsync(Guid personId, Guid relationshipId, CancellationToken ct = default);
}

/// <summary>How a relationship is chosen from one person's page: what this person is to the other.</summary>
public static class Relations
{
    public const string ParentOf = "parent_of";
    public const string ChildOf = "child_of";
    public const string GuardianOf = "guardian_of";
    public const string WardOf = "ward_of";
    public const string Sibling = "sibling";
    public const string Partner = "partner";
    public const string Relative = "relative";
    public const string Friend = "friend";
    public const string Other = "other";

    public static readonly IReadOnlyList<(string Value, string Name)> All =
    [
        (ParentOf, "Parent of"), (ChildOf, "Child of"), (GuardianOf, "Guardian of"), (WardOf, "Under the guardianship of"),
        (Sibling, "Sibling of"), (Partner, "Partner of"), (Relative, "Relative of"), (Friend, "Friend of"),
        (Other, "Other relationship with"),
    ];

    /// <summary>The stored kind, and whether this person is person A.</summary>
    public static (string Kind, bool ThisIsA)? Parse(string? relation) => relation switch
    {
        ParentOf => ("parent", true),
        ChildOf => ("parent", false),
        GuardianOf => ("guardian", true),
        WardOf => ("guardian", false),
        Sibling or Partner or Relative or Friend or Other => (relation, true),
        _ => null,
    };
}

public sealed record PersonRelationshipsData(IReadOnlyList<RelationshipData> Relationships);

/// <summary>A relationship as seen from one person: <c>Label</c> reads "parent of", "child of", ...</summary>
public sealed record RelationshipData(Guid Id, Guid OtherPersonId, string OtherName, string Label, string? Notes, bool OtherDoNotDisclose = false);
