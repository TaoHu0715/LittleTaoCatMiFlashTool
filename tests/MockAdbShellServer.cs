using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

// Isolated smart-socket fixture. It has no upstream and never talks to a phone.
internal sealed class MockAdbShellServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));
    private readonly ConcurrentBag<Task> _handlers = [];
    private readonly Task _serving;
    private readonly byte[] _stdout;
    private readonly byte[] _stderr;
    public ConcurrentQueue<string> Requests { get; } = new();
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public MockAdbShellServer(byte[] stdout, string stderr = "")
    {
        _stdout = stdout; _stderr = Encoding.UTF8.GetBytes(stderr);
        _listener.Start(); _serving = ServeAsync();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
            _handlers.Add(HandleAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                while (!_stop.IsCancellationRequested)
                {
                    var prefix = new byte[4]; await stream.ReadExactlyAsync(prefix, _stop.Token);
                    var count = Convert.ToInt32(Encoding.ASCII.GetString(prefix), 16);
                    if (count is < 1 or > 65535) throw new InvalidDataException("Invalid mock service length.");
                    var data = new byte[count]; await stream.ReadExactlyAsync(data, _stop.Token);
                    var request = Encoding.UTF8.GetString(data); Requests.Enqueue(request);
                    if (request == "host:version") { await WriteAsync("OKAY00040029"u8.ToArray()); return; }
                    if (request == "host-serial:SYNTHETIC_ONLY:features")
                    {
                        var features = "shell_v2,cmd,stat_v2";
                        await WriteAsync(Encoding.ASCII.GetBytes("OKAY" + features.Length.ToString("x4") + features)); return;
                    }
                    if (request == "host:tport:serial:SYNTHETIC_ONLY")
                    {
                        await WriteAsync(new byte[] {79,75,65,89,1,0,0,0,0,0,0,0}); continue;
                    }
                    if (request.StartsWith("shell,v2,", StringComparison.Ordinal))
                    {
                        await WriteAsync("OKAY"u8.ToArray());
                        await PacketsAsync(2, _stderr);
                        await PacketsAsync(1, _stdout);
                        await WriteAsync(new byte[] {3,1,0,0,0,0}); return;
                    }
                    throw new InvalidDataException("Unexpected mock service: " + request);
                }
                async Task WriteAsync(ReadOnlyMemory<byte> bytes) => await stream.WriteAsync(bytes, _stop.Token);
                async Task PacketsAsync(byte id, byte[] payload)
                {
                    for (var offset = 0; offset < payload.Length; offset += 29)
                    {
                        var length = Math.Min(29, payload.Length - offset);
                        var header = new byte[5]; header[0] = id;
                        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), length);
                        await WriteAsync(header); await WriteAsync(payload.AsMemory(offset, length));
                    }
                }
            }
            catch (EndOfStreamException) { }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (IOException) when (_stop.IsCancellationRequested) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop();
        try { await _serving; } catch (OperationCanceledException) { } catch (SocketException) { }
        await Task.WhenAll(_handlers); _stop.Dispose();
    }
}
