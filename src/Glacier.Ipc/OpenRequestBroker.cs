using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Glacier.Ipc;

public sealed record OpenRequest(string? Path, string? SelectPath, bool NewWindow = false);

public sealed class OpenRequestBroker : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _serverTask;

    public OpenRequestBroker()
    {
        // GLACIER_INSTANCE gives test instances their own channel so they never forward to (or disturb) a running app.
        var identity = Environment.UserDomainName + "\\" + Environment.UserName + Environment.GetEnvironmentVariable("GLACIER_INSTANCE");
        _pipeName = "Glacier.Open." + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
    }

    public event Func<OpenRequest, Task>? RequestReceived;

    public async Task<bool> TryForwardAsync(OpenRequest request, CancellationToken ct = default)
    {
        try
        {
            await using var client = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(350));
            await client.ConnectAsync(timeout.Token);
            var payload = JsonSerializer.SerializeToUtf8Bytes(request);
            var header = BitConverter.GetBytes(payload.Length);
            await client.WriteAsync(header, timeout.Token);
            await client.WriteAsync(payload, timeout.Token);
            await client.FlushAsync(timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    public void Start()
    {
        if (_serverTask is not null)
            return;
        _serverTask = Task.Run(() => ServeAsync(_shutdown.Token));
    }

    public static OpenRequest ParseCommandLine(IReadOnlyList<string> args)
    {
        string? path = null;
        string? select = null;
        var newWindow = false;
        for (var index = 1; index < args.Count; index++)
        {
            var argument = args[index];
            if (argument.Equals("/select", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Count)
                select = args[++index].Trim('"');
            else if (argument.Equals("--new-window", StringComparison.OrdinalIgnoreCase))
                newWindow = true;
            else if (!argument.StartsWith("--", StringComparison.Ordinal) && path is null)
                path = argument.Trim('"');
        }
        return new OpenRequest(path, select, newWindow);
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        if (_serverTask is not null)
        {
            try
            {
                await _serverTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
        _shutdown.Dispose();
    }

    private async Task ServeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await using var server = new NamedPipeServerStream(
                _pipeName,
                PipeDirection.In,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await server.WaitForConnectionAsync(ct);
                var header = new byte[sizeof(int)];
                await ReadExactlyAsync(server, header, ct);
                var length = BitConverter.ToInt32(header);
                if (length is <= 0 or > 1024 * 1024)
                    continue;
                var payload = new byte[length];
                await ReadExactlyAsync(server, payload, ct);
                var request = JsonSerializer.Deserialize<OpenRequest>(payload);
                var handler = RequestReceived;
                if (request is not null && handler is not null)
                    await handler(request);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (IOException)
            {
                // Accept the next request.
            }
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (read == 0)
                throw new EndOfStreamException();
            offset += read;
        }
    }
}
