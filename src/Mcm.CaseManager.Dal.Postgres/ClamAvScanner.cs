using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Where clamd listens ("Malware" settings). Scanning is off when <see cref="Host"/> isn't set.</summary>
public sealed class MalwareScanOptions
{
    public const string Section = "Malware";

    /// <summary>clamd's host name, for example "clamav" (the compose service or Kubernetes Service).</summary>
    public string? Host { get; set; }

    public int Port { get; set; } = 3310;

    /// <summary>How long one file may take, in seconds, before the upload is refused.</summary>
    public int TimeoutSeconds { get; set; } = 120;
}

/// <summary>
/// DOC-5: sends the file to ClamAV's clamd with its INSTREAM command (the file is streamed over the
/// connection; nothing is written to the scanner's disk) and reads the verdict.
/// </summary>
public sealed class ClamAvScanner(MalwareScanOptions options) : IMalwareScanner
{
    private const int ChunkSize = 64 * 1024;

    public bool Enabled => true;

    public async Task ScanAsync(Stream content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        string reply;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(options.Host!, options.Port, timeout.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), timeout.Token);
            var buffer = new byte[4 + ChunkSize];
            int read;
            while ((read = await content.ReadAsync(buffer.AsMemory(4, ChunkSize), timeout.Token)) > 0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)read);
                await stream.WriteAsync(buffer.AsMemory(0, 4 + read), timeout.Token);
            }
            await stream.WriteAsync(new byte[4], timeout.Token);
            reply = await ReadReplyAsync(stream, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MalwareScanFailedException("clamd timed out");
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            // clamd closes the connection when a file is over its StreamMaxLength.
            throw new MalwareScanFailedException("clamd unreachable or closed the connection", ex);
        }
        Interpret(reply);
    }

    /// <summary>Whether clamd answers PING, for the readiness check.</summary>
    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = new TcpClient();
            await client.ConnectAsync(options.Host!, options.Port, timeout.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync("zPING\0"u8.ToArray(), timeout.Token);
            return (await ReadReplyAsync(stream, timeout.Token)).Trim() == "PONG";
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// "stream: OK" is clean; "stream: &lt;name&gt; FOUND" is malware; anything else (such as
    /// "INSTREAM size limit exceeded. ERROR") is a failure.
    /// </summary>
    public static void Interpret(string reply)
    {
        var text = reply.Trim();
        if (text == "stream: OK")
            return;
        if (text.StartsWith("stream: ", StringComparison.Ordinal) && text.EndsWith(" FOUND", StringComparison.Ordinal))
            throw new MalwareFoundException(text["stream: ".Length..^" FOUND".Length]);
        throw new MalwareScanFailedException("clamd answered: " + (text.Length > 200 ? text[..200] : text));
    }

    private static async Task<string> ReadReplyAsync(NetworkStream stream, CancellationToken ct)
    {
        // The reply ends with a NUL (the "z" form of the command) or when clamd closes the connection.
        var reply = new List<byte>();
        var one = new byte[256];
        while (reply.Count < 4096)
        {
            var read = await stream.ReadAsync(one, ct);
            if (read == 0)
                break;
            var end = Array.IndexOf(one, (byte)0, 0, read);
            reply.AddRange(one.AsSpan(0, end < 0 ? read : end).ToArray());
            if (end >= 0)
                break;
        }
        return Encoding.UTF8.GetString([.. reply]);
    }
}
