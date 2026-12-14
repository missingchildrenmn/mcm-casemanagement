using System.Buffers;
using System.Data;
using System.Security.Cryptography;
using Mcm.CaseManager.Dal;
using Npgsql;
using NpgsqlTypes;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// File bytes in <c>mcm.document_chunk</c>, 1 MB per row, written and read in the ambient
/// session so a document and its bytes are saved in one transaction (data-model.md
/// "Documents"). Only one chunk is in memory at a time. Callers check visibility first; this
/// store only moves bytes.
/// </summary>
public sealed class PostgresDocumentStore(DbSessionFactory sessions) : IDocumentStore
{
    public const int ChunkSize = 1024 * 1024;

    public async Task<(byte[] Sha256, long Length)> PutAsync(Guid documentId, Stream content, long length, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await using var s = await sessions.BeginAsync(ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            long total = 0;
            var seq = 0;
            await using var command = new NpgsqlCommand(
                "INSERT INTO mcm.document_chunk (document_id, seq, data) VALUES (@id, @seq, @data)", s.Connection, s.Transaction);
            command.Parameters.AddWithValue("id", documentId);
            var seqParam = command.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Integer));
            var dataParam = command.Parameters.Add(new NpgsqlParameter("data", NpgsqlDbType.Bytea));
            while (true)
            {
                var filled = await FillAsync(content, buffer, ct);
                if (filled == 0)
                    break;
                total += filled;
                if (total > length)
                    throw new ChangeRefusedException("The file didn't arrive as expected. Try the upload again.");
                hash.AppendData(buffer, 0, filled);
                seqParam.Value = seq++;
                // Size sends only the filled part of the pooled buffer.
                dataParam.Value = buffer;
                dataParam.Size = filled;
                await command.ExecuteNonQueryAsync(ct);
            }
            if (total != length)
                throw new ChangeRefusedException("The file didn't arrive complete. Try the upload again.");
            await s.CommitAsync(ct);
            return (hash.GetHashAndReset(), total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<bool> CopyToAsync(Guid documentId, Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var s = await sessions.BeginAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM mcm.document_chunk WHERE document_id = @id ORDER BY seq", s.Connection, s.Transaction);
        command.Parameters.AddWithValue("id", documentId);
        var any = false;
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct))
        {
            while (await reader.ReadAsync(ct))
            {
                any = true;
                await using var bytes = await reader.GetStreamAsync(0, ct);
                await bytes.CopyToAsync(destination, ct);
            }
        }
        await s.CommitAsync(ct);
        return any;
    }

    /// <summary>Reads until the buffer is full or the stream ends.</summary>
    private static async Task<int> FillAsync(Stream content, byte[] buffer, CancellationToken ct)
    {
        var filled = 0;
        while (filled < ChunkSize)
        {
            var n = await content.ReadAsync(buffer.AsMemory(filled, ChunkSize - filled), ct);
            if (n == 0)
                break;
            filled += n;
        }
        return filled;
    }
}
