using System.Collections.Concurrent;

namespace Mcm.CaseManager.Business.Documents;

/// <summary>
/// Hands an upload's stream from the screen to <see cref="DocumentEdit"/>'s insert, which runs
/// in the data portal: a business object can't carry a stream, so it carries a one-time token
/// instead. A token can be taken once, only by the user who registered it, and expires after a
/// few minutes. Registered as a singleton (the data portal may use another DI scope).
/// </summary>
public sealed class DocumentUploads(TimeProvider time)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();

    /// <summary>Holds the stream for <paramref name="token"/> (the one given to <see cref="DocumentEdit.AttachFile"/>).</summary>
    public void Register(Guid token, Guid? userId, Stream content, long length)
    {
        ArgumentNullException.ThrowIfNull(content);
        RemoveExpired();
        _pending[token] = new Pending(userId, content, length, time.GetUtcNow() + Lifetime);
    }

    /// <summary>The upload for this token and user, removed so it can't be used twice; null if there is none.</summary>
    public (Stream Content, long Length)? Take(Guid token, Guid? userId)
    {
        if (!_pending.TryRemove(token, out var pending))
            return null;
        if (pending.UserId != userId || pending.ExpiresAt < time.GetUtcNow())
            return null;
        return (pending.Content, pending.Length);
    }

    /// <summary>Forgets a token that wasn't used (for example when the save failed before the insert).</summary>
    public void Forget(Guid token) => _pending.TryRemove(token, out _);

    private void RemoveExpired()
    {
        var now = time.GetUtcNow();
        foreach (var (token, pending) in _pending)
        {
            if (pending.ExpiresAt < now)
                _pending.TryRemove(token, out _);
        }
    }

    private sealed record Pending(Guid? UserId, Stream Content, long Length, DateTimeOffset ExpiresAt);
}
