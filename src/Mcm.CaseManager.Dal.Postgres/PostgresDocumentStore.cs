using System.Buffers;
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

    /// <summary>
    /// Reads one chunk per short transaction and writes it after that transaction ends, so a
    /// slow reader never holds a connection or a transaction open. (Inside an open session, the
    /// reads join it instead.)
    /// </summary>
    public async Task<bool> CopyToAsync(Guid documentId, Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int count;
        await using (var s = await sessions.BeginAsync(ct))
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*)::int FROM mcm.document_chunk WHERE document_id = @id", s.Connection, s.Transaction);
            command.Parameters.AddWithValue("id", documentId);
            count = (int)(await command.ExecuteScalarAsync(ct) ?? 0);
            await s.CommitAsync(ct);
        }
        for (var seq = 0; seq < count; seq++)
        {
            byte[] data;
            await using (var s = await sessions.BeginAsync(ct))
            {
                await using var command = new NpgsqlCommand(
                    "SELECT data FROM mcm.document_chunk WHERE document_id = @id AND seq = @seq", s.Connection, s.Transaction);
                command.Parameters.AddWithValue("id", documentId);
                command.Parameters.AddWithValue("seq", seq);
                data = await command.ExecuteScalarAsync(ct) as byte[]
                    ?? throw new InvalidOperationException($"Document {documentId} is missing chunk {seq}.");
                await s.CommitAsync(ct);
            }
            await destination.WriteAsync(data, ct);
        }
        return count > 0;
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
