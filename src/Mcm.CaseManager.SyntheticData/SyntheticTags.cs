using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// A made-up tag list for trying the tag picker and the redundancy warnings (CASE-24, ADM-4).
/// It is not MCM's list: the Administrator enters the real one. One near-duplicate ("ADHD" in
/// two places) is included on purpose, so the possible-duplicates list has something to show.
/// </summary>
internal static class SyntheticTags
{
    private sealed record Tag(string Name, string Definition, string[]? Keywords = null, Tag[]? Children = null);

    private static readonly Tag[] Tree =
    [
        new("Vulnerable", "Something about the child that raises the risk while missing.", Children:
        [
            new("Medical", "A health condition that needs care.", ["health"], Children:
            [
                new("ADHD", "Attention deficit hyperactivity disorder.", ["ADD", "attention"]),
                new("Asthma", "Needs an inhaler or other breathing medication.", ["inhaler", "breathing"]),
                new("Diabetes", "Needs insulin or blood-sugar monitoring.", ["insulin"]),
                new("Seizures", "Has a seizure disorder.", ["epilepsy"]),
            ]),
            new("Mental health", "A mental health condition or recent crisis.", Children:
            [
                new("Depression", "Diagnosed or reported depression.", ["sad", "low mood"]),
                new("Self-harm", "Recent or past self-harm.", ["cutting"]),
            ]),
            new("Developmental", "A developmental or intellectual disability.", Children:
            [
                new("Autism", "Autism spectrum.", ["ASD", "spectrum"]),
            ]),
        ]),
        new("Risk factors", "Circumstances around the disappearance.", Children:
        [
            new("Online contact", "Contact with someone met online.", ["internet", "app"], Children:
            [
                new("Social media", "Contact through a social media app.", ["Instagram", "Snapchat", "TikTok"]),
                new("Gaming", "Contact through an online game.", ["game chat"]),
            ]),
            new("Exploitation concern", "Signs of exploitation.", ["trafficking"]),
            new("Substance use", "Alcohol or drug use.", ["drugs", "alcohol"]),
            new("Older companion", "Believed to be with an older person.", ["boyfriend", "girlfriend"]),
        ]),
        new("Location", "Where the child may be.", Children:
        [
            new("Out of state", "Believed to have left Minnesota."),
            new("Tribal lands", "Believed to be on tribal lands."),
            new("Urban core", "Believed to be in Minneapolis or Saint Paul.", ["Twin Cities", "metro"]),
        ]),
        new("School", "School-related information.", Children:
        [
            new("ADHD plan", "Has a school plan for attention needs.", ["504"]),
            new("Recently changed schools", "Changed schools in the last year.", ["new school"]),
        ]),
    ];

    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        var count = 0;
        async Task AddLevelAsync(IEnumerable<Tag> tags, Guid? parent)
        {
            var order = 10;
            foreach (var tag in tags)
            {
                var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                    """
                    INSERT INTO mcm.tag (parent_id, name, definition, keywords, sort_order)
                    VALUES (@parent, @name, @definition, @keywords, @order) RETURNING id
                    """,
                    new { parent, name = tag.Name, definition = tag.Definition, keywords = tag.Keywords ?? [], order },
                    tx, cancellationToken: ct));
                order += 10;
                count++;
                if (tag.Children is { } children)
                    await AddLevelAsync(children, id);
            }
        }

        await AddLevelAsync(Tree, null);
        return count;
    }
}
