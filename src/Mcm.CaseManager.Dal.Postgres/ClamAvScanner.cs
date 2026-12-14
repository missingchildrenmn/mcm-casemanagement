using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Mcm.CaseManager.Dal;
using Microsoft.Extensions.Logging;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Where clamd listens ("Malware" settings). Scanning is off when <see cref="Host"/> isn't set.</summary>
public sealed class MalwareScanOptions
{
    public const string Section = "Malware";

    /// <summary>clamd's host name, for example "clamav" (the compose service or Kubernetes Service).</summary>
    public string? Host { get; set; }

    public int Port { get; set; } = 3310;

    /// <summary>
    /// How long one file may take, in seconds (sending it and clamd's scan, which clamd itself
    /// stops after its MaxScanTime, 2 minutes by default), before the upload is refused.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// clamd's StreamMaxLength in MB (105 in the deployments). A larger file is refused as too
    /// large to check without sending it: clamd would just close the connection.
    /// </summary>
    public int MaxStreamMegabytes { get; set; } = 105;

    /// <summary>Throws when a setting can't work.</summary>
    public void Validate()
    {
        if (TimeoutSeconds <= 0)
            throw new InvalidOperationException("Malware:TimeoutSeconds must be more than 0.");
        if (MaxStreamMegabytes <= 0)
            throw new InvalidOperationException("Malware:MaxStreamMegabytes must be more than 0.");
    }
}

/// <summary>
/// DOC-5: sends the file to ClamAV's clamd with its INSTREAM command (the file is streamed over the
/// connection; nothing is written to the scanner's disk) and reads the verdict.
/// </summary>
public sealed partial class ClamAvScanner(MalwareScanOptions options, ILogger<ClamAvScanner>? logger = null) : IMalwareScanner
{
    private const int ChunkSize = 64 * 1024;

    public bool Enabled => true;

    public async Task ScanAsync(Stream content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            if (content.CanSeek && content.Length - content.Position > (long)options.MaxStreamMegabytes * 1024 * 1024)
                throw new MalwareScanFailedException($"file over clamd's StreamMaxLength ({options.MaxStreamMegabytes} MB)",
                    message: MalwareScanFailedException.TooLargeToCheck);
            Interpret(await SendAsync(content, ct));
        }
        catch (MalwareScanFailedException ex)
        {
            // The reason holds no file content: a connection error or clamd's own answer.
            if (logger is not null)
                LogScanFailed(logger, ex.Reason, ex.InnerException);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An upload was refused because the malware scan failed: {Reason}")]
    private static partial void LogScanFailed(ILogger logger, string reason, Exception? exception);

    private async Task<string> SendAsync(Stream content, CancellationToken ct)
    {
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
            // clamd closes the connection when a file is over its StreamMaxLength (it should never
            // be: its limit is set above the upload limit).
            throw new MalwareScanFailedException("clamd unreachable or closed the connection", ex);
        }
        return reply;
    }

    private int refreshing;

    /// <summary>
    /// Whether clamd answered the last PING (null until the first one finishes), for the
    /// readiness check. The check never waits on the scanner: an unreachable one can take
    /// seconds to fail (name lookup included), and a readiness probe that times out takes the
    /// whole site out of service, not just uploads. Call <see cref="RefreshAnswering"/> to
    /// start the next PING.
    /// </summary>
    public bool? Answering { get; private set; }

    /// <summary>Starts a PING in the background, unless one is already running.</summary>
    public void RefreshAnswering()
    {
        if (Interlocked.CompareExchange(ref refreshing, 1, 0) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                Answering = await PingAsync();
            }
#pragma warning disable CA1031 // Any failure means the scanner can't be reached; never leave a stale "answering".
            catch (Exception)
            {
                Answering = false;
            }
#pragma warning restore CA1031
            finally
            {
                Volatile.Write(ref refreshing, 0);
            }
        });
    }

    /// <summary>Whether clamd answers PING within 5 seconds.</summary>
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
    /// "stream: OK" is clean; "stream: &lt;name&gt; FOUND" is malware, except
    /// "Heuristics.Limits.Exceeded.*" (clamd couldn't check the whole file: too large or too deeply
    /// packed), which is refused as unchecked; anything else (such as "INSTREAM size limit
    /// exceeded. ERROR") is a failure.
    /// </summary>
    public static void Interpret(string reply)
    {
        var text = reply.Trim();
        if (text == "stream: OK")
            return;
        if (text.StartsWith("stream: ", StringComparison.Ordinal) && text.EndsWith(" FOUND", StringComparison.Ordinal))
        {
            var name = text["stream: ".Length..^" FOUND".Length];
            if (name.StartsWith("Heuristics.Limits.Exceeded.MaxScanTime", StringComparison.Ordinal))
                throw new MalwareScanFailedException("clamd limit reached: " + name, message: MalwareScanFailedException.TookTooLong);
            if (name.StartsWith("Heuristics.Limits.Exceeded", StringComparison.Ordinal))
                throw new MalwareScanFailedException("clamd limit reached: " + name, message: MalwareScanFailedException.TooLargeToCheck);
            throw new MalwareFoundException(name);
        }
        if (text.Contains("size limit exceeded", StringComparison.OrdinalIgnoreCase))
            throw new MalwareScanFailedException("clamd answered: " + text, message: MalwareScanFailedException.TooLargeToCheck);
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
